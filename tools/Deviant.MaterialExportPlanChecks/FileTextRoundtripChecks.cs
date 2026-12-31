using System.Buffers.Binary;
using System.Globalization;
using Deviant.Assets;
using Deviant.Formats.Textures;

internal static class FileTextRoundtripChecks
{
    public static void Run()
    {
        var container = new ResourceIdentity(new string('a', 64), 7);
        var catalog = new ResourceIdentity(container.IndexContentId, 11);
        var revision = new SourceRevision(container.IndexContentId, new string('b', 64));
        var extent = new SourceExtent("fixture", 8, 9);
        var native = new ResourceIdentity(container.IndexContentId, 21);
        var row = new TextureCatalogReference(0, TextureCatalogEntryKind.Raw,
            new(IdentifierNamespace.Archive, "123", catalog, 2229), ReferenceStatus.Unique,
            [native], 0, extent, false, null);
        var membership = new TextureCatalogMembership(catalog, revision, 5, extent, 1, 0, [row]);
        var reader = new TextureFileTextV24Reader();
        const int tagOffset = 19;
        const int logicalOffset = 250;
        TextureFileTextV24Document Parse(byte[] record, TextureCatalogMembership? selected = null)
        {
            var body = new byte[tagOffset + record.Length + 13];
            Array.Fill(body, (byte)0xdd);
            record.CopyTo(body.AsSpan(tagOffset));
            var result = reader.Parse(body, tagOffset, tagOffset + record.Length, container, revision,
                new(container, logicalOffset, body.Length), [extent], selected ?? membership);
            return result.Value ?? throw new InvalidOperationException(string.Join("; ", result.Diagnostics));
        }

        int roundtrips = 0;
        TextureFileTextV24Document? example = null;
        foreach (byte selector in new byte[] { 0, 1, 2, 255 })
        foreach (byte sizeGroup in new byte[] { 0, 2, 255 })
        foreach (byte rawSkip in new byte[] { 0, 1, 255 })
        foreach (byte post in new byte[] { 0, 1, 2, 255 })
        {
            foreach (byte descriptors in selector == 1 ? new byte[] { 0, 1, 3, 255 } : new byte[] { 0 })
            {
                byte mipCount = descriptors == 255 ? (byte)255 : (byte)3;
                var record = Record(selector, sizeGroup, rawSkip, post, descriptors, mipCount);
                var document = Parse(record);
                var rewritten = TextureFileTextV24Writer.VerifyOriginal(document, record);
                Require(record.SequenceEqual(rewritten), "Byte-preserving roundtrip.");
                var parsed = Parse(rewritten);
                Require(parsed.RawPostSelectorBoolean == post && parsed.PostSelectorBoolean == (post == 1) &&
                    parsed.Identity.MemberPath == "filetext/" + (logicalOffset + tagOffset).ToString(CultureInfo.InvariantCulture) &&
                    parsed.References.Count == Math.Max(1, (int)descriptors) &&
                    parsed.References[0].Resolution.Status == ReferenceStatus.Unique &&
                    parsed.References.Skip(1).All(r => r.Resolution.Status == ReferenceStatus.Missing),
                    "Reparsed semantics and reference resolution.");
                Require(TextureFileTextV24Writer.SerializeExact(parsed).SequenceEqual(record), "Repeat serialization.");
                roundtrips++;
                if (selector == 1 && descriptors == 3 && sizeGroup == 2 && rawSkip == 0) example = document;
            }
        }
        var original = example ?? throw new InvalidOperationException("Missing fixture.");
        var duplicated = membership with { TextureReferences = [row, row with { ReferenceIndex = 1 }] };
        var duplicateRecord = Record(1, 2, 0, 255, 3, 3);
        var ambiguous = Parse(duplicateRecord, duplicated);
        Require(ambiguous.References[0].Resolution.Status == ReferenceStatus.Ambiguous &&
            TextureFileTextV24Writer.SerializeExact(ambiguous).SequenceEqual(duplicateRecord),
            "Unresolved catalog information does not alter serialized bytes.");

        Reject(original with { Mip0Width = (ushort)(original.Mip0Width + 1) });
        Reject(original with { RawFixedPrefix84 = new byte[83] });
        Reject(original with { PostSelectorBoolean = !original.PostSelectorBoolean });
        Reject(original with { DescriptorCount = 2 });
        Reject(original with { LodDescriptors = [] });
        Reject(original with { SerializedSelector = 3 });
        Reject(original with { MipByteLengthGroups = [] });
        Reject(original with { References = [] });
        Reject(original with { ExactConsumedDecodedExtent = original.ExactConsumedDecodedExtent with { Length = 1000 } });
        Reject(original with { TagExtent = original.TagExtent with { Offset = 0 } });
        var refs = original.References.ToArray();
        refs[0] = refs[0] with { Reference = refs[0].Reference with { Id = "000123" } };
        Reject(original with { References = refs });
        refs[0] = refs[0] with { Reference = refs[0].Reference with { Id = "4294967296" } };
        Reject(original with { References = refs });
        refs[0] = refs[0] with { Reference = refs[0].Reference with { Id = "123", Owner = catalog } };
        Reject(original with { References = refs });
        var originalBytes = TextureFileTextV24Writer.SerializeExact(original);
        var changedPrefix = original.RawFixedPrefix84.ToArray();
        changedPrefix[83] ^= 0xff;
        var modified = original with { RawFixedPrefix84 = changedPrefix };
        Require(!TextureFileTextV24Writer.SerializeExact(modified).SequenceEqual(originalBytes),
            "Opaque source bytes must not be silently discarded.");
        try
        {
            TextureFileTextV24Writer.VerifyOriginal(modified, originalBytes);
            throw new InvalidOperationException("Modified source was incorrectly certified.");
        }
        catch (TextureFormatException) { }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            TextureFileTextV24Writer.SerializeExact(original, cancelled.Token);
            throw new InvalidOperationException("Cancellation ignored.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine($"PASS FILETEXT v24 {roundtrips} independent byte-exact records, ambiguous/unresolved references, 13 malformed mutations and cancellation.");
    }

    private static byte[] Record(byte selector, byte groupSelector, byte rawSkip, byte post,
        byte descriptors, byte mips)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("FILETEXT"u8);
        writer.Write(24u);
        var prefix = Enumerable.Range(0, 84).Select(i => (byte)(i * 37 + 19)).ToArray();
        prefix[7] = mips;
        prefix[12] = groupSelector;
        prefix[13] = rawSkip;
        writer.Write(prefix);
        writer.Write(selector);
        if (selector == 1)
        {
            writer.Write((byte)0xec);
            writer.Write(descriptors);
            for (int i = 0; i < descriptors; i++)
            {
                writer.Write((ushort)(9001 + i));
                writer.Write((ushort)(40000 - i));
                writer.Write((ushort)(65535 - i));
                writer.Write((byte)(i * 3));
            }
        }
        writer.Write(post);
        writer.Write((byte)0xfa);
        writer.Write((byte)0x17);
        int groups = rawSkip == 1 ? 0 : groupSelector == 2 ? 6 : 1;
        for (int g = 0; g < groups; g++)
        for (int m = 0; m < mips; m++)
            writer.Write(0xfedc0000u + (uint)(g * mips + m));
        for (int i = 0; i < Math.Max(1, (int)descriptors); i++)
        {
            writer.Write(i == 0 ? 2229u : i % 2 == 0 ? 2230u : 0xfedcba98u);
            writer.Write(123u + (uint)i);
            writer.Write(0xabcd1234u + (uint)i);
        }
        writer.Flush();
        return stream.ToArray();
    }

    private static void Reject(TextureFileTextV24Document document)
    {
        try { TextureFileTextV24Writer.SerializeExact(document); }
        catch (TextureFormatException) { return; }
        throw new InvalidOperationException("Structurally inconsistent document accepted.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
