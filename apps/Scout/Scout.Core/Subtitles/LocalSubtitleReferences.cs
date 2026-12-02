using System.Text.Json;

namespace Scout.Core.Subtitles;

public sealed record ImportedReferenceIdentity(string SeriesKey, int[] EpisodeIds, string ContentHash, bool Timed);

/// <summary>Series-scoped reference files whose provider identity was explicitly selected by the user.</summary>
public sealed class LocalSubtitleReferences(string cacheRoot) : ISubtitleReferenceSource
{
    internal const string Revision = "local-english-references-v1";
    const string Document = "reference.json";

    public static Task<LocalReferenceInput> ReadAsync(string path, CancellationToken ct = default) =>
        LocalReferenceReader.ReadAsync(path, ct);

    public void Import(SeriesIdentity series, IReadOnlyList<Episode> catalog, IReadOnlyList<Episode> confirmedEpisodes, LocalReferenceInput input)
    {
        series.Validate();
        EpisodeRange.Require(confirmedEpisodes);
        foreach (var selected in confirmedEpisodes)
        {
            if (selected.Id <= 0 || !catalog.Any(e => e.Id == selected.Id && e.Code == selected.Code && e.Title == selected.Title))
                throw new InvalidDataException("Choose the episode from this series' current catalog.");
        }

        var mapping = new ImportedReferenceIdentity(series.Key, confirmedEpisodes.Select(e => e.Id).ToArray(), input.ContentHash, input.Timed);
        string id = ReferenceId(mapping);
        var reference = new SubtitleReference(id, input.Name, "Imported English reference", Revision, confirmedEpisodes[0].Season, input.Cues.ToList())
        {
            Imported = mapping
        };
        var checkedReference = ReferenceValidation.Check([reference], catalog);
        if (checkedReference.Rejected.Count > 0)
            throw new InvalidDataException("Unusable English reference: " + checkedReference.Rejected[0].Reason + ".");
        var index = TranscriptComparison.Index(input.Cues);
        if (!ReferenceMatcher.Strong(TranscriptComparison.Compare(index, index, [])))
            throw new InvalidDataException("This reference needs more distinctive English dialogue to support a subtitle comparison.");

        // Every binding has its own atomic document. Separate imports cannot lose
        // each other's updates. Conflicting bindings remain visible to the matcher.
        Data.Save(Path.Combine(SeriesRoot(series), id, Document), reference);
    }

    public Task<SubtitleReferenceSet> LoadAsync(SeriesIdentity series, IReadOnlyList<Episode> catalog, IProgress<string> progress, CancellationToken ct)
    {
        var references = ReadSaved(series, ct, out int rejected);
        string note = $"{references.Count} imported English reference(s) for this series.";
        if (rejected > 0) note += $" {rejected} invalid saved import(s) ignored.";
        return Task.FromResult(new SubtitleReferenceSet(series, references, note));
    }

    public IReadOnlyList<SubtitleReference> List(SeriesIdentity series, CancellationToken ct = default) =>
        ReadSaved(series, ct, out _);

    public bool Remove(SeriesIdentity series, string referenceId)
    {
        series.Validate();
        if (referenceId.Length != 64 || !referenceId.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("Invalid local reference ID.", nameof(referenceId));
        var path = Path.Combine(SeriesRoot(series), referenceId, Document);
        if (!ScoutStorage.Exists(path) || Data.Read(path).Bool("removed")) return false;
        // Both loose-file and SQLite writes atomically replace one document.
        // Re-importing can restore this binding without changing any other choice.
        Data.Save(path, new { removed = true });
        return true;
    }

    private List<SubtitleReference> ReadSaved(SeriesIdentity series, CancellationToken ct, out int rejected)
    {
        series.Validate();
        ct.ThrowIfCancellationRequested();
        var references = new List<SubtitleReference>();
        rejected = 0;
        string root = SeriesRoot(series);
        foreach (var path in ScoutStorage.List(root, Document).Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var document = Data.Read(path);
                if (document.Bool("removed")) continue;
                var reference = document.Deserialize<SubtitleReference>(Data.Options);
                if (reference?.Imported is not {} mapping || mapping.SeriesKey != series.Key || !ValidBinding(reference) ||
                    !Path.GetFullPath(path).Equals(Path.Combine(root, reference.Id, Document), StringComparison.OrdinalIgnoreCase))
                {
                    rejected++;
                    continue;
                }
                references.Add(reference);
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                rejected++;
            }
        }
        return references;
    }

    internal static ProviderLink? FindIdentity(SubtitleReference reference, IReadOnlyList<Episode> catalog, out bool conflict)
    {
        conflict = true;
        if (!ValidBinding(reference)) return null;
        var mapping = reference.Imported!;
        var episodes = new List<Episode>();
        foreach (int id in mapping.EpisodeIds)
        {
            var episode = catalog.FirstOrDefault(e => e.Id == id);
            if (episode is null) return null;
            episodes.Add(episode);
        }
        if (!EpisodeRange.Valid(episodes)) return null;
        conflict = false;
        return new ProviderLink(episodes.ToArray(), "user-confirmed-imported-reference", true, [reference.Id]);
    }

    private string SeriesRoot(SeriesIdentity series) =>
        Path.GetFullPath(Path.Combine(cacheRoot, Revision, CollectionResolver.Hash(series.Key)));

    private static bool ValidBinding(SubtitleReference reference)
    {
        var mapping = reference.Imported;
        if (mapping?.EpisodeIds is not { Length: >= 1 and <= EpisodeRange.Maximum } || reference.Archive != Revision ||
            string.IsNullOrWhiteSpace(mapping.SeriesKey) || string.IsNullOrWhiteSpace(reference.Name) ||
            mapping.EpisodeIds.Any(id => id <= 0) || mapping.EpisodeIds.Distinct().Count() != mapping.EpisodeIds.Length ||
            reference.Cues is not { Count: > 0 } || reference.Cues.Any(c => c is null || !double.IsFinite(c.Start) || c.Start < 0 ||
                (!mapping.Timed && c.Start != 0) || string.IsNullOrWhiteSpace(c.Text))) return false;
        return mapping.ContentHash == SubtitleResult.DialogueHash(reference.Cues) && reference.Id == ReferenceId(mapping);
    }

    private static string ReferenceId(ImportedReferenceIdentity mapping) =>
        CollectionResolver.Hash(Revision + ":" + JsonSerializer.Serialize(mapping, Data.Options));
}
