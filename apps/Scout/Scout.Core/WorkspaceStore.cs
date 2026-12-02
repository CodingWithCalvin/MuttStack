using System.Text.Json;
namespace Scout.Core;
public sealed record ScoutSetup {
 public string Mode {get;set;}="known";
 public string MetadataProvider {get;set;}="tmdb";
 public string Query {get;set;}="";
 public string? CandidateKey {get;set;}
}
public sealed class RunWorkspace {
 public bool UseAiFallback {get;set;}
 public ScoutContentOptions ContentOptions {get;set;}=new();
 public string DestinationRoot {get;set;}="";
 public string? DestinationTemplateOverride {get;set;}
 // Empty distinguishes older saved runs. Every creation path explicitly saves default.
 public string DestinationMode {get;set;}="";
 public string SourceHandoffId {get;set;}="";
 public ScoutSetup? Setup {get;set;}
 public ScoutSetup ReadSetup()=>Setup??new ScoutSetup {
  Mode=Events.Any(e=>e.Contains("Show discovery inspected",StringComparison.Ordinal))?"discover":"known",
  MetadataProvider=SeriesIdentity?.Provider??"tvdb",Query=SeriesIdentity?.Name??Name
 };

 public ScoutSetup RestoreSetup()=>Setup??=ReadSetup();
 public SeriesIdentity? SeriesIdentity {get;set;}
 public List<string> DiscoveryFiles {get;set;}=[];
 public List<string> SelectedFiles {get;set;}=[];
 public IdentificationScope? SelectionScope {get;set;}
 public bool Deleted {get;set;}
 public bool Archived {get;set;}
 public string HistoryStatus=>Archived?"Archived · "+Status:Status;
 public string Id {get;set;}=Guid.NewGuid().ToString("N");
 public string Name {get;set;}="New workspace";
 public string Status {get;set;}="Draft";
 public DateTimeOffset Updated {get;set;}
 public string Library {get;set;}="";
 public string Catalog {get;set;}="";
 public string Dialogue {get;set;}="";
 public string Report {get;set;}="";
 public string Preview {get;set;}="";
 public string Model {get;set;}="";
 public string Provider {get;set;}="";
 public List<string> Events {get;set;}=[];
 [System.Text.Json.Serialization.JsonIgnore]
 public string UpdatedLabel=>Updated==default?"Date unknown":Updated.ToLocalTime().ToString("MMM d, HH:mm");
 public string Label=>$"{UpdatedLabel}  ·  {Status}  ·  {Id[..6]}";
}
public sealed class WorkspaceStore(string root) {
 public string Root=>Path.GetFullPath(root);
 public RunWorkspace CreateRun(string library) {
  library=Path.GetFullPath(library);
  if(!Directory.Exists(library))throw new DirectoryNotFoundException("The selected source folder is unavailable. Reconnect the drive or choose another folder.");
  var identity=LoadIdentity(library);
  var run=new RunWorkspace{DestinationMode="default",Library=library,Name=identity?.Name??Path.GetFileName(Path.TrimEndingDirectorySeparator(library)).Split(" {")[0],SeriesIdentity=identity};
  Save(run);return run;
 }
 public SeriesIdentity? LoadIdentity(string library) {
  var path=NamingPath(library)+".series.json";
  if(!ScoutStorage.Exists(path))return null;
  var identity=JsonSerializer.Deserialize<SeriesIdentity>(ScoutStorage.ReadText(path));identity?.Validate();return identity;
 }
 public void SaveIdentity(string library,SeriesIdentity identity) {
  identity.Validate();var path=NamingPath(library)+".series.json";ScoutStorage.EnsureDirectory(Path.GetDirectoryName(path)!);
  ScoutStorage.WriteText(path,JsonSerializer.Serialize(identity));
 }
 public string NamingPath(string library) => Path.Combine(root,"scout-settings",CollectionResolver.Hash(Path.GetFullPath(library).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant())+".json");
 public string DirectoryFor(RunWorkspace run) {
  if(run.Id.Length!=32||!run.Id.All(Uri.IsHexDigit))throw new InvalidDataException("Invalid workspace ID.");
  return Path.Combine(root,run.Id);
 }
 public void DeleteRun(RunWorkspace run) {
  if(run.Status is "Running" or "Queued")throw new InvalidOperationException("Stop this run before deleting it.");
  var previous=run.Deleted;run.Deleted=true;try{Save(run);}catch{run.Deleted=previous;throw;}
 }
 public void RestoreRun(RunWorkspace run){var previous=run.Deleted;run.Deleted=false;try{Save(run);}catch{run.Deleted=previous;throw;}}
 public void ArchiveRun(RunWorkspace run,bool archived=true) {
  if(run.Status is "Running" or "Queued")throw new InvalidOperationException("Pause this Scout before archiving it.");
  var previous=run.Archived;run.Archived=archived;try{Save(run);}catch{run.Archived=previous;throw;}
 }
 public string SaveCatalog(RunWorkspace run,string source) {
  Data.Catalog(source);
  var directory=DirectoryFor(run);ScoutStorage.EnsureDirectory(directory);
  var target=Path.Combine(directory,"catalog.json");
  if(!string.Equals(Path.GetFullPath(source),Path.GetFullPath(target),StringComparison.OrdinalIgnoreCase)) {
   ScoutStorage.Copy(source,target);
  }
  run.Catalog=target;Save(run);return target;
 }
 public void Save(RunWorkspace run) => Write(run, recordActivity:true);
 private void Write(RunWorkspace run, bool recordActivity) {
  var directory=DirectoryFor(run);ScoutStorage.EnsureDirectory(directory);
  var path=Path.Combine(directory,"workspace.json");
  var previous=run.Updated;
  if(recordActivity)run.Updated=DateTimeOffset.Now;
  try {ScoutStorage.WriteText(path,JsonSerializer.Serialize(run));}
  catch {run.Updated=previous;throw;}
 }
 public List<RunWorkspace> ReadAll(bool recoverInterrupted=false,bool includeArchived=false) {
  var result=new List<RunWorkspace>();
  foreach(var path in ScoutStorage.List(root,"workspace.json")) {
   try {var run=JsonSerializer.Deserialize<RunWorkspace>(ScoutStorage.ReadText(path));
    if(run==null||Path.GetFullPath(Path.GetDirectoryName(path)!)!=Path.GetFullPath(DirectoryFor(run)))continue;
    if(recoverInterrupted&&run.Status is "Running" or "Queued"){
     run.Status="Interrupted";run.Events.Add("Processing was interrupted. Use Resume Scout to reuse completed results and retry failed or unfinished files.");
     // Recovery can establish that processing stopped, but cannot date when it stopped.
     Write(run,recordActivity:false);
    }
    if(string.IsNullOrWhiteSpace(run.Report)&&ScoutStorage.Exists(Path.Combine(DirectoryFor(run),"report.json")))run.Report=Path.Combine(DirectoryFor(run),"report.json");
    if(!run.Deleted&&(includeArchived||!run.Archived))result.Add(run);
   } catch(JsonException){} catch(IOException){} catch(InvalidDataException){}
  }
  return result.OrderByDescending(x=>x.Updated).ThenBy(x=>x.Id,StringComparer.Ordinal).ToList();
 }
}
