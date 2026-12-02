using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Scout.Core.Subtitles;

public interface ISubtitleSearchScope {
    void PrioritizeFiles(IEnumerable<string> paths);
}

public sealed class SubtitleCatReferences : ISupplementalSubtitleReferenceSource, ISubtitleSearchScope {
    private readonly string root;
    private readonly Func<HttpMessageHandler>? handlerFactory;
    private readonly HashSet<int> preferred = [];
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Saved(string SeriesKey, SubtitleReference Reference);
    private sealed class SeasonSearchLimit : Exception { }

    public SubtitleCatReferences(string cacheRoot, IEnumerable<string>? sourcePaths = null, Func<HttpMessageHandler>? handlerFactory = null) {
        root = Path.Combine(cacheRoot, "subtitlecat-v1");
        this.handlerFactory = handlerFactory;
        PrioritizeFiles(sourcePaths ?? []);
    }

    public void PrioritizeFiles(IEnumerable<string> paths) {
        preferred.Clear();
        foreach (string path in paths) {
            var label = TitleMapping.Label(Path.GetFileName(path));
            if (label != null) preferred.Add(label.Season);
            foreach (var part in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)) {
                var folder = Regex.Match(part, @"(?i)^(?:season[ ._-]*|s)(\d{1,2})$");
                if (folder.Success) preferred.Add(int.Parse(folder.Groups[1].Value));
            }
        }
    }

    public Task<SubtitleReferenceSet> LoadAsync(SeriesIdentity series, IReadOnlyList<Episode> catalog, IProgress<string> progress, CancellationToken ct)
        => LoadAsync(series, catalog, [], progress, ct);

    public async Task<SubtitleReferenceSet> LoadAsync(SeriesIdentity series, IReadOnlyList<Episode> catalog,
        IReadOnlyList<SubtitleReference> existing, IProgress<string> progress, CancellationToken ct) {
        series.Validate();
        var gate = Gates.GetOrAdd(Path.GetFullPath(root), _ => new(1, 1));
        await gate.WaitAsync(ct);
        try { return await LoadCore(series, catalog, existing, progress, ct); }
        finally { gate.Release(); }
    }

    private async Task<SubtitleReferenceSet> LoadCore(SeriesIdentity series, IReadOnlyList<Episode> catalog,
        IReadOnlyList<SubtitleReference> existing, IProgress<string> progress, CancellationToken ct) {
        var seriesRoot = Path.Combine(root, CollectionResolver.Hash(series.Key));
        var saved = new Dictionary<string, SubtitleReference>();
        var notes = new HashSet<string>();
        var catalogSeasons = catalog.Select(e => e.Season).Distinct().ToArray();
        foreach (string file in ScoutStorage.List(seriesRoot, "reference.json")) {
            ct.ThrowIfCancellationRequested();
            try {
                var item = Data.Read(file).Deserialize<Saved>(Data.Options);
                if (item?.SeriesKey == series.Key && item.Reference is { UnverifiedReleaseTitle: true, Imported: null } r &&
                    catalogSeasons.Contains(r.Season) && r.Cues is { Count: >= 20 } &&
                    SubtitleCatIndex.PageMatchesName(r.Name, r.Url, out _) && SubtitleCatIndex.MatchesSeries(r.Name, series, r.Season) &&
                    r.Id == CollectionResolver.Hash(series.Key + "|" + r.Url))
                    saved[r.Url] = r;
            } catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or InvalidOperationException or ArgumentException) {
                notes.Add("An unreadable cached Subtitle Cat reference was skipped.");
            }
        }
        var limitPath = Path.Combine(root, "cooldown.json");
        using var http = new HttpClient(handlerFactory?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Scout/1.0 (+https://github.com/CodingWithCalvin/MuttStack)");
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromMinutes(2));
        var token = window.Token;
        int requests = 0;

        async Task<byte[]> Get(Uri uri, int maxBytes) {
            if (++requests > 90) throw new InvalidDataException("Subtitle Cat lookup budget reached.");
            if (handlerFactory == null && requests > 1) await Task.Delay(180, token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) {
                var retry = response.Headers.RetryAfter;
                var until = retry?.Date ?? DateTimeOffset.UtcNow + (retry?.Delta ?? TimeSpan.FromMinutes(15));
                Data.Save(limitPath, new { until });
                throw new HttpRequestException("Subtitle Cat temporarily paused requests.", null, response.StatusCode);
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("Oversized Subtitle Cat response.");
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await SubdlApi.Bounded(stream, maxBytes, deadline.Token);
        }

        try {
            if (ScoutStorage.Exists(limitPath) && DateTimeOffset.TryParse(Data.Read(limitPath).Text("until"), out var until) && until > DateTimeOffset.UtcNow)
                return Finish($"Subtitle Cat requests are paused until {until.ToLocalTime():g}.");
            var robots = await SubtitleSearchCache.Get(root, "robots", async () => {
                var rules = Encoding.UTF8.GetString(await Get(new(SubtitleCatIndex.Origin, "robots.txt"), 256_000));
                return new JsonObject { ["allowed"] = PermitsLookup(rules) };
            }, r => r["allowed"] is JsonValue, progress, token);
            if (!robots.Bool("allowed")) return Finish("Subtitle Cat's published crawler rules restrict lookup.");
            var seasons = catalogSeasons.Where(s => preferred.Count == 0 || preferred.Contains(s))
                .OrderBy(s => existing.Count(r => r.Season == s)).ThenBy(s => s).ToArray();
            if (seasons.Length == 0) seasons = catalogSeasons.Order().ToArray();
            var queues = new List<Queue<SubtitleCatIndex.Listing>>();
            int freshSearches = 0;
            foreach (int season in seasons) {
                progress.Report($"Subtitle Cat: checking original English captions for season {season:00}…");
                string query = $"{series.Name} S{season:00}";
                JsonObject result;
                try {
                    result = await SubtitleSearchCache.Get(seriesRoot, query, async () => {
                        if (++freshSearches > 12) throw new SeasonSearchLimit();
                        var uri = new Uri(SubtitleCatIndex.Origin, "index.php?search=" + Uri.EscapeDataString(query));
                        var entries = SubtitleCatIndex.Search(Encoding.UTF8.GetString(await Get(uri, 2_000_000)), series, season);
                        return new JsonObject { ["listings"] = JsonSerializer.SerializeToNode(entries, Data.Options) };
                    }, r => r["listings"] is JsonArray, progress, token);
                } catch (SeasonSearchLimit) {
                    notes.Add("Subtitle Cat checked 12 new seasons. Later passes can continue using the saved searches.");
                    break;
                }
                var hits = result["listings"]!.Deserialize<List<SubtitleCatIndex.Listing>>(Data.Options) ?? [];
                if (hits.Count == 0) notes.Add($"No original English Subtitle Cat listing for season {season:00}.");
                queues.Add(new(hits.Where(hit => hit.Season == season && !saved.ContainsKey(hit.Page) &&
                    SubtitleCatIndex.MatchesSeries(hit.Name, series, season) && SubtitleCatIndex.PageMatchesName(hit.Name, hit.Page, out _))));
            }
            // Alternate seasons so that a large pack in one cannot consume every download.
            int attempts = 0;
            while (queues.Any(q => q.Count > 0) && attempts < 38) {
                foreach (var queue in queues) {
                    if (attempts >= 38 || !queue.TryDequeue(out var hit)) continue;
                    if (saved.ContainsKey(hit.Page)) continue;
                    var parsed = await SubtitleSearchCache.Get(seriesRoot, hit.Page, async () => {
                        try {
                            var html = Encoding.UTF8.GetString(await Get(new(hit.Page), 2_000_000));
                            var original = SubtitleCatIndex.OriginalCaption(html, hit);
                            if (original == null) return new JsonObject { ["eligible"] = false };
                            var cues = MediaPipeline.ParseSrt(SubtitleText.Decode(await Get(original, 1_500_000)).Text);
                            if (!SubtitleCatIndex.IsEnglishDialogue(cues)) return new JsonObject { ["eligible"] = false };
                            var id = CollectionResolver.Hash(series.Key + "|" + hit.Page);
                            var reference = new SubtitleReference(id, hit.Name, hit.Page, "subtitlecat:" + id, hit.Season, cues) { UnverifiedReleaseTitle = true };
                            token.ThrowIfCancellationRequested();
                            Data.Save(Path.Combine(seriesRoot, "releases", id, "reference.json"), new Saved(series.Key, reference));
                            saved[hit.Page] = reference;
                            return new JsonObject { ["eligible"] = true };
                        } catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) {
                            return new JsonObject { ["eligible"] = false };
                        } finally { attempts++; }
                    }, r => r["eligible"] is JsonValue && (!r.Bool("eligible") || saved.ContainsKey(hit.Page)), progress, token);
                    if (!parsed.Bool("eligible")) notes.Add("Some uploads had no usable original English dialogue.");
                }
            }
            if (queues.Any(q => q.Count > 0)) notes.Add("Subtitle Cat reached its lookup limit. Saved captions can be reused on the next pass.");
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException or InvalidOperationException or ArgumentException or
            JsonException or RegexMatchTimeoutException or OperationCanceledException or OverflowException) {
            notes.Add("Subtitle Cat lookup was unavailable or reached its time limit. Previously downloaded captions remain available.");
        }
        ct.ThrowIfCancellationRequested();
        return Finish("");

        SubtitleReferenceSet Finish(string note) {
            if (note.Length != 0) notes.Add(note);
            var validated = ReferenceValidation.Check(saved.Values.ToArray(), catalog);
            if (validated.Note.Length != 0) notes.Add(validated.Note);
            var summary = string.Join(" ", notes);
            progress.Report($"Subtitle Cat: {validated.References.Count} original English captions available. {summary}");
            return new(series, validated.References, summary);
        }
    }

    // This provider needs the public search and upload paths. If the published
    // blanket allowance changes to path-specific restrictions, defer lookup.
    internal static bool PermitsLookup(string rules) {
        if (!Regex.IsMatch(rules, @"(?im)^\s*user-agent\s*:")) return false;
        bool applies = false, hadRule = false;
        foreach (var line in rules.Split('\n')) {
            var pair = line.Split('#')[0].Split(':', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2) continue;
            if (pair[0].Equals("user-agent", StringComparison.OrdinalIgnoreCase)) {
                if (hadRule) applies = false;
                hadRule = false;
                applies |= pair[1] == "*" || "Scout".Contains(pair[1], StringComparison.OrdinalIgnoreCase);
            } else {
                hadRule = true;
                if (applies && pair[0].Equals("disallow", StringComparison.OrdinalIgnoreCase) && pair[1].Length > 0) return false;
                if (applies && pair[0].Equals("crawl-delay", StringComparison.OrdinalIgnoreCase) && pair[1] != "0") return false;
            }
        }
        return true;
    }
}
