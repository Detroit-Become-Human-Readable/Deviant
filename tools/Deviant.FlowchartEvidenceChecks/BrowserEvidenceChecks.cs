using System.Security.Cryptography;
using System.Text;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;

internal static class BrowserEvidenceChecks
{
    private const ulong Gui = 0x1000000000000001, Active = 0xf000000000000002,
        Saved = 0x9000000000000002, Handler = 0x2000000000000003;
    private const uint FirstRole = 0x0150D6D2, SecondRole = 0x0BBC95D2;
    private const ulong FirstChunk = 0xF000000012345678, SecondChunk = 0x2000000012345678;
    private const string Choice = "12345678-1234-4234-abcd-123456789012";
    private const string Extra = "12345678-1234-4234-abcd-123456789013";
    private const string Unknown = "12345678-1234-4234-abcd-123456789014";
    private static readonly SourceRevision Revision = new("fixture", "r1");
    private sealed record Fixture(FlowchartEvidenceRequest Request, FlowchartEvidenceInput[] Inputs);

    public static void Run()
    {
        var f = Build();
        var budget = new AssetMemoryBudget(FlowchartEvidenceReader.MaximumWorkingBytes);
        bool current = true;
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception(label);
            passed++;
        }
        FlowchartEvidenceResult Read(Fixture fixture, CancellationToken token = default) =>
            FlowchartEvidenceReader.ReadSupplied(fixture.Request, fixture.Inputs, budget,
                generation => current && generation == 4, token);
        void Reject(Fixture fixture, string reason)
        {
            try { using var ignored = Read(fixture); }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
            { Check(budget.UsedBytes == 0, "release after " + reason); return; }
            throw new Exception("Expected evidence rejection: " + reason);
        }

