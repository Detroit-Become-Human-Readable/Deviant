using System.Security.Cryptography;
using System.Buffers.Binary;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Op = Deviant.Formats.Narrative.FlowchartVariableOperation;

internal static class PinnedRelatedDiscoveryChecks
{
    private const int IndexSize = 10_465_049, PayloadSize = 1_088_209;
    private const string IndexSha = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private static readonly Guid HighwaySeen = Guid.Parse("16380b6e-3afd-4145-abef-9b5e264212ce");
    private static readonly FlowchartVariableOwner CrossScene = new(0x15d77ed32e94a855, "");
    private sealed record Pin(int Ordinal, uint Type, uint Id, uint Package, int Offset, int Size, string Sha);
    private static readonly Pin[] Pins =
    [
        new(137593,18002,176,11,309434368,796661,"0f0324d0076d6369677418cae41f4abc95b8a782a7dce5e031575acf6a7839d6"),
        new(281,19000,7394,0,1961984,2692,"e372a2cf43222b1693bf8811c8e98995298bc9c73a291e087f28f659922ebbee"),
        new(245,19000,7443,0,1220608,11252,"6c935c8b93874b8bfad500a0f717c9392bd4f7b2c03170890c1e0397786a34c2"),
        new(137265,63,1099,11,275601408,37427,"0e562e6cbef4f769e7483b8d331df2c096fafae1b5195500ba3e9a00afc1cb69"),
        new(339,19000,6049,0,4374528,89337,"51d0ecd0c19a5869fac1e489e3f9c5b749339f3d6f72fd51f687ef20a8acf881"),
        new(787,19000,7563,0,43612160,8252,"6b73487c9be3275544644d5563f9b3167c22ccaa9c68e30c5d105c3ade050e41"),
        new(196025,63,1180,14,1139648512,142588,"5a3d9f4561984b3b28b2366c810d6f050cae2be9297cc7c4529deb56bab59060")
    ];

    private const int Unique = IndexSize + PayloadSize, Baseline = 11_313_081, Additional = 240_497;
    private const int Cap = 23_106_836;

    private sealed record Expected(string Stage, string Name, long Offset, int Size);
    private sealed class Ledger : IObserver<KeyValuePair<string, object?>>
    {
        private readonly Queue<Expected> expected = new();
        private Expected? pending;
        public int Bytes { get; private set; }
        public bool Complete => pending is null && expected.Count == 0;

        public Ledger()
        {
            expected.Enqueue(new("VerificationRead", "BigFile_PC.idx", 0, IndexSize));
            foreach (var p in Pins.Take(4)) Add(p, p.Size);
        }
        public void BeginRelated()
        {
            Require(Complete && Bytes == Baseline, "base acquisition ledger");
            foreach (var p in Pins.Skip(4).Take(2)) Add(p, 160);
            foreach (var p in Pins.Skip(4)) Add(p, p.Size);
        }
        private void Add(Pin p, int size) => expected.Enqueue(
            new("ArchiveRead", IndexLayout.VolumeName("BigFile_PC", p.Package), p.Offset, size));
        public void Admit(string stage, long size)
        {
            Require(pending is null && expected.Count != 0 && Bytes + size <= Cap - Unique, "unexpected read");
            var next = expected.Peek();
            Require(next.Stage == stage && next.Size == size, $"read sequence {stage}/{size}");
            pending = expected.Dequeue();
        }
        public void OnNext(KeyValuePair<string, object?> item)
        {
            if (item.Value is not AssetLoadMeasurement m || m.RequestedBytes == 0) return;
            var next = pending ?? throw new InvalidDataException("Unadmitted read");
            Require(m.Stage == next.Stage && m.RelativeSource == next.Name && m.Offset == next.Offset &&
                m.RequestedBytes == next.Size, "source extent");
            Bytes += next.Size;
            pending = null;
        }
        public void OnError(Exception error) => throw new InvalidDataException("Measurement error", error);
        public void OnCompleted() { }
    }

