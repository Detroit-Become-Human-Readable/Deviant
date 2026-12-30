using System.Security.Cryptography;
using System.Buffers.Binary;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Op = Deviant.Formats.Narrative.FlowchartVariableOperation;

internal static class PinnedRelatedCatalogChecks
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

    private const int Preflight = IndexSize + PayloadSize, Baseline = 11_313_081;
    private const int MaxAdditional = 10_669_600, MaxAggregate = 33_535_939;
    private static bool Existing(long ordinal) => Pins.Take(4).Any(p => p.Ordinal == ordinal);
    private static bool Eligible(ResourceRecord row) => row.Type == 19000 && !Existing(row.Ordinal) &&
        row.StoredSize is >= 27 and <= 1048576;

    // Enumeration reads authenticated index metadata only. The session dereferences
    // individual ordinals for I/O, allowing a separate admission check before the read.
    private sealed class Catalog(byte[] index) : IReadOnlyList<ResourceRecord>
    {
        public int Count => (index.Length - IndexLayout.HeaderLength) / IndexLayout.RecordLength;
        public ResourceRecord? Requested { get; private set; }
        public ResourceRecord this[int ordinal]
        {
            get
            {
                var row = Row(ordinal);
                Require(Eligible(row) || row.Type == 63 || Existing(ordinal), $"unapproved ordinal {ordinal}");
                Requested = row;
                return row;
            }
        }
        private ResourceRecord Row(int i) => IndexLayout.ReadRecord(
            index.AsSpan(IndexLayout.HeaderLength + i * IndexLayout.RecordLength, IndexLayout.RecordLength),
            i, "BigFile_PC");
        public IEnumerator<ResourceRecord> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return Row(i);
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Guard(Catalog catalog, ResourceRecord[] prefixes,
        IReadOnlyDictionary<uint, ResourceRecord> scripts, CancellationToken token)
        : IObserver<KeyValuePair<string, object?>>
    {
        private (string Stage, string File, long Offset, long Size)? pending;
        public int Bytes { get; private set; }
        public int Prefixes { get; private set; }
        public int BodyBytes { get; private set; }
        public int BundleBytes { get; private set; }
        public int Additional => Prefixes * 160 + BodyBytes + BundleBytes;
        public readonly HashSet<long> Groups = [];
        public readonly HashSet<long> Bundles = [];
        private int initial;
        public bool Ready => initial == 4 && pending is null && Bytes == Baseline + Additional;
        public long? Last { get; private set; }

        public void Admit(string stage, long size)
        {
            token.ThrowIfCancellationRequested();
            Require(pending is null && size > 0 && Preflight + Bytes + size <= MaxAggregate, "aggregate cap");
            if (Bytes == 0)
            {
                Require(stage == "VerificationRead" && size == IndexSize, "index verification");
                pending = (stage, "BigFile_PC.idx", 0, size);
                return;
            }
            Require(stage == "ArchiveRead", "unexpected verification");
            var row = catalog.Requested ?? throw new InvalidDataException("No catalog row.");
            if (initial < 4)
            {
                Require(row.Ordinal == Pins[initial].Ordinal && size == Pins[initial].Size, "Jericho sequence");
                initial++;
            }
            else
            {
                Require(!Existing(row.Ordinal) && Additional + size <= MaxAdditional, "reused row or input limit");
                if (Prefixes < prefixes.Length)
                {
                    Require(size == 160 && row == prefixes[Prefixes], $"unexpected prefix {row.Ordinal}");
                    Prefixes++;
                }
                else if (Eligible(row))
                {
                    Require(Bundles.Count == 0 && size == row.StoredSize && Groups.Count < 48 &&
                        BodyBytes + size <= 2097152 && Groups.Add(row.Ordinal), $"group admission {row.Ordinal}");
                    BodyBytes += (int)size;
                }
                else
                {
                    // Production requests bundles only from typed GC_SCRIPT_CONTEXT links.
                    // Independently enforce the unique index identity and both read limits.
                    Require(row.Type == 63 && scripts.TryGetValue(row.Id, out var exact) && row == exact &&
                        size == row.StoredSize && Groups.Count > 0 && Bundles.Count < 12 &&
                        BundleBytes + size <= 8388608 && Bundles.Add(row.Ordinal), $"script admission {row.Ordinal}");
                    BundleBytes += (int)size;
                }
            }
            pending = (stage, row.VolumeName, row.Offset, size);
        }

        public void OnNext(KeyValuePair<string, object?> item)
        {
            if (item.Value is not AssetLoadMeasurement m || m.RequestedBytes == 0) return;
            Require(pending == (m.Stage, m.RelativeSource, m.Offset, m.RequestedBytes), "unexpected measured extent");
            if (m.Stage == "ArchiveRead") Last = catalog.Requested?.Ordinal;
            pending = null;
            Bytes += (int)m.RequestedBytes;
        }
        public void OnCompleted() { }
        public void OnError(Exception error) => throw new InvalidDataException("Measurement error", error);
    }

    public static async Task RunAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        Require(Pins.Length == 7 && Pins.DistinctBy(p => p.Ordinal).Count() == 7 &&
            Pins.Sum(p => p.Size) == PayloadSize && Preflight + Baseline + MaxAdditional == MaxAggregate,
            "approved manifest");
        var provider = new FileRevisionProvider();
        var path = Path.Combine(directory, "BigFile_PC.idx");
        var budget = new AssetMemoryBudget(192L << 20);
        Guard? guard = null;
        int direct = 0;
        try
        {
            using var held = budget.Reserve(IndexSize + PayloadSize + (1 << 20), "related catalog fixture");
            using var idx = SourceIdentity.OpenPinned(path);
            var stamp = provider.Capture(idx, path);
            Require(stamp is { Reliable: true, Length: IndexSize }, "index stamp");
            var data = new byte[IndexSize];
            await Deviant.Archives.ArchiveReader.ReadExactlyAsync(idx, data, 0, token);
            direct += data.Length;
            Require(Convert.ToHexStringLower(SHA256.HashData(data)) == IndexSha, "index SHA-256");
            SourceIdentity.EnsureUnchanged(provider, idx, path, stamp);
            var catalog = new Catalog(data);
            var groups = catalog.Where(r => r.Type == 19000 && !Existing(r.Ordinal)).ToArray();
            var prefixes = groups.Where(Eligible).ToArray();
            var current = groups.Where(r => r.StoredSize is >= 27 and <= FlowchartRelatedEvidenceDiscovery.MaximumGroupSize).ToArray();
            Console.WriteLine($"Authenticated index: {catalog.Count} rows, {groups.Length} new groups, " +
                $"{prefixes.Length} approved prefix candidates, {current.Length} production prefix candidates.");
            Require(catalog.Count == 373748 && groups.Length == 1154 && prefixes.Length == 1149 &&
                prefixes.All(p => p.StoredSize > 160), "group metadata");
            if (!current.SequenceEqual(prefixes))
            {
                foreach (var r in current.Except(prefixes))
                    Console.WriteLine($"Out-of-scope candidate ordinal {r.Ordinal}, size {r.StoredSize}.");
                throw new InvalidDataException("Production prefix eligibility differs from the approved set. No payload reads.");
            }
            var uniqueScripts = catalog.Where(r => r.Type == 63).GroupBy(r => r.Id)
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
            var rows = Pins.ToDictionary(p => p.Ordinal, p => catalog[p.Ordinal]);
            foreach (var p in Pins)
            {
                var row = rows[p.Ordinal];
                Require(row.Type == p.Type && row.Id == p.Id && row.Package == p.Package &&
                    row.Offset == p.Offset && row.StoredSize == p.Size, $"locator {p.Ordinal}");
            }
            var volumes = groups.Select(r => r.Package).Concat(uniqueScripts.Values.Select(r => r.Package))
                .Concat(Pins.Select(p => p.Package)).Distinct().Select(pkg =>
                {
                    var name = IndexLayout.VolumeName("BigFile_PC",pkg);
                    var file = Path.Combine(directory,name);
                    var info = provider.Capture(file);
                    Require(info is { Reliable: true, Exists: true, Error: null }, "selected volume stamp");
                    return new VolumeSource(pkg, name, file, info);
                }).ToArray();
            var snapshot = new ArchiveSnapshot(path, IndexSha, IndexLayout.SupportedVersion,
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(24)), data[28..101], (uint)catalog.Count,
                catalog, volumes, stamp, SourceIdentity.PhysicalStamp(volumes), []);
            var revision = new SourceRevision(IndexSha, snapshot.PhysicalSourceStamp);
            FlowchartMenuDocument? chart = null;
            foreach (var p in Pins)
            {
                var v = volumes.Single(v => v.Package == p.Package);
                Require(direct + p.Size <= Preflight && IndexLayout.InBounds(p.Offset, p.Size, v.Stamp.Length), "pin range");
                using var file = SourceIdentity.OpenPinned(v.FilePath);
                SourceIdentity.EnsureUnchanged(provider, file, v.FilePath, v.Stamp);
                var bytes = new byte[p.Size];
                try
                {
                    await Deviant.Archives.ArchiveReader.ReadExactlyAsync(file, bytes, p.Offset, token);
                    direct += p.Size;
                    Require(Convert.ToHexStringLower(SHA256.HashData(bytes)) == p.Sha, $"pin {p.Ordinal}");
                    if (p.Type == 18002) chart = new FlowchartMenuReader().Read(bytes, token: token);
                    SourceIdentity.EnsureUnchanged(provider, file, v.FilePath, v.Stamp);
                }
                finally { Array.Clear(bytes); }
            }
            var menu = chart ?? throw new InvalidDataException("Missing menu");
            Require(direct == Preflight && menu.ChartIndex == 0 && menu.MenuName == "MENU_FLOWCHART_05M.gfx", "Jericho menu");
            var request = new FlowchartEvidenceRequest(revision, 1, rows[137593], menu.InputSha256,
                menu.ChartIndex, menu.ChapterClass, menu.ContentSha256,
                new(0xa89927c5a6b56861, "2bea2270-d13e-4ed9-9ea3-20451407404d"),
                [rows[281], rows[245]], [new(rows[245], rows[137265], 0)]);
            guard = new Guard(catalog, prefixes, uniqueScripts, token);
            using var listener = AssetLoadDiagnostics.Listener.Subscribe(guard);
            using var admission = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(guard.Admit);
            await using var shared = ArchiveSourceSession.Acquire(snapshot, (size, name) => budget.Reserve(size, name));
            using var existing = await FlowchartEvidenceReader.ReadAsync(snapshot, request, budget, g => g == 1, token);
            var chapter = existing.GetCurrent();
            Require(guard.Ready && guard.Bytes == Baseline && chapter.FromArchive && chapter.Sources.Count == 4 &&
                Pins.Take(4).All(p => chapter.Sources.Single(s => s.Identity.Ordinal == p.Ordinal).Extent.PayloadSha256 == p.Sha),
                "baseline receipts");
            VerifyMagazine(chapter);
            var access = chapter.Accesses.Single(a => a.Call.Prototype.Ordinal == 137265 && Site(a.Call, 3, 9, 4605));
            Require(access.Operation == Op.ReadBool && access.VariableId == HighwaySeen && access.Owner == CrossScene,
                "Jericho read");
            var retained = budget.UsedBytes;
            Console.WriteLine($"PASS Jericho PC9, baseline {guard.Bytes} bytes.");
            long generation = 2;
            using var related = await FlowchartRelatedEvidenceArchiveSource.InspectAsync(snapshot, existing,
                access.Call, generation, budget, g => g == generation, token);
            var result = related.GetCurrent();
            Console.WriteLine($"Related {result.Status}, reads {result.Reads.Count}, writes {result.Writes.Count}, " +
                $"partial {result.IsPartial}, diagnostics {result.Issues.Count}, collisions {result.UnrelatedCollisions.Count}.");
            foreach (var diagnostic in result.Issues.Take(6)) Console.WriteLine(diagnostic.Reason);
            Require(guard.Ready && result.SelectedAccess == access.Call && result.Revision == revision &&
                result.Coverage is { ReusedResources: 4, CandidateGroups: 1154, Prefixes: 1149, PrefixBytes: 183840,
                    Chunks: <= 32, IsPartial: true } coverage &&
                coverage.FullGroups == guard.Groups.Count && coverage.GroupBytes == guard.BodyBytes &&
                coverage.Bundles == guard.Bundles.Count && coverage.BundleBytes == guard.BundleBytes &&
                result.IsPartial, "coverage or session accounting");
            Console.WriteLine($"Chunks={result.Coverage!.Chunks}, unsupported={result.Coverage.UnsupportedOperations}, " +
                $"target owner group={guard.Groups.Contains(339)}, highway group={guard.Groups.Contains(787)}, " +
                $"highway bundle={guard.Bundles.Contains(196025)}.");
            Require(result.Status != FlowchartRelatedStatus.Ambiguous, "ambiguous source or key");
            foreach (var p in Pins)
                if (result.Sources.Any(s => s.Identity.Ordinal == p.Ordinal))
                    Require(result.Sources.Single(s => s.Identity.Ordinal == p.Ordinal).Extent.PayloadSha256 == p.Sha,
                        "changed known source");
            if (result.Writes.Any(w => w.Bundle.Identity.Ordinal == 196025))
            {
                Require(result.Status == FlowchartRelatedStatus.Matched && result.VariableGroup?.Identity.Ordinal == 339 &&
                    result.Variable?.Name == "GM 0401KHighwaySeen" && result.UnrelatedCollisions.Count == 2 &&
                    result.SupplementalChunks.Count(p => p.Key == 0xEAD91B39A45441C1 &&
                        p.Declaration.Group.Ordinal == 787 && p.Declaration.Target.Ordinal == 196025 &&
                        p.DeclarationKeyExtent.Offset == 6291 && p.BundleKeyExtent.Offset == 25) == 1, "target provenance");
                VerifySites(result);
            }
            else Console.WriteLine("Highway writer not qualified in this bounded scope.");
            Require(budget.UsedBytes - retained is > 0 and <= 8L << 20, "related retention");
            Console.WriteLine($"Supplemental retained {budget.UsedBytes - retained} bytes.");
            generation++;
            try { related.GetCurrent(); throw new InvalidDataException("Stale result accepted"); }
            catch (OperationCanceledException) { Require(budget.UsedBytes == retained, "release"); }
            Require(ReferenceEquals(existing.GetCurrent(), chapter), "base result preserved");
        }
        finally
        {
            Console.WriteLine($"Preflight {direct}, session {guard?.Bytes ?? 0}, " +
                $"prefixes {guard?.Prefixes ?? 0} ({(guard?.Prefixes ?? 0) * 160} bytes), " +
                $"bodies {guard?.Groups.Count ?? 0} ({guard?.BodyBytes ?? 0} bytes), " +
                $"bundles {guard?.Bundles.Count ?? 0} ({guard?.BundleBytes ?? 0} bytes), " +
                $"last={guard?.Last}, supplemental={guard?.Additional ?? 0}, total={direct + (guard?.Bytes ?? 0)}, " +
                $"peak={budget.PeakBytes}, remaining={budget.UsedBytes}.");
            Require(budget.UsedBytes == 0 && budget.PeakBytes <= 192L << 20, "reservation release");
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
        var write = result.Writes.Single(w => w.Bundle.Identity.Ordinal == 196025 && Site(w.Access.Call, 138, 10, 51885));
        var read = result.Reads.Single(r => r.Access.Call == result.SelectedAccess);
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
        if (!ok) throw new InvalidDataException("Full related catalog: " + check);
    }
}
