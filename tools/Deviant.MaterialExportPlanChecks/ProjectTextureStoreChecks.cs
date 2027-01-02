using System.Buffers.Binary;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Textures;
using Store = Deviant.Browser.ProjectTextureStore;

internal static class ProjectTextureStoreChecks
{
    private static void Need(bool ok, string label)
    {
        if (!ok) throw new InvalidDataException(label);
    }
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Missing refusal: " + typeof(T).Name);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Fingerprint(ProjectTextureCheckpoint checkpoint) => Hash(JsonSerializer.SerializeToUtf8Bytes(checkpoint));

    // A new process receives only a synthetic folder and a checkpoint fingerprint.
    internal static void Reopen(string path, string expected)
    {
        string parent = Directory.GetParent(path)!.FullName;
        Need(Path.GetFileName(parent).StartsWith("Deviant-private-", StringComparison.Ordinal) &&
            Directory.GetParent(parent)!.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
            Path.GetFileName(path) == "project" && expected.Length == 64, "Unexpected fixture directory.");
        var budget = new AssetMemoryBudget(64L << 20);
        var checkpoint = Store.Open(path, budget);
        Need(Fingerprint(checkpoint) == expected && Hash(Store.Read(path, checkpoint, budget)) == checkpoint.Texture.Stored.PayloadSha256 &&
            budget.UsedBytes == 0, "Fresh process replay failed.");
    }

