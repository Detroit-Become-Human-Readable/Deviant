using System.Buffers.Binary;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Status = Deviant.Browser.FlowchartDiscoveryStatus;

internal static partial class DiscoveryChecks
{
    // Opt-in generated files only. No archive location parameter or game installation lookup.
    public static async Task CheckSyntheticArchiveAsync()
    {
        foreach (var profile in Enum.GetValues<SceneProfile>()) await CheckGeneratedAsync(profile);
    }

    private static async Task CheckGeneratedAsync(SceneProfile profile)
    {
        var f = Build(decoys: 0, preferred: true, service: profile == SceneProfile.None ? null : "ChartSignal");
        byte[] Bytes(ResourceRecord row) => f.Source.ReadAsync(row, (int)row.StoredSize, default)
            .Result.Bytes.ToArray();
        var menuBytes = profile == SceneProfile.None ? Bytes(f.Selection.Menu) : Menu("12Z");
        var chart = new FlowchartMenuReader().Read(menuBytes);
        var entries = new List<(uint Type, uint Id, byte[] Bytes)> { (18002, 50, menuBytes) };
        foreach (var group in f.Selection.Groups) entries.Add((group.Type, group.Id, Bytes(group)));
        for (uint id = 1000; id < 3200; id++) entries.Add((63, id, [0]));
        var bundle = f.Selection.Bundles.Single(r => r.Id == 90);
        entries.Add((63, bundle.Id, Bytes(bundle)));
        if (profile != SceneProfile.None) AddScene(entries, profile);

        var index = new byte[IndexLayout.HeaderLength + IndexLayout.RecordLength * entries.Count];
        IndexLayout.Magic.CopyTo(index);
        void Word(int at, uint value) => BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(at), value);
        Word(20, 18); Word(101, (uint)entries.Count);
        using var payload = new MemoryStream();
        for (int i = 0; i < entries.Count; i++)
        {
            int pos = IndexLayout.HeaderLength + IndexLayout.RecordLength * i;
            var (type, id, bytes) = entries[i];
            Word(pos, type); Word(pos + 4, 1); Word(pos + 8, id);
            Word(pos + 12, (uint)payload.Length); Word(pos + 16, (uint)bytes.Length);
            payload.Write(bytes);
        }

