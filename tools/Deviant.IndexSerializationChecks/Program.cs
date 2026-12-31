using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Core;

static void Require(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
}

static void Reject(string code, byte[] output, Action action)
{
    Array.Fill(output, (byte)0xa5);
    try { action(); }
    catch (ArchiveException e) when (e.Code == code)
    {
        Require(output.All(b => b == 0xa5), code + " leaves destination untouched");
        return;
    }
    throw new InvalidOperationException("Expected " + code);
}

// A genuine independent byte fixture, not writer-generated expected data.
byte[] raw = new byte[105 + 3 * 28];
"QUANTICDREAMTABINDEX"u8.CopyTo(raw);
Put(20, 18); Put(24, 0x9e37a4f9); Put(101, 3);
for (int i = 28; i < 101; i++) raw[i] = unchecked((byte)(i * 187));
uint[][] values = [[2229, 0x89abcdef, 0xffffffff, 4, 8, 0xfedcba98, 0],
    [29, 0x80000100, 7, 0, 8, 13, 12], [2230, 0x12345678, 7, 12, 2, 0xffffffff, 12]];
for (int row = 0; row < values.Length; row++)
    for (int word = 0; word < 7; word++) Put(105 + row * 28 + word * 4, values[row][word]);
void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(raw.AsSpan(offset), value);

if (args is ["--verify-index", var path])
{
    // Optional read-only retail proof. Neither volumes nor sidecars are copied or changed.
    var original = await new ArchiveReader().OpenAsync(path);
    if (original.IndexStamp.Length > 64L * 1024 * 1024) throw new InvalidOperationException("Index exceeds offline check limit.");
    var encoded = new byte[checked((int)original.IndexStamp.Length)];
    IndexLayout.WriteIndex(encoded, original);
    using var source = SourceIdentity.OpenPinned(original.IndexPath);
    var bytes = new byte[encoded.Length];
    await ArchiveReader.ReadExactlyAsync(source, bytes, 0, default);
    SourceIdentity.EnsureUnchanged(new FileRevisionProvider(), source, original.IndexPath, original.IndexStamp);
    Require(encoded.AsSpan().SequenceEqual(bytes), "retail header and every row byte-identical");
    var digest = Convert.ToHexStringLower(SHA256.HashData(encoded));
    Require(digest == original.IndexContentId, $"{original.DeclaredCount} rows, {encoded.Length} bytes, SHA256 {digest}");
    return;
}
if (args.Length != 0) throw new ArgumentException("Optional --verify-index <path> only.");
await ArchiveRelocationChecks.RunAsync();

