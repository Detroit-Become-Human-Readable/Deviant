using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Match = Deviant.Browser.FlowchartAccessMatch;

// Opt-in, single-chart qualification. The full in-memory index remains available to production.
// Only explicitly admitted zero-relative ranges can pass through the session.
internal static class PinnedFunFairCatalogChecks
{
    private const int IndexSize = 10_465_049, FinalSize = 812_869, MaxDiscovery = 4_475_744;
    private const int MaximumBytes = 27_031_580;
    private const string IndexSha = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private sealed record Pin(int Ordinal, uint Type, uint Id, uint Package, int Offset, int Size, string Sha);
    private static readonly Pin[] Final =
    [
        new(137591,18002,163,11,308615168,688536,"73441704557ee1dd1e90c9325417941a745ce6c6962a82da95f33291ecfc7ee4"),
        new(292,19000,7387,0,2007040,2694,"7ba3449c8c1db8bed8e5386fb633abf31bca6ad62fb466e2ec6add78d4a57d65"),
        new(256,19000,7449,0,1466368,24359,"d1b5298e6a0c99725c7a2e24ea2716e650c67e1875c3ff17f60454f35ebd7770"),
        new(137263,63,1097,11,275357696,97280,"1dfc4735f1e41c81b9f75b87449aa72424179c8362b56ca6767a809a2f632702")
    ];

    // Enumeration is metadata only. ArchiveRecordLookup.RequireRecord indexes by ordinal
    // immediately before a session read. Reject non-candidates here, before opening a volume.
    private sealed class Catalog(byte[] index) : IReadOnlyList<ResourceRecord>
    {
        public int Count => (index.Length - IndexLayout.HeaderLength) / IndexLayout.RecordLength;
        public ResourceRecord? Requested { get; private set; }
        public ResourceRecord this[int ordinal]
        {
            get
            {
                var row = Row(ordinal);
                Require(Eligible(row) || Final.Any(p => p.Ordinal == ordinal), $"unapproved ordinal {ordinal}");
                Requested = row;
                return row;
            }
        }
        private ResourceRecord Row(int ordinal) => IndexLayout.ReadRecord(
            index.AsSpan(IndexLayout.HeaderLength + ordinal * IndexLayout.RecordLength, IndexLayout.RecordLength),
            ordinal, "BigFile_PC");
        public IEnumerator<ResourceRecord> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return Row(i);
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static bool Eligible(ResourceRecord r) => r.Type == 19000 && r.StoredSize is >= 27 and <= 1048576;

    private sealed class Admission(Catalog catalog, ResourceRecord[] prefixes, CancellationToken token)
        : IObserver<KeyValuePair<string, object?>>
    {
        private (string Stage, string File, long Offset, long Size)? pending;
        public readonly HashSet<long> Bodies = [];
        public int BodyBytes { get; private set; }
        public int PrefixCount { get; private set; }
        public int FinalCount { get; private set; }
        public int DiscoveryBytes { get; private set; }
        public long SessionBytes { get; private set; }
        public bool ScriptRead { get; private set; }
        public long? Last { get; private set; }
        public bool Complete => pending is null && ScriptRead && FinalCount == Final.Length &&
            PrefixCount == prefixes.Length && SessionBytes == IndexSize + DiscoveryBytes + FinalSize;

        public void Admit(string stage, long bytes)
        {
            token.ThrowIfCancellationRequested();
            Require(pending is null && bytes > 0 && SessionBytes + bytes + IndexSize + FinalSize <= MaximumBytes,
                "extra read or budget");
            if (SessionBytes == 0)
            {
                Require(stage == "VerificationRead" && bytes == IndexSize, "session index verification");
                pending = (stage, "BigFile_PC.idx", 0, bytes);
                return;
            }
            var row = catalog.Requested ?? throw new InvalidDataException("Missing ordinal lookup");
            Require(stage == "ArchiveRead", "unexpected extra verification");
            if (ScriptRead)
            {
                Require(FinalCount < Final.Length && Final[FinalCount].Ordinal == row.Ordinal &&
                    bytes == row.StoredSize, "unexpected final acquisition");
                FinalCount++;
            }
            else
            {
                Require(DiscoveryBytes + bytes <= MaxDiscovery, "discovery budget");
                if (PrefixCount < prefixes.Length)
                {
                    Require(row == prefixes[PrefixCount] && bytes == 160, "unexpected group prefix");
                    PrefixCount++;
                }
                else if (Eligible(row))
                {
                    Require(bytes == row.StoredSize && Bodies.Count < 96 && BodyBytes + bytes <= (4 << 20) &&
                        Bodies.Add(row.Ordinal), $"unexpected group body {row.Ordinal}");
                    BodyBytes += (int)bytes;
                }
                else
                {
                    Require(row.Ordinal == Final[3].Ordinal && bytes == Final[3].Size &&
                        Bodies.Contains(Final[1].Ordinal) && Bodies.Contains(Final[2].Ordinal), "unexpected script");
                    ScriptRead = true;
                }
                DiscoveryBytes += (int)bytes;
            }
            pending = (stage, row.VolumeName, row.Offset, bytes);
        }

        public void OnNext(KeyValuePair<string, object?> item)
        {
            if (item.Value is not AssetLoadMeasurement m || m.RequestedBytes == 0) return;
            Require(pending == (m.Stage, m.RelativeSource, m.Offset, m.RequestedBytes), "measured read mismatch");
            if (m.Stage == "ArchiveRead") Last = catalog.Requested?.Ordinal;
            pending = null;
            SessionBytes += m.RequestedBytes;
        }
        public void OnCompleted() { }
        public void OnError(Exception error) => throw new InvalidDataException("Measurement error", error);
    }

