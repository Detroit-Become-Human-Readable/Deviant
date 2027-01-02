using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>Names a private project copy. Owner records origin only, never authority to patch the original.</summary>
public sealed record ProjectTextureVersion(Guid Project, Guid Copy, int Revision, MaterialSlotReceipt Owner,
    string CatalogSha256, string FileTextSha256, DecodedExtent FileTextRange, uint PayloadId,
    SourceExtent Stored, NativeTextureMipSource Mip, bool IsSrgb, string? ReplacementSha256);

/// <summary>One reversible edit of an independently owned project texture in memory. The local
/// document consists of its entire binding table, one standalone FILETEXT record and one ETF.
/// No archive paths, export plans, shared source mutation or on-disk commits.</summary>
public sealed class ProjectTextureTransaction : IDisposable
{
    private readonly object gate = new();
    private readonly AssetMemoryBudget budget;
    private readonly IDisposable reservation;
    private NativeTextureSource? original;
    private NativeTextureSource? edited;
    private ProjectTextureVersion current;
    private readonly ProjectTextureVersion initial;

    private ProjectTextureTransaction(AssetMemoryBudget budget, IDisposable reservation,
        NativeTextureSource source, ProjectTextureVersion version)
    {
        this.budget = budget;
        this.reservation = reservation;
        original = source;
        current = initial = version;
    }

    public ProjectTextureVersion Current
    {
        get { lock (gate) { ObjectDisposedException.ThrowIf(original == null, this); return current; } }
    }

    public static ProjectTextureTransaction CreatePrivateCopy(Guid project,
        ReadOnlySpan<MaterialSlotReceipt> bindings, NativeTextureSource source,
        AssetMemoryBudget budget, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested();
        // This is the complete owner table of a newly allocated, isolated copy.
        // A catalog lookup or a local census alone cannot establish archive exclusivity.
        if (project == Guid.Empty || bindings.Length != 1 || bindings[0] is not { } owner)
            throw new InvalidDataException("A private texture needs exactly one project slot.");
        owner.Check();
        var m = source.Metadata;
        var index = owner.Revision.IndexContentId;
        if (source.CompanionLease != null || source.PreviewDimension != null || source.CatalogBindingCount != 1 ||
            source.Revision != owner.Revision || source.Container.Identity != new ResourceIdentity(index, owner.Key.Container) ||
            source.CatalogIdentity != new ResourceIdentity(index, owner.Catalog) || !MaterialSlotReceipt.Digest(source.CatalogSha256) ||
            source.NativeTextureIdentity != new ResourceIdentity(index, owner.Key.Container, owner.TextureMember) ||
            source.SelectedIdentity != new ResourceIdentity(index, owner.TextureResource) ||
            source.Payloads is not [{ Type: 2229 } payload] || payload.Identity != source.SelectedIdentity ||
            m.References is not [{ Sequence: 0 } link] || link.CatalogOwner != source.CatalogIdentity ||
            link.CatalogReferenceIndices is not [>= 0] || link.Resolution.Status != ReferenceStatus.Unique ||
            link.Resolution.Candidates is not [var target] || target != payload.Identity)
            throw new InvalidDataException("Unresolved, shared or foreign project texture binding.");
        if (m.FirstByte != 0 || m.SizeGroupSelector != 1 || m.MipSizeCount != 1 || m.DescriptorCount != 1 ||
            m.PostSelectorBoolean || m.RawPostSelectorBoolean != 0 || m.SkipLodSizeTables ||
            m.Mip0Width is 0 or > 2048 || m.Mip0Height is 0 or > 2048 ||
            m.LodDescriptors is not [var descriptor] || m.MipByteLengthGroups is not [[var size]] ||
            m.RawFixedPrefix84.Length != 84 || m.RawFixedPrefix84[13] != 0 || m.RawFixedPrefix84[14] > 1 ||
            m.ExactConsumedDecodedExtent != new DecodedExtent(source.Container.Identity, 0, source.MetadataBytes.Length) ||
            source.MetadataBytes.Length is < 112 or > 1024 || source.Container.Type != 29 ||
            source.Container.OriginalBytes.Length != source.MetadataBytes.Length ||
            !source.Container.OriginalBytes.Span.SequenceEqual(source.MetadataBytes.Span) ||
            source.Container.Sha256 != source.MetadataSha256 || source.Container.Extent.PayloadSha256 != source.MetadataSha256 ||
            source.Container.Extent.Length != source.MetadataBytes.Length || m.OriginalPhysicalExtents is not [var origin] ||
            origin != source.Container.Extent || !ValidExtent(origin) || !ValidExtent(payload.Extent) ||
            (string.Equals(origin.RelativeSource, payload.Extent.RelativeSource, StringComparison.OrdinalIgnoreCase) &&
                origin.Offset < payload.Extent.Offset + payload.Extent.Length && payload.Extent.Offset < origin.Offset + origin.Length) ||
            payload.OriginalBytes.Length is < 64 or > TextureBufferPatternInspector.MaximumStoredBytes ||
            payload.Extent.Length != payload.OriginalBytes.Length || payload.Extent.PayloadSha256 != payload.Sha256)
            throw new InvalidDataException("Expected one standalone unconverted BGRA8 mip and its complete ETF.");
        int length = checked(m.Mip0Width * m.Mip0Height * 4);
        int padded = (length + 255) & ~255;
        if (size != length || link.FollowingUInt32 != padded)
            throw new InvalidDataException("Incorrect mip or allocation size.");

        var held = budget.Reserve(checked(65536 + 2L * payload.OriginalBytes.Length), "project texture and undo");
        try
        {
            using var scratch = Scratch(budget, payload.OriginalBytes.Length, padded);
            var metadata = source.MetadataBytes.ToArray();
            var stored = payload.OriginalBytes.ToArray();
            if (Hash(metadata) != source.MetadataSha256 || Hash(stored) != payload.Sha256 ||
                BinaryPrimitives.ReadUInt32LittleEndian(stored.AsSpan(TextureBufferPatternInspector.HeaderLength + 8)) != padded)
                throw new InvalidDataException("Stale project source bytes or decoded length.");
            var copy = m with
            {
                RawFixedPrefix84 = m.RawFixedPrefix84.ToArray(), LodDescriptors = [descriptor],
                MipByteLengthGroups = [[size]], OriginalPhysicalExtents = [origin],
                References = [link with { CatalogReferenceIndices = [link.CatalogReferenceIndices[0]],
                    Resolution = link.Resolution with { Candidates = [target] } }]
            };
            TextureFileTextV24Writer.VerifyOriginal(copy, metadata, token);
            var local = source with { Metadata = copy, MetadataBytes = metadata,
                Container = source.Container with { OriginalBytes = metadata },
                Payloads = [payload with { OriginalBytes = stored }] };
            var decoded = Decode(local, token);
            var version = new ProjectTextureVersion(project, Guid.NewGuid(), 0, owner, source.CatalogSha256,
                source.MetadataSha256, copy.ExactConsumedDecodedExtent, payload.Id, payload.Extent,
                decoded.SupportedMips[0], decoded.Document.Info.IsSrgb, null);
            token.ThrowIfCancellationRequested();
            return new(budget, held, local, version);
        }
        catch { held.Dispose(); throw; }
    }