var root = Directory.CreateTempSubdirectory("Deviant-index-serialization-");
try
{
    var original = root.CreateSubdirectory("original");
    var copy = root.CreateSubdirectory("copy");
    var originalIndex = Path.Combine(original.FullName, "fixture.idx");
    await File.WriteAllBytesAsync(originalIndex, raw);
    foreach (var directory in new[] { original, copy })
    {
        await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "fixture.dat"), new byte[12]);
        await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "fixture.d12"), new byte[14]);
    }
    var reader = new ArchiveReader();
    var snapshot = await reader.OpenAsync(originalIndex);
    Require(snapshot.Records.All(r => r.Validity == ResourceValidity.Valid), "reader accepts both fixture volumes");
    var output = new byte[raw.Length];
    IndexLayout.WriteIndex(output, snapshot);
    Require(raw.AsSpan().SequenceEqual(output), "exact inverse header, flags, IDs, ordinals, offsets, sizes, package and opaque bytes");
    var copyIndex = Path.Combine(copy.FullName, "fixture.idx");
    await File.WriteAllBytesAsync(copyIndex, output);
    var reopened = await reader.OpenAsync(copyIndex);
    Require(reopened.IndexContentId == snapshot.IndexContentId && reopened.Records.SequenceEqual(snapshot.Records), "detached archive reopens with exact stored records and index identity");
    Require(reopened.UnknownHeaderWord == snapshot.UnknownHeaderWord && reopened.ReservedHeaderBytes.AsSpan().SequenceEqual(snapshot.ReservedHeaderBytes), "opaque header fields retained");
    var row = new byte[28];
    var extreme = snapshot.Records[0] with { Offset = uint.MaxValue, StoredSize = uint.MaxValue, Package = uint.MaxValue };
    IndexLayout.WriteRecord(row, extreme, 0);
    Require(IndexLayout.SameStoredRecord(extreme, IndexLayout.ReadRecord(row, 0, "fixture")), "unsigned 32-bit maxima roundtrip");
    Reject("InvalidRecordOrdinal", row, () => IndexLayout.WriteRecord(row, extreme, 1));
    Reject("InvalidRecordOrdinal", row, () => IndexLayout.WriteRecord(row, extreme with { Ordinal = -1 }, -1));
    Reject("InvalidRecordOrdinal", row, () => IndexLayout.WriteRecord(row, extreme with { Ordinal = uint.MaxValue }, uint.MaxValue));
    Reject("RecordFieldOverflow", row, () => IndexLayout.WriteRecord(row, extreme with { Offset = -1 }, 0));
    Reject("RecordFieldOverflow", row, () => IndexLayout.WriteRecord(row, extreme with { StoredSize = (long)uint.MaxValue + 1 }, 0));
    Reject("RecordFieldOverflow", row, () => IndexLayout.WriteRecord(row, extreme with { Offset = (long)uint.MaxValue + 1 }, 0));
    Reject("RecordFieldOverflow", row, () => IndexLayout.WriteRecord(row, extreme with { StoredSize = -1 }, 0));
    var shortRow = new byte[27];
    Reject("InvalidRecordLength", shortRow, () => IndexLayout.WriteRecord(shortRow, extreme, 0));
    Reject("UnsupportedVersion", output, () => IndexLayout.WriteIndex(output, snapshot with { Version = 19 }));
    Reject("InvalidReservedHeader", output, () => IndexLayout.WriteIndex(output, snapshot with { ReservedHeaderBytes = new byte[72] }));
    Reject("RecordCountMismatch", output, () => IndexLayout.WriteIndex(output, snapshot with { DeclaredCount = 2 }));
    Reject("InvalidRecordOrdinal", output, () => IndexLayout.WriteIndex(output, snapshot with { Records = [snapshot.Records[0], snapshot.Records[2], snapshot.Records[1]] }));
    Reject("RecordFieldOverflow", output, () => IndexLayout.WriteIndex(output, snapshot with { Records = [snapshot.Records[0], snapshot.Records[1], snapshot.Records[2] with { Offset = -1 }] }));
    var tooLong = new byte[output.Length + 1];
    Reject("RecordCountMismatch", tooLong, () => IndexLayout.WriteIndex(tooLong, snapshot));
    var header = new byte[105];
    Reject("InvalidReservedHeader", header, () => IndexLayout.WriteHeader(header, 18, 0, new byte[74], 0));
    var zero = snapshot with { DeclaredCount = 0, Records = [] };
    IndexLayout.WriteIndex(header, zero);
    Require(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(101)) == 0 && header.AsSpan(28,73).SequenceEqual(snapshot.ReservedHeaderBytes), "empty table retains opaque header");
    Require((await File.ReadAllBytesAsync(originalIndex)).AsSpan().SequenceEqual(raw), "original fixture remains unchanged");
}
finally
{
    // Only remove known test files created in the newly allocated temporary folder.
    foreach (var directory in root.EnumerateDirectories())
    {
        foreach (var name in new[] { "fixture.idx", "fixture.dat", "fixture.d12" })
        {
            var file = Path.Combine(directory.FullName, name);
            if (File.Exists(file)) File.Delete(file);
        }
        directory.Delete();
    }
    root.Delete();
}
