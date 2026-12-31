using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Textures;

internal static class MaterialDetachedEligibilityChecks
{
    public static void Run()
    {
        var index = new string('a', 64);
        string hash = new('b', 64), mipHash = new('c', 64), bufferHash = new('d', 64);
        var revision = new SourceRevision(index, new string('e', 64));
        var container = new ResourceIdentity(index, 10);
        var texture = new ResourceIdentity(index, 12);
        var key = new MaterialSlotKey(10, "dc-object/1/2130/101", 0, 0, 0);
        var receipt = new MaterialSlotReceipt(revision, key, 11, "dc-object/2/2133/102",
            "dc-object/3/2137/103", 12, hash);
        var selection = new MaterialExportSelection(1, hash, receipt, hash);
        var catalogSource = new MaterialStoredSource(new(11, 3, 0, 1, 0, 300, 100, 0, "fixture.dat"),
            new("fixture.dat", 300, 100, hash));
        var containerSource = new MaterialStoredSource(new(10, 29, 0, 1, 0, 200, 100, 0, "fixture.dat"),
            new("fixture.dat", 200, 100, hash));
        var payload = new MaterialStoredSource(new(12, 2229, 0, 1, 0, 400, 320, 0, "fixture.dat"),
            new("fixture.dat", 400, 320, hash));
        var range = new MaterialDecodedRange(new(container, 20, 100), hash);
        MaterialMemberSource Member(string name) => new(name, range, range, range);
        var mip = new NativeTextureMipSource(0, 2, 2, texture, hash, mipHash,
            new("fixture.dat", 432, 288, bufferHash), new(texture, 0, 16));
        var plan = new MaterialExportPlan(selection, catalogSource, containerSource, 1, range,
            Member(key.MeshMember), range, Member(receipt.MaterialMember), range, range,
            Member(receipt.TextureMember), "filetext/20", range, hash,
            [new(0, 12, [0], 256)], [payload], [mip],
            new(new(2, 2, 1, "Bgra8", true), new(2, 2, 1, "Rgba8", true), 164, true),
            new(0, false, 1, 1, 1, 2, 2, true), 0, 0);

        var eligible = plan.DetachedCandidate;
        Require(eligible.ByteLayoutQualified && eligible.LayoutIssues.IsEmpty && !eligible.CanConstructCandidate &&
            eligible.RemainingProofs.Select(p => p.Code).SequenceEqual(new[] { "SharedBindingUnresolved", "LiteralSegmentsUnverified" }),
            "Compatible bytes cannot establish shared use or payload write qualification.");
        using var json = JsonDocument.Parse(plan.ToUtf8());
        Require(!json.RootElement.GetProperty("detachedCandidate").GetProperty("canConstructCandidate").GetBoolean(),
            "JSON incorrectly claims a candidate.");
        Issue(plan with { NativeLayout = plan.NativeLayout with { Format = 5 } }, "UnsupportedNativeFormat");
        Issue(plan with { NativeLayout = plan.NativeLayout with { Format = 11 } }, "UnsupportedNativeFormat");
        Issue(plan with { NativeLayout = plan.NativeLayout with { Converted = true } }, "UnsupportedNativeFormat");
        Issue(plan with { NativeLayout = plan.NativeLayout with { SizeGroupSelector = 2 } }, "UnsupportedNativeFormat");
        Issue(plan with { Dds = plan.Dds with { Original = plan.Dds.Original with { Format = "Rgba8" } } }, "UnsupportedNativeFormat");
        Issue(plan with { Dds = plan.Dds with { Replacement = plan.Dds.Replacement with { Width = 3 } } }, "DimensionMismatch");
        Issue(plan with { Dds = plan.Dds with { Replacement = plan.Dds.Replacement with { IsSrgb = false } } }, "ColorSpaceMismatch");
        Issue(plan with { Dds = plan.Dds with { Replacement = plan.Dds.Replacement with { Format = "Bc3" } } }, "UnsupportedReplacement");
        Issue(plan with { Dds = plan.Dds with { ReplacementBytes = 163 } }, "UnsupportedReplacement");
        Issue(plan with { NativeLayout = plan.NativeLayout with { MipCount = 2 } }, "CompleteMipChainRequired");
        Issue(plan with { NativeLayout = plan.NativeLayout with { DescriptorCount = 2 } }, "CompleteMipChainRequired");
        Issue(plan with { Mips = [mip, mip] }, "MipEvidenceIncomplete");
        Issue(plan with { Mips = [mip with { MipExtent = mip.MipExtent! with { Offset = 1 } }] }, "MipEvidenceIncomplete");
        Issue(plan with { Mips = [mip with { MipExtent = mip.MipExtent! with { Length = 15 } }] }, "MipEvidenceIncomplete");
        Issue(plan with { Mips = [mip with { DecodedSha256 = "bad" }] }, "MipEvidenceIncomplete");
        Issue(plan with { Mips = [mip with { OriginalSha256 = mipHash }] }, "MipEvidenceIncomplete");
        Issue(plan with { Payloads = [payload with { Row = payload.Row with { Type = 2230 } }] }, "MipEvidenceIncomplete");
        Issue(plan with { Payloads = [payload with { Row = payload.Row with { Validity = ResourceValidity.InvalidRange } }] }, "MipEvidenceIncomplete");
        Issue(plan with { References = [plan.References[0] with { FollowingUInt32 = 16 }] }, "MipEvidenceIncomplete");
        Issue(plan with { FileTextRoundTripSha256 = mipHash }, "MissingMetadataProof");
        Require((plan with { OtherActiveEditsWithSameBaseResource = 1 }).DetachedCandidate.RemainingProofs
            .Any(p => p.Code == "ConflictingProjectEdits"), "Shared project edits were hidden.");

        foreach (bool srgb in new[] { false, true })
        {
            byte[] colors =
            [
                255, 40, 0, 0, 0, 255, 80, 85,
                25, 50, 255, 170, 192, 128, 64, 255
            ];
            byte[] expected =
            [
                0, 40, 255, 0, 80, 255, 0, 85,
                255, 50, 25, 170, 64, 128, 192, 255
            ];
            var original = Dds(2, 2, true, srgb, new byte[16]);
            var replacement = Dds(2, 2, false, srgb, colors);
            var reader = new DdsTextureReader();
            var sourceDoc = NativeBgra(srgb, expected).Document;
            var replacementDoc = reader.Read(replacement);
            var converted = TextureBgra8Channels.ReorderRgba8ForBgra8(sourceDoc, replacementDoc);
            Require(converted.SequenceEqual(expected), "Incorrect native BGRA channel order.");
            var wrapped = original.ToArray();
            converted.CopyTo(wrapped.AsSpan(148));
            var decoded = new DdsTextureDecoder().DecodeMip(reader.Read(wrapped));
            Require(decoded.Rgba8.Span.SequenceEqual(colors) && decoded.IsSrgb == srgb,
                "BGRA reconstruction does not reproduce exact RGBA including transparent RGB.");
            Require(original.AsSpan(148).SequenceEqual(new byte[16]) &&
                replacement.AsSpan(148).SequenceEqual(colors), "Channel conversion mutated source.");

            Reject(() => TextureBgra8Channels.ReorderRgba8ForBgra8(replacementDoc, replacementDoc));
            Reject(() => TextureBgra8Channels.ReorderRgba8ForBgra8(sourceDoc, sourceDoc));
            Reject(() => TextureBgra8Channels.ReorderRgba8ForBgra8(sourceDoc, reader.Read(Dds(2, 2, false, !srgb, colors))));
            Reject(() => TextureBgra8Channels.ReorderRgba8ForBgra8(sourceDoc, reader.Read(Dds(1, 2, false, srgb, colors[..8]))));
            Reject(() => TextureBgra8Channels.ReorderRgba8ForBgra8(sourceDoc, reader.Read(replacement.Concat(new byte[] { 0 }).ToArray())));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                TextureBgra8Channels.ReorderRgba8ForBgra8(sourceDoc, replacementDoc, cancelled.Token);
                throw new InvalidOperationException("Cancellation ignored.");
            }
            catch (OperationCanceledException) { }
        }
        Console.WriteLine("PASS detached material eligibility: BGRA8 byte layout, 20 incompatible evidence cases, shared binding/literal proof remain blocked; exact RGBA↔BGRA channel roundtrip in linear and sRGB.");

