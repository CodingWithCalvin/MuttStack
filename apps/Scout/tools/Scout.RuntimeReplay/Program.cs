using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Scout.Core;

// Replay frozen dialogue and guide candidates through the production verifier.
// Never opens an application database or media; all output/runtime installation is private.
if(args.Length is <2 or >3||args.Length==3&&args[2] is not ("--resume" or "--verify-checkpoints"))throw new ArgumentException("Scout.RuntimeReplay <frozen fixture.json> <output directory> [--resume|--verify-checkpoints]");
bool resume=args.Length==3;
bool verifyOnly=args.Length==3&&args[2]=="--verify-checkpoints";
var fixtureText=File.ReadAllText(args[0]);var fixture=JsonNode.Parse(fixtureText)!.AsObject();
var root=Path.GetFullPath(args[1]);
if(!resume&&Directory.Exists(root)&&Directory.EnumerateFileSystemEntries(root).Any())throw new IOException("Use a new, empty replay output directory.");
if(resume&&!File.Exists(Path.Combine(root,"manifest.json")))throw new IOException("Resume requires the original replay manifest.");
Directory.CreateDirectory(root);
var attempt=DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")[..6];
void Save(string name,object value){var path=Path.Combine(root,name);Directory.CreateDirectory(Path.GetDirectoryName(path)!);var temporary=path+"."+Guid.NewGuid().ToString("N")+".partial";File.WriteAllText(temporary,JsonSerializer.Serialize(value,Data.Options));File.Move(temporary,path,true);}
var settings=fixture["settings"]!.Deserialize<AppSettings>(Data.Options)!;
if(settings.Provider!="managed"||settings.ThinkingEnabled!=false||settings.ManagedThinking)throw new InvalidDataException("Replay requires the managed local model with explicit thinking-off.");
settings.AllowDownloads=false;settings.AutoDownloadMissing=false;settings.Validate();
var profile=ModelDownloads.Profiles.Single(p=>p.Id==settings.DownloadProfile);
if(!verifyOnly)await using(var model=File.OpenRead(settings.ModelFile))if(model.Length!=profile.Bytes||Convert.ToHexStringLower(await SHA256.HashDataAsync(model))!=profile.Sha256)throw new IOException("Model checksum mismatch.");
var archiveProfile=RuntimeDownloads.Profile(settings);
var archive=Path.Combine(settings.ModelDirectory,"runtimes",archiveProfile.FileName);
settings.ModelDirectory=Path.Combine(root,"runtime-models");
if(!verifyOnly)Directory.CreateDirectory(Path.Combine(settings.ModelDirectory,"runtimes"));
var privateArchive=Path.Combine(settings.ModelDirectory,"runtimes",archiveProfile.FileName);
if(!verifyOnly&&!File.Exists(privateArchive))File.Copy(archive,privateArchive);
var catalog=fixture["catalog"]!["episodes"]!.Deserialize<Episode[]>(Data.Options)!;
var cases=fixture.Array("cases");
if(cases.Count==0||cases.Any(c=>!Regex.IsMatch(c.Text("case_id"),"^[a-z0-9-]+$"))||cases.Select(c=>c.Text("case_id")).Distinct().Count()!=cases.Count)throw new InvalidDataException("Unique safe case IDs required.");
if(!verifyOnly&&Process.GetProcessesByName("llama-server").Length!=0)throw new IOException("Another model worker is active; wait without stopping it.");
if(!verifyOnly)using(var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp)){
    socket.Bind(new IPEndPoint(IPAddress.Loopback,0));settings.LocalEndpoint=$"http://127.0.0.1:{((IPEndPoint)socket.LocalEndPoint!).Port}/v1/chat/completions";
}
var manifest=JsonSerializer.SerializeToNode(new{fixtureSha256=CollectionResolver.Hash(fixtureText),coreSha256=Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(typeof(DialogueMatcher).Assembly.Location))),
    DialogueMatcher.Version,DialogueMatcher.RequestRevision,settings,arguments=LocalRuntime.Arguments(settings,new Uri(settings.LocalEndpoint).Port),
    modelSha256=profile.Sha256,runtimeSha256=archiveProfile.Sha256,processId=Environment.ProcessId,mediaAccess=false,liveDatabaseAccess=false,limitations=fixture.Text("limitations")},Data.Options)!;
