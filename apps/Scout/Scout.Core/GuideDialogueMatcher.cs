using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Scout.Core.Subtitles;

namespace Scout.Core;

/// <summary>Compare independently identified episode guides with dialogue throughout a normal-length recording.</summary>
public sealed class GuideDialogueMatcher
{
    public const string Method = "episode-guide-dialogue-v1";
    private sealed record Entry(Episode Episode, WikipediaEpisodeEvidence? Source, HashSet<string> Title, HashSet<string> Words, HashSet<string> Pairs);
    private sealed record Anchor(string Key, string[] Words, int Frequency);
    private sealed record Hit(Anchor Anchor, int Cue, int EndCue, int Section);
    private sealed record Candidate(Entry Entry, List<Hit> Hits, int Pairs, int Independent, int Sections, string? DistinctiveName, int Score);

    private readonly List<Entry> entries = [];
    private readonly Dictionary<string, List<(Entry Entry, Anchor Anchor)>> lookup = new(StringComparer.Ordinal);
    private static readonly Regex ProperPair = new(@"(?=\b([A-Z][a-z]{2,})\s+([A-Z][a-z]{2,})\b)", RegexOptions.Compiled);
    private readonly HashSet<string> namedPhrases = new(StringComparer.Ordinal);
    private readonly SeriesIdentity series;
    private readonly string catalogHash;
    private static readonly HashSet<string> Stop = LoadStop();
    private static readonly Regex Tokens = new(@"[a-z]+", RegexOptions.Compiled);
    private static readonly Regex Formatting = new(@"<[^>]*>|\{\\[^}]*\}|\\[hNn]", RegexOptions.Compiled);

    public GuideDialogueMatcher(SeriesIdentity series, IReadOnlyList<Episode> catalog, WikipediaGuideResult guide)
    {
        this.series = series;
        catalogHash = SubtitleResult.CatalogHash(catalog);
        var sources = guide.Episodes.GroupBy(e => e.EpisodeId).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        if (sources.Count == 0) return;
        foreach (var episode in catalog)
        {
            sources.TryGetValue(episode.Id, out var source);
            if (source?.Title != episode.Title) source = null;
            var terms = Words(source?.Description ?? episode.Overview);
            entries.Add(new(episode, source, Words(episode.Title).ToHashSet(), terms.ToHashSet(), Phrases(terms).ToHashSet()));
        }
        // Neighboring episodes can share a title, a cast or a setting. Measure
        // specificity across the whole provider guide, including unmapped rows.
        if (entries.Count < 8 || entries.Count(e => e.Words.Count >= 5) < entries.Count * .75) return;
        var frequency = new Dictionary<string, int>(StringComparer.Ordinal);
        var pairFrequency = new Dictionary<string, int>(StringComparer.Ordinal);
        var titleFrequency = new Dictionary<string, int>(StringComparer.Ordinal);
        var ownersByName = new Dictionary<string, List<Entry>?>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            string description = entry.Source?.Description ?? entry.Episode.Overview;
            if (description == entry.Episode.Overview)
            {
                Count(frequency, entry.Words);
                Count(pairFrequency, entry.Pairs);
            }
            else
            {
                var overview = Words(entry.Episode.Overview);
                Count(frequency, entry.Words.Union(overview));
                Count(pairFrequency, entry.Pairs.Union(Phrases(overview)));
            }
            Count(titleFrequency, entry.Title);
            foreach (Match match in ProperPair.Matches(description))
                ownersByName.TryAdd((match.Groups[1].Value + " " + match.Groups[2].Value).ToLowerInvariant(), []);
        }

