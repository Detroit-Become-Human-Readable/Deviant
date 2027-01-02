using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Textures;

internal static class DetachedTextureBufferChecks
{
    public static void Run()
    {
        var identity = new ResourceIdentity(new string('a', 64), 19);
        var revision = new SourceRevision(identity.IndexContentId, new string('b', 64));
        foreach (uint type in new uint[] { 2229, 2230 })
        {
            // Three chunks are decoded in ordinal order but stored out of order; gaps and opaque header
            // are nonzero. Only the two physical literal ranges may change.
            var (original, decoded, physical0, physical2) = Buffer(type);
            var untouched = original.ToArray();
            var extent = new SourceExtent("fixture.dat", 901, original.Length, Hash(original));
            TextureDecodedRangeEdit Edit(int offset, byte[] bytes) =>
                new(offset, Hash(decoded.AsSpan(offset, bytes.Length)), bytes);
            DetachedTextureBufferCandidate Run(IReadOnlyList<TextureDecodedRangeEdit> changes,
                byte[]? input = null, SourceExtent? source = null, int? expected = null,
                uint? kind = null, CancellationToken token = default) =>
                DetachedTextureBufferWriter.RewriteLiteralRanges(input ?? original, identity, revision,
                    source ?? extent, kind ?? type, expected ?? decoded.Length, changes, token);

            // The second literal starts after the compressed 128-byte chunk; include untouched
            // compressed bytes inside one edit spanning all three chunks.
            var replacement = decoded.ToArray();
            replacement[1] = 0x88;
            replacement[^2] = 0x51;
            var result = Run([Edit(0, replacement)]);
            var expected = original.ToArray();
            expected[physical0 + 1] = 0x88;
            expected[physical2 + 6] = 0x51;
            Require(result.StoredBytes.Span.SequenceEqual(expected) &&
                result.ChangedLiteralSegments.SequenceEqual(new[] { 0, 2 }) &&
                result.Kind == (type == 2229 ? TextureBufferPatternKind.Raw : TextureBufferPatternKind.RawLod) &&
                result.CandidateSha256 == Hash(expected) && result.DecodedSha256 == Hash(replacement) &&
                original.SequenceEqual(untouched), "Only the intended literal ranges may change.");
            var separate = Run([Edit(decoded.Length - 2, [0x51]), Edit(1, [0x88])]);
            Require(separate.StoredBytes.Span.SequenceEqual(expected), "Edit order changed the result.");
            var noop = Run([Edit(8, decoded[8..136])]);
            Require(noop.StoredBytes.Span.SequenceEqual(original) && noop.ChangedLiteralSegments.Count == 0,
                "Untouched compressed bytes must remain exact.");

            // Explicit compressed mode, different content of identical compressibility.
            byte[] changedCompressed = Enumerable.Repeat((byte)0x43,128).ToArray();
            var desired = decoded.ToArray();
            desired[1] = 0x88; changedCompressed.CopyTo(desired,8); desired[^2] = 0x51;
            var exact = DetachedTextureBufferWriter.RewriteExactRanges(original,identity,revision,extent,type,
                decoded.Length,[Edit(0,desired)]);
            var exactAgain = DetachedTextureBufferWriter.RewriteExactRanges(original,identity,revision,extent,type,
                decoded.Length,[Edit(decoded.Length-2,[0x51]),Edit(8,changedCompressed),Edit(1,[0x88])]);
            int compressedStart=96;
            int compressedLength=BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(56,2));
            var expectedStored=original.ToArray(); expectedStored[physical0+1]=0x88; expectedStored[physical2+6]=0x51;
            Require(exact.StoredBytes.Length==original.Length &&
                exact.ChangedCompressedSegments.SequenceEqual(new[]{1}) && exact.ChangedLiteralSegments.SequenceEqual(new[]{0,2}) &&
                exact.DecodedSha256==Hash(desired) && exact.CandidateSha256==Hash(exact.StoredBytes.Span) &&
                exact.StoredBytes.Span[..compressedStart].SequenceEqual(expectedStored.AsSpan(0,compressedStart)) &&
                exact.StoredBytes.Span[(compressedStart+compressedLength)..].SequenceEqual(expectedStored.AsSpan(compressedStart+compressedLength)) &&
                exact.StoredBytes.Span.SequenceEqual(exactAgain.StoredBytes.Span) && original.SequenceEqual(untouched),
                "Exact compressed route changed opaque bytes, extents or output determinism.");
            var unchangedCompressed = DetachedTextureBufferWriter.RewriteExactRanges(original,identity,revision,extent,type,
                decoded.Length,[Edit(1,[0x88])]);
            Require(unchangedCompressed.ChangedCompressedSegments.Count==0 &&
                unchangedCompressed.StoredBytes.Span.Slice(compressedStart,compressedLength).SequenceEqual(original.AsSpan(compressedStart,compressedLength)),
                "Unchanged compressed bytes were recompressed.");
            var noisy=new byte[128]; new Random(1729).NextBytes(noisy);
            Reject(() => DetachedTextureBufferWriter.RewriteExactRanges(original,identity,revision,extent,type,
                decoded.Length,[Edit(8,noisy)]));            Reject(() => Run([Edit(8, [0x44])]));
            Reject(() => Run([Edit(0, [1, 2]), Edit(1, [3, 4])]));
            Reject(() => Run([new(-1, new string('a', 64), new byte[] { 1 })]));
            Reject(() => Run([new(decoded.Length, new string('a', 64), new byte[] { 1 })]));
            Reject(() => Run([new(0, new string('a', 64), ReadOnlyMemory<byte>.Empty)]));
            Reject(() => Run([Edit(0, [1]) with { OriginalSha256 = new string('c', 64) }]));
            Reject(() => Run([Edit(0, [1])], source: extent with { PayloadSha256 = null }));
            Reject(() => Run([Edit(0, [1])], source: extent with { PayloadSha256 = new string('d', 64) }));
            Reject(() => Run([Edit(0, [1])], expected: decoded.Length + 1));
            Reject(() => Run([Edit(0, [1])], kind: type == 2229 ? 2230u : 2229u));
            Reject(() => Run([]));
            var suffix = original.Concat(new byte[] { 0xee }).ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(suffix.AsSpan(21), (uint)(suffix.Length - 32));
            Reject(() => Run([Edit(0, [1])], suffix, extent with { Length = suffix.Length, PayloadSha256 = Hash(suffix) }));
            var malformed = original.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(malformed.AsSpan(32 + 16 + 8 + 4), 0);
            Reject(() => Run([Edit(0, [1])], malformed, extent with { PayloadSha256 = Hash(malformed) }));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { Run([Edit(0, [1])], token: cancelled.Token); throw new InvalidOperationException("Cancellation ignored."); }
            catch (OperationCanceledException) { }
        }
        // The reader interprets zero stored/decoded words as 65,536 for a literal full chunk.
        // Preserve that encoding and the opaque eight-byte aligned table padding exactly.
        const int fullSize = 65_536, dataStart = 64;
        var full = Enumerable.Repeat((byte)0x3b, dataStart + fullSize).ToArray();
        "QZIP\0ETF_RAW_"u8.CopyTo(full);
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(21), (uint)(full.Length - 32));
        "segs"u8.CopyTo(full.AsSpan(32));
        BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(36), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(38), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(40), fullSize);
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(44), fullSize);
        full.AsSpan(48, 8).Clear();
        byte[] oldTail = full[^3..];
        var fullExtent = new SourceExtent("full.dat", 5, full.Length, Hash(full));
        var fullResult = DetachedTextureBufferWriter.RewriteLiteralRanges(full, identity, revision, fullExtent,
            2229, fullSize, [new(fullSize - 3, Hash(oldTail), new byte[] { 0x77, 0x88, 0x99 })]);
        Require(fullResult.ChangedLiteralSegments.SequenceEqual(new[] { 0 }) &&
            fullResult.StoredBytes.Span[..^3].SequenceEqual(full.AsSpan()[..^3]) &&
            fullResult.StoredBytes.Span[^3..].SequenceEqual(new byte[] { 0x77, 0x88, 0x99 }),
            "Full-chunk zero-word convention or opaque padding changed.");
        var version = full.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(version.AsSpan(36), 2);
        Reject(() => DetachedTextureBufferWriter.RewriteLiteralRanges(version, identity, revision,
            fullExtent with { PayloadSha256 = Hash(version) }, 2229, fullSize,
            [new(fullSize - 3, Hash(oldTail), new byte[] { 0x77, 0x88, 0x99 })]));
        Reject(() => DetachedTextureBufferWriter.RewriteLiteralRanges(full, identity, revision,
            fullExtent, 29, fullSize, [new(fullSize - 3, Hash(oldTail), new byte[] { 0x77, 0x88, 0x99 })]));
        var lastEdit = new TextureDecodedRangeEdit(fullSize - 3, Hash(oldTail), new byte[] { 0x77, 0x88, 0x99 });
        foreach (var name in new[] { "", " ", "../outside", @"..\outside", "/absolute", @"C:\absolute", "folder//alias", "bad\0name" })
            Reject(() => DetachedTextureBufferWriter.RewriteLiteralRanges(full, identity, revision,
                fullExtent with { RelativeSource = name }, 2229, fullSize, [lastEdit]));
        Reject(() => DetachedTextureBufferWriter.RewriteLiteralRanges(full, identity with { Ordinal = -1 },
            revision, fullExtent, 2229, fullSize, [lastEdit]));
        foreach(int position in new[] { 0, 5, 21 })
        {
            var badEnvelope = full.ToArray();
            badEnvelope[position] ^= 0xff;
            Reject(() => DetachedTextureBufferWriter.RewriteLiteralRanges(badEnvelope, identity, revision,
                fullExtent with { PayloadSha256 = Hash(badEnvelope) }, 2229, fullSize, [lastEdit]));
        }
        Console.WriteLine("PASS detached ETF RAW/RAWL literal rewrite, full 64KiB zero-word chunk, opaque wrapper/table/gaps/compressed bytes retained, stale and unsupported edits refused.");
        CheckExactCompressed(identity,revision);
    }

    private static void CheckExactCompressed(ResourceIdentity identity, SourceRevision revision)
    {
        byte[] old=Enumerable.Repeat((byte)0x11,65536).ToArray();
        byte[] next=Enumerable.Repeat((byte)0x22,65536).ToArray();
        byte[] encoded=Compress(old);
        byte[] source=CompressedFixture([encoded],old.Length);
        SourceExtent Pin(byte[] bytes)=>new("compressed.dat",123,bytes.Length,Hash(bytes));
        DetachedTextureBufferCandidate Rewrite(byte[] stored,byte[] previous,byte[] replacement,CancellationToken token=default)=>
            DetachedTextureBufferWriter.RewriteExactRanges(stored,identity,revision,Pin(stored),2229,previous.Length,
                [new(0,Hash(previous),replacement)],token);
        var exact=Rewrite(source,old,next);
        Require(exact.ChangedCompressedSegments.SequenceEqual(new[]{0}) && exact.DecodedSha256==Hash(next) &&
            exact.StoredBytes.Span[..64].SequenceEqual(source.AsSpan(0,64)) &&
            BinaryPrimitives.ReadUInt16LittleEndian(exact.StoredBytes.Span[50..])==0,
            "Compressed 64KiB sentinel or wrapper/table changed.");

        // A valid old stream with explicit intermediate flush markers is deliberately larger
        // than a one-shot zlib stream of the same highly compressible content. No padding.
        byte[] tinyOld=Enumerable.Repeat((byte)0x31,128).ToArray();
        byte[] tinyNew=Enumerable.Repeat((byte)0x32,128).ToArray();
        byte[] flushed;
        using(var output=new MemoryStream())
        {
            using(var zlib=new ZLibStream(output,CompressionLevel.Optimal,true))
                for(int i=0;i<tinyOld.Length;i++){zlib.WriteByte(tinyOld[i]);zlib.Flush();}
            flushed=output.ToArray();
        }
        Require(flushed.Length>256,"Inflated old encoded fixture not sufficiently long.");
        Reject(()=>Rewrite(CompressedFixture([flushed],tinyOld.Length),tinyOld,tinyNew));

        byte[] packed=Compress(tinyOld);
        // Adler trailer repeated after a complete stream: a buffering inflater may decode the
        // correct bytes and validate the final checksum while silently accepting a second tail.
        var trailing=packed.Concat(new byte[]{0xa5,0x91}).Concat(packed[^4..]).ToArray();
        try{Rewrite(CompressedFixture([trailing],tinyOld.Length),tinyOld,tinyNew);
            throw new InvalidOperationException("Opaque zlib tail accepted.");}
        catch(TextureFormatException e){Require(e.Message.Contains("exact zlib stream",StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("complete bounded ETF",StringComparison.OrdinalIgnoreCase),"Opaque tail was not refused by stream validation.");}
        var badTrailer=packed.ToArray(); badTrailer[^1]^=1;
        Reject(()=>Rewrite(CompressedFixture([badTrailer],tinyOld.Length),tinyOld,tinyNew));
        var suffix=CompressedFixture([packed],tinyOld.Length).Concat(new byte[]{0x77}).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(suffix.AsSpan(21),(uint)(suffix.Length-32));
        Reject(()=>Rewrite(suffix,tinyOld,tinyNew));
        var one=CompressedFixture([packed],tinyOld.Length);
        Reject(()=>DetachedTextureBufferWriter.RewriteExactRanges(one,identity,revision,Pin(one),2229,tinyOld.Length,
            [new(0,Hash(tinyOld),tinyNew),new(1,Hash(tinyOld.AsSpan(1,1)),new byte[]{0x42})]));
        Reject(()=>DetachedTextureBufferWriter.RewriteExactRanges(one,identity,revision,Pin(one) with {PayloadSha256=new string('9',64)},
            2229,tinyOld.Length,[new(0,Hash(tinyOld),tinyNew)]));
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        try{Rewrite(one,tinyOld,tinyNew,cancel.Token);throw new InvalidOperationException("Cancellation ignored.");}
        catch(OperationCanceledException){}

        // 513 independently fitting small chunks exceed the cumulative 512 attempts, so no
        // partial candidate may escape even though every individual chunk has an exact fit.
        int count=DetachedTextureBufferWriter.MaximumCompressionAttempts+1;
        byte[] manyOld=Enumerable.Repeat((byte)0x31,count*tinyOld.Length).ToArray();
        byte[] manyNew=Enumerable.Repeat((byte)0x32,manyOld.Length).ToArray();
        var many=CompressedFixture(Enumerable.Repeat(packed,count).ToArray(),tinyOld.Length);
        try{Rewrite(many,manyOld,manyNew);throw new InvalidOperationException("Compression attempt cap ignored.");}
        catch(TextureFormatException e){Require(e.Message.Contains("budget",StringComparison.OrdinalIgnoreCase),"Wrong attempt-limit refusal.");}

        // An independent byte-work cap stops a few more full chunks well below the attempt cap.
        int fullCount=checked((int)(DetachedTextureBufferWriter.MaximumCompressionInputBytes/old.Length)+1);
        var fullOld=Enumerable.Repeat((byte)0x11,fullCount*old.Length).ToArray();
        var fullNew=Enumerable.Repeat((byte)0x22,fullOld.Length).ToArray();
        var large=CompressedFixture(Enumerable.Repeat(encoded,fullCount).ToArray(),old.Length);
        try{Rewrite(large,fullOld,fullNew);throw new InvalidOperationException("Compression byte cap ignored.");}
        catch(TextureFormatException e){Require(e.Message.Contains("budget",StringComparison.OrdinalIgnoreCase),"Wrong byte-work-limit refusal.");}

        Console.WriteLine("PASS detached exact-length zlib: mixed and full-64KiB fixtures, deterministic unchanged spans, longer/shorter no-fit, opaque tail and corrupt trailer refused, stale/overlap/cancel, cumulative attempt and decoded-byte caps.");
    }

    // A closed synthetic fixture. No path, sidecar, replacement or game bytes from the caller.
    // Match numeric IDs deliberately so a lookup by ID without type would select the wrong row.
    internal static async Task CheckArchiveRoundTripAsync()
    {
        const TextureBufferPatternProfile profile = TextureBufferPatternProfile.ObservedEtfSeGsCandidateV1;
        var reader = new ArchiveReader();
        var inspector = new TextureBufferPatternInspector();
        var root = Directory.CreateTempSubdirectory("Deviant-synthetic-etf-");
        var files = new List<string>();
        var folders = new List<DirectoryInfo>();
        try
        {
            async Task<ArchiveSnapshot> OpenCopy(string name, byte[] idx, byte[] dat, byte[] d12)
            {
                var dir = root.CreateSubdirectory(name);
                folders.Add(dir);
                void Create(string file, byte[] data)
                {
                    var path = Path.Combine(dir.FullName, file);
                    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    files.Add(path);
                    output.Write(data);
                }
                Create("fixture.idx", idx);
                Create("fixture.dat", dat);
                Create("fixture.d12", d12);
                return await reader.OpenAsync(Path.Combine(dir.FullName, "fixture.idx"));
            }

            var buffers = new[] { Buffer(2229), Buffer(2230) };
            var volumes = buffers.Select(b => new byte[] { 0xa1, 0xa2, 0xa3 }.Concat(b.Stored)
                .Concat(new byte[] { 0xd1, 0xd2 }).ToArray()).ToArray();
            var index = Enumerable.Repeat((byte)0x69, 105 + 2 * 28).ToArray();
            "QUANTICDREAMTABINDEX"u8.CopyTo(index);
            void Word(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset), value);
            Word(index, 20, 18);
            Word(index, 101, 2);
            for (int i = 0; i < 2; i++)
            {
                uint size = (uint)buffers[i].Stored.Length;
                uint[] fields = [(uint)(2229 + i), 0, 77, 3, size, i == 0 ? 0u : size, i == 0 ? 0u : 12u];
                for (int j = 0; j < fields.Length; j++) Word(index, 105 + i * 28 + j * 4, fields[j]);
            }
            var original = await OpenCopy("source", index, volumes[0], volumes[1]);
            var receipt = await ArchiveVerifier.VerifyContentAsync(original);
            var inputs = new Dictionary<uint, ReadOnlyMemory<byte>> { [0] = volumes[0], [12] = volumes[1] };
            for (int i = 0; i < 2; i++)
            {
                var row = original.Records[i];
                var (stored, decoded, literal, _) = buffers[i];
                string storedHash = Hash(stored);
                var source = (await inspector.ReadAsync(original, row, profile)).Value
                    ?? throw new InvalidOperationException("Synthetic source unreadable.");
                Require(source.StoredExtent == new SourceExtent(row.VolumeName, 3, stored.Length, storedHash) &&
                    source.Segments.DecodedPrefix.SequenceEqual(decoded), "Unexpected ETF source.");

                // Relocation verifies the full input file inventory and rejects overlapping ranges.
                // Only the new append slot may be replaced. Never reuse its original digest afterwards.
                var moved = ArchiveRelocator.Relocate(original, receipt, index, inputs, i, storedHash, 16);
                int offset = checked((volumes[i].Length + 15) & ~15);
                var expectedIndex = index.ToArray();
                Word(expectedIndex, 105 + 28 * i + 12, (uint)offset);
                Require(moved.IndexBytes.SequenceEqual(expectedIndex) && moved.RelocatedRow == (row with { Offset = offset }) &&
                    moved.RelocatedVolumeBytes.AsSpan(offset).SequenceEqual(stored), "Wrong relocation.");

                var desired = decoded.ToArray();
                desired[1] ^= 0x7f;
                if (i == 1) desired.AsSpan(8, 128).Fill(0x43);
                var id = new ResourceIdentity(original.IndexContentId, row.Ordinal);
                var revision = new SourceRevision(original.IndexContentId, original.PhysicalSourceStamp);
                TextureDecodedRangeEdit edit = new(0, Hash(decoded), desired);
                var candidate = i == 0
                    ? DetachedTextureBufferWriter.RewriteLiteralRanges(stored, id, revision, source.StoredExtent, row.Type, decoded.Length, [edit])
                    : DetachedTextureBufferWriter.RewriteExactRanges(stored, id, revision, source.StoredExtent, row.Type, decoded.Length, [edit]);
                Require(candidate.OriginalExtent == source.StoredExtent && candidate.Kind == source.Kind &&
                    candidate.StoredBytes.Length == row.StoredSize && candidate.CandidateSha256 != storedHash &&
                    candidate.DecodedSha256 == Hash(desired) && candidate.StoredBytes.Span[literal + 1] == desired[1] &&
                    candidate.ChangedLiteralSegments.SequenceEqual(new[] { 0 }) &&
                    candidate.ChangedCompressedSegments.SequenceEqual(i == 1 ? new[] { 1 } : Array.Empty<int>()),
                    "Unexpected changed segments.");

                var changed = moved.RelocatedVolumeBytes.ToArray();
                candidate.StoredBytes.Span.CopyTo(changed.AsSpan(offset));
                Require(changed.AsSpan(0, volumes[i].Length).SequenceEqual(volumes[i]) &&
                    changed.AsSpan(volumes[i].Length, offset - volumes[i].Length).IndexOfAnyExcept((byte)0) < 0 &&
                    Hash(changed.AsSpan(offset)) == candidate.CandidateSha256, "Altered prefix, padding or stored candidate.");
                var result = await OpenCopy("edit" + i, moved.IndexBytes, i == 0 ? changed : volumes[0], i == 1 ? changed : volumes[1]);
                var verified = await ArchiveVerifier.VerifyContentAsync(result);
                Require(verified.IndexContentId != receipt.IndexContentId && verified.ArchiveContentId != receipt.ArchiveContentId &&
                    result.Records[i] == moved.RelocatedRow && result.Records[1-i] == original.Records[1-i] &&
                    verified.Files.Single(f => f.Package == row.Package).Sha256 == Hash(changed) &&
                    verified.Files.Single(f => f.Package == original.Records[1-i].Package).Sha256 == Hash(volumes[1-i]),
                    "Archive receipt did not isolate the edit.");
                Require((await inspector.ReadAsync(result, row, profile)).Value == null, "Old row accepted at new index.");
                var reopened = (await inspector.ReadAsync(result, result.Records[i], profile)).Value
                    ?? throw new InvalidOperationException("Edited ETF unreadable.");
                Require(reopened.StoredExtent == new SourceExtent(row.VolumeName, offset, stored.Length, candidate.CandidateSha256) &&
                    reopened.Segments.DecodedPrefix.SequenceEqual(desired) && reopened.Segments.RawSuffix.Length == 0,
                    "Reopened ETF differs from intended decoded edit.");

                // Undo keeps the verified prefix. Recompressing the old decoded bytes could change their encoding.
                var rows = result.Records.ToArray();
                rows[i] = rows[i] with { Offset = row.Offset };
                var restoredIndex = new byte[index.Length];
                IndexLayout.WriteIndex(restoredIndex, result with { Records = rows });
                var written = await File.ReadAllBytesAsync(Path.Combine(result.SourceRoot, row.VolumeName));
                Require(Hash(written) == verified.Files.Single(f => f.Package == row.Package).Sha256, "Stale undo source.");
                var restored = written[..volumes[i].Length];
                Require(restoredIndex.SequenceEqual(index) && restored.SequenceEqual(volumes[i]), "Undo bytes differ.");
                var undo = await OpenCopy("undo" + i, restoredIndex, i == 0 ? restored : volumes[0], i == 1 ? restored : volumes[1]);
                Require((await ArchiveVerifier.VerifyContentAsync(undo)).ArchiveContentId == receipt.ArchiveContentId &&
                    (await ArchiveVerifier.VerifyContentAsync(original)).ArchiveContentId == receipt.ArchiveContentId,
                    "Undo or untouched source differs.");
                Console.WriteLine($"PASS synthetic v18 + {candidate.Kind}: exact edited append, stale row refusal and byte-identical undo.");
            }
        }
        finally
        {
            foreach (var file in files) File.Delete(file);
            foreach (var dir in folders) dir.Delete();
            root.Delete();
        }
    }

    private static byte[] Compress(byte[] decoded)
    {
        using var output=new MemoryStream();
        using(var zlib=new ZLibStream(output,CompressionLevel.Optimal,true))zlib.Write(decoded);
        return output.ToArray();
    }

    private static byte[] CompressedFixture(byte[][] chunks,int decodedLength)
    {
        int start=32+((16+8*chunks.Length+15)&~15), span=0;
        var offsets=new int[chunks.Length];
        for(int i=0;i<chunks.Length;i++){offsets[i]=(span+1)&~1;span=offsets[i]+chunks[i].Length;}
        var bytes=Enumerable.Repeat((byte)0xa5,start+span).ToArray();
        "QZIP\0ETF_RAW_"u8.CopyTo(bytes); "segs"u8.CopyTo(bytes.AsSpan(32));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(21),(uint)(bytes.Length-32));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(36),1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(38),checked((ushort)chunks.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40),checked((uint)(decodedLength*chunks.Length)));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44),(uint)span);
        for(int i=0;i<chunks.Length;i++)
        {
            int at=48+8*i;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at),checked((ushort)chunks[i].Length));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at+2),decodedLength==65536?(ushort)0:checked((ushort)decodedLength));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at+4),(uint)(offsets[i]|1));
            chunks[i].CopyTo(bytes.AsSpan(start+offsets[i]));
        }
        return bytes;
    }
    private static (byte[] Stored, byte[] Decoded, int Literal0, int Literal2) Buffer(uint type)
    {
        byte[] a = [0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19];
        byte[] b = Enumerable.Repeat((byte)0x42, 128).ToArray();
        byte[] c = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28];
        byte[] compressed;
        using (var stream = new MemoryStream())
        {
            using (var zlib = new ZLibStream(stream, CompressionLevel.Optimal, true)) zlib.Write(b);
            compressed = stream.ToArray();
        }
        const int dataStart = 32 + 48;
        // Ordinal two is physically first, ordinal one lies between two literal extents.
        int offset2 = 0, offset1 = 16, offset0 = (offset1 + compressed.Length + 7) & ~1;
        int span = offset0 + a.Length;
        var bytes = Enumerable.Repeat((byte)0xa5, dataStart + span).ToArray();
        "QZIP\0"u8.CopyTo(bytes);
        (type == 2229 ? "ETF_RAW_"u8 : "ETF_RAWL"u8).CopyTo(bytes.AsSpan(5));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(21), (uint)(bytes.Length - 32));
        "segs"u8.CopyTo(bytes.AsSpan(32));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(36), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(38), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), (uint)(a.Length + b.Length + c.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44), (uint)span);
        Row(0, a.Length, a.Length, offset0);
        Row(1, compressed.Length, b.Length, offset1 | 1);
        Row(2, c.Length, c.Length, offset2);
        a.CopyTo(bytes.AsSpan(dataStart + offset0));
        compressed.CopyTo(bytes.AsSpan(dataStart + offset1));
        c.CopyTo(bytes.AsSpan(dataStart + offset2));
        return (bytes, a.Concat(b).Concat(c).ToArray(), dataStart + offset0, dataStart + offset2);

        void Row(int index, int stored, int decoded, int tag)
        {
            int pos = 32 + 16 + index * 8;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(pos), (ushort)stored);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(pos+2), (ushort)decoded);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(pos+4), (uint)tag);
        }
    }
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (TextureFormatException) { return; }
        throw new InvalidOperationException("An unqualified detached edit was accepted.");
    }
}
