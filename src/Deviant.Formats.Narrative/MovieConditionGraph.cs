using Deviant.Assets;

namespace Deviant.Formats.Narrative;

public enum MovieConditionStatus
{
    ScriptExpression, RegistryExpression, NeedsRegistry, NoTarget, MissingAlias, MissingOwner,
    MissingExpression, NonLocalContext, Ambiguous, Malformed, IncompleteScope, UnboundCollection, Limit
}

/// <summary>Proof that this exact declaration belongs to a typed collection in the supplied registry.</summary>
public sealed record MovieConditionMembership(uint GroupId, ResourceIdentity Collection, uint CollectionId,
    SourceExtent CollectionSource, DecodedExtent Member, bool UsedNegativeMarkerCoverage);

/// <summary>Stored declaration only. Retain the expression's digest and byte span, never an executable value.</summary>
public sealed record MovieExpressionDeclaration(ResourceIdentity Resource, SourceExtent Source,
    ulong OwnerId, DecodedExtent OwnerGuid, long ComponentOffset, long ArrayOffset,
    ulong EntryId, DecodedExtent EntryGuid, string? Name, DecodedExtent Expression, string ExpressionSha256,
    MovieConditionMembership? Membership)
{
    /// <summary>Optional stored label for display only. Never used to resolve an owner.</summary>
    public string? OwnerLabel { get; init; }
}

/// <summary>One independently framed SCPTCOND v2 reference. The two keys have separate namespaces.</summary>
public sealed record MovieConditionReference(int StartOffset, int EndOffset, string ActionSha256,
    MoviePhysicalTiming Timing, MovieScriptCondition Keys, MovieRelativeTarget Alias,
    MovieConditionStatus Status, string? Reason, MovieExpressionDeclaration? Declaration = null)
{
    public int AliasKeyOffset => Keys.PayloadOffset;
    public int ExpressionKeyOffset => Keys.PayloadOffset + 8;
    public MovieAddressReference? Target => Alias.SelectedSlot switch
    {
        MovieAddressSlot.Primary => Alias.Primary,
        MovieAddressSlot.Fallback => Alias.Fallback,
        _ => null
    };
}

/// <summary>Static reference graph for explicitly selected actions in one source revision.
/// A resolved expression does not establish evaluation, branching, execution order or reachability.</summary>
public sealed record MovieConditionGraph(ResourceIdentity Script, uint ScriptId, SourceRevision Revision,
    SourceExtent Source, int TrailerOffset, string TrailerSha256, IReadOnlyList<MovieConditionReference> References)
{
    public int ResolvedCount => References.Count(r => r.Declaration != null);
    public bool HasUnresolvedReferences => ResolvedCount != References.Count;
}
