using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Microsoft.Win32.SafeHandles;
using Match = Deviant.Browser.FlowchartAccessMatch;
using Op = Deviant.Formats.Narrative.FlowchartVariableOperation;

// Opt-in only. The fixture supplies authenticated bytes to the production detached reader.
// No archive discovery, player data, script execution or automatic handler resolution.
internal static class PinnedBrowserEvidenceChecks
{
    private const int IndexBytes = 10_465_049, PayloadBytes = 1_660_901;
    private const string IndexSha = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private sealed record Pin(int Ordinal, uint Type, uint Id, uint Package, int Offset, int Size, string Sha);
    private sealed record Chapter(string Code, string Context, ulong Active, ulong Saved, ulong ScriptOwner,
        string ScriptName, int VariableCount, Pin Menu, Pin Gui, Pin Variables, Pin Script)
    {
        public Pin[] Pins => [Menu, Gui, Variables, Script];
    }

    private static readonly Chapter[] Chapters =
    [
        new("07K", "961660e8-5056-4b12-a4b1-d9d47f253940", 0xcb7b9a539c805a61, 0x27f602bd27e120bd,
            0x516c2a3d2a00ba28, "FC Fun Fair - Update", 76,
            new(137591,18002,163,11,308615168,688536,"73441704557ee1dd1e90c9325417941a745ce6c6962a82da95f33291ecfc7ee4"),
            new(292,19000,7387,0,2007040,2694,"7ba3449c8c1db8bed8e5386fb633abf31bca6ad62fb466e2ec6add78d4a57d65"),
            new(256,19000,7449,0,1466368,24359,"d1b5298e6a0c99725c7a2e24ea2716e650c67e1875c3ff17f60454f35ebd7770"),
            new(137263,63,1097,11,275357696,97280,"1dfc4735f1e41c81b9f75b87449aa72424179c8362b56ca6767a809a2f632702")),
        new("05M", "2bea2270-d13e-4ed9-9ea3-20451407404d", 0x2bb2740687151e12, 0x6c036b0502231f71,
            0x2e60a21556b10d82, "FC Jericho - Update", 30,
            new(137593,18002,176,11,309434368,796661,"0f0324d0076d6369677418cae41f4abc95b8a782a7dce5e031575acf6a7839d6"),
            new(281,19000,7394,0,1961984,2692,"e372a2cf43222b1693bf8811c8e98995298bc9c73a291e087f28f659922ebbee"),
            new(245,19000,7443,0,1220608,11252,"6c935c8b93874b8bfad500a0f717c9392bd4f7b2c03170890c1e0397786a34c2"),
            new(137265,63,1099,11,275601408,37427,"0e562e6cbef4f769e7483b8d331df2c096fafae1b5195500ba3e9a00afc1cb69"))
    ];

