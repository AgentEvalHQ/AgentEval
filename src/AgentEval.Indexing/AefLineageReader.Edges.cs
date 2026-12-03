// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using AgentEval.Results;
using AgentEval.Results.Integrity;
using AgentEval.Results.Runs;

namespace AgentEval.Indexing;

public sealed partial class AefLineageReader
{
    private static IReadOnlyList<AefLineageEdge> Edges(JsonObject[] results,JsonObject[] gates,JsonObject[] evidence,
        AefLineageLimits limits,CancellationToken token)
    {
        var ids=new HashSet<AefLineageReference>();
        foreach(var (kind,rows,property) in new[]{("result",results,"resultId"),("gate",gates,"decisionId"),("evidence",evidence,"evidenceId")})
            foreach(var row in rows)if(!ids.Add(new(kind,Id(row,property))))throw Bad();
        var edges=new List<AefLineageEdge>();var unique=new HashSet<AefLineageEdge>();
        void Add(AefLineageReference from,AefLineageReference to,string kind)
        {
            token.ThrowIfCancellationRequested();if(!ids.Contains(from)||!ids.Contains(to))throw Bad();
            var edge=new AefLineageEdge(from,to,kind);if(!unique.Add(edge))throw Bad();if(edges.Count>=limits.MaxEdges)throw Limit();edges.Add(edge);
        }
        var trials=results.Where(r=>r["trial"] is not null).ToLookup(r=>(AefNode.String(r["caseId"]),AefNode.String(r["path"])));
        foreach(var row in results)
        {
            var id=new AefLineageReference("result",Id(row,"resultId"));
            if(AefNode.String(row["parentResultId"]) is { } parent)Add(new("result",parent),id,"parent-child");
            foreach(var child in Strings(AefNode.At(row,"aggregation","decisive")))Add(id,new("result",child),"decisive-child");
            foreach(var cited in Strings(row["evidence"]))Add(id,new("evidence",cited),"evidence-citation");
            if(row["trials"] is not null)
                foreach(var trial in trials[(AefNode.String(row["caseId"]),AefNode.String(row["path"]))])
                    Add(id,new("result",Id(trial,"resultId")),"rollup-trial");
        }
        foreach(var gate in gates)
        {
            var id=new AefLineageReference("gate",Id(gate,"decisionId"));
            foreach(var input in Strings(AefNode.At(gate,"inputs","results")))Add(id,new("result",input),"gate-input");
            foreach(var decisive in Strings(gate["decisive"]))Add(id,new("result",decisive),"gate-decisive");
        }
        // Kahn traversal handles shared references and arbitrarily ordered parent declarations without recursion.
        var outgoing=edges.ToLookup(e=>e.From);var incoming=ids.ToDictionary(id=>id,_=>0);var depth=ids.ToDictionary(id=>id,_=>1);
        foreach(var edge in edges)incoming[edge.To]++;
        var ready=new Queue<AefLineageReference>(ids.Where(id=>incoming[id]==0));var visited=0;
        while(ready.TryDequeue(out var node))
        {
            token.ThrowIfCancellationRequested();visited++;
            foreach(var edge in outgoing[node])
            {
                depth[edge.To]=Math.Max(depth[edge.To],depth[node]+1);if(depth[edge.To]>limits.MaxDepth)throw Limit();
                if(--incoming[edge.To]==0)ready.Enqueue(edge.To);
            }
        }
        if(visited!=ids.Count)throw Bad();return edges;
    }

    private static IReadOnlyList<AefLineageDecision> Decisions(OverlayChain chain,EffectiveView view,AefTime at,CancellationToken token)
    {
        var assurance=view.Assurance.ToDictionary(a=>a.Event,a=>a.Shown,StringComparer.Ordinal);
        var current=view.Results.Select(r=>r.Event).Concat(view.Reviews.Select(r=>r.Event)).ToHashSet(StringComparer.Ordinal);
        var waivers=view.Waivers.ToDictionary(w=>w.Event,StringComparer.Ordinal);var result=new List<AefLineageDecision>();
        foreach(var line in chain.Events)
        {
            token.ThrowIfCancellationRequested();if(line.Event is not { } e)continue;
            var id=Id(e,"eventId");var included=line.Verified&&AefTime.Parse(Id(e,"at")).CompareTo(at)<=0;
            var kind=Id(e,"kind");
            waivers.TryGetValue(id,out var waiver);
            result.Add(new(line.Number,id,Id(e,"kind"),Json(e["target"])!.Value,Id(e,"at"),AefNode.String(e["expires"]),
                Id(e["by"]!.AsObject(),"identity"),assurance.GetValueOrDefault(id),AefNode.String(e["state"]),AefNode.String(e["reason"]),
                line.Verified,included,kind is "override" or "adjudicate" or "approve" or "reject" ? current.Contains(id) : kind=="waive" ? waiver?.Active : null,waiver?.Active));
        }
        return result;
    }
}
