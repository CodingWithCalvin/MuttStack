using System.Windows;
using System.Windows.Controls;
using Scout.Core;
using Scout.Core.Subtitles;

namespace Scout.Desktop;

public partial class ManageReferencesWindow : Window
{
    private sealed record Entry(string Id, string Label);
    private readonly LocalSubtitleReferences library;
    private readonly SeriesIdentity series;
    private readonly Dictionary<int, Episode> episodes;
    internal List<string> RemovedReferences { get; } = [];

    public ManageReferencesWindow(LocalSubtitleReferences library, SeriesIdentity series, IReadOnlyList<Episode> catalog)
    {
        this.library = library;
        this.series = series;
        episodes = catalog.ToDictionary(episode => episode.Id);
        InitializeComponent();
        SeriesHeading.Text = series.Label;
        LoadReferences();
    }

    private void LoadReferences()
    {
        var entries = library.List(series).Select(reference =>
        {
            var labels = reference.Imported!.EpisodeIds.Select(id => episodes.TryGetValue(id, out var episode)
                ? $"{episode.Code} · {episode.Title}" : $"{series.Provider} episode ID {id}");
            return new Entry(reference.Id, $"{string.Join(" / ", labels)} — {reference.Name}");
        }).OrderBy(entry => entry.Label).ToArray();
        References.ItemsSource = entries;
        Instructions.Text = entries.Length == 0 ? "This series has no imported references."
            : "To correct a reference, remove its entry and import it again with the correct episode.";
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RemoveSelected != null) RemoveSelected.IsEnabled = References.SelectedItem != null;
    }

    private void Remove(object sender, RoutedEventArgs e)
    {
        if (References.SelectedItem is not Entry entry) return;
        try
        {
            if (library.Remove(series, entry.Id)) RemovedReferences.Add(entry.Label);
            LoadReferences();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not remove reference", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
