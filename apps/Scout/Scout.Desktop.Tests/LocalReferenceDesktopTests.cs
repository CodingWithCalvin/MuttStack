using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Scout.Core;
using Scout.Core.Subtitles;
using Scout.Desktop;

internal static class LocalReferenceDesktopTests
{
    public static void Run(MainWindow window, WorkspaceStore store)
    {
        string root = Path.Combine(Path.GetDirectoryName(store.Root)!, "reference-import");
        Directory.CreateDirectory(root);
        var run = store.CreateRun(root);
        var series = new SeriesIdentity("tmdb", "99001", "Reference fixture");
        run.SeriesIdentity = series;
        run.Model = "fixture";
        run.Catalog = Path.Combine(store.DirectoryFor(run), "catalog.json");
        var guide = new[] { new Episode(101, 1, 1, "Compass"), new Episode(102, 1, 2, "Quartz", "Cross the quartz cavern."),
            new Episode(103, 1, 3, "Obsidian") };
        Data.Save(run.Catalog, new { series_identity = series, episodes = guide });
        store.Save(run);
        typeof(MainWindow).GetMethod("OpenSavedRun", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [run]);
        var import = (Button)window.FindName("ImportReferenceButton");
        Check(import.IsEnabled && ((DataGrid)window.FindName("ResultsGrid")).SelectedItem == null,
            "Imported references are available from the episode guide before any recording matches.");

        string quartz = Path.Combine(root, "S01E01.Compass.txt");
        string obsidian = Path.Combine(root, "another.txt");
        File.WriteAllLines(quartz, Enumerable.Range(0, 40).Select(i => $"The explorer maps quartz chamber {i} beneath the glacier."));
        File.WriteAllLines(obsidian, Enumerable.Range(0, 40).Select(i => $"The expedition surveys obsidian shelf {i} beside the volcano."));
        var library = new LocalSubtitleReferences(MainWindow.SubtitleCacheRoot);
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
            int index = 0;
            var batch = window.ImportReferencesAsync([quartz, obsidian], dialog =>
            {
                var choices = (ListBox)dialog.FindName("EpisodeChoices");
                var confirm = (Button)dialog.FindName("ConfirmImport");
                if (confirm.IsEnabled || choices.SelectedItems.Count != 0)
                    throw new Exception("An imported filename preselected an episode.");
                bool first = index++ == 0;
                if (first)
                {
                    choices.SelectedItems.Add(choices.Items[0]);
                    choices.SelectedItems.Add(choices.Items[2]);
                    if (confirm.IsEnabled) throw new Exception("Nonconsecutive selection was accepted.");
                    choices.UnselectAll();
                }
                ((TextBox)dialog.FindName("SearchGuide")).Text = first ? "S01E02" : "Obsidian";
                choices.SelectedIndex = 0;
                bool correct = confirm.IsEnabled && dialog.SelectedEpisodes.Single().Id == (first ? 102 : 103) &&
                    ((TextBox)dialog.FindName("DialoguePreview")).Text.Contains(first ? "quartz" : "obsidian");
                dialog.Close();
                if (!correct) throw new Exception("Reference preview or explicit episode selection failed.");
                return true;
            });
            Pump(window, batch);
            var saved = library.List(series);
            Check(index == 2 && saved.Count == 2 && saved.Single(item => item.Name == Path.GetFileName(quartz)).Imported!.EpisodeIds.SequenceEqual([102]),
                "Batch import previews each file, ignores misleading filenames, and saves the selected catalog episodes independently.");

            var manager = new ManageReferencesWindow(library, series, guide) { Owner = window };
            var rows = (ListBox)manager.FindName("References");
            rows.SelectedIndex = 0;
            var remove = (Button)manager.FindName("RemoveSelected");
            remove.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            manager.Close();
            Pump(window, window.ImportReferencesAsync([quartz], dialog => { dialog.Close(); return false; }));
            Check(library.List(series).Count == 1 && manager.RemovedReferences.Count == 1 && File.Exists(quartz) && File.Exists(obsidian),
                "Removing a reference affects one catalog binding, and cancelling an import preserves the library and input files.");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void Pump(MainWindow window, Task task)
    {
        var timeout = DateTime.UtcNow.AddSeconds(15);
        while (!task.IsCompleted && DateTime.UtcNow < timeout)
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        if (!task.IsCompleted) throw new TimeoutException("The local reference import did not finish.");
        task.GetAwaiter().GetResult();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}