        // A checkout can reside on a volume without reliable file-change stamps.
        // Exercise the same stamp checks as production on the system temp volume.
        string stem = Path.Combine(Path.GetTempPath(), $"deviant-generated-{Guid.NewGuid():N}");
        string idx = stem + ".idx", dat = stem + ".dat";
        var created = new List<string>();
        void Create(string path, byte[] contents)
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created.Add(path);
            output.Write(contents);
        }
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            passed++;
        }
        try
        {
            Create(idx, index);
            Create(dat, payload.ToArray());
            var snapshot = await new ArchiveReader().OpenAsync(idx);
            var revision = new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp);
            var budget = new AssetMemoryBudget(FlowchartEvidenceReader.MaximumWorkingBytes);
            long current = 1;
            Task<FlowchartArchiveInspection> Inspect(ArchiveSnapshot? source = null, SourceRevision? rev = null,
                ResourceRecord? menu = null, FlowchartMenuDocument? selected = null, AssetMemoryBudget? memory = null,
                CancellationToken token = default) =>
                FlowchartEvidenceArchiveSource.InspectAsync(source ?? snapshot, rev ?? revision, menu ?? snapshot.Records[0],
                    menuBytes, selected ?? chart, 1, memory ?? budget, id => id == Interlocked.Read(ref current), token);
            void Released()
            {
                using var existing = ArchiveSourceSession.TryAcquire(snapshot);
                Check(existing is null && budget.UsedBytes == 0, "source and budget released");
            }
            var reads = new List<(string Stage, long Bytes)>();
            using var admission = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage, count) => reads.Add((stage, count)));
            Released();
            if (profile != SceneProfile.None)
            {
                using (var inspection = await Inspect())
                {
                    var chapter = inspection.Evidence ?? throw new Exception(inspection.Discovery.Reason);
                    Check(chapter.GetCurrent().MessageCandidateCount == 1, "chapter hints only");
                    Check(chapter.GetCurrent().Messages is { Scripts: 1, Entries: [{ Name: "ChartSignal",
                        Kind: FlowchartMessageKind.Service, Update: null, Declaration.Owner.ObjectId: Writer }] } &&
                        chapter.GetCurrent().Accesses is [{ NodeId: "1" }], "reuse selected script for messages and state");
                    reads.Clear();
                    long baseline = budget.UsedBytes;
                    using (var stopScene = new CancellationTokenSource())
                    using (AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_, _) => stopScene.Cancel()))
                    {
                        try { using var invalid = await FlowchartMessageInspection.InspectAsync(snapshot, chapter, budget, stopScene.Token);
                            throw new Exception("accepted cancellation"); }
                        catch (OperationCanceledException)
                        {
                            // The shared session can finish the already admitted read after the waiter cancels.
                            Check(SpinWait.SpinUntil(() => budget.UsedBytes == baseline, 2000), "cancelled during scene read");
                        }
                    }
                    reads.Clear();
                    try
                    {
                        using var linked = await FlowchartMessageInspection.InspectAsync(snapshot, chapter, budget);
                        Check(profile == SceneProfile.Valid, "accepted malformed or ambiguous object reference");
                        var report = linked.GetCurrent();
                        Check(report is { Groups: 1, Bundles: 1, Scripts: 2, Issues: 2, UnresolvedMessages: 1 } &&
                            report.Entries is [{ Name: "Signal", Kind: FlowchartMessageKind.Service, ChunkKey: Key,
                                Update: { Target.ObjectId: Writer, SourceLabel: null }, Declaration.Owner.ObjectId: 401 }],
                            "only exact update, component, owner and full key qualify, no markup");
                        Check(reads.Count == 2 && report.Sources.Count == 2, "one scene and one referenced bundle");
                        Interlocked.Increment(ref current);
                        try { linked.GetCurrent(); throw new Exception("published stale messages"); }
                        catch (OperationCanceledException) { Check(budget.UsedBytes == 0, "stale chapter and supplemental release"); }
                    }
                    catch (InvalidDataException error) when (profile != SceneProfile.Valid &&
                        error.Message.Contains(profile == SceneProfile.Duplicate ? "Repeated update" : "Missing group field"))
                    { Check(reads.Count == 1 && budget.UsedBytes == baseline, "invalid target rejected before bundle"); }
                }
                Released();
                Console.WriteLine($"Passed {passed} generated message checks ({profile}).");
                return;
            }
            using (var inspection = await Inspect())
            {
                var result = inspection.Evidence ?? throw new Exception(inspection.Discovery.Reason);
                var e = result.GetCurrent();
                Check(inspection.Discovery.Status == Status.Matched && e.FromArchive &&
                    e.Accesses is [{ NodeId: "1", Owner.ObjectId: Active }] && e.ActiveContainer.Revision == revision,
                    "production discovery to acquisition");
                Check(e.Scripts.Single().Chunk.Chunk.Ordinal == entries.Count - 1 &&
                    e.Scripts.Single().Chunk.Chunk.MemberPath == "script/chunk/1", "late bundle and exact keyed chunk");
                Check(reads.Count(r => r.Stage == "VerificationRead") == 1 && reads[0].Bytes == index.Length,
                    "one shared pinned index validation");
                long[] sizes = [160,160,entries[1].Bytes.Length,entries[2].Bytes.Length,entries[^1].Bytes.Length,
                    menuBytes.Length,entries[1].Bytes.Length,entries[2].Bytes.Length,entries[^1].Bytes.Length];
                Check(reads.Skip(1).All(r => r.Stage == "ArchiveRead") &&
                    reads.Skip(1).Select(r => r.Bytes).SequenceEqual(sizes), "exact prefix, body and final read sequence");
                Check(budget.UsedBytes is > 0 and <= 16L << 20 && budget.PeakBytes <= 192L << 20, "working admission");
                Interlocked.Increment(ref current);
                try { result.GetCurrent(); throw new Exception("stale result published"); }
                catch (OperationCanceledException) { Check(budget.UsedBytes == 0, "stale result release"); }
            }
            Released();
            current = 1;
            reads.Clear();
            async Task Invalid(Task<FlowchartArchiveInspection> operation)
            {
                try { using var unexpected = await operation; throw new Exception("accepted invalid selection"); }
                catch (InvalidDataException) { Check(reads.Count == 0, "identity rejection before I/O"); }
            }
            await Invalid(Inspect(rev: revision with { PhysicalSourceStamp = "old" }));
            await Invalid(Inspect(source: snapshot with { IndexStamp = snapshot.IndexStamp with { Reliable = false } }));
            var volume = snapshot.Volumes.Single();
            await Invalid(Inspect(source: snapshot with { Volumes = [volume with { Stamp = volume.Stamp with { Reliable = false } }] }));
            await Invalid(Inspect(menu: snapshot.Records[0] with { Offset = 10 }));
            await Invalid(Inspect(selected: chart with { InputSha256 = new string('0', 64) }));
            await Invalid(Inspect(source: snapshot with { Records = [.. snapshot.Records, snapshot.Records[1] with { Type = 8 }] }));
            var oversize = snapshot with { Records = [snapshot.Records[0],
                .. Enumerable.Range(1,2049).Select(i => snapshot.Records[1] with { Ordinal = i, Id = (uint)i })] };
            using (var limited = await Inspect(oversize))
                Check(limited.Discovery is { Status: Status.Incomplete, Coverage.SuppliedGroups: 2049,
                    Coverage.Prefixes: 0 } && limited.Evidence is null && reads.Count == 0, "group limit before reads");
            var denied = new AssetMemoryBudget(1);
            try { using var unexpected = await Inspect(memory: denied); throw new Exception("accepted denied budget"); }
            catch (ArchiveException ex) when (ex.Code == "AssetMemoryLimit")
            { Check(denied.UsedBytes == 0 && reads.Count == 0, "memory denial before reads"); }
            Released();
            var duplicate = snapshot with { Records = [.. snapshot.Records,
                snapshot.Records[^1] with { Ordinal = entries.Count }] };
            using (var refused = await Inspect(duplicate))
                Check(refused.Discovery.Status == Status.Ambiguous && refused.Evidence is null &&
                    reads.Count == 5 && reads.All(r => r.Bytes != entries[^1].Bytes.Length), "duplicate bundle refused before read");
            reads.Clear();
            using (var missing = await Inspect(snapshot with { Records = snapshot.Records.SkipLast(1).ToArray() }))
                Check(missing.Discovery.Status == Status.Incomplete && missing.Evidence is null &&
                    reads.Count == 5, "missing bundle stays unresolved without further reads");
            reads.Clear();
            using (AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage, _) =>
                { if (stage == "ArchiveRead") Interlocked.Increment(ref current); }))
            {
                try { using var unexpected = await Inspect(); throw new Exception("stale selection accepted"); }
                catch (OperationCanceledException) { Check(reads.Count == 2, "superseded selection stops at first prefix"); }
            }
            Released();
            current = 1;
            reads.Clear();
            using var stop = new CancellationTokenSource();
            using (AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage, _) =>
                { if (stage == "ArchiveRead") stop.Cancel(); }))
            {
                try { using var unexpected = await Inspect(token: stop.Token); throw new Exception("accepted cancellation"); }
                catch (OperationCanceledException) { Check(reads.Count == 2, "cancel during first prefix"); }
            }
            Released();
            Console.WriteLine($"Passed {passed} generated archive discovery checks.");
        }
        finally
        {
            foreach (var path in created) File.Delete(path);
        }
    }
}
