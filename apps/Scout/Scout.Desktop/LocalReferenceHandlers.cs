using System.IO;
using System.Windows;
using Microsoft.Win32;
using Scout.Core;
using Scout.Core.Subtitles;

namespace Scout.Desktop;

public partial class MainWindow
{
    private bool importingReferences;
    internal static string SubtitleCacheRoot => Path.Combine(
        Environment.GetEnvironmentVariable("SCOUT_SETTINGS") ?? Path.Combine(SettingsStore.DefaultDirectory, "UI-Trial"),
        "SubtitleCache");

    private void ManageReferences(object sender, RoutedEventArgs e)
    {
        if (operation != null || importingReferences || workspace?.SeriesIdentity is not { } series) return;
        try
        {
            var catalog = ScoutStorage.Exists(catalogPath) ? SavedGuide.Episodes(catalogPath, series) : [];
            var dialog = new ManageReferencesWindow(new LocalSubtitleReferences(SubtitleCacheRoot), series, catalog) { Owner = this };
            dialog.ShowDialog();
            foreach (var label in dialog.RemovedReferences) RecordEvent($"Removed imported reference for {label}.");
            if (dialog.RemovedReferences.Count > 0) Status.Text = "Removed the selected references. Choose Reanalyze Scout to revisit previous matches in the source folder.";
        }
        catch (Exception ex) { Error(ex); }
    }

    private async void ImportReference(object sender, RoutedEventArgs e)
    {
        if (operation != null || workspace?.SeriesIdentity == null) return;
        var picker = new OpenFileDialog
        {
            Title = "Choose English subtitles or transcripts",
            Multiselect = true,
            Filter = "Subtitles and transcripts (*.srt, *.vtt, *.txt)|*.srt;*.vtt;*.txt"
        };
        if (picker.ShowDialog(this) != true) return;

        try { await ImportReferencesAsync(picker.FileNames, dialog => dialog.ShowDialog()); }
        catch (Exception ex) { Error(ex); }
    }

    internal async Task ImportReferencesAsync(IReadOnlyList<string> paths, Func<ImportReferenceWindow, bool?> confirm)
    {
        var run = workspace;
        var series = run?.SeriesIdentity;
        if (run == null || series == null || operation != null || importingReferences) return;
        var savedCatalog = catalogPath;
        var library = new LocalSubtitleReferences(SubtitleCacheRoot);
        bool StillSelected() => IsLoaded && !Dispatcher.HasShutdownStarted && workspace?.Id == run.Id && workspace.SeriesIdentity?.Key == series.Key &&
            operation == null && savedCatalog == catalogPath;
        int saved = 0;
        var errors = new List<string>();
        importingReferences = true;
        RefreshScoutActions();
        try
        {
            IReadOnlyList<Episode> catalog;
            if (ScoutStorage.Exists(savedCatalog))
            {
                catalog = SavedGuide.Episodes(savedCatalog, series);
            }
            else
            {
                Status.Text = $"Loading the {series.Provider.ToUpperInvariant()} episode guide for {series.Name}…";
                using var http = MetadataHttp();
                catalog = await CatalogClient(http, series.Provider).EpisodesAsync(series.Id, CancellationToken.None);
                if (!StillSelected()) return;
                if (catalog.Count == 0) throw new InvalidDataException("The selected series has no catalog episodes.");
                var guidePath = Path.Combine(workspaces.DirectoryFor(run), "catalog.json");
                Data.Save(guidePath, new { series_identity = series, episodes = catalog });
                catalogPath = savedCatalog = workspaces.SaveCatalog(run, guidePath);
                GuideStatus.Text = "Saved with this Scout.";
                Status.Text = $"Loaded the episode guide for {series.Name}.";
            }
            for (int i = 0; i < paths.Count; i++)
            {
                try
                {
                    var input = await LocalSubtitleReferences.ReadAsync(paths[i]);
                    if (!StillSelected()) return;
                    var dialog = new ImportReferenceWindow(series, catalog, input, i + 1, paths.Count) { Owner = this };
                    if (confirm(dialog) != true)
                    {
                        if (dialog.Skipped) continue;
                        break;
                    }
                    var episodes = dialog.SelectedEpisodes;
                    library.Import(series, catalog, episodes, input);
                    saved++;
                    var labels = string.Join(" / ", episodes.Select(episode => $"{episode.Code} · {episode.Title}"));
                    RecordEvent($"Imported {input.Name} as a reference for {series.Name} · {labels}.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
                {
                    errors.Add($"{Path.GetFileName(paths[i])} — {ex.Message}");
                }
            }
            if (!StillSelected()) return;
            if (saved > 0)
            {
                string next = !appSettings.UseSubtitleMatching ? "Enable subtitle matching in Settings to use these references."
                    : nextStep == "review" || ReviewIssuesButton.Visibility == Visibility.Visible ? "Choose Review issues to check unresolved recordings."
                    : "Scout will compare these references on the next subtitle pass.";
                Status.Text = $"Saved {saved} subtitle reference(s) for {series.Name}. {next}";
            }
            if (errors.Count > 0)
                throw new InvalidDataException("Could not import the following references:" + Environment.NewLine +
                    string.Join(Environment.NewLine, errors));
        }
        finally
        {
            importingReferences = false;
            RefreshScoutActions();
        }
    }
}
