using System.Net;
using System.Text.Json.Nodes;
using Scout.Core;

static class CatalogIdentityTests
{
    const string Endpoint="http://127.0.0.1:1234/v1/chat/completions";
    static readonly Episode[] Guide=[new(1,1,1,"Generic Race","The racers compete against a cheating opponent."),new(2,1,2,"Desert Adventure","The racers visit the pyramids and the Sphinx.")];
    static readonly Cue[] Cues=[new(0,"The racers are competing against a cheating opponent."),new(40,"We have reached the pyramids on our journey."),new(80,"The Sphinx helps us cross the desert in a balloon."),new(120,"The racers defeat their cheating opponent and finish the journey.")];
    static void Check(bool value,string message="Catalog identity regression"){if(!value)throw new Exception(message);}
    static void Reject(Action action){try{action();}catch(InvalidDataException){return;}throw new Exception("Unsafe identity was accepted");}
    static JsonObject Identity(params int[] ids)=>new(){["unique"]=ids.Length>0,["candidates"]=new JsonArray(ids.Select(i=>(JsonNode?)JsonValue.Create(i)).ToArray())};
    static JsonObject Audit()=>new(){["candidates"]=new JsonObject{["c0"]=new JsonObject{["role"]="main_story",["statements"]=new JsonObject{
        ["g0"]=new JsonObject{["verdict"]="supported",["evidence"]=new JsonArray("s0","s3")}}}},
        ["recording"]=new JsonObject{["kind"]="single_episode",["candidates"]=new JsonArray("c0")}};
    sealed class Handler(Func<JsonObject,int,JsonObject> reply):HttpMessageHandler {
        public List<JsonObject> Sources=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) {
            var body=JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;var source=JsonNode.Parse(body["messages"]![1].Text("content"))!.AsObject();Sources.Add(source);
            var raw=source.Text("comparison_scope")=="grounded_catalog_disagreement"?new JsonObject{["candidates"]=new JsonArray()}:reply(source,Sources.Count(s=>s.Text("comparison_scope")!="grounded_catalog_disagreement"));
            return new(HttpStatusCode.OK){Content=new StringContent(new JsonObject{["choices"]=new JsonArray(new JsonObject{["finish_reason"]="stop",["message"]=new JsonObject{["content"]=raw.ToJsonString()}})}.ToJsonString())};
        }
    }
    public static void Run(Action<string,Action> test) {
        test("A plausible generic description cannot win against an independently identified specific episode",()=>{
            using var handler=new Handler((source,_)=>{
                Check(source.Text("comparison_scope")=="full_catalog_identity");
                Check(source.Array("catalog").Select(e=>e.Int("id")).SequenceEqual(new[]{1,2}));
                var text=source.ToJsonString();Check(Cues.All(c=>text.Contains(c.Text))&&!text.Contains("misleading")&&!text.Contains("Generic Race")&&!text.Contains("Desert Adventure"));
                return Identity(2);
            });using var http=new HttpClient(handler);var candidate=new TitleCandidate("misleading.S01E01.Generic.Race.mkv",[Guide[0]],"fixture");
            var result=new DialogueMatcher(http).VerifyTitleCandidateAsync(Cues,candidate,Guide,"m",Endpoint).GetAwaiter().GetResult();
            Check(handler.Sources.Count==2&&result.Array("matches").Count==0&&!TitleCandidates.Accepted(result,candidate,Cues,Guide));
            Check(CatalogIdentity.Supports(result["catalog_identity"],Guide,Cues,[2]));
        });
        test("A matching unique identity still requires original dialogue evidence",()=>{
            using var handler=new Handler((_,n)=>n==1?Identity(1):Audit());using var http=new HttpClient(handler);var candidate=new TitleCandidate("hint",[Guide[0]],"fixture");
            var result=new DialogueMatcher(http).VerifyTitleCandidateAsync(Cues,candidate,Guide,"m",Endpoint).GetAwaiter().GetResult();
            Check(handler.Sources.Count==2&&TitleCandidates.Accepted(result,candidate,Cues,Guide)&&result["grounded_verification"].Bool("full_dialogue"));
            var without=result.DeepClone().AsObject();without.Remove("catalog_identity");Check(!TitleCandidates.Accepted(without,candidate,Cues,Guide));
            var changed=Guide.Select(e=>e.Id==2?e with{Overview="Changed competing description"}:e).ToArray();Check(!TitleCandidates.Accepted(result,candidate,Cues,changed));
        });
        test("Identical descriptions on unrelated episodes remain ambiguous even if the model claims uniqueness",()=>{
            var duplicate=new[]{Guide[0],Guide[1] with{Overview="  THE RACERS compete against a cheating opponent. "}};
            foreach(var ids in new[]{new[]{1},new[]{1,2}}) {
                using var handler=new Handler((_,_)=>Identity(ids));using var http=new HttpClient(handler);
                var result=new DialogueMatcher(http).VerifyTitleCandidateAsync(Cues,new("hint",[duplicate[0]],"fixture"),duplicate,"m",Endpoint).GetAwaiter().GetResult();
                Check(handler.Sources.Count==1&&result.Array("matches").Count==0&&result["catalog_identity"].Array("candidate_ids").Count==0);
            }
        });
        test("Ambiguous model comparison cannot be upgraded into a match by a filename",()=>{
            using var handler=new Handler((_,_)=>Identity());using var http=new HttpClient(handler);
            var result=new DialogueMatcher(http).VerifyTitleCandidateAsync(Cues,new("Generic Race.mkv",[Guide[0]],"fixture"),Guide,"m",Endpoint).GetAwaiter().GetResult();
            Check(handler.Sources.Count==2&&result.Array("matches").Count==0&&result.Text("assessment")=="uncertain");
        });
        foreach(var invalid in new[]{Identity(999),Identity(1,1),new JsonObject{["unique"]=true,["candidates"]=new JsonArray()},new JsonObject{["candidates"]=new JsonArray(1)}})
            test("Malformed or unknown catalog comparison is rejected: "+invalid.ToJsonString(),()=>{
                using var handler=new Handler((_,_)=>invalid);using var http=new HttpClient(handler);
                Reject(()=>new DialogueMatcher(http).VerifyTitleCandidateAsync(Cues,new("hint",[Guide[0]],"fixture"),Guide,"m",Endpoint).GetAwaiter().GetResult());
                Check(handler.Sources.Count==1);
            });
        test("Catalog proof cannot be reused with changed dialogue or catalog and never substitutes for audits",()=>{
            using var handler=new Handler((_,n)=>n==1?Identity(1):Audit());using var http=new HttpClient(handler);var matcher=new DialogueMatcher(http);
            var held=matcher.VerifyTitleCandidateAsync(Cues,new("wrong hint",[Guide[1]],"fixture"),Guide,"m",Endpoint).GetAwaiter().GetResult();
            var proof=held["catalog_identity"]!.AsObject();Check(CatalogIdentity.Valid(proof,Guide,Cues));
            Cue[] changed=[Cues[0] with{Text="Different recording"},..Cues.Skip(1)];
            Reject(()=>matcher.VerifyCatalogIdentityAsync(changed,Guide,proof,"m",Endpoint).GetAwaiter().GetResult());Check(handler.Sources.Count==2);
            var result=matcher.VerifyCatalogIdentityAsync(Cues,Guide,proof,"m",Endpoint).GetAwaiter().GetResult();
            Check(handler.Sources.Count==3&&result.Array("matches").Single().Int("episode_id")==1&&result["title_verification"]==null);
        });
        test("Broad retrieval cannot accept a generic fit after a conflicting full-catalog comparison",()=>{
            using var handler=new Handler((source,n)=>source.Text("comparison_scope")=="full_catalog_identity"?Identity(2):n==1?
                new JsonObject{["candidates"]=new JsonArray(1),["search_more"]=false}:Audit());using var http=new HttpClient(handler);
            var result=new DialogueMatcher(http,new(){UseEvidenceRetrieval=true}).IdentifyAsync(Cues,Guide,"m",Endpoint).GetAwaiter().GetResult();
            Check(handler.Sources.Count==4&&result.Array("matches").Count==0&&result.Text("assessment")=="uncertain"&&result["identity_review"]!.Array("matches").Single().Int("episode_id")==1);
        });
        test("Identity comparison obeys the model budget and never replaces a skipped audit",()=>{
            using var handler=new Handler((_,_)=>Identity(1));using var http=new HttpClient(handler);
            var matcher=new DialogueMatcher(http,new(){MaxRequests=2});
            var rejected=matcher.VerifyTitleCandidateAsync(Cues,new("wrong hint",[Guide[1]],"fixture"),Guide,"m",Endpoint).GetAwaiter().GetResult();Check(rejected.Array("matches").Count==0);
            try{matcher.VerifyTitleCandidateAsync(Cues,new("hint",[Guide[0]],"fixture"),Guide,"m",Endpoint).GetAwaiter().GetResult();throw new Exception("Unaudited identity accepted");}
            catch(UsageLimitException){Check(handler.Sources.Count==2);}
        });
        test("Cancelled identity comparison cannot leave an accepted candidate",()=>{
            using var stop=new CancellationTokenSource();using var handler=new Handler((_,_)=>{stop.Cancel();return Identity(1);});using var http=new HttpClient(handler);
            try{new DialogueMatcher(http).VerifyTitleCandidateAsync(Cues,new("hint",[Guide[0]],"fixture"),Guide,"m",Endpoint,stop.Token).GetAwaiter().GetResult();throw new Exception("Cancelled identity accepted");}
            catch(OperationCanceledException){Check(handler.Sources.Count==1);}
        });
    }
}
