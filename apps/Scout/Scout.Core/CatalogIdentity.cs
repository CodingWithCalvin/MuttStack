using System.Text.Json;
using System.Text.Json.Nodes;

namespace Scout.Core;

/// <summary>A catalog comparison gates a focused audit; it never assigns an episode by itself.</summary>
public static class CatalogIdentity
{
    public const string Revision="full-catalog-identity-v1";
    public static string CatalogHash(IReadOnlyList<Episode> catalog)=>CollectionResolver.Hash(JsonSerializer.Serialize(catalog,Data.Options));
    public static bool Valid(JsonNode? proof,IReadOnlyList<Episode> catalog,IReadOnlyList<Cue> cues) {
        try {
            if(proof is not JsonObject p||p.Text("revision")!=Revision||!p.Bool("full_catalog")||!p.Bool("full_dialogue")||
                p.Text("catalog_hash")!=CatalogHash(catalog)||p.Text("dialogue_hash")!=Subtitles.SubtitleResult.DialogueHash(cues))return false;
            var ids=Read(p["response"]!.AsObject(),catalog);
            if(p["resolution"]!=null)ids=CatalogDisagreement.Validate(p["resolution"],catalog,cues);
            return ids.SequenceEqual(p.Array("candidate_ids").Select(n=>n!.GetValue<int>()));
        }catch(Exception ex) when(ex is InvalidDataException or InvalidOperationException or ArgumentException or NullReferenceException){return false;}
    }
    public static bool Supports(JsonNode? proof,IReadOnlyList<Episode> catalog,IReadOnlyList<Cue> cues,IEnumerable<int> expected)=>
        Valid(proof,catalog,cues)&&proof.Array("candidate_ids").Count>0&&
        proof.Array("candidate_ids").Select(n=>n!.GetValue<int>()).SequenceEqual(expected);

    internal static int[] Read(JsonObject response,IReadOnlyList<Episode> catalog) {
        if(response.Count!=2||response["unique"] is not JsonValue flag||!flag.TryGetValue<bool>(out var unique)||
            response["candidates"] is not JsonArray values||values.Count>EpisodeRange.Maximum)throw new InvalidDataException("Invalid catalog identity comparison.");
        var ids=new List<int>();
        foreach(var value in values) {
            if(value is not JsonValue number||!number.TryGetValue<int>(out int id)||!catalog.Any(e=>e.Id==id)||ids.Contains(id))
                throw new InvalidDataException("Unknown or repeated catalog identity.");
            ids.Add(id);
        }
        if(unique&&ids.Count==0)throw new InvalidDataException("A unique catalog identity requires an episode.");
        if(!unique)return [];
        // Shared provider synopses describe the complete numbered work. Expansion
        // remains a proposal; the independent audits still prove its coverage.
        var selected=EpisodeCoverage.SharedGroup(ids.Select(id=>catalog.Single(e=>e.Id==id)).ToArray(),catalog);
        string Description(Episode e)=>System.Text.RegularExpressions.Regex.Replace((e.Overview??"").Trim(),@"\s+"," ").ToUpperInvariant();
        foreach(var episode in selected) {
            var companions=EpisodeCoverage.SharedGroup([episode],catalog).Select(e=>e.Id).ToHashSet();
            if(!string.IsNullOrWhiteSpace(episode.Overview)&&catalog.Any(e=>!companions.Contains(e.Id)&&Description(e)==Description(episode)))return [];
        }
        return selected.Select(e=>e.Id).ToArray();
    }
}

public sealed partial class DialogueMatcher
{
    public async Task<JsonObject> VerifyCatalogIdentityAsync(IReadOnlyList<Cue> cues,IReadOnlyList<Episode> catalog,JsonObject identity,string model,string endpoint,CancellationToken ct=default) {
        ValidateEndpoint(endpoint);ct.ThrowIfCancellationRequested();
        if(!CatalogIdentity.Valid(identity,catalog,cues)||identity.Array("candidate_ids").Count==0)
            throw new InvalidDataException("A current unique catalog comparison is required before auditing an identity.");
        var episodes=identity.Array("candidate_ids").Select(n=>catalog.Single(e=>e.Id==n!.GetValue<int>())).ToArray();
        foreach(var episode in episodes)GroundedVerification.RequireDescription(episode);
        var result=await AuditSpansAsync(cues,episodes,model,endpoint,ct,episodes.Length>1||identity["resolution"]!=null?2:1);
        result["catalog_identity"]=identity.DeepClone();return result;
    }
    private async Task<JsonObject> CompareCatalogIdentityAsync(IReadOnlyList<Cue> cues,IReadOnlyList<Episode> catalog,string model,string endpoint,CancellationToken ct) {
        if(catalog.Count==0||catalog.Select(e=>e.Id).Distinct().Count()!=catalog.Count)throw new InvalidDataException("A distinct complete series catalog is required for title verification.");
        var blocks=Blocks(cues);var spans=DialogueEvidence.Spans(blocks);
        var source=EvidenceInput(spans,blocks.Count);
        // Do not send the filename, proposed identity, episode titles/numbers, or
        // prior answers. Compare every available guide using original dialogue.
        source["catalog"]=JsonSerializer.SerializeToNode(catalog.Select(e=>new{id=e.Id,overview=e.Overview}));
        source["shared_description_groups"]=JsonSerializer.SerializeToNode(catalog.Select(e=>EpisodeCoverage.SharedGroup([e],catalog))
            .Where(g=>g.Count>1).Select(g=>g.Select(e=>e.Id).ToArray()).DistinctBy(g=>string.Join(",",g)));
        source["stage_instructions"]=Asset("catalog-identity-prompt.txt");
        source["comparison_scope"]="full_catalog_identity";
        source["task"]="Compare the complete recording with every supplied guide. Distinguish a unique identity from a generic description that could fit several episodes.";
        var schema=JsonNode.Parse(Asset("catalog-identity-schema.json"))!;
        schema["properties"]!["candidates"]!["items"]!["enum"]=JsonSerializer.SerializeToNode(catalog.Select(e=>e.Id));
        var raw=await transport.CompleteAsync(model,endpoint,Asset("evidence-system.txt"),source,schema,ct,"Comparing episode identity across the full catalog");
        var ids=CatalogIdentity.Read(raw,catalog);
        return new(){["revision"]=CatalogIdentity.Revision,["full_catalog"]=true,["full_dialogue"]=true,
            ["catalog_hash"]=CatalogIdentity.CatalogHash(catalog),["dialogue_hash"]=Subtitles.SubtitleResult.DialogueHash(cues),
            ["candidate_ids"]=JsonSerializer.SerializeToNode(ids),["response"]=raw.DeepClone()};
    }
}
