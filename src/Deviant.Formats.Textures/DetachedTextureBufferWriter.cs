using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Containers;

namespace Deviant.Formats.Textures;

/// <summary>A same-length edit to an explicitly owned decoded byte range, not a pixel conversion.</summary>
public sealed record TextureDecodedRangeEdit(int Offset, string OriginalSha256, ReadOnlyMemory<byte> Replacement);

/// <summary>Detached encoding evidence only. No archive or native runtime compatibility is established.</summary>
public sealed record DetachedTextureBufferCandidate(TextureBufferPatternKind Kind, SourceExtent OriginalExtent,
    string CandidateSha256, string DecodedSha256, ReadOnlyMemory<byte> StoredBytes,
    IReadOnlyList<int> ChangedLiteralSegments)
{
    public IReadOnlyList<int> ChangedCompressedSegments { get; init; } = Array.Empty<int>();
}

/// <summary>
/// Uses the observed ETF/SEGS reader contract to rewrite literal or explicitly qualified exact-length zlib bytes, at identical
/// physical and decoded lengths. Every wrapper, directory, gap and untouched compressed byte is
/// retained. This does not build a new native texture, update FILETEXT, or authorize archive writes.
/// </summary>
public static class DetachedTextureBufferWriter
{
    public const int MaximumEdits = 2048;
    public const int MaximumCompressionAttempts = 512;
    public const long MaximumCompressionInputBytes = 8L * 1024 * 1024;

    public static DetachedTextureBufferCandidate RewriteLiteralRanges(ReadOnlySpan<byte> original,
        ResourceIdentity identity, SourceRevision revision, SourceExtent extent, uint resourceType,
        int expectedDecodedLength, IReadOnlyList<TextureDecodedRangeEdit> edits,
        CancellationToken token = default) => RewriteRanges(original, identity, revision, extent, resourceType,
            expectedDecodedLength, edits, allowExactCompressed: false, token);

    /// <summary>Opt-in detached exact-encoded-length zlib rewrite. A chunk that cannot be
    /// encoded to its original physical length is refused; no gap, table, or wrapper bytes change.</summary>
    public static DetachedTextureBufferCandidate RewriteExactRanges(ReadOnlySpan<byte> original,
        ResourceIdentity identity, SourceRevision revision, SourceExtent extent, uint resourceType,
        int expectedDecodedLength, IReadOnlyList<TextureDecodedRangeEdit> edits,
        CancellationToken token = default) => RewriteRanges(original, identity, revision, extent, resourceType,
            expectedDecodedLength, edits, allowExactCompressed: true, token);