        var original = f.Inputs.Select(i => i.Bytes.ToArray()).ToArray();
        using (var result = Read(f))
        {
            var e = result.GetCurrent();
            Check(!e.FromArchive && !e.IsPartial && e.Revision == Revision && e.Generation == 4, "scope");
            Check(e.Sources.Count == 4 && e.MenuLink.Group.Ordinal == 1 && e.MenuLink.Target.Ordinal == 0 &&
                e.MenuLink.Owner == new FlowchartVariableOwner(Gui, "scope"), "GUI menu reference");
            Check(e.ActiveReference.ObjectReference?.Target == e.ActiveContainer.Owner &&
                e.SavedReference.ObjectReference?.Target == new FlowchartVariableOwner(Saved, ""), "distinct owners");
            Check(e.Scripts.Single().Declarations.Single().Owner.ObjectId == Handler &&
                e.Scripts.Single().Chunk.Chunk.MemberPath == "script/chunk/0", "typed script reference");
            Check(e.Accesses.Count == 2 && e.Accesses[0] is { Match: FlowchartAccessMatch.SelectedNode,
                NodeId: "1", IntegerValue: 2, Call.Pc: 10 } && e.Accesses[0].VariableId == Guid.Parse(Choice),
                "exact ID then case-insensitive node match");
            Check(e.Accesses[1] is { Match: FlowchartAccessMatch.ScriptOnly, NodeId: null, Call.Pc: 21 } &&
                e.Accesses[1].VariableId == Guid.Parse(Extra), "writer without menu node");
            Check(e.Accesses[0].Call.Prototype.MemberPath == "script/chunk/0/proto/0" &&
                e.Accesses[0].Call.Extent.Container.Ordinal == 3, "preserved call site");
            Check(budget.UsedBytes is > 0 and <= FlowchartEvidenceReader.MaximumRetainedBytes, "compact admission");
        }
        Check(budget.UsedBytes == 0 && original.Select((bytes, i) => bytes.SequenceEqual(f.Inputs[i].Bytes.ToArray())).All(b => b),
            "release and no mutations");
        using (var result = Read(Build(duplicateNode: true)))
            Check(result.GetCurrent().Accesses[0].Match == FlowchartAccessMatch.AmbiguousNode &&
                result.GetCurrent().IsPartial && result.GetCurrent().Accesses[0].NodeId is null, "duplicate node name");
        using (var result = Read(Build(unsupported: true)))
            Check(result.GetCurrent() is { IsPartial: true, Accesses.Count: 0, Diagnostics.Count: > 0 },
                "unsupported code never establishes absence");
        using (var result = Read(Build(otherContext: true)))
            Check(result.GetCurrent().Accesses.All(a => a.Match == FlowchartAccessMatch.OtherOwner && a.NodeId is null),
                "different context remains independent");
        using (var result = Read(Build(secondKey: Unknown)))
            Check(result.GetCurrent().Accesses[1].Match == FlowchartAccessMatch.UnknownVariable, "undeclared variable");
        using (var result = Read(Build(wrongType: true)))
            Check(result.GetCurrent().Accesses[0].Match == FlowchartAccessMatch.IncompatibleValueType, "wrong variable type");
        using (var result = Read(Build(dispatch: true)))
        {
            var evidence = result.GetCurrent();
            Check(evidence.Dispatches is [{ Parameter: 0, Field: "BLOCK", Method: "Run", Call.Pc: 5,
                Guards: [{ Required: true, Site.Pc: 0, DirectCallResult: null }] }] && evidence.Accesses.Count == 0,
                "literal guarded SELF dispatch, no inferred handler or writer");
        }
        using (var result = Read(Build(dispatch: false)))
            Check(result.GetCurrent().Dispatches.Count == 0, "method name without a qualified SELF receiver");
        var q = f.Request;
        Reject(f with { Request = q with { Revision = new("fixture", "r2") } }, "Foreign input");
        Reject(f with { Request = q with { MenuSha256 = q.ContentSha256 } }, "Chart or source");
        Reject(f with { Request = q with { ContentSha256 = q.MenuSha256 } }, "Chart or source");
        Reject(f with { Request = q with { ChapterClass = "Foreign" } }, "Chart or source");
        Reject(f with { Request = q with { ChartIndex = 8 } }, "Chart index");
        Reject(f with { Request = q with { GuiOwner = new(Gui, "Scope") } }, "GUI menu");
        Reject(f with { Request = q with { Groups = [.. q.Groups, q.Groups[0]] } }, "Duplicate candidate");
        Reject(f with { Request = q with { Groups = Enumerable.Repeat(q.Groups[0], 32).ToArray() } }, "count limit");
        var large = Enumerable.Range(3, 16).Select(i => q.Groups[0] with
            { Ordinal = i + 100, Id = (uint)i + 100, StoredSize = 1 << 20 });
        Reject(f with { Request = q with { Groups = [.. q.Groups, .. large] } }, "input limit");
        Reject(f with { Request = q with { Scripts = [q.Scripts[0] with { Chunk = -1 }] } }, "candidate");
        Reject(f with { Request = q with { Scripts = [q.Scripts[0] with { Chunk = 1 }] } }, "Missing selected script chunk");
        Reject(f with { Request = q with { Menu = q.Menu with { Offset = q.Groups[0].Offset } } }, "overlapping");
        Reject(f with { Inputs = [f.Inputs[0] with { Identity = new("other", 0) }, .. f.Inputs[1..]] }, "Foreign input");
        Reject(f with { Inputs = [f.Inputs[0] with { Source = f.Inputs[0].Source with { Offset = 5 } },
            .. f.Inputs[1..]] }, "Foreign input");
        Reject(f with { Inputs = [f.Inputs[0] with { Source = f.Inputs[0].Source with { PayloadSha256 = "bad" } },
            .. f.Inputs[1..]] }, "Digest mismatch");
        Reject(Build(menuId: 11), "GUI menu");
        Reject(Build(duplicateMenu: true), "GUI menu");
        Reject(Build(duplicateOwner: true), "Duplicate owner");
        Reject(Build(saved: Active), "owners coincide");
        Reject(Build(wrongActiveContext: true), "Undeclared variable owner");
        Reject(Build(scriptId: 81), "typed script link");
        Reject(Build(tag: Active), "typed script link");
        // Same bundle, same root tag, different matching high bits. Reverse the bundle order
        // so selecting by property ordinal or by the first type/id pair would be incorrect.
        var primary = ScriptProperty(FirstRole, ScriptResource(80), ScriptKey(FirstChunk));
        var secondary = ScriptProperty(SecondRole, ScriptKey(SecondChunk), ScriptResource(80));
        var paired = Build(scriptProperties: [primary, secondary], chunkKeys: [SecondChunk, FirstChunk]);
        long later;
        using (var result = Read(paired))
        {
            var script = result.GetCurrent().Scripts.Single();
            later = script.Declarations.Single().IdExtent.Offset;
            Check(script.Chunk.Chunk.MemberPath == "script/chunk/0", "second role selects first chunk");
        }
        using (var result = Read(paired with { Request = paired.Request with {
            Scripts = [paired.Request.Scripts[0] with { Chunk = 1 }] } }))
        {
            var script = result.GetCurrent().Scripts.Single();
            Check(script.Chunk.Chunk.MemberPath == "script/chunk/1" &&
                script.Declarations.Single().IdExtent.Offset < later, "first role selects second chunk by exact key");
        }
        Reject(Build(scriptProperties: [secondary]), "typed script link");
        Reject(Build(chunkKeys: [FirstChunk, FirstChunk]), "ambiguous script chunk key");
        Reject(Build(scriptProperties: [primary, primary]), "ambiguous script property role");
        Reject(Build(scriptProperties: [primary, ScriptProperty(SecondRole, ScriptResource(80), ScriptKey(FirstChunk))]),
            "ambiguous typed script link");
        Reject(Build(scriptProperties: [ScriptProperty(99, ScriptResource(80), ScriptKey(FirstChunk))]), "typed script link");
        Reject(Build(scriptProperties: [Obj(Int(0x4F8E898, FirstRole), Int(0x69ED58, 9))]), "script property type");
        Reject(Build(scriptProperties: [Descriptor(FirstRole, 0x04B4C942,
            List(0x8FD4173, ScriptResource(80), ScriptKey(FirstChunk)))]), "missing group field");
        Reject(Build(scriptProperties: [ScriptProperty(FirstRole, ScriptResource(80)),
            ScriptProperty(SecondRole, ScriptKey(FirstChunk))]), "script descriptor");
        Reject(Build(scriptProperties: [ScriptProperty(FirstRole, ScriptResource(80), ScriptResource(80),
            ScriptKey(FirstChunk))]), "script descriptor");
        Reject(Build(scriptProperties: [ScriptProperty(FirstRole, ScriptResource(80), ScriptKey(FirstChunk),
            ScriptKey(SecondChunk))]), "script descriptor");
        Reject(Build(scriptProperties: [ScriptProperty(FirstRole,
            Descriptor(0x0585E36E, 0x106C5, Int(0x5C065, 62), Int(0x4F4, 80)), ScriptKey(FirstChunk))]),
            "unexpected reference type");
        Reject(Build(scriptProperties: [ScriptProperty(FirstRole, ScriptResource(80),
            Descriptor(0x0A3B80D4, 0x073E7CE4, Int(0x5C83B5, 0x12345678)))]), "invalid script chunk key");
        Reject(Build(scriptProperties: [ScriptProperty(FirstRole, ScriptResource(80), ScriptKey(0))]), "invalid script chunk key");
        Reject(Build(scriptProperties: [ScriptProperty(FirstRole, ScriptResource(80),
            Descriptor(0x0A3B80D4, 9, Wide(0x5C83B5, FirstChunk)))]), "script descriptor");
        try { using var _ = Read(f, new(true)); throw new Exception("accepted cancellation"); }
        catch (OperationCanceledException) { Check(budget.UsedBytes == 0, "pre-cancelled"); }
        using (var stop = new CancellationTokenSource())
        {
            try
            {
                using var unexpected = FlowchartEvidenceReader.ReadSupplied(q, f.Inputs, budget,
                    _ => { stop.Cancel(); return true; }, stop.Token);
                throw new Exception("accepted late cancellation");
            }
            catch (OperationCanceledException) { Check(budget.UsedBytes == 0, "cancelled during request"); }
        }
        using (var result = Read(f))
        {
            current = false;
            try { result.GetCurrent(); throw new Exception("accepted stale result"); }
            catch (OperationCanceledException) { Check(budget.UsedBytes == 0, "stale result release"); }
        }
        current = true;
        int polls = 0;
        try
        {
            using var _ = FlowchartEvidenceReader.ReadSupplied(q, f.Inputs, budget, _ => ++polls == 1);
            throw new Exception("published stale result");
        }
        catch (OperationCanceledException) { Check(budget.UsedBytes == 0, "stale publication release"); }
        var tiny = new AssetMemoryBudget(1);
        try
        {
            using var _ = FlowchartEvidenceReader.ReadSupplied(q, f.Inputs, tiny, _ => true);
            throw new Exception("over budget");
        }
        catch (ArchiveException ex) when (ex.Code == "AssetMemoryLimit")
        { Check(tiny.UsedBytes == 0, "denied admission"); }