    private static void Restart(string path, ProjectTextureCheckpoint checkpoint)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(ProjectTextureStoreChecks).Assembly.Location);
        info.ArgumentList.Add("--reopen-private-fixture");
        info.ArgumentList.Add(path);
        info.ArgumentList.Add(Fingerprint(checkpoint));
        using var child = Process.Start(info)!;
        if (!child.WaitForExit(20000))
        {
            child.Kill();
            throw new TimeoutException("Fixture restart timed out.");
        }
        Need(child.ExitCode == 0, "Fresh process refused a valid private project.");
    }

    internal static void Run(MaterialSlotReceipt owner, NativeTextureSource source, byte[] dds, byte[] bgra)
    {
        var root = Directory.CreateTempSubdirectory("Deviant-private-");
        string path = Path.Combine(root.FullName, "project");
        string history = Path.Combine(path, "edits");
        var budget = new AssetMemoryBudget(64L << 20);
        try
        {
            var initial = Store.Create(path, Guid.NewGuid(), [owner], source, budget);
            var original = source.Payloads.Single().OriginalBytes.ToArray();
            var desired = original.ToArray();
            bgra.CopyTo(desired.AsSpan(64));
            Need(Store.Read(path, initial, budget).SequenceEqual(original), "Initial copy changed.");
            Reject<IOException>(() => Store.Create(path, Guid.NewGuid(), [owner], source, budget));
            Reject<ArgumentException>(() => Store.Open("relative", budget));
            Reject<ArgumentException>(() => Store.Open(Path.Combine(path, "..", "project"), budget));
            Reject<InvalidOperationException>(() => Store.Undo(path, initial, budget));
            Reject<OperationCanceledException>(() => Store.Apply(path, initial, dds, budget, new(true)));
            Reject<ArchiveException>(() => Store.Apply(path, initial, dds, new AssetMemoryBudget(1)));
            Reject<TextureFormatException>(() => Store.Apply(path, initial, new byte[148], budget));
            var descriptor = Directory.GetFiles(path, "origin-*.json").Single();
            using (File.Open(descriptor, FileMode.Open, FileAccess.Read, FileShare.None))
                Reject<IOException>(() => Store.Apply(path, initial, dds, budget));
            Need(Store.Open(path, budget) == initial && budget.UsedBytes == 0, "Failed save was published.");

            using var originalOverlay = new MemoryStream();
            Reject<InvalidOperationException>(() => Store.ExportOverlay(path, initial, originalOverlay, budget));
            Need(originalOverlay.Length == 0, "Original without replacement exported.");
            var edited = Store.Apply(path, initial, dds, budget);
            Need(edited.Texture.Revision == 1 && edited.Texture.ReplacementSha256 == Hash(dds) &&
                edited.Texture.Mip.DecodedSha256 == Hash(bgra) && Store.Read(path, edited, budget).SequenceEqual(desired),
                "Reopened edit changed pixels or padding.");
            Restart(path, edited);
            // The portable overlay carries only a replacement DDS and explicit origin evidence.
            using var overlay = new MemoryStream();
            Store.ExportOverlay(path, edited, overlay, budget);
            overlay.Position = 0;
            var portable = TextureOverlayPackage.Read(overlay, budget);
            Need(portable.Receipt.Owner == owner &&
                portable.Receipt.OriginalEtfSha256 == initial.Texture.Stored.PayloadSha256 &&
                portable.Receipt.EditedEtfSha256 == edited.Texture.Stored.PayloadSha256 &&
                portable.Receipt.OriginalMipSha256 == initial.Texture.Mip.DecodedSha256 &&
                portable.Receipt.EditedMipSha256 == edited.Texture.Mip.DecodedSha256 &&
                portable.ReplacementDds.Span.SequenceEqual(dds), "Portable texture evidence or replacement changed.");
            // Recompute the unkeyed envelope checksum to exercise semantic checks,
            // not merely the transport checksum. Additive metadata must survive.
            byte[] ModifyManifest(Action<JsonObject> mutate)
            {
                var json = JsonNode.Parse(portable.Manifest.Span)!.AsObject();
                mutate(json);
                byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(json);
                byte[] bytes = new byte[44 + manifest.Length + dds.Length];
                "DTXOVL01"u8.CopyTo(bytes);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), manifest.Length);
                SHA256.HashData(manifest).CopyTo(bytes, 12);
                manifest.CopyTo(bytes, 44);
                dds.CopyTo(bytes, 44 + manifest.Length);
                return bytes;
            }
            var additive = ModifyManifest(json => json["futureNote"] = "preserve me");
            var forward = TextureOverlayPackage.Read(new MemoryStream(additive), budget);
            Need(JsonNode.Parse(forward.Manifest.Span)!["futureNote"]!.GetValue<string>() == "preserve me" &&
                forward.Receipt == portable.Receipt, "Additive field was lost.");
            Reject<InvalidDataException>(() => TextureOverlayPackage.Read(
                new MemoryStream(ModifyManifest(json => json.Remove("Owner"))), budget));
            Reject<InvalidDataException>(() => TextureOverlayPackage.Read(
                new MemoryStream(ModifyManifest(json => json["EditedMipSha256"] = new string('0', 64))), budget));
            Reject<InvalidDataException>(() => TextureOverlayPackage.Read(
                new MemoryStream(ModifyManifest(json => json["Width"] = 0)), budget));
            // A package's own self-consistency is not proof of its original source.
            var replay = TextureOverlayPreflight.ReplayDetached(portable, owner, source, budget);
            Need(replay.Owner == owner && replay.OriginalEtfSha256 == initial.Texture.Stored.PayloadSha256 &&
                replay.EditedEtfSha256 == edited.Texture.Stored.PayloadSha256 &&
                replay.EditedMipSha256 == edited.Texture.Mip.DecodedSha256 &&
                replay.FreshSelectedBindingVerified == false && replay.NativeWrite == "Unsupported", "Exact detached replay failed.");
            Need(TextureOverlayPreflight.ReplayDetached(forward, owner, source, budget) == replay,
                "Harmless additive overlay metadata prevented exact replay.");
            foreach (var field in new[] { "CatalogSha256", "FileTextSha256", "OriginalEtfSha256",
                "OriginalMipSha256", "EditedEtfSha256" })
            {
                var forged = TextureOverlayPackage.Read(new MemoryStream(ModifyManifest(json => json[field] = new string('f', 64))), budget);
                Reject<InvalidDataException>(() => TextureOverlayPreflight.ReplayDetached(forged, owner, source, budget));
            }
            var wrongPayload = TextureOverlayPackage.Read(new MemoryStream(ModifyManifest(json => json["PayloadId"] = portable.Receipt.PayloadId + 1)), budget);
            Reject<InvalidDataException>(() => TextureOverlayPreflight.ReplayDetached(wrongPayload, owner, source, budget));
            Reject<InvalidDataException>(() => TextureOverlayPreflight.ReplayDetached(portable,
                owner with { EvidenceSha256 = new string('f',64) }, source,budget));
            Reject<InvalidDataException>(() => TextureOverlayPreflight.ReplayDetached(portable, owner,
                source with { Revision = source.Revision with { PhysicalSourceStamp = new string('f',64) } }, budget));
            var changedPayload = source.Payloads.Single();
            byte[] changedStored = changedPayload.OriginalBytes.ToArray(); changedStored[^1] ^= 1;
            Reject<InvalidDataException>(() => TextureOverlayPreflight.ReplayDetached(portable, owner,
                source with { Payloads = [changedPayload with { OriginalBytes = changedStored }] }, budget));
            Reject<OperationCanceledException>(() => TextureOverlayPreflight.ReplayDetached(portable, owner, source, budget, new(true)));
            Reject<ArchiveException>(() => TextureOverlayPreflight.ReplayDetached(portable, owner, source, new AssetMemoryBudget(1)));
            Need(budget.UsedBytes == 0 && source.Payloads.Single().OriginalBytes.Span.SequenceEqual(original),
                "Replay changed original native bytes or leaked a reservation.");
            Console.WriteLine("PASS detached overlay exact source/replay proof, stale owner, payload/metadata/ETF/mip digest refusal, additive metadata, cancellation and budget.");
            var corruptedOverlay = overlay.ToArray();
            corruptedOverlay[^1] ^= 1;
            Reject<InvalidDataException>(() => TextureOverlayPackage.Read(new MemoryStream(corruptedOverlay), budget));
            using var refusedOverlay = new MemoryStream();
            Reject<IOException>(() => Store.ExportOverlay(path, initial, refusedOverlay, budget));
            Reject<IOException>(() => Store.ExportOverlay(path, edited with { JournalSha256 = new string('0', 64) }, refusedOverlay, budget));
            Reject<OperationCanceledException>(() => Store.ExportOverlay(path, edited, refusedOverlay, budget, new(true)));
            Need(refusedOverlay.Length == 0 && Store.Open(path, budget) == edited &&
                budget.UsedBytes == 0, "Portable export changed the project or wrote after refusal.");
            // Export is a read of the exact reviewed checkpoint, not a color-converted display bitmap.
            using var png = new MemoryStream();
            Store.ExportPng(path, edited, png, budget);
            var exported = ProjectPngTexture.ToDds(png.ToArray(), edited.Texture.IsSrgb);
            Need(exported.AsSpan(148).SequenceEqual(dds.AsSpan(148)),
                "PNG export lost straight-alpha RGB or changed color-space bytes.");
            using var originalPng = new MemoryStream();
            Store.ExportPng(path, edited, originalPng, budget, original: true);
            var exportedOriginal = ProjectPngTexture.ToDds(originalPng.ToArray(), edited.Texture.IsSrgb);
            var originalRgba = original.AsSpan(64, bgra.Length).ToArray();
            for (int i = 0; i < originalRgba.Length; i += 4)
                (originalRgba[i], originalRgba[i + 2]) = (originalRgba[i + 2], originalRgba[i]);
            Need(exportedOriginal.AsSpan(148).SequenceEqual(originalRgba),
                "Original PNG export did not retain the original texture.");
            using var refused = new MemoryStream();
            Reject<IOException>(() => Store.ExportPng(path, initial, refused, budget));
            Reject<OperationCanceledException>(() => Store.ExportPng(path, edited, refused, budget, token: new(true)));
            Need(refused.Length == 0 && Store.Open(path, budget) == edited && budget.UsedBytes == 0,
                "Refused or successful export mutated the project or leaked budget.");
            Reject<IOException>(() => Store.Apply(path, initial, dds, budget));
            Reject<IOException>(() => Store.Read(path, initial, budget));
            Reject<IOException>(() => Store.Undo(path, edited with { JournalSha256 = new string('0', 64) }, budget));
            Reject<OperationCanceledException>(() => Store.Undo(path, edited, budget, new(true)));

            // Reproduce both sides of journal publication using the writer's exact bytes:
            // a durable asset and unpublished journal, then an atomic same-directory rename.
            var revision = Directory.GetFiles(history, "revision-0001-*").Single();
            string pending = Path.Combine(history, $"pending-{Guid.NewGuid():N}.tmp");
            File.Move(revision, pending);
            Need(Store.Open(path, budget) == initial && File.Exists(pending), "Unpublished journal became visible.");
            Restart(path, initial);
            Reject<IOException>(() => Store.Undo(path, edited, budget));
            File.Move(pending, revision);
            File.WriteAllBytes(pending, [0x7b]);
            Need(Store.Open(path, budget) == edited && File.Exists(pending), "Partial staging file changed the head.");
            void Corrupt(string file)
            {
                var valid = File.ReadAllBytes(file);
                var mutated = valid.ToArray(); mutated[^1] ^= 1;
                File.WriteAllBytes(file, mutated);
                try { Reject<InvalidDataException>(() => Store.Open(path, budget)); }
                finally { File.WriteAllBytes(file, valid); }
                Need(Store.Open(path, budget) == edited && budget.UsedBytes == 0, "Damage recovery failed.");
            }
            Corrupt(descriptor);
            Corrupt(Path.Combine(path, "original.etf"));
            Corrupt(Directory.GetFiles(history, "*.blob").Single());
            Corrupt(revision);
            Corrupt(Directory.GetFiles(history, "revision-0000-*").Single());

            var restored = Store.Undo(path, edited, budget);
            Need(restored.Texture == (initial.Texture with { Revision = 2 }) &&
                Store.Read(path, restored, budget).SequenceEqual(original) && File.Exists(revision),
                "Undo did not restore exact bytes or preserve old revision.");
            Restart(path, restored);
            Reject<IOException>(() => Store.Apply(path, initial, dds, budget));
            int winners = 0, conflicts = 0;
            Parallel.For(0, 2, _ =>
            {
                try { Store.Apply(path, restored, dds, budget); Interlocked.Increment(ref winners); }
                catch (IOException) { Interlocked.Increment(ref conflicts); }
            });
            var winner = Store.Open(path, budget);
            Need(winners == 1 && conflicts == 1 && winner.Texture.Revision == 3 &&
                Store.Read(path, winner, budget).SequenceEqual(desired) && Directory.GetFiles(history, "*.blob").Length == 1,
                "Expected one winner and a deduplicated replacement.");
            Need(source.Payloads.Single().OriginalBytes.Span.SequenceEqual(original) && budget.UsedBytes == 0,
                "Fixture input changed or budget leaked.");
            Console.WriteLine($"PASS private project sRGB={initial.Texture.IsSrgb}, 3 process restarts, atomic publication boundary, tamper, stale/conflict, exact undo and dedup, peak={budget.PeakBytes}, end={budget.UsedBytes}.");
        }
        finally
        {
            // Only fixture files inside the freshly generated, test-owned directory.
            foreach (string dir in new[] { history, path, root.FullName })
            {
                if (!Directory.Exists(dir)) continue;
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected test link.");
                foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
                Directory.Delete(dir);
            }
        }
    }
}
