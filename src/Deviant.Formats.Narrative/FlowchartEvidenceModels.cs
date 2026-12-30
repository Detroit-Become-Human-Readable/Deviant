using Deviant.Assets;

namespace Deviant.Formats.Narrative;

/// <summary>Full object identity within a group. Empty context selects the local declaration.</summary>
public sealed record FlowchartVariableOwner(ulong ObjectId, string Context);

/// <summary>A stored reference, without a claim of global uniqueness or runtime activation.</summary>
public sealed record FlowchartObjectReference(FlowchartVariableOwner Target,
    DecodedExtent ObjectIdExtent, DecodedExtent ContextExtent);

/// <summary>Names and IDs come from the same variable entry. Value types remain native hashes.</summary>
public sealed record FlowchartVariableBinding(string Name, Guid Id, uint EntryTypeHash,
    uint ValueTypeHash, DecodedExtent EntryExtent, DecodedExtent NameExtent, DecodedExtent IdExtent,
    DecodedExtent ValueAttributeExtent, FlowchartObjectReference? ObjectReference);

public enum FlowchartVariableCollisionKind { Id, ExactName, CaseInsensitiveName }

/// <summary>Both source fields are identified without exposing the unrelated names or IDs.</summary>
public sealed record FlowchartVariableCollision(FlowchartVariableCollisionKind Kind,
    DecodedExtent First, DecodedExtent Duplicate);

/// <summary>
/// Evidence for one selected declaration only. Extents are relative to the original group,
/// including opaque fields in each entry. No defaults or player state are inferred.
/// </summary>
public sealed record FlowchartVariableContainer(ResourceIdentity Identity, SourceRevision Revision,
    uint GroupId, SourceExtent Source, FlowchartVariableOwner Owner, DecodedExtent OwnerExtent,
    DecodedExtent? ContextExtent, DecodedExtent VariablesExtent,
    IReadOnlyList<FlowchartVariableBinding> Variables)
{
    /// <summary>Set only for a single-ID projection. VariablesExtent always identifies the full source array.</summary>
    public Guid? SelectedVariableId { get; internal init; }
    public IReadOnlyList<FlowchartVariableCollision> UnrelatedCollisions { get; internal init; } = [];
}
