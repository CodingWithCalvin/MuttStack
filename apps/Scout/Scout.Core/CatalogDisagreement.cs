using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Scout.Core;

// A disagreement can be resolved only by two independent, grounded catalog
// comparisons. These establish identity; the usual recording audits still apply.
public static class CatalogDisagreement {
 public const string Revision="grounded-catalog-disagreement-v1";
 internal static readonly string[] EvidenceBands=["opening","middle","ending"];
 internal static string Band(int block,int total)=>EvidenceBands[Math.Min(2,block*3/total)];
 static readonly HashSet<string> Stop=("the and that this with from they their them have has had you your for are was were but not into then when what who she his her him our out all can will about there only one two three first again must help helps helping friend friends team teams race races racing racers cheat cheats cheating opponent opponents rescue rescues save saves saving adventure adventures story stories episode episodes complete entire world top big new back get gets make makes find finds takes take comes come time day way").Split(' ').ToHashSet();
 static HashSet<string> Words(string text)=>Regex.Matches(text.ToLowerInvariant(),@"[\p{L}]{3,}").Select(m=>m.Value).Where(w=>!Stop.Contains(w)&&w is not ("against" or "compete" or "competing" or "defeat" or "defeats")).ToHashSet();
 static string Guide(Episode e)=>e.Title+" "+e.Overview;
 static bool Anchored(Episode episode,IReadOnlyList<Episode> catalog,IReadOnlyList<DialogueSpan> spans,int totalBlocks) {
  var terms=catalog.ToDictionary(e=>e.Id,e=>Words(Guide(e)));
  var companions=EpisodeCoverage.SharedGroup([episode],catalog).Select(e=>e.Id).ToHashSet();
  // Consecutive numbered parts with one shared synopsis represent one guide
  // identity. Their complete recording coverage is still audited separately.
  var rare=terms[episode.Id].Where(w=>terms.Where(t=>t.Value.Contains(w)).Select(t=>companions.Contains(t.Key)?episode.Id:t.Key).Distinct().Count()<=Math.Max(3,(int)Math.Ceiling(catalog.Count*.03))).ToHashSet();
  var hits=spans.Select(s=>(s.Block,Words:Words(s.Text).Intersect(rare).ToHashSet())).Where(s=>s.Words.Count>0).ToArray();
  if(hits.Select(h=>h.Block).Distinct().Count()<2||hits.Max(h=>h.Block)-hits.Min(h=>h.Block)<Math.Max(1,(int)Math.Ceiling(totalBlocks*.2)))return false;
  var observed=hits.SelectMany(h=>h.Words).ToHashSet();
  // A conjunction of uncommon guide details must distinguish this catalog
  // entry. One uniquely named subject is allowed only when it recurs in distant
  // original passages; a title/filename by itself never satisfies this test.
  if(observed.Count>=2&&terms.Where(t=>observed.IsSubsetOf(t.Value)).All(t=>companions.Contains(t.Key)))return true;
  return observed.Any(w=>w.Length>=5&&Words(episode.Title).Contains(w)&&terms.Where(t=>t.Value.Contains(w)).All(t=>companions.Contains(t.Key))&&
   hits.Where(h=>h.Words.Contains(w)).Select(h=>h.Block).Distinct().Count()>=2&&
   hits.Where(h=>h.Words.Contains(w)).Max(h=>h.Block)-hits.Where(h=>h.Words.Contains(w)).Min(h=>h.Block)>=Math.Max(1,(int)Math.Ceiling(totalBlocks*.2)));
 }
 internal static bool HasAnchors(IReadOnlyList<Cue> cues,IReadOnlyList<Episode> catalog) {
  var blocks=DialogueMatcher.Blocks(cues);var spans=DialogueEvidence.Spans(blocks);
  return blocks.Count>=3&&catalog.Any(e=>!string.IsNullOrWhiteSpace(e.Overview)&&Anchored(e,catalog,spans,blocks.Count));
 }
 internal static int[] Read(JsonObject response,IReadOnlyList<Episode> catalog,IReadOnlyList<Cue> cues) {
  if(response.Count!=1||response["candidates"] is not JsonArray candidates||candidates.Count>EpisodeRange.Maximum)
   throw new InvalidDataException("Invalid grounded identity comparison.");
  // One representation of uncertainty: no candidates. A separate Boolean can
  // contradict an otherwise grounded list; never reinterpret that old shape.
  if(candidates.Count==0)return [];
  var blocks=DialogueMatcher.Blocks(cues);var spans=DialogueEvidence.Spans(blocks);var ids=new List<int>();
  foreach(var node in candidates) {
   if(node is not JsonObject candidate||candidate.Count!=2||!Regex.IsMatch(candidate.Text("candidate"),@"^c(0|[1-9][0-9]*)$")||
    !int.TryParse(candidate.Text("candidate")[1..],out int index)||index>=catalog.Count||ids.Contains(catalog[index].Id)||
    candidate["evidence"] is not JsonObject evidence||evidence.Count!=3||EvidenceBands.Any(b=>evidence[b] is not JsonArray list||list.Count<(candidates.Count==1?1:0)||list.Count>2))throw new InvalidDataException("Unknown, repeated or ungrounded identity.");
   var cited=new List<DialogueSpan>();
   foreach(var band in EvidenceBands)foreach(var item in evidence[band]!.AsArray()) {
    var label=item is JsonValue value&&value.TryGetValue<string>(out var text)?text:"";
    if(!Regex.IsMatch(label,@"^s(0|[1-9][0-9]*)$")||!int.TryParse(label[1..],out int id)||id>=spans.Count||cited.Any(s=>s.Id==id)||Band(spans[id].Block,blocks.Count)!=band)throw new InvalidDataException("Invalid original dialogue citation or story section.");
    cited.Add(spans[id]);
   }
   var episode=catalog[index];
   if(cited.Count<2||string.IsNullOrWhiteSpace(episode.Overview)||!Anchored(episode,catalog,cited,blocks.Count))throw new InvalidDataException("Citations do not distinguish this episode across the catalog.");
   ids.Add(episode.Id);
  }
  if(EvidenceBands.Any(b=>!candidates.Any(c=>c!["evidence"].Array(b).Count>0)))throw new InvalidDataException("Identity comparisons must cover every third of the recording.");
  // Preserve shared-description expansion and the identical-guide ambiguity guard.
  return CatalogIdentity.Read(new JsonObject{["unique"]=true,["candidates"]=JsonSerializer.SerializeToNode(ids)},catalog);
 }
 internal static int[] Validate(JsonNode? node,IReadOnlyList<Episode> catalog,IReadOnlyList<Cue> cues) {
  if(node is not JsonObject proof||proof.Text("revision")!=Revision||proof["passes"] is not JsonArray passes||passes.Count!=2)
   throw new InvalidDataException("Two grounded identity comparisons are required.");
  var first=Read(passes[0]!.AsObject(),catalog,cues);var second=Read(passes[1]!.AsObject(),catalog,cues);
  if(first.Length==0||!first.SequenceEqual(second))throw new InvalidDataException("Grounded catalog comparisons disagree or remain uncertain.");
  return first;
 }
}