        static void Issue(MaterialExportPlan value, string code)
        {
            var answer = value.DetachedCandidate;
            Require(!answer.ByteLayoutQualified && !answer.CanConstructCandidate &&
                answer.LayoutIssues.Any(p => p.Code == code), "Missing eligibility blocker: " + code);
        }
    }

    // Independent synthetic format-0 native source; exercises the real FILETEXT and ETF decoder,
    // not merely a DDS header that claims a byte order.
    private static NativeTextureDecodedDocument NativeBgra(bool srgb, byte[] bgra)
    {
        var index = new string('f', 64);
        var revision = new SourceRevision(index, new string('c', 64));
        var container = new ResourceIdentity(index, 51);
        var catalog = new ResourceIdentity(index, 52);
        var payloadId = new ResourceIdentity(index, 53);
        const int padded = 256;
        var payload = Enumerable.Repeat((byte)0xa5, 64 + padded).ToArray();
        "QZIP\0ETF_RAW_"u8.CopyTo(payload);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(21), (uint)(payload.Length - 32));
        "segs"u8.CopyTo(payload.AsSpan(32));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(36), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(38), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(40), padded);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(44), padded);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(48), padded);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(50), padded);
        payload.AsSpan(52, 4).Clear();
        bgra.CopyTo(payload.AsSpan(64));
        var metadata = new byte[96 + 3 + 7 + 3 + 4 + 12];
        "FILETEXT"u8.CopyTo(metadata);
        BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(8), 24);
        metadata[13] = metadata[15] = 2; // width, height
        metadata[17] = metadata[19] = 1; // third u16, mip count
        metadata[24] = 1; // 2D size table
        metadata[26] = srgb ? (byte)1 : (byte)0;
        metadata[96] = metadata[98] = 1;
        metadata[99] = metadata[101] = 2;
        metadata[103] = 1;
        metadata[105] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(109), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(113), 2229);
        BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(117), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(121), padded);
        string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
        var metadataExtent = new SourceExtent("fixture.dat", 0, metadata.Length, Hash(metadata));
        var member = new TextureCatalogReference(0, TextureCatalogEntryKind.Raw,
            new(IdentifierNamespace.Archive, "1", catalog, 2229), ReferenceStatus.Unique,
            [payloadId], 0, new("fixture.dat", 200, 9), false, null);
        var membership = new TextureCatalogMembership(catalog, revision, 1, member.Extent, 1, 0, [member]);
        var parsed = new TextureFileTextV24Reader().Parse(metadata, 0, metadata.Length, container, revision,
            new(container, 0, metadata.Length), [metadataExtent], membership);
        Require(parsed.Value != null, "Native format-0 metadata fixture is invalid.");
        var source = new NativeTextureSource(payloadId, revision, catalog, Hash(metadata),
            new(container, 29, 1, metadataExtent, metadata, Hash(metadata)),
            parsed.Value!, metadata, Hash(metadata),
            [new(payloadId, 2229, 1, new("fixture.dat", 400, payload.Length, Hash(payload)), payload, Hash(payload))]);
        var decoded = new NativeTextureDecoder().ReadDetailed(source);
        Require(decoded.Conversion == null && decoded.Document.Info.Format == TextureStorageFormat.Bgra8 &&
            decoded.Document.Info.IsSrgb == srgb && decoded.OmittedMipIndices.Count == 0 &&
            decoded.SupportedMips.Count == 1 && decoded.SupportedMips[0].MipExtent == new DecodedExtent(payloadId, 0, 16) &&
            decoded.SupportedMips[0].DecodedSha256 == Hash(bgra) &&
            decoded.Document.OriginalBytes.Span[148..].SequenceEqual(bgra),
            "Native format 0 did not preserve the exact BGRA byte order and range.");
        return decoded;
    }

    private static byte[] Dds(int width, int height, bool bgra, bool srgb, byte[] pixels)
    {
        var bytes = new byte[148 + pixels.Length];
        "DDS "u8.CopyTo(bytes);
        Put(4, 124); Put(8, 0x100f); Put(12, (uint)height); Put(16, (uint)width); Put(20, (uint)(width * 4));
        Put(28, 1); Put(76, 32); Put(80, 4); "DX10"u8.CopyTo(bytes.AsSpan(84)); Put(108, 0x1000);
        Put(128, bgra ? srgb ? 91u : 87u : srgb ? 29u : 28u); Put(132, 3); Put(140, 1);
        pixels.CopyTo(bytes.AsSpan(148));
        return bytes;
        void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (TextureFormatException) { return; }
        throw new InvalidOperationException("An incompatible channel conversion was accepted.");
    }
}
