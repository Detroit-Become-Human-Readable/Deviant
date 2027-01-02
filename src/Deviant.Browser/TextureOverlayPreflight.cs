using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>Read-only evidence of deterministic detached replay of a selected texture slot.
/// Neither the selected binding nor its local use establishes global texture exclusivity.</summary>
public sealed record TextureOverlayReplay(MaterialSlotReceipt Owner, string OriginalEtfSha256,
    string EditedEtfSha256, string OriginalMipSha256, string EditedMipSha256, int Width, int Height,
    bool IsSrgb, bool FreshSelectedBindingVerified)
{
    public string NativeWrite => "Unsupported";
    public string SharedUseOutsideSelection => "Unresolved";
}

public static class TextureOverlayPreflight
{
    /// <summary>Open the exact currently selected model slot through the existing archive reader.
    /// Nothing is stored. The revision stamp is installation-specific; do not silently rebase it.</summary>
    public static async Task<TextureOverlayReplay> InspectArchiveAsync(TextureOverlayPackage package,
        NativeTextureSession textures, NativeContainerLease container, ResourceIdentity catalog,
        MaterialSlotKey key, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(textures);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(key);
        token.ThrowIfCancellationRequested();
        var owner = package.Receipt.Owner;
        owner.Check();
        if (!container.Snapshot.IndexStamp.Reliable || !container.Snapshot.ReliableVolumeStamps ||
            owner.Revision != container.Revision || owner.Key != key || owner.Catalog != catalog.Ordinal)
            throw new InvalidDataException("The overlay does not belong to the current archive revision and slot.");
        var replay = await NativeMaterialSlotReader.CaptureAsync(textures, container, catalog, key,
            async binding =>
            {
                var result = ReplayDetached(package,binding.Receipt,binding.Source,container.MemoryBudget,token);
                using (container.MemoryBudget.Reserve(NativeTextureSession.MaximumResourceBytes,"overlay source revalidation"))
                    await textures.RevalidateAsync(binding.Source,token).ConfigureAwait(false);
                return result;
            },
            token).ConfigureAwait(false);
        container.EnsureUnchanged();
        token.ThrowIfCancellationRequested();
        return replay with { FreshSelectedBindingVerified = true };
    }

