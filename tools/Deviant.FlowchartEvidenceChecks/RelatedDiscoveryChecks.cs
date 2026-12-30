using System.Text;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using State = Deviant.Browser.FlowchartRelatedStatus;

internal static partial class DiscoveryChecks
{
    private const ulong External = 0xB4455111000000AA, Supplemental = 0xF001001100000012;
    private const string OtherKey = "10000000-2222-4444-8888-000000000000";

    public static void RunRelatedDiscovery()
    {
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("Related discovery: " + label);
            passed++;
        }
        using var forbidden = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_, _) =>
            throw new Exception("Unexpected disk read in in-memory discovery."));
        var budget = new AssetMemoryBudget(192L << 20);
        var fixture = Build(decoys: 0);
        var sel = fixture.Selection;
        var rows = new List<ResourceRecord>();
        var bytes = new Dictionary<long, byte[]>();
        ResourceRecord Add(long ordinal, uint type, uint id, byte[] data)
        {
            var row = new ResourceRecord(ordinal, type, 1, id, 0, 2000000 * ordinal, data.Length, 0, "fixture.dat");
            rows.Add(row); bytes.Add(ordinal, data); return row;
        }

        foreach (var row in sel.Groups.Prepend(sel.Menu))
            Add(row.Ordinal, row.Type, row.Id, fixture.Source.ReadAsync(row, (int)row.StoredSize, default)
                .Result.Bytes.ToArray());
        var baseline = Add(4, 63, 90, RelatedBundle(Writer, Key, read: true));
        var selected = new FlowchartEvidenceRequest(Revision, 7, sel.Menu, sel.MenuSha256, 0,
            sel.ChapterClass, sel.ContentSha256, new(Gui, "scope"), sel.Groups, [new(sel.Groups[1], baseline, 0)]);
        var initial = new Source(bytes);
        bool stillOpen = true;
        using var chapter = FlowchartEvidenceReader.ReadSupplied(selected,
            rows.Select(r => initial.ReadAsync(r, (int)r.StoredSize, default).Result).ToArray(), budget, _ => stillOpen);
        var seed = chapter.GetCurrent().Accesses.Single().Call;
        long prior = budget.UsedBytes;
        Check(chapter.GetCurrent().Dispatches.Count == 2 && prior > 0, "base read and guarded dispatches");

        var declaration = Add(10, 19000, 101, RelatedVariables());
        var scriptGroup = Add(11, 19000, 102, RelatedGroup(91, Supplemental, Key));
        var script = Add(12, 63, 91, RelatedBundle(Supplemental, Key, read: false));
        var unused = Add(13, 63, 92, new byte[10]);
        long current = 10;
        FlowchartRelatedInspection Search(Source source, IReadOnlyList<ResourceRecord>? catalog = null,
            Lua51Site? site = null, CancellationToken token = default, AssetMemoryBudget? memory = null) =>
            FlowchartRelatedEvidenceDiscovery.DiscoverAsync(chapter, site ?? seed, catalog ?? rows, source,
                10, memory ?? budget, id => Interlocked.Read(ref current) == id, token).GetAwaiter().GetResult();
        void Rejected(Source source, string reason, IReadOnlyList<ResourceRecord>? catalog = null, Lua51Site? site = null)
        {
            try { using var unexpected = Search(source, catalog, site); }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
            { Check(budget.UsedBytes == prior, "released after " + reason); return; }
            throw new Exception("Expected rejection: " + reason);
        }
        var src = new Source(bytes);
        using (var result = Search(src))
        {
            var info = result.GetCurrent();
            Check(info.Status == State.Matched && !info.IsPartial && info.SelectedAccess == seed, "selected site matched");
            Check(info is { Coverage: { ReusedResources: 4, CandidateGroups: 2, FullGroups: 2, Bundles: 1, Chunks: 1 },
                Reads.Count: 1, Writes.Count: 1, Sources.Count: 7 }, "bounded receipts and coverage");
            Check(info.Reads.Single() is { Chapter: not null, GuardedDispatches: [
                { Guards: [{ Required: true }] }, { Guards: [{ Required: false }] }] }, "preserved direct read predicates");
            Check(info.Writes.Single() is { Access.BooleanValue: true, Chapter: null, Bundle.Id: 91, Group.Id: 102 },
                "independent exact write, no inherited chapter");
            Check(info.SupplementalChunks is [{ Key: Key, DeclarationKeyExtent.Length: 8, BundleKeyExtent.Length: 8,
                Chunk.Chunk.MemberPath: "script/chunk/0" }], "full-width key proof");
            Check(info.Variable?.Id == Guid.Parse(Variable) && info.VariableGroup?.Id == declaration.Id &&
                info.Owner == new FlowchartVariableOwner(External, ""), "exact cross-group declaration");
            Check(src.Reads.Count == 5 && src.Reads.All(r => r.Ordinal is 10 or 11 or 12) &&
                src.Reads.Count(r => r.Ordinal == 12) == 1, "no baseline reads, no unrelated script");
            Check(budget.UsedBytes > prior && budget.UsedBytes - prior <= 8 << 20, "bounded retained result");
        }
        Check(budget.UsedBytes == prior && chapter.GetCurrent().Accesses.Count == 1, "chapter survives disposal");

        var absent = new Source(bytes);
        Rejected(absent, "selected access", site: seed with { Pc = seed.Pc + 1 });
        Check(absent.Reads.Count == 0, "foreign PC rejected before reads");
        Rejected(new Source(bytes), "selected access", site: seed with { Extent = seed.Extent with { Offset = 0 } });
        Rejected(new Source(bytes), "incomplete chapter", rows.Skip(1).ToArray());
        Rejected(new Source(bytes) { Corrupt = true }, "digest");
        Rejected(new Source(bytes) { Replaced = true }, "prefix");
        Rejected(new Source(bytes) { Reliable = false }, "unreliable");
        Rejected(new Source(bytes) { Revision = new("another", "source") }, "revision");
        Rejected(new Source(bytes) { Changed = true }, "changed");
        var alternate = new Dictionary<long, byte[]>(bytes);
        ResourceRecord[] Replace(ResourceRecord row, byte[] value)
        {
            alternate[row.Ordinal] = value;
            return rows.Select(r => r == row ? r with { StoredSize = value.Length } : r).ToArray();
        }
        const uint firstRole = 0x0150D6D2, secondRole = 0x0BBC95D2;
        byte[] Slot(uint role, params byte[][] fields) =>
            Descriptor(role, 0x04B4C942, List(0x6CCD6A3,
                Descriptor(0x0A71B4BD, 0x05142CAD, Wide(0x4EBF4, 80), List(0x8FD4173, fields))));
        byte[] Resource(params byte[][] payload) =>
            Descriptor(0x0585E36E, 0x106C5, [Wide(0x4EBF4, 81), .. payload]);
        byte[] KeyField(params byte[][] payload) =>
            Descriptor(0x0A3B80D4, 0x073E7CE4, [Wide(0x4EBF4, 82), .. payload]);
        byte[] Context(params byte[][] slots) => Obj(Int(0x4F8E898, 0x264484), List(0x6CCD6A3, slots));
        byte[] OptionalGroup(params byte[][] slots) => Group("Optional", 0, Object(Supplemental, "", Context(slots)));
        var emptyA = Slot(firstRole, Resource(), KeyField());
        var emptyB = Slot(secondRole, Resource(), KeyField());
        var assigned = Slot(firstRole, Resource(Int(0x5C065, 63), Int(0x4F4, 91)), KeyField(Wide(0x5C83B5, Key)));
        var ownerWithEmptySlots = Group("Game Variable CrossScenes", 0, Object(External, "",
            Variables(Field("GM 9908ZHighwaySeen", Variable, Descriptor(0x5C83B5, 0x0773788C))),
            Context(emptyA, emptyB)));
        var ownerRows = Replace(declaration, ownerWithEmptySlots);
        var emptySource = new Source(alternate);
        using (var result = Search(emptySource, ownerRows))
        {
            var evidence = result.GetCurrent();
            Check(evidence is { Status: State.Matched, IsPartial: true, Writes.Count: 1, SupplementalChunks.Count: 1 },
                "unassigned declaration slots preserve a separate writer");
            Check(evidence.Issues.Count(i => i.Reason.Contains("Unassigned script slot")) == 2 &&
                emptySource.Reads.Count(r => r.Ordinal == script.Ordinal) == 1,
                "two explicit diagnostics and no empty-slot bundle reads");
        }
        alternate[declaration.Ordinal] = bytes[declaration.Ordinal];
        foreach (var group in new[] { OptionalGroup(emptyB, assigned), OptionalGroup(assigned, emptyB) })
        {
            var siblings = Replace(scriptGroup, group);
            using var inspection = Search(new Source(alternate), siblings);
            var result = inspection.GetCurrent();
            Check(result is { Status: State.Matched, IsPartial: true, SupplementalChunks: [{ Key: Key }] } &&
                result.Issues.Count(i => i.Reason.Contains("Unassigned script slot")) == 1,
                "only the empty sibling is omitted in either order");
        }
        var noLinks = Replace(scriptGroup, OptionalGroup(emptyA, emptyB));
        var noBundle = new Source(alternate);
        using (var inspection = Search(noBundle, noLinks))
            Check(inspection.GetCurrent() is { Status: State.Unresolved, IsPartial: true, Writes.Count: 0 } &&
                noBundle.Reads.All(r => r.Ordinal != script.Ordinal), "empty pair never creates a reference");

        void RejectSlot(byte[] group, string diagnostic)
        {
            var values = Replace(scriptGroup, group);
            var malformed = new Source(alternate);
            Rejected(malformed, diagnostic, values);
            Check(malformed.Reads.All(r => r.Ordinal != script.Ordinal), "reject malformed slot before bundle read");
        }
        RejectSlot(OptionalGroup(Slot(firstRole, Resource(Int(0x5C065, 63), Int(0x4F4, 91)), KeyField())),
            "missing group field");
        RejectSlot(OptionalGroup(Slot(firstRole, Resource(Int(0x5C065, 63)), KeyField())), "missing group field");
        RejectSlot(OptionalGroup(Slot(firstRole, Resource(Int(0x4F4, 0)), KeyField())), "missing group field");
        RejectSlot(OptionalGroup(Slot(firstRole, Resource(), KeyField(Wide(0x5C83B5, Key)))), "missing group field");
        RejectSlot(OptionalGroup(Slot(firstRole, Resource(), KeyField(Wide(0x5C83B5, 0)))), "invalid script chunk key");
        RejectSlot(OptionalGroup(Slot(firstRole, Resource(), Descriptor(0x0A3B80D4, 0x073E7CE4))),
            "missing group field");
        RejectSlot(OptionalGroup(Slot(firstRole, Resource(), KeyField(), KeyField())), "ambiguous script descriptor");
        RejectSlot(OptionalGroup(emptyA, assigned), "ambiguous script property role");
        alternate[scriptGroup.Ordinal] = bytes[scriptGroup.Ordinal];

        // The original explicit chapter path must still require every selected slot to be assigned.
        var strictBytes = Group("Selected", 0,
            Object(Active, "", Variables(Field("item", Variable, Descriptor(0x5C83B5, 0x73E7C12)))),
            Object(Writer, "", Context(Slot(firstRole, Resource(Int(0x5C065, 63), Int(0x4F4, 90)),
                KeyField(Wide(0x5C83B5, Key))), emptyB)));
        var strictGroup = sel.Groups[1] with { StoredSize = strictBytes.Length };
        var strictRequest = selected with { Groups = [sel.Groups[0], strictGroup], Scripts = [new(strictGroup, baseline, 0)] };
        var strictSource = new Source(new(bytes) { [strictGroup.Ordinal] = strictBytes });
        ResourceRecord[] strictRows = [selected.Menu, sel.Groups[0], strictGroup, baseline];
        var strictBudget = new AssetMemoryBudget();
        try
        {
            using var unexpected = FlowchartEvidenceReader.ReadSupplied(strictRequest,
                strictRows.Select(r => strictSource.ReadAsync(r, (int)r.StoredSize, default).Result).ToArray(),
                strictBudget, _ => true);
            throw new Exception("strict reader accepted unassigned sibling");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("Missing group field"))
        { Check(strictBudget.UsedBytes == 0, "strict chapter path unchanged"); }

        void Unqualified(ResourceRecord row, byte[] value, string label)
        {
            var changed = Replace(row, value);
            using var inspection = Search(new Source(alternate), changed);
            var result = inspection.GetCurrent();
            Check(result.Status != State.Matched && result.Writes.Count == 0, label);
            alternate[row.Ordinal] = bytes[row.Ordinal];
        }
        Unqualified(scriptGroup, RelatedGroup(91, Supplemental, Other), "same low bits, wrong key");
        Unqualified(script, RelatedBundle(Writer, Key, false), "wrong script root");
        Unqualified(script, RelatedBundle(Supplemental, Key, false, owner: External + 1), "wrong owner");
        Unqualified(script, RelatedBundle(Supplemental, Key, false, keyId: OtherKey), "wrong variable ID");
        Unqualified(script, RelatedBundle(Supplemental, Key, false, context: "scope"), "wrong context");
        Unqualified(script, RelatedBundle(Supplemental, Key, false, integer: true), "incompatible write type");
        Unqualified(script, RelatedBundle(Supplemental, Key, false, unsupported: true), "unsupported code unresolved");
        Unqualified(script, RelatedBundle(Supplemental, Key, false, duplicate: true), "duplicate bundle key");
        Unqualified(declaration, RelatedVariables("scope"), "no local declaration");
        var duplicateScript = new Source(bytes);
        using (var inspection = Search(duplicateScript, [.. rows, script with { Ordinal = 99 }]))
            Check(inspection.GetCurrent().Status == State.Ambiguous && duplicateScript.Reads.All(x => x.Ordinal != 12),
                "duplicate typed identity before bundle read");
        var duplicateOwner = new Source(new(bytes) { [99] = bytes[10] });
        using (var inspection = Search(duplicateOwner, [.. rows, declaration with { Id = 97, Ordinal = 99, Offset = 198000000 }]))
            Check(inspection.GetCurrent() is { Status: State.Ambiguous, Reads.Count: 0, Writes.Count: 0,
                SupplementalChunks.Count: 0 } && duplicateOwner.Reads.All(x => x.Ordinal != 12),
                "duplicate declaration refused");
        var missing = new Source(bytes);
        using (var inspection = Search(missing, rows.Where(r => r != script).ToArray()))
            Check(inspection.GetCurrent() is { Status: State.Unresolved, IsPartial: true }, "missing bundle partial");
        var shuffled = new Source(bytes);
        using (var inspection = Search(shuffled, rows.AsEnumerable().Reverse().ToArray()))
            Check(inspection.GetCurrent().Status == State.Matched && shuffled.Reads.SequenceEqual(src.Reads),
                "deterministic across input order");
        var excess = new Source(bytes);
        using (var inspection = Search(excess, [.. rows, .. Enumerable.Repeat(declaration, 2048)]))
            Check(inspection.GetCurrent() is { IsPartial: true, Coverage.Prefixes: 0 } && excess.Reads.Count == 0,
                "descriptor cap before reads");
        var busy = new Source(bytes);
        using (var inspection = Search(busy))
        {
            current++;
            try { inspection.GetCurrent(); throw new Exception("stale read"); }
            catch (OperationCanceledException) { Check(budget.UsedBytes == prior, "stale publication release"); }
        }
        current = 10;
        var expired = new Source(bytes);
        using (var inspected = Search(expired))
        {
            expired.Changed = true;
            try { inspected.GetCurrent(); throw new Exception("retained changed source"); }
            catch (InvalidDataException) { Check(budget.UsedBytes == prior, "expired source releases supplemental lease"); }
        }
        using var stop = new CancellationTokenSource();
        var cancel = new Source(bytes) { AfterRead = stop.Cancel };
        try { using var unexpected = Search(cancel, token: stop.Token); throw new Exception("missed cancellation"); }
        catch (OperationCanceledException) { Check(budget.UsedBytes == prior && cancel.Reads.Count == 1, "cancel release"); }
        var superseded = new Source(bytes) { AfterRead = () => current++ };
        try { using var unexpected = Search(superseded); throw new Exception("missed generation"); }
        catch (OperationCanceledException) { Check(budget.UsedBytes == prior && superseded.Reads.Count == 1, "generation release"); }
        current = 10;
        var tiny = new AssetMemoryBudget(1);
        try { using var unexpected = Search(new Source(bytes), memory: tiny); throw new Exception("missed budget"); }
        catch (ArchiveException ex) when (ex.Code == "AssetMemoryLimit") { Check(tiny.UsedBytes == 0, "budget denied"); }

        // In-memory catalog stress cases. No file-system or game lookup.
        var fillers = new List<ResourceRecord>();
        for (int n = 0; n < 50; n++)
        {
            byte[] empty = Group("Unrelated", 0, Object((ulong)(700 + n), ""));
            fillers.Add(declaration with { Ordinal = 100 + n, Offset = (100L + n) * 2000000,
                Id = (uint)(700 + n), StoredSize = empty.Length });
            bytes[100 + n] = empty;
        }
        using (var result = Search(new Source(bytes), [.. rows, .. fillers]))
            Check(result.GetCurrent() is { Status: State.Matched, IsPartial: true, Coverage.FullGroups: 48 },
                "group count cap preserves partial coverage");
        var boundary = fillers[0] with { StoredSize = 1 << 20 };
        byte[] Boundary(int padding) => Group("Boundary", padding, Object(700, ""));
        bytes[boundary.Ordinal] = Boundary((1 << 20) - Boundary(0).Length);
        var exactSize = new Source(bytes);
        using (var result = Search(exactSize, [.. rows, boundary]))
            Check(result.GetCurrent() is { Status: State.Matched, IsPartial: false, Coverage.FullGroups: 3 } &&
                exactSize.Reads.Where(r => r.Ordinal == boundary.Ordinal).Select(r => r.Size).SequenceEqual([160, 1 << 20]),
                "1 MiB group accepted with one prefix and one body");
        var tooLarge = new Source(bytes);
        using (var result = Search(tooLarge, [.. rows, boundary with { StoredSize = (1 << 20) + 1 }]))
        {
            var evidence = result.GetCurrent();
            Check(evidence is { Status: State.Matched, IsPartial: true, Coverage: { CandidateGroups: 3, Prefixes: 2, FullGroups: 2 } } &&
                tooLarge.Reads.All(r => r.Ordinal != boundary.Ordinal) &&
                evidence.Issues.Any(i => i.Reason.Contains("1 MiB individual limit")),
                "1 MiB plus one excluded before prefix with explicit partial coverage");
        }
        var padded = fillers.Take(4).Select((r, n) =>
        {
            var data = Group("Padding", 780000, Object((ulong)(700 + n), ""));
            bytes[r.Ordinal] = data;
            return r with { StoredSize = data.Length };
        }).ToArray();
        using (var result = Search(new Source(bytes), [.. rows, .. padded]))
            Check(result.GetCurrent() is { IsPartial: true, Coverage.GroupBytes: <= 2097152, Coverage.FullGroups: 4 },
                "2 MiB group cap");
        for (int i = 0; i < 13; i++)
        {
            var key = Key + (ulong)i + 1;
            var root = Supplemental + (ulong)i + 1;
            Add(200 + i, 19000, (uint)(500 + i), RelatedGroup((uint)(600 + i), root, key));
            Add(300 + i, 63, (uint)(600 + i), RelatedBundle(root, key, false));
        }
        using (var result = Search(new Source(bytes)))
            Check(result.GetCurrent() is { Status: State.Matched, IsPartial: true, Coverage.Bundles: 12 },
                "bundle count cap");
        var huge = rows.Select(r => r.Ordinal == 12 ? r with { StoredSize = 9 << 20, Offset = 800000000 } : r).ToArray();
        var bounded = new Source(bytes);
        using (var result = Search(bounded, huge))
            Check(result.GetCurrent() is { IsPartial: true, Coverage.BundleBytes: <= 8388608 } &&
                bounded.Reads.All(r => r.Ordinal != 12), "8 MiB cap excludes oversized bundle before reads");

        var snapshot = new ArchiveSnapshot("", Revision.IndexContentId, 18, 0, [], 0, [], [],
            new(true, "x", 0, 0, 0, true), Revision.PhysicalSourceStamp, []);
        try
        {
            using var invalid = FlowchartRelatedEvidenceArchiveSource.InspectAsync(snapshot, chapter, seed, 10,
                budget, _ => true).GetAwaiter().GetResult();
            throw new Exception("Accepted detached evidence as archive evidence");
        }
        catch (InvalidDataException) { Check(budget.UsedBytes == prior, "detached acquisition refused without file access"); }

        using var retained = Search(new Source(bytes));
        var changing = new Source(bytes) { AfterRead = () => stillOpen = false };
        try
        {
            using var unexpected = Search(changing);
            throw new Exception("continued after parent change");
        }
        catch (OperationCanceledException) { Check(changing.Reads.Count == 1, "parent change stops subsequent reads"); }
        chapter.Dispose();
        try { retained.GetCurrent(); throw new Exception("Disposed chapter remained usable"); }
        catch (ObjectDisposedException) { Check(budget.UsedBytes == 0, "no orphaned reservation"); }
        Console.WriteLine($"Passed {passed} in-memory related discovery checks.");
    }

    private static byte[] RelatedVariables(string scope = "") => Group("Game Variable CrossScenes", 0,
        Object(External, scope, Variables(Field("GM 9908ZHighwaySeen", Variable, Descriptor(0x5C83B5, 0x0773788C)))));

    private static byte[] RelatedGroup(uint bundle, ulong root, ulong key)
    {
        var fields = List(0x8FD4173,
            Descriptor(0x0585E36E, 0x106C5, Int(0x5C065, 63), Int(0x4F4, bundle)),
            Descriptor(0x0A3B80D4, 0x073E7CE4, Wide(0x5C83B5, key)));
        var nested = List(0x6CCD6A3, Descriptor(0x0A71B4BD, 0x05142CAD, fields));
        var props = List(0x6CCD6A3, Descriptor(0x0150D6D2, 0x04B4C942, nested));
        return Group("_9908Z Highway", 0, Object(root, "", Obj(Int(0x4F8E898, 0x264484), props)));
    }

    private static byte[] RelatedBundle(ulong root, ulong key, bool read, ulong owner = External,
        string context = "", string keyId = Variable, bool integer = false, bool unsupported = false, bool duplicate = false)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        static uint Word(int op, int a, int b = 0, int c = 0) => (uint)(op | a << 6 | b << 23 | c << 14);
        void Literal(string s) { w.Write(s.Length + 1); w.Write(Encoding.ASCII.GetBytes(s)); w.Write((byte)0); }
        w.Write(new byte[]{27,76,117,97,81,0,1,4,4,4,4,0});
        Literal($"{{{root:x16}}}Synthetic");
        w.Write(0); w.Write(0); w.Write(new byte[]{0,1,0,8});
        int dest = read ? 5 : 6;
        List<uint> code = [Word(5,1), Word(5,2,0,1), Word(6,2,2,258), Word(6,2,2,259),
            Word(1,3,0,4), Word(1,4,0,5)];
        if (!read) code.Add(integer ? Word(1,5,0,6) : Word(2,5,1));
        code.AddRange([Word(5,dest,0,1), Word(6,dest,dest,263), Word(6,dest,dest,264),
            Word(28,1,read ? 5 : 6, read ? 2 : 1)]);
        if (read)
        {
            code.AddRange([Word(26,1), 22u | (131076u << 14)]);
            foreach (int field in new[] {10,11})
            {
                code.AddRange([Word(6,1,0,265), Word(6,1,1,256+field), Word(11,1,1,268), Word(28,1,2,1)]);
                if (field == 10) code.Add(22u | (131075u << 14));
            }
        }
        code.Add(Word(30,0,1));
        if (unsupported) code[0] = 63;
        w.Write(code.Count);
        foreach (var op in code) w.Write(op);
        object[] constants = ["CppCall","QDScript","GC_VARIABLE_CONTAINER","",
            read ? "GetVariableBool" : integer ? "SetVariableInt" : "SetVariableBool",keyId,2f,
            $"GO_{owner:x16}",context,"nodes","IF_A","IF_B","Run"];
        w.Write(constants.Length);
        foreach (var item in constants)
            if (item is float number) { w.Write((byte)3); w.Write(number); }
            else { w.Write((byte)4); Literal((string)item); }
        for (int i = 0; i < 4; i++) w.Write(0);
        byte[] chunk = [.. BitConverter.GetBytes(key), .. U((uint)stream.Length), .. stream.ToArray(), .. U(0)];
        byte[] body = duplicate ? [.. chunk, .. chunk] : chunk;
        return [.. "QZIP\0SBCHK___"u8, .. U(1), .. U((uint)body.Length + 4),
            .. U(duplicate ? 2u : 1u), .. body];
    }
}
