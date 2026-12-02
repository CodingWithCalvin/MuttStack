using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Scout.Core;

public sealed record WikipediaEpisodeEvidence(int EpisodeId, string Title, string Description, string SourceUrl)
{
    public string Attribution => "English Wikipedia contributors (episode list, formatting adapted), CC BY-SA 4.0";
    public string LicenseUrl => "https://creativecommons.org/licenses/by-sa/4.0/";
}

public sealed record WikipediaGuideResult(IReadOnlyList<WikipediaEpisodeEvidence> Episodes, string Note, double? RuntimeMinutes = null)
{
    public string? RuntimeSourceUrl { get; init; }
}

/// <summary>Reads attributed plot details only after verifying the series' external ID on Wikidata.</summary>
public sealed class WikipediaEpisodeGuide(HttpClient http, string cacheRoot)
{
    const string Api = "https://en.wikipedia.org/w/api.php?";
    const string Page = "https://en.wikipedia.org/w/rest.php/v1/page/";
    const int MaxResponseBytes = 8 * 1024 * 1024;
    sealed record Cached(string Key, DateTimeOffset Expires, WikipediaGuideResult Guide);
    sealed record Article(string Title, string Item, string[] Guides);
    sealed record ArticleRow(string Title, string Plot, string Anchor);

