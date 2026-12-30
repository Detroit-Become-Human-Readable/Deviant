using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Narrative;
using Op = Deviant.Formats.Narrative.FlowchartVariableOperation;
using Status = Deviant.Browser.FlowchartRelatedStatus;

internal static class RelatedEvidenceChecks
{
    private static readonly SourceRevision Revision = new("fixture", "volume");
    private static readonly FlowchartVariableOwner Owner = new(0xF000000000000023, "Case");
    private static readonly Guid Key = Guid.Parse("12345678-1111-4222-8333-123456789abc");
    private static readonly Guid Other = Guid.Parse("98765432-1111-4222-8333-987654321abc");

    private static FlowchartEvidenceSource Source(int n, uint type) =>
        new(new(Revision.IndexContentId, n), type, (uint)(100 + n), new("fixture.dat", n * 1024, 1024, new string('a', 64)));

    private static FlowchartVariableBinding Binding(FlowchartEvidenceSource group, Guid id, uint type,
        FlowchartVariableOwner? target = null) =>
        new("same name", id, 1, type, new(group.Identity, 120, 300), new(group.Identity, 130, 9),
            new(group.Identity, 180, 36), new(group.Identity, 300, 96),
            target is null ? null : new(target, new(group.Identity, 321, 8), new(group.Identity, 360, target.Context.Length)));

    private static FlowchartVariableContainer Container(FlowchartEvidenceSource source, FlowchartVariableOwner owner) =>
        new(source.Identity, Revision, source.Id, source.Extent, owner, new(source.Identity, 30, 8),
            new(source.Identity, 51, owner.Context.Length), new(source.Identity, 100, 420),
            [Binding(source, Key, 0x0773788C)]);

    private static FlowchartTypedLink Link(FlowchartEvidenceSource group, FlowchartEvidenceSource target,
        FlowchartVariableOwner owner) => new(group.Identity, owner, new(group.Identity, 20, 8),
            new(group.Identity, 54, 1), new(group.Identity, 65, 2), target.Identity);

    private static FlowchartChapterEvidence Document(int offset, bool write, bool supplemental = false)
    {
        var gui = Source(offset + 1, 19000);
        var menu = Source(offset + 2, 18002);
        var active = Source(offset + 3, 19000);
        var bundle = Source(offset + 4, 63);
        var script = supplemental ? Source(offset + 5, 19000) : active;
        var container = Container(active, new(9876, ""));
        var chunk = new Lua51EvidenceSource(bundle.Identity with { MemberPath = "script/chunk/1" }, Revision,
            new(bundle.Identity, 100, 800), new string('b', 64), [bundle.Extent]);
        Lua51Site Site(int pc) => new(chunk.Chunk with { MemberPath = "script/chunk/1/proto/0/2" },
            pc, new(bundle.Identity, 200 + pc * 4, 4));
        FlowchartAccessEvidence access = new(Site(8), write ? Op.WriteBool : Op.ReadBool, Owner,
            Key, null, write ? true : null, write ? [new(Site(3), "TEST", true, Site(2))] : [],
            FlowchartAccessMatch.OtherOwner, null);
        FlowchartNodeDispatch Branch(int pc, bool polarity) =>
            new(Site(pc), 1, polarity ? "blockA" : "blockB", "Run", [new(Site(9), "TEST", polarity, Site(8))]);
        return new(Revision, 4, false, Link(gui, menu, new(777, "gui-context")), menu.Extent.PayloadSha256!,
            0, "Synthetic", new string('c', 64), Binding(gui, Key, 0x050DC364, container.Owner),
            Binding(gui, Other, 0x050DC364, new(9999, "")), container,
            supplemental ? [menu, gui, active, bundle, script] : [menu, gui, active, bundle],
            [new(chunk, [Link(script, bundle, new(8765, ""))])], [access],
            write ? [] : [Branch(14, true), Branch(19, false)], []);
    }

