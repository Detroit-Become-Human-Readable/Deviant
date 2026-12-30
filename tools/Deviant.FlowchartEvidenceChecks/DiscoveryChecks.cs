using System.Security.Cryptography;
using System.Text;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using static Deviant.Browser.FlowchartEvidenceDiscovery;
using Status = Deviant.Browser.FlowchartDiscoveryStatus;

internal static partial class DiscoveryChecks
{
    private const ulong Gui = 0xCCCCDDDD00000001, Active = 0xA000000000000077, Saved = 0xA100000000000077;
    private const ulong Writer = 0xB000000000000022, Key = 0x8000000089ABCDEF, Other = 0x4000000089ABCDEF;
    private const string Variable = "bb20c151-9cb0-4490-999c-8c312fb0abcd";
    private static readonly SourceRevision Revision = new("test-index", "test-volume");

    private sealed class Source(Dictionary<long, byte[]> data) : IFlowchartDiscoverySource
    {
        public SourceRevision Revision { get; set; } = DiscoveryChecks.Revision;
        public bool Reliable { get; set; } = true;
        public bool Changed { get; set; }
        public bool Corrupt { get; set; }
        public bool Replaced { get; set; }
        public List<(long Ordinal, int Size)> Reads { get; } = [];
        public Action? AfterRead { get; set; }
        public void EnsureCurrent()
        {
            if (Changed) throw new InvalidDataException("Source changed");
        }

        public ValueTask<FlowchartEvidenceInput> ReadAsync(ResourceRecord row, int length, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var bytes = data[row.Ordinal][..length];
            if (Replaced && length > PrefixLength) bytes[1] ^= 1;
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Reads.Add((row.Ordinal, length));
            AfterRead?.Invoke();
            return ValueTask.FromResult(new FlowchartEvidenceInput(new(Revision.IndexContentId, row.Ordinal), Revision,
                new(row.VolumeName, row.Offset, length, Corrupt ? "bad" : hash), bytes));
        }
    }

    private sealed record Fixture(Source Source, FlowchartDiscoverySelection Selection);

    public static void Run()
    {
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            passed++;
        }
        var budget = new AssetMemoryBudget(FlowchartEvidenceReader.MaximumWorkingBytes);
        long current = 7;
        FlowchartDiscoveryResult Discover(Fixture f, CancellationToken token = default)
        {
            var result = DiscoverAsync(f.Selection, f.Source, budget, gen => gen == current, token).GetAwaiter().GetResult();
            Check(budget.UsedBytes == 0, "discovery released working admission");
            return result;
        }
        void Reject(Fixture f, string reason)
        {
            try { Discover(f); }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
            { Check(budget.UsedBytes == 0, "failed discovery release"); return; }
            throw new Exception("Accepted " + reason);
        }
        void Cancel(Fixture f, CancellationToken token = default)
        {
            try { Discover(f, token); }
            catch (OperationCanceledException) { Check(budget.UsedBytes == 0, "cancelled discovery release"); return; }
            throw new Exception("Published stale discovery");
        }

