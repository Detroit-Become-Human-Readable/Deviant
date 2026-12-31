using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Containers;
using Deviant.Formats.Textures;

internal static class NativeMaterialBindingCensusChecks
{
    public static void Run()
    {
        var index = new string('a', 64);
        var revision = new SourceRevision(index, new string('b', 64));
        var owner = new ResourceIdentity(index, 31);
        var catalogIdentity = new ResourceIdentity(index, 32);
        var payloadIdentity = new ResourceIdentity(index, 33);
        var extent = new SourceExtent("fixture.dat", 500, 100, new string('c', 64));
        var row = new TextureCatalogReference(0, TextureCatalogEntryKind.Raw,
            new(IdentifierNamespace.Archive, "123", catalogIdentity, 2229), ReferenceStatus.Unique, [payloadIdentity],
            0, new("catalog.dat", 20, 9), false, null);
        var membership = new TextureCatalogMembership(catalogIdentity, revision, 8,
            new("catalog.dat", 0, 100), 2, 1, [row]);
        var companion = new AssetRelationship(catalogIdentity, AssetRelationshipKind.Container, "companion",
            new(IdentifierNamespace.Archive, "456", catalogIdentity, 29),
            new(ReferenceStatus.Unique, [owner]), new(true, "COM_CONT v6", "fixture companion", new("catalog.dat", 29, 9)));
        var catalog = new NativeMaterialCensusCatalog(membership, companion);
        (uint Type, uint Id, byte[] Bytes)[] frames =
        [
            (2130, 10, Mesh([[100, 100], [100]])),
            (2130, 11, Mesh([[100]])),
            (2133, 100, Shader([(2137, 300), (2137, 300), (0, 0)])),
            (2133, 101, Shader([(2137, 300)]).Concat(new byte[] { 0xca, 0xfe, 0x11 }).ToArray()), // orphan shader plus opaque suffix
            (2137, 300, Texture()),
            (2137, 301, Texture()), // another exact FILETEXT use of same payload
            (9999, 12, [1, 2, 3, 4, 5])
        ];

        NativeObjectDirectoryDocument Directory((uint Type, uint Id, byte[] Bytes)[] input)
        {
            using var body = new MemoryStream();
            using (var writer = new BinaryWriter(body, System.Text.Encoding.UTF8, true))
                foreach (var frame in input)
                {
                    writer.Write((uint)frame.Bytes.Length);
                    writer.Write((byte)0); writer.Write(0u); writer.Write(0u);
                    writer.Write(frame.Bytes);
                }
            var raw = body.ToArray();
            var prefix = new byte[24 + input.Length * 8 + 16];
            "DC_INFO "u8.CopyTo(prefix); Word(prefix, 8, 3); Word(prefix, 12, (uint)(8 + input.Length * 8));
            Word(prefix, 20, (uint)input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                Word(prefix, 24 + i * 8, input[i].Type); Word(prefix, 28 + i * 8, input[i].Id);
            }
            int header = prefix.Length - 16;
            "DC_DATA "u8.CopyTo(prefix.AsSpan(header)); Word(prefix, header + 8, 23); Word(prefix, header + 12, (uint)raw.Length);
            var parsed = new NativeObjectDirectoryReader().ParseMetadata(prefix, raw, owner, revision,
                new(owner, prefix.Length, raw.Length), [extent]);
            return parsed.Value ?? throw new InvalidOperationException("Fixture directory invalid: " + string.Join("; ", parsed.Diagnostics));
        }
        NativeMaterialBindingCensus Read(NativeObjectDirectoryDocument input, NativeMaterialCensusCatalog? selected = null,
            NativeMaterialCensusLimits? limits = null, CancellationToken token = default) =>
            NativeMaterialBindingCensusReader.ReadDirectory(input, [extent], selected, limits, token);
        var directory = Directory(frames);
        var local = Read(directory);
        Require(local.StoredMeshSlotCoverageComplete && !local.CatalogPayloadCoverageComplete &&
            local.DeclaredFrames == frames.Length && local.ObservedFrames == frames.Length &&
            local.Primitives.Length == 4 && local.ShaderSlots.Length == 4 && local.PrimitiveSlots.Length == 12 &&
            local.PrimitiveSlots.Count(use => use.Status == NativeStoredBindingStatus.Unique) == 8 &&
            local.PrimitiveSlots.Count(use => use.Status == NativeStoredBindingStatus.Unbound) == 4,
            "Every group/part/slot, including duplicate uses and unbound slots, must remain distinct.");
        Require(local.PrimitiveSlots.Select(u => (u.Mesh, u.Group, u.Primitive, u.Slot)).Distinct().Count() == 12 &&
            local.ShaderSlots.Count(s => s.ResolvedPrimitiveCount == 0) == 1 &&
            local.Textures.Length == 2 && local.Textures.All(t => t.Catalog == null && t.PayloadReferences.IsEmpty) &&
            local.Gaps.Any(gap => gap.Code == "CatalogAssociationUnresolved") &&
            local.FrameOutcomes.Length == 6 && local.FrameOutcomes.Count(f => !f.Parsed) == 2 &&
            local.FrameOutcomes.Any(f => f.UnparsedSuffixExtent?.Length == 3 &&
                f.UnparsedSuffixSha256 == Convert.ToHexStringLower(SHA256.HashData(new byte[] { 0xca, 0xfe, 0x11 }))) &&
            local.OtherTypes.SequenceEqual(new[] { new NativeMaterialOtherType(9999, 1) }) &&
            local.SharedUseOutsideSuppliedScope == "Unresolved", "Orphan shader, unknown class and catalog-less scope must be explicit.");
        var complete = Read(directory, catalog);
        Require(complete.StoredMeshSlotCoverageComplete && complete.CatalogPayloadCoverageComplete &&
            complete.Textures.All(t => t.Catalog == catalogIdentity && t.PayloadReferences.Length == 1 &&
                t.PayloadReferences[0].Candidates.SequenceEqual(new[] { payloadIdentity }) &&
                t.FileTextSha256?.Length == 64) &&
            complete.SharedUseOutsideSuppliedScope == "Unresolved", "Exact supplied catalog references, not global exclusivity.");
        Require(JsonSerializer.SerializeToUtf8Bytes(complete).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(Read(directory, catalog))),
            "Repeat census is nondeterministic.");
        NativeMaterialArchiveCensusChecks.Run(complete, local, revision);
        var selectedUse = complete.PrimitiveSlots.First(s => s.Status == NativeStoredBindingStatus.Unique);
        var selectedKey = new MaterialSlotKey(selectedUse.Mesh.Ordinal, selectedUse.Mesh.MemberPath!,
            selectedUse.Group, selectedUse.Primitive, selectedUse.Slot);
        var payload = new Deviant.Core.ResourceRecord(33,2229,0,123,0,0,100,0,"fixture.dat");
        var projection = NativeMaterialLocalUseProjection.Project(complete,catalog,selectedKey,[payload],displayLimit:3);
        Require(projection.KnownCatalogRows == 1 && projection.KnownFileTextReferences == 2 &&
            projection.KnownPrimitiveSlots == 8 && projection.OtherKnownPrimitiveSlots == 7 &&
            projection.PossibleMatches == 0 && projection.Rows.Length == 3 && projection.OmittedDisplayRows == 8 &&
            projection.UnknownFrameCount == 1 && projection.OpaqueShaderSuffixes == 1 &&
            projection.MeshCoverageComplete && projection.PayloadCoverageComplete && projection.OtherConsumers == "Unresolved",
            "Local same-payload use projection loses exact categories, counts or unresolved scope.");
        var partialProjection = NativeMaterialLocalUseProjection.Project(local,catalog,selectedKey,[payload]);
        Require(partialProjection.KnownCatalogRows == 1 && partialProjection.KnownFileTextReferences == 0 &&
            !partialProjection.PayloadCoverageComplete && partialProjection.UnresolvedGaps != 0,
            "Catalog-less FILETEXT projection claimed complete.");
        var wrongTypedPayload = NativeMaterialLocalUseProjection.Project(complete,catalog,selectedKey,[payload with {Type=2230}]);
        Require(wrongTypedPayload.Rows.IsEmpty,"Typed payload mismatch accepted.");
        var uncertainProjection = NativeMaterialLocalUseProjection.Project(complete with {
            Textures=complete.Textures.Select(t=>t with { PayloadReferences=t.PayloadReferences.Select(r=>r with {
                Status=ReferenceStatus.Ambiguous}).ToImmutableArray() }).ToImmutableArray() },catalog,selectedKey,[payload]);
        Require(uncertainProjection.PossibleMatches == 10 && uncertainProjection.KnownFileTextReferences == 0 &&
            uncertainProjection.KnownPrimitiveSlots == 0,"Ambiguous references reported known.");
        var missingPair = NativeMaterialLocalUseProjection.Project(complete with {
            Textures=complete.Textures.Select(t=>t with { PayloadReferences=t.PayloadReferences.Select(r=>r with {
                Status=ReferenceStatus.Missing, Candidates=[], CatalogReferenceIndices=[]}).ToImmutableArray() }).ToImmutableArray() },
            catalog,selectedKey,[payload]);
        Require(missingPair.PossibleMatches == 10 && missingPair.KnownFileTextReferences == 0,
            "Exact unresolved raw typed pair was hidden or treated as resolved.");
        using var cancelledProjection = new CancellationTokenSource(); cancelledProjection.Cancel();
        try { NativeMaterialLocalUseProjection.Project(complete,catalog,selectedKey,[payload],token:cancelledProjection.Token);
            throw new InvalidOperationException("Local projection ignored cancellation."); }
        catch(OperationCanceledException) {}        Console.WriteLine("PASS local material usage presentation: 11 exact categorized matches, selected/other uses, bounded display, typed isolation, unresolved and possible matches.");
        var projectedAway = Read(directory with { Objects = [] }, catalog);
        Require(projectedAway.PrimitiveSlots.Length == 12 && projectedAway.DeclaredFrames == 7,
            "Caller-provided partial object projection cannot hide raw directory rows.");
        var invalidCatalog = Read(directory, catalog with { Companion = companion with {
            Resolution = new(ReferenceStatus.Ambiguous, [owner, payloadIdentity]) } });
        Require(invalidCatalog.StoredMeshSlotCoverageComplete && !invalidCatalog.CatalogPayloadCoverageComplete &&
            invalidCatalog.Textures.All(t => t.Catalog == null), "Ambiguous companion falsely certified.");
        var unresolvedCatalog = Read(directory, new(membership with { TextureReferences = [], NonTextureReferenceCount = 2 }, companion));
        Require(!unresolvedCatalog.CatalogPayloadCoverageComplete &&
            unresolvedCatalog.Textures.All(t => t.PayloadReferences[0].Status == ReferenceStatus.Missing &&
                t.PayloadReferences[0].Type == 2229 && t.PayloadReferences[0].Id == "123"),
            "Unresolved typed FILETEXT evidence was discarded.");

