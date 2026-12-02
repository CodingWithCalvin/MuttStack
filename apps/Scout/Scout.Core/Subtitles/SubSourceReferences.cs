using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Scout.Core.Subtitles;

public sealed class SubSourceReferences(string cacheRoot, string? apiKey, string? metadataKey = null,
    Func<HttpMessageHandler>? apiHandler = null, Func<HttpMessageHandler>? metadataHandler = null)
    : ISupplementalSubtitleReferenceSource {
    private const string CacheVersion = "subsource-v1";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Bundle(string SeriesKey, int ReleaseId, List<SubtitleReference> References);
    private sealed class BudgetReached : Exception { }

    public Task<SubtitleReferenceSet> LoadAsync(SeriesIdentity series, IReadOnlyList<Episode> catalog,
        IProgress<string> progress, CancellationToken ct) => LoadAsync(series, catalog, [], progress, ct);

    public async Task<SubtitleReferenceSet> LoadAsync(SeriesIdentity series, IReadOnlyList<Episode> catalog,
        IReadOnlyList<SubtitleReference> existing, IProgress<string> progress, CancellationToken ct) {
        series.Validate();
        var providerRoot = Path.Combine(cacheRoot, CacheVersion);
        var gate = Gates.GetOrAdd(Path.GetFullPath(providerRoot), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try {
            return await LoadCore(providerRoot, series, catalog, existing, progress, ct);
        } finally { gate.Release(); }
    }

    private async Task<SubtitleReferenceSet> LoadCore(string providerRoot, SeriesIdentity series, IReadOnlyList<Episode> catalog,
        IReadOnlyList<SubtitleReference> existing, IProgress<string> progress, CancellationToken ct) {
        var root = Path.Combine(providerRoot, CollectionResolver.Hash(series.Key));
        var saved = new Dictionary<int, Bundle>();
        var notes = new HashSet<string>();
        // Each release is one atomic document. A later failed upload or cancellation keeps its predecessors.
        foreach (var path in ScoutStorage.List(root, "bundle.json")) {
            ct.ThrowIfCancellationRequested();
            try {
                var item = Data.Read(path).Deserialize<Bundle>(Data.Options);
                if (item?.SeriesKey == series.Key && item.ReleaseId > 0 && item.References is { Count: > 0 } &&
                    item.References.All(r => r != null && r.UnverifiedReleaseTitle && r.Cues is { Count: > 0 }))
                    saved[item.ReleaseId] = item;
            } catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ArgumentException or InvalidDataException) {
                notes.Add("An unreadable saved SubSource release was skipped.");
            }
        }

        if (string.IsNullOrWhiteSpace(apiKey)) return Finish("API key not configured.");
        var limitPath = Path.Combine(providerRoot, "limits", CollectionResolver.Hash(apiKey) + ".json");
        try {
            if (ScoutStorage.Exists(limitPath)) {
                var limit = Data.Read(limitPath);
                if (DateTimeOffset.TryParse(limit.Text("until"), out var until) && until > DateTimeOffset.UtcNow)
                    return Finish(limit.Text("reason") + $" Retry after {until.ToLocalTime():g}.");
            }
            using var api = new SubSourceApi(apiKey, apiHandler?.Invoke());
            var identity = await SubtitleSearchCache.Get(root, "series-imdb",
                async () => new JsonObject { ["id"] = await SubtitleSeriesLookup.ImdbAsync(series, metadataKey, metadataHandler, ct) },
                r => System.Text.RegularExpressions.Regex.IsMatch(r.Text("id"), "^tt[0-9]+$"), progress, ct);
            var imdb = identity.Text("id");
            var attempted = new HashSet<int>();
            int searches = 0, downloads = 0;
            foreach (var season in catalog.Select(e => e.Season).Distinct().OrderBy(s => existing.Any(r => r.Season == s)).ThenBy(s => s)) {
                progress.Report($"SubSource: checking English subtitles for season {season:00}…");
                var titles = await Query($"movies/search?searchType=imdb&imdb={Uri.EscapeDataString(imdb)}&type=series&season={season}",
                    rows => SelectTitles(rows, series, imdb, season));
                if (titles.Array("ids").Count == 0) {
                    notes.Add($"No verified SubSource listing for season {season:00}.");
                    continue;
                }
                bool found = false;
                foreach (int movieId in Ids(titles)) {
                    int pages = 1;
                    for (int page = 1; page <= pages; page++) {
                        var releases = await Query($"subtitles?movieId={movieId}&seasonNumber={season}&language=english&foreignParts=false&limit=100&page={page}",
                            rows => SelectReleases(rows, movieId, page));
                        pages = releases.Int("pages");
                        foreach (int releaseId in Ids(releases)) {
                            found = true;
                            if (saved.ContainsKey(releaseId) || !attempted.Add(releaseId)) continue;
                            if (++downloads > 48) throw new BudgetReached();
                            try {
                                var bytes = await api.Download(releaseId, ct);
                                var bundle = await ReadBundle(bytes, series, season, releaseId, ct);
                                if (bundle.References.Count == 0) {
                                    notes.Add("A SubSource release had no usable SRT dialogue."); continue;
                                }
                                ct.ThrowIfCancellationRequested();
                                Data.Save(Path.Combine(root, "releases", releaseId.ToString(), "bundle.json"), bundle);
                                saved[releaseId] = bundle;
                            } catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) {
                                notes.Add("A SubSource release was no longer available.");
                            } catch (Exception ex) when (ex is InvalidDataException or System.Text.DecoderFallbackException) {
                                notes.Add("An invalid SubSource archive was skipped.");
                            }
                        }
                    }
                }
                if (!found) notes.Add($"No eligible English SubSource releases for season {season:00}.");
            }

            Task<JsonObject> Query(string path, Func<JsonObject, JsonObject> parse) =>
                SubtitleSearchCache.Get(root, path, async () => {
                    if (++searches > 60) throw new BudgetReached();
                    return parse(await api.Query(path, ct));
                }, cached => cached["ids"] is JsonArray && cached.Int("pages") > 0, progress, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SubSourcePauseException ex) {
            var until = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp((ex.Until - DateTimeOffset.UtcNow).TotalSeconds, 1, 172800));
            Data.Save(limitPath, new { until, reason = ex.Message });
            notes.Add(ex.Message + $" Retry after {until.ToLocalTime():g}.");
        } catch (BudgetReached) { notes.Add("SubSource lookup budget reached. Saved releases can be reused on a later pass."); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or InvalidDataException or ArgumentException or InvalidOperationException or OperationCanceledException) {
            notes.Add("SubSource lookup was unavailable. Saved references are available.");
        }
        ct.ThrowIfCancellationRequested();
        return Finish("");

        SubtitleReferenceSet Finish(string note) {
            var checkedRefs = ReferenceValidation.Check(saved.Values.SelectMany(b => b.References).ToList(), catalog);
            var message = string.Join(" ", notes.Append(note).Append(checkedRefs.Note).Where(n => n.Length != 0));
            progress.Report($"SubSource: {checkedRefs.References.Count} English reference files available. " + message);
            return new(series, checkedRefs.References, message);
        }
    }

    private static IEnumerable<int> Ids(JsonObject row) => row.Array("ids").Select(id => id!.GetValue<int>());

    private static JsonObject Page(IEnumerable<int> ids, int pages = 1) => new() {
        ["ids"] = JsonSerializer.SerializeToNode(ids.Where(i => i > 0).Distinct().ToArray()), ["pages"] = pages
    };

    private static JsonObject SelectTitles(JsonObject response, SeriesIdentity series, string imdb, int season) {
        var rows = response.Array("data").OfType<JsonObject>().Where(row => row.Text("imdbId") == imdb &&
            row.Text("type").ToLowerInvariant() is "series" or "tv" or "tvseries" &&
            (row["season"] == null || row.Int("season") == season) &&
            (series.Provider != "tmdb" || row["tmdbId"] == null || row["tmdbId"]!.ToString() == series.Id));
        return Page(rows.Select(row => row.Int("movieId")));
    }

    private static JsonObject SelectReleases(JsonObject response, int movieId, int page) {
        var pagination = response["pagination"];
        var rows = response.Array("data");
        if (pagination == null && rows.Count >= 100 || pagination.Int("page", page) != page)
            throw new InvalidDataException("Unexpected SubSource pagination.");
        int declaredPages = pagination.Int("pages", 1);
        if (declaredPages is < 0 or > 1000 || declaredPages < page && rows.Count > 0)
            throw new InvalidDataException("SubSource returned an invalid page count.");
        int pages = Math.Max(1, declaredPages);
        return Page(rows.OfType<JsonObject>().Where(row => row.Int("movieId") == movieId &&
            row.Text("language").Equals("english", StringComparison.OrdinalIgnoreCase) && !row.Bool("foreignParts"))
            .Select(row => row.Int("subtitleId")), pages);
    }

    private static async Task<Bundle> ReadBundle(byte[] bytes, SeriesIdentity series, int season, int releaseId, CancellationToken ct) {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        if (zip.Entries.Count > 150 || zip.Entries.Any(e => e.Length > 24 * 1024 * 1024) ||
            zip.Entries.Sum(e => e.Length) > 24 * 1024 * 1024)
            throw new InvalidDataException("SubSource archive exceeds the size limit.");
        string archive = $"subsource:{series.Key}:{releaseId}";
        var references = new List<SubtitleReference>();
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))) {
            ct.ThrowIfCancellationRequested();
            if (entry.Name.Length > 512 || entry.Name.Any(char.IsControl)) continue;
            await using var input = entry.Open();
            var cues = MediaPipeline.ParseSrt(SubtitleText.Decode(await SubdlApi.Bounded(input, 2 * 1024 * 1024, ct)).Text);
            if (cues.Count < 20) continue;
            var id = CollectionResolver.Hash(archive + "|" + entry.FullName);
            var reference = new SubtitleReference(id, entry.Name, $"https://api.subsource.net/api/v1/subtitles/{releaseId}",
                archive, season, cues) { UnverifiedReleaseTitle = true };
            if (!references.Any(r => r.Id == id)) references.Add(reference);
        }
        return new(series.Key, releaseId, references);
    }
}