public sealed partial class DialogueMatcher {
 private async Task<JsonObject> ResolveCatalogDisagreementAsync(JsonObject identity,IReadOnlyList<Cue> cues,IReadOnlyList<Episode> catalog,string model,string endpoint,CancellationToken ct) {
  if(!CatalogIdentity.Valid(identity,catalog,cues)||!CatalogDisagreement.HasAnchors(cues,catalog))return identity;
  var blocks=Blocks(cues);var spans=DialogueEvidence.Spans(blocks);var passes=new JsonArray();
  var proof=identity.DeepClone().AsObject();
  try {
   int[]? first=null;
   for(int pass=0;pass<2;pass++) {
    ct.ThrowIfCancellationRequested();var source=EvidenceInput(spans,blocks.Count);
    var entries=catalog.Select((e,i)=>new{candidate="c"+i,title=e.Title,overview=e.Overview}).ToArray();
    source["catalog"]=JsonSerializer.SerializeToNode(pass==0?entries:entries.Reverse().ToArray());
    source["comparison_scope"]="grounded_catalog_disagreement";source["stage_instructions"]=Asset("catalog-disagreement-prompt.txt");
    source["citation_requirements"]=new JsonObject{["minimum_separation_blocks"]=Math.Max(1,(int)Math.Ceiling(blocks.Count*.2)),
     ["requirement"]="At least two cited original passages must themselves contain distinctive words from the selected catalog title or description, in blocks at least minimum_separation_blocks apart. Cite these distributed anchors along with evidence of the actual plot. Opening-only terminology plus later generic dialogue is insufficient; abstain if the recording cannot meet this requirement."};
    source["task"]="Independently establish a distinctive catalog identity from complete original dialogue, or abstain. Cite original span IDs. No filename or previous answer is provided.";
    var schema=JsonNode.Parse(Asset("catalog-disagreement-schema.json"))!;
    foreach(var branch in schema["properties"]!["candidates"]!.Array("anyOf").Skip(1)) {
     var properties=branch!["items"]!["properties"]!;
     properties["candidate"]!["enum"]=JsonSerializer.SerializeToNode(entries.Select(e=>e.candidate));
     foreach(var band in CatalogDisagreement.EvidenceBands)
      properties["evidence"]!["properties"]![band]!["items"]!["enum"]=JsonSerializer.SerializeToNode(spans.Where(s=>CatalogDisagreement.Band(s.Block,blocks.Count)==band).Select(s=>"s"+s.Id));
    }
    var raw=await transport.CompleteAsync(model,endpoint,Asset("evidence-system.txt"),source,schema,ct,$"Resolving catalog disagreement with original evidence · pass {pass+1}/2");
    passes.Add(raw.DeepClone());var ids=CatalogDisagreement.Read(raw,catalog,cues);
    if(ids.Length==0||first!=null&&!first.SequenceEqual(ids))throw new InvalidDataException("Grounded catalog comparisons disagree or remain uncertain.");
    first=ids;
   }
   var resolution=new JsonObject{["revision"]=CatalogDisagreement.Revision,["passes"]=passes.DeepClone()};
   var selected=CatalogDisagreement.Validate(resolution,catalog,cues);
   proof["resolution"]=resolution;proof["candidate_ids"]=JsonSerializer.SerializeToNode(selected);
  }catch(InvalidDataException ex) {
   proof["resolution_attempt"]=new JsonObject{["revision"]=CatalogDisagreement.Revision,["passes"]=passes.DeepClone(),["reason"]=ex.Message};
  }
  return proof;
 }
}
