using Deviant.Assets;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

public enum FlowchartRelatedStatus { Matched, NoPairInScope, Unresolved, Ambiguous }

/// <summary>A chapter menu association, with no implied link to a particular node or subchart.</summary>
public sealed record FlowchartRelatedChapter(FlowchartEvidenceSource Menu, FlowchartEvidenceSource Gui,
    FlowchartTypedLink MenuLink, FlowchartVariableBinding ActiveReference);

/// <summary>One independently qualified access. A null chapter leaves the source script unattributed.</summary>
public sealed record FlowchartRelatedSite(FlowchartAccessEvidence Access, Lua51EvidenceSource Chunk,
    FlowchartEvidenceSource Bundle, FlowchartEvidenceSource Group, FlowchartTypedLink Declaration,
    FlowchartRelatedChapter? Chapter, IReadOnlyList<FlowchartNodeDispatch> GuardedDispatches);

public sealed record FlowchartRelatedIssue(string Reason, Lua51Site? Site = null);

public sealed record FlowchartRelatedCoverage(int ReusedResources, int CandidateGroups, int Prefixes,
    int PrefixBytes, int FullGroups, int GroupBytes, int Bundles, int BundleBytes, int Chunks,
    int UnsupportedOperations, bool IsPartial);

/// <summary>Both serialized key locations for a supplemental chunk. No inferred chapter ownership.</summary>
public sealed record FlowchartRelatedChunkProof(FlowchartTypedLink Declaration, Lua51EvidenceSource Chunk,
    ulong Key, DecodedExtent DeclarationKeyExtent, DecodedExtent BundleKeyExtent);

/// <summary>
/// Matching static observations in the supplied scope. Reads and writes are independent lists,
/// not directed edges, proof of persistence, invocation, order or gameplay reachability.
/// </summary>
public sealed record FlowchartRelatedEvidenceResult(SourceRevision Revision, FlowchartVariableOwner Owner,
    Guid VariableId, FlowchartRelatedStatus Status, bool IsPartial,
    FlowchartEvidenceSource? VariableGroup, DecodedExtent? OwnerExtent, DecodedExtent? ContextExtent,
    FlowchartVariableBinding? Variable,
    IReadOnlyList<FlowchartRelatedSite> Reads, IReadOnlyList<FlowchartRelatedSite> Writes,
    IReadOnlyList<FlowchartRelatedIssue> Issues)
{
    /// <summary>Unrelated declaration collisions do not qualify or invalidate an exact target access.</summary>
    public IReadOnlyList<FlowchartVariableCollision> UnrelatedCollisions { get; internal init; } = [];
    public Lua51Site? SelectedAccess { get; internal init; }
    public FlowchartRelatedCoverage? Coverage { get; internal init; }
    public IReadOnlyList<FlowchartEvidenceSource> Sources { get; internal init; } = [];
    public IReadOnlyList<FlowchartRelatedChunkProof> SupplementalChunks { get; internal init; } = [];
    internal long RetainedBytes { get; init; }
}

/// <summary>Owns only the supplemental lease and budget. The caller keeps its chapter open.</summary>
public sealed class FlowchartRelatedInspection : IDisposable
{
    private readonly FlowchartEvidenceResult existing;
    private readonly ArchiveSourceSession.Lease? lease;
    private readonly AssetMemoryBudget.Reservation reservation;
    private readonly long generation;
    private readonly Func<long, bool> isCurrent;
    private IFlowchartDiscoverySource? source;
    private FlowchartRelatedEvidenceResult? result;

    internal FlowchartRelatedInspection(FlowchartRelatedEvidenceResult value, FlowchartEvidenceResult existing,
        ArchiveSourceSession.Lease? lease, AssetMemoryBudget.Reservation reservation, long generation,
        Func<long, bool> isCurrent, IFlowchartDiscoverySource source)
    {
        result = value;
        this.existing = existing;
        this.lease = lease;
        this.reservation = reservation;
        this.generation = generation;
        this.isCurrent = isCurrent;
        this.source = source;
    }

    public FlowchartRelatedEvidenceResult GetCurrent()
    {
        var value = result ?? throw new ObjectDisposedException(nameof(FlowchartRelatedInspection));
        try
        {
            if (!isCurrent(generation)) throw new OperationCanceledException("Related selection changed.");
            var current = source ?? throw new ObjectDisposedException(nameof(FlowchartRelatedInspection));
            if (!current.Reliable || current.Revision != value.Revision)
                throw new InvalidDataException("Changed related evidence source.");
            current.EnsureCurrent();
            if (existing.GetCurrent().Revision != value.Revision) throw new InvalidDataException("Related source changed.");
            return value;
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref result, null) is null) return;
        source = null;
        try { lease?.Dispose(); }
        finally { reservation.Dispose(); }
    }
}
