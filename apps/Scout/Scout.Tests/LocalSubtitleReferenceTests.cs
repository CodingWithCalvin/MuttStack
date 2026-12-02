using Scout.Core;
using Scout.Core.Subtitles;

static class LocalSubtitleReferenceTests
{
    private static readonly SeriesIdentity Series = new("tmdb", "41", "Fixture Show");
    private static readonly Episode[] Catalog = [new(73, 2, 1, "Orbital Breakdown"), new(75, 2, 2, "Underwater Caravan")];
    private static readonly List<Cue> Dialogue = Enumerable.Range(1, 80)
        .Select(i => new Cue(i * 6, $"Navigator{i} repairs scanner{i} during mission{i} with friend{i} aboard freighter{i}.")).ToList();

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Invalid input was accepted.");
    }

    private sealed class Quiet : IProgress<string> { public void Report(string value) { } }
    private sealed class Remote(SubtitleReference reference) : ISubtitleReferenceSource
    {
        public Task<SubtitleReferenceSet> LoadAsync(SeriesIdentity series, IReadOnlyList<Episode> catalog, IProgress<string> progress, CancellationToken ct) =>
            Task.FromResult(new SubtitleReferenceSet(series, [reference]));
    }

    public static void Run(Action<string, Action> test)
    {
        void Case(string name, Action<string> run) => test(name, () =>
        {
            var root = Directory.CreateTempSubdirectory("scout-local-refs-").FullName;
            try { run(root); }
            finally { ScoutStorage.Unregister(root); Directory.Delete(root, true); }
        });

        Case("Local SRT and VTT imports retain real caption times and reject broken timelines", root =>
        {
            var srt = Parse(root, "captions.srt", "1\n00:00:02,125 --> 00:00:05,000\n<i>Hello</i> elsewhere\n\n2\n00:00:13,000 --> 00:00:16,000\nAnother line");
            var vtt = Parse(root, "captions.vtt", "WEBVTT\n\nNOTE unrelated header\nmetadata\n\nalpha\n00:02.125 --> 00:05.000 align:start\n<i>Hello</i> elsewhere\n\n00:00:13.000 --> 00:00:16.000\nAnother line");
            Require(srt.Timed && vtt.Timed && vtt.Cues.SequenceEqual(srt.Cues) && vtt.Cues[0] == new Cue(2.125, "Hello elsewhere"), "Lost subtitle timing or markup cleanup");
            Reject(() => Parse(root, "bad.srt", "00:00:09,000 --> 00:00:08,000\ncaption"));
            Reject(() => Parse(root, "back.vtt", "WEBVTT\n\n00:08.100 --> 00:10.000\nfirst\n\n00:06.000 --> 00:09.000\nsecond"));
            Reject(() => Parse(root, "bad.txt", "00:03.000 --> 00:05.000\ncaption"));
            Reject(() => Parse(root, "bad.txt", new string('a', 2*1024*1024 + 1)));
        });

        Case("Confirmed imports match ordered dialogue before AI independently of misleading filenames and catalog renumbering", root =>
        {
            var cache = Path.Combine(root, "cache");
            var library = new LocalSubtitleReferences(cache);
            var imported = Parse(root, "Fixture.Show.S02E01.Orbital.Breakdown.txt", string.Join('\n', Dialogue.Select(c => c.Text)));
            Require(!imported.Timed && imported.Cues.All(c => c.Start == 0), "Invented times for text");
            library.Import(Series, Catalog, [Catalog[1]], imported);
            // Changing the file after confirmation must not mutate the cached, verified dialogue.
            File.WriteAllText(Path.Combine(root, imported.Name), "different file");
            var current = new[] { Catalog[0], Catalog[1] with { Number=3, Title="Revised Caravan Title" } };
            var result = Match(cache, library, current);
            Require(result.Result != null && result.Details.Array("selected_episodes").Single().Int("id") == Catalog[1].Id, "Followed filename or old numbering");
            Require(result.Details["best"]?["link"].Text("method") == "user-confirmed-imported-reference", "Missing human confirmation provenance");
            Require(SubtitleResult.Valid(SubtitleResult.Row(Dialogue, current, result), current, Series), "Missing saved source evidence");
            Require(library.List(Series with { Provider="tvdb" }).Count == 0 && library.List(Series with { Id="42" }).Count == 0, "Import escaped catalog scope");
            Require(Match(cache, library, [Catalog[0]]).Result == null, "Missing confirmed ID permitted another title");
        });

        Case("Concurrent conflicting imports in an isolated Scout database hold the match until one binding is removed", root =>
        {
            ScoutStorage.Register(root, new ScoutDatabase(Path.Combine(root, "isolated.db")));
            var library = new LocalSubtitleReferences(root);
            var input = Parse(root, "English.txt", string.Join('\n', Dialogue.Select(c => c.Text)));
            Parallel.Invoke(() => library.Import(Series, Catalog, [Catalog[0]], input), () => library.Import(Series, Catalog, [Catalog[1]], input));
            var entries = library.List(Series);
            Require(entries.Count == 2 && Match(root, library, Catalog).Result == null, "Conflicting confirmations overwritten or trusted");
            var wrong = entries.Single(r => r.Imported!.EpisodeIds.Single() == Catalog[0].Id);
            Require(!library.Remove(Series with { Provider="tvdb" }, wrong.Id) && library.Remove(Series, wrong.Id) && !library.Remove(Series, wrong.Id), "Removal isolation or idempotency failed");
            Require(Match(root, library, Catalog).Details.Array("selected_episodes").Single().Int("id") == Catalog[1].Id, "Obsolete decision or conflict reused after correction");
            library.Import(Series, Catalog, [Catalog[0]], input);
            Require(library.List(Series).Count == 2 && Match(root, library, Catalog).Result == null, "Re-import did not restore reviewed binding");
        });

        Case("An equivalent provider download cannot silently override a conflicting local confirmation", root =>
        {
            var library = new LocalSubtitleReferences(root);
            var input = Parse(root, "English.txt", string.Join('\n', Dialogue.Select(c => c.Text)));
            library.Import(Series, Catalog, [Catalog[1]], input);
            var remote = new Remote(new SubtitleReference("provider", "Fixture.Show.S02E01.Orbital.Breakdown.srt", "fixture", "remote", 2, Dialogue));
            Require(Match(root, new CombinedSubtitleReferences(("local", library), ("remote", remote)), Catalog).Result == null, "Competing identities should remain unresolved");
        });

        Case("Imported dialogue requires matching scene order throughout the recording, including when another upload borrows its identity", root =>
        {
            var library = new LocalSubtitleReferences(root);
            var input = Parse(root, "ordered.txt", string.Join('\n', Dialogue.Select(c => c.Text)));
            library.Import(Series, Catalog, [Catalog[1]], input);
            var scenes = Dialogue.Chunk(10).ToArray();
            List<Cue> Cut(int[] sequence) => sequence.SelectMany(i => scenes[i]).Select((c, i) => c with { Start=i*5 }).ToList();
            foreach (int[] order in new[] { new[]{4,5,6,7,0,1,2,3}, new[]{0,1,2,4,3,5,6,7} })
            {
                var rearranged = Cut(order);
                var attempt = new SubtitleMatcher(library, root).IdentifyAsync(rearranged, Catalog, Series, new Quiet(), default).GetAwaiter().GetResult();
                Require(attempt.Result == null && attempt.Details.Text("reason").Contains("playback order"), "A reordered story matched an import");
                var remote = new Remote(new SubtitleReference("remote", "unlabeled.srt", "", "provider", 2, rearranged));
                var both = new CombinedSubtitleReferences(("local", library), ("remote", remote));
                attempt = new SubtitleMatcher(both, root).IdentifyAsync(rearranged, Catalog, Series, new Quiet(), default).GetAwaiter().GetResult();
                Require(attempt.Result == null, "Reordered provider file inherited an imported identity");
            }
        });

        Case("Corrupt local mappings and changed reference contents cannot be reused", root =>
        {
            var library = new LocalSubtitleReferences(root);
            var input = Parse(root, "English.txt", string.Join('\n', Dialogue.Select(c => c.Text)));
            library.Import(Series, Catalog, [Catalog[1]], input);
            var path = Directory.GetFiles(root, "reference.json", SearchOption.AllDirectories).Single();
            var document = Data.Read(path);
            document["imported"]!["episode_ids"]![0] = Catalog[0].Id;
            Data.Save(path, document);
            Require(library.List(Series).Count == 0, "Tampered binding reused");
            library.Import(Series, Catalog, [Catalog[1]], input);
            document = Data.Read(path);
            document["cues"]![0]!["text"] = "replaced dialogue";
            Data.Save(path, document);
            Require(library.List(Series).Count == 0, "Tampered content reused");
            Reject(() => library.Import(Series, Catalog, [Catalog[0]], Parse(root, "short.txt", "Only a title.")));
        });
    }

    private static LocalReferenceInput Parse(string root, string file, string text)
    {
        var path = Path.Combine(root, file);
        File.WriteAllText(path, text);
        return LocalSubtitleReferences.ReadAsync(path).GetAwaiter().GetResult();
    }

    private static SubtitleAttempt Match(string cache, ISubtitleReferenceSource source, IReadOnlyList<Episode> catalog) =>
        new SubtitleMatcher(source, cache).IdentifyAsync(Dialogue, catalog, Series, new Quiet(), default).GetAwaiter().GetResult();
}