    private static DetachedTextureBufferCandidate RewriteRanges(ReadOnlySpan<byte> original,
        ResourceIdentity identity, SourceRevision revision, SourceExtent extent, uint resourceType,
        int expectedDecodedLength, IReadOnlyList<TextureDecodedRangeEdit> edits,
        bool allowExactCompressed, CancellationToken token)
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
        var snapshot = allowExactCompressed ? candidate.ToArray() : null;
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
        var compressedChanges = new List<int>();
        var physicalChanges = new List<(int Offset, int Length)>();
        int attempts = 0;
        long attemptedBytes = 0;
        foreach (var chunk in before.Segments.Chunks)
        {
            token.ThrowIfCancellationRequested();
            int decodedOffset = checked((int)chunk.DecodedExtent.Offset);
            var desired = expected.AsSpan(decodedOffset, chunk.DecodedLength);
            if (desired.SequenceEqual(decoded.AsSpan(decodedOffset, chunk.DecodedLength))) continue;
            bool compressed = (chunk.EncodedOffsetTag & 1) != 0;
            int physicalOffset = checked((int)(chunk.PhysicalExtent.Offset - extent.Offset));
            int physicalLength = checked((int)chunk.PhysicalExtent.Length);
            if (physicalOffset < TextureBufferPatternInspector.HeaderLength ||
                physicalLength <= 0 || physicalOffset > candidate.Length - physicalLength ||
                !StringComparer.OrdinalIgnoreCase.Equals(chunk.PhysicalExtent.PayloadSha256,
                    Hash(candidate.AsSpan(physicalOffset, physicalLength))))
                throw Error("A changed segment does not match its verified physical extent.");
            if (compressed)
            {
                if (!allowExactCompressed)
                    throw Error("A changed range uses a compressed segment; safe same-size replacement is not established.");
                // The permissive native decoder alone is not proof that all bytes belong to the
                // old zlib stream. Refuse an opaque trailing payload before replacing it.
                if (!InflatesExactly(candidate.AsSpan(physicalOffset,physicalLength).ToArray(), chunk.DecodedBytes, token))
                    throw Error("The changed compressed segment is not one exact zlib stream.");
                var replacement = FitExact(desired,physicalLength,ref attempts,ref attemptedBytes,token);
                replacement.CopyTo(candidate.AsSpan(physicalOffset,physicalLength));
                compressedChanges.Add(chunk.Ordinal);
            }
            else
            {
                if (physicalLength != chunk.DecodedLength ||
                    !candidate.AsSpan(physicalOffset, chunk.DecodedLength).SequenceEqual(chunk.DecodedBytes))
                    throw Error("A literal segment does not match its verified physical extent.");
                desired.CopyTo(candidate.AsSpan(physicalOffset, chunk.DecodedLength));
                changed.Add(chunk.Ordinal);
            }
            if (allowExactCompressed) physicalChanges.Add((physicalOffset,physicalLength));
        }

        // A new content digest describes the detached buffer, never the original archive.
        var candidateHash = Hash(candidate);
        var after = Parse(candidate, extent with { PayloadSha256 = candidateHash });
        if (!after.Segments.DecodedPrefix.AsSpan().SequenceEqual(expected) ||
            before.Kind != after.Kind || before.Segments.Chunks.Count != after.Segments.Chunks.Count)
            throw Error("Detached buffer did not reproduce the intended decoded bytes.");
        if (snapshot != null)
        {
            // Compare every byte outside explicitly changed segment spans, independently of decoder
            // semantics. This includes the wrapper, table, alignment/gaps and untouched streams.
            int cursor = 0;
            foreach (var change in physicalChanges.OrderBy(change => change.Offset))
            {
                token.ThrowIfCancellationRequested();
                if (change.Offset < cursor || !candidate.AsSpan(cursor,change.Offset-cursor).SequenceEqual(
                    snapshot.AsSpan(cursor,change.Offset-cursor)))
                    throw Error("Detached exact rewrite changed bytes outside its selected segment spans.");
                cursor = checked(change.Offset+change.Length);
            }
            if (!candidate.AsSpan(cursor).SequenceEqual(snapshot.AsSpan(cursor)) ||
                after.Segments.DeclaredCompressedSpan != before.Segments.DeclaredCompressedSpan ||
                before.Segments.Chunks.Zip(after.Segments.Chunks).Any(pair =>
                    pair.First.CompressedLength != pair.Second.CompressedLength ||
                    pair.First.DecodedLengthWord != pair.Second.DecodedLengthWord ||
                    pair.First.EncodedOffsetTag != pair.Second.EncodedOffsetTag ||
                    pair.First.DecodedExtent != pair.Second.DecodedExtent ||
                    pair.First.PhysicalExtent.Offset != pair.Second.PhysicalExtent.Offset ||
                    pair.First.PhysicalExtent.Length != pair.Second.PhysicalExtent.Length))
                throw Error("Detached exact rewrite changed segment layout.");
        }
        token.ThrowIfCancellationRequested();
        return new(before.Kind, extent, candidateHash, Hash(expected), candidate, changed.AsReadOnly()) { ChangedCompressedSegments = compressedChanges.AsReadOnly() };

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

