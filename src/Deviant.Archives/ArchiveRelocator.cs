using System.Security.Cryptography;
using Deviant.Core;

namespace Deviant.Archives;

/// <summary>A detached, in-memory storage proof, not a game-loadable archive or a payload serializer.</summary>
public sealed record ArchiveRelocationResult(ResourceRecord OriginalRow, ResourceRecord RelocatedRow,
    byte[] IndexBytes, byte[] RelocatedVolumeBytes, string StoredPayloadSha256);

/// <summary>Appends identical stored bytes to one existing, fully verified, small PC v18 volume.
/// Unknown payload semantics, sidecars, and shared/overlapping ranges are intentionally unsupported.
/// Inputs must remain immutable during this synchronous operation. It neither opens nor writes files.</summary>
public static class ArchiveRelocator
{
    public const int MaximumSourceBytes = 16 * 1024 * 1024;
    public const int MaximumRecordCount = 100_000;
    public const int MaximumAlignment = 4096;

    public static ArchiveRelocationResult Relocate(ArchiveSnapshot snapshot, ArchiveContentVerification verification,
        ReadOnlyMemory<byte> indexBytes, IReadOnlyDictionary<uint, ReadOnlyMemory<byte>> volumeBytes,
        long ordinal, string expectedStoredPayloadSha256, int alignment = 1, CancellationToken token = default) =>
        RelocateCore(snapshot,verification,indexBytes,volumeBytes,ordinal,expectedStoredPayloadSha256,
            null,null,alignment,token);

    /// <summary>Appends caller-qualified replacement bytes to a fully verified small detached archive.
    /// Only unflagged ETF_RAW_ rows with no alternate size or sidecars are supported. This method
    /// verifies storage and index integrity, not native payload semantics or retail compatibility.</summary>
    public static ArchiveRelocationResult AppendReplacement(ArchiveSnapshot snapshot, ArchiveContentVerification verification,
        ReadOnlyMemory<byte> indexBytes, IReadOnlyDictionary<uint, ReadOnlyMemory<byte>> volumeBytes,
        long ordinal, string expectedStoredPayloadSha256, ReadOnlyMemory<byte> replacement,
        string expectedReplacementSha256, int alignment = 1, CancellationToken token = default) =>
        RelocateCore(snapshot,verification,indexBytes,volumeBytes,ordinal,expectedStoredPayloadSha256,
            replacement,expectedReplacementSha256,alignment,token);