        // Exercise archive preflight with metadata alone. Empty paths must never be opened.
        ResourceRecord[] rows = [q.Menu, .. q.Groups, q.Scripts[0].Bundle];
        var stamp = new FileStamp(true, "synthetic", 65536, 0, 0, true);
        var snapshot = new ArchiveSnapshot("", "fixture", 18, 0, [], 4, rows,
            [new VolumeSource(0, "fixture.dat", "", stamp)], stamp, "r1", []);
        void RejectSnapshot(ArchiveSnapshot bad, string reason)
        {
            try
            {
                using var result = FlowchartEvidenceReader.ReadAsync(bad, q, budget, _ => true).GetAwaiter().GetResult();
                throw new Exception("Unexpected preflight success");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
            { Check(budget.UsedBytes == 0, "preflight " + reason); }
        }
        RejectSnapshot(snapshot with { PhysicalSourceStamp = "stale" }, "revision");
        RejectSnapshot(snapshot with { Records = [.. rows, q.Menu with { Ordinal = 50 }] }, "ambiguous");
        RejectSnapshot(snapshot with { Records = [.. rows, q.Menu with { Type = 12 }] }, "ambiguous");
        RejectSnapshot(snapshot with { Records = rows[..3] }, "missing resource");
        RejectSnapshot(snapshot with { Volumes = [] }, "volume");
        try
        {
            using var result = FlowchartEvidenceReader.ReadAsync(snapshot, q, tiny, _ => true).GetAwaiter().GetResult();
            throw new Exception("Unexpected archive admission");
        }
        catch (ArchiveException ex) when (ex.Code == "AssetMemoryLimit")
        { Check(tiny.UsedBytes == 0, "archive admission before opening sources"); }
        Console.WriteLine($"Passed {passed} synthetic Browser evidence checks.");
    }