    public ProjectTextureVersion Apply(ProjectTextureVersion expected, MaterialOverrideManifest journal,
        ReadOnlySpan<byte> replacementDds, CancellationToken token = default)
    {
        lock (gate)
        {
            var source = RequireCurrent(expected, token);
            if (edited != null || replacementDds.Length is < 128 or > MaterialOverrideManifest.MaximumReplacementBytes)
                throw new InvalidDataException("Undo the active edit first or check replacement size.");
            ArgumentNullException.ThrowIfNull(journal);
            if (journal.IsReadOnly || journal.Active().Any(x => x.Source != expected.Owner &&
                (x.Source.TextureResource == expected.Owner.TextureResource ||
                    (x.Source.Key.Container == expected.Owner.Key.Container &&
                        (x.Source.TextureMember == expected.Owner.TextureMember ||
                            (x.Source.Key.MeshMember == expected.Owner.Key.MeshMember && x.Source.Key.Group == expected.Owner.Key.Group &&
                                x.Source.Key.Primitive == expected.Owner.Key.Primitive))))))
                throw new InvalidDataException("Unresolved project history or shared texture edit.");
            var payload = source.Payloads[0];
            int padded = checked((int)source.Metadata.References[0].FollowingUInt32);
            using var scratch = Scratch(budget, payload.OriginalBytes.Length, padded, replacementDds.Length);
            byte[] bytes = replacementDds.ToArray();
            journal.Validate(expected.Owner, bytes);
            var replacement = new DdsTextureReader().Read(bytes);
            var before = Decode(source, token);
            if (before.SupportedMips[0] != expected.Mip) throw new InvalidDataException("Original mip changed.");
            var bgra = TextureBgra8Channels.ReorderRgba8ForBgra8(before.Document, replacement, token);
            if (Hash(bgra) == expected.Mip.DecodedSha256) throw new InvalidDataException("No pixel change.");
            // The only admissible decoded range starts at zero. Do not write aligned tail padding.
            var candidate = DetachedTextureBufferWriter.RewriteLiteralRanges(payload.OriginalBytes.Span,
                payload.Identity, source.Revision, expected.Stored, payload.Type, padded,
                [new(0, expected.Mip.DecodedSha256, bgra)], token);
            if (candidate.ChangedLiteralSegments.Count == 0 || candidate.StoredBytes.Length != payload.Extent.Length ||
                candidate.OriginalExtent != expected.Stored || candidate.Kind != TextureBufferPatternKind.Raw)
                throw new InvalidDataException("Unexpected edited ETF extent.");
            var next = payload with { OriginalBytes = candidate.StoredBytes, Sha256 = candidate.CandidateSha256,
                Extent = payload.Extent with { PayloadSha256 = candidate.CandidateSha256 } };
            var pending = source with { Payloads = [next] };
            var after = Decode(pending, token);
            var decoder = new DdsTextureDecoder();
            var rgba = decoder.ViewRgbaSubresource(replacement, replacement.DefaultSelection, token);
            var verified = decoder.DecodeMip(after.Document);
            if (after.SupportedMips[0].DecodedSha256 != Hash(bgra) || verified.IsSrgb != expected.IsSrgb ||
                !verified.Rgba8.Span.SequenceEqual(rgba.Rgba8.Span))
                throw new InvalidDataException("Reopened native pixels do not match the project replacement.");
            var result = expected with { Revision = checked(expected.Revision + 1), Stored = next.Extent,
                Mip = after.SupportedMips[0], ReplacementSha256 = Hash(bytes) };
            RequireCurrent(expected, token);
            edited = pending;
            return current = result;
        }
    }