    private static byte[] FitExact(ReadOnlySpan<byte> desired, int encodedLength,
        ref int attempts, ref long attemptedBytes, CancellationToken token)
    {
        // Deterministic bounded parameter search: no padding bytes, flush tricks or edits to
        // the encoded length word. Arbitrary replacement content may not have an exact fit.
        int min = int.MaxValue, max = 0;
        foreach (var strategy in new[] { ZLibCompressionStrategy.Default, ZLibCompressionStrategy.Filtered,
            ZLibCompressionStrategy.Fixed, ZLibCompressionStrategy.HuffmanOnly, ZLibCompressionStrategy.RunLengthEncoding })
        foreach (int level in new[] { 6, 9, 1, 0, 2, 3, 4, 5, 7, 8 })
        {
            token.ThrowIfCancellationRequested();
            if (attempts >= MaximumCompressionAttempts || desired.Length > MaximumCompressionInputBytes-attemptedBytes)
                throw Error("Exact compression attempt budget exhausted; the detached edit is not qualified.");
            attempts++; attemptedBytes += desired.Length;
            using var output = new MemoryStream();
            using (var encoder = new ZLibStream(output,new ZLibCompressionOptions
                { CompressionLevel = level, CompressionStrategy = strategy },leaveOpen:true))
                encoder.Write(desired);
            int length = checked((int)output.Length);
            min = Math.Min(min,length); max = Math.Max(max,length);
            if (length != encodedLength) continue;
            var candidate = output.ToArray();
            if (!InflatesExactly(candidate,desired,token))
                throw Error("The exact-length zlib candidate failed independent stream validation.");
            return candidate;
        }
        throw Error($"No exact zlib fit for {encodedLength} bytes (attempted lengths {min}–{max}).");
    }

    // Prevent read-ahead past the first stream end from hiding trailing bytes. A strict
    // independent inflater consumes at most one byte per source read and checks Adler-32.
    internal static bool InflatesExactly(byte[] stored, ReadOnlySpan<byte> desired, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stored.Length < 6 || (stored[0] & 15) != 8 || (stored[0] >> 4) > 7 ||
            ((stored[0] << 8) | stored[1]) % 31 != 0 || (stored[1] & 32) != 0) return false;
        uint a=1,b=0;
        foreach (byte value in desired) { a=(a+value)%65521; b=(b+a)%65521; }
        if (BinaryPrimitives.ReadUInt32BigEndian(stored.AsSpan(stored.Length-4)) != ((b<<16)|a)) return false;
        try
        {
            using var source = new SingleByteInput(stored,token);
            using var zlib = new ZLibStream(source,CompressionMode.Decompress,leaveOpen:true);
            var actual = new byte[desired.Length];
            zlib.ReadExactly(actual);
            return zlib.ReadByte() == -1 && source.Position == stored.Length && actual.AsSpan().SequenceEqual(desired);
        }
        catch (InvalidDataException) { return false; }
        catch (IOException) { return false; }
    }

    private sealed class SingleByteInput(byte[] bytes, CancellationToken token) : MemoryStream(bytes,writable:false)
    {
        public override int Read(byte[] buffer,int offset,int count)
        { token.ThrowIfCancellationRequested(); return base.Read(buffer,offset,Math.Min(count,1)); }
        public override int Read(Span<byte> buffer)
        { token.ThrowIfCancellationRequested(); return base.Read(buffer[..Math.Min(buffer.Length,1)]); }
        public override int ReadByte()
        { token.ThrowIfCancellationRequested(); return base.ReadByte(); }
    }
    // No path is opened by this API, but do not publish ambiguous or unsafe source receipts.
    internal static bool SafeRelativeSource(string name) =>
        !string.IsNullOrWhiteSpace(name) && name == name.Trim() &&
        !name.Contains(':') && !name.Any(char.IsControl) &&
        name.Split('/', '\\').All(part => part.Length != 0 && part is not ("." or "..") && part == part.Trim());

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static TextureFormatException Error(string message) =>
        new("DetachedTextureBufferUnsupported", message);
}
