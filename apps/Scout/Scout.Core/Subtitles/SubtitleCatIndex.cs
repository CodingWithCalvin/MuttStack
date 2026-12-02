using System.Net;
using System.Text.RegularExpressions;

namespace Scout.Core.Subtitles;

// The public index marks uploads with their original language. Search hits and
// filenames are retrieval hints; neither provides a catalog episode identity.
internal static class SubtitleCatIndex {
    internal sealed record Listing(string Name, string Page, int Season);
    internal static readonly Uri Origin = new("https://www.subtitlecat.com/");
    private static readonly Regex Row = new(
        """<td\b[^>]*>\s*<a\s+href="(?<href>[^"]+)"[^>]*>(?<name>[^<>]+)</a>\s*\(translated from English\)\s*</td>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex Code = new(@"(?i)(?<![\p{L}\p{N}])(?:S(?<s>\d{1,2})[._ -]*E\d{1,3}|(?<s>\d{1,2})x\d{1,3})(?!\d)");
    private static readonly Regex Original = new(
        """translate_from_server_folder\('[a-zA-Z-]+',\s*'(?<name>[^'\r\n/\\]+-orig\.srt)',\s*'(?<folder>/subs/[0-9]+/)'\)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    internal static List<Listing> Search(string html, SeriesIdentity series, int season) {
        if (!Regex.IsMatch(html, @"(?is)<h2\b[^>]*>\s*(?:[\d,]+\s+subtitles?\s+found\b|Nothing found\s*</h2>)"))
            throw new InvalidDataException("Subtitle Cat search page unavailable.");
        var found = new List<Listing>();
        foreach (Match match in Row.Matches(html)) {
            var name = WebUtility.HtmlDecode(match.Groups["name"].Value.Trim());
            var page = WebUtility.HtmlDecode(match.Groups["href"].Value);
            if (MatchesSeries(name, series, season) && PageMatchesName(name, page, out var uri))
                found.Add(new(name, uri.AbsoluteUri, season));
        }
        return found.DistinctBy(r => r.Page).Take(100).ToList();
    }

    internal static bool MatchesSeries(string name, SeriesIdentity series, int season) {
        if (name.Length is 0 or > 350 || name.Any(char.IsControl)) return false;
        var code = Code.Match(name);
        if (!code.Success || !int.TryParse(code.Groups["s"].Value, out int number) || number != season) return false;
        string prefix = TitleMapping.Key(name[..code.Index].Replace("&", "and"));
        string expected = TitleMapping.Key(series.Name.Replace("&", "and"));
        return prefix == expected || series.Year.Length == 4 && prefix == expected + series.Year;
    }

    internal static bool PageMatchesName(string name, string page, out Uri uri) {
        uri = Origin;
        if (!Uri.TryCreate(Origin, page, out var target) || target.Scheme != "https" || target.Host != Origin.Host ||
            !target.IsDefaultPort || target.UserInfo != "" || target.Query != "" || target.Fragment != "") return false;
        var path = Uri.UnescapeDataString(target.AbsolutePath);
        if (!Regex.IsMatch(path, @"^/subs/[0-9]+/[^/\\%?#]+\.html\z") ||
            !string.Equals(path[(path.LastIndexOf('/') + 1)..], name + ".html", StringComparison.Ordinal)) return false;
        uri = target;
        return true;
    }

    internal static Uri? OriginalCaption(string html, Listing listing) {
        if (!PageMatchesName(listing.Name, listing.Page, out var page)) return null;
        if (!Regex.IsMatch(html, @"(?is)<h3\b[^>]*>\s*Original subtitles\s*</h3>"))
            throw new InvalidDataException("Subtitle Cat release page unavailable.");
        var folder = page.AbsolutePath[..(page.AbsolutePath.LastIndexOf('/') + 1)];
        foreach (Match match in Original.Matches(html)) {
            var name = WebUtility.HtmlDecode(match.Groups["name"].Value);
            if (match.Groups["folder"].Value == folder && name == listing.Name + "-orig.srt")
                return new Uri(Origin, folder + Uri.EscapeDataString(name));
        }
        return null;
    }

    internal static bool IsEnglishDialogue(IReadOnlyList<Cue> cues) {
        if (cues.Count < 20 || cues.Any(c => !double.IsFinite(c.Start) || c.Start < 0) ||
            cues.Zip(cues.Skip(1)).Any(pair => pair.First.Start > pair.Second.Start)) return false;
        var words = Regex.Matches(string.Join(" ", cues.Select(c => c.Text)).ToLowerInvariant(), @"\p{L}+")
            .Select(m => m.Value).ToHashSet();
        string[] common = ["the", "and", "you", "this", "that", "with", "what", "your", "have", "for", "from", "our", "are", "here", "get", "will"];
        return common.Count(words.Contains) >= 6;
    }
}
