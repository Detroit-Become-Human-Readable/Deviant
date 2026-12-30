using Deviant.Assets;
using Deviant.Formats.Narrative;
using Kind = Deviant.Formats.Narrative.Lua51ValueKind;
using Value = Deviant.Formats.Narrative.Lua51Operand;

internal static class MessageEvidenceChecks
{
    internal static void Run()
    {
        var bundle = new ResourceIdentity("test", 17);
        var chunk = bundle with { MemberPath = "script/chunk/3" };
        var parent = chunk with { MemberPath = "script/chunk/3/proto/0" };
        var proto = parent with { MemberPath = parent.MemberPath + "/1" };
        var handler = parent with { MemberPath = parent.MemberPath + "/2" };
        var source = new Lua51EvidenceSource(chunk, new("test", "r1"), new(bundle, 40, 1500),
            new string('a', 64), [new("fixture.dat", 10, 2000, new string('b', 64))]);
        Lua51Site Site(int pc) => new(proto, pc, new(bundle, 400 + pc * 4, 4));
        Lua51Site Outer(int pc) => new(parent, pc, new(bundle, 100 + pc * 4, 4));
        Value Literal(string text) => new(Kind.String, Site(0), text, ConstantExtent: new(bundle, 900, 9));
        Value Reference(string name, string scope = "") => new(Kind.Index, Site(2),
            Input: new(Kind.Index, Site(1), Input: new(Kind.Global, Site(0), "QDScript"), Key: Literal(name)),
            Key: Literal(scope));
        Lua51CallSite Native(int pc, params Value[] args) =>
            new(Site(pc), new(Kind.Global, Site(0), "CppCall"), args, false, 1, []);
        Lua51CallSite Method(int pc, Value receiver, string name, params Value[] args) =>
            new(Site(pc), new(Kind.Index, Site(pc - 1), Input: receiver, Key: Literal(name)),
                [new(Kind.Transfer, Site(pc - 1), Input: receiver), .. args], false, 0, []);
        var table = new Value(Kind.Table, Outer(1));
        var init = new Lua51ClosureField(Outer(3), table, "__init_controller_instance__",
            new(Kind.Closure, Outer(2), Closure: proto), []);
        var callback = new Lua51ClosureField(Outer(5), table, "OnMessage",
            new(Kind.Closure, Outer(4), Closure: handler), []);
        var receiver = new Value(Kind.Parameter, Site(0), Bits: 1);
        var setup = Method(3, receiver, "SetMessage", Literal("TestSignal"));
        var guid = Guid.Parse("12345678-abcd-4321-8123-123456789abc");
        var getter = Native(6, Reference("GC_VARIABLE_CONTAINER"), Literal("GetVariableComInstance"),
            Literal(guid.ToString("D")), Reference("GO_f000000000000001", "local"));
        var getCI = Native(10, Reference("GO_0000000000000001"), Literal("GetCI"));
        var dispatch = Method(15, new(Kind.CallResult, Site(6)), "Dispatch",
            new Value(Kind.CallResult, Site(10)), Literal("TestSignal"));
        var service = Native(22, Reference("MESSAGE_SERVICE"), Literal("DispatchMessage"), Literal("TestSignal"));
        var input = new Lua51OperandEvidence(source, [setup, getter, getCI, dispatch, service],
            [init, callback], [new(proto, 40, "Unrelated unsupported control flow")]);
        var report = FlowchartEvidenceMessages.Read(input);
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            passed++;
        }
        Check(report.Source == source && report.Issues.Count == 1 && report.Sites.Count == 3, "source and issues");
        Check(report.Sites[0] is FlowchartListenerSetup listener && listener.OnMessage.Closure.Closure == handler &&
            listener.Call.Site == Site(3) && listener.Name == "TestSignal", "same-table listener");
        Check(report.Sites[1] is FlowchartInstanceDispatch send && send.Getter == getter.Site &&
            send.GetCI == getCI.Site && send.InstanceId == guid &&
            send.Container == new FlowchartVariableOwner(0xf000000000000001, "local") &&
            send.ObjectOperand == new FlowchartVariableOwner(1, ""), "exact instance dispatch");
        Check(report.Sites[2] is FlowchartServiceDispatch, "service distinct from instance");
        void Missing(Lua51OperandEvidence candidate, string label)
        {
            var actual = FlowchartEvidenceMessages.Read(candidate);
            Check(actual.Sites.Count == 2 && actual.Issues.Count > 1, label);
        }
        Missing(input with { ClosureFields = [init] }, "missing callback");
        Missing(input with { ClosureFields = [init, callback, callback] }, "duplicate callback");
        Missing(input with { ClosureFields = [init, callback with { Table = new(Kind.Table, Outer(7)) }] },
            "foreign table");
        Missing(input with { Calls = [Method(3, new(Kind.Parameter, Outer(1), Bits: 1), "SetMessage",
            Literal("TestSignal")), getter, getCI, dispatch, service] }, "foreign parameter");
        Missing(input with { ClosureFields = [init, callback with { Conditions = [new(Outer(0), "TEST",
            receiver, null, false)] }] }, "conditional callback assignment");
        Missing(input with { Calls = [setup, getter with { Arguments = [getter.Arguments[0], getter.Arguments[1],
            Literal(Guid.Empty.ToString()), getter.Arguments[3]] }, getCI, dispatch, service] }, "empty channel GUID");
        Missing(input with { Calls = [setup with { OpenArguments = true }, getter, getCI, dispatch, service] },
            "open arguments");
        Missing(input with { Calls = [setup, getCI, dispatch, service] }, "unknown producer");
        Missing(input with { Calls = [setup, getter, getter, getCI, dispatch, service] }, "ambiguous producer");
        Missing(input with { Calls = [setup, getter with { ResultCount = null }, getCI, dispatch, service] },
            "open results");
        Missing(input with { Calls = [setup, getter, getCI, dispatch with { Arguments =
            [receiver, dispatch.Arguments[1], dispatch.Arguments[2]] }, service] }, "unproven SELF");
        Missing(input with { Calls = [setup, getter, getCI, dispatch, Native(22, Reference("OTHER"),
            Literal("DispatchMessage"), Literal("TestSignal"))] }, "wrong service");
        Missing(input with { Calls = [setup, getter, Native(10, Reference("GO_1"), Literal("GetCI")), dispatch, service] },
            "narrow object identity");
        Missing(input with { Calls = [setup, getter, getCI, dispatch, service with { Arguments =
            [service.Arguments[0],service.Arguments[1],new(Kind.Unknown, Site(21))] }] }, "dynamic signal");
        try { FlowchartEvidenceMessages.Read(input, new(true)); throw new Exception("missed cancellation"); }
        catch (OperationCanceledException) { passed++; }
        Console.WriteLine($"Passed {passed} message evidence checks.");
    }
}

