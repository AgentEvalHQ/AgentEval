// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Results;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Integrity;
using AgentEval.Results.Observations;
using AgentEval.Results.Requirements;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;

namespace AgentEval.Indexing;

/// <summary>Reads sealed AEF recordings through the existing owned snapshot, verifier and OTLP decoder/normalizer.</summary>
public interface IAefTraceReader
{
    /// <summary>Requires an expected seal and explicit time. Optional result selection binds only to that exact recorded entity.</summary>
    VerifiedAefTrace Read(string directory,string expectedRunHash,AefTime at,AefTraceLimits limits,string? resultId=null,
        TrustPolicy? policy=null,CancellationToken cancellationToken=default);
}
/// <summary>Bounded sealed-trace projection. No observation import, external content fetch or evaluation inference occurs.</summary>
public sealed class AefTraceReader : IAefTraceReader
{
    /// <inheritdoc />
    public VerifiedAefTrace Read(string directory,string expectedRunHash,AefTime at,AefTraceLimits limits,string? resultId=null,
        TrustPolicy? policy=null,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(limits);limits.Validate();cancellationToken.ThrowIfCancellationRequested();
        if(!at.IsValid||expectedRunHash is not {Length:64}||expectedRunHash.Any(c=>!char.IsAsciiHexDigitLower(c))||
            resultId is not null&&(string.IsNullOrWhiteSpace(resultId)||resultId.Length>1024||resultId!=resultId.Trim()||resultId.Any(char.IsControl)))
            throw new EvidenceIndexException("invalid-trace-request");
        try
        {
            using var snapshot=AefReadSnapshot.Capture(directory,new AefStagingOptions{MaxBytes=limits.MaxCaptureBytes,MaxFileBytes=limits.MaxCaptureBytes},cancellationToken);
            var folder=AefRunFolder.Open(snapshot.FullName);
            if(folder.Has("traces.otlp.jsonl")&&folder.Size("traces.otlp.jsonl")>limits.MaxTraceBytes)throw Limit();
            var documents=AefRunDocuments.Read(folder);if(!documents.AllRead)throw Bad();
            if(documents.Traces.Lines.Count>limits.MaxMessages||(long)documents.Results.Lines.Count+documents.Evidence.Lines.Count>limits.MaxDeclarations)throw Limit();
            var verified=AefRunVerifier.Verify(folder,new AefVerifyOptions{Policy=policy});
            if(verified.Outcome!=AefOutcome.Intact||verified.RunHash?.Value!=expectedRunHash)throw Bad();
            var chain=OverlayChain.Verify(folder,documents);
            if(chain.Problems.Any(p=>p.Path!="overlays/events.ndjson"||p.Code!="uncovered"))throw new EvidenceIndexException("invalid-overlay");
            if(resultId is not null&&!documents.Results.Objects.Any(r=>AefNode.String(r.Value["resultId"])==resultId))
                throw new EvidenceIndexException("trace-result-not-found");

            var wireLimits=new OtlpIngestionLimits{MaxDecodedBytes=limits.MaxTraceBytes,MaxSpans=limits.MaxSpans,MaxItems=limits.MaxItems};
            var decoder=new OtlpJsonTraceDecoder(wireLimits);var normalizer=new OtlpTraceNormalizer(wireLimits);
            var spans=new List<AefTraceSpan>();var resources=new List<AefTraceResource>();var contexts=new List<AefTraceContext>();var edges=new List<AefTraceEdge>();
            var identities=new HashSet<AefTraceSpanReference>();var items=0;var payloadBytes=0;
            foreach(var (line,data) in documents.Traces.Objects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var json=JsonSerializer.SerializeToElement(data);CountItems(json);
                var payload=Encoding.UTF8.GetBytes(json.GetRawText());if(payload.Length>limits.MaxTraceBytes-payloadBytes)throw Limit();payloadBytes+=payload.Length;
                var batch=decoder.Decode(payload,cancellationToken);var normalized=normalizer.Normalize(batch,cancellationToken);
                if(normalized.Length>limits.MaxSpans-spans.Count)throw Limit();
                var contextIds=new Dictionary<(int,int),int>();var resourceIds=new Dictionary<int,int>();
                foreach(var mapped in normalized)
                {
                    cancellationToken.ThrowIfCancellationRequested();var ri=mapped.ResourceIndex;var si=mapped.ScopeIndex;var pi=mapped.SpanIndex;
                    var resource=batch.Resources[ri];var scope=resource.Scopes[si];var span=scope.Spans[pi];
                    var rawResource=json.GetProperty("resourceSpans")[ri];var rawScope=rawResource.GetProperty("scopeSpans")[si];var raw=rawScope.GetProperty("spans")[pi];
                    if(!contextIds.TryGetValue((ri,si),out var contextId))
                    {
                        if(!resourceIds.TryGetValue(ri,out var resourceId))
                        {resourceId=resources.Count;resourceIds.Add(ri,resourceId);resources.Add(new(resourceId,line,ri,resource.SchemaUrl,Optional(rawResource,"resource")));}
                        contextId=contexts.Count;contextIds.Add((ri,si),contextId);
                        contexts.Add(new(contextId,resourceId,si,scope.SchemaUrl,Optional(rawScope,"scope")));
                    }
                    var reference=new AefTraceSpanReference(span.TraceId,span.SpanId);if(!identities.Add(reference))throw Bad();
                    string? start=Present(raw,"startTimeUnixNano")?Number(span.StartTimeUnixNano):null;
                    string? end=Present(raw,"endTimeUnixNano")?Number(span.EndTimeUnixNano):null;
                    var timing=start is null||end is null?"not-recorded":span.EndTimeUnixNano<span.StartTimeUnixNano?"invalid-range":"recorded";
                    var events=span.Events.Select((ev,i)=>new AefTraceEvent(Present(raw.GetProperty("events")[i],"timeUnixNano")?Number(ev.TimeUnixNano):null,ev.Name,ev.Attributes.Length)).ToArray();
                    spans.Add(new(spans.Count,contextId,pi,reference,span.ParentSpanId,"unresolved",span.Name,span.Kind,start,end,
                        timing=="recorded"?Number(span.EndTimeUnixNano-span.StartTimeUnixNano):null,timing,span.Status?.Code,span.Status?.Message,
                        mapped.MappingRevision,mapped.Profiles,mapped.UnmappedSpanAttributeCount,
                        mapped.Fields.OrderBy(f=>f.Key,StringComparer.Ordinal).Select(f=>new AefTraceField(f.Key,f.Value.State,
                            (f.Value.Value as OtlpValue.Text)?.Value,(f.Value.Value as OtlpValue.Integer)?.Value.ToString(CultureInfo.InvariantCulture),
                            f.Value.Sources.Select(s=>new AefTraceFieldSource(s.Location,s.Attribute,s.Profile,s.Issue,(s.Value as OtlpValue.Text)?.Value,
                                (s.Value as OtlpValue.Integer)?.Value.ToString(CultureInfo.InvariantCulture))).ToArray())).ToArray(),events,raw.Clone()));
                    if(span.ParentSpanId.Length>0)AddEdge(new(new(span.TraceId,span.ParentSpanId),reference,"parent-child","unresolved"));
                    foreach(var link in span.Links)AddEdge(new(reference,new(link.TraceId,link.SpanId),"span-link","unresolved"));
                }
            }
            for(var i=0;i<edges.Count;i++)edges[i]=edges[i] with{Availability=identities.Contains(edges[i].From)&&identities.Contains(edges[i].To)?"local":"external"};
            for(var i=0;i<spans.Count;i++)spans[i]=spans[i] with{ParentAvailability=spans[i].ParentSpanId.Length==0?"root":
                identities.Contains(new(spans[i].Reference.TraceId,spans[i].ParentSpanId))?"local":"external"};
            ValidateParents(spans,edges,limits,cancellationToken);
            var traceIds=spans.Select(s=>s.Reference.TraceId).ToHashSet(StringComparer.Ordinal);var links=new List<AefRecordedTraceLink>();
            foreach(var (kind,rows,idProperty,linkProperty) in new[]{("result",documents.Results,"resultId","traceLink"),("evidence",documents.Evidence,"evidenceId","link")})
                foreach(var (_,row) in rows.Objects)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if(AefNode.At(row,linkProperty,"traceId") is not JsonValue traceValue||AefNode.String(traceValue) is not { } trace)continue;
                    trace=trace.ToLowerInvariant();var span=AefNode.String(AefNode.At(row,linkProperty,"spanId"))?.ToLowerInvariant();
                    var available=documents.Traces.Present&&(span is null?traceIds.Contains(trace):identities.Contains(new(trace,span)));
                    if(documents.Traces.Present&&!available)throw Bad();
                    links.Add(new(kind,AefNode.String(row[idProperty])!,trace,span,available?span is null?"linked-trace":"linked-span":"external-recording-not-captured"));
                }
            var selected=links.SingleOrDefault(l=>l.Kind=="result"&&l.Id==resultId);
            cancellationToken.ThrowIfCancellationRequested();
            return new(documents.RunId!,expectedRunHash,AefRunFinalizer.SnapshotDigest(folder,cancellationToken),RequirementEvidenceReader.PolicyDigest(policy),
                at.ToString(),documents.Status!,"intact",verified.SignedBy,verified.Withheld,snapshot.Bytes,AefNode.String(documents.Run?["contentCapture"])!,
                AefNode.String(AefNode.At(documents.Run,"execution","targetMode"))!,
                documents.Traces.Present?spans.Count==0?"recorded-empty":"recorded":"not-recorded",documents.Traces.Lines.Count,resources,contexts,spans,
                spans.Where(s=>s.ParentAvailability!="local").Select(s=>s.Reference).ToArray(),edges,links,resultId,
                resultId is null?"run-recording":selected?.Availability??"not-recorded",selected,chain.Events.Count(e=>!e.Verified));

            void AddEdge(AefTraceEdge edge){cancellationToken.ThrowIfCancellationRequested();if(edges.Count>=limits.MaxEdges)throw Limit();edges.Add(edge);}
            void CountItems(JsonElement root)
            {
                var pending=new Stack<JsonElement>();pending.Push(root);
                while(pending.TryPop(out var node))
                {
                    cancellationToken.ThrowIfCancellationRequested();if(++items>limits.MaxItems)throw Limit();
                    if(node.ValueKind==JsonValueKind.Object)foreach(var property in node.EnumerateObject())pending.Push(property.Value);
                    else if(node.ValueKind==JsonValueKind.Array)foreach(var child in node.EnumerateArray())pending.Push(child);
                }
            }
        }
        catch(OtlpIngestionException error){throw new EvidenceIndexException(error.Code=="limit"?"trace-limit":"invalid-trace-evidence");}
        catch(AefStagingException error){throw new EvidenceIndexException(error.Code=="limit"?"trace-limit":"evidence-unavailable");}
        catch(JsonException){throw Limit();}
    }
    private static void ValidateParents(List<AefTraceSpan> spans,List<AefTraceEdge> edges,AefTraceLimits limits,CancellationToken token)
    {
        var incoming=spans.ToDictionary(s=>s.Reference,_=>0);var depth=spans.ToDictionary(s=>s.Reference,_=>1);
        var parents=edges.Where(e=>e.Kind=="parent-child"&&e.Availability=="local").ToArray();var outgoing=parents.ToLookup(e=>e.From);
        foreach(var edge in parents)incoming[edge.To]++;
        var ready=new Queue<AefTraceSpanReference>(incoming.Where(p=>p.Value==0).Select(p=>p.Key));var visited=0;
        while(ready.TryDequeue(out var reference))
        {
            token.ThrowIfCancellationRequested();visited++;
            foreach(var edge in outgoing[reference])
            {
                depth[edge.To]=Math.Max(depth[edge.To],depth[reference]+1);if(depth[edge.To]>limits.MaxDepth)throw Limit();
                if(--incoming[edge.To]==0)ready.Enqueue(edge.To);
            }
        }
        if(visited!=spans.Count)throw Bad();
    }
    private static bool Present(JsonElement value,string name)=>value.TryGetProperty(name,out var field)&&field.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    private static JsonElement? Optional(JsonElement value,string name)=>Present(value,name)?value.GetProperty(name).Clone():null;
    private static string Number(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    private static EvidenceIndexException Bad()=>new("invalid-trace-evidence");
    private static EvidenceIndexException Limit()=>new("trace-limit");
}