    public static async Task RunAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var provider = new FileRevisionProvider();
        var indexPath = Path.Combine(directory, "BigFile_PC.idx");
        using var idx = SourceIdentity.OpenPinned(indexPath);
        var stamp = provider.Capture(idx, indexPath);
        Require(stamp is { Reliable: true, Length: IndexSize }, "index stamp");
        var budget = new AssetMemoryBudget(192L << 20);
        using (var held = budget.Reserve(IndexSize + FinalSize + (1 << 20), "fixture index and pin verification"))
        {
            var index = new byte[IndexSize];
            await Deviant.Archives.ArchiveReader.ReadExactlyAsync(idx, index, 0, token);
            Require(Convert.ToHexStringLower(SHA256.HashData(index)) == IndexSha, "index digest");
            SourceIdentity.EnsureUnchanged(provider, idx, indexPath, stamp);
            var rows = new Catalog(index);
            var groups = rows.Where(r => r.Type == 19000).ToArray();
            var prefixes = groups.Where(Eligible).ToArray();
            Require(rows.Count == 373748 && groups.Length == 1156 && groups.DistinctBy(g => g.Id).Count() == 1156 &&
                prefixes.Length == 1151 && prefixes.All(g => g.StoredSize > 160) && prefixes.Length * 160 == 184160,
                "group scope");
            Require(Final.Sum(p => p.Size) == FinalSize, "pinned payload cap");
            foreach (var p in Final)
            {
                var r = rows[p.Ordinal];
                Require(r.Type == p.Type && r.Id == p.Id && r.Package == p.Package && r.Offset == p.Offset &&
                    r.StoredSize == p.Size, $"locator {p.Ordinal}");
            }

            var volumes = groups.Select(r => r.Package).Concat(Final.Select(p => p.Package)).Distinct().Select(pkg =>
            {
                var name = IndexLayout.VolumeName("BigFile_PC", pkg);
                var file = Path.Combine(directory, name);
                var info = provider.Capture(file);
                Require(info is { Exists: true, Reliable: true, Error: null }, "unreliable volume metadata");
                return new VolumeSource(pkg, name, file, info);
            }).ToArray();
            var snapshot = new ArchiveSnapshot(indexPath, IndexSha, IndexLayout.SupportedVersion,
                BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(24)), index[28..101], (uint)rows.Count, rows, volumes,
                stamp, SourceIdentity.PhysicalStamp(volumes), []);
            var revision = new SourceRevision(IndexSha, snapshot.PhysicalSourceStamp);
            byte[] menu = [];
            foreach (var p in Final)
            {
                var v = volumes.Single(v => v.Package == p.Package);
                Require(IndexLayout.InBounds(p.Offset, p.Size, v.Stamp.Length), "pin range");
                using var handle = SourceIdentity.OpenPinned(v.FilePath);
                SourceIdentity.EnsureUnchanged(provider, handle, v.FilePath, v.Stamp);
                var payload = new byte[p.Size];
                await Deviant.Archives.ArchiveReader.ReadExactlyAsync(handle, payload, p.Offset, token);
                Require(Convert.ToHexStringLower(SHA256.HashData(payload)) == p.Sha, $"pin {p.Ordinal}");
                SourceIdentity.EnsureUnchanged(provider, handle, v.FilePath, v.Stamp);
                if (p == Final[0]) menu = payload;
                else Array.Clear(payload);
            }