    public static void Run(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var pins = Chapters.SelectMany(c => c.Pins).ToArray();
        Require(pins.Length == 8 && pins.DistinctBy(p => p.Ordinal).Count() == 8 &&
            pins.Sum(p => p.Size) == PayloadBytes, "fixture budget");
        using var index = Open(directory, "BigFile_PC.idx");
        Require(RandomAccess.GetLength(index) == IndexBytes, "index size");
        var data = ReadOnce(index, 0, IndexBytes, IndexSha, token);
        var rows = new Dictionary<int, ResourceRecord>();
        foreach (var p in pins)
        {
            var row = IndexLayout.ReadRecord(data.AsSpan(IndexLayout.HeaderLength + p.Ordinal * IndexLayout.RecordLength,
                IndexLayout.RecordLength), p.Ordinal, "BigFile_PC");
            Require(row.Type == p.Type && row.Id == p.Id && row.Package == p.Package &&
                row.Offset == p.Offset && row.StoredSize == p.Size, $"locator {p.Ordinal}");
            rows.Add(p.Ordinal, row);
        }
        Array.Clear(data);
        var revision = new SourceRevision(IndexSha, "selected-browser:" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(string.Concat(pins.Select(p => p.Sha))))));
        var budget = new AssetMemoryBudget(192L << 20);
        using var groups = Open(directory, "BigFile_PC.dat");
        using var menus = Open(directory, "BigFile_PC.d11");
        foreach (var chapter in Chapters)
        {
            var inputs = new List<FlowchartEvidenceInput>();
            var buffers = new List<byte[]>();
            try
            {
                foreach (var p in chapter.Pins)
                {
                    var row = rows[p.Ordinal];
                    var buffer = ReadOnce(p.Package == 0 ? groups : menus, p.Offset, p.Size, p.Sha, token);
                    buffers.Add(buffer);
                    inputs.Add(new(new(IndexSha, p.Ordinal), revision,
                        new(row.VolumeName, p.Offset, p.Size, p.Sha), buffer));
                }
                Console.WriteLine($"Verified {chapter.Code} four pinned resources, {chapter.Pins.Sum(p => p.Size)} bytes.");
                VerifyChapter(chapter, revision, rows, inputs, budget, token);
            }
            finally
            {
                foreach (var buffer in buffers) Array.Clear(buffer);
                Require(budget.UsedBytes == 0, "unreleased reservation");
            }
        }
        Console.WriteLine($"PASS ReadSupplied only, {IndexBytes + PayloadBytes} source bytes, peak admission {budget.PeakBytes}, retained after disposal {budget.UsedBytes}.");
    }

    private static void VerifyChapter(Chapter chapter, SourceRevision revision, Dictionary<int, ResourceRecord> rows,
        List<FlowchartEvidenceInput> inputs, AssetMemoryBudget budget, CancellationToken token)
    {
        var chart = new FlowchartMenuReader().Read(inputs[0].Bytes, token: token);
        Require(chart.MenuName == $"MENU_FLOWCHART_{chapter.Code}.gfx" && chart.ChartIndex == 0 &&
            chart.ChartCount == 1 && chart.InputSha256 == chapter.Menu.Sha &&
            chart.ChapterClass == $"comData.menu_flowchart_{chapter.Code.ToLowerInvariant()}:Flowchart{chapter.Code}",
            "chart selection");
        long generation = chapter.Menu.Ordinal;
        var request = new FlowchartEvidenceRequest(revision, generation, rows[chapter.Menu.Ordinal],
            chart.InputSha256, chart.ChartIndex, chart.ChapterClass, chart.ContentSha256,
            new(0xa89927c5a6b56861, chapter.Context), [rows[chapter.Gui.Ordinal], rows[chapter.Variables.Ordinal]],
            [new(rows[chapter.Variables.Ordinal], rows[chapter.Script.Ordinal], 0)]);
        bool Current(long id) => id == generation;
        try
        {
            using var unexpected = FlowchartEvidenceReader.ReadSupplied(request, inputs, budget, Current, new(true));
            throw new InvalidDataException("Accepted cancelled query.");
        }
        catch (OperationCanceledException) { Require(budget.UsedBytes == 0, "cancelled admission"); }

        using var result = FlowchartEvidenceReader.ReadSupplied(request, inputs, budget, Current, token);
        var evidence = result.GetCurrent();
        Require(!evidence.FromArchive && evidence.Revision == revision && evidence.ChartIndex == 0 &&
            evidence.ContentSha256 == chart.ContentSha256 && evidence.MenuSha256 == chart.InputSha256 &&
            evidence.Sources.Count == 4 && evidence.Sources.All(s => inputs.Count(i =>
                i.Identity == s.Identity && i.Source == s.Extent) == 1), "selected source identity");
        Require(evidence.MenuLink.Group.Ordinal == chapter.Gui.Ordinal &&
            evidence.MenuLink.Target.Ordinal == chapter.Menu.Ordinal && evidence.MenuLink.Owner == request.GuiOwner &&
            evidence.ActiveContainer.Identity.Ordinal == chapter.Variables.Ordinal &&
            evidence.ActiveContainer.Variables.Count == chapter.VariableCount &&
            evidence.ActiveContainer.Owner == new FlowchartVariableOwner(chapter.Active, "") &&
            evidence.ActiveReference.ObjectReference?.Target == evidence.ActiveContainer.Owner &&
            evidence.SavedReference.ObjectReference?.Target == new FlowchartVariableOwner(chapter.Saved, "") &&
            chapter.Active != chapter.Saved, "GUI scoped bindings");

        var script = evidence.Scripts.Single();
        Require(script.Chunk.Chunk == new ResourceIdentity(IndexSha, chapter.Script.Ordinal, "script/chunk/0") &&
            script.Declarations.Count > 0 && script.Declarations.All(d => d.Group.Ordinal == chapter.Variables.Ordinal &&
                d.Owner == new FlowchartVariableOwner(chapter.ScriptOwner, "") && d.Target.Ordinal == chapter.Script.Ordinal),
            "typed update reference");
        var span = script.Chunk.Input;
        var chunk = inputs[3].Bytes.Span.Slice(checked((int)span.Offset), checked((int)span.Length));
        var expected = Encoding.UTF8.GetBytes($"{{{chapter.ScriptOwner:x16}}}{chapter.ScriptName}\0");
        Require(chunk.Length >= 16 + expected.Length && BinaryPrimitives.ReadUInt32LittleEndian(chunk[12..]) == expected.Length &&
            chunk.Slice(16, expected.Length).SequenceEqual(expected), "Lua root");
        Require(budget.UsedBytes is > 0 and <= 16L << 20 && budget.PeakBytes <= 192L << 20, "admission limits");
        Console.WriteLine($"Verified {chapter.Code} bindings, {evidence.Accesses.Count} accesses, " +
            $"{evidence.Dispatches.Count} dispatches, {evidence.Diagnostics.Count} diagnostics, {budget.UsedBytes} retained bytes.");

        void Key(string id, string name, string node, int proto)
        {
            Guid variable = Guid.Parse(id);
            Require(evidence.ActiveContainer.Variables.Count(v => v.Name == name && v.Id == variable) == 1 &&
                evidence.Accesses.Count(a => a.Operation == Op.WriteInt && a.IntegerValue == 2 && a.VariableId == variable &&
                    a.Owner == evidence.ActiveContainer.Owner && a.Match == Match.SelectedNode && a.NodeId == node &&
                    a.Call.SiteMatches(proto, 10)) == 1, $"node {node} typed writer");
        }

        if (chapter.Code == "07K")
        {
            var writes = evidence.Accesses.Where(a => a.Operation == Op.WriteInt).ToArray();
            Require(writes.Length == 99 && writes.All(a => a.Owner == evidence.ActiveContainer.Owner) &&
                writes.Count(a => a.IntegerValue == 2) == 75 && writes.Count(a => a.IntegerValue == 1) == 24,
                "Fun Fair writer coverage");
            var distinct = writes.GroupBy(a => a.VariableId).ToArray();
            Require(distinct.Length == 75 && distinct.Count(g => g.All(a => a.Match == Match.SelectedNode &&
                a.NodeId != null) && g.Select(a => a.NodeId).Distinct().Count() == 1) == 51 &&
                distinct.Count(g => g.All(a => a.Match == Match.ScriptOnly && a.NodeId == null)) == 24 &&
                writes.Where(a => a.NodeId != null).Select(a => a.NodeId).Distinct().Count() == 51,
                "Fun Fair distinct node and script-only coverage");
            Key("ea1e0798-eecf-4dce-9a82-2a058a56fe66", "07K_huntersArrive", "54", 52);
            Key("e66915ab-0a8a-4b1c-9903-1e90fc5c56b9", "07K_attackThreaten", "46", 43);
            Console.WriteLine("PASS 99 writes, 75 IDs, 51 mapped, 24 script-only, nodes 54 and 46.");
        }
        else
        {
            Key("396a8ace-91fb-48e1-ab6d-1d1a1ff3fc19", "05M_magazine01", "31", 22);
            Key("8bdff754-169d-43ee-88b3-ad141699d361", "05M_magazine02", "32", 23);
            var read = evidence.Accesses.Single(a => a.Operation == Op.ReadBool && a.Call.SiteMatches(3, 9));
            Require(read.Owner == new FlowchartVariableOwner(0x15d77ed32e94a855, "") &&
                read.VariableId == Guid.Parse("16380b6e-3afd-4145-abef-9b5e264212ce") &&
                read.Match == Match.OtherOwner && read.NodeId == null, "independent Boolean read");
            foreach (var (pc, block, polarity) in new[] { (16, "SCRIPT_BLOCK_26", true), (22, "SCRIPT_BLOCK_27", false) })
            {
                var dispatch = evidence.Dispatches.Single(d => d.Call.SiteMatches(3, pc));
                Require(dispatch.Field == block && dispatch.Method == "Run" &&
                    dispatch.Guards is [{ Operation: "TEST", Site.Pc: 10 } guard] &&
                    guard.Required == polarity && guard.DirectCallResult == read.Call, $"guard PC {pc}");
            }
            Console.WriteLine("PASS magazine nodes 31 and 32, independent Boolean read and opposite dispatch guards.");
        }
        token.ThrowIfCancellationRequested();
        generation++;
        try { result.GetCurrent(); throw new InvalidDataException("Accepted stale generation."); }
        catch (OperationCanceledException) { Require(budget.UsedBytes == 0, "stale generation release"); }
    }

    private static bool SiteMatches(this Lua51Site site, int prototype, int pc) =>
        site.Pc == pc && site.Prototype.MemberPath == $"script/chunk/0/proto/0/0/{prototype}";

    private static SafeFileHandle Open(string directory, string name) =>
        File.OpenHandle(Path.Combine(directory, name), FileMode.Open, FileAccess.Read, FileShare.Read);

    private static byte[] ReadOnce(SafeFileHandle handle, int offset, int size, string digest, CancellationToken token)
    {
        var data = new byte[size];
        for (int at = 0; at < size;)
        {
            token.ThrowIfCancellationRequested();
            int n = RandomAccess.Read(handle, data.AsSpan(at), checked(offset + at));
            if (n == 0) throw new EndOfStreamException();
            at += n;
        }
        Require(Convert.ToHexStringLower(SHA256.HashData(data)) == digest, $"source digest at {offset}");
        return data;
    }

    private static void Require(bool ok, string check)
    {
        if (!ok) throw new InvalidDataException("Pinned Browser evidence mismatch: " + check);
    }
}