        var unresolvedFrames = frames.Concat(new (uint, uint, byte[])[]
        {
            (2130, 20, Mesh([[777]])), // missing material
            (2130, 21, Mesh([[100]])[..^1]), // malformed mesh
            (2133, 102, Shader([(8888, 44), (2137, 777)])), // unknown bound pair, missing texture
            (2133, 103, Shader([(2137, 300)])[..^2]), // malformed shader
            (2137, 300, Texture()), // duplicate texture native ID
            (2137, 302, Texture()[..^1]) // invalid footer
        }).ToArray();
        var unresolved = Read(Directory(unresolvedFrames), catalog);
        Require(!unresolved.StoredMeshSlotCoverageComplete && !unresolved.CatalogPayloadCoverageComplete &&
            unresolved.Primitives.Any(p => p.Status == NativeStoredBindingStatus.Missing) &&
            unresolved.ShaderSlots.Any(s => s.Status == NativeStoredBindingStatus.Ambiguous && s.TextureCandidates.Length == 2) &&
            unresolved.ShaderSlots.Any(s => s.Status == NativeStoredBindingStatus.Unsupported && s.Type == 8888 && s.Id == 44) &&
            unresolved.ShaderSlots.Any(s => s.Status == NativeStoredBindingStatus.Missing && s.Id == 777) &&
            unresolved.Gaps.Any(g => g.Code == "UnsupportedMeshFrame") &&
            unresolved.Gaps.Any(g => g.Code == "UnsupportedShaderFrame") &&
            unresolved.Gaps.Any(g => g.Code == "UnsupportedTextureFooter"),
            "Unresolved, unknown, malformed and ambiguous evidence must remain explicit.");
        var ambiguousShader = Read(Directory(frames.Concat(new[] { (2133u, 100u, Shader([(2137, 300)])) }).ToArray()), catalog);
        Require(!ambiguousShader.StoredMeshSlotCoverageComplete && ambiguousShader.Primitives.All(p =>
            p.Status == NativeStoredBindingStatus.Ambiguous && p.ShaderCandidates.Length == 2) &&
            ambiguousShader.PrimitiveSlots.IsEmpty, "Ambiguous shader fabricated primitive-slot bindings.");
        var limited = Read(directory, catalog, new(MaximumObservations: 3));
        Require(limited.LimitReached && !limited.StoredMeshSlotCoverageComplete && !limited.CatalogPayloadCoverageComplete &&
            limited.Gaps.Any(g => g.Code == "ObservationLimit"), "Truncated traversal reported complete.");
        var frameLimit = Read(directory, catalog, new(MaximumFrames: 2));
        Require(frameLimit.LimitReached && !frameLimit.StoredMeshSlotCoverageComplete &&
            frameLimit.Gaps.Any(g => g.Code == "DirectoryFrameLimit"), "Frame bound bypassed.");
        var corrupt = directory.RawDirectory.ToArray(); corrupt[20] ^= 1;
        var bad = Read(directory with { RawDirectory = corrupt }, catalog);
        Require(!bad.StoredMeshSlotCoverageComplete && bad.Gaps.Any(g => g.Code == "DirectoryReparseFailed"),
            "Corrupt raw directory accepted.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { Read(directory, catalog, token: cancelled.Token); throw new InvalidOperationException("Cancellation ignored."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS native material census: raw DC_INFO/DC_DATA, MESHDATA41, SHADCUST91 and FILETEXT24; four primitives, 12 slots, 8 resolved uses, orphan and unknown types, exact catalog vs unresolved scope, malformed/ambiguous/limits/cancellation.");
    }

    private static byte[] Mesh(uint[][] groups)
    {
        using var output = new MemoryStream();
        using var w = new BinaryWriter(output);
        w.Write(3u); w.Write("MESHDATA"u8); w.Write(41u);
        w.Write(1u); w.Write(0u); w.Write(3u); w.Write((byte)0); // one vertex buffer
        w.Write(1u); w.Write(3u); // one index buffer
        w.Write((uint)groups.Length);
        foreach (var group in groups)
        {
            w.Write((uint)group.Length); w.Write(0u); w.Write(0u);
            foreach (var material in group)
            {
                w.Write(0u); w.Write((byte)0); w.Write((byte)0);
                foreach (uint value in new uint[] { 0, 0, 3, 0, 0, 3, 3, 0 }) w.Write(value);
                w.Write(2133u); w.Write(material); w.Write(0u); w.Write(0u);
                w.Write(new byte[19 * 4]);
            }
            w.Write((byte)0); w.Write((byte)0); w.Write(new byte[19 * 4]);
        }
        w.Write(0u); w.Write(0u); // reference control, stored word
        for (int i = 0; i < 4; i++) w.Write(0u); // stream strides
        w.Write(0u); // empty stored name is valid
        w.Write(0u); w.Write(0u); w.Write(0u); w.Write((byte)0); w.Write((byte)0); w.Write(0u);
        w.Write("CLUPSKME"u8); w.Write(2u); w.Write((byte)0);
        w.Write("BLSHAPES"u8); w.Write(3u);
        foreach (var _ in groups) w.Write(0u);
        w.Flush(); return output.ToArray();
    }

    private static byte[] Shader((uint Type, uint Id)[] pairs)
    {
        var bytes = new byte[83 + pairs.Length * 13];
        Word(bytes, 0, 3); "COM_CONT"u8.CopyTo(bytes.AsSpan(4)); Word(bytes, 12, 6);
        "LOADCONT"u8.CopyTo(bytes.AsSpan(20)); Word(bytes, 28, 2);
        "SHADCUST"u8.CopyTo(bytes.AsSpan(32)); Word(bytes, 40, 91); Word(bytes, 79, (uint)pairs.Length);
        for (int i = 0; i < pairs.Length; i++)
        {
            int at = 83 + i * 13;
            Word(bytes, at, 0xaabbccdd); Word(bytes, at + 4, pairs[i].Type); Word(bytes, at + 8, pairs[i].Id);
            bytes[at+12] = 0x91;
        }
        return bytes;
    }

    private static byte[] Texture()
    {
        // COM_CONT6 / LOADCONT2 then one exact FILETEXT24 record and FTEXCRAW1.
        var bytes = new byte[32 + 125 + 12];
        Word(bytes, 0, 4); "COM_CONT"u8.CopyTo(bytes.AsSpan(4)); Word(bytes, 12, 6);
        "LOADCONT"u8.CopyTo(bytes.AsSpan(20)); Word(bytes, 28, 2);
        var file = bytes.AsSpan(32);
        "FILETEXT"u8.CopyTo(file); BinaryPrimitives.WriteUInt32LittleEndian(file[8..], 24);
        file[13] = file[15] = 2; file[17] = file[19] = 1; file[24] = 1;
        file[96] = file[98] = 1; file[99] = file[101] = 2; file[103] = file[105] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(file[109..], 16);
        BinaryPrimitives.WriteUInt32LittleEndian(file[113..], 2229);
        BinaryPrimitives.WriteUInt32LittleEndian(file[117..], 123);
        BinaryPrimitives.WriteUInt32LittleEndian(file[121..], 256);
        "FTEXCRAW"u8.CopyTo(file[125..]); BinaryPrimitives.WriteUInt32LittleEndian(file[133..], 1);
        return bytes;
    }

    private static void Word(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
