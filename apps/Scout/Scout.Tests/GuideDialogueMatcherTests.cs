using System.Text.Json;
using System.Text.Json.Nodes;
using Scout.Core;



internal static class GuideDialogueMatcherTests
{
    public static void Run(Action<string, Action> test)
    {
        var series = new SeriesIdentity("tmdb", "123", "Expeditions");
        const string description = "The explorers repair a copper compass with amber resin. A silver gondola crosses an icy ravine to reach the velvet observatory.";
        var catalog = Enumerable.Range(1, 18).Select(i => new Episode(i, 1, i, i == 1 ? "The Long Way Home" : $"Expedition {i}",
            i == 1 ? description : "The crew gathers in the station and talks about garden insects by the river.")).ToList();
        var guide = new WikipediaGuideResult(catalog.Select(e => new WikipediaEpisodeEvidence(e.Id, e.Title, e.Overview,
            "https://en.wikipedia.org/w/index.php?oldid=823#ep" + e.Id)).ToList(), "Verified guide", 22);
        var matcher = new GuideDialogueMatcher(series, catalog, guide);
        string[] labels = ["Repair the copper compass.", "Pass the amber resin.", "Into the silver gondola!", "Across the icy ravine.", "The velvet observatory is open."];
        List<Cue> Recording(Func<int,string> line) => Enumerable.Range(0, 210).Select(i => new Cue(i*6, line(i))).ToList();
        var dialogue = Recording(i => i % 7 == 0 ? labels[i / 42] : "We are ready to go.");
        void Check(bool condition) { if (!condition) throw new Exception("Unexpected guide decision"); }

        test("Distinct guide evidence across a complete recording works without a filename, spoken episode title, subtitle file or AI", () => {
            var proof = matcher.Match(dialogue, 1260, 1320);
            Check(proof != null && proof["matches"]![0].Int("episode_id") == 1);
            var row = new JsonObject { ["full_dialogue"]=true, ["matching_method"]="episode_guide", ["duration"]=1260d,
                ["dialogue"]=new JsonObject { ["cues"]=JsonSerializer.SerializeToNode(dialogue, Data.Options) },
                ["reasoning"]=proof, ["candidates"]=new JsonArray(new JsonObject { ["episode"]=JsonSerializer.SerializeToNode(catalog[0],Data.Options) }) };
            Check(GuideDialogueMatcher.Valid(row,catalog,series));
            Check(!GuideDialogueMatcher.Valid(row,catalog,series with { Id = "124" }));
            row["reasoning"]!["matches"]![0]!["evidence"]![0]!["source_text"]="Something else.";
            Check(!GuideDialogueMatcher.Valid(row,catalog,series));
        });
        test("Repeated motifs, isolated plot recaps, abbreviated clips and omnibus runtimes stay unresolved", () => {
            Check(matcher.Match(Recording(i => i is >= 60 and < 70 ? string.Join(" ",labels) : labels[0]),1260,1320)==null);
            Check(matcher.Match(Recording(_ => "The long way home. The long way home."),1260,1320)==null);
            Check(matcher.Match(dialogue,1260,0)==null);
            Check(matcher.Match(dialogue.Select(c=>c with { Start=c.Start/2 }).ToList(),630,1320)==null);
            Check(matcher.Match(dialogue.Concat(dialogue.Select(c=>c with { Start=c.Start+1260 })).ToList(),2520,1320)==null);
        });
        test("Recurring rival titles hold a mixed recording; a recurring series phrase contained in the selected title is legitimate", () => {
            var rival = catalog.Select(e => e.Id==2 ? e with { Title="Flying Challenge" } : e).ToList();
            var disputed = Recording(i => i%9==0 && i<100 ? "Welcome to the Flying Challenge!" : i % 7 == 0 ? labels[i/42] : "Carry on.");
            var rivalGuide=new WikipediaGuideResult(rival.Select(e=>new WikipediaEpisodeEvidence(e.Id,e.Title,e.Overview,"https://en.wikipedia.org/w/index.php?oldid=823")).ToList(),"",22);
            Check(new GuideDialogueMatcher(series,rival,rivalGuide).Match(disputed,1260,1320)==null);
            var related=rival.Select(e=>e.Id==1 ? e with { Title="Flying Challenge at the Observatory" } : e).ToList();
            var relatedGuide=new WikipediaGuideResult(related.Select(e=>new WikipediaEpisodeEvidence(e.Id,e.Title,e.Overview,"https://en.wikipedia.org/w/index.php?oldid=823")).ToList(),"",22);
            Check(new GuideDialogueMatcher(series,related,relatedGuide).Match(disputed,1260,1320)!=null);
        });
        test("Guide lookup holds conflicting subtitle identities and release ranges", () => {
            Check(!GuideDialogueMatcher.CanCheck(new JsonObject { ["mapping_conflict"]=true }));
            Check(!GuideDialogueMatcher.CanCheck(new JsonObject { ["reason"]="Competing dialogue references are ambiguous." }));
            Check(GuideDialogueMatcher.MultipartLabel("An.Example.S01E01E02.Release.mkv"));
        });
    }
}
