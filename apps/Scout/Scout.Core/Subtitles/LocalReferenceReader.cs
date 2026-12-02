using System.Net;
using System.Text.RegularExpressions;

namespace Scout.Core.Subtitles;

public sealed class LocalReferenceInput
{
    internal LocalReferenceInput(string name, List<Cue> cues, bool timed)
    {
        Name = name;
        Cues = cues.AsReadOnly();
        Timed = timed;
        ContentHash = SubtitleResult.DialogueHash(Cues);
    }

    public string Name { get; }
    public IReadOnlyList<Cue> Cues { get; }
    public bool Timed { get; }
    public string ContentHash { get; }
}

internal static class LocalReferenceReader
{
    // Bound the file before decoding or constructing a comparison index.
    private const int MaximumBytes = 2 * 1024 * 1024;
    private const int MaximumCues = 25000;
    private static readonly Regex BlankLine = new(@"\n[ \t]*\n");
    private static readonly Regex Whitespace = new(@"\s+");
    private static readonly Regex Markup = new(@"<[^>\n]*>|\{\\[^}\n]*\}|\\h", RegexOptions.NonBacktracking);
    private const string Timestamp = @"(?:(\d{1,3}):)?([0-5]\d):([0-5]\d)[.,](\d{3})";
    private static readonly Regex Timing = new(@"^" + Timestamp + @"[ \t]+-->[ \t]+" + Timestamp + @"(?:[ \t]+.*)?$", RegexOptions.CultureInvariant);

    public static async Task<LocalReferenceInput> ReadAsync(string path, CancellationToken ct)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".srt" or ".vtt" or ".txt"))
            throw new InvalidDataException("Choose an English SRT, WebVTT, or plain-text reference.");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        if (file.Length is 0 or > MaximumBytes)
            throw new InvalidDataException("The reference must contain text and be at most 2 MiB.");
        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, ct);
        var text = SubtitleText.Decode(bytes).Text.ReplaceLineEndings("\n").Trim();
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\n')))
            throw new InvalidDataException("The selected file contains binary data or invalid dialogue.");
        ct.ThrowIfCancellationRequested();
        bool timed = extension != ".txt";
        List<Cue> cues = timed ? ReadTimed(text, extension == ".vtt", ct) : ReadPlain(text, ct);
        if (cues.Count == 0) throw new InvalidDataException("No English dialogue was found in the reference.");
        return new LocalReferenceInput(Path.GetFileName(path), cues, timed);
    }

    private static List<Cue> ReadPlain(string text, CancellationToken ct)
    {
        var cues = new List<Cue>();
        foreach (var line in text.Split('\n'))
        {
            ct.ThrowIfCancellationRequested();
            if (line.Contains("-->", StringComparison.Ordinal) || line.TrimStart().StartsWith("WEBVTT", StringComparison.Ordinal))
                throw new InvalidDataException("Save timed captions as .srt or .vtt so Scout can preserve their timing.");
            // Zero is a placeholder for untimed text. Ordering comes from the lines,
            // never an estimated duration or reconstructed timestamp.
            Add(cues, 0, line);
        }
        return cues;
    }

    private static List<Cue> ReadTimed(string text, bool webVtt, CancellationToken ct)
    {
        var blocks = BlankLine.Split(text);
        if (webVtt && !Regex.IsMatch(blocks[0], @"^WEBVTT(?:[ \t\n]|$)"))
            throw new InvalidDataException("The file is missing the WebVTT header.");
        var cues = new List<Cue>();
        double lastStart = -1;
        foreach (var block in blocks.Skip(webVtt ? 1 : 0))
        {
            ct.ThrowIfCancellationRequested();
            var lines = block.Trim().Split('\n');
            if (lines[0].Length == 0) continue;
            if (webVtt && (Regex.IsMatch(lines[0], @"^NOTE(?:[ \t]|$)") || lines[0] is "STYLE" or "REGION")) continue;
            int clock = lines[0].Contains("-->", StringComparison.Ordinal) ? 0 : 1;
            if (lines.Length <= clock + 1)
                throw new InvalidDataException("A caption block has missing or invalid timing or dialogue.");
            var timestamp = Timing.Match(lines[clock].Trim());
            if (!timestamp.Success) throw new InvalidDataException("Invalid caption timestamp.");
            var groups = timestamp.Groups;
            double start = Seconds(groups, 1), end = Seconds(groups, 5);
            if (start < lastStart || end <= start) throw new InvalidDataException("Caption times must be in order with an end after each start.");
            lastStart = start;
            string dialogue = string.Join(" ", lines.Skip(clock + 1));
            if (dialogue.Contains("-->", StringComparison.Ordinal))
                throw new InvalidDataException("Caption blocks must be separated by a blank line.");
            Add(cues, start, dialogue);
        }
        return cues;
    }

    private static double Seconds(GroupCollection groups, int first)
    {
        int hours = groups[first].Success ? int.Parse(groups[first].Value) : 0;
        return hours * 3600 + int.Parse(groups[first+1].Value) * 60
            + int.Parse(groups[first+2].Value) + int.Parse(groups[first+3].Value) / 1000d;
    }

    private static void Add(List<Cue> cues, double start, string line)
    {
        string clean = Whitespace.Replace(WebUtility.HtmlDecode(Markup.Replace(line, " ")), " ").Trim();
        if (clean.Length == 0) return;
        if (cues.Count >= MaximumCues) throw new InvalidDataException("The reference contains too many dialogue cues.");
        cues.Add(new Cue(start, clean));
    }
}
