using System.Buffers.Binary;
using System.Globalization;

namespace Deviant.Core;

public static class IndexLayout
{
    public const int HeaderLength = 105;
    public const int RecordLength = 28;
    public const uint SupportedVersion = 18;
    public const string ParserVersion = "deviant-pc-v18-1";
    public static ReadOnlySpan<byte> Magic => "QUANTICDREAMTABINDEX"u8;
    public static string VolumeName(string stem, uint package) =>
        stem + (package == 0 ? ".dat" : ".d" + package.ToString("D2", CultureInfo.InvariantCulture));
    public static ResourceRecord ReadRecord(ReadOnlySpan<byte> bytes, long ordinal, string stem)
    {
        if (bytes.Length != RecordLength) throw new ArchiveException("TruncatedRecord", "An index record is truncated.");
        var package = BinaryPrimitives.ReadUInt32BigEndian(bytes[24..]);
        return new(ordinal, BinaryPrimitives.ReadUInt32BigEndian(bytes),
            BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]), BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]),
            package, BinaryPrimitives.ReadUInt32BigEndian(bytes[12..]),
            BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]), BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]),
            VolumeName(stem, package));
    }
    /// <summary>Serialize exactly the PC v18 header, including uninterpreted source fields.</summary>
    public static void WriteHeader(Span<byte> bytes, uint version, uint unknownHeaderWord,
        ReadOnlySpan<byte> reservedHeaderBytes, uint count)
    {
        ValidateHeader(bytes.Length, version, reservedHeaderBytes.Length);
        reservedHeaderBytes.CopyTo(bytes[28..101]);
        Magic.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[20..], version);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[24..], unknownHeaderWord);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[101..], count);
    }

    /// <summary>Serialize one native row. The ordinal is its table position, not a stored field.</summary>
    public static void WriteRecord(Span<byte> bytes, ResourceRecord record, long expectedOrdinal)
    {
        if (bytes.Length != RecordLength) throw new ArchiveException("InvalidRecordLength", "The output row must be exactly 28 bytes.");
        ValidateRecord(record, expectedOrdinal);
        WriteRecordFields(bytes, record);
    }

    /// <summary>Encode the complete table into an exact-sized caller-owned buffer.
    /// This does not write a native file or validate/edit dependent volumes or sidecars.</summary>
    public static void WriteIndex(Span<byte> bytes, ArchiveSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateHeader(HeaderLength, snapshot.Version, snapshot.ReservedHeaderBytes.Length);
        if (snapshot.Records.Count != snapshot.DeclaredCount ||
            bytes.Length != HeaderLength + (long)snapshot.DeclaredCount * RecordLength)
            throw new ArchiveException("RecordCountMismatch", "The record count and output index length must agree.");
        // Validate every row before touching the caller's output buffer.
        for (int i = 0; i < snapshot.Records.Count; i++) ValidateRecord(snapshot.Records[i], i);
        WriteHeader(bytes[..HeaderLength], snapshot.Version, snapshot.UnknownHeaderWord,
            snapshot.ReservedHeaderBytes, snapshot.DeclaredCount);
        for (int i = 0; i < snapshot.Records.Count; i++)
            WriteRecordFields(bytes.Slice(HeaderLength + i * RecordLength, RecordLength), snapshot.Records[i]);
    }

    private static void ValidateHeader(int length, uint version, int reservedLength)
    {
        if (length != HeaderLength) throw new ArchiveException("InvalidHeaderLength", "The output header must be exactly 105 bytes.");
        if (version != SupportedVersion) throw new ArchiveException("UnsupportedVersion", "Only PC index version 18 can be serialized.");
        if (reservedLength != 73) throw new ArchiveException("InvalidReservedHeader", "The exact 73 reserved header bytes are required.");
    }

    private static void ValidateRecord(ResourceRecord record, long expectedOrdinal)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (expectedOrdinal < 0 || expectedOrdinal >= uint.MaxValue || record.Ordinal != expectedOrdinal)
            throw new ArchiveException("InvalidRecordOrdinal", "The record ordinal must match its zero-based position in the PC v18 table.");
        if (record.Offset is < 0 or > uint.MaxValue || record.StoredSize is < 0 or > uint.MaxValue)
            throw new ArchiveException("RecordFieldOverflow", "Physical offset and stored size must fit unsigned 32-bit fields.");
    }

    private static void WriteRecordFields(Span<byte> bytes, ResourceRecord record)
    {
        BinaryPrimitives.WriteUInt32BigEndian(bytes, record.Type);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], record.Flags);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[8..], record.Id);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[12..], checked((uint)record.Offset));
        BinaryPrimitives.WriteUInt32BigEndian(bytes[16..], checked((uint)record.StoredSize));
        BinaryPrimitives.WriteUInt32BigEndian(bytes[20..], record.AlternativeSize);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[24..], record.Package);
    }

    public static bool SameStoredRecord(ResourceRecord a, ResourceRecord b) =>
        a.Ordinal == b.Ordinal && a.Type == b.Type && a.Flags == b.Flags && a.Id == b.Id && a.Package == b.Package &&
        a.Offset == b.Offset && a.StoredSize == b.StoredSize && a.AlternativeSize == b.AlternativeSize;
    public static bool InBounds(long offset, long length, long sourceLength) =>
        offset >= 0 && length >= 0 && sourceLength >= 0 && offset <= sourceLength && length <= sourceLength - offset;
}
