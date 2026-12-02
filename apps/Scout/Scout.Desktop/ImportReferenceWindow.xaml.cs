using System.Windows;
using System.Windows.Controls;
using Scout.Core;
using Scout.Core.Subtitles;

namespace Scout.Desktop;

public partial class ImportReferenceWindow : Window
{
    private sealed record Choice(Episode Episode)
    {
        public string Label => $"{Episode.Code} · {Episode.Title}";
    }

    private readonly Choice[] choices;
    public IReadOnlyList<Episode> SelectedEpisodes { get; private set; } = [];
    internal bool Skipped { get; private set; }

    public ImportReferenceWindow(SeriesIdentity series, IReadOnlyList<Episode> catalog, LocalReferenceInput input,
        int fileNumber = 1, int fileCount = 1)
    {
        choices = catalog.OrderBy(episode => episode.Season).ThenBy(episode => episode.Number)
            .Select(episode => new Choice(episode)).ToArray();
        InitializeComponent();
        SeriesHeading.Text = series.Label;
        ReferenceFilename.Text = fileCount == 1 ? input.Name : $"{fileNumber} of {fileCount} · {input.Name}";
        if (fileCount > 1)
        {
            SkipFile.Visibility = Visibility.Visible;
            CancelImport.Content = "Stop importing";
        }
        DialoguePreview.Text = string.Join(Environment.NewLine, input.Cues.Select(cue => cue.Text));
        EpisodeChoices.ItemsSource = choices;
        RefreshSelection();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (EpisodeChoices == null) return;
        EpisodeChoices.ItemsSource = choices.Where(choice =>
            choice.Label.Contains(SearchGuide.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshSelection();

    private void RefreshSelection()
    {
        if (ConfirmImport == null) return;
        var selected = EpisodeChoices.SelectedItems.Cast<Choice>()
            .OrderBy(choice => choice.Episode.Season).ThenBy(choice => choice.Episode.Number).ToArray();
        SelectedEpisodes = selected.Select(choice => choice.Episode).ToArray();
        ConfirmImport.IsEnabled = EpisodeRange.Valid(SelectedEpisodes);
        SelectionSummary.Text = selected.Length == 0 ? "Select the episode after reviewing the dialogue."
            : ConfirmImport.IsEnabled ? string.Join(Environment.NewLine, selected.Select(choice =>
                string.IsNullOrWhiteSpace(choice.Episode.Overview) ? choice.Label : choice.Label + " — " + choice.Episode.Overview))
            : "Choose up to four consecutive episodes from one season.";
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (EpisodeRange.Valid(SelectedEpisodes)) DialogResult = true;
    }

    private void Skip(object sender, RoutedEventArgs e)
    {
        Skipped = true;
        DialogResult = false;
    }
}