    public static async Task RunAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        Require(Pins.Length == 7 && Pins.Sum(p => p.Size) == PayloadSize &&
            Pins.DistinctBy(p => p.Ordinal).Count() == 7 && Unique + Baseline + Additional == Cap, "manifest budget");
        var budget = new AssetMemoryBudget(192L << 20);
        var ledger = new Ledger();
        int verified = 0;
        var indexPath = Path.Combine(directory, "BigFile_PC.idx");
        var provider = new FileRevisionProvider();
        using var index = SourceIdentity.OpenPinned(indexPath);
        var stamp = provider.Capture(index, indexPath);
        Require(stamp is { Reliable: true, Length: IndexSize }, "index stamp");
        try
        {
            ArchiveSnapshot snapshot;
            var rows = new Dictionary<int, ResourceRecord>();
            FlowchartMenuDocument? chart = null;
            using (budget.Reserve(32L << 20, "Related fixture preflight"))
            {
                var data = new byte[IndexSize];
                await Deviant.Archives.ArchiveReader.ReadExactlyAsync(index, data, 0, token);
                verified += data.Length;
                Require(Convert.ToHexStringLower(SHA256.HashData(data)) == IndexSha, "index digest");
                SourceIdentity.EnsureUnchanged(provider, index, indexPath, stamp);
                var manifest = Pins.ToDictionary(p => (p.Type, p.Id));
                for (int pos = IndexLayout.HeaderLength, i = 0; pos < data.Length; pos += IndexLayout.RecordLength, i++)
                {
                    if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
                    if (!manifest.TryGetValue((BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos)),
                        BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 8))), out var p)) continue;
                    var row = IndexLayout.ReadRecord(data.AsSpan(pos, IndexLayout.RecordLength), i, "BigFile_PC");
                    Require(row.Ordinal == p.Ordinal && row.Package == p.Package && row.Offset == p.Offset &&
                        row.StoredSize == p.Size && rows.TryAdd(i, row), "unique pinned row");
                }
                Require(rows.Count == 7, "seven selected resources");
                var volumes = Pins.Select(p => p.Package).Distinct().Select(package =>
                {
                    var name = IndexLayout.VolumeName("BigFile_PC", package);
                    var path = Path.Combine(directory, name);
                    var s = provider.Capture(path);
                    Require(s is { Reliable: true, Exists: true, Error: null }, "pinned volume stamp");
                    return new VolumeSource(package, name, path, s);
                }).ToArray();
                snapshot = new ArchiveSnapshot(indexPath, IndexSha, IndexLayout.SupportedVersion,
                    BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(24)), data[28..101],
                    BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(101)), rows.Values.ToArray(), volumes,
                    stamp, SourceIdentity.PhysicalStamp(volumes), []);
                Array.Clear(data);
                foreach (var p in Pins)
                {
                    var volume = volumes.Single(v => v.Package == p.Package);
                    Require(verified + p.Size <= Unique && IndexLayout.InBounds(p.Offset, p.Size, volume.Stamp.Length),
                        "pin extent");
                    using var pin = SourceIdentity.OpenPinned(volume.FilePath);
                    SourceIdentity.EnsureUnchanged(provider, pin, volume.FilePath, volume.Stamp);
                    var bytes = new byte[p.Size];
                    try
                    {
                        await Deviant.Archives.ArchiveReader.ReadExactlyAsync(pin, bytes, p.Offset, token);
                        verified += p.Size;
                        Require(Convert.ToHexStringLower(SHA256.HashData(bytes)) == p.Sha, $"pin {p.Ordinal}");
                        if (p.Type == 18002) chart = new FlowchartMenuReader().Read(bytes, token: token);
                        SourceIdentity.EnsureUnchanged(provider, pin, volume.FilePath, volume.Stamp);
                    }
                    finally { Array.Clear(bytes); }
                }
            }
            Require(verified == Unique && chart is { ChartIndex: 0, ChartCount: 1, MenuName: "MENU_FLOWCHART_05M.gfx" },
                "selected menu");
            var menu = chart ?? throw new InvalidDataException("Missing menu");
            var revision = new SourceRevision(IndexSha, snapshot.PhysicalSourceStamp);
            var request = new FlowchartEvidenceRequest(revision, 1, rows[137593], menu.InputSha256,
                menu.ChartIndex, menu.ChapterClass, menu.ContentSha256,
                new(0xa89927c5a6b56861, "2bea2270-d13e-4ed9-9ea3-20451407404d"),
                [rows[281], rows[245]], [new(rows[245], rows[137265], 0)]);
            using var listener = AssetLoadDiagnostics.Listener.Subscribe(ledger);
            using var admission = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(ledger.Admit);
            await using var shared = ArchiveSourceSession.Acquire(snapshot, (size, name) => budget.Reserve(size, name));
            using var existing = await FlowchartEvidenceReader.ReadAsync(snapshot, request, budget, g => g == 1, token);
            var chapter = existing.GetCurrent();
            Require(chapter.FromArchive && chapter.Sources.Count == 4 && chapter.Revision == revision,
                "verified chapter inspection");
            var selected = chapter.Accesses.Single(a => a.Call.Prototype.Ordinal == 137265 && Site(a.Call, 3, 9, 4605));
            Require(selected.Operation == Op.ReadBool && selected.VariableId == HighwaySeen && selected.Owner == CrossScene,
                "selected Boolean read");
            VerifyMagazine(chapter);
            long retained = budget.UsedBytes;
            ledger.BeginRelated();
            Console.WriteLine($"PASS four-resource chapter acquisition {ledger.Bytes} bytes, PC9 and magazine writes.");
            long generation = 2;
            using var inspection = await FlowchartRelatedEvidenceArchiveSource.InspectAsync(snapshot, existing,
                selected.Call, generation, budget, g => g == generation, token);
            var result = inspection.GetCurrent();
            Require(ledger.Complete && ledger.Bytes == Baseline + Additional && result.SelectedAccess == selected.Call &&
                result.Revision == revision && result.Sources.Count == 7 &&
                Pins.All(p => result.Sources.Count(s => s.Identity == new ResourceIdentity(IndexSha, p.Ordinal) &&
                    s.Type == p.Type && s.Id == p.Id && s.Extent == new SourceExtent(rows[p.Ordinal].VolumeName,
                        p.Offset, p.Size, p.Sha)) == 1), "seven receipts and no reused-payload reads");
            Require(result.Coverage is { ReusedResources: 4, CandidateGroups: 2, Prefixes: 2, PrefixBytes: 320,
                FullGroups: 2, GroupBytes: 97589, Bundles: 1, BundleBytes: 142588, IsPartial: true },
                "bounded coverage");
            Require(result.SupplementalChunks is [{ Declaration.Group.Ordinal: 787, Declaration.Target.Ordinal: 196025,
                Chunk.Chunk.MemberPath: "script/chunk/0", DeclarationKeyExtent.Length: 8, BundleKeyExtent.Length: 8 } proof] &&
                proof.Key != 0 && proof.Chunk.ChunkSha256 == result.Writes.Single().Chunk.ChunkSha256, "full key proof");
            Require(result.Status == FlowchartRelatedStatus.Matched && result.IsPartial &&
                result.Owner == CrossScene && result.VariableId == HighwaySeen && result.VariableGroup?.Identity.Ordinal == 339 &&
                result.Variable is { Name: "GM 0401KHighwaySeen", ValueTypeHash: 0x0773788C,
                    NameExtent.Offset: 69783, IdExtent.Offset: 69859 } &&
                result.UnrelatedCollisions.Count == 2 &&
                result.UnrelatedCollisions.All(c => c.Kind == FlowchartVariableCollisionKind.ExactName) &&
                result.Reads.Count == 1 && result.Writes.Count == 1, "related pair and unrelated collisions");
            var emptySlots = result.Issues.Select(i => i.Reason)
                .Where(s => s.StartsWith("Unassigned script slot", StringComparison.Ordinal)).ToArray();
            Require(emptySlots.Length == 2 &&
                emptySlots.Contains("Unassigned script slot in group 339, role 0150D6D2, descriptor offsets 1563 and 1610.") &&
                emptySlots.Contains("Unassigned script slot in group 339, role 0BBC95D2, descriptor offsets 1902 and 1949."),
                "two precise unassigned script diagnostics");
            var keyed = result.SupplementalChunks.Single();
            Console.WriteLine($"PASS two unassigned slots, group 787 key {keyed.Key:X16} at {keyed.DeclarationKeyExtent.Offset}, " +
                $"bundle 196025 key at {keyed.BundleKeyExtent.Offset}.");
            VerifySites(result);
            Require(budget.UsedBytes - retained is > 0 and <= 8L << 20, "related retention limit");
            Console.WriteLine($"PASS restricted discovery {ledger.Bytes - Baseline} bytes, " +
                $"{result.Coverage!.Chunks} chunks, {result.Coverage.UnsupportedOperations} unresolved operations, " +
                $"{result.Issues.Count} issues, two unrelated collisions, {budget.UsedBytes - retained} retained bytes.");
            token.ThrowIfCancellationRequested();
            generation++;
            try { inspection.GetCurrent(); throw new InvalidDataException("Stale result accepted"); }
            catch (OperationCanceledException) { Require(budget.UsedBytes == retained, "related reservation release"); }
            Require(ReferenceEquals(existing.GetCurrent(), chapter), "base lease preserved");
        }
        finally
        {
            Console.WriteLine($"Verified bytes {verified}, production {ledger.Bytes}, aggregate {verified + ledger.Bytes}, " +
                $"peak admission {budget.PeakBytes}, final reservation {budget.UsedBytes}.");
            Require(budget.UsedBytes == 0 && budget.PeakBytes <= 192L << 20, "lease release");
        }
    }

    private static void VerifyMagazine(FlowchartChapterEvidence chapter)
    {
        void Node(int proto, long at, Guid id, string name, string node)
        {
            Require(chapter.ActiveContainer.Variables.Any(v => v.Name == name && v.Id == id) &&
                chapter.Accesses.Count(a => a.Call.Prototype.Ordinal == 137265 && Site(a.Call, proto, 10, at) &&
                    a.Operation == Op.WriteInt && a.Owner == chapter.ActiveContainer.Owner && a.IntegerValue == 2 &&
                    a.VariableId == id && a.Match == FlowchartAccessMatch.SelectedNode && a.NodeId == node) == 1,
                $"magazine node {node}");
        }
        Node(22, 10938, Guid.Parse("396a8ace-91fb-48e1-ab6d-1d1a1ff3fc19"), "05M_magazine01", "31");
        Node(23, 11263, Guid.Parse("8bdff754-169d-43ee-88b3-ad141699d361"), "05M_magazine02", "32");
        Console.WriteLine("PASS independently observed magazine writers at nodes 31 and 32.");

    }

    private static void VerifySites(FlowchartRelatedEvidenceResult result)
    {
        var write = result.Writes.Single();
        var read = result.Reads.Single();
        Require(write.Bundle.Identity.Ordinal == 196025 && write.Group.Identity.Ordinal == 787 &&
            write.Declaration.Owner.ObjectId == 0x10286685ca0f62d4 && write.Access.Owner == CrossScene &&
            write.Access.Operation == Op.WriteBool && write.Access.BooleanValue == true &&
            Site(write.Access.Call, 138, 10, 51885) && write.Chapter is null, "highway writer or chapter attribution");
        Require(read.Bundle.Identity.Ordinal == 137265 && read.Group.Identity.Ordinal == 245 &&
            read.Declaration.Owner.ObjectId == 0x2e60a21556b10d82 && read.Access.Owner == CrossScene &&
            read.Access.Operation == Op.ReadBool && read.Chapter?.Menu.Identity.Ordinal == 137593 &&
            Site(read.Access.Call, 3, 9, 4605), "Jericho read");
        Console.WriteLine("PASS highway true write 0/0/138 PC10 byte51885 (chapter unresolved), Jericho read 0/0/3 PC9 byte4605.");
        Require(read.GuardedDispatches.Count == 2, "dispatch count");
        foreach (var (pc, field, required) in new[] { (16, "SCRIPT_BLOCK_26", true), (22, "SCRIPT_BLOCK_27", false) })
        {
            var call = read.GuardedDispatches.Single(d => d.Call.Pc == pc);
            Require(call.Call.Prototype == read.Access.Call.Prototype && call.Method == "Run" && call.Field == field &&
                call.Guards is [{ Site.Pc: 10, Operation: "TEST" } guard] &&
                guard.DirectCallResult == read.Access.Call && guard.Required == required, $"dispatch guard PC {pc}");
        }
        Console.WriteLine($"PASS opposite dispatch guards, partial coverage {result.IsPartial}. No inferred handler edges.");
    }

    private static bool Site(Lua51Site site, int prototype, int pc, long offset) =>
        site.Prototype.MemberPath == $"script/chunk/0/proto/0/0/{prototype}" &&
        site.Pc == pc && site.Extent.Offset == offset && site.Extent.Length == 4;

    private static void Require(bool ok, string check)
    {
        if (!ok) throw new InvalidDataException("Pinned related acquisition: " + check);
    }
}
