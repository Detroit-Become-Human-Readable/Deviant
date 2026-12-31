using System.Buffers.Binary;
using System.Globalization;
using Deviant.Assets;

namespace Deviant.Formats.Textures;

/// <summary>
/// Re-encodes one structurally complete FILETEXT v24 record in memory.
/// Not a DC_DATA/container writer or proof that a modified texture will load.
/// </summary>
public static class TextureFileTextV24Writer
{
    /// <summary>Requires a byte-identical roundtrip against an independently retained source record.</summary>
    public static byte[] VerifyOriginal(TextureFileTextV24Document document, ReadOnlySpan<byte> original,
        CancellationToken token = default)
    {
        var bytes = SerializeExact(document, token);
        token.ThrowIfCancellationRequested();
        if (!original.SequenceEqual(bytes))
            throw Invalid("Re-encoded bytes differ from the retained source record.");
        return bytes;
    }

    /// <summary>Re-encodes the supplied fields without certifying that they still match an original source.</summary>
    public static byte[] SerializeExact(TextureFileTextV24Document document, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        token.ThrowIfCancellationRequested();

        var prefix = document.RawFixedPrefix84;
        var extent = document.ExactConsumedDecodedExtent;
        var tag = document.TagExtent;
        if (prefix is not { Length: TextureFileTextV24Reader.FixedPrefixLength } ||
            extent.Container.MemberPath is not null || extent.Offset < 0 ||
            extent.Length is < 112 or > TextureFileTextV24Reader.MaximumRecordBytes ||
            extent.Offset > long.MaxValue - extent.Length ||
            tag.Container != extent.Container || tag.Offset != extent.Offset || tag.Length != 12 ||
            document.Identity.IndexContentId != extent.Container.IndexContentId ||
            document.Identity.Ordinal != extent.Container.Ordinal ||
            document.Identity.MemberPath != "filetext/" + extent.Offset.ToString(CultureInfo.InvariantCulture) ||
            document.Revision.IndexContentId != extent.Container.IndexContentId)
            throw Invalid("Invalid record provenance or extent.");

        if (prefix[0] != document.FirstByte ||
            BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(1)) != document.Mip0Width ||
            BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(3)) != document.Mip0Height ||
            BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(5)) != document.ThirdU16 ||
            prefix[7] != document.MipSizeCount || prefix[12] != document.SizeGroupSelector ||
            (prefix[13] == 1) != document.SkipLodSizeTables ||
            BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(16)) != document.NativeRegistryKey ||
            (document.RawPostSelectorBoolean == 1) != document.PostSelectorBoolean)
            throw Invalid("Typed fields conflict with the retained raw bytes.");

        bool hasDescriptors = document.SerializedSelector == 1;
        if ((!hasDescriptors && (document.SelectorLeadingByte != 0 || document.DescriptorCount != 0)) ||
            document.LodDescriptors == null || document.LodDescriptors.Count != document.DescriptorCount ||
            document.LodDescriptors.Any(d => d == null))
            throw Invalid("Invalid LOD descriptor table.");
        int groupCount = document.SkipLodSizeTables ? 0 : document.SizeGroupSelector == 2 ? 6 : 1;
        if (document.MipByteLengthGroups == null || document.MipByteLengthGroups.Count != groupCount ||
            document.MipByteLengthGroups.Any(group => group == null || group.Count != document.MipSizeCount))
            throw Invalid("Invalid mip byte-length tables.");
        int referenceCount = Math.Max(1, (int)document.DescriptorCount);
        if (document.References == null || document.References.Count != referenceCount)
            throw Invalid("Invalid resource reference count.");

        int length = 12 + prefix.Length + 1 + (hasDescriptors ? 2 + 7 * document.DescriptorCount : 0) +
            3 + 4 * groupCount * document.MipSizeCount + 12 * referenceCount;
        if (length != extent.Length)
            throw Invalid("Serialized fields do not match the original record boundary.");

        var bytes = new byte[length];
        "FILETEXT"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 24);
        prefix.CopyTo(bytes.AsSpan(12));
        int cursor = 12 + prefix.Length;
        bytes[cursor++] = document.SerializedSelector;
        if (hasDescriptors)
        {
            bytes[cursor++] = document.SelectorLeadingByte;
            bytes[cursor++] = document.DescriptorCount;
            foreach (var descriptor in document.LodDescriptors)
            {
                token.ThrowIfCancellationRequested();
                U16(descriptor.Width);
                U16(descriptor.Height);
                U16(descriptor.ThirdU16);
                bytes[cursor++] = descriptor.TrailingByte;
            }
        }
        bytes[cursor++] = document.RawPostSelectorBoolean;
        bytes[cursor++] = document.PostSelectorByte0;
        bytes[cursor++] = document.PostSelectorByte1;
        foreach (var group in document.MipByteLengthGroups)
        foreach (var size in group)
        {
            token.ThrowIfCancellationRequested();
            U32(size);
        }
        for (int i = 0; i < referenceCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var reference = document.References[i];
            if (reference == null || reference.Sequence != i || reference.Reference is not { } pair ||
                pair.Namespace != IdentifierNamespace.Archive || pair.Owner != document.Identity ||
                pair.ResourceType is not uint type ||
                !uint.TryParse(pair.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                pair.Id != id.ToString(CultureInfo.InvariantCulture))
                throw Invalid("Invalid serialized resource reference.");
            U32(type);
            U32(id);
            U32(reference.FollowingUInt32);
        }
        token.ThrowIfCancellationRequested();
        if (cursor != length)
            throw Invalid("Serialized length mismatch.");
        return bytes;

        void U16(ushort value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(cursor), value);
            cursor += 2;
        }
        void U32(uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(cursor), value);
            cursor += 4;
        }
    }

    private static TextureFormatException Invalid(string message) =>
        new("NativeFileTextSerializationInvalid", message);
}