    private static Fixture Build(uint menuId = 10, uint scriptId = 80, ulong tag = Handler, ulong saved = Saved,
        bool duplicateMenu = false, bool duplicateOwner = false, bool duplicateNode = false, bool otherContext = false,
        bool wrongActiveContext = false, bool unsupported = false, string secondKey = Extra, bool wrongType = false,
        bool? dispatch = null, byte[][]? scriptProperties = null, ulong[]? chunkKeys = null)
    {
        byte[] menuRef = Descriptor(0xCEE8A15, 0x106C5, Int(0x5C065, 18002), Int(0x4F4, menuId));
        var gui = Group(Object(Gui, "scope", Variables(
            Variable("Active", "97e8c13f-1a67-4cca-a28e-20a454bc2099", Reference(Active, wrongActiveContext ? "scope" : "")),
            Variable("Saved", "adce7df3-647c-4753-9574-739247794719", Reference(saved, ""))),
            Obj(Int(0x4F8E898, 0x3C9B9F4), List(0x8FD4173, duplicateMenu ? [menuRef, menuRef] : [menuRef]))));
        var owner = Object(Active, "", Variables(
            Variable("Key", Choice, Descriptor(0x5C83B5, wrongType ? 99u : 0x73E7C12u)),
            Variable("extra", Extra, Descriptor(0x5C83B5, 0x73E7C12))));
        scriptProperties ??= [ScriptProperty(FirstRole, ScriptResource(scriptId), ScriptKey(FirstChunk))];
        var stub = Object(Handler, "", Obj(Int(0x4F8E898, 0x264484), List(0x6CCD6A3, scriptProperties)));
        byte[][] bytes = [Menu(duplicateNode), gui, duplicateOwner ? Group(stub, owner, owner) : Group(stub, owner),
            Script(tag, otherContext, unsupported, secondKey, dispatch, chunkKeys ?? [FirstChunk])];
        var rows = bytes.Select((b, i) => new ResourceRecord(i, i == 0 ? 18002u : i == 3 ? 63u : 19000u,
            1, i == 3 ? 80u : (uint)i + 10, 0, i * 8192, b.Length, 0, "fixture.dat")).ToArray();
        var inputs = rows.Select((r, i) => new FlowchartEvidenceInput(new("fixture", i), Revision,
            new(r.VolumeName, r.Offset, r.StoredSize, Convert.ToHexStringLower(SHA256.HashData(bytes[i]))), bytes[i])).ToArray();
        var chart = new FlowchartMenuReader().Read(bytes[0]);
        return new(new(Revision, 4, rows[0], chart.InputSha256, 0, chart.ChapterClass, chart.ContentSha256,
            new(Gui, "scope"), [rows[1], rows[2]], [new(rows[2], rows[3], 0)]), inputs);
    }

