using System.Collections.Immutable;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>Native fields certified against the original FILETEXT bytes, independent of a displayed DDS.</summary>
public sealed record MaterialNativeTextureLayout(byte Format, bool Converted, byte SizeGroupSelector,
    byte DescriptorCount, byte MipCount, int Width, int Height, bool IsSrgb);

public sealed record MaterialCandidateIssue(string Code, string Message);
public sealed record MaterialDetachedCandidateEligibility(bool ByteLayoutQualified, bool CanConstructCandidate,
    ImmutableArray<MaterialCandidateIssue> LayoutIssues, ImmutableArray<MaterialCandidateIssue> RemainingProofs)
{
    /// <summary>
    /// Checks only the bounded single-mip BGRA8 channel-order route; does not construct a payload.
    /// Current plans deliberately do not establish shared-use exclusivity or literal segment coverage.
    /// </summary>
    public static MaterialDetachedCandidateEligibility Evaluate(MaterialExportPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var problems = ImmutableArray.CreateBuilder<MaterialCandidateIssue>();
        var native = plan.NativeLayout;
        var source = plan.Dds.Original;
        var replacement = plan.Dds.Replacement;

        if (native.Format != 0 || native.Converted || native.SizeGroupSelector != 1 ||
            source.Format != nameof(TextureStorageFormat.Bgra8))
            Add("UnsupportedNativeFormat", "Only original unconverted 2D BGRA8 texture bytes are qualified. Compressed, scalar, cubemap and converted textures are not supported.");
        if (native.Width is < 1 or > 2048 || native.Height is < 1 or > 2048 ||
            native.Width != source.Width || native.Height != source.Height ||
            replacement.Width != source.Width || replacement.Height != source.Height)
            Add("DimensionMismatch", "Use a replacement with the original dimensions, up to 2048 px.");
        if (native.IsSrgb != source.IsSrgb || replacement.IsSrgb != source.IsSrgb || !plan.Dds.ColorSpaceMatches)
            Add("ColorSpaceMismatch", "The replacement must use the original color space.");
        long replacementPixels = replacement.Width is >= 1 and <= 2048 && replacement.Height is >= 1 and <= 2048
            ? (long)replacement.Width * replacement.Height * 4 : 0;
        if (replacement.Format != nameof(TextureStorageFormat.Rgba8) || replacementPixels == 0 ||
            plan.Dds.ReplacementBytes is < 1 or > MaterialOverrideManifest.MaximumReplacementBytes ||
            (plan.Dds.ReplacementBytes != replacementPixels + 128 &&
                plan.Dds.ReplacementBytes != replacementPixels + 148))
            Add("UnsupportedReplacement", "Use the supported tightly packed RGBA8 DDS project replacement.");
        if (native.MipCount != 1 || native.DescriptorCount != 1 ||
            source.Mips != 1 || replacement.Mips != 1)
            Add("CompleteMipChainRequired", "Only a complete single-mip texture can qualify. Additional original mip levels need an authored full replacement chain.");
        if (!MaterialSlotReceipt.Digest(plan.FileTextRoundTripSha256) ||
            plan.FileTextRoundTripSha256 != plan.FileText.Sha256)
            Add("MissingMetadataProof", "The original FILETEXT bytes have not been verified.");

        // This is the exact 2229 single-mip branch of NativeTextureDecoder. Do not infer
        // compressed or converted layouts from the appearance of a DDS export.
        if (!HasSingleMipEvidence(plan))
            Add("MipEvidenceIncomplete", "One exact original mip, its byte range and its pinned ETF resource are required.");

        var remaining = ImmutableArray.CreateBuilder<MaterialCandidateIssue>();
        if (plan.OtherActiveEditsOnPrimitive != 0 || plan.OtherActiveEditsWithSameBaseResource != 0)
            remaining.Add(new("ConflictingProjectEdits", "Other saved edits refer to this primitive or underlying texture."));
        // No current plan certifies the absence of other uses. A positive catalog match is not
        // an exhaustive per-primitive usage census. No caller-provided 'exclusive' flag suffices.
        remaining.Add(new("SharedBindingUnresolved", "Shared uses outside the project must be resolved before a detached material candidate can be constructed."));
        remaining.Add(new("LiteralSegmentsUnverified", "The exact target bytes must also lie in verified writable literal segments; compressed changes are not supported."));
        return new(problems.Count == 0, false, problems.ToImmutable(), remaining.ToImmutable());

        void Add(string code, string message) => problems.Add(new(code, message));
    }

    private static bool HasSingleMipEvidence(MaterialExportPlan plan)
    {
        var native = plan.NativeLayout;
        if (native.Width is < 1 or > 2048 || native.Height is < 1 or > 2048 ||
            plan.Mips.IsDefaultOrEmpty || plan.Mips.Length != 1 ||
            plan.Payloads.IsDefaultOrEmpty || plan.Payloads.Length != 1 ||
            plan.References.IsDefaultOrEmpty || plan.References.Length != 1)
            return false;
        var mip = plan.Mips[0];
        var payload = plan.Payloads[0];
        var reference = plan.References[0];
        long size = (long)native.Width * native.Height * 4;
        var padded = (size + 255) & ~255L;
        if (payload.Row.Type != 2229 || payload.Row.Validity != ResourceValidity.Valid ||
            payload.Row.Ordinal < 0 || payload.Row.Ordinal != plan.Selection.Original.TextureResource ||
            payload.Row.Ordinal != reference.ResourceOrdinal || reference.Sequence != 0 ||
            reference.CatalogReferenceIndices.IsDefaultOrEmpty || reference.CatalogReferenceIndices.Length != 1 ||
            reference.CatalogReferenceIndices[0] < 0 || reference.FollowingUInt32 != padded ||
            payload.Verified.Length != payload.Row.StoredSize ||
            payload.Verified.Length is <= TextureBufferPatternInspector.HeaderLength or > TextureBufferPatternInspector.MaximumStoredBytes ||
            payload.Verified.Offset != payload.Row.Offset || payload.Verified.Offset < 0 ||
            payload.Verified.Offset > long.MaxValue - payload.Verified.Length ||
            payload.Verified.RelativeSource != payload.Row.VolumeName ||
            !MaterialSlotReceipt.Digest(payload.Verified.PayloadSha256))
            return false;
        var identity = new ResourceIdentity(plan.Selection.Original.Revision.IndexContentId, payload.Row.Ordinal);
        return mip.MipIndex == 0 && mip.Face == null && mip.Width == native.Width && mip.Height == native.Height &&
            mip.Identity == identity && mip.MipExtent == new DecodedExtent(identity, 0, size) &&
            mip.OriginalSha256 == payload.Verified.PayloadSha256 && MaterialSlotReceipt.Digest(mip.DecodedSha256) &&
            mip.PayloadExtent.RelativeSource == payload.Verified.RelativeSource &&
            mip.PayloadExtent.Offset == payload.Verified.Offset + TextureBufferPatternInspector.HeaderLength &&
            mip.PayloadExtent.Length == payload.Verified.Length - TextureBufferPatternInspector.HeaderLength &&
            MaterialSlotReceipt.Digest(mip.PayloadExtent.PayloadSha256);
    }
}