        var fixture = Build();
        var selection = fixture.Selection;
        Check(fixture.Source.Reads.Count == 0 && budget.PeakBytes == 0, "no work before explicit discovery");
        var d = Discover(fixture);
        Check(d.Status == Status.Matched && d.Request is { GuiOwner.ObjectId: Gui, GuiOwner.Context: "scope",
            Groups.Count: 2, Scripts: [{ Chunk: 1, ExpectedChunkKey: Key, Bundle.Id: 90 }] },
            "renamed groups, empty sibling before active writer");
        Check(d.Coverage is { Prefixes: 3, FullGroups: 3, Bundles: 1, Chunks: 2, IsPartial: false } &&
            fixture.Source.Reads.Count == selection.Groups.Count(g => g.StoredSize > PrefixLength) + 4 &&
            fixture.Source.Reads.All(x => x.Ordinal != 0 && x.Ordinal != 5) &&
            fixture.Source.Reads.Take(3).All(x => x.Size <= PrefixLength), "only declared bundle and group reads");
        var reversed = Build();
        var r = Discover(reversed with { Selection = reversed.Selection with {
            Groups = reversed.Selection.Groups.Reverse().ToArray(), Bundles = reversed.Selection.Bundles.Reverse().ToArray() } });
        Check(reversed.Source.Reads.SequenceEqual(fixture.Source.Reads) &&
            r.Request!.Scripts.Single() == d.Request!.Scripts.Single(), "candidate order independent");
        FlowchartEvidenceInput[] Inputs(Fixture f, FlowchartEvidenceRequest request) =>
            ((ResourceRecord[])[request.Menu, .. request.Groups, request.Scripts.Single().Bundle])
                .Select(row => f.Source.ReadAsync(row, (int)row.StoredSize, default).Result).ToArray();
        var request = d.Request!;
        var inputs = Inputs(fixture, request);
        using (var evidence = FlowchartEvidenceReader.ReadSupplied(request, inputs, budget, g => g == current))
        {
            var result = evidence.GetCurrent();
            Check(result.Discovery == d.Coverage && !result.IsPartial &&
                result.Accesses is [{ Match: FlowchartAccessMatch.SelectedNode, NodeId: "1", Owner.ObjectId: Active }],
                "discovered request survives full independent menu and script revalidation");
        }
        Check(budget.UsedBytes == 0, "released compact evidence");
        var altered = inputs[1].Bytes.ToArray();
        altered[^1] ^= 1;
        inputs[1] = inputs[1] with { Bytes = altered, Source = inputs[1].Source with
            { PayloadSha256 = Convert.ToHexStringLower(SHA256.HashData(altered)) } };
        try
        {
            using var unexpected = FlowchartEvidenceReader.ReadSupplied(request, inputs, budget, _ => true);
            throw new Exception("changed content accepted");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("Discovery source changed"))
        { Check(budget.UsedBytes == 0, "changed discovery pin rejected even with a fresh input hash"); }
        Check(Discover(Build(swap: true)).Request!.Scripts.Single().Chunk == 0, "key beats chunk order");
        Check(Discover(Build(twoWriters: true)).Status == Status.Ambiguous, "competing exact writers");
        Check(Discover(Build(duplicateKey: true)).Status == Status.Ambiguous, "duplicate chunk key");
        Check(Discover(Build(badKey: true)).Status == Status.Incomplete, "low bits are insufficient");
        Check(Discover(Build(wrongTag: true)).Status == Status.Incomplete, "wrong source owner");
        Check(Discover(Build(wrongWriter: true)).Request is null, "same GUID written in another owner");
        Check(Discover(Build(wrongScope: true)).Status == Status.Incomplete, "case sensitive scope");
        Check(Discover(Build(wrongMenu: true)).Status == Status.NoMatchInScope, "group name does not prove association");
        Check(Discover(Build(secondGui: true)).Status == Status.Ambiguous, "duplicate GUI association");
        Reject(Build(sameTarget: true), "owners coincide");
        var duplicate = Build();
        var dupSelection = duplicate.Selection with { Groups = [.. duplicate.Selection.Groups, duplicate.Selection.Groups[0]] };
        Check(Discover(duplicate with { Selection = dupSelection }).Status == Status.Ambiguous &&
            duplicate.Source.Reads.Count == 0, "duplicate rows before reads");
        var noBundles = Build();
        Check(Discover(noBundles with { Selection = noBundles.Selection with { Bundles = [] } }).Status == Status.Incomplete,
            "missing linked bundle never treated as absence");
        var many = Build();
        Check(Discover(many with { Selection = many.Selection with {
            Groups = Enumerable.Repeat(many.Selection.Groups[0], MaximumGroupRows + 1).ToArray() } }).Status == Status.Incomplete &&
            many.Source.Reads.Count == 0, "descriptor cap before reads");
        var crowded = Build(decoys: MaximumGroupBodies, preferred: true);
        var limited = Discover(crowded);
        Check(limited.Status == Status.Incomplete && limited.Request?.Discovery is { IsPartial: true, FullGroups: 96 },
            "priority only, partially covered match remains scoped");
        using (var result = FlowchartEvidenceReader.ReadSupplied(limited.Request!, Inputs(crowded, limited.Request!),
            budget, g => g == current))
            Check(result.GetCurrent().IsPartial, "scope limits remain visible after handoff");
        var missed = Discover(Build(decoys: MaximumGroupBodies));
        Check(missed.Status == Status.Incomplete && missed.Request is null && missed.Coverage.FullGroups == 96,
            "no false absence under body count cap");
        var prioritized = Build(decoys: 100, chapterHint: true);
        var scoped = Discover(prioritized);
        Check(scoped is { Status: Status.Incomplete, Request: not null, Coverage.FullGroups: 96 } &&
            prioritized.Source.Reads.Skip(102).Take(2).Select(r => r.Ordinal).SequenceEqual([3000L,3001L]),
            "selected GUI and its typed menu's companion precede generic group names");
        var unrelated = Enumerable.Range(0, 2500).Select(i => selection.Bundles[0] with
            { Ordinal = i + 5000, Id = (uint)i + 1000 }).ToArray();
        var manyScripts = Build();
        var catalog = manyScripts.Selection with { Bundles = [.. unrelated, .. selection.Bundles] };
        Check(Discover(manyScripts with { Selection = catalog }).Status == Status.Matched &&
            manyScripts.Source.Reads.Count(r => r.Ordinal == 4) == 1, "late script identity beyond row 2048");
        var conflicting = Build();
        var duplicateScript = selection.Bundles.Single(b => b.Id == 90) with { Ordinal = 9999 };
        Check(Discover(conflicting with { Selection = catalog with { Bundles = [.. catalog.Bundles, duplicateScript] } })
            .Status == Status.Ambiguous && conflicting.Source.Reads.All(r => r.Ordinal != 4),
            "late duplicate script refused before script reads");
        var large = Discover(Build(decoys: 6, padding: 870000));
        Check(large.Status == Status.Incomplete && large.Coverage.GroupBytes <= MaximumGroupBytes &&
            large.Coverage.FullGroups < large.Coverage.Prefixes, "4 MiB body cap");
        var corrupt = Build();
        corrupt.Source.Corrupt = true;
        Reject(corrupt, "digest");
        var replaced = Build();
        replaced.Source.Replaced = true;
        Reject(replaced, "prefix");
        var stale = Build();
        stale.Source.AfterRead = () => stale.Source.Changed = true;
        Reject(stale, "changed");
        var unsafeSource = Build();
        unsafeSource.Source.Reliable = false;
        Reject(unsafeSource, "unreliable");
        var foreign = Build();
        foreign.Source.Revision = new("another", "revision");
        Reject(foreign, "revision");
        using var cts = new CancellationTokenSource();
        var stop = Build();
        stop.Source.AfterRead = cts.Cancel;
        Cancel(stop, cts.Token);
        Check(stop.Source.Reads.Count == 1, "cancel after first descriptor");
        var superseded = Build();
        superseded.Source.AfterRead = () => current++;
        Cancel(superseded);
        Check(superseded.Source.Reads.Count == 1, "latest generation wins");
        current = 7;
        var tiny = new AssetMemoryBudget(1);
        var denied = Build();
        try
        {
            DiscoverAsync(denied.Selection, denied.Source, tiny, _ => true).GetAwaiter().GetResult();
            throw new Exception("Accepted tiny budget");
        }
        catch (ArchiveException ex) when (ex.Code == "AssetMemoryLimit")
        { Check(denied.Source.Reads.Count == 0 && tiny.UsedBytes == 0, "admission before I/O"); }
        Console.WriteLine($"Passed {passed} synthetic discovery checks.");
    }

    private static Fixture Build(bool swap = false, bool twoWriters = false, bool duplicateKey = false,
        bool badKey = false, bool wrongTag = false, bool wrongWriter = false, bool wrongScope = false,
        bool wrongMenu = false, bool secondGui = false, bool sameTarget = false, bool preferred = false,
        int decoys = 1, int padding = 0, bool chapterHint = false, string? service = null)
    {
        var data = new Dictionary<long, byte[]>();
        ResourceRecord Row(int ordinal, uint type, uint id, byte[] bytes)
        {
            data.Add(ordinal, bytes);
            return new(ordinal, type, 1, id, 0, ordinal * 2000000L, bytes.Length, 0, "fixture.dat");
        }
        var menu = Row(0, 18002, 50, Menu());
        var chart = new FlowchartMenuReader().Read(data[0]);
        var groups = new List<ResourceRecord>();
        for (int i = 0; i < decoys; i++)
        {
            byte[] decoy = secondGui ? GuiObject(i + 1, 50, false, false) :
                Object((ulong)i + 1, "", Obj(Int(0x4F8E898, 99)));
            groups.Add(Row(i + 10, 19000, (uint)i + 100, Group(preferred ? "Unrelated" : "Flow Charts GUI - misleading", padding, decoy)));
        }
        groups.Add(Row(3000, 19000, 60, Group(chapterHint ? "Flow Charts GUI - TEST" : preferred ? "Flow Charts GUI - X" : "Renamed",
            0, GuiObject(0, wrongMenu ? 51u : 50u, sameTarget, wrongScope))));
        var state = Object(Active, "", Variables(Field("item", Variable, Descriptor(0x5C83B5, 0x73E7C12))));
        var script = Object(Writer, "", Obj(Int(0x4F8E898, 0x264484), List(0x6CCD6A3,
            Property(0x0150D6D2, badKey ? 0x1000000089ABCDEF : Key), Property(0x0BBC95D2, Other))));
        groups.Add(Row(3001, 19000, 61, Group(chapterHint ? "Flow Charts Update - TEST" : preferred ? "Flow Charts Update - Y" : "Other", 0, script, state)));
        var first = Chunk(Other, twoWriters, Writer, Active);
        var last = Chunk(duplicateKey ? Other : Key, true, wrongTag ? Gui : Writer, wrongWriter ? Saved : Active, service);
        byte[] body = swap ? [.. last, .. first] : [.. first, .. last];
        var bundle = Row(4, 63, 90, [.. "QZIP\0SBCHK___"u8, .. U(1), .. U((uint)body.Length + 4), .. U(2), .. body]);
        var unrelated = Row(5, 63, 91, new byte[128]);
        return new(new(data), new(Revision, 7, menu, chart.InputSha256, 0, chart.ChapterClass, chart.ContentSha256,
            groups, [unrelated, bundle]));
    }

    private static byte[] Menu(string chapter = "TEST")
    {
        string name = $"MENU_FLOWCHART_{chapter}.gfx";
        const string xml = "<data><nodes><node id='1' type='action' variable='item' x='0' y='0' z='0'/></nodes><links/></data>";
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(new byte[]{16,0,46,0,1,1,1,7});
        foreach (var text in new[] {"comData.menu_flowchart_"+chapter.ToLowerInvariant(),"Flowchart"+chapter,"comLib.QD_LIB_FLOWCHART.data",
                     "FlowchartData","content",xml}) w.Write(text); // short UTF-8 strings with a 7-bit length
        w.Write(new byte[]{4,22,1,22,3,22,0,1,4,7,1,2,7,2,4,7,3,5});
        w.Write((byte)2); w.Write(0); w.Write(0);
        w.Write(new byte[]{0,1,1,2,0,0,0,0,1,0,0,1,0,2,1,0,1,12,
            0xd0,0x30,0xd0,0x49,0,0x5e,3,0x2c,6,0x68,3,0x47,0,0});
        var abc = stream.ToArray();
        byte[] gfx = [.. "GFX"u8, 21, .. U((uint)abc.Length+27), 8,0,0,0,1,0,
            .. BitConverter.GetBytes((ushort)((82 << 6) | 63)), .. U((uint)abc.Length+5),
            .. U(1),0,.. abc,0,0];
        static byte[] Text(string s) => [.. U((uint)s.Length), .. Encoding.ASCII.GetBytes(s)];
        byte[] body = [.. Text(name), .. Text("fixture"), .. BitConverter.GetBytes(1f), .. BitConverter.GetBytes(1f),
            1,.. U(18), .. Text(name), .. U((uint)gfx.Length), .. gfx];
        return [.. "COM_CONT"u8, .. U(6), .. U(4), .. new byte[20], .. "MENU_RES"u8, .. U(6), .. U((uint)body.Length), .. body];
    }

    private static byte[] Chunk(ulong key, bool write, ulong root, ulong owner, string? service = null)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        static uint Op(int op, int a, int b = 0, int c = 0) => (uint)(op | a << 6 | b << 23 | c << 14);
        void Text(string s) { w.Write(s.Length + 1); w.Write(Encoding.ASCII.GetBytes(s)); w.Write((byte)0); }
        w.Write(new byte[]{27,76,117,97,81,0,1,4,4,4,4,0});
        Text($"{{{root:x16}}}Same name"); w.Write(0); w.Write(0); w.Write(new byte[]{0,0,0,8});
        uint[] code = write ? [Op(5,0),Op(5,1,0,1),Op(6,1,1,258),Op(6,1,1,259),Op(1,2,0,4),
            Op(1,3,0,5),Op(1,4,0,6),Op(5,5,0,1),Op(6,5,5,263),Op(6,5,5,259),Op(28,0,6,1),Op(30,0,1)] :
            [Op(30,0,1)];
        if (service != null) code = [.. code[..^1],Op(5,0),Op(5,1,0,1),Op(6,1,1,264),Op(6,1,1,259),Op(1,2,0,9),
            Op(1,3,0,10),Op(28,0,4,1),Op(30,0,1)];
        w.Write(code.Length);
        foreach (var word in code) w.Write(word);
        object[] pool = ["CppCall","QDScript","GC_VARIABLE_CONTAINER","","SetVariableInt",Variable,2f,$"GO_{owner:x16}"];
        if (service != null) pool = [.. pool,"MESSAGE_SERVICE","DispatchMessage",service];
        w.Write(pool.Length);
        foreach (var item in pool)
            if (item is float number) { w.Write((byte)3); w.Write(number); }
            else { w.Write((byte)4); Text((string)item); }
        for (int i = 0; i < 4; i++) w.Write(0);
        return [.. BitConverter.GetBytes(key), .. U((uint)stream.Length), .. stream.ToArray(), .. U(0)];
    }

    private static byte[] Group(string name, int padding, params byte[][] objects)
    {
        var data = Obj(Text(0x54835, name), Text(0x123, new string('a', padding)), List(0x590BAE3, objects));
        return [.. "QZIP\0NOCHK___"u8,.. U(1),.. U((uint)data.Length + 6),0,0,.. U((uint)data.Length),.. data];
    }

    private static byte[] GuiObject(int offset, uint menu, bool sameTarget, bool wrongScope) =>
        Object(Gui + (ulong)offset, "scope", Variables(
            Field("live", "97e8c13f-1a67-4cca-a28e-20a454bc2099", Ref(Active, wrongScope ? "scope" : "")),
            Field("save", "adce7df3-647c-4753-9574-739247794719", Ref(sameTarget ? Active : Saved, ""))),
            Obj(Int(0x4F8E898, 0x3C9B9F4), List(0x8FD4173,
                Descriptor(0xCEE8A15, 0x106C5, Int(0x5C065, 18002), Int(0x4F4, menu)))));
    private static byte[] Property(uint role, ulong key, uint id = 90) => Descriptor(role, 0x04B4C942,
        List(0x6CCD6A3, Descriptor(0x0A71B4BD, 0x05142CAD, List(0x8FD4173,
            Descriptor(0x0585E36E, 0x106C5, Int(0x5C065, 63), Int(0x4F4, id)),
            Descriptor(0x0A3B80D4, 0x073E7CE4, Wide(0x5C83B5, key))))));
    private static byte[] Object(ulong id, string scope, params byte[][] components) =>
        Obj(Wide(0x4EBF4,id), Text(0xA65ACB4,scope), List(0x76023F3,components));
    private static byte[] Variables(params byte[][] entries) => Obj(Int(0x4F8E898,0x28D1A2),
        List(0x8FD4173, Descriptor(0x8F7EE43,0xEC5A5A9,List(0x489889,entries))));
    private static byte[] Field(string name, string key, byte[] value) => Obj(Int(0x69ED58,0x3A9E904),
        List(0x8FD4173, Descriptor(0x54835,0x48DDB57,Text(0x5C83B5,name)),
            Descriptor(0x4F4,0x48DDB57,Text(0x5C83B5,key)), value));
    private static byte[] Ref(ulong id, string scope) =>
        Descriptor(0x5C83B5,0x50DC364,Wide(0x90BADA4,id),Text(0xA65ACB4,scope));
    private static byte[] Descriptor(uint marker, uint type, params byte[][] fields) =>
        Obj([Int(0x69ED58,type),Int(0x4F8E898,marker),.. fields]);
    private static byte[] U(uint v) => BitConverter.GetBytes(v);
    private static byte[] Int(uint field, uint n) => [0xA1,.. U(field),.. U(n)];
    private static byte[] Wide(uint field, ulong n) => [0xB1,.. U(field),.. BitConverter.GetBytes(n)];
    private static byte[] Text(uint field, string s) => [0x83,.. U(field),.. U((uint)s.Length),.. Encoding.ASCII.GetBytes(s)];
    private static byte[] Obj(params byte[][] fields) => Container(0x88,0,fields);
    private static byte[] List(uint field, params byte[][] entries) => Container(0x89,field,entries);
    private static byte[] Container(byte tag, uint field, byte[][] children)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(tag); writer.Write(field); writer.Write((ushort)children.Length);
        int offset = 7 + 3 * children.Length;
        foreach (var child in children)
        {
            writer.Write((byte)(offset >> 16)); writer.Write((byte)(offset >> 8)); writer.Write((byte)offset);
            offset += child.Length;
        }
        foreach (var child in children) writer.Write(child);
        return output.ToArray();
    }
}
