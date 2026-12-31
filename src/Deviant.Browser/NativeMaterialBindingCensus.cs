using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

public enum NativeStoredBindingStatus { Unbound, Unique, Missing, Ambiguous, Unsupported }
public enum NativeMaterialCensusScope { Directory, MeshSlots, TexturePayloads }
public sealed record NativeMaterialCensusGap(NativeMaterialCensusScope Scope, string Code,
    ResourceIdentity? Member = null, int? Group = null, int? Primitive = null, int? Slot = null, string? Diagnostic = null);

public sealed record NativeMaterialPrimitiveObservation(ResourceIdentity Mesh, int Group, int Primitive,
    DecodedExtent PartExtent, string PartSha256, ResourceReference Material,
    NativeStoredBindingStatus Status, ImmutableArray<ResourceIdentity> ShaderCandidates);
public sealed record NativeMaterialShaderSlotObservation(ResourceIdentity Shader, int Slot,
    uint Type, uint Id, DecodedExtent Extent, string Sha256, NativeStoredBindingStatus Status,
    ImmutableArray<ResourceIdentity> TextureCandidates, int ResolvedPrimitiveCount);
public sealed record NativeMaterialPrimitiveSlotUse(ResourceIdentity Mesh, int Group, int Primitive,
    ResourceIdentity Shader, int Slot, NativeStoredBindingStatus Status,
    ImmutableArray<ResourceIdentity> TextureCandidates, DecodedExtent SlotExtent, string SlotSha256);
public sealed record NativeMaterialPayloadReference(int Sequence, uint Type, string Id, uint FollowingUInt32,
    ReferenceStatus Status, ImmutableArray<ResourceIdentity> Candidates, ImmutableArray<int> CatalogReferenceIndices);
public sealed record NativeMaterialTextureObservation(ResourceIdentity Texture, string FrameSha256,
    ResourceIdentity? Catalog, DecodedExtent? FileTextExtent, string? FileTextSha256,
    ImmutableArray<NativeMaterialPayloadReference> PayloadReferences);
public sealed record NativeMaterialOtherType(uint Type, int Frames);
public sealed record NativeMaterialFrameObservation(ResourceIdentity Member, uint Type, string Sha256,
    bool Parsed, int? StoredChildCount = null, DecodedExtent? UnparsedSuffixExtent = null,
    string? UnparsedSuffixSha256 = null);

/// <summary>Optional supplied catalog relationship evidence. Its archive pin must be established by the caller.</summary>
public sealed record NativeMaterialCensusCatalog(TextureCatalogMembership Membership, AssetRelationship Companion);

public sealed record NativeMaterialCensusLimits(int MaximumFrames = 16_384,
    int MaximumMetadataBytes = 32 * 1024 * 1024, int MaximumObservations = 100_000)
{
    internal void Validate()
    {
        if (MaximumFrames is < 1 or > NativeObjectDirectoryReader.MaximumObjects ||
            MaximumMetadataBytes is < 1 or > NativeMeshDataReader.MaximumMetadataBytes ||
            MaximumObservations is < 1 or > 200_000) throw new ArgumentOutOfRangeException(nameof(NativeMaterialCensusLimits));
    }
}

