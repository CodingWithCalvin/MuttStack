using System.Net;
using System.Text.Json.Nodes;
using Scout.Core;

static class CatalogDisagreementTests {
 const string Endpoint="http://127.0.0.1:1234/v1/chat/completions";
 static readonly Episode[] Guide=[new(1,1,1,"A Generic Race","The racers defeat a cheating opponent."),
  new(2,1,2,"The Compass","Cartographer Mira repairs a pyramid gate. A sphinx rewards her with a compass."),
  new(3,1,3,"Balloon Rescue","A kitten escapes on a balloon.")];
 static readonly Cue[] Cues=Enumerable.Range(0,9).Select(i=>new Cue(i*40,i==2?"Cartographer Mira repairs the pyramid gate.":i==6?"The sphinx rewards Mira with a compass.":"The racers defeat a cheating opponent and continue the journey.")).ToArray();
 static JsonObject Identity(params int[] ids)=>new(){["unique"]=ids.Length>0,["candidates"]=new JsonArray(ids.Select(i=>(JsonNode?)JsonValue.Create(i)).ToArray())};
 static JsonObject Resolution(string candidate="c1",params string[] evidence)=>new(){["candidates"]=new JsonArray(new JsonObject{["candidate"]=candidate,["evidence"]=new JsonObject{["opening"]=new JsonArray(evidence.Length==0?"s2":evidence[0]),["middle"]=new JsonArray("s4"),["ending"]=new JsonArray(evidence.Length==0?"s6":evidence[^1])}})};
 static JsonObject Abstain()=>new(){["candidates"]=new JsonArray()};
 static JsonObject Audit()=>new(){["candidates"]=new JsonObject{["c0"]=new JsonObject{["role"]="main_story",["statements"]=new JsonObject{
  ["g0"]=new JsonObject{["verdict"]="supported",["evidence"]=new JsonArray("s2")},["g1"]=new JsonObject{["verdict"]="supported",["evidence"]=new JsonArray("s6")}}}},
  ["recording"]=new JsonObject{["kind"]="single_episode",["candidates"]=new JsonArray("c0")}};
 static void Check(bool ok){if(!ok)throw new Exception("Grounded disagreement assertion failed");}
 sealed class Handler(Func<JsonObject,JsonObject> response):HttpMessageHandler {
  public List<JsonObject> Sources=[];
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){
   var body=JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;var source=JsonNode.Parse(body["messages"]![1].Text("content"))!.AsObject();Sources.Add(source);
   return new(HttpStatusCode.OK){Content=new StringContent(new JsonObject{["choices"]=new JsonArray(new JsonObject{["finish_reason"]="stop",["message"]=new JsonObject{["content"]=response(source).ToJsonString()}})}.ToJsonString())};
  }
 }
 public static void Run(Action<string,Action> test) {
  test("Two grounded comparisons recover a mistaken veto without filenames or previous answers",()=>{
   using var handler=new Handler(s=>s.Text("comparison_scope") switch{"full_catalog_identity"=>Identity(3),"grounded_catalog_disagreement"=>Resolution(),_=>Audit()});using var http=new HttpClient(handler);
   var candidate=new TitleCandidate("private-filename-never-send.mkv",[Guide[1]],"fixture");
   var result=new DialogueMatcher(http).VerifyTitleCandidateAsync(Cues,candidate,Guide,"m",Endpoint).GetAwaiter().GetResult();
   Check(TitleCandidates.Accepted(result,candidate,Cues,Guide)&&result["grounded_verification"].Int("passes")==2&&handler.Sources.Count==5);
   var review=EvidenceReview.Create(new RecordingGroup{Id="resolved",Status="identified",Rows=[new JsonObject{["reasoning"]=result.DeepClone()}]});
   Check(review.Sections.Any(s=>s.Heading=="Episode identity comparison"&&s.Text.Contains("catalog titles and descriptions")&&!s.Text.Contains("without the filename, proposed identity or episode titles")));
   var reviews=handler.Sources.Where(s=>s.Text("comparison_scope")=="grounded_catalog_disagreement").ToArray();
   Check(reviews.Length==2&&reviews.All(s=>s.Text("scope")=="complete_dialogue"&&Cues.All(c=>s.Text("dialogue").Contains(c.Text))&&!s.ToJsonString().Contains(candidate.SourceName)&&s["previous_answer"]==null));
   Check(reviews[0].Array("catalog").Select(e=>e.Text("candidate")).SequenceEqual(reviews[1].Array("catalog").Reverse().Select(e=>e.Text("candidate"))));
   Check(reviews.All(s=>s["citation_requirements"].Int("minimum_separation_blocks")==Math.Max(1,(int)Math.Ceiling(DialogueMatcher.Blocks(Cues).Count*.2))));
   var changed=Guide.Select(e=>e.Id==3?e with{Overview="Changed competing description"}:e).ToArray();Check(!CatalogIdentity.Valid(result["catalog_identity"],changed,Cues));
   var tampered=result.DeepClone().AsObject();tampered["catalog_identity"]!["resolution"]!["passes"]![0]!["candidates"]![0]!["evidence"]!["opening"]![0]="s999";Check(!CatalogIdentity.Valid(tampered["catalog_identity"],Guide,Cues));
   tampered=result.DeepClone().AsObject();tampered["grounded_verification"]!["passes"]=1;
   try{TitleCandidates.Accepted(tampered,candidate,Cues,Guide);throw new Exception("Single audit accepted");}catch(InvalidDataException){}
  });
  foreach(var kind in new[]{"generic","forged","concentrated","disagreement","uncertain","contradictory-shape"})test("Disagreement recovery holds unsafe evidence: "+kind,()=>{
   int pass=0;using var handler=new Handler(s=>{
    if(s.Text("comparison_scope")=="full_catalog_identity")return Identity();
    Check(s.Text("comparison_scope")=="grounded_catalog_disagreement");pass++;
    if(kind=="contradictory-shape"){var old=Resolution();old["unique"]=false;return old;}
    return kind switch{"generic"=>Resolution("c0","s0","s8"),"forged"=>Resolution("c1","s2","s999"),"concentrated"=>Resolution("c1","s2","s3"),"disagreement" when pass==2=>Abstain(),"uncertain"=>Abstain(),_=>Resolution()};
   });using var http=new HttpClient(handler);var candidate=new TitleCandidate("The Compass.mkv",[Guide[1]],"fixture");
   var result=new DialogueMatcher(http).VerifyTitleCandidateAsync(Cues,candidate,Guide,"m",Endpoint).GetAwaiter().GetResult();
   Check(result.Array("matches").Count==0&&!TitleCandidates.Accepted(result,candidate,Cues,Guide)&&result["catalog_identity"]?["resolution"]==null&&handler.Sources.Count<=3);
  });
  test("Broad retrieval disagreements retain the earlier audit and require two fresh recording checks",()=>{
   using var handler=new Handler(s=>s.Text("comparison_scope") switch{"full_catalog_identity"=>Identity(3),"grounded_catalog_disagreement"=>Resolution(),_=>s["catalog"]!=null?new(){["candidates"]=new JsonArray(2),["search_more"]=false}:Audit()});using var http=new HttpClient(handler);
   var result=new DialogueMatcher(http,new(){UseEvidenceRetrieval=true}).IdentifyAsync(Cues,Guide,"m",Endpoint).GetAwaiter().GetResult();
   Check(result.Text("assessment")=="supported"&&result.Array("matches").Single().Int("episode_id")==2&&result["grounded_verification"].Int("passes")==2&&result["identity_review"]!=null);
   ModelOutputQuality.ValidateSavedResult(result);
  });
  test("Recovery never promotes an episode from its filename or a fleeting distinctive mention",()=>{
   Cue[] shortMention=Cues.Select((c,i)=>c with{Text=i==0?"The Compass: Cartographer Mira repairs a pyramid gate and a sphinx gives her a compass.":"The racers defeat a cheating opponent."}).ToArray();
   Check(!CatalogDisagreement.HasAnchors(shortMention,Guide));
  });
  test("A unique recurring subject can identify a short guide without requiring its full title in dialogue",()=>{
   Episode[] guide=[new(5,1,1,"The Lost Quokkas","The critters need help getting home."),new(6,1,2,"The Race","The racers defeat a cheating opponent.")];
   Cue[] cues=Cues.Select((c,i)=>c with{Text=i is 2 or 6?"The quokkas need help getting home.":"Here is more original dialogue."}).ToArray();
   Check(CatalogDisagreement.Read(Resolution("c0","s2","s6"),guide,cues).SequenceEqual(new[]{5}));
   guide[1]=guide[1] with{Overview=guide[0].Overview};Check(CatalogDisagreement.Read(Resolution("c0","s2","s6"),guide,cues).Length==0);
  });
  test("Successive episodes cite their own story sections without claiming each spans the entire recording",()=>{
   Episode[] guide=[new(10,1,1,"The Compass","Cartographer Mira repairs a pyramid gate."),new(11,1,2,"The Airship","An orangutan steers a zeppelin across the glacier.")];
   Cue[] cues=Enumerable.Range(0,12).Select(i=>new Cue(i*40,i is 0 or 4?guide[0].Overview!:i is 7 or 11?guide[1].Overview!:"Here is more original dialogue.")).ToArray();
   JsonObject Entry(string id,string? first,string middle,string? last)=>new(){["candidate"]=id,["evidence"]=new JsonObject{["opening"]=first==null?new JsonArray():new JsonArray(first),["middle"]=new JsonArray(middle),["ending"]=last==null?new JsonArray():new JsonArray(last)}};
   var response=new JsonObject{["candidates"]=new JsonArray(Entry("c0","s0","s4",null),Entry("c1",null,"s7","s11"))};
   Check(CatalogDisagreement.Read(response,guide,cues).SequenceEqual(new[]{10,11}));
  });
  test("Shared numbered guides form one identity proposal while unrelated identical guides stay ambiguous",()=>{
   foreach(int count in new[]{2,4}) {
    Episode[] guide=Enumerable.Range(1,count).Select(i=>new Episode(10+i,1,i,$"The Lost Quokkas ({i})","The critters need help getting home.")).ToArray();
    Cue[] cues=Cues.Select((c,i)=>c with{Text=i is 2 or 6?"The quokkas need help getting home.":"Here is more original dialogue."}).ToArray();
    Check(CatalogDisagreement.Read(Resolution("c0","s2","s6"),guide,cues).SequenceEqual(guide.Select(e=>e.Id)));
    Episode[] ambiguous=[..guide,new(99,2,1,"An unrelated story",guide[0].Overview)];
    Check(CatalogDisagreement.Read(Resolution("c0","s2","s6"),ambiguous,cues).Length==0);
   }
  });
 }
}
