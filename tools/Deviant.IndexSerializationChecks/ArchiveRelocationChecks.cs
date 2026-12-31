using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Core;

internal static class ArchiveRelocationChecks
{
    internal static async Task RunAsync()
    {
        static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
        static void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException(label);
            Console.WriteLine("PASS relocation: " + label);
        }
        var root = Directory.CreateTempSubdirectory("Deviant-detached-relocation-");
        try
        {
            var sourceDir = root.CreateSubdirectory("source");
            var targetDir = root.CreateSubdirectory("detached");
            byte[] index = new byte[105 + 3 * 28];
            "QUANTICDREAMTABINDEX"u8.CopyTo(index);
            Put(20, 18); Put(24, 0x9f12a3b4); Put(101, 3);
            for (int i = 28; i < 101; i++) index[i] = unchecked((byte)(i * 71));
            uint[][] words = [[2229, 0, 11, 3, 5, 5, 0], [29, 0xa5a5a5a5, 22, 0, 2, 0x12345678, 12], [2230, 0xabcdef12, 33, 9, 4, 0, 0]];
            for (int r = 0; r < words.Length; r++) for (int w = 0; w < 7; w++) Put(105 + r * 28 + w * 4, words[r][w]);
            void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(offset), value);
            byte[] dat = Enumerable.Range(0, 13).Select(x => (byte)(x * 17 + 5)).ToArray();
            byte[] d12 = [0xf7, 0x2a, 0xa3];
            var originalPath = Path.Combine(sourceDir.FullName, "fixture.idx");
            await File.WriteAllBytesAsync(originalPath, index);
            await File.WriteAllBytesAsync(Path.Combine(sourceDir.FullName, "fixture.dat"), dat);
            await File.WriteAllBytesAsync(Path.Combine(sourceDir.FullName, "fixture.d12"), d12);
            var reader = new ArchiveReader();
            var snapshot = await reader.OpenAsync(originalPath);
            var receipt = await ArchiveVerifier.VerifyContentAsync(snapshot);
            var volumes = new Dictionary<uint, ReadOnlyMemory<byte>> { [0] = dat, [12] = d12 };
            string expected = Hash(dat.AsSpan(3, 5));
            var result = ArchiveRelocator.Relocate(snapshot, receipt, index, volumes, 0, expected, 16);
            Check(result.OriginalRow == snapshot.Records[0] && result.RelocatedRow == result.OriginalRow with { Offset = 16 }, "only selected offset changes");
            Check(result.RelocatedVolumeBytes.AsSpan(0, dat.Length).SequenceEqual(dat) && result.RelocatedVolumeBytes.AsSpan(13,3).SequenceEqual(new byte[3]), "old volume prefix unchanged, three-byte alignment gap zero-filled");
            Check(result.RelocatedVolumeBytes.AsSpan(16).SequenceEqual(dat.AsSpan(3,5)) && result.StoredPayloadSha256 == expected, "appended stored bytes preserve exact digest");
            var expectedIndex = (byte[])index.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(expectedIndex.AsSpan(105 + 12), 16);
            Check(result.IndexBytes.SequenceEqual(expectedIndex), "header and every other byte remain exact");
            var detachedPath = Path.Combine(targetDir.FullName, "fixture.idx");
            await File.WriteAllBytesAsync(detachedPath, result.IndexBytes);
            await File.WriteAllBytesAsync(Path.Combine(targetDir.FullName, "fixture.dat"), result.RelocatedVolumeBytes);
            await File.WriteAllBytesAsync(Path.Combine(targetDir.FullName, "fixture.d12"), d12);
            var detached = await reader.OpenAsync(detachedPath);
            var detachedReceipt = await ArchiveVerifier.VerifyContentAsync(detached);
            Check(detached.Records.All(r => r.Validity == ResourceValidity.Valid) && detached.Records[0] == result.RelocatedRow && detached.Records.Skip(1).SequenceEqual(snapshot.Records.Skip(1)), "real ArchiveReader reopens detached volumes and unchanged rows");
            using (var handle = SourceIdentity.OpenPinned(Path.Combine(targetDir.FullName, "fixture.dat")))
            {
                var read = new byte[5];
                await ArchiveReader.ReadExactlyAsync(handle, read, detached.Records[0].Offset, default);
                Check(Hash(read) == expected && detachedReceipt.IndexContentId != receipt.IndexContentId, "reopened resource reads original payload at relocated extent; new index identity");
            }
            Check((await File.ReadAllBytesAsync(originalPath)).SequenceEqual(index) &&
                (await File.ReadAllBytesAsync(Path.Combine(sourceDir.FullName, "fixture.dat"))).SequenceEqual(dat) &&
                (await File.ReadAllBytesAsync(Path.Combine(sourceDir.FullName, "fixture.d12"))).SequenceEqual(d12), "source fixture files unchanged");