        // Extract adjacent literal word pairs once per description. A name
        // discovered in one episode can be written in lowercase in a rival's guide.
        var literalPair = new Regex(@"(?=\b([a-z]{3,})\s+([a-z]{3,})\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        int maxOwners = Math.Max(2, (int)(entries.Count * .02));
        foreach (var entry in entries)
        {
            CollectOwners(entry, entry.Episode.Overview);
            if (entry.Source != null && entry.Source.Description != entry.Episode.Overview)
                CollectOwners(entry, entry.Source.Description);
        }
        foreach (var (name, owners) in ownersByName)
        {
            if (owners is not { Count: > 0 }) continue;
            var tokens = Words(name);
            if (tokens.Length != 2 || tokens[0] == tokens[1]) continue;
            namedPhrases.Add(name);
            foreach(var owner in owners)
                if(!tokens.All(owner.Title.Contains)) Add(owner, new(name,tokens,owners.Count),"name:"+name);
        }
        foreach (var entry in entries)
        {
            foreach (string pair in entry.Pairs)
            {
                var words = pair.Split(' ');
                int rare = words.Min(w => frequency[w]), common = words.Max(w => frequency[w]);
                if (pairFrequency[pair] != 1 || rare > Math.Max(1, entries.Count * .03) || common > Math.Max(2, entries.Count * .15)
                    || words.All(entry.Title.Contains)) continue;
                Add(entry, new(pair, words, common));
            }
            foreach (string titleWord in entry.Title)
                if (titleWord.Length >= 6 && frequency.GetValueOrDefault(titleWord) == 1 && entry.Words.Contains(titleWord) &&
                    titleFrequency[titleWord] == 1) Add(entry, new(titleWord, [titleWord], 1));
            foreach (string word in entry.Words)
                if (word.Length >= 5 && frequency[word] == 1 && !entry.Title.Contains(word))
                    Add(entry, new(word, [word], 1));
        }

        static void Count(Dictionary<string, int> counts, IEnumerable<string> distinctTerms)
        {
            foreach (string term in distinctTerms)
                counts[term] = counts.GetValueOrDefault(term) + 1;
        }

        void CollectOwners(Entry entry, string text)
        {
            foreach (Match match in literalPair.Matches(text))
            {
                var name = (match.Groups[1].Value + " " + match.Groups[2].Value).ToLowerInvariant();
                if (!ownersByName.TryGetValue(name, out var owners) || owners == null ||
                    owners.Count > 0 && ReferenceEquals(owners[^1], entry)) continue;
                // Once too common, the phrase can never become a rare anchor.
                if (owners.Count == maxOwners) ownersByName[name] = null;
                else owners.Add(entry);
            }
        }
    }

    private void Add(Entry entry, Anchor anchor, string? lookupKey = null)
    {
        string key=lookupKey ?? anchor.Key;
        if (!lookup.TryGetValue(key, out var list)) lookup[key] = list = [];
        list.Add((entry, anchor));
    }

    private static HashSet<string> LoadStop()
    {
        using var stream = typeof(GuideDialogueMatcher).Assembly.GetManifestResourceStream("Scout.Core.Assets.stopwords.txt")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Concat(
            "thing things gonna kinda meanwhile says tells through want wants going get gets had see need makes let lets while three two four does did from some just they which another goes reprise transformation songs featuring friends".Split(' ')).ToHashSet();
    }

    private static string[] Words(string text) => Tokens.Matches(Formatting.Replace(text.ToLowerInvariant(), " ")).Select(m => m.Value)
        .Where(w => w.Length >= 3 && !Stop.Contains(w)).Select(w => w.Length > 5 && w.EndsWith("ies") ? w[..^3] + "y"
            : w.Length > 4 && w.EndsWith('s') && !w.EndsWith("ss") ? w[..^1] : w).ToArray();

    private static IEnumerable<string> Phrases(IReadOnlyList<string> words)
    {
        for (int i = 0; i < words.Count; i++)
            for (int j = i + 1; j < words.Count && j <= i + 3; j++)
            {
                int order = string.CompareOrdinal(words[i], words[j]);
                if (order != 0) yield return order < 0 ? words[i] + " " + words[j] : words[j] + " " + words[i];
            }
    }