    public ProjectTextureVersion Undo(ProjectTextureVersion expected, CancellationToken token = default)
    {
        lock (gate)
        {
            RequireCurrent(expected, token);
            if (edited == null) throw new InvalidOperationException("No project texture edit to undo.");
            var prior = original!;
            using var scratch = Scratch(budget, prior.Payloads[0].OriginalBytes.Length,
                checked((int)prior.Metadata.References[0].FollowingUInt32));
            if (Decode(prior, token).SupportedMips[0] != initial.Mip)
                throw new InvalidDataException("Original mip failed verification.");
            var restored = initial with { Revision = checked(expected.Revision + 1) };
            RequireCurrent(expected, token);
            edited = null;
            return current = restored;
        }
    }

    /// <summary>Returns a detached copy for the project. The caller owns its storage.</summary>
    public byte[] Read(ProjectTextureVersion expected, CancellationToken token = default)
    {
        lock (gate)
        {
            var data = RequireCurrent(expected, token).Payloads[0].OriginalBytes;
            using var copy = budget.Reserve(data.Length, "project texture copy");
            RequireCurrent(expected, token);
            return data.ToArray();
        }
    }

    // The caller owns the returned mip. Never expose ETF padding or the retained source.
    internal byte[] PreviewBgra(ProjectTextureVersion expected, CancellationToken token, bool useOriginal = false)
    {
        lock (gate)
        {
            var source = RequireCurrent(expected, token);
            if (useOriginal) source = original!;
            using var scratch = Scratch(budget, source.Payloads[0].OriginalBytes.Length,
                checked((int)source.Metadata.References[0].FollowingUInt32));
            var decoded = Decode(source, token);
            var level = decoded.Document.Subresources.Single();
            if (decoded.SupportedMips[0] != (useOriginal ? initial.Mip : expected.Mip) ||
                level.EncodedLength != checked(expected.Mip.Width * expected.Mip.Height * 4))
                throw new InvalidDataException("Unexpected private texture preview extent.");
            RequireCurrent(expected, token);
            return decoded.Document.OriginalBytes.Slice(checked((int)level.SourceOffset), level.EncodedLength).ToArray();
        }
    }

    private NativeTextureSource RequireCurrent(ProjectTextureVersion expected, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(original == null, this);
        token.ThrowIfCancellationRequested();
        if (expected != current) throw new InvalidDataException("Foreign or stale project texture revision.");
        return edited ?? original;
    }

    private static NativeTextureDecodedDocument Decode(NativeTextureSource source, CancellationToken token)
    {
        var decoded = new NativeTextureDecoder().ReadDetailed(source, token);
        var p = source.Payloads[0];
        if (decoded.Conversion != null || decoded.Document.Info.Format != TextureStorageFormat.Bgra8 ||
            decoded.TotalMipCount != 1 || decoded.OmittedMipIndices.Count != 0 || decoded.SupportedMips is not [var mip] ||
            mip.Face != null || mip.MipIndex != 0 || mip.Identity != p.Identity || mip.OriginalSha256 != p.Sha256 ||
            mip.MipExtent != new DecodedExtent(p.Identity, 0, checked(mip.Width * mip.Height * 4)))
            throw new InvalidDataException("Expected a complete original BGRA8 mip.");
        return decoded;
    }

    private static bool ValidExtent(SourceExtent extent) =>
        extent.Offset >= 0 && extent.Length > 0 && extent.Offset <= long.MaxValue - extent.Length &&
        extent.RelativeSource is { Length: > 0 and <= 255 } name && name != "." && name != ".." &&
        name == name.Trim() && !name.Any(char.IsControl) && name.IndexOfAny(['/', '\\', ':']) < 0;

    private static IDisposable Scratch(AssetMemoryBudget budget, int stored, int padded, int replacement = 0) =>
        budget.Reserve(checked((8L << 20) + 10L * stored + 12L * padded + 3L * replacement), "project texture validation");

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public void Dispose()
    {
        lock (gate)
        {
            if (original == null) return;
            original = edited = null;
            reservation.Dispose();
        }
    }
}
