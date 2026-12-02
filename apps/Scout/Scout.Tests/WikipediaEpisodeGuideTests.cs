using System.Net;
using System.Text.Json;
using Scout.Core;

static class WikipediaEpisodeGuideTests
{
    const string Main = "Example Show";
    const string Guide = "List of Example Show episodes";
    const string SeriesHtml = "<html><table class='infobox'><tr><th>Running time</th><td>22 minutes<br/>44 minutes (specials)</td></tr></table></html>";
    const string First = "The night watch catches a runaway snowplow. <strong>The team</strong> collects diesel boots and a warning bell.<sup>do not include this citation</sup>";
    static string Row(string title, string anchor, string plot) =>
        $"<tr class='vevent module-episode-list-row'><th id='{anchor}'>4</th><td class='summary'>&quot;{title}&quot;</td></tr>" +
        (plot.Length == 0 ? "" : $"<tr class='expand-child'><td class='description'><div>{plot}</div></td></tr>");
    static string Html(params string[] rows) => "<html><table><tbody>" + string.Concat(rows) + "</tbody></table></html>";
    static readonly SeriesIdentity Series = new("tmdb", "701", Main, "2021");
    static readonly Episode[] Catalog = [new(50, 8, 12, "The Night Watch"), new(51, 1, 2, "Mirror Lake"), new(52, 2, 3, "Field Glass"),
        new(53, 7, 4, "The Field Glass"), new(54, 8, 8, "The Empty")];

    public static void Run(Action<string, Action> test)
    {
        test("Wikipedia verifies the external series ID, maps titles across numbering, and caches attributed plot details", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "scout-wiki-" + Guid.NewGuid().ToString("N"));
            using var handler = new Handler();
            using var http = new HttpClient(handler);
            var provider = new WikipediaEpisodeGuide(http, root);
            var result = provider.LoadAsync(Series, Catalog, default).GetAwaiter().GetResult();
            var supported = result.Episodes.Single();
            Check(handler.Requests == 4 && result.RuntimeMinutes == 22 && supported.EpisodeId == 50);
            Check(supported.Description.Contains("team collects") && !supported.Description.Contains("citation"));
            Check(supported.SourceUrl == "https://en.wikipedia.org/w/index.php?oldid=7731#ep4" && supported.Attribution.Contains("CC BY-SA"));
            handler.Status = HttpStatusCode.ServiceUnavailable;
            var cached = new WikipediaEpisodeGuide(http, root).LoadAsync(Series, Catalog, default).GetAwaiter().GetResult();
            Check(cached.Episodes.Count == 1 && cached.RuntimeMinutes == 22 && handler.Requests == 4);
        });
        test("Wikipedia abstains for conflicting Wikidata claims and ignores ambiguous external episode rows", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "scout-wiki-" + Guid.NewGuid().ToString("N"));
            using var handler = new Handler { Claims = ["701", "199"] };
            using var http = new HttpClient(handler);
            var guide = new WikipediaEpisodeGuide(http, root).LoadAsync(Series, Catalog, default).GetAwaiter().GetResult();
            Check(guide.Episodes.Count == 0 && handler.Requests == 2);
            handler.Claims = ["701"];
            handler.EpisodeHtml = Html(Row("Night Watch", "ep4", First), Row("The Night Watch", "ep9", ""));
            var changed = new WikipediaEpisodeGuide(http, root).LoadAsync(Series, [.. Catalog, new(99, 1, 1, "A fresh catalog")], default).GetAwaiter().GetResult();
            Check(changed.Episodes.Count == 0 && handler.Requests == 5);
        });
        test("Wikipedia never carries missing plots into the next table and refuses ambiguous standard runtimes", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "scout-wiki-" + Guid.NewGuid().ToString("N"));
            using var handler = new Handler { SeriesPage = SeriesHtml.Replace("44 minutes (specials)", "48 minutes (seasons 4–6)") };
            using var http = new HttpClient(handler);
            var provider = new WikipediaEpisodeGuide(http, root);
            var result = provider.LoadAsync(Series, Catalog, default).GetAwaiter().GetResult();
            Check(result.Episodes.Count == 1 && result.RuntimeMinutes is null);
            handler.Status = HttpStatusCode.ServiceUnavailable;
            var missing = provider.LoadAsync(Series with { Id = "998" }, Catalog, default).GetAwaiter().GetResult();
            Check(missing.Episodes.Count == 0 && missing.Note.Contains("unavailable"));
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            try { provider.LoadAsync(Series, Catalog, stopped.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { return; }
            throw new Exception("Cancellation must always propagate, including a cached guide.");
        });
    }

    static void Check(bool condition)
    {
        if (!condition) throw new Exception("Unexpected Wikipedia guide evidence.");
    }

    sealed class Handler : HttpMessageHandler
    {
        public string[] Claims { get; set; } = ["701"];
        public string EpisodeHtml { get; set; } = Html(Row("Night Watch", "ep4", First), Row("Field Glass", "ep5", First),
            Row("Empty", "ep7", ""), Row("Mirror Lake", "ep8", ""), Row("Unrelated", "ep9", First));
        public string SeriesPage { get; set; } = SeriesHtml;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Requests++;
            var uri = req.RequestUri!;
            Check(req.Headers.UserAgent.ToString().Contains("MuttStackScout") && req.Headers.Authorization is null);
            if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
            object body;
            if (uri.Host == "www.wikidata.org")
                body = new { entities = new { Q101 = new { claims = new { P4983 = Claims.Select(value => new { rank = "normal", mainsnak = new { datavalue = new { value } } }) } } } };
            else if (uri.Host == "en.wikipedia.org" && uri.AbsolutePath == "/w/api.php")
                body = new { query = new { pages = new[] { new { ns = 0, title = Main, pageprops = new { wikibase_item = "Q101" }, links = new[] { new { ns = 0, title = Guide } } } } } };
            else if (uri.Host == "en.wikipedia.org" && uri.AbsolutePath.EndsWith("/with_html"))
            {
                bool externalGuide = uri.AbsolutePath.Contains("/List_of_");
                body = new { title = externalGuide ? Guide : Main, latest = new { id = 7731 }, license = new { url = "https://creativecommons.org/licenses/by-sa/4.0/" }, html = externalGuide ? EpisodeHtml : SeriesPage };
            }
            else throw new Exception("Unexpected source " + uri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) });
        }
    }
}