            void Reject(string code, Action action)
            {
                try { action(); }
                catch (ArchiveException e) when (e.Code == code) { Check(true, code); return; }
                throw new InvalidOperationException("Expected " + code);
            }
            Reject("InvalidAlignment", () => ArchiveRelocator.Relocate(snapshot, receipt, index, volumes, 0, expected, 3));
            Reject("InvalidAlignment", () => ArchiveRelocator.Relocate(snapshot, receipt, index, volumes, 0, expected, 8192));
            Reject("InvalidRecordOrdinal", () => ArchiveRelocator.Relocate(snapshot, receipt, index, volumes, 3, expected));
            Reject("StaleRelocationPayload", () => ArchiveRelocator.Relocate(snapshot, receipt, index, volumes, 0, Hash(d12)));
            Reject("UnsupportedRelocationFlags", () => ArchiveRelocator.Relocate(snapshot, receipt, index, volumes, 1, Hash(d12.AsSpan(0,2))));
            var tamperedIndex = (byte[])index.Clone(); tamperedIndex[29] ^= 1;
            Reject("StaleRelocationSource", () => ArchiveRelocator.Relocate(snapshot, receipt, tamperedIndex, volumes, 0, expected));
            var otherData = (byte[])dat.Clone(); otherData[0] ^= 1;
            Reject("StaleRelocationSource", () => ArchiveRelocator.Relocate(snapshot, receipt, index, new Dictionary<uint, ReadOnlyMemory<byte>> { [0] = otherData, [12] = d12 }, 0, expected));
            Reject("StaleRelocationSource", () => ArchiveRelocator.Relocate(snapshot, receipt, index, new Dictionary<uint, ReadOnlyMemory<byte>> { [0] = dat }, 0, expected));
            Reject("StaleRelocationSource", () => ArchiveRelocator.Relocate(snapshot, receipt, index, new Dictionary<uint, ReadOnlyMemory<byte>> { [0] = dat, [12] = d12, [13] = new byte[1] }, 0, expected));
            Reject("RelocationBudgetExceeded", () => ArchiveRelocator.Relocate(snapshot, receipt, index,
                new Dictionary<uint, ReadOnlyMemory<byte>> { [0] = new byte[ArchiveRelocator.MaximumSourceBytes], [12] = d12 }, 0, expected));
            // Detached snapshot variants get exact synthetic receipts so each substantive safety gate is tested.
            (ArchiveSnapshot Snapshot, byte[] Index, ArchiveContentVerification Receipt) Variant(params ResourceRecord[] rows)
            {
                var variant = snapshot with { Records = rows, DeclaredCount = (uint)rows.Length };
                var bytes = new byte[105 + rows.Length * 28]; IndexLayout.WriteIndex(bytes, variant);
                variant = variant with { IndexContentId = Hash(bytes), IndexStamp = variant.IndexStamp with { Length = bytes.Length } };
                var files = receipt.Files.Select(f => f.Role == "index" ? f with { Sha256 = variant.IndexContentId, Length = bytes.Length } : f).ToArray();
                return (variant, bytes, new(variant.IndexContentId, SourceIdentity.ContentId(files), files, receipt.VerifiedAt));
            }
            void RejectVariant(string code, ResourceRecord[] rows)
            {
                var v = Variant(rows);
                Reject(code, () => ArchiveRelocator.Relocate(v.Snapshot, v.Receipt, v.Index, volumes, 0, expected));
            }
            var a = snapshot.Records[0]; var b = snapshot.Records[1]; var c = snapshot.Records[2];
            RejectVariant("OverlappingRelocationExtents", [a, b, c with { Offset = 6 }]);
            RejectVariant("OverlappingRelocationExtents", [a, b, c with { Offset = a.Offset, StoredSize = a.StoredSize }]);
            RejectVariant("InvalidRelocationExtent", [a, b, c with { Offset = 12 }]);
            RejectVariant("InvalidRelocationExtent", [a, b, c with { Validity = ResourceValidity.MissingVolume }]);
            RejectVariant("InvalidRelocationExtent", [a with { StoredSize = 0, AlternativeSize = 0 }, b, c]);
            RejectVariant("UnsupportedRelocationFlags", [a with { AlternativeSize = 7 }, b, c]);
            RejectVariant("AmbiguousRelocationResource", [a, b with { Type = a.Type, Id = a.Id }, c]);
            var zeroAlternate = Variant(a with { AlternativeSize = 0 }, b, c);
            var zeroAlternateResult = ArchiveRelocator.Relocate(zeroAlternate.Snapshot, zeroAlternate.Receipt,
                zeroAlternate.Index, volumes, 0, expected);
            Check(zeroAlternateResult.RelocatedRow.AlternativeSize == 0 && zeroAlternateResult.RelocatedRow.Offset == dat.Length &&
                zeroAlternateResult.RelocatedVolumeBytes.AsSpan(dat.Length).SequenceEqual(dat.AsSpan(3,5)), "zero alternate size preserved, no padding at alignment one");
            var secondary = Variant(a, b with { Flags = 0, AlternativeSize = 0 }, c);
            var secondaryResult = ArchiveRelocator.Relocate(secondary.Snapshot, secondary.Receipt, secondary.Index, volumes, 1,
                Hash(d12.AsSpan(0,2)), 4);
            Check(secondaryResult.RelocatedRow.Package == 12 && secondaryResult.RelocatedRow.Offset == 4 &&
                secondaryResult.RelocatedVolumeBytes.SequenceEqual(new byte[] { 0xf7, 0x2a, 0xa3, 0, 0xf7, 0x2a }), "secondary volume relocated without changing package");
            Reject("StaleRelocationSource", () => ArchiveRelocator.Relocate(snapshot, receipt with { ArchiveContentId = Hash(d12) }, index, volumes, 0, expected));
            // Re-verify actual sidecar presence; keep the original volume files unchanged.
            var sidecar = Path.Combine(sourceDir.FullName, "fixture.dep");
            await File.WriteAllBytesAsync(sidecar, new byte[] { 1, 2, 3 });
            var hasSidecar = await ArchiveVerifier.VerifyContentAsync(snapshot);
            Reject("UnsupportedRelocationSidecar", () => ArchiveRelocator.Relocate(snapshot, hasSidecar, index, volumes, 0, expected));
            File.Delete(sidecar);
            var noAbsenceProof = receipt.Files.Where(f => f.RelativeName != "fixture.dep").Append(new("unknown", null, "fixture.other", 0, "")).ToArray();
            Reject("UnsupportedRelocationSidecar", () => ArchiveRelocator.Relocate(snapshot, receipt with { Files = noAbsenceProof, ArchiveContentId = SourceIdentity.ContentId(noAbsenceProof) }, index, volumes, 0, expected));
            using var stop = new CancellationTokenSource(); stop.Cancel();
            try { _ = ArchiveRelocator.Relocate(snapshot, receipt, index, volumes, 0, expected, token: stop.Token); throw new InvalidOperationException("Cancellation expected"); }
            catch (OperationCanceledException) { Check(true, "cancellation before work"); }
            var finalIndex = await File.ReadAllBytesAsync(originalPath);
            var finalVolume = await File.ReadAllBytesAsync(Path.Combine(sourceDir.FullName, "fixture.dat"));
            Check(index.SequenceEqual(finalIndex) && dat.SequenceEqual(finalVolume), "rejections leave input buffers and source files unchanged");
        }
        finally
        {
            // Only known paths in the new test-owned directory are removed.
            foreach (var name in new[] { "source", "detached" })
            {
                string folder = Path.Combine(root.FullName, name);
                if (!Directory.Exists(folder)) continue;
                foreach (var file in new[] { "fixture.idx", "fixture.dat", "fixture.d12", "fixture.dep" })
                { string path = Path.Combine(folder, file); if (File.Exists(path)) File.Delete(path); }
                Directory.Delete(folder);
            }
            root.Delete();
        }
    }
}
