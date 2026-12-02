using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using Scout.Core;
using Scout.Desktop;

static class WorkspaceTimestampDesktopTests
{
    public static void Run(MainWindow window, WorkspaceStore store)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        void Call(string method, params object[] args) =>
            typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, args);
        string Saved(RunWorkspace run) =>
            ScoutStorage.ReadText(Path.Combine(store.DirectoryFor(run), "workspace.json"));
        void Backdate(RunWorkspace run)
        {
            run.Updated = new DateTimeOffset(2021, 1, 2, 3, 4, 5, TimeSpan.Zero);
            ScoutStorage.WriteText(Path.Combine(store.DirectoryFor(run), "workspace.json"), JsonSerializer.Serialize(run));
        }
        var root = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(store.Root)!, "timestamp-sources")).FullName;
        var draft = store.CreateRun(root);
        var finished = store.CreateRun(root);
        finished.Name = "Finished timestamp fixture";
        finished.Status = "Finished";
        finished.Preview = Path.Combine(store.DirectoryFor(finished), "obsolete-preview.html");
        finished.Report = Path.Combine(store.DirectoryFor(finished), "report.json");
        Data.Save(finished.Report, new JsonObject { ["files"] = new JsonArray() });
        Backdate(draft);
        Backdate(finished);
        string draftBefore=Saved(draft), finishedBefore=Saved(finished);
        Call("OpenSavedRun", draft);
        Call("OpenSavedRun", finished);
        Call("ShowPage", "Preview");
        Call("RefreshHistory");
        Call("OpenSavedRun", draft);
        Call("OnClosing", window, new CancelEventArgs());
        if (Saved(draft) != draftBefore || Saved(finished) != finishedBefore || draft.Setup != null)
            throw new Exception("Opening a run, restoring a stale preview, refreshing history or closing rewrote a stored Scout.");
        Console.WriteLine("PASS Viewing, switching and closing Scouts preserve saved draft and finished timestamps and legacy setup.");

        var beforeEdit = DateTimeOffset.UtcNow;
        ((ComboBox)window.FindName("ShowProvider")).SelectedIndex = 1; // The legacy setup fallback was TVDB.
        var edited = store.ReadAll().Single(r => r.Id == draft.Id);
        if (edited.Setup?.MetadataProvider != "tmdb" || edited.Updated < beforeEdit || edited.Updated > DateTimeOffset.UtcNow)
            throw new Exception("User setup edit failed to save its real activity time.");
        string afterEdit = Saved(draft);
        Call("OpenSavedRun", edited);
        Call("OnClosing", window, new CancelEventArgs());
        if (Saved(draft) != afterEdit || Saved(finished) != finishedBefore)
            throw new Exception("Navigation advanced the timestamp again after a real edit.");
        Console.WriteLine("PASS A real setup edit updates its Scout once and subsequent navigation preserves the saved date.");
    }
}