    private static ArchiveRelocationResult RelocateCore(ArchiveSnapshot snapshot, ArchiveContentVerification verification,
        ReadOnlyMemory<byte> indexBytes, IReadOnlyDictionary<uint, ReadOnlyMemory<byte>> volumeBytes,
        long ordinal, string expectedStoredPayloadSha256, ReadOnlyMemory<byte>? replacement,
        string? expectedReplacementSha256, int alignment, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(verification);
        ArgumentNullException.ThrowIfNull(volumeBytes);
        token.ThrowIfCancellationRequested();
        if (alignment is < 1 or > MaximumAlignment || (alignment & (alignment - 1)) != 0)
            throw Error("InvalidAlignment", "Supply a positive power-of-two alignment up to 4096 bytes.");
        if (snapshot.Records.Count > MaximumRecordCount || indexBytes.Length > MaximumSourceBytes ||
            volumeBytes.Count > MaximumRecordCount || snapshot.Volumes.Count > MaximumRecordCount)
            throw Error("RelocationBudgetExceeded", "The detached archive exceeds the relocation proof limit.");
        long sourceLength = indexBytes.Length;
        foreach (var bytes in volumeBytes.Values)
        {
            sourceLength += bytes.Length;
            if (sourceLength > MaximumSourceBytes) throw Error("RelocationBudgetExceeded", "The detached archive exceeds the relocation proof limit.");
        }
        if (ordinal < 0 || ordinal >= snapshot.Records.Count)
            throw Error("InvalidRecordOrdinal", "The selected ordinal is outside the index.");
        if (snapshot.IndexStamp.Length != indexBytes.Length || snapshot.IndexContentId != Hash(indexBytes.Span) ||
            verification.IndexContentId != snapshot.IndexContentId ||
            verification.Files.Count != snapshot.Volumes.Count + 3 ||
            SourceIdentity.ContentId(verification.Files) != verification.ArchiveContentId)
            throw Error("StaleRelocationSource", "The index bytes or archive receipt do not match the selected source.");

        // Validate all row positions and header fields by independently serializing the snapshot.
        var encoded = new byte[indexBytes.Length];
        IndexLayout.WriteIndex(encoded, snapshot);
        if (!encoded.AsSpan().SequenceEqual(indexBytes.Span))
            throw Error("StaleRelocationSource", "The snapshot does not reproduce the original index bytes.");

        string indexName = Path.GetFileName(snapshot.IndexPath);
        string stem = Path.GetFileNameWithoutExtension(indexName);
        var expected = new HashSet<ContentFileDigest>();
        expected.Add(new("index", null, indexName, indexBytes.Length, snapshot.IndexContentId));
        foreach (string extension in new[] { ".dep", ".dbg" })
            expected.Add(new("absent-sidecar", null, Path.ChangeExtension(indexName, extension), 0, ""));
        if (verification.Files.Any(f => f.Role == "sidecar"))
            throw Error("UnsupportedRelocationSidecar", "Existing sidecar references cannot be relocated safely.");
        if (!expected.Where(f => f.Role == "absent-sidecar").All(verification.Files.Contains))
            throw Error("UnsupportedRelocationSidecar", "Verified absence of both sidecars is required.");

        var packages = new HashSet<uint>();
        foreach (var volume in snapshot.Volumes)
        {
            token.ThrowIfCancellationRequested();
            if (!packages.Add(volume.Package) || !volume.Stamp.Exists || volume.Stamp.Error is not null ||
                volume.RelativeName != IndexLayout.VolumeName(stem, volume.Package) ||
                !volumeBytes.TryGetValue(volume.Package, out var bytes) || bytes.Length != volume.Stamp.Length)
                throw Error("StaleRelocationSource", "The volume set or size is not the verified index volume set.");
            expected.Add(new("volume", volume.Package, volume.RelativeName, bytes.Length, Hash(bytes.Span)));
        }
        if (packages.Count != volumeBytes.Count || !packages.SetEquals(snapshot.Records.Select(r => r.Package)) || !expected.SetEquals(verification.Files))
            throw Error("StaleRelocationSource", "The source bytes or verified file inventory differ.");

        foreach (var group in snapshot.Records.GroupBy(r => r.Package))
        {
            token.ThrowIfCancellationRequested();
            if (!volumeBytes.TryGetValue(group.Key, out var volume))
                throw Error("InvalidRelocationExtent", "An indexed package has no supplied volume.");
            long previousEnd = 0;
            foreach (var row in group.OrderBy(r => r.Offset).ThenBy(r => r.StoredSize))
            {
                token.ThrowIfCancellationRequested();
                if (row.Validity != ResourceValidity.Valid || row.VolumeName != IndexLayout.VolumeName(stem, row.Package) ||
                    !IndexLayout.InBounds(row.Offset, row.StoredSize, volume.Length))
                    throw Error("InvalidRelocationExtent", "An indexed range is invalid or not in its named volume.");
                if (row.StoredSize == 0) continue;
                if (row.Offset < previousEnd)
                    throw Error("OverlappingRelocationExtents", "Shared or overlapping physical ranges are not supported.");
                previousEnd = row.Offset + row.StoredSize;
            }
        }

        var source = snapshot.Records[(int)ordinal];
        if (replacement.HasValue && (source.Type != 2229 || source.AlternativeSize != 0 ||
            replacement.Value.Length is < 1 or > MaximumSourceBytes ||
            expectedReplacementSha256 != Hash(replacement.Value.Span)))
            throw Error("UnsupportedReplacement", "Only a bounded digest-verified ETF_RAW_ replacement without alternate size is supported.");
        if (source.Flags != 0 || (source.AlternativeSize != 0 && source.AlternativeSize != source.StoredSize))
            throw Error("UnsupportedRelocationFlags", "The selected row has unqualified flags or an alternate size.");
        if (source.StoredSize == 0)
            throw Error("InvalidRelocationExtent", "The selected resource has no stored bytes.");
        if (snapshot.Records.Count(r => r.Type == source.Type && r.Id == source.Id) != 1)
            throw Error("AmbiguousRelocationResource", "The target's typed resource ID is not unique.");
        var originalVolume = volumeBytes[source.Package];
        var payload = originalVolume.Span.Slice((int)source.Offset, (int)source.StoredSize);
        string payloadHash = Hash(payload);
        if (expectedStoredPayloadSha256 != payloadHash)
            throw Error("StaleRelocationPayload", "The selected stored payload digest does not match.");

        long destination = AlignUp(originalVolume.Length, alignment);
        ReadOnlySpan<byte> appended = replacement.HasValue ? replacement.Value.Span : payload;
        long destinationEnd = checked(destination + appended.Length);
        if (destination > uint.MaxValue || destinationEnd > uint.MaxValue)
            throw Error("RelocationFieldOverflow", "The appended range cannot fit the native 32-bit extent.");
        if (sourceLength + destinationEnd - originalVolume.Length > MaximumSourceBytes)
            throw Error("RelocationBudgetExceeded", "The expanded archive exceeds the relocation proof limit.");
        token.ThrowIfCancellationRequested();
        var newVolume = new byte[(int)destinationEnd];
        originalVolume.Span.CopyTo(newVolume);
        appended.CopyTo(newVolume.AsSpan((int)destination));
        var relocated = source with { Offset = destination, StoredSize = appended.Length };
        IndexLayout.WriteRecord(encoded.AsSpan(IndexLayout.HeaderLength + (int)ordinal * IndexLayout.RecordLength,
            IndexLayout.RecordLength), relocated, ordinal);
        token.ThrowIfCancellationRequested();
        string appendedHash=Hash(newVolume.AsSpan((int)destination));
        if (appendedHash != (replacement.HasValue ? expectedReplacementSha256 : payloadHash))
            throw Error("StaleRelocationPayload", "The appended bytes changed during detached reconstruction.");
        return new(source, relocated, encoded, newVolume, appendedHash);
    }

    private static long AlignUp(long value, int alignment) => checked((value + alignment - 1) & ~(long)(alignment - 1));
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static ArchiveException Error(string code, string message) => new(code, message);
}