    public JsonObject? Match(IReadOnlyList<Cue> cues, double durationSeconds, double typicalSeconds, bool completeSubtitle = false, CancellationToken ct = default)
    {
        if (!NormalDuration(durationSeconds, typicalSeconds) || lookup.Count == 0 || cues.Count < 80 ||
            cues[0].Start > durationSeconds * .12 || cues[^1].Start < durationSeconds * .85 || cues[^1].Start > durationSeconds + 2) return null;
        var hits = new Dictionary<int, List<Hit>>();
        var terms = cues.Select(c => Words(c.Text)).ToArray();
        var literal = cues.Select(c => Tokens.Matches(Formatting.Replace(c.Text.ToLowerInvariant()," ")).Select(m=>m.Value).ToArray()).ToArray();
        for (int i = 0; i < cues.Count; i++)
        {
            if (i % 32 == 0) ct.ThrowIfCancellationRequested();
            var time = cues[i].Start;
            if (!double.IsFinite(time) || time < 0 || (i > 0 && time < cues[i - 1].Start)) return null;
            // Attribute each phrase to its actual cues, even when captions wrap mid-sentence.
            var following = new List<(string Word, int Cue)>();
            for (int j = i; j < cues.Count && j <= i + 2 && cues[j].Start - time <= 10; j++)
                following.AddRange(terms[j].Select(w => (w, j)));
            void Record(string key, int end)
            {
                if (!lookup.TryGetValue(key, out var owners)) return;
                foreach (var (entry, anchor) in owners)
                {
                    if (!hits.TryGetValue(entry.Episode.Id, out var list)) hits[entry.Episode.Id] = list = [];
                    list.Add(new(anchor, i, end, Math.Min(4, (int)(5 * time / durationSeconds))));
                }
            }
            for(int w=0; w<literal[i].Length; w++)
            {
                string? next=w+1<literal[i].Length ? literal[i][w+1] :
                    i+1<cues.Count && cues[i+1].Start-time<=6 ? literal[i+1].FirstOrDefault() : null;
                if(next!=null && namedPhrases.Contains(literal[i][w]+" "+next))
                    Record("name:"+literal[i][w]+" "+next,w+1<literal[i].Length ? i : i+1);
            }
            for (int a = 0; a < terms[i].Length; a++)
            {
                string word = following[a].Word;
                Record(word, i);
                for (int b = a + 1; b < following.Count && b <= a + 3; b++)
                {
                    string other = following[b].Word;
                    int order = string.CompareOrdinal(word, other);
                    if (order != 0) Record(order < 0 ? word + " " + other : other + " " + word, following[b].Cue);
                }
            }
        }
        var ranked = entries.Where(e => hits.ContainsKey(e.Episode.Id)).Select(e => Rank(e, hits[e.Episode.Id])).OrderByDescending(c => c.Score).ToArray();
        if (ranked.Length == 0) return null;
        var best = ranked[0];
        if (best.Entry.Source is null || best.Entry.Episode.Season == 0 || TitleMapping.SplitTitle(best.Entry.Episode.Title).Part != 0 ||
            entries.Count(e => TitleMapping.SplitTitle(e.Episode.Title).Base == TitleMapping.SplitTitle(best.Entry.Episode.Title).Base) != 1) return null;
        var sections = best.Hits.Select(h => h.Section).ToHashSet();
        if (best.Pairs < 2 || best.Sections < 4 || !sections.Contains(0) || !sections.Contains(4)
            || best.Hits.SelectMany(h => h.Anchor.Words).Except(best.Entry.Title).Distinct().Count() < 4
            || best.Independent < (completeSubtitle && best.DistinctiveName != null ? 3 : 4)) return null;
        int margin = best.Score - (ranked.Length > 1 ? ranked[1].Score : 0);
        var winnerClues = best.Hits.Select(h => h.Anchor.Key).ToHashSet();
        bool Competes(Candidate other)
        {
            if (other.Pairs < 2 || other.Independent < 3 || other.Sections < 3) return false;
            // The same named characters in two stories are not contradictory.
            // An alternative with a distinct pair still vetoes the assignment.
            return !completeSubtitle || best.DistinctiveName == null ||
                other.Hits.Any(h => h.Anchor.Words.Length == 2 && !winnerClues.Contains(h.Anchor.Key));
        }
        if (margin < 4 || ranked.Skip(1).Any(Competes)) return null;

        // Treat each half as a separate identity challenge. One compelling
        // half cannot turn a compilation or an unrelated ending into a single episode.
        bool SupportsHalf(bool opening)
        {
            var half = ranked.Select(candidate => (candidate.Entry, Hits:candidate.Hits.Where(h =>
                opening ? cues[h.EndCue].Start <= durationSeconds*.47 : cues[h.Cue].Start >= durationSeconds*.53).ToList()))
                .Where(x => x.Hits.Count > 0).Select(x => Rank(x.Entry,x.Hits)).OrderByDescending(x => x.Score).ToList();
            return half.Count > 0 && half[0].Entry.Episode.Id == best.Entry.Episode.Id && half[0].Pairs >= 1 &&
                half[0].Independent >= 2 && half[0].Sections >= 2 && (half.Count == 1 || half[0].Score >= half[1].Score+2);
        }
        if(!SupportsHalf(true) || !SupportsHalf(false)) return null;
        if (ContainsCompetingTitle(best.Entry.Episode, cues, literal, durationSeconds)) return null;
        var source = best.Entry.Source;
        var citations = DistributedEvidence(best);
        if (citations == null) return null;
        string reason = "Distinctive episode-guide details recur across the recording and distinguish one catalog episode.";
        return JsonSerializer.SerializeToNode(new
        {
            method = Method, assessment = "supported", coverage = "complete", summary = reason,
            provider = series.Provider, seriesId = series.Id, catalogHash, dialogueHash = SubtitleResult.DialogueHash(cues),
            episode = best.Entry.Episode, sourceUrl = source.SourceUrl, source.Attribution, source.LicenseUrl,
            durationSeconds, typicalSeconds, completeSubtitle, best.DistinctiveName, independentAnchors = best.Independent, pairCount = best.Pairs, margin,
            guideAnchors = best.Hits.Select(h => h.Anchor.Key).Distinct().Order(),
            matches = new[] { new { episodeId = best.Entry.Episode.Id, reason, evidence = citations.Select(h =>
                new { start = cues[h.Cue].Start, sourceText = string.Join(" ", cues.Skip(h.Cue).Take(h.EndCue - h.Cue + 1).Select(c => c.Text)), firstCue=h.Cue, lastCue=h.EndCue, guideTerms = string.Join(" ",h.Anchor.Words), section = h.Section }) } }
        }, Data.Options)!.AsObject();
    }

