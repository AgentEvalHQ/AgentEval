// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Signatures;

namespace AgentEval.MissionControl.Core;

/// <summary>One explicit sealed run, effective view time and optional exact result. Expected prevents retargeting reopened selections.</summary>
public sealed record TraceQueryRequest(string SourceId,AefTime At,string? ResultId=null,LineageBinding? Expected=null);
/// <summary>Detached recording and the exact index/run binding used to read it, never a physical source path.</summary>
public sealed record SelectedTrace(string SourceId,LineageBinding Binding,VerifiedAefTrace Recording);
/// <summary>Bounded sealed-recording queries, distinct from unverified observation-source span/field pages.</summary>
public interface ITraceQueryService
{
    /// <summary>Re-verifies allowed source bytes and refuses changed index/hash or resource limits without partial recording data.</summary>
    QueryResult<SelectedTrace> Read(TraceQueryRequest request,CancellationToken cancellationToken=default);
}
/// <summary>Composes existing configured source resolution, owned verified recording and actual serialized response budgets.</summary>
public sealed class TraceQueryService : ITraceQueryService
{
    private readonly ConfiguredAefSelection? _selection;
    private readonly IAefTraceReader? _reader;
    private readonly TrustPolicy? _policy;
    private readonly AefTraceLimits _limits;
    /// <summary>An unconfigured query performs no discovery or writes.</summary>
    public TraceQueryService()=>_limits=new();
    /// <summary>Only explicit host roots grant source access; the derived index is not authority.</summary>
    public TraceQueryService(IEvidenceSourceLookup lookup,IAefTraceReader reader,IEnumerable<EvidenceIndexRoot> roots,
        TrustPolicy? policy=null,AefTraceLimits? limits=null)
    {_limits=limits??new();_limits.Validate();_selection=new(lookup,roots);_reader=reader??throw new ArgumentNullException(nameof(reader));_policy=policy;}
    /// <inheritdoc />
    public QueryResult<SelectedTrace> Read(TraceQueryRequest request,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();if(_selection is null)return new(QueryState.NotConfigured,null,"not-configured");
        if(request is null||!Hash(request.SourceId)||!request.At.IsValid||request.ResultId is { } id&&
            (string.IsNullOrWhiteSpace(id)||id.Length>1024||id!=id.Trim()||id.Any(char.IsControl))||request.Expected is { } expected&&
            (string.IsNullOrWhiteSpace(expected.IndexInstanceId)||expected.IndexInstanceId.Length>256||expected.IndexGeneration<0||!Hash(expected.RunHash)))
            return new(QueryState.InvalidRequest,null,"invalid-trace-request");
        try
        {
            var selected=_selection.Resolve(request.SourceId,cancellationToken);if(selected.Data is not { } source)return new(selected.State,null,selected.Code);
            var binding=new LineageBinding(source.Selection.InstanceId,source.Selection.Generation,source.RunHash);
            if(request.Expected is not null&&request.Expected!=binding)return new(QueryState.StaleCursor,null,"selection-changed");
            var recording=_reader!.Read(source.Directory,source.RunHash,request.At,_limits,request.ResultId,_policy,cancellationToken);
            if(recording.RunHash!=source.RunHash||recording.Integrity!="intact"||recording.SelectedResultId!=request.ResultId||recording.At!=request.At.ToString())
                return new(QueryState.Unavailable,null,"trace-identity-mismatch");
            var report=new SelectedTrace(request.SourceId,binding,recording);
            if(!QueryJsonBudget.Fits(report,_limits.MaxResponseBytes))return new(QueryState.ResourceLimit,null,"trace-response-limit");
            var after=_selection.Resolve(request.SourceId,cancellationToken);
            if(after.Data is not { } final||source.Selection.InstanceId!=final.Selection.InstanceId||source.Selection.Generation!=final.Selection.Generation||
                source.RunHash!=final.RunHash||source.Selection.Source!=final.Selection.Source)return new(QueryState.StaleCursor,null,"selection-changed");
            cancellationToken.ThrowIfCancellationRequested();return new(QueryState.Available,report,null);
        }
        catch(EvidenceIndexException error)
        {
            return error.Code switch
            {
                "invalid-trace-request" or "invalid-page-request"=>new(QueryState.InvalidRequest,null,"invalid-trace-request"),
                "trace-limit" or "size-limit" or "snapshot-limit" or "page-byte-limit"=>new(QueryState.ResourceLimit,null,"trace-limit"),
                "trace-result-not-found"=>new(QueryState.NotFound,null,"trace-result-not-found"),
                _=>new(QueryState.Unavailable,null,"trace-unavailable"),
            };
        }
        catch(JsonException){return new(QueryState.ResourceLimit,null,"trace-response-limit");}
        catch(FormatException){return new(QueryState.Unavailable,null,"invalid-trace-evidence");}
        catch(IOException){return new(QueryState.Unavailable,null,"trace-unavailable");}
        catch(UnauthorizedAccessException){return new(QueryState.Unavailable,null,"trace-unavailable");}
    }
    private static bool Hash(string? value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigitLower);
}