/// <summary>
/// Deterministic evidence for the supplied framed directory, including every stored primitive
/// and observed SHADCUST slot in the supported schema. Never evidence of archive-wide exclusivity.
/// </summary>
public sealed record NativeMaterialBindingCensus(ResourceIdentity Container, SourceRevision Revision,
    string DirectorySha256, string FramesSha256, int DeclaredFrames, int ObservedFrames,
    ImmutableArray<NativeMaterialPrimitiveObservation> Primitives,
    ImmutableArray<NativeMaterialShaderSlotObservation> ShaderSlots,
    ImmutableArray<NativeMaterialPrimitiveSlotUse> PrimitiveSlots,
    ImmutableArray<NativeMaterialTextureObservation> Textures,
    ImmutableArray<NativeMaterialFrameObservation> FrameOutcomes,
    ImmutableArray<NativeMaterialOtherType> OtherTypes,
    ImmutableArray<NativeMaterialCensusGap> Gaps, bool LimitReached)
{
    public bool StoredMeshSlotCoverageComplete => !LimitReached && DeclaredFrames == ObservedFrames &&
        !Gaps.Any(gap => gap.Scope is NativeMaterialCensusScope.Directory or NativeMaterialCensusScope.MeshSlots);
    public bool CatalogPayloadCoverageComplete => !LimitReached && DeclaredFrames == ObservedFrames &&
        !Gaps.Any(gap => gap.Scope is NativeMaterialCensusScope.Directory or NativeMaterialCensusScope.TexturePayloads);
    public string SharedUseOutsideSuppliedScope => "Unresolved";
    public string Scope => "SuppliedDirectoryStoredMeshAndShaderSlots";
}