    // An episode may never speak its own title. Repeated mentions of a different
    // full title in separated scenes are counterevidence, especially for spliced files.
    private bool ContainsCompetingTitle(Episode selected, IReadOnlyList<Cue> cues, string[][] literal, double duration)
    {
        string winningTitle = " "+string.Join(" ",Tokens.Matches(selected.Title.ToLowerInvariant()).Select(m=>m.Value))+" ";
        var phrases = entries.Where(e => e.Episode.Id != selected.Id).Select(e =>
            Tokens.Matches(e.Episode.Title.ToLowerInvariant()).Select(m => m.Value)
                .SkipWhile(w => w is "the" or "a" or "an").ToArray())
            .Where(words => words.Length is >=2 and <=12 && words.Count(w => w.Length >= 3 && !Stop.Contains(w)) >= 2)
            .Select(words => string.Join(" ",words)).Where(s => !winningTitle.Contains(" "+s+" ",StringComparison.Ordinal)).Distinct().ToLookup(s => s.Split(' ')[0], StringComparer.Ordinal);
        var mentions = new Dictionary<string,List<double>>(StringComparer.Ordinal);
        for(int i=0;i<cues.Count;i++)
        {
            if(literal[i].Length==0) continue;
            string next=i+1<cues.Count && cues[i+1].Start-cues[i].Start<=6 ? " "+string.Join(" ",literal[i+1]) : "";
            var text=" "+string.Join(" ",literal[i])+next+" ";
            foreach(var title in literal[i].Distinct().SelectMany(word=>phrases[word]).Distinct())
            {
                if(!text.Contains(" "+title+" ",StringComparison.Ordinal)) continue;
                if(!mentions.TryGetValue(title,out var times)) mentions[title]=times=[];
                if(times.Count==0 || cues[i].Start-times[^1]>15) times.Add(cues[i].Start);
                if(times.Count>=3 && times[^1]-times[0]>=duration*.15) return true;
            }
        }
        return false;
    }