    private static byte[] ScriptProperty(uint role, params byte[][] attributes) =>
        Descriptor(role, 0x04B4C942, List(0x6CCD6A3, Descriptor(0x0A71B4BD, 0x05142CAD, List(0x8FD4173, attributes))));
    private static byte[] ScriptResource(uint id) =>
        Descriptor(0x0585E36E, 0x106C5, Int(0x5C065, 63), Int(0x4F4, id));
    private static byte[] ScriptKey(ulong key) => Descriptor(0x0A3B80D4, 0x073E7CE4, Wide(0x5C83B5, key));

    private static byte[] Script(ulong tag, bool otherContext, bool unsupported, string key, bool? dispatch, ulong[] keys)
    {
        static uint Word(int op, int a, int b = 0, int c = 0) => (uint)(op | a << 6 | b << 23 | c << 14);
        static uint[] Write(int guid) =>
        [
            Word(5,0), Word(5,1,0,1), Word(6,1,1,258), Word(6,1,1,259), Word(1,2,0,4),
            Word(1,3,0,guid), Word(1,4,0,6), Word(5,5,0,1), Word(6,5,5,263), Word(6,5,5,264), Word(28,0,6,1)
        ];
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        void String(string value)
        {
            var content = Encoding.UTF8.GetBytes(value);
            w.Write(content.Length + 1); w.Write(content); w.Write((byte)0);
        }
        w.Write(new byte[] {27,76,117,97,81,0,1,4,4,4,4,0});
        String($"{{{tag:x16}}}Synthetic"); w.Write(0); w.Write(0); w.Write(new byte[]{0,1,0,8});
        uint[] code = [.. Write(5), .. Write(9), Word(30,0,1)];
        if (dispatch is { } self)
            code = [Word(26,0), 22u | (131075u << 14), Word(6,1,0,266), Word(6,1,1,267),
                Word(self ? 11 : 6,1,1,268), Word(28,1,2,1), Word(30,0,1)];
        if (unsupported) code[0] = 63;
        w.Write(code.Length);
        foreach (var op in code) w.Write(op);
        object[] pool = ["CppCall","QDScript","GC_VARIABLE_CONTAINER","","SetVariableInt",Choice,2f,
            $"GO_{Active:x16}",otherContext ? "elsewhere" : "",key,"nodes","BLOCK","Run"];
        w.Write(pool.Length);
        foreach (var k in pool)
            if (k is float number) { w.Write((byte)3); w.Write(number); }
            else { w.Write((byte)4); String((string)k); }
        for (int i = 0; i < 4; i++) w.Write(0);
        var lua = s.ToArray();
        byte[] Chunk(ulong k) => [.. BitConverter.GetBytes(k), .. U((uint)lua.Length), .. lua, .. U(0)];
        var chunks = keys.SelectMany(Chunk).ToArray();
        return [.. "QZIP\0SBCHK___"u8, .. U(1), .. U((uint)chunks.Length + 4), .. U((uint)keys.Length), .. chunks];
    }

    private static byte[] Menu(bool duplicate)
    {
        const string name = "MENU_FLOWCHART_TEST.gfx";
        string xml = "<data><nodes><node id='1' type='action' variable='KEY' x='0' y='0' z='0'/>" +
            (duplicate ? "<node id='2' type='event' variable='Key' x='1' y='1' z='1'/>" : "") +
            "</nodes><links/></data>";
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(new byte[]{16,0,46,0,1,1,1,7});
        foreach (var text in new[] {"comData.menu_flowchart_test","FlowchartTEST","comLib.QD_LIB_FLOWCHART.data",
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

    private static byte[] Group(params byte[][] objects)
    {
        var data = Obj(List(0x590BAE3, objects));
        return [.. "QZIP\0NOCHK___"u8,.. U(1),.. U((uint)data.Length + 6),0,0,.. U((uint)data.Length),.. data];
    }
    private static byte[] Object(ulong id, string scope, params byte[][] components) =>
        Obj(Wide(0x4EBF4,id), Text(0xA65ACB4,scope), List(0x76023F3,components));
    private static byte[] Variables(params byte[][] entries) => Obj(Int(0x4F8E898,0x28D1A2),
        List(0x8FD4173, Descriptor(0x8F7EE43,0xEC5A5A9,List(0x489889,entries))));
    private static byte[] Variable(string name, string key, byte[] value) => Obj(Int(0x69ED58,0x3A9E904),
        List(0x8FD4173, Descriptor(0x54835,0x48DDB57,Text(0x5C83B5,name)),
            Descriptor(0x4F4,0x48DDB57,Text(0x5C83B5,key)), value));
    private static byte[] Reference(ulong id, string scope) =>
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