    public async Task<WikipediaGuideResult> LoadAsync(SeriesIdentity series, IReadOnlyList<Episode> catalog, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        series.Validate();
        if (series.Name.Length > 250 || series.Name.IndexOfAny(['|', '#', '[', ']', '{', '}', '\n', '\r']) >= 0)
            return new([], "The series title cannot identify a Wikipedia article.");
        string key = CollectionResolver.Hash(JsonSerializer.Serialize(new { version = 2, series.Key, series.Name, series.Year,
            titles = catalog.OrderBy(e => e.Id).Select(e => new { e.Id, e.Title }) }));
        string path = Path.Combine(cacheRoot, "wikipedia-guides", key + ".json");
        Cached? cached = null;
        try
        {
            if (ScoutStorage.Exists(path))
                cached = Data.Read(path).Deserialize<Cached>(Data.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        if (cached?.Key != key || cached.Guide?.Episodes is null) cached = null;
        if (cached?.Expires > DateTimeOffset.UtcNow) return cached.Guide;
        try
        {
            var result = await Retrieve(series, catalog, ct);
            var expires = DateTimeOffset.UtcNow.AddDays(result.Episodes.Count > 0 ? 30 : 1);
            SaveCache(path, new Cached(key, expires, result));
            return result;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or
                                   InvalidOperationException or XmlException or OperationCanceledException)
        {
            var unavailable = cached is { Guide.Episodes.Count: > 0 }
                ? cached.Guide with { Note = "Using previously verified Wikipedia episode details while the service is unavailable." }
                : new WikipediaGuideResult([], "Wikipedia episode details are temporarily unavailable.");
            SaveCache(path, new Cached(key, DateTimeOffset.UtcNow.AddMinutes(30), unavailable));
            return unavailable;
        }
    }

    static void SaveCache(string path, Cached cached)
    {
        try { Data.Save(path, cached); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    async Task<WikipediaGuideResult> Retrieve(SeriesIdentity series, IReadOnlyList<Episode> catalog, CancellationToken ct)
    {
        var names = new List<string> { series.Name, series.Name + " (TV series)" };
        if (Regex.IsMatch(series.Year, @"^\d{4}$")) names.Add($"{series.Name} ({series.Year} TV series)");
        var listNames = names.Select(s => "List of " + s + " episodes").ToArray();
        string query = "action=query&format=json&formatversion=2&redirects=1&prop=pageprops%7Clinks&ppprop=wikibase_item" +
                       "&pllimit=max&titles=" + Uri.EscapeDataString(string.Join('|', names)) +
                       "&pltitles=" + Uri.EscapeDataString(string.Join('|', listNames));
        var pageInfo = await Get(Api + query, ct);
        var articles = pageInfo["query"].Array("pages")
            .Where(p => p.Int("ns", -1) == 0 && Regex.IsMatch(p?["pageprops"].Text("wikibase_item") ?? "", @"^Q[1-9][0-9]*$"))
            .Select(p => new Article(p.Text("title"), p!["pageprops"].Text("wikibase_item"),
                p.Array("links").Where(l => l.Int("ns", -1) == 0 && listNames.Contains(l.Text("title"), StringComparer.OrdinalIgnoreCase))
                .Select(l => l.Text("title")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray())).ToArray();
        if (articles.Length == 0) return new([], "No Wikipedia series article with a Wikidata identity was found.");

        string property = series.Provider switch { "tmdb" => "P4983", "tvdb" => "P4835", "tvmaze" => "P8600", _ => throw new InvalidDataException() };
        string items = Uri.EscapeDataString(string.Join('|', articles.Select(a => a.Item).Distinct()));
        var wiki = await Get($"https://www.wikidata.org/w/api.php?action=wbgetentities&format=json&props=claims&ids={items}", ct);
        JsonNode? Claims(Article article) => wiki["entities"]?[article.Item]?["claims"];
        var verified = articles.Where(a => Claims(a).Array(property)
            .Where(c => c.Text("rank") != "deprecated").Select(c => c?["mainsnak"]?["datavalue"].Text("value"))
            .Distinct().SequenceEqual([series.Id])).ToArray();
        if (verified.Length != 1) return new([], "Wikipedia's series identity could not be uniquely verified against the selected catalog.");
        var article = verified[0];
        if (article.Guides.Length > 1) return new([], "The verified series links to multiple episode guides.");
        string guideTitle = article.Guides.SingleOrDefault() ?? article.Title;
        var page = await Get(Page + Uri.EscapeDataString(guideTitle.Replace(' ', '_')) + "/with_html", ct);
        if (page.Text("title") != guideTitle || page["latest"].Int("id") <= 0 ||
            !page["license"].Text("url").StartsWith("https://creativecommons.org/licenses/by-sa/4.0/", StringComparison.Ordinal))
            return new([], "The English Wikipedia episode guide revision or license could not be verified.");
        int revision = page["latest"].Int("id");
        var document = ParseHtml(page.Text("html"));
        var rows = Rows(document).ToLookup(r => TitleKey(r.Title));
        var primary = catalog.ToLookup(e => TitleKey(e.Title));
        var results = new List<WikipediaEpisodeEvidence>();
        foreach (var group in primary)
        {
            if (group.Key.Length == 0 || group.Count() != 1) continue;
            var matches = rows[group.Key].ToArray();
            if (matches.Length != 1 || matches[0].Plot.Length is < 60 or > 12000) continue;
            var row = matches[0];
            string source = $"https://en.wikipedia.org/w/index.php?oldid={revision}";
            if (row.Anchor.Length > 0) source += "#" + Uri.EscapeDataString(row.Anchor);
            results.Add(new(group.Single().Id, group.Single().Title, row.Plot, source));
        }
        double? runtime = Duration(Claims(article).Array("P2047"));
        string? runtimeSource = runtime.HasValue ? $"https://www.wikidata.org/wiki/{article.Item}#P2047" : null;
        if (results.Count > 0 && runtime is null)
        {
            try
            {
                // Fetch only the verified series infobox when Wikidata does not state a standard duration.
                var metadata = guideTitle == article.Title ? page :
                    await Get(Page + Uri.EscapeDataString(article.Title.Replace(' ', '_')) + "/with_html", ct);
                if (metadata.Text("title") == article.Title && metadata["latest"].Int("id") > 0)
                {
                    runtime = InfoboxRuntime(metadata == page ? document : ParseHtml(metadata.Text("html")));
                    if (runtime.HasValue) runtimeSource = $"https://en.wikipedia.org/w/index.php?oldid={metadata["latest"].Int("id")}";
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or XmlException or OperationCanceledException) { }
        }
        return new(results, $"{results.Count} of {catalog.Count} catalog episodes have title-linked English Wikipedia plot details.", runtime)
        { RuntimeSourceUrl = runtimeSource };
    }

    async Task<JsonObject> Get(string url, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("MuttStackScout/1.0 (+https://github.com/CodingWithCalvin/MuttStack)");
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, deadline.Token);
        var obj = JsonNode.Parse(await response.Content.ReadAsStringAsync(deadline.Token))?.AsObject() ?? throw new InvalidDataException();
        if (obj.ContainsKey("error")) throw new InvalidDataException("Wikimedia API error.");
        return obj;
    }

    static XDocument ParseHtml(string html)
    {
        using var reader = XmlReader.Create(new StringReader(html), new() { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = MaxResponseBytes });
        return XDocument.Load(reader);
    }

    static bool HasClass(XElement element, string name) =>
        ((string?)element.Attribute("class") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(name);

    static IEnumerable<ArticleRow> Rows(XDocument document)
    {
        foreach (var row in document.Descendants().Where(e => e.Name.LocalName == "tr" && HasClass(e, "vevent")))
        {
            var summary = row.Elements().Where(e => e.Name.LocalName == "td" && HasClass(e, "summary")).ToArray();
            if (summary.Length != 1) continue;
            string title = Plain(summary[0]).Trim(' ', '"', '“', '”');
            var next = row.ElementsAfterSelf().FirstOrDefault();
            var cells = next is not null && next.Name.LocalName == "tr" && HasClass(next, "expand-child")
                ? next.Elements().Where(e => e.Name.LocalName == "td" && HasClass(e, "description")).ToArray() : [];
            // Keep even an empty plot in the title count. A duplicate with a blank summary is still ambiguous.
            string plot = cells.Length == 1 ? Plain(cells[0]) : "";
            string anchor = row.Elements().FirstOrDefault(e => e.Name.LocalName == "th")?.Attribute("id")?.Value ?? "";
            yield return new(title, plot, anchor);
        }
    }

    static string TitleKey(string title) =>
        DescriptionMapping.Key(Regex.Replace(title.Trim(), @"^the\s+", "", RegexOptions.IgnoreCase));

    static string Plain(XElement element)
    {
        var text = new System.Text.StringBuilder();
        void Add(XNode node)
        {
            if (node is XText value) { text.Append(value.Value); return; }
            if (node is not XElement tag || tag.Name.LocalName is "script" or "style" or "sup") return;
            bool block = tag.Name.LocalName is "br" or "hr" or "p" or "div" or "li" or "ul";
            if (block) text.Append(' ');
            foreach (var child in tag.Nodes()) Add(child);
            if (block) text.Append(' ');
        }
        Add(element);
        return Regex.Replace(text.ToString(), @"\s+", " ").Trim();
    }

    static double? Duration(JsonArray claims)
    {
        var possible = claims.Where(c => c.Text("rank") != "deprecated").ToArray();
        if (possible.Length == 0) return null;
        var durations = new HashSet<double>();
        foreach (var claim in possible)
        {
            if (claim?["qualifiers"] is JsonObject { Count: > 0 }) return null;
            var value = claim?["mainsnak"]?["datavalue"]?["value"];
            if (value is not JsonObject || value.Text("unit").Split('/').Last() != "Q7727" ||
                !double.TryParse(value.Text("amount"), NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes) || !double.IsFinite(minutes) || minutes is < 1 or > 240 ||
                new[] { "lowerBound", "upperBound" }.Any(k => value[k] is not null && value.Text(k) != value.Text("amount"))) return null;
            durations.Add(minutes);
        }
        return durations.Count == 1 ? durations.Single() : null;
    }

    static double? InfoboxRuntime(XDocument doc)
    {
        var boxes = doc.Descendants().Where(e => e.Name.LocalName == "table" && HasClass(e, "infobox")).ToArray();
        if (boxes.Length != 1) return null;
        var labels = boxes[0].Descendants().Where(e => e.Name.LocalName == "th" && Plain(e) is "Running time" or "Runtime").ToArray();
        if (labels.Length != 1 || labels[0].ElementsAfterSelf().FirstOrDefault() is not {} cell) return null;
        var match = Regex.Match(Plain(cell), @"^(?<minutes>\d{1,3})\s*(?:minutes?|mins?)\.?(?:\s+\d{1,3}\s*(?:minutes?|mins?)\.?\s*\((?:specials?|pilots?|special episodes?)\))*$", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups["minutes"].Value, out int n) && n is >= 1 and <= 240 ? n : null;
    }
}