    private static Candidate Rank(Entry entry, List<Hit> hits)
    {
        var used = new HashSet<string>();
        int count = 0, pairs = 0;
        foreach (var a in hits.Select(h => h.Anchor).DistinctBy(a => a.Key).OrderByDescending(a => a.Words.Length).ThenBy(a => a.Frequency).ThenBy(a => a.Key, StringComparer.Ordinal))
        {
            if (a.Words.Any(used.Contains)) continue;
            used.UnionWith(a.Words); count++; if (a.Words.Length == 2) pairs++;
        }
        int sections = hits.Select(h => h.Section).Distinct().Count();
        // Repeating one detail can increase temporal coverage but never creates a second anchor.
        string? name = hits.Where(h => h.Anchor.Words.Length == 1 && entry.Title.Contains(h.Anchor.Key))
            .GroupBy(h => h.Anchor.Key).FirstOrDefault(g => g.Select(h => h.Section).Distinct().Count() >= 3)?.Key;
        return new(entry, hits, pairs, count, sections, name, 2 * count + pairs + (Math.Min(4, sections) - 1) * 2 + (name != null ? 5 : 0));
    }

    // Require different details at the opening, middle and close: repeating a
    // catchphrase around a single burst of plot detail cannot establish a full episode.
    private static List<Hit>? DistributedEvidence(Candidate candidate)
    {
        var sections = candidate.Hits.GroupBy(h => h.Section).ToDictionary(g => g.Key, g => g
            .DistinctBy(h => h.Anchor.Key).OrderByDescending(h => h.Anchor.Words.Length).ThenBy(h => h.Anchor.Frequency).ToList());
        // If the opening and close repeat the same vocabulary, the only new
        // clues may all belong to one brief scene. Require a genuine change.
        var opening = sections[0].Select(h => h.Anchor.Key).ToHashSet();
        var closing = sections[4].Select(h => h.Anchor.Key).ToHashSet();
        if (opening.SetEquals(closing)) return null;
        var used = new List<Hit>();
        foreach (var first in sections[0])
        foreach (var last in sections[4].Where(h => !first.Anchor.Words.Intersect(h.Anchor.Words).Any()))
        {
            var middle = candidate.Hits.FirstOrDefault(h => h.Section is 1 or 2 or 3 &&
                !h.Anchor.Words.Intersect(first.Anchor.Words.Concat(last.Anchor.Words)).Any());
            if (middle == null) continue;
            used.AddRange([first, middle, last]);
            foreach (var section in sections.Keys.Except(used.Select(h => h.Section)).ToArray()) used.Add(sections[section][0]);
            return used.OrderBy(h => h.Cue).ToList();
        }
        return null;
    }

    private static bool NormalDuration(double duration, double typical) => double.IsFinite(duration) && double.IsFinite(typical)
        && typical is >= 300 and <= 7200 && Math.Abs(duration / typical - 1) <= .12;

    internal static bool MultipartLabel(string path)
    {
        var label = TitleMapping.Label(Path.GetFileName(path));
        return label is not null && (label.First != label.Last || label.Part > 0);
    }

