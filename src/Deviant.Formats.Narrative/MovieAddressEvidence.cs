using Deviant.Assets;

namespace Deviant.Formats.Narrative;

public enum MovieRelativeTargetKind
{
    Null, AddressCandidate, DirectObject, FallbackObject, MissingAlias, MissingTarget,
    NonLocalContext, Ambiguous, Malformed
}

public enum MovieAddressSlot { Primary, Fallback }

/// <summary>Exact stored value, including its encoding and script-relative byte position.</summary>
public sealed record MovieAddressNumber(double Value, QdPropertyNumberEncoding Encoding, ulong Bits, long Offset);
public sealed record MovieAddressVector(MovieAddressNumber? X, MovieAddressNumber? Y,
    MovieAddressNumber? Z, MovieAddressNumber? W, long AttributeOffset);
public sealed record MovieAddressAngles(MovieAddressNumber Head, MovieAddressNumber Pitch,
    MovieAddressNumber Roll, long AttributeOffset);

/// <summary>Authored fields only. This value never claims runtime attachment or placement.</summary>
public sealed record MovieStoredAddress(ulong ObjectGuid, long GuidOffset, long ComponentOffset,
    long TransformOffset, MovieAddressVector Position, MovieAddressAngles Rotation, MovieAddressVector? Scale)
{
    // Deliberately narrower than inspection. Do not evaluate extensions or variable-backed attributes.
    public bool LiteralTransformOnly { get; init; }
}

/// <summary>A missing ObjectId and an explicitly stored zero remain distinct.</summary>
public sealed record MovieAddressReference(long AttributeOffset, ulong? ObjectId, long? ObjectIdOffset,
    MovieAliasTargetContextEvidence Context);

/// <summary>Direct and fallback object references may point to moving objects. No runtime binding is implied.</summary>
public sealed record MovieRelativeTarget(MovieRelativeTargetKind Kind, string? Reason = null,
    long? AliasGuidOffset = null, MovieAddressReference? Primary = null, MovieAddressReference? Fallback = null,
    MovieAddressSlot? SelectedSlot = null, MovieStoredAddress? Address = null);

public sealed record MovieActionAddress(int StartOffset, int EndOffset, string ActionSha256,
    MovieTypedReference Clip, MovieAnimationAliasKeys Keys, int KeysOffset, MovieRelativeTarget RelativeTo)
{
    public int RelativeToOffset => KeysOffset + 8;
}

/// <summary>Independent, explicitly located actions. Offsets are relative to the start of this script.</summary>
public sealed record MovieAddressEvidence(ResourceIdentity Script, uint ScriptId, SourceRevision Revision,
    SourceExtent Source, int TrailerOffset, string TrailerSha256, IReadOnlyList<MovieActionAddress> Actions);