    /// <summary>Compare supplied source evidence and reconstruct the edit in memory. This method
    /// does not open or certify any physical archive and returns no modified native bytes.</summary>
    public static TextureOverlayReplay ReplayDetached(TextureOverlayPackage package, MaterialSlotReceipt current,
        NativeTextureSource source, AssetMemoryBudget budget, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested();
        var r = package.Receipt;
        current.Check();
        var index = current.Revision.IndexContentId;
        if (r.Owner != current || source.Revision != current.Revision || source.PreviewDimension != null ||
            source.CatalogBindingCount != 1 || source.CatalogIdentity != new ResourceIdentity(index,current.Catalog) ||
            source.Container.Identity != new ResourceIdentity(index,current.Key.Container) ||
            source.NativeTextureIdentity != new ResourceIdentity(index,current.Key.Container,current.TextureMember) ||
            source.SelectedIdentity != new ResourceIdentity(index,current.TextureResource) ||
            source.CatalogSha256 != r.CatalogSha256 || source.MetadataSha256 != r.FileTextSha256 ||
            source.MetadataBytes.Length is < 112 or > 1024 || Hash(source.MetadataBytes.Span) != r.FileTextSha256)
            throw new InvalidDataException("The original overlay slot or FILETEXT/catalog evidence changed.");

        // Qualify only the currently supported writer's complete, unconverted single BGRA8 mip.
        // In contrast to ProjectTextureStore's standalone fixture, a verified live archive can
        // supply FILETEXT as a nested member; the container is never serialized or modified.
        var m = source.Metadata;
        if (m.FirstByte != 0 || m.SizeGroupSelector != 1 || m.MipSizeCount != 1 || m.DescriptorCount != 1 ||
            m.PostSelectorBoolean || m.RawPostSelectorBoolean != 0 || m.SkipLodSizeTables ||
            m.RawFixedPrefix84 is not { Length: 84 } prefix || prefix[13] != 0 || prefix[14] > 1 ||
            m.LodDescriptors is not [_] || m.MipByteLengthGroups is not [[var size]] ||
            source.Payloads is not [{ Type: 2229 } payload] ||
            m.References is not [{ Sequence: 0 } link] || link.CatalogOwner != source.CatalogIdentity ||
            link.CatalogReferenceIndices is not [>= 0] || link.Resolution.Status != ReferenceStatus.Unique ||
            link.Resolution.Candidates is not [var target] || target != payload.Identity ||
            payload.Identity != source.SelectedIdentity || m.Mip0Width is 0 or > 2048 || m.Mip0Height is 0 or > 2048)
            throw new InvalidDataException("Unsupported overlay origin: expected a complete single BGRA8 mip and one ETF.");
        int length = checked(m.Mip0Width * m.Mip0Height * 4);
        int padded = (length + 255) & ~255;
        if (size != length || link.FollowingUInt32 != padded || m.Mip0Width != r.Width || m.Mip0Height != r.Height ||
            NativeTextureDecoder.IsSrgb(source) != r.IsSrgb || payload.Id != r.PayloadId ||
            payload.OriginalBytes.Length is < 64 or > TextureBufferPatternInspector.MaximumStoredBytes ||
            payload.Extent.Length != payload.OriginalBytes.Length || payload.Sha256 != r.OriginalEtfSha256 ||
            payload.Extent.PayloadSha256 != r.OriginalEtfSha256 || Hash(payload.OriginalBytes.Span) != r.OriginalEtfSha256 ||
            BinaryPrimitives.ReadUInt32LittleEndian(payload.OriginalBytes.Span[(TextureBufferPatternInspector.HeaderLength + 8)..]) != padded)
            throw new InvalidDataException("The original overlay ETF, image dimensions or allocation changed.");
        using var scratch = budget.Reserve(checked((8L << 20) + 10L * payload.OriginalBytes.Length +
            12L * padded + 3L * package.ReplacementDds.Length),"overlay detached replay");
        TextureFileTextV24Writer.VerifyOriginal(m,source.MetadataBytes.Span,token);
        var decoder = new NativeTextureDecoder();
        var before = Decode(source,payload,token);
        if (before.SupportedMips[0].DecodedSha256 != r.OriginalMipSha256)
            throw new InvalidDataException("The original overlay decoded mip changed.");
        byte[] replacementBytes = package.ReplacementDds.ToArray();
        if (replacementBytes.Length != r.ReplacementLength || Hash(replacementBytes) != r.ReplacementSha256)
            throw new InvalidDataException("The overlay replacement changed.");
        var replacement = new DdsTextureReader().Read(replacementBytes);
        var bgra = TextureBgra8Channels.ReorderRgba8ForBgra8(before.Document,replacement,token);
        if (Hash(bgra) != r.EditedMipSha256)
            throw new InvalidDataException("The overlay replacement pixels changed.");
        var candidate = DetachedTextureBufferWriter.RewriteLiteralRanges(payload.OriginalBytes.Span,payload.Identity,
            source.Revision,payload.Extent,payload.Type,padded,[new TextureDecodedRangeEdit(0,r.OriginalMipSha256,bgra)],token);
        if (candidate.Kind != TextureBufferPatternKind.Raw || candidate.OriginalExtent != payload.Extent ||
            candidate.ChangedLiteralSegments.Count == 0 || candidate.ChangedCompressedSegments.Count != 0 ||
            candidate.StoredBytes.Length != payload.OriginalBytes.Length || candidate.CandidateSha256 != r.EditedEtfSha256)
            throw new InvalidDataException("Rebuilt overlay ETF differs from the authored edit.");
        var next = payload with { OriginalBytes = candidate.StoredBytes, Sha256 = candidate.CandidateSha256,
            Extent = payload.Extent with { PayloadSha256 = candidate.CandidateSha256 } };
        var after = Decode(source with { Payloads = [next] },next,token);
        var dds = new DdsTextureDecoder();
        var rgba = dds.ViewRgbaSubresource(replacement,replacement.DefaultSelection,token);
        if (after.SupportedMips[0].DecodedSha256 != r.EditedMipSha256 || after.Document.Info.IsSrgb != r.IsSrgb ||
            !dds.DecodeMip(after.Document).Rgba8.Span.SequenceEqual(rgba.Rgba8.Span))
            throw new InvalidDataException("The rebuilt native texture does not decode to the authored pixels.");
        token.ThrowIfCancellationRequested();
        return new(current,r.OriginalEtfSha256,r.EditedEtfSha256,r.OriginalMipSha256,r.EditedMipSha256,
            r.Width,r.Height,r.IsSrgb,false);

        NativeTextureDecodedDocument Decode(NativeTextureSource input, NativeTexturePayload stored, CancellationToken ct)
        {
            var decoded = decoder.ReadDetailed(input,ct);
            if (decoded.Conversion != null || decoded.Document.Info.Format != TextureStorageFormat.Bgra8 ||
                decoded.TotalMipCount != 1 || decoded.OmittedMipIndices.Count != 0 || decoded.SupportedMips is not [var mip] ||
                mip.Face != null || mip.MipIndex != 0 || mip.Identity != stored.Identity || mip.OriginalSha256 != stored.Sha256 ||
                mip.MipExtent != new DecodedExtent(stored.Identity,0,length))
                throw new InvalidDataException("The overlay source is not an exact complete BGRA8 mip.");
            return decoded;
        }
    }

    private static string Hash(ReadOnlySpan<byte> value) => Convert.ToHexStringLower(SHA256.HashData(value));
}