using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Match = Deviant.Browser.FlowchartAccessMatch;

// Opt-in only. The fixture verifies its own selected rows before the production acquisition pass.
// No archive discovery, player data, script execution or automatic handler resolution.
internal static class PinnedAcquisitionChecks
{
    private const int IndexBytes = 10_465_049, PayloadBytes = 1_660_901;
    private const string IndexSha = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private sealed record Pin(int Ordinal, uint Type, uint Id, uint Package, int Offset, int Size, string Sha);
    private sealed record Chapter(string Code, string Context, ulong Active, ulong Saved, ulong ScriptOwner,
        int VariableCount, Pin Menu, Pin Gui, Pin Variables, Pin Script)
    {
        public Pin[] Pins => [Menu, Gui, Variables, Script];
    }

    private static readonly Chapter[] Chapters =
    [
        new("07K", "961660e8-5056-4b12-a4b1-d9d47f253940", 0xcb7b9a539c805a61, 0x27f602bd27e120bd,
            0x516c2a3d2a00ba28, 76,
            new(137591,18002,163,11,308615168,688536,"73441704557ee1dd1e90c9325417941a745ce6c6962a82da95f33291ecfc7ee4"),
            new(292,19000,7387,0,2007040,2694,"7ba3449c8c1db8bed8e5386fb633abf31bca6ad62fb466e2ec6add78d4a57d65"),
            new(256,19000,7449,0,1466368,24359,"d1b5298e6a0c99725c7a2e24ea2716e650c67e1875c3ff17f60454f35ebd7770"),
            new(137263,63,1097,11,275357696,97280,"1dfc4735f1e41c81b9f75b87449aa72424179c8362b56ca6767a809a2f632702")),
        new("05M", "2bea2270-d13e-4ed9-9ea3-20451407404d", 0x2bb2740687151e12, 0x6c036b0502231f71,
            0x2e60a21556b10d82, 30,
            new(137593,18002,176,11,309434368,796661,"0f0324d0076d6369677418cae41f4abc95b8a782a7dce5e031575acf6a7839d6"),
            new(281,19000,7394,0,1961984,2692,"e372a2cf43222b1693bf8811c8e98995298bc9c73a291e087f28f659922ebbee"),
            new(245,19000,7443,0,1220608,11252,"6c935c8b93874b8bfad500a0f717c9392bd4f7b2c03170890c1e0397786a34c2"),
            new(137265,63,1099,11,275601408,37427,"0e562e6cbef4f769e7483b8d331df2c096fafae1b5195500ba3e9a00afc1cb69"))
    ];

    // A shared, reliable session should authenticate the index exactly once. Its
    // read sharing is in-flight only. A second query is not a completed-byte cache.
    private sealed class Admission
    {
        private readonly Queue<(string Stage, int Bytes)> expected = new(
            new[] { ("VerificationRead", IndexBytes) }.Concat(
                Chapters.SelectMany(c => c.Pins).Select(p => ("ArchiveRead", p.Size))));
        public long Bytes { get; private set; }
        public bool Complete => expected.Count == 0 && Bytes == IndexBytes + PayloadBytes;

        public void Admit(string stage, long length)
        {
            if (!expected.TryPeek(out var next) || stage != next.Stage || length != next.Bytes)
                throw new InvalidDataException("Unexpected acquisition read.");
            expected.Dequeue();
            Bytes += length;
        }
    }

    public static void CheckPlan()
    {
        var pins = Chapters.SelectMany(c => c.Pins).ToArray();
        Require(pins.Length == 8 && pins.DistinctBy(p => p.Ordinal).Count() == 8 &&
            pins.DistinctBy(p => (p.Type, p.Id)).Count() == 8 && pins.Sum(p => p.Size) == PayloadBytes &&
            pins.All(p => (p.Package is 0 or 11) && p.Sha.Length == 64 && p.Sha.All(Uri.IsHexDigit)),
            "eight bounded resource pins");
        var admission = new Admission();
        void Denied(string stage, long size)
        {
            try { admission.Admit(stage, size); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Accepted unexpected source read.");
        }
        Denied("CatalogRead", IndexBytes);
        Denied("VerificationRead", IndexBytes + 1);
        admission.Admit("VerificationRead", IndexBytes);
        Denied("VerificationRead", IndexBytes);
        foreach (var p in pins) admission.Admit("ArchiveRead", p.Size);
        Denied("ArchiveRead", pins[0].Size);
        Require(admission.Complete && admission.Bytes * 2 == 24_251_900, "acquisition read cap");
        Console.WriteLine("PASS acquisition plan and admission guards (no I/O).");
    }

    public static async Task RunAsync(string directory)
    {
        CheckPlan();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var provider = new FileRevisionProvider();
        var indexPath = Path.Combine(directory, "BigFile_PC.idx");
        using var idx = SourceIdentity.OpenPinned(indexPath);
        var stamp = provider.Capture(idx, indexPath);
        Require(stamp is { Reliable: true, Length: IndexBytes }, "index stamp");
        var data = new byte[IndexBytes];
        await Deviant.Archives.ArchiveReader.ReadExactlyAsync(idx, data, 0, token);
        Require(Convert.ToHexStringLower(SHA256.HashData(data)) == IndexSha, "index digest");
        SourceIdentity.EnsureUnchanged(provider, idx, indexPath, stamp);

        // Retain only the eight exact locators. Count duplicate typed identities using
        // the same index bytes, without opening any unrelated volume or descriptor.
        var pins = Chapters.SelectMany(c => c.Pins).ToDictionary(p => (p.Type, p.Id));
        var rows = new Dictionary<int, ResourceRecord>();
        for (int at = IndexLayout.HeaderLength, ordinal = 0; at < data.Length; at += IndexLayout.RecordLength, ordinal++)
        {
            if ((ordinal & 2047) == 0) token.ThrowIfCancellationRequested();
            var key = (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at)),
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + 8)));
            if (!pins.TryGetValue(key, out var p)) continue;
            var row = IndexLayout.ReadRecord(data.AsSpan(at, IndexLayout.RecordLength), ordinal, "BigFile_PC");
            Require(ordinal == p.Ordinal && row.Package == p.Package && row.Offset == p.Offset &&
                row.StoredSize == p.Size && rows.TryAdd(ordinal, row), "unique pinned locator");
        }
        Require(rows.Count == 8, "complete pinned locator set");
        var declared = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(101));
        var header = data[28..101];
        var unknown = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(24));
        Array.Clear(data);
        data = [];

        var volumes = new[] { 0u, 11u }.Select(pkg =>
        {
            var name = IndexLayout.VolumeName("BigFile_PC", pkg);
            var path = Path.Combine(directory, name);
            var info = provider.Capture(path);
            Require(info is { Exists: true, Reliable: true, Error: null }, "reliable selected volume");
            return new VolumeSource(pkg, name, path, info);
        }).ToArray();
        var snapshot = new ArchiveSnapshot(indexPath, IndexSha, IndexLayout.SupportedVersion, unknown, header,
            declared, rows.Values.ToArray(), volumes, stamp, SourceIdentity.PhysicalStamp(volumes), []);
        var revision = new SourceRevision(IndexSha, snapshot.PhysicalSourceStamp);
        var budget = new AssetMemoryBudget(192L << 20);
        var admission = new Admission();
        using var guard = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(admission.Admit);
        await using (var outer = ArchiveSourceSession.Acquire(snapshot, (n, category) => budget.Reserve(n, category)))
        {
            foreach (var c in Chapters)
            {
                // Independently preverify the four digests before allowing the production
                // parser to see any payload for this chapter. The second read is deliberate.
                string? content = null;
                foreach (var p in c.Pins)
                {
                    var volume = volumes.Single(v => v.Package == p.Package);
                    using var handle = SourceIdentity.OpenPinned(volume.FilePath);
                    SourceIdentity.EnsureUnchanged(provider, handle, volume.FilePath, volume.Stamp);
                    Require(IndexLayout.InBounds(p.Offset, p.Size, volume.Stamp.Length), "payload bounds");
                    var bytes = new byte[p.Size];
                    try
                    {
                        await Deviant.Archives.ArchiveReader.ReadExactlyAsync(handle, bytes, p.Offset, token);
                        Require(Convert.ToHexStringLower(SHA256.HashData(bytes)) == p.Sha, $"digest {p.Ordinal}");
                        if (p == c.Menu)
                        {
                            var chart = new FlowchartMenuReader().Read(bytes, token: token);
                            Require(chart.ChartIndex == 0 && chart.MenuName == $"MENU_FLOWCHART_{c.Code}.gfx",
                                "selected menu");
                            content = chart.ContentSha256;
                        }
                        SourceIdentity.EnsureUnchanged(provider, handle, volume.FilePath, volume.Stamp);
                    }
                    finally { Array.Clear(bytes); }
                }
                long generation = c.Menu.Ordinal;
                var request = new FlowchartEvidenceRequest(revision, generation, rows[c.Menu.Ordinal], c.Menu.Sha,
                    0, $"comData.menu_flowchart_{c.Code.ToLowerInvariant()}:Flowchart{c.Code}",
                    content ?? throw new InvalidDataException("Missing chart content hash."),
                    new(0xa89927c5a6b56861, c.Context), [rows[c.Gui.Ordinal], rows[c.Variables.Ordinal]],
                    [new(rows[c.Variables.Ordinal], rows[c.Script.Ordinal], 0)]);
                using var result = await FlowchartEvidenceReader.ReadAsync(snapshot, request, budget,
                    id => generation == id, token);
                var e = result.GetCurrent();
                Require(e.FromArchive && e.Revision == revision && e.Sources.Count == 4 &&
                    c.Pins.All(p => e.Sources.Count(s => s.Identity.Ordinal == p.Ordinal && s.Id == p.Id &&
                        s.Type == p.Type && s.Extent == new SourceExtent(rows[p.Ordinal].VolumeName, p.Offset, p.Size, p.Sha)) == 1),
                    "production provenance");
                Require(e.ActiveContainer.Variables.Count == c.VariableCount &&
                    e.ActiveContainer.Owner == new FlowchartVariableOwner(c.Active, "") &&
                    e.SavedReference.ObjectReference?.Target == new FlowchartVariableOwner(c.Saved, "") &&
                    e.MenuLink.Owner == request.GuiOwner && e.Scripts.Single().Declarations.Single().Owner.ObjectId == c.ScriptOwner,
                    "scoped bindings");
                if (c.Code == "07K")
                {
                    var writes = e.Accesses.Where(a => a.Operation == FlowchartVariableOperation.WriteInt).ToArray();
                    Require(writes.Length == 99 && writes.DistinctBy(a => a.VariableId).Count() == 75 &&
                        writes.Where(a => a.Match == Match.SelectedNode).DistinctBy(a => a.VariableId).Count() == 51 &&
                        writes.Where(a => a.Match == Match.ScriptOnly).DistinctBy(a => a.VariableId).Count() == 24,
                        "Fun Fair evidence counts");
                }
                else
                {
                    Require(e.Accesses.Any(a => a.NodeId == "31" && a.VariableId == Guid.Parse("396a8ace-91fb-48e1-ab6d-1d1a1ff3fc19")) &&
                        e.Accesses.Any(a => a.NodeId == "32" && a.VariableId == Guid.Parse("8bdff754-169d-43ee-88b3-ad141699d361")),
                        "Jericho magazine bindings");
                }
                Require(budget.UsedBytes is > 0 and <= 16L << 20, "compact retention");
                generation++;
                try { result.GetCurrent(); throw new InvalidDataException("Stale result accepted."); }
                catch (OperationCanceledException) { Require(budget.UsedBytes == 0, "stale release"); }
                Console.WriteLine($"PASS {c.Code} production acquisition, {e.Diagnostics.Count} diagnostics.");
            }
        }
        Require(admission.Complete && budget.UsedBytes == 0, "acquisition accounting");
        Console.WriteLine($"PASS {admission.Bytes} production bytes plus equal fixture preflight, peak admission {budget.PeakBytes}.");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException("Pinned acquisition: " + message);
    }
}
