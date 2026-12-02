using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Scout.Core;
using Scout.Desktop;

static class HistoryOrderDesktopTests {
    public static void Run(string temp) {
        string previousRoot = Environment.GetEnvironmentVariable("SCOUT_WORKSPACES")!;
        var store = new WorkspaceStore(Path.Combine(temp, "history-order", "runs"));
        var database = new ScoutDatabase(Path.Combine(temp, "history-order", "private.db"));
        ScoutStorage.Register(store.Root, database);
        Environment.SetEnvironmentVariable("SCOUT_WORKSPACES", store.Root);
        var tied = new DateTimeOffset(2024, 5, 31, 12, 30, 0, TimeSpan.Zero);

        RunWorkspace Seed(char digit, string name, DateTimeOffset? modified) {
            var workspace = new RunWorkspace {
                Id = new string(digit, 32), Library = temp, Name = name, Status = "Draft",
                DestinationMode = "default", Setup = new ScoutSetup { Query = name }
            };
            var document = JsonSerializer.SerializeToNode(workspace)!.AsObject();
            if (modified.HasValue) document["Updated"] = modified.Value;
            else document.Remove("Updated");
            Data.Save(Path.Combine(store.DirectoryFor(workspace), "workspace.json"), document);
            return workspace;
        }

        MainWindow? window = null;
        try {
            var second = Seed('2', "Second tied Scout", tied);
            var oldest = Seed('4', "Legacy Scout", null);
            var first = Seed('1', "First tied Scout", tied);
            var older = Seed('3', "Older Scout", tied.AddDays(-1));
            window = new MainWindow { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            var history = (ListBox)window.FindName("HistoryList");
            var filter = (CheckBox)window.FindName("ShowArchivedScouts");
            string[] initialOrder = [first.Id, second.Id, older.Id, oldest.Id];

            string[] Order() => history.Items.Cast<RunWorkspace>().Select(run => run.Id).ToArray();
            RunWorkspace Row(string id) => history.Items.Cast<RunWorkspace>().Single(item => item.Id == id);
            void Check(bool correct, string message) { if (!correct) throw new Exception(message); }
            Check(Order().SequenceEqual(initialOrder) && Row(oldest.Id).Updated == default &&
                Row(oldest.Id).Label.Contains("Date unknown"), "Startup must order saved runs by last update, keep ties stable and leave undated history last.");
            var timestamps = history.Items.Cast<RunWorkspace>().ToDictionary(run => run.Id, run => run.Updated);
            foreach (var id in new[] { oldest.Id, second.Id, older.Id, first.Id }) {
                history.SelectedItem = Row(id);
                filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(((RunWorkspace?)history.SelectedItem)?.Id == id && Order().SequenceEqual(initialOrder) &&
                    history.Items.Cast<RunWorkspace>().All(run => run.Updated == timestamps[run.Id]),
                    "Browsing history and refreshing it must preserve the selected Scout, order and original timestamps.");
            }
            var changed = store.ReadAll().Single(run => run.Id == older.Id);
            changed.Name = "Edited Scout";
            store.Save(changed);
            filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(Order().SequenceEqual(new[] { older.Id, first.Id, second.Id, oldest.Id }) &&
                ((RunWorkspace?)history.SelectedItem)?.Id == first.Id && Row(older.Id).Updated > tied,
                "A genuine edit must move its Scout to the top and keep the currently viewed Scout selected.");
            Console.WriteLine("PASS Startup and browsing preserve history order, equal timestamps, legacy undated rows and selection; a genuine edit advances only the edited Scout.");
        } finally {
            window?.Close();
            Environment.SetEnvironmentVariable("SCOUT_WORKSPACES", previousRoot);
            ScoutStorage.Unregister(store.Root);
        }
    }
}