/// <summary>Read-only bounded native metadata census. No mesh geometry, texture payload or filesystem access.</summary>
public static class NativeMaterialBindingCensusReader
{
    public static NativeMaterialBindingCensus ReadDirectory(NativeObjectDirectoryDocument supplied,
        IReadOnlyList<SourceExtent> physicalExtents, NativeMaterialCensusCatalog? catalog = null,
        NativeMaterialCensusLimits? limits = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(supplied);
        ArgumentNullException.ThrowIfNull(physicalExtents);
        limits ??= new();
        limits.Validate();
        token.ThrowIfCancellationRequested();

        var primitives = new List<NativeMaterialPrimitiveObservation>();
        var slots = new List<NativeMaterialShaderSlotObservation>();
        var uses = new List<NativeMaterialPrimitiveSlotUse>();
        var textures = new List<NativeMaterialTextureObservation>();
        var frameOutcomes = new List<NativeMaterialFrameObservation>();
        var gaps = new List<NativeMaterialCensusGap>();
        ImmutableArray<NativeMaterialOtherType> other = [];
        int declared = 0, observed = 0, observations = 0;
        bool stopped = false;
        string directoryHash = "", framesHash = "";

        // Reparse the exact raw directory/body rather than trusting the supplied Objects projection.
        // The DC_DATA header fields are already retained by the original reader.
        if (supplied.RawDirectory.Length < 24 || supplied.RawDirectory.Length > limits.MaximumMetadataBytes ||
            supplied.RawBody.Length > limits.MaximumMetadataBytes - supplied.RawDirectory.Length)
            return FailDirectory("DirectoryMetadataLimit");
        if (physicalExtents.Count > 4096)
            return FailDirectory("DirectoryPhysicalExtentLimit");
        var rawDirectory = supplied.RawDirectory.ToArray();
        var rawBody = supplied.RawBody.ToArray();
        var sourceExtents = physicalExtents.ToArray();
        directoryHash = Hash(rawDirectory);
        framesHash = Hash(rawBody);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(rawDirectory.AsSpan(20));
        if (count > int.MaxValue || count > limits.MaximumFrames)
            return FailDirectory("DirectoryFrameLimit");
        declared = (int)count;
        if (supplied.BodyExtent.Length is < 0 or > uint.MaxValue ||
            supplied.DataVersion is not (22 or 23))
            return FailDirectory("DirectoryBodyUnavailable");
        var prefix = new byte[rawDirectory.Length + 16];
        rawDirectory.CopyTo(prefix, 0);
        "DC_DATA "u8.CopyTo(prefix.AsSpan(rawDirectory.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(rawDirectory.Length + 8), supplied.DataVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(rawDirectory.Length + 12), (uint)supplied.BodyExtent.Length);
        var parser = new NativeObjectDirectoryReader();
        var parsed = supplied.IsMetadataOnly
            ? parser.ParseMetadata(prefix, rawBody, supplied.Identity, supplied.Revision, supplied.BodyExtent, sourceExtents, token)
            : parser.Parse(prefix, rawBody, supplied.Identity, supplied.Revision, supplied.BodyExtent, sourceExtents, token);
        if (parsed.Value is not { } directory || directory.Objects.Count != declared)
            return FailDirectory("DirectoryReparseFailed", string.Join("; ", parsed.Diagnostics));
        observed = directory.Objects.Count;

        other = directory.Objects.Where(f => f.NativeType is not (2130 or 2133 or 2137))
            .GroupBy(f => f.NativeType).OrderBy(g => g.Key)
            .Select(g => new NativeMaterialOtherType(g.Key, g.Count())).ToImmutableArray();
        var resolver = new NativeReferenceResolver(directory);
        var shaderSlotsByIdentity = new Dictionary<ResourceIdentity, List<int>>();
        var shaderCounts = new Dictionary<ResourceIdentity, int>();

        try
        {
            Admit(other.Length);
            foreach (var shader in directory.Objects.Where(f => f.NativeType == 2133))
            {
                token.ThrowIfCancellationRequested();
                var adapter = new TextureContainerObjectFrame(shader.Identity, shader.DirectoryIndex, shader.NativeType,
                    shader.NativeId, shader.DirectoryEntryExtent, shader.HeaderExtent, shader.PayloadExtent,
                    shader.RawHeader, shader.RawPayload, shader.WrapperFlag, shader.WrapperCount, shader.WrapperKey, shader.ClassCount);
                var parsedSlots = new TextureUsageReader().ParseShaderSlots(adapter, directory.Revision, sourceExtents, token);
                if (parsedSlots.Value is not { } schema)
                {
                    Frame(shader, false);
                    Gap(NativeMaterialCensusScope.MeshSlots, "UnsupportedShaderFrame", shader.Identity,
                        diagnostic: string.Join("; ", parsedSlots.Diagnostics));
                    continue;
                }
                Frame(shader, true, schema.Slots.Count, schema.UnparsedSuffixExtent, Hash(schema.UnparsedSuffixBytes.Span));
                var indices = new List<int>();
                shaderSlotsByIdentity.Add(shader.Identity, indices);
                foreach (var slot in schema.Slots)
                {
                    token.ThrowIfCancellationRequested();
                    NativeStoredBindingStatus state;
                    ImmutableArray<ResourceIdentity> candidates = [];
                    if (!slot.Reference.IsBound) state = NativeStoredBindingStatus.Unbound;
                    else if (slot.Reference.Type != 2137) state = NativeStoredBindingStatus.Unsupported;
                    else
                    {
                        var resolution = resolver.Resolve(new(IdentifierNamespace.Native,
                            slot.Reference.Id.ToString(CultureInfo.InvariantCulture), shader.Identity, slot.Reference.Type));
                        (state, candidates) = ConvertResolution(resolution);
                    }
                    if (state is not (NativeStoredBindingStatus.Unique or NativeStoredBindingStatus.Unbound))
                        Gap(NativeMaterialCensusScope.MeshSlots, "UnresolvedShaderSlot", shader.Identity, slot: slot.SlotOrdinal,
                            diagnostic: state.ToString());
                    Admit();
                    indices.Add(slots.Count);
                    slots.Add(new(shader.Identity, slot.SlotOrdinal, slot.Reference.Type, slot.Reference.Id,
                        slot.Extent, slot.Sha256, state, candidates, 0));
                }
            }

            foreach (var mesh in directory.Objects.Where(f => f.NativeType == 2130))
            {
                token.ThrowIfCancellationRequested();
                if (!new NativeMeshDataReader().TryRead(mesh, out var document, out var error, token) || document == null)
                {
                    Frame(mesh, false);
                    Gap(NativeMaterialCensusScope.MeshSlots, "UnsupportedMeshFrame", mesh.Identity, diagnostic: error);
                    continue;
                }
                Frame(mesh, true, document.Groups.Sum(g => g.Parts.Count));
                for (int group = 0; group < document.Groups.Count; group++)
                for (int primitive = 0; primitive < document.Groups[group].Parts.Count; primitive++)
                {
                    token.ThrowIfCancellationRequested();
                    var part = document.Groups[group].Parts[primitive];
                    NativeStoredBindingStatus status;
                    ImmutableArray<ResourceIdentity> shaderCandidates = [];
                    if (part.Material.ResourceType == 0 && part.Material.Id == "0") status = NativeStoredBindingStatus.Unbound;
                    else if (part.Material.ResourceType != 2133) status = NativeStoredBindingStatus.Unsupported;
                    else (status, shaderCandidates) = ConvertResolution(resolver.Resolve(part.Material));
                    var start = checked((int)(part.Extent.Offset - mesh.PayloadExtent.Offset));
                    int length = checked((int)part.Extent.Length);
                    Admit();
                    primitives.Add(new(mesh.Identity, group, primitive, part.Extent,
                        Hash(mesh.RawPayload.Span.Slice(start, length)), part.Material, status, shaderCandidates));
                    if (status == NativeStoredBindingStatus.Unbound) continue;
                    if (status != NativeStoredBindingStatus.Unique)
                    {
                        Gap(NativeMaterialCensusScope.MeshSlots, "UnresolvedPrimitiveMaterial", mesh.Identity, group, primitive,
                            diagnostic: status.ToString());
                        continue;
                    }
                    var shader = shaderCandidates[0];
                    shaderCounts[shader] = checked(shaderCounts.GetValueOrDefault(shader) + 1);
                    if (!shaderSlotsByIdentity.TryGetValue(shader, out var shaderSlotIndices))
                    {
                        Gap(NativeMaterialCensusScope.MeshSlots, "PrimitiveShaderSchemaUnavailable", mesh.Identity, group, primitive,
                            diagnostic: shader.MemberPath);
                        continue;
                    }
                    foreach (int index in shaderSlotIndices)
                    {
                        token.ThrowIfCancellationRequested();
                        var slot = slots[index];
                        Admit();
                        uses.Add(new(mesh.Identity, group, primitive, shader, slot.Slot, slot.Status,
                            slot.TextureCandidates, slot.Extent, slot.Sha256));
                    }
                }
            }

            bool catalogAvailable = MatchCatalog(catalog, directory, limits.MaximumObservations);
            if (directory.Objects.Any(f => f.NativeType == 2137) && !catalogAvailable)
                Gap(NativeMaterialCensusScope.TexturePayloads, "CatalogAssociationUnresolved", diagnostic:
                    "External FILETEXT resolution requires the actual catalog and its verified companion relationship.");
            foreach (var texture in directory.Objects.Where(f => f.NativeType == 2137))
            {
                token.ThrowIfCancellationRequested();
                var frameHash = Hash(texture.RawPayload.Span);
                if (!catalogAvailable)
                {
                    Frame(texture, false);
                    Admit();
                    textures.Add(new(texture.Identity, frameHash, null, null, null, []));
                    continue;
                }
                if (!new NativeCommonPrefixReader().TryRead(texture, out var common, out var diagnostic, token) || common!.ClassCount != 4)
                {
                    Frame(texture, false);
                    Gap(NativeMaterialCensusScope.TexturePayloads, "UnsupportedTexturePrefix", texture.Identity, diagnostic: diagnostic);
                    Admit();
                    textures.Add(new(texture.Identity, frameHash, catalog!.Membership.CatalogIdentity, null, null, []));
                    continue;
                }
                int end = texture.RawPayload.Length - 12;
                if (end < common.NextClassOffset + 96 || !texture.RawPayload.Span.Slice(end, 8).SequenceEqual("FTEXCRAW"u8) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(texture.RawPayload.Span[(end + 8)..]) != 1)
                {
                    Frame(texture, false);
                    Gap(NativeMaterialCensusScope.TexturePayloads, "UnsupportedTextureFooter", texture.Identity);
                    Admit();
                    textures.Add(new(texture.Identity, frameHash, catalog!.Membership.CatalogIdentity, null, null, []));
                    continue;
                }
                var result = new TextureFileTextV24Reader().Parse(texture.RawPayload.Span, common.NextClassOffset, end,
                    directory.Identity, directory.Revision, texture.PayloadExtent, sourceExtents, catalog!.Membership, token);
                if (result.Value is not { } record)
                {
                    Frame(texture, false);
                    Gap(NativeMaterialCensusScope.TexturePayloads, "UnsupportedFileText", texture.Identity,
                        diagnostic: string.Join("; ", result.Diagnostics));
                    Admit();
                    textures.Add(new(texture.Identity, frameHash, catalog.Membership.CatalogIdentity, null, null, []));
                    continue;
                }
                var pairs = ImmutableArray.CreateBuilder<NativeMaterialPayloadReference>();
                foreach (var reference in record.References)
                {
                    token.ThrowIfCancellationRequested();
                    Admit(checked(1 + reference.Resolution.Candidates.Count + reference.CatalogReferenceIndices.Count));
                    pairs.Add(new(reference.Sequence, reference.Reference.ResourceType ?? 0, reference.Reference.Id,
                        reference.FollowingUInt32, reference.Resolution.Status,
                        reference.Resolution.Candidates.OrderBy(id => id.Key, StringComparer.Ordinal).ToImmutableArray(),
                        reference.CatalogReferenceIndices.ToImmutableArray()));
                    if (reference.Resolution.Status != ReferenceStatus.Unique || reference.Resolution.Candidates.Count != 1 ||
                        reference.Reference.ResourceType is not (2229 or 2230))
                        Gap(NativeMaterialCensusScope.TexturePayloads, "UnresolvedFileTextReference", texture.Identity,
                            diagnostic: $"Reference {reference.Sequence}: {reference.Resolution.Status}");
                }
                string? roundTripSha = null;
                try
                {
                    roundTripSha = Hash(TextureFileTextV24Writer.VerifyOriginal(record,
                        texture.RawPayload.Span.Slice(common.NextClassOffset, end - common.NextClassOffset), token));
                }
                catch (TextureFormatException error)
                {
                    Gap(NativeMaterialCensusScope.TexturePayloads, "FileTextRoundTripFailed", texture.Identity, diagnostic: error.Message);
                }
                Frame(texture, roundTripSha != null, record.References.Count);
                Admit();
                textures.Add(new(texture.Identity, frameHash, catalog.Membership.CatalogIdentity,
                    record.ExactConsumedDecodedExtent, roundTripSha, pairs.ToImmutable()));
            }
        }
        catch (CensusLimitException)
        {
            stopped = true;
            gaps.Add(new(NativeMaterialCensusScope.Directory, "ObservationLimit"));
        }

        for (int i = 0; i < slots.Count; i++)
            slots[i] = slots[i] with { ResolvedPrimitiveCount = shaderCounts.GetValueOrDefault(slots[i].Shader) };
        token.ThrowIfCancellationRequested();
        return Result();

        void Admit(int count = 1)
        {
            if (count < 0 || count > limits.MaximumObservations - observations) throw new CensusLimitException();
            observations += count;
        }
        (NativeStoredBindingStatus Status, ImmutableArray<ResourceIdentity> Candidates) ConvertResolution(ReferenceResolution resolution)
        {
            Admit(resolution.Candidates.Count);
            return (resolution.Status switch
            {
                ReferenceStatus.Unique => NativeStoredBindingStatus.Unique,
                ReferenceStatus.Missing => NativeStoredBindingStatus.Missing,
                ReferenceStatus.Ambiguous => NativeStoredBindingStatus.Ambiguous,
                _ => NativeStoredBindingStatus.Unsupported
            }, resolution.Candidates.OrderBy(id => id.Key, StringComparer.Ordinal).ToImmutableArray());
        }
        void Frame(NativeObjectFrame frame, bool parsed, int? count = null, DecodedExtent? suffix = null, string? suffixHash = null)
        {
            Admit();
            frameOutcomes.Add(new(frame.Identity, frame.NativeType, Hash(frame.RawPayload.Span), parsed, count, suffix, suffixHash));
        }
        void Gap(NativeMaterialCensusScope scope, string code, ResourceIdentity? member = null,
            int? group = null, int? primitive = null, int? slot = null, string? diagnostic = null)
        {
            Admit();
            gaps.Add(new(scope, code, member, group, primitive, slot, diagnostic));
        }
        NativeMaterialBindingCensus FailDirectory(string code, string? diagnostic = null)
        {
            gaps.Add(new(NativeMaterialCensusScope.Directory, code, Diagnostic: diagnostic));
            stopped = code is "DirectoryMetadataLimit" or "DirectoryFrameLimit" or "DirectoryPhysicalExtentLimit";
            return Result();
        }
        NativeMaterialBindingCensus Result() => new(supplied.Identity, supplied.Revision, directoryHash, framesHash,
            declared, observed, primitives.ToImmutableArray(), slots.ToImmutableArray(), uses.ToImmutableArray(),
            textures.ToImmutableArray(), frameOutcomes.OrderBy(frame => frame.Member.Key, StringComparer.Ordinal).ToImmutableArray(),
            other, gaps.ToImmutableArray(), stopped);
    }

    private static bool MatchCatalog(NativeMaterialCensusCatalog? context, NativeObjectDirectoryDocument directory, int maximumObservations)
    {
        if (context == null) return false;
        var membership = context.Membership;
        var companion = context.Companion;
        return membership.Revision == directory.Revision && membership.CatalogIdentity.MemberPath == null &&
            membership.CatalogIdentity.IndexContentId == directory.Identity.IndexContentId &&
            membership.CatalogIdentity != directory.Identity &&
            companion.Source == membership.CatalogIdentity && companion.Reference.Owner == membership.CatalogIdentity &&
            companion.Reference.Namespace == IdentifierNamespace.Archive && companion.Reference.ResourceType == 29 &&
            companion.Evidence is { Verified: true, Source: "COM_CONT v6", PhysicalExtent: { } companionExtent } &&
            companion.NavigationTarget == directory.Identity &&
            membership.SourceReferenceCount is >= 1 and <= LocalizationReferenceReader.MaximumReferenceCount &&
            membership.TextureReferences.Count <= LocalizationReferenceReader.MaximumReferenceCount &&
            membership.TextureReferences.Sum(row => (long)row.Candidates.Count) <= maximumObservations &&
            membership.NonTextureReferenceCount >= 1 &&
            membership.SourceReferenceCount - membership.NonTextureReferenceCount == membership.TextureReferences.Count &&
            TryCatalogIndex(companionExtent, membership, out int companionIndex) &&
            membership.TextureReferences.Select(row => row.ReferenceIndex).Distinct().Count() == membership.TextureReferences.Count &&
            membership.TextureReferences.All(row => row.ReferenceIndex != companionIndex &&
                TryCatalogIndex(row.Extent, membership, out int index) && index == row.ReferenceIndex);
    }

    private static bool TryCatalogIndex(SourceExtent extent, TextureCatalogMembership membership, out int index)
    {
        index = -1;
        var table = membership.CatalogExtent;
        if (table.Offset < 0 || table.Length < 29 || table.Offset > long.MaxValue - table.Length ||
            extent.RelativeSource != table.RelativeSource || extent.Offset < table.Offset || extent.Length != 9)
            return false;
        long relative = extent.Offset - table.Offset;
        if (relative < 20 || relative > table.Length - 9 || (relative - 20) % 9 != 0 ||
            (relative - 20) / 9 >= membership.SourceReferenceCount)
            return false;
        index = checked((int)((relative - 20) / 9));
        return true;
    }


    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private sealed class CensusLimitException : Exception;
}
