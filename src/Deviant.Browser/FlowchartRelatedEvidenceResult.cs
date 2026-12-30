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
}