    internal static bool CompleteSubtitle(JsonObject? details) => details.Bool("text_supported") &&
        !details.Bool("mapping_conflict") && details?["best"] is JsonObject best && best.Bool("ordered_parts") && best.Bool("complete_extent") &&
        best["link"] is null && best.Array("references").Count == 1 && details["margin"]?.GetValue<double>() >= .15 &&
        best["overlap"]?.Deserialize<Overlap>(Data.Options) is {} overlap && ReferenceMatcher.Strong(overlap);

    internal static bool CanCheck(JsonObject? details)
    {
        if (details == null) return true;
        if (details.Bool("accepted") || details.Bool("mapping_conflict")) return false;
        return CompleteSubtitle(details) || SubtitleResult.UnresolvedStatus(details) is "No subtitle references available" or "No matching subtitle reference" or "Subtitle lookup unavailable";
    }

    public static bool IsGuide(JsonObject row) => row.Text("matching_method") == "episode_guide" || row["reasoning"].Text("method") == Method;

    public static bool Valid(JsonObject row, IReadOnlyList<Episode>? catalog = null, SeriesIdentity? identity = null)
    {
        try
        {
            var proof = row["reasoning"]!;
            var cues = MultipartEvidence.Cues(row);
            var episode = Data.Episode(proof["episode"]!);
            if (proof.Text("method") != Method || proof.Text("assessment") != "supported" || proof.Text("coverage") != "complete" ||
                !row.Bool("full_dialogue") || proof.Text("dialogue_hash") != SubtitleResult.DialogueHash(cues) ||
                row["duration"]!.GetValue<double>() != proof["duration_seconds"]!.GetValue<double>() ||
                !NormalDuration(row["duration"]!.GetValue<double>(), proof["typical_seconds"]!.GetValue<double>()) ||
                proof.Int("pair_count") < 2 || proof.Int("independent_anchors") < (proof.Bool("complete_subtitle") && proof.Text("distinctive_name").Length > 0 ? 3 : 4) || (proof.Bool("complete_subtitle") && !CompleteSubtitle(row["subtitle_match"] as JsonObject)) || proof.Int("margin") < 4 ||
                !Uri.TryCreate(proof.Text("source_url"), UriKind.Absolute, out var url) || url.Scheme != "https" || url.Host != "en.wikipedia.org" ||
                identity != null && (proof.Text("provider") != identity.Provider || proof.Text("series_id") != identity.Id) ||
                catalog != null && (proof.Text("catalog_hash") != SubtitleResult.CatalogHash(catalog) || !JsonNode.DeepEquals(JsonSerializer.SerializeToNode(catalog.SingleOrDefault(e => e.Id == episode.Id), Data.Options), proof["episode"]))) return false;
            var candidates = row.Array("candidates");
            var matches = proof.Array("matches");
            if (candidates.Count != 1 || !JsonNode.DeepEquals(candidates[0]?["episode"], proof["episode"]) ||
                matches.Count != 1 || matches[0].Int("episode_id") != episode.Id) return false;
            var excerpts = matches[0].Array("evidence");
            return excerpts.Select(q => q.Int("section")).Distinct().Count() >= 4 && excerpts.All(q =>
                q.Int("first_cue",-1) is var first && first >= 0 && q.Int("last_cue",-1) is var last &&
                last >= first && last < cues.Count && last <= first+2 && cues[first].Start == q!["start"]!.GetValue<double>() &&
                q.Int("section",-1) == Math.Min(4,(int)(5*cues[first].Start/row["duration"]!.GetValue<double>())) &&
                string.Join(" ",cues.Skip(first).Take(last-first+1).Select(c => c.Text)) == q.Text("source_text") &&
                q.Text("guide_terms").Split(' ').All(Words(q.Text("source_text")).Contains));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or InvalidDataException or NullReferenceException) { return false; }
    }
}