if(resume) {
    var previous=JsonNode.Parse(File.ReadAllText(Path.Combine(root,"manifest.json")))!;
    JsonNode Identity(JsonNode value) {
        var copy=value.DeepClone().AsObject();
        foreach(var key in new[]{"arguments","process_id"})copy.Remove(key);
        copy["settings"]!.AsObject().Remove("local_endpoint");copy["settings"]!.AsObject().Remove("model_directory");
        return copy;
    }
    if(!JsonNode.DeepEquals(Identity(previous),Identity(manifest)))throw new InvalidDataException("Fixture, verifier, model or runtime settings changed; do not reuse these checkpoints.");
}else Save("manifest.json",manifest);
if(!verifyOnly){Save($"attempts/{attempt}/manifest.json",manifest);Save("active-runtime.json",manifest);}
var clock=Stopwatch.StartNew();
void Status(string state,string detail){Save("status.json",new{state,detail,seconds=clock.Elapsed.TotalSeconds,updated=DateTimeOffset.UtcNow});Console.WriteLine($"{DateTimeOffset.UtcNow:O} {detail}");}
using var stop=new CancellationTokenSource(TimeSpan.FromHours(3));
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
LocalRuntime? runtime=null;var records=new JsonArray();
try {
    var completed=new Dictionary<string,JsonObject>();
    foreach(var item in cases) {
        var path=Path.Combine(root,$"cases/{item.Text("case_id")}.json");if(!File.Exists(path))continue;
        var saved=JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var cues=item!["cues"]!.Deserialize<List<Cue>>(Data.Options)!;var candidate=item["candidate"]!.Deserialize<TitleCandidate>(Data.Options)!;
        if(!saved.Bool("passed")||saved["result"] is not JsonObject result)throw new InvalidDataException("A failed checkpoint cannot be skipped or overwritten.");
        ModelOutputQuality.ValidateSavedResult(result);
        if(result["whole_work_audit"]!=null) {
            // Validate consumes title-keyed input and produces ID-keyed saved output.
            // Restore only catalog labels on a clone; never change the saved decision.
            var proof=result.DeepClone().AsObject();
            foreach(var match in proof.Array("matches"))match!["episode_title"]=candidate.Episodes.Single(e=>e.Id==match.Int("episode_id")).Title;
            foreach(var alternative in proof.Array("alternatives"))alternative!["episode_title"]=candidate.Episodes.Single(e=>e.Id==alternative.Int("episode_id")).Title;
            DialogueMatcher.Validate(proof,DialogueMatcher.Blocks(cues),candidate.Episodes,true,requireContentType:true);
        }
        var accepted=Accepted(item,result,candidate,cues);var expected=item.Bool("expected_accepted");
        var ids=result.Array("matches").Select(m=>m.Int("episode_id")).ToArray();
        if(accepted!=expected||expected&&!ids.SequenceEqual(item.Array("expected_ids").Select(n=>n!.GetValue<int>()))||!expected&&ids.Length!=0||
            !CatalogIdentity.Valid(result["catalog_identity"],catalog,cues)||expected&&(!result["grounded_verification"].Bool("full_dialogue")||result["grounded_verification"].Int("passes")!=RequiredPasses(item,result,candidate)))
            throw new InvalidDataException("Completed checkpoint no longer passes evidence validation.");
        completed.Add(item.Text("case_id"),saved);
    }
    if(verifyOnly){Console.WriteLine($"Revalidated {completed.Count} completed checkpoints without starting or reading the model.");return;}
    if(completed.Count<cases.Count)runtime=await LocalRuntime.StartAsync(settings,new Observer<string>(s=>Status("loading",s)),stop.Token);
    using var recorder=new Recorder(Save,attempt);
    using var http=new HttpClient(recorder){Timeout=TimeSpan.FromSeconds(settings.EffectiveTimeoutSeconds)};
    foreach(var item in cases) {
        var id=item.Text("case_id");
        if(completed.TryGetValue(id,out var prior)){records.Add(prior);Status("running",id+" · reused completed and revalidated checkpoint");continue;}
        Status("running",id+" · verifying full saved dialogue");
        var cues=item!["cues"]!.Deserialize<List<Cue>>(Data.Options)!;
        var candidate=item["candidate"]!.Deserialize<TitleCandidate>(Data.Options)!;
        var extent=item["extent"]!.Deserialize<RecordingExtent>(Data.Options)!;
        var expected=item.Bool("expected_accepted");
        recorder.StartCase(id);var activities=new List<ModelActivity>();
        var matcher=new DialogueMatcher(http,settings.Inference(),activity:new Observer<ModelActivity>(update=>{
            if(!update.IsHeartbeat){activities.Add(update);Save($"cases/{id}-{attempt}-activity.json",activities);Status("running",id+" · "+update.Heading+" · "+update.Detail);}
        }));
        using var source=matcher.ForSource(id);using var measured=matcher.ForRecording(extent);
        var watch=Stopwatch.StartNew();var record=new JsonObject{["case_id"]=id,["expected_accepted"]=expected,["attempt"]=attempt};
        try {
            var result=item.Text("mode")=="identify"?await matcher.IdentifyRetrievedAsync(cues,catalog,settings.Model,settings.Endpoint,stop.Token,fullSearch:true):
                await matcher.VerifyTitleCandidateAsync(cues,candidate,catalog,settings.Model,settings.Endpoint,stop.Token);
            record["result"]=result;
            var accepted=Accepted(item,result,candidate,cues);
            var ids=result.Array("matches").Select(m=>m.Int("episode_id")).ToArray();
            var expectedIds=item.Array("expected_ids").Select(n=>n!.GetValue<int>()).ToArray();
            // A negative control must yield no assignment, not merely fail a title-wrapper check.
            record["passed"]=CatalogIdentity.Valid(result["catalog_identity"],catalog,cues)&&accepted==expected&&(expected?ids.SequenceEqual(expectedIds):ids.Length==0);
            record["accepted"]=accepted;
            if(expected) {
                var verification=result["grounded_verification"];
                record["full_dialogue"]=verification.Bool("full_dialogue");
                var requiredPasses=RequiredPasses(item,result,candidate);
                record["required_passes"]=requiredPasses;record["verified_passes"]=verification.Int("passes");
                record["passed"]=record.Bool("passed")&&record.Bool("full_dialogue")&&verification.Int("passes")==requiredPasses&&
                    verification.Array("raw_audits").Select(a=>a.Int("pass")).Distinct().Count()==requiredPasses;
            }
        }catch(InvalidDataException ex){record["passed"]=false;record["validation_error"]=ex.Message;}
        record["seconds"]=watch.Elapsed.TotalSeconds;
        record["baseline_seconds"]=item["baseline_seconds"]?.DeepClone();
        record["requests"]=JsonSerializer.SerializeToNode(recorder.Records,Data.Options);
        records.Add(record);Save($"cases/{id}.json",record);Save("results.json",records);
        Status("running",$"{id}: {(record.Bool("passed")?"passed":"FAILED")} in {watch.Elapsed.TotalMinutes:0.0} minutes");
        if(!record.Bool("passed")&&!fixture.Bool("continue_after_mismatch"))throw new InvalidDataException("Replay decision or evidence checks differed; inspect saved evidence before continuing.");
    }
    var positives=records.Where(r=>r.Bool("expected_accepted")).ToArray();
    bool allPassed=records.All(r=>r.Bool("passed"));
    Save("summary.json",new{passed=allPassed,cases=records.Count,passedCases=records.Count(r=>r.Bool("passed")),positiveCases=positives.Length,negativeControls=records.Count-positives.Length,
        positiveSeconds=positives.Sum(r=>r!["seconds"]!.GetValue<double>()),
        baselinePositiveSeconds=positives.All(r=>r?["baseline_seconds"] is JsonValue)?positives.Sum(r=>r!["baseline_seconds"]!.GetValue<double>()):(double?)null,
        caseSeconds=records.Sum(r=>r!["seconds"]!.GetValue<double>()),attemptSeconds=clock.Elapsed.TotalSeconds,reusedCompletedCases=completed.Count,
        notes="Timings include completed verifier requests, not media IO or interrupted attempts. Saved CPU reference was recorded on an earlier run. No independent human ground truth is implied."});
    if(!allPassed){Environment.ExitCode=1;Status("failed","All requested replay cases completed; mismatches remain in the saved diagnostics. No live data changed.");}
    else Status("complete","Replay checks passed; no live data or settings changed.");
}catch(Exception ex){if(verifyOnly)Console.Error.WriteLine(ex.Message);else{Save("failure.json",new{error=ex.Message,type=ex.GetType().Name});Status("failed",ex.Message);}Environment.ExitCode=1;}
finally{if(runtime!=null)await runtime.DisposeAsync();}

