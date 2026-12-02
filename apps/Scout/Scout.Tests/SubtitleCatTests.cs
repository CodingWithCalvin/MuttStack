using System.Net;
using Scout.Core;
using Scout.Core.Subtitles;

static class SubtitleCatTests {
    private static readonly SeriesIdentity Series = new("tmdb", "321", "Example Show", "2020");
    private static readonly Episode[] Guide = [new(32101, 3, 12, "The Glacier"), new(32102, 7, 14, "Secret Signal")];
    private const string Name = "Example Show S07 E14 Secret Signal";
    private const string Page = "/subs/958/Example%20Show%20S07%20E14%20Secret%20Signal.html";
    private static readonly IProgress<string> Quiet = new Progress<string>();
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(send(request));
    }
    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static void Require(bool ok, string why) { if (!ok) throw new Exception(why); }
    private static SubtitleReferenceSet Load(SubtitleCatReferences provider) => provider.LoadAsync(Series, Guide, Quiet, default).GetAwaiter().GetResult();
    private static string Row(string name, string link, string lang = "English") =>
        $"<td><a href=\"{link}\">{name}</a> (translated from {lang})</td>";
    private static string Search => "<h2>5 subtitles found (we have more)</h2>" + Row(Name, Page) + Row(Name, Page) +
        Row("Similar Example Show S07 E14 Secret Signal", Page) + Row(Name, "https://unsafe.invalid/subs/958/file.html") +
        Row("Example Show 2021 S07 E14", "/subs/958/Example%20Show%202021%20S07%20E14.html") + Row(Name, Page, "French");
    private static string Srt => string.Join("\n\n", Enumerable.Range(0,160).Select(i =>
        $"{i + 1}\n{TimeSpan.FromSeconds(i * 5):hh\\:mm\\:ss},000 --> {TimeSpan.FromSeconds(i * 5 + 3):hh\\:mm\\:ss},000\nThe lost drone {i} and your friend are here with the new signal {i}."));

    public static void Run(Action<string, Action> test, string temp) {
        test("Subtitle Cat discovers original English dialogue for selected seasons and never trusts an upload's title or episode ID", () => {
            string root = Path.Combine(temp, "subtitlecat-lookup");
            int calls = 0;
            var provider = new SubtitleCatReferences(root, ["Example.Show.S07E07.mkv"], () => new Handler(request => {
                calls++;
                var uri = request.RequestUri!;
                Require(uri.Host == "www.subtitlecat.com" && request.Headers.Authorization == null, "Unexpected host or credentials");
                if (uri.AbsolutePath == "/robots.txt") return Text("User-agent: *\nAllow: /\n");
                if (uri.AbsolutePath == "/index.php") {
                    Require(Uri.UnescapeDataString(uri.Query).Contains("Example Show S07"), "Search did not focus the run's season");
                    return Text(Search);
                }
                if (uri.AbsolutePath.EndsWith(".html")) return Text("<h3>Original subtitles</h3><button onclick=\"translate_from_server_folder('en', '" + Name + "-orig.srt', '/subs/958/')\"></button>");
                Require(uri.AbsolutePath.EndsWith("-orig.srt"), "Translation was used as an original");
                return Text(Srt);
            }));
            var item = Load(provider).References.Single();
            Require(calls == 4 && item.UnverifiedReleaseTitle && item.Cues.Count == 160 && ReferenceTitles.Find(item, Guide, out _) == null,
                "Upload metadata supplied an identity");
            var offline = new SubtitleCatReferences(root, ["Season 07"], () => new Handler(_ => throw new Exception("Unexpected network on cache hit")));
            var comparison = new SubtitleMatcher(offline, root).IdentifyAsync(item.Cues, Guide, Series, Quiet, default).GetAwaiter().GetResult();
            Require(comparison.Result == null && comparison.Details.Bool("text_supported"), "Matching dialogue alone cannot validate an upload's episode label");
            Require(!SubtitleCatIndex.Search("<h2>1 subtitle found</h2>" + Row(Name, Page, "German"), Series, 7).Any(), "Translated dialogue was eligible");
            Require(!SubtitleCatIndex.PageMatchesName(Name,"https://external.invalid" + Page,out _) &&
                !SubtitleCatIndex.PageMatchesName(Name, Page.Replace("958","958%2fother"),out _) &&
                !SubtitleCatIndex.MatchesSeries("Example Show 2021 S07 E14",Series,7), "Wrong series or cross-origin link accepted");
        });
        test("Subtitle Cat defers access restrictions and malformed searches without poisoning the empty or positive cache", () => {
            string root = Path.Combine(temp, "subtitlecat-backoff");
            int calls = 0;
            var provider = new SubtitleCatReferences(root, ["Season 07"], () => new Handler(request => {
                calls++;
                if (request.RequestUri!.AbsolutePath == "/robots.txt") return Text("User-agent: *\nAllow: /");
                if (calls == 2) return Text("<html><title>Loading...</title><script>challenge</script></html>");
                return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(10)) } };
            }));
            Require(Load(provider).Note.Contains("unavailable") && calls == 2, "Challenge became a successful empty search");
            Require(Load(provider).References.Count == 0 && calls == 3, "Transient error was cached");
            Require(Load(provider).Note.Contains("paused") && calls == 3, "Provider ignored rate limiting");
            Require(!SubtitleCatReferences.PermitsLookup("User-agent: *\nDisallow: /subs/") &&
                    !SubtitleCatReferences.PermitsLookup("User-agent: Scout\nDisallow: /\nUser-agent: *\nAllow: /"), "Published disallow was ignored");
        });
        test("Subtitle Cat continues beyond its cold season budget on the next run", () => {
            var searched = new List<string>();
            var provider = new SubtitleCatReferences(Path.Combine(temp, "subtitlecat-search-budget"), handlerFactory: () => new Handler(request => {
                if (request.RequestUri!.AbsolutePath == "/robots.txt") return Text("User-agent: *\nAllow: /");
                searched.Add(Uri.UnescapeDataString(request.RequestUri.Query));
                return Text("<h2 class=\"nores__title\">Nothing found</h2>");
            }));
            var guide = Enumerable.Range(1, 13).Select(i => new Episode(i, i, 1, $"Episode {i}")).ToList();
            var first = provider.LoadAsync(Series, guide, Quiet, default).GetAwaiter().GetResult();
            Require(searched.Count == 12 && first.Note.Contains("12 new seasons"), "First search budget was not enforced");
            provider.LoadAsync(Series, guide, Quiet, default).GetAwaiter().GetResult();
            Require(searched.Count == 13 && searched[^1].Contains("S13"), "Previously searched seasons starved later seasons");
        });
    }
}
