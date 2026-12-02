namespace Scout.Core.Subtitles;

// Imported references may have no clock. Establish order using the actual
// positions of distinctive phrases in both transcripts, even for timed imports.
internal static class LocalReferenceOrder
{
    internal const string BridgeMethod = "dialogue-link-to-user-confirmed-reference";

    internal static bool Needed(MappedReference reference) =>
        reference.Archive == LocalSubtitleReferences.Revision || reference.Link?.Method == BridgeMethod;

    internal static bool Supported(TranscriptIndex recording, TranscriptIndex reference, HashSet<string> common)
    {
        var positions = recording.Phrases
            .Where(p => p.Value.Count == 1 && !common.Contains(p.Key) &&
                reference.Phrases.TryGetValue(p.Key, out var hits) && hits.Count == 1)
            .Select(p => (Recording: p.Value[0], Reference: reference.Phrases[p.Key][0]))
            .OrderBy(p => p.Recording);

        // Five-word windows overlap. Count a passage once per five source words.
        var anchors = new List<(int Recording, int Reference)>();
        foreach (var position in positions)
            if (anchors.Count == 0 || position.Recording >= anchors[^1].Recording + 5)
                anchors.Add(position);
        if (anchors.Count < 12) return false;

        // Find the longest sequence of anchors that agrees with playback order.
        // Remember predecessors to detect scenes swapped inside a single third.
        var ends = new List<int>();
        var endIndices = new List<int>();
        var previous = new int[anchors.Count];
        for (int i = 0; i < anchors.Count; i++)
        {
            int target = anchors[i].Reference;
            int slot = ends.BinarySearch(target);
            if (slot < 0) slot = ~slot;
            previous[i] = slot == 0 ? -1 : endIndices[slot - 1];
            if (slot == ends.Count)
            {
                ends.Add(target);
                endIndices.Add(i);
            }
            else
            {
                ends[slot] = target;
                endIndices[slot] = i;
            }
        }
        var retained = new bool[anchors.Count];
        for (int i = endIndices[^1]; i >= 0; i = previous[i])
            retained[i] = true;
        return ThirdsAgree(true) && ThirdsAgree(false);

        bool ThirdsAgree(bool source)
        {
            var counts = new int[3];
            var inOrder = new int[3];
            int length = source ? recording.Words.Length : reference.Words.Length;
            for (int i = 0; i < anchors.Count; i++)
            {
                int offset = source ? anchors[i].Recording : anchors[i].Reference;
                int third = 3 * offset / length;
                counts[third]++;
                if (retained[i]) inOrder[third]++;
            }
            return Enumerable.Range(0, 3).All(third => inOrder[third] >= 3 && inOrder[third] >= .8 * counts[third]);
        }
    }
}
