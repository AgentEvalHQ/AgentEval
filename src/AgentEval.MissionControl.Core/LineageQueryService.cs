// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Signatures;

namespace AgentEval.MissionControl.Core;

/// <summary>Exact index/run binding for selected recorded evidence, shared by graph and trace navigation.</summary>
public sealed record LineageBinding(string IndexInstanceId,long IndexGeneration,string RunHash);
/// <summary>One explicit source and effective view time; Expected binds reopened/paired navigation to its original source.</summary>
public sealed record LineageQueryRequest(string SourceId,AefTime At,LineageBinding? Expected=null);
/// <summary>A detached graph with its selected index revision, never a physical path.</summary>
public sealed record SelectedLineage(string SourceId,LineageBinding Binding,VerifiedAefLineage Graph);
/// <summary>Bounded read-only gate/result/trial lineage under configured roots.</summary>
public interface ILineageQueryService
{
    /// <summary>Verifies owned source bytes and refuses stale/index/hash mismatches without partial graph data.</summary>
    QueryResult<SelectedLineage> Read(LineageQueryRequest request,CancellationToken cancellationToken=default);
}
/// <summary>Composes existing source selection, verified snapshot/overlay reader and response budget.</summary>
public sealed class LineageQueryService : ILineageQueryService
{
    private readonly ConfiguredAefSelection? _selection;
    private readonly IAefLineageReader? _reader;
    private readonly TrustPolicy? _policy;
    private readonly AefLineageLimits _limits;
    /// <summary>Creates an unconfigured capability without discovery or writes.</summary>
    public LineageQueryService()=>_limits=new();
    /// <summary>Only explicitly configured roots authorize reads; a cached source path is not authority.</summary>
    public LineageQueryService(IEvidenceSourceLookup lookup,IAefLineageReader reader,IEnumerable<EvidenceIndexRoot> roots,
        TrustPolicy? policy=null,AefLineageLimits? limits=null)
    {
        _limits=limits??new();_limits.Validate();_selection=new(lookup,roots);_reader=reader??throw new ArgumentNullException(nameof(reader));_policy=policy;
    }
    /// <inheritdoc />
    public QueryResult<SelectedLineage> Read(LineageQueryRequest request,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();if(_selection is null)return new(QueryState.NotConfigured,null,"not-configured");
        if(request is null||!Hash(request.SourceId)||!request.At.IsValid||request.Expected is { } expected&&
            (string.IsNullOrWhiteSpace(expected.IndexInstanceId)||expected.IndexInstanceId.Length>256||expected.IndexGeneration<0||!Hash(expected.RunHash)))
            return new(QueryState.InvalidRequest,null,"invalid-lineage-request");
        try
        {
            var selected=_selection.Resolve(request.SourceId,cancellationToken);if(selected.Data is not { } source)return new(selected.State,null,selected.Code);
            var binding=new LineageBinding(source.Selection.InstanceId,source.Selection.Generation,source.RunHash);
            if(request.Expected is not null&&request.Expected!=binding)return new(QueryState.StaleCursor,null,"selection-changed");
            var graph=_reader!.Read(source.Directory,source.RunHash,request.At,_limits,_policy,cancellationToken);
            if(graph.RunHash!=source.RunHash||graph.Integrity!="intact")return new(QueryState.Unavailable,null,"lineage-identity-mismatch");
            var report=new SelectedLineage(request.SourceId,binding,graph);
            if(!QueryJsonBudget.Fits(report,_limits.MaxResponseBytes))return new(QueryState.ResourceLimit,null,"lineage-response-limit");
            var after=_selection.Resolve(request.SourceId,cancellationToken);
            if(after.Data is not { } final||source.Selection.InstanceId!=final.Selection.InstanceId||source.Selection.Generation!=final.Selection.Generation||
                source.RunHash!=final.RunHash||source.Selection.Source!=final.Selection.Source)return new(QueryState.StaleCursor,null,"selection-changed");
            cancellationToken.ThrowIfCancellationRequested();return new(QueryState.Available,report,null);
        }
        catch(EvidenceIndexException error)
        {
            return error.Code switch
            {
                "invalid-lineage-request" or "invalid-page-request"=>new(QueryState.InvalidRequest,null,"invalid-lineage-request"),
                "lineage-limit" or "size-limit" or "snapshot-limit" or "page-byte-limit"=>new(QueryState.ResourceLimit,null,"lineage-limit"),
                _=>new(QueryState.Unavailable,null,"lineage-unavailable"),
            };
        }
        catch(JsonException){return new(QueryState.ResourceLimit,null,"lineage-response-limit");}
        catch(FormatException){return new(QueryState.Unavailable,null,"invalid-lineage-evidence");}
        catch(IOException){return new(QueryState.Unavailable,null,"lineage-unavailable");}
        catch(UnauthorizedAccessException){return new(QueryState.Unavailable,null,"lineage-unavailable");}
    }
    private static bool Hash(string? value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigitLower);
}