            var chart = new FlowchartMenuReader().Read(menu, token: token);
            Require(chart.ChartIndex == 0 && chart.MenuName == "MENU_FLOWCHART_07K.gfx", "selected chart");
            var guard = new Admission(rows, prefixes, token);
            using var listener = AssetLoadDiagnostics.Listener.Subscribe(guard);
            using var admission = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(guard.Admit);
            await using var outer = ArchiveSourceSession.Acquire(snapshot, (n, category) => budget.Reserve(n, category));
            long generation = 1;
            try
            {
                using var inspection = await FlowchartEvidenceArchiveSource.InspectAsync(snapshot, revision,
                    rows[Final[0].Ordinal], menu, chart, generation, budget, g => g == generation, token);
                var d = inspection.Discovery;
                Console.WriteLine($"Full-catalog 07K: {d.Status}, {d.Reason}");
                Require(d.Status == FlowchartDiscoveryStatus.Incomplete && d.Coverage is
                    { SuppliedGroups: 1156, Prefixes: 1151, PrefixBytes: 184160, IsPartial: true,
                        Bundles: 1, BundleBytes: 97280, Chunks: 2 } &&
                    d.Coverage.FullGroups == guard.Bodies.Count && d.Coverage.GroupBytes == guard.BodyBytes,
                    "partial coverage or typed discovery mismatch");
                var result = inspection.Evidence ?? throw new InvalidDataException("No qualified local match.");
                var e = result.GetCurrent();
                Require(guard.Complete && e.FromArchive && e.IsPartial && e.Discovery == d.Coverage &&
                    e.Revision == revision && e.Sources.Count == 4 &&
                    Final.All(p => e.Sources.Count(s => s.Identity.Ordinal == p.Ordinal && s.Id == p.Id &&
                        s.Type == p.Type && s.Extent == new SourceExtent(IndexLayout.VolumeName("BigFile_PC",p.Package),
                            p.Offset,p.Size,p.Sha)) == 1), "source receipts");
                Require(e.MenuLink.Owner == new FlowchartVariableOwner(0xa89927c5a6b56861, "961660e8-5056-4b12-a4b1-d9d47f253940") &&
                    e.ActiveContainer.Owner == new FlowchartVariableOwner(0xcb7b9a539c805a61, "") &&
                    e.ActiveReference.ObjectReference?.Target == e.ActiveContainer.Owner &&
                    e.SavedReference.ObjectReference?.Target == new FlowchartVariableOwner(0x27f602bd27e120bd, "") &&
                    e.Scripts.Single().Declarations.Single().Owner.ObjectId == 0x516c2a3d2a00ba28 &&
                    e.Scripts.Single().Chunk.Chunk.MemberPath == "script/chunk/0", "scoped bindings");
                var writes = e.Accesses.Where(a => a.Operation == FlowchartVariableOperation.WriteInt).ToArray();
                var ids = writes.GroupBy(a => a.VariableId).ToArray();
                Require(writes.Length == 99 && ids.Length == 75 &&
                    ids.Count(g => g.All(a => a.Match == Match.SelectedNode)) == 51 &&
                    ids.Count(g => g.All(a => a.Match == Match.ScriptOnly && a.NodeId is null)) == 24 &&
                    writes.Where(w => w.NodeId != null).Select(w => w.NodeId).Distinct().Count() == 51 &&
                    writes.Any(w => w.NodeId == "54" && w.VariableId == Guid.Parse("ea1e0798-eecf-4dce-9a82-2a058a56fe66")) &&
                    writes.Any(w => w.NodeId == "46" && w.VariableId == Guid.Parse("e66915ab-0a8a-4b1c-9903-1e90fc5c56b9")),
                    "Fun Fair writer and mapping totals");
                long retained = budget.UsedBytes - held.Bytes;
                Require(retained is > 0 and <= 16L << 20, "compact result cap");
                Console.WriteLine($"PASS 99 writes, 75 IDs, 51 mapped, 24 script-only, nodes 54/46, {e.Diagnostics.Count} diagnostics, {retained} retained.");
                generation++;
                try { result.GetCurrent(); throw new InvalidDataException("Stale result accepted."); }
                catch (OperationCanceledException) { Require(budget.UsedBytes == held.Bytes, "stale release"); }
            }
            finally
            {
                Console.WriteLine($"Completed {guard.PrefixCount} prefixes, {guard.Bodies.Count} bodies ({guard.BodyBytes} bytes), " +
                    $"script={guard.ScriptRead}, final={guard.FinalCount}, last ordinal={guard.Last}, " +
                    $"discovery={guard.DiscoveryBytes}, total requested={guard.SessionBytes + IndexSize + FinalSize}.");
                Array.Clear(menu);
            }
        }
        Require(budget.UsedBytes == 0 && budget.PeakBytes <= 192L << 20, "memory release");
        Console.WriteLine($"PASS peak admission {budget.PeakBytes}, final {budget.UsedBytes}.");
    }

    private static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidDataException("Fun Fair catalog check: " + label);
    }
}
