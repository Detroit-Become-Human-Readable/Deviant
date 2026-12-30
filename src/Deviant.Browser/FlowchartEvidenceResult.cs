using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>Only these resources are in scope. A script is paired with its proposed declaring group.</summary>
public sealed record FlowchartScriptCandidate(ResourceRecord Group, ResourceRecord Bundle, int Chunk)
{
    public ulong? ExpectedChunkKey { get; init; }
}
public sealed record FlowchartEvidenceRequest(SourceRevision Revision, long Generation, ResourceRecord Menu,
    string MenuSha256, int ChartIndex, string ChapterClass, string ContentSha256,
    FlowchartVariableOwner GuiOwner, IReadOnlyList<ResourceRecord> Groups,
    IReadOnlyList<FlowchartScriptCandidate> Scripts)
{
    public FlowchartDiscoveryCoverage? Discovery { get; internal init; }
    internal IReadOnlyList<FlowchartEvidenceSource> DiscoveryPins { get; init; } = [];
    internal IReadOnlyList<FlowchartSceneHint> SceneHints { get; init; } = [];
}

/// <summary>Caller-supplied bytes for detached analysis. These do not establish archive-wide uniqueness.</summary>
public sealed record FlowchartEvidenceInput(ResourceIdentity Identity, SourceRevision Revision,
    SourceExtent Source, ReadOnlyMemory<byte> Bytes);

public sealed record FlowchartEvidenceSource(ResourceIdentity Identity, uint Type, uint Id, SourceExtent Extent);
public sealed record FlowchartTypedLink(ResourceIdentity Group, FlowchartVariableOwner Owner,
    DecodedExtent OwnerExtent, DecodedExtent TypeExtent, DecodedExtent IdExtent, ResourceIdentity Target);
public sealed record FlowchartScriptSource(Lua51EvidenceSource Chunk, IReadOnlyList<FlowchartTypedLink> Declarations);
public sealed record FlowchartGuard(Lua51Site Site, string Operation, bool Required, Lua51Site? DirectCallResult);
/// <summary>A literal parameter.nodes[field]:method(...) dispatch, without a resolved callee.</summary>
public sealed record FlowchartNodeDispatch(Lua51Site Call, uint Parameter, string Field,
    string Method, IReadOnlyList<FlowchartGuard> Guards);

public enum FlowchartAccessMatch
{
    SelectedNode, OtherChart, ScriptOnly, UnmatchedRead, OtherOwner, UnknownVariable,
    AmbiguousNode, IncompatibleValueType
}

/// <summary>A static access in one prototype. No handler, causal edge or runtime execution is implied.</summary>
public sealed record FlowchartAccessEvidence(Lua51Site Call, FlowchartVariableOperation Operation,
    FlowchartVariableOwner Owner, Guid VariableId, int? IntegerValue, bool? BooleanValue,
    IReadOnlyList<FlowchartGuard> Guards, FlowchartAccessMatch Match, string? NodeId);

public sealed record FlowchartChapterEvidence(SourceRevision Revision, long Generation, bool FromArchive,
    FlowchartTypedLink MenuLink, string MenuSha256, int ChartIndex, string ChapterClass, string ContentSha256,
    FlowchartVariableBinding ActiveReference, FlowchartVariableBinding SavedReference,
    FlowchartVariableContainer ActiveContainer, IReadOnlyList<FlowchartEvidenceSource> Sources,
    IReadOnlyList<FlowchartScriptSource> Scripts, IReadOnlyList<FlowchartAccessEvidence> Accesses,
    IReadOnlyList<FlowchartNodeDispatch> Dispatches, IReadOnlyList<Lua51OperandIssue> Diagnostics)
{
    public FlowchartDiscoveryCoverage? Discovery { get; internal init; }
    internal IReadOnlyList<FlowchartSceneHint> SceneHints { get; init; } = [];
    public int MessageCandidateCount => SceneHints.Count;
    public FlowchartMessageReport Messages { get; internal init; } = new([], 0, 0, 0, 0);
    public bool IsPartial => Discovery is { IsPartial: true } || Diagnostics.Count != 0 || Accesses.Any(a => a.Match is
        FlowchartAccessMatch.AmbiguousNode or FlowchartAccessMatch.UnknownVariable or FlowchartAccessMatch.IncompatibleValueType);
}

/// <summary>Owns the source receipt and compact evidence reservation for one selection.</summary>
public sealed class FlowchartEvidenceResult : IDisposable
{
    private readonly AssetMemoryBudget.Reservation reservation;
    private readonly ArchiveSourceSession.Lease? lease;
    private readonly Func<long, bool> isCurrent;
    private FlowchartChapterEvidence? evidence;

    internal bool UsesSession(ArchiveSourceSession session) => ReferenceEquals(lease?.Session, session);
    internal bool IsSelectionCurrent(FlowchartChapterEvidence expected) =>
        ReferenceEquals(Volatile.Read(ref evidence), expected) && isCurrent(expected.Generation);

    internal FlowchartEvidenceResult(FlowchartChapterEvidence evidence, AssetMemoryBudget.Reservation reservation,
        ArchiveSourceSession.Lease? lease, Func<long, bool> isCurrent)
    {
        this.evidence = evidence;
        this.reservation = reservation;
        this.lease = lease;
        this.isCurrent = isCurrent;
    }

    public FlowchartChapterEvidence GetCurrent()
    {
        var value = evidence ?? throw new ObjectDisposedException(nameof(FlowchartEvidenceResult));
        try
        {
            if (!isCurrent(value.Generation)) throw new OperationCanceledException("Flowchart selection changed.");
            lease?.Session.EnsureCurrent();
            return value;
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref evidence, null) is null) return;
        try { lease?.Dispose(); }
        finally { reservation.Dispose(); }
    }
}
