using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Containers;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>Exact active edit requested by the caller. The journal hash covers additive fields too.</summary>
public sealed record MaterialExportSelection(int ProjectRevision, string JournalSha256,
    MaterialSlotReceipt Original, string ReplacementSha256)
{
    public static MaterialExportSelection FromProject(MaterialOverrideProject project, MaterialSlotKey key)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(key);
        if (project.IsReadOnly) throw new NotSupportedException("Select a supported current material project.");
        var edit = project.Journal.Active().SingleOrDefault(e => e.Source.Key == key);
        if (edit.Source == null) throw new InvalidDataException("No active replacement for this slot.");
        return new(project.Revision, Convert.ToHexStringLower(SHA256.HashData(project.Journal.ToUtf8())),
            edit.Source, edit.ReplacementSha256);
    }
}

/// <summary>The verified physical extent can cover only a prefix of the indexed row.</summary>
public sealed record MaterialStoredSource(ResourceRecord Row, SourceExtent Verified);
public sealed record MaterialDecodedRange(DecodedExtent Extent, string Sha256);
public sealed record MaterialMemberSource(string Member, MaterialDecodedRange DirectoryEntry,
    MaterialDecodedRange Header, MaterialDecodedRange Payload);
public sealed record MaterialTextureReference(int Sequence, long ResourceOrdinal,
    ImmutableArray<int> CatalogReferenceIndices, uint FollowingUInt32);
public sealed record MaterialImageProfile(int Width, int Height, int Mips, string Format, bool IsSrgb);
public sealed record MaterialReplacementProfile(MaterialImageProfile Original, MaterialImageProfile Replacement,
    int ReplacementBytes, bool ColorSpaceMatches);

/// <summary>Review metadata for a single primitive use. Never a patch or an authorization to write.</summary>
public sealed record MaterialExportPlan(MaterialExportSelection Selection,
    MaterialStoredSource CatalogTable, MaterialStoredSource ContainerMetadata, uint DataVersion,
    MaterialDecodedRange Directory, MaterialMemberSource Mesh, MaterialDecodedRange Primitive,
    MaterialMemberSource Shader, MaterialDecodedRange Slot, MaterialDecodedRange SlotReference,
    MaterialMemberSource Texture, string FileTextMember, MaterialDecodedRange FileText,
    string FileTextRoundTripSha256,
    ImmutableArray<MaterialTextureReference> References, ImmutableArray<MaterialStoredSource> Payloads,
    ImmutableArray<NativeTextureMipSource> Mips, MaterialReplacementProfile Dds,
    MaterialNativeTextureLayout NativeLayout,
    int OtherActiveEditsOnPrimitive, int OtherActiveEditsWithSameBaseResource)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public int Version => 1;
    public string IndexParser => IndexLayout.ParserVersion;
    public string DirectoryParser => NativeObjectDirectoryReader.Version;
    public string SlotParser => TextureUsageReader.Version;
    public string FileTextParser => TextureFileTextV24Reader.Version;
    public string TextureDecoder => NativeTextureDecoder.Version;
    public string Scope => "SelectedPrimitiveSlot";
    public string DirectDependencies => "Verified";
    public string TransitiveDependencies => "Unresolved";
    public string SharedUseOutsideProject => "Unresolved";
    public string ShaderRole => "Unresolved";
    public string NativeWrite => "Unsupported";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeMaterialLocalUseReport? LocalUses { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LocalUseDiagnostic { get; init; }
    public MaterialDetachedCandidateEligibility DetachedCandidate => MaterialDetachedCandidateEligibility.Evaluate(this);
    public byte[] ToUtf8() => JsonSerializer.SerializeToUtf8Bytes(this, Json);
}