bool Accepted(JsonNode item,JsonObject result,TitleCandidate candidate,IReadOnlyList<Cue> cues) {
    ModelOutputQuality.ValidateSavedResult(result);
    return item.Text("mode")=="identify"?result.Text("assessment")=="supported"&&result["grounded_verification"].Bool("full_dialogue")&&
        CatalogIdentity.Supports(result["catalog_identity"],catalog,cues,result.Array("matches").Select(m=>m.Int("episode_id"))):TitleCandidates.Accepted(result,candidate,cues,catalog);
}
int RequiredPasses(JsonNode item,JsonObject result,TitleCandidate candidate)=>item.Text("mode")=="identify"||candidate.Episodes.Length>1||result["catalog_identity"]?["resolution"]!=null?2:1;

sealed class Observer<T>(Action<T> report):IProgress<T>{public void Report(T value)=>report(value);}
sealed class Recorder(Action<string,object> save,string attempt):DelegatingHandler(new HttpClientHandler{AllowAutoRedirect=false}) {
    string active="";
    public List<JsonObject> Records {get;}=[];
    public void StartCase(string id){active=id;Records.Clear();}
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) {
        if(request.RequestUri is not {} uri||uri.Host!="127.0.0.1"||uri.Scheme!="http"||request.Headers.Authorization!=null)throw new InvalidOperationException("Replay requests must stay on the private loopback server.");
        var key=$"requests/{active}/{attempt}/{Records.Count+1:00}";
        var body=JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;save(key+"-request.json",body);
        var record=new JsonObject{["state"]="running",["artifact_prefix"]=key};Records.Add(record);var clock=Stopwatch.StartNew();
        var response=await base.SendAsync(request,ct);
        var raw=JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;save(key+"-response.json",raw);
        record["state"]="complete";record["seconds"]=clock.Elapsed.TotalSeconds;
        record["timings"]=raw["timings"]?.DeepClone();record["usage"]=raw["usage"]?.DeepClone();
        save(key+"-timings.json",record);return response;
    }
}