internal static partial class DiscoveryChecks
{
    private enum SceneProfile { None, Valid, Duplicate, MissingContext }

    private static void AddScene(List<(uint Type, uint Id, byte[] Bytes)> entries, SceneProfile profile)
    {
        byte[] Target(ulong id, string scope) => Obj(Wide(0x90BADA4, id), Text(0xA65ACB4, scope));
        byte[] target = Target(Writer, "");
        byte[][] items = profile switch
        {
            SceneProfile.Duplicate => [target, target],
            SceneProfile.MissingContext => [Obj(Wide(0x90BADA4, Writer))],
            _ => [target]
        };
        byte[] Context(params byte[][] references) =>
            List(0x8FD4173, Descriptor(0xE1D85A3, 0xD3BB509, List(0x489889, references)));
        byte[] Script(ulong key, uint bundle, params byte[][] refs) =>
            Obj(Int(0x4F8E898, 0x264484), Context(refs), List(0x6CCD6A3, Property(0x0150D6D2, key, bundle)));
        entries.Add((19000, 700, Group("_1201Z_SCENE", 0,
            Obj(Wide(0x4EBF4, 401), Text(0x5278BC, "<invalid/>"), List(0x76023F3, Script(Key, 92, items))),
            Object(402, "", Script(Other, 92, target)),
            Object(403, "", Script(123, 92, target)), // same key, different Lua root
            Object(404, "", Script(Key, 93, Target(Writer, "elsewhere"))),
            Object(405, "", Script(Key, 93, Target(Writer & uint.MaxValue, ""))),
            Object(406, "", Obj(Int(0x4F8E898, 0x264484), Context(target)), Script(Key, 93)))));
        entries.Add((19000, 701, Group("_1201Y_SCENE", 0, Object(407, "", Script(Key, 93, target)))));
        byte[] body = [.. Chunk(Other, false, 402, 0, "<invalid/>"), .. Chunk(Key, false, 401, 0, "Signal"),
            .. Chunk(123, false, 400, 0, "Another")];
        entries.Add((63, 92, [.. "QZIP\0SBCHK___"u8, .. U(1), .. U((uint)body.Length + 4), .. U(3), .. body]));
        entries.Add((63, 93, [0]));
    }
}
