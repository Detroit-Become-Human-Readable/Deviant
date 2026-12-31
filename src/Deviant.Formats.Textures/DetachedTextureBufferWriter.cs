using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Containers;

namespace Deviant.Formats.Textures;

/// <summary>A same-length edit to an explicitly owned decoded byte range, not a pixel conversion.</summary>
public sealed record TextureDecodedRangeEdit(int Offset, string OriginalSha256, ReadOnlyMemory<byte> Replacement);

/// <summary>Detached encoding evidence only. No archive or native runtime compatibility is established.</summary>
public sealed record DetachedTextureBufferCandidate(TextureBufferPatternKind Kind, SourceExtent OriginalExtent,
    string CandidateSha256, string DecodedSha256, ReadOnlyMemory<byte> StoredBytes,
    IReadOnlyList<int> ChangedLiteralSegments);

/// <summary>
/// Uses the observed ETF/SEGS reader contract to rewrite only changed literal bytes, at identical
/// physical and decoded lengths. Every wrapper, directory, gap and untouched compressed byte is
/// retained. This does not build a new native texture, update FILETEXT, or authorize archive writes.
/// </summary>
public static class DetachedTextureBufferWriter
{
    public const int MaximumEdits = 2048;

    public static DetachedTextureBufferCandidate RewriteLiteralRanges(ReadOnlySpan<byte> original,
        ResourceIdentity identity, SourceRevision revision, SourceExtent extent, uint resourceType,
        int expectedDecodedLength, IReadOnlyList<TextureDecodedRangeEdit> edits,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(extent);
        ArgumentNullException.ThrowIfNull(edits);
        token.ThrowIfCancellationRequested();
        if (identity.MemberPath != null || identity.Ordinal < 0 || string.IsNullOrWhiteSpace(identity.IndexContentId) ||
            identity.IndexContentId != revision.IndexContentId || !SafeRelativeSource(extent.RelativeSource) ||
            extent.Length != original.Length || extent.Offset < 0 || extent.Offset > long.MaxValue - extent.Length ||
            original.Length is < TextureBufferPatternInspector.HeaderLength or > TextureBufferPatternInspector.MaximumStoredBytes ||
            expectedDecodedLength is < 1 or > TextureBufferPatternInspector.MaximumDecodedBytes ||
            resourceType is not (2229 or 2230) ||
            extent.PayloadSha256 is not { Length: 64 } expectedHash)
            throw Error("The supplied texture bytes do not match the pinned source extent or limits.");
        if (edits.Count is < 1 or > MaximumEdits)
            throw Error("Choose a bounded nonempty set of decoded edits.");

        // Snapshot the source before decoding; avoid retaining any caller-owned mutable edit bytes.
        var candidate = original.ToArray();
        if (!StringComparer.OrdinalIgnoreCase.Equals(expectedHash, Hash(candidate)))
            throw Error("The retained texture snapshot does not match its pinned source digest.");
        var ordered = edits.OrderBy(edit => edit?.Offset ?? int.MinValue).ToArray();
        int end = 0;
        var replacements = new List<TextureDecodedRangeEdit>(ordered.Length);
        foreach (var edit in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (edit == null || edit.Offset < end || edit.Replacement.Length <= 0 ||
                edit.Offset > expectedDecodedLength - edit.Replacement.Length ||
                edit.OriginalSha256 is not { Length: 64 })
                throw Error("A decoded edit is empty, overlapping, or outside the pinned decoded length.");
            end = checked(edit.Offset + edit.Replacement.Length);
            replacements.Add(edit with { Replacement = edit.Replacement.ToArray() });
        }
        var before = Parse(candidate, extent);
        var decoded = before.Segments.DecodedPrefix;
        var expected = decoded.ToArray();
        foreach (var edit in replacements)
        {
            token.ThrowIfCancellationRequested();
            var previous = decoded.AsSpan(edit.Offset, edit.Replacement.Length);
            if (!StringComparer.OrdinalIgnoreCase.Equals(edit.OriginalSha256, Hash(previous)))
                throw Error("A decoded edit does not match its pinned original range.");
            edit.Replacement.Span.CopyTo(expected.AsSpan(edit.Offset));
        }

        var changed = new List<int>();
        foreach (var chunk in before.Segments.Chunks)
        {
            token.ThrowIfCancellationRequested();
            int decodedOffset = checked((int)chunk.DecodedExtent.Offset);
            var desired = expected.AsSpan(decodedOffset, chunk.DecodedLength);
            if (desired.SequenceEqual(decoded.AsSpan(decodedOffset, chunk.DecodedLength))) continue;
            if ((chunk.EncodedOffsetTag & 1) != 0)
                throw Error("A changed range uses a compressed segment; safe same-size replacement is not established.");
            int physicalOffset = checked((int)(chunk.PhysicalExtent.Offset - extent.Offset));
            if (chunk.PhysicalExtent.Length != chunk.DecodedLength ||
                physicalOffset < TextureBufferPatternInspector.HeaderLength ||
                physicalOffset > candidate.Length - chunk.DecodedLength ||
                !candidate.AsSpan(physicalOffset, chunk.DecodedLength).SequenceEqual(chunk.DecodedBytes))
                throw Error("A literal segment does not match its verified physical extent.");
            desired.CopyTo(candidate.AsSpan(physicalOffset, chunk.DecodedLength));
            changed.Add(chunk.Ordinal);
        }

        // A new content digest describes the detached buffer, never the original archive.
        var candidateHash = Hash(candidate);
        var after = Parse(candidate, extent with { PayloadSha256 = candidateHash });
        if (!after.Segments.DecodedPrefix.AsSpan().SequenceEqual(expected) ||
            before.Kind != after.Kind || before.Segments.Chunks.Count != after.Segments.Chunks.Count)
            throw Error("Detached buffer did not reproduce the intended decoded bytes.");
        token.ThrowIfCancellationRequested();
        return new(before.Kind, extent, candidateHash, Hash(expected), candidate, changed.AsReadOnly());

        TextureBufferPatternInspection Parse(byte[] bytes, SourceExtent source)
        {
            var inspection = new TextureBufferPatternInspector().Parse(bytes, identity, revision, source,
                resourceType, TextureBufferPatternProfile.ObservedEtfSeGsCandidateV1, cancellationToken: token);
            if (inspection.Value is not { } result || result.Segments.RawSuffix.Length != 0 ||
                result.Segments.ActualDecodedLength != expectedDecodedLength ||
                result.Segments.DecodedPrefix.Length != expectedDecodedLength)
                throw Error("The selected texture is not a complete bounded ETF/SEGS buffer.");
            return result;
        }
    }

    // No path is opened by this API, but do not publish ambiguous or unsafe source receipts.
    private static bool SafeRelativeSource(string name) =>
        !string.IsNullOrWhiteSpace(name) && name == name.Trim() &&
        !name.Contains(':') && !name.Any(char.IsControl) &&
        name.Split('/', '\\').All(part => part.Length != 0 && part is not ("." or "..") && part == part.Trim());

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static TextureFormatException Error(string message) =>
        new("DetachedTextureBufferUnsupported", message);
}