    internal static void Run()
    {
        int passed = 0;
        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Related evidence: " + message);
            passed++;
        }
        void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { passed++; return; }
            throw new InvalidOperationException("Expected rejection of malformed or stale source");
        }
        var definition = Container(Source(1, 19000), Owner);
        var input = Document(10, false);
        var output = Document(20, true, supplemental: true);
        var read = input.Accesses.Single();
        var write = output.Accesses.Single();
        var script = output.Scripts.Single();
        var chunk = script.Chunk;
        var link = script.Declarations.Single();
        FlowchartRelatedEvidenceResult Join(params FlowchartChapterEvidence[] docs) =>
            FlowchartRelatedEvidenceReader.Read(Revision, Owner, Key, [definition], docs);
        FlowchartRelatedEvidenceResult WithWrite(FlowchartAccessEvidence access) =>
            Join(input, output with { Accesses = [access] });
        FlowchartRelatedEvidenceResult WithScript(FlowchartScriptSource source) =>
            Join(input, output with { Scripts = [source] });

        var result = Join(input, output);
        Check(result is { Status: Status.Matched, IsPartial: false, Reads.Count: 1, Writes.Count: 1 }, "static pair");
        Check(result.Variable?.Name == "same name" && result.VariableGroup?.Extent == definition.Source, "variable source");
        Check(result.OwnerExtent == definition.OwnerExtent && result.ContextExtent == definition.ContextExtent,
            "declaration owner and context provenance");
        Check(result.Reads[0].Access.Call == read.Call && result.Writes[0].Access.Call == write.Call &&
            result.Writes[0].Access.BooleanValue == true && result.Writes[0].Chunk.ChunkSha256 == chunk.ChunkSha256 &&
            result.Writes[0].Access.Guards.Single() == write.Guards.Single(), "sites, literal and caller guard");
        Check(result.Reads[0].GuardedDispatches is [{ Field: "blockA", Guards: [{ Required: true }] },
            { Field: "blockB", Guards: [{ Required: false }] }] &&
            result.Reads[0].GuardedDispatches.All(d => d.Guards.Single().DirectCallResult == read.Call),
            "both direct branch predicates preserved");
        Check(result.Reads[0].Chapter?.Menu.Identity == input.MenuLink.Target &&
            result.Writes[0].Chapter is null, "supplementary source cannot borrow the selected chapter");
        var combined = input with
        {
            Sources = [.. input.Sources, .. output.Sources.Where(s => s.Identity == link.Group || s.Identity == link.Target)],
            Scripts = [.. input.Scripts, script], Accesses = [write, read]
        };
        var sameInspection = Join(combined);
        Check(sameInspection is { Status: Status.Matched, Reads: [{ Chapter: not null }], Writes: [{ Chapter: null }] } &&
            sameInspection.Writes[0].Group.Identity == link.Group && sameInspection.Reads[0].GuardedDispatches.Count == 2,
            "independent auxiliary writer and selected update in one inspection");
        Check(Join(input, Document(20, true)).Writes.Single().Chapter?.Menu.Identity == output.MenuLink.Target,
            "independently bound second menu");
        Check(Join(input with { MenuSha256 = "" }, output).Reads.Single().Chapter is null, "unproved menu is optional");
        Check(Join(input).Status == Status.NoPairInScope && Join(output).Status == Status.NoPairInScope, "single-sided scope");
        Check(WithWrite(write with { Owner = Owner with { Context = "case" } }).Writes.Count == 0, "exact context");
        Check(WithWrite(write with { Owner = Owner with { ObjectId = 0x23 } }).Writes.Count == 0, "full-width object");
        Check(WithWrite(write with { VariableId = Other }).Writes.Count == 0, "same name cannot join different IDs");
        Check(WithWrite(write with { Operation = Op.WriteInt, IntegerValue = 1, BooleanValue = null }).Status ==
            Status.Unresolved, "type conflict");
        Check(WithWrite(write with { BooleanValue = null }).Writes.Count == 0, "unknown value");
        Check(WithWrite(write with { Match = FlowchartAccessMatch.AmbiguousNode }).Status == Status.Ambiguous,
            "ambiguous input");
        Check(WithWrite(write with { Match = FlowchartAccessMatch.IncompatibleValueType }).Writes.Count == 0,
            "invalid variable descriptor");
        Check(WithWrite(write with { BooleanValue = false }).Writes.Single().Access.BooleanValue == false,
            "literal false preserved");
        Check(Join(input, output, output).Writes.Count == 1, "same site deduplicated");
        var disguised = read.Call with { Prototype = read.Call.Prototype with { MemberPath = "script/chunk/1/proto/0/3" } };
        Check(Join(input with { Accesses = [read, write with { Call = disguised, Guards = [] }] }) is
            { Status: Status.Ambiguous, Reads.Count: 0, Writes.Count: 0 }, "one byte range cannot prove two sites");
        Check(WithWrite(write with { Match = FlowchartAccessMatch.SelectedNode, NodeId = "7" }).Writes.Count == 0,
            "foreign owner cannot claim a selected node");
        Check(WithWrite(write with { Match = (FlowchartAccessMatch)999 }).Writes.Count == 0, "unrecognized classification");
        Check(Join(input, output, output with { Accesses = [write with { BooleanValue = false }] }) is
            { Status: Status.Ambiguous, Writes.Count: 0 }, "contradictory literals at one site");
        Check(Join(input, output with { Accesses = [write, write with { VariableId = Other }] }).Status ==
            Status.Ambiguous, "two variable claims for one site");
        Check(WithScript(script with { Declarations = [link, link] }).Status == Status.Ambiguous, "duplicate declarations");
        Check(WithScript(script with { Declarations = [] }).Status == Status.Unresolved, "missing declaration");
        Check(WithScript(script with { Declarations = [link with { Target = input.MenuLink.Target }] }).Writes.Count == 0,
            "wrong bundle");
        Check(WithScript(script with { Chunk = chunk with { PhysicalSources = [] } }).Writes.Count == 0,
            "missing physical receipt");
        Check(WithScript(script with { Chunk = chunk with { ChunkSha256 = "unknown" } }).Writes.Count == 0,
            "unqualified chunk hash");
        Check(WithWrite(write with { Call = write.Call with { Prototype = write.Call.Prototype with
            { MemberPath = "script/chunk/10/proto/0" } } }).Writes.Count == 0, "chunk path prefix collision");
        Check(WithWrite(write with { Call = write.Call with { Extent = write.Call.Extent with { Offset = 900 } } })
            .Writes.Count == 0, "outside bytecode");
        Check(WithWrite(write with { Guards = [new(read.Call, "TEST", true, null)] }).Writes.Count == 0,
            "cross-prototype predicate refused");
        var branch = input.Dispatches[0];
        var guard = branch.Guards.Single();
        Check(Join(input with { Dispatches = [branch with { Guards = [guard with { DirectCallResult = write.Call }] }] },
            output).Reads.Single().GuardedDispatches.Count == 0, "foreign producer cannot guard local dispatch");
        Check(Join(input with { Dispatches = [branch with { Call = write.Call }] }, output) is
            { Status: Status.Matched, IsPartial: true, Reads: [{ GuardedDispatches.Count: 0 }] },
            "invalid optional guard leaves independent access");
        var issue = new Lua51OperandIssue(read.Call.Prototype, null, "Synthetic unsupported operation");
        Check(Join(input with { Diagnostics = [issue] }, output) is { Status: Status.Matched, IsPartial: true },
            "partial scan preserves exact static pairing");
        Check(Join(input with { Diagnostics = [issue] }).Status == Status.Unresolved, "partial is not absence");
        var boolean = definition.Variables.Single();
        FlowchartRelatedEvidenceResult Declared(params FlowchartVariableContainer[] containers) =>
            FlowchartRelatedEvidenceReader.Read(Revision, Owner, Key, containers, [input, output]);
        Check(Declared().Status == Status.Unresolved, "missing definition");
        Check(Declared(definition, definition).Status == Status.Ambiguous, "duplicate owner");
        Check(Declared(definition with { Variables = [boolean, boolean] }).Status == Status.Ambiguous, "duplicate GUID");
        Check(Declared(definition with { Variables = [boolean with { Id = Other }] }).Status == Status.Unresolved,
            "identical name without GUID");
        Check(Declared(definition with { Variables = [boolean with { ValueTypeHash = 123 }] }).Status == Status.Unresolved,
            "unknown native type");
        Check(Declared(definition with { Variables = [boolean with { IdExtent = boolean.IdExtent with { Length = 4 } }] })
            .Status == Status.Unresolved, "bad declaration extent");
        var intPair = FlowchartRelatedEvidenceReader.Read(Revision, Owner, Key,
            [definition with { Variables = [boolean with { ValueTypeHash = 0x073E7C12 }] }],
            [input with { Accesses = [read with { Operation = Op.ReadInt }] }, output with
                { Accesses = [write with { Operation = Op.WriteInt, BooleanValue = null, IntegerValue = -7 }] }]);
        Check(intPair.Status == Status.Matched && intPair.Writes.Single().Access.IntegerValue == -7, "typed integer pair");
        var stale = Revision with { PhysicalSourceStamp = "stale" };
        Reject(() => Declared(definition with { Revision = stale }));
        Reject(() => Join(input, output with { Revision = stale }));
        Reject(() => WithScript(script with { Chunk = chunk with { Revision = stale } }));
        Reject(() => Join(input, output with { Sources = [.. output.Sources, output.Sources[0] with { Id = 42 }] }));
        Reject(() => Join(Enumerable.Repeat(input, FlowchartRelatedEvidenceReader.MaximumInputs + 1).ToArray()));
        Reject(() => Join(input with { Accesses = Enumerable.Repeat(read,
            FlowchartRelatedEvidenceReader.MaximumObservations + 1).ToArray() }));
        try
        {
            FlowchartRelatedEvidenceReader.Read(Revision, Owner, Key, [definition], [input, output], new(true));
            throw new Exception("Cancelled join completed");
        }
        catch (OperationCanceledException) { passed++; }
        Console.WriteLine($"Passed {passed} synthetic related evidence checks.");
    }
}
