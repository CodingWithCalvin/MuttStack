using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Scout.Core;
using Scout.Desktop;

static class FinishScoutDesktopTests {
 public static void Run(MainWindow window,WorkspaceStore store) {
  const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
  object? Call(string name,params object[] args)=>typeof(MainWindow).GetMethod(name,flags)!.Invoke(window,args);
  void Set(string name,object? value)=>typeof(MainWindow).GetField(name,flags)!.SetValue(window,value);
  T C<T>(string name)=>(T)window.FindName(name);
  void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
  void Click(string name)=>C<Button>(name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
  string SavedRun(RunWorkspace run)=>ScoutStorage.ReadText(Path.Combine(store.DirectoryFor(run),"workspace.json"));
  var root=Path.Combine(Path.GetDirectoryName(store.Root)!,"finish-media");Directory.CreateDirectory(root);
  var source=Path.Combine(root,"held.mkv");File.WriteAllText(source,"unchanged held recording");
  var run=store.CreateRun(root);run.Name="Held Scout";run.Status="Ready for review";run.Model="fixture";run.SelectedFiles=[source];run.DestinationMode="source";
  run.Report=Path.Combine(store.DirectoryFor(run),"report.json");
  Data.Save(run.Report,new JsonObject{["files"]=new JsonArray(new JsonObject{["path"]=source,["candidates"]=new JsonArray(),["reasoning"]=new JsonObject{["summary"]="Identity remains unresolved"}})});
  store.Save(run);var reportBefore=ScoutStorage.ReadText(run.Report);
  var other=store.CreateRun(root);other.Name="Other Scout";store.Save(other);var otherBefore=SavedRun(other);
  int prompts=0;string confirmation="";
  window.FinishConfirmationOverride=message=>{prompts++;confirmation=message;return false;};
  try {
   C<CheckBox>("ShowArchivedScouts").IsChecked=false;
   Call("OpenSavedRun",run);
   Check(C<Button>("NextStepButton").Content.Equals("Review issues")&&C<Button>("FinishScoutButton").IsVisible&&C<Button>("FinishScoutButton").IsEnabled&&C<Button>("FinishScoutButton").Content.Equals("Finish and Archive Scout")&&run.Preview==""&&!run.Archived,
    "An unresolved Scout offers Finish and Archive Scout alongside Review issues without requiring a preview");
   var beforeCancel=SavedRun(run);Click("FinishScoutButton");
   Check(prompts==1&&SavedRun(run)==beforeCancel&&run.Status=="Ready for review"&&!run.Archived&&confirmation.Contains("Show archived")&&confirmation.Contains("pending moves stay as they are"),
    "Declining finish keeps the Scout in active history and the confirmation explains draft moves and archive access");
   window.FinishConfirmationOverride=message=>{prompts++;return true;};
   Click("FinishScoutButton");var finished=store.ReadAll(includeArchived:true).Single(s=>s.Id==run.Id);
   Check(finished.Status=="Finished"&&finished.Archived&&finished.Events.Last().Contains("finished and archived")&&finished.SelectedFiles.SequenceEqual(run.SelectedFiles)&&
    store.ReadAll().All(s=>s.Id!=run.Id)&&!C<ListBox>("HistoryList").Items.Cast<RunWorkspace>().Any(s=>s.Id==run.Id),
    "Confirmed finish archives the selected Scout, removes it from active history and retains its selected files");
   Check(ScoutStorage.ReadText(run.Report)==reportBefore&&File.ReadAllText(source)=="unchanged held recording"&&Directory.GetFiles(root).SequenceEqual(new[]{source})&&SavedRun(other)==otherBefore,
    "Finishing changes no saved matches, media paths, media contents or other Scouts");
   C<CheckBox>("ShowArchivedScouts").IsChecked=true;Call("RefreshHistory");
   Check(C<ListBox>("HistoryList").Items.Cast<RunWorkspace>().Any(s=>s.Id==finished.Id&&s.Archived&&s.Status=="Finished"),
    "Show archived reveals the completed Scout with its finished status");
   Call("OpenSavedRun",finished);
   Check(C<Button>("NextStepButton").Content.Equals("New Scout")&&C<Button>("FinishScoutButton").Visibility==Visibility.Collapsed&&C<Button>("ReviewIssuesButton").IsVisible&&C<Button>("ReanalyzeButton").IsVisible,
    "Reopening a finished Scout keeps it finished while retaining Review issues and Reanalyze Scout");
   var beforeRepeat=SavedRun(finished);Call("FinishWorkspace",new Button(),new RoutedEventArgs());
   Check(prompts==2&&SavedRun(finished)==beforeRepeat,"A finished Scout cannot be finished repeatedly");
   Call("ArchiveHistoryScout",new MenuItem{DataContext=finished},new RoutedEventArgs());
   Check(store.ReadAll().Single(s=>s.Id==run.Id).Status=="Finished"&&!finished.Archived,
    "Restore from archive returns a user-finished Scout to active history with its completion status intact");
   using(var operation=new CancellationTokenSource()) {
    finished.Status="Ready for review";store.Save(finished);Set("operation",operation);Call("RefreshScoutActions");
    var beforeBusy=SavedRun(finished);Call("FinishWorkspace",new Button(),new RoutedEventArgs());
    Check(C<Button>("FinishScoutButton").Visibility==Visibility.Collapsed&&SavedRun(finished)==beforeBusy&&prompts==2,
     "An active operation cannot be finished even through a direct action");
    Set("operation",null);
   }
   foreach(var status in new[]{"Draft","Running","Queued"}) {
    finished.Status=status;store.Save(finished);Call("RefreshScoutActions");var beforeBlocked=SavedRun(finished);
    Call("FinishWorkspace",new Button(),new RoutedEventArgs());
    Check(C<Button>("FinishScoutButton").Visibility==Visibility.Collapsed&&SavedRun(finished)==beforeBlocked&&prompts==2,
     status+" Scouts do not offer or accept manual completion");
   }
   finished.Status="Paused";store.Save(finished);Call("RefreshScoutActions");
   Check(C<Button>("NextStepButton").Content.Equals("Resume Scout")&&C<Button>("FinishScoutButton").IsVisible,
    "A paused Scout with saved results can be finished instead of resumed");
   Click("FinishScoutButton");Check(store.ReadAll(includeArchived:true).Single(s=>s.Id==run.Id) is {Status:"Finished",Archived:true},"Paused Scout completion archives without resuming work");
   finished.Status="Ready for review";var reportPath=finished.Report;finished.Report="";store.Save(finished);Call("RefreshScoutActions");
   Call("FinishWorkspace",new Button(),new RoutedEventArgs());
   Check(C<Button>("FinishScoutButton").Visibility==Visibility.Collapsed&&prompts==3,"A Scout without saved results cannot be marked finished");
   finished.Report=reportPath;finished.SelectedFiles=[];finished.Model="";store.Save(finished);Call("OpenSavedRun",finished);
   var report=Data.Read(reportPath);var settings=(AppSettings)typeof(MainWindow).GetField("appSettings",flags)!.GetValue(window)!;
   var plan=PreviewPlanner.Create(report,root,finished.Name,checkSources:false,naming:settings.Naming,contentOptions:finished.ContentOptions);
   var previewFolder=Path.Combine(store.DirectoryFor(finished),"move-preview");finished.Preview=PreviewPlanner.Write(plan,previewFolder);
   PreviewCache.Save(previewFolder,(string)Call("CurrentPreviewSignature")!,plan);store.Save(finished);Call("DisplayPreview",plan);Call("RefreshScoutActions");
   var previewBefore=ScoutStorage.ReadText(finished.Preview);var planBefore=ScoutStorage.ReadText(Path.Combine(previewFolder,"plan.json"));
   Check(C<Button>("NextStepButton").Content.Equals("Finish and Archive Scout")&&C<Button>("FinishScoutButton").Visibility==Visibility.Collapsed,
    "A saved move preview offers Finish and Archive Scout as a single primary action");
   Click("NextStepButton");
   Check(store.ReadAll(includeArchived:true).Single(s=>s.Id==run.Id) is {Status:"Finished",Archived:true}&&ScoutStorage.ReadText(finished.Preview)==previewBefore&&ScoutStorage.ReadText(Path.Combine(previewFolder,"plan.json"))==planBefore&&ScoutStorage.ReadText(reportPath)==reportBefore,
    "Primary completion archives the Scout and retains the saved move preview, held items and unresolved report");
  }finally{window.FinishConfirmationOverride=null;Set("operation",null);Call("RefreshScoutActions");}
 }
}
