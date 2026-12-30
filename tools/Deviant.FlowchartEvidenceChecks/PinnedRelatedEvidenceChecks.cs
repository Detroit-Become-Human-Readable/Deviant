using System.Security.Cryptography;
using System.Text;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Microsoft.Win32.SafeHandles;
using Op = Deviant.Formats.Narrative.FlowchartVariableOperation;

internal static class PinnedRelatedEvidenceChecks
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

    public static void Run(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        Require(Pins.Length == 7 && Pins.DistinctBy(p => p.Ordinal).Count() == 7 &&
            Pins.Sum(p => p.Size) == PayloadSize, "pin budget");
        using var noExtra = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_, _) =>
            throw new InvalidDataException("Unexpected secondary source read."));
        var budget = new AssetMemoryBudget(192L << 20);
        using var idx = Open(directory, "BigFile_PC.idx");
        Require(RandomAccess.GetLength(idx) == IndexSize, "index size");
        var rows = new Dictionary<int, ResourceRecord>();
        var inputs = new Dictionary<int, FlowchartEvidenceInput>();
        var buffers = new List<byte[]>();
        long requested = 0;
        try
        {
            var bytes = ReadOnce(idx, 0, IndexSize, IndexSha);
            Console.WriteLine($"PASS index {requested} bytes, digest verified.");
            foreach (var p in Pins)
            {
                var row = IndexLayout.ReadRecord(bytes.AsSpan(IndexLayout.HeaderLength + p.Ordinal * IndexLayout.RecordLength,
                    IndexLayout.RecordLength), p.Ordinal, "BigFile_PC");
                Require(row.Type == p.Type && row.Id == p.Id && row.Package == p.Package &&
                    row.Offset == p.Offset && row.StoredSize == p.Size, $"locator {p.Ordinal}");
                rows.Add(p.Ordinal, row);
            }
            Array.Clear(bytes);
            var revision = new SourceRevision(IndexSha, "selected-related:" +
                Digest(Encoding.ASCII.GetBytes(string.Concat(Pins.Select(p => p.Sha)))));
            using var groups = Open(directory, "BigFile_PC.dat");
            using var jericho = Open(directory, "BigFile_PC.d11");
            using var highway = Open(directory, "BigFile_PC.d14");
            foreach (var p in Pins)
            {
                var handle = p.Package switch { 0 => groups, 11 => jericho, 14 => highway, _ => throw new InvalidDataException() };
                var raw = ReadOnce(handle, p.Offset, p.Size, p.Sha);
                buffers.Add(raw);
                inputs.Add(p.Ordinal, new(new(IndexSha, p.Ordinal), revision,
                    new(rows[p.Ordinal].VolumeName, p.Offset, p.Size, p.Sha), raw));
                Console.WriteLine($"PASS {p.Ordinal} {p.Type}/{p.Id} package {p.Package} offset {p.Offset} bytes {p.Size}, digest verified.");
            }
            Require(requested == IndexSize + PayloadSize, "read ledger");
            Verify(rows, inputs, revision, budget, token);
        }
        finally
        {
            foreach (var data in buffers) Array.Clear(data);
            Console.WriteLine($"Source bytes {requested}, peak admission {budget.PeakBytes}, remaining reservation {budget.UsedBytes}.");
            Require(budget.UsedBytes == 0, "reservation release");
        }

        byte[] ReadOnce(SafeFileHandle file, int offset, int length, string sha)
        {
            token.ThrowIfCancellationRequested();
            Require(requested + length <= IndexSize + PayloadSize &&
                IndexLayout.InBounds(offset, length, RandomAccess.GetLength(file)), "unexpected read range");
            var data = new byte[length];
            for (int at = 0; at < length;)
            {
                token.ThrowIfCancellationRequested();
                int count = RandomAccess.Read(file, data.AsSpan(at), checked(offset + at));
                if (count == 0) throw new EndOfStreamException();
                at += count;
                requested += count;
            }
            Require(Digest(data) == sha, $"digest at {offset}");
            return data;
        }
    }

    private static void Verify(Dictionary<int, ResourceRecord> rows, Dictionary<int, FlowchartEvidenceInput> inputs,
        SourceRevision revision, AssetMemoryBudget budget, CancellationToken token)
    {
        var menu = new FlowchartMenuReader().Read(inputs[137593].Bytes, token: token);
        Require(menu.MenuName == "MENU_FLOWCHART_05M.gfx" && menu.ChartIndex == 0 && menu.ChartCount == 1 &&
            menu.ChapterClass == "comData.menu_flowchart_05m:Flowchart05M", "selected Jericho chart");
        var request = new FlowchartEvidenceRequest(revision, 1, rows[137593], menu.InputSha256, 0,
            menu.ChapterClass, menu.ContentSha256, new(0xa89927c5a6b56861, "2bea2270-d13e-4ed9-9ea3-20451407404d"),
            [rows[281], rows[245], rows[787]], [new(rows[245], rows[137265], 0), new(rows[787], rows[196025], 0)]);
        var relatedInputs = inputs.Where(p => p.Key != 339).Select(p => p.Value).ToArray();
        using var lease = FlowchartEvidenceReader.ReadSupplied(request, relatedInputs, budget, g => g == 1, token);
        var chapter = lease.GetCurrent();
        Require(!chapter.FromArchive && chapter.Revision == revision && chapter.Scripts.Count == 2 &&
            chapter.ActiveContainer.Owner == new FlowchartVariableOwner(0x2bb2740687151e12, "") &&
            chapter.MenuLink.Owner == request.GuiOwner && chapter.Sources.Count == 6 &&
            chapter.Sources.All(s => relatedInputs.Any(i => s.Identity == i.Identity && s.Extent == i.Source)),
            "source receipts");
        Console.WriteLine($"PASS selected chapter evidence: {chapter.Accesses.Count} accesses, " +
            $"{chapter.Dispatches.Count} dispatches, {chapter.Diagnostics.Count} diagnostics.");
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

        var group = inputs[339];
        FlowchartVariableContainer variables;
        using (budget.Reserve(144L << 20, "Cross-scene declaration decode"))
            variables = FlowchartVariableBindingReader.ReadById(group.Bytes, rows[339], group.Identity, revision,
                group.Source, CrossScene, HighwaySeen, 0x0773788C, token);
        Require(variables.SelectedVariableId == HighwaySeen && variables.Variables.Count == 1 &&
            variables.OwnerExtent.Offset == 182 && variables.ContextExtent is null &&
            variables.UnrelatedCollisions.Count == 2 &&
            variables.UnrelatedCollisions.All(c => c.Kind == FlowchartVariableCollisionKind.ExactName) &&
            variables.Variables.Count(v => v.Name == "GM 0401KHighwaySeen" && v.Id == HighwaySeen &&
            v.NameExtent.Offset == 69783 && v.IdExtent.Offset == 69859 && v.ValueTypeHash == 0x0773788C &&
            v.EntryTypeHash == 0x0A9E410C && v.ValueAttributeExtent.Offset == 69895) == 1,
            "cross-scene declaration");
        Console.WriteLine("PASS unique local Boolean declaration, two unrelated name collisions retained.");

        using var retained = budget.Reserve(FlowchartRelatedEvidenceReader.MaximumRetainedBytes, "Related observations");
        var result = FlowchartRelatedEvidenceReader.Read(revision, CrossScene, HighwaySeen, [variables], [chapter], token);
        Require(result.Status == FlowchartRelatedStatus.Matched && result.Owner == CrossScene &&
            result.VariableId == HighwaySeen && result.VariableGroup?.Extent == group.Source &&
            result.UnrelatedCollisions.SequenceEqual(variables.UnrelatedCollisions) &&
            result.Variable?.Name == "GM 0401KHighwaySeen" && result.IsPartial == chapter.IsPartial &&
            result.Reads.Count == 1 && result.Writes.Count == 1 && result.Issues.Count == 0,
            $"related observations {result.Status}, reads {result.Reads.Count}, writes {result.Writes.Count}, issues {result.Issues.Count}");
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
        token.ThrowIfCancellationRequested();
        Console.WriteLine($"PASS opposite dispatch guards, partial coverage {result.IsPartial}. No inferred handler edges.");
    }

    private static bool Site(Lua51Site site, int prototype, int pc, long offset) =>
        site.Prototype.MemberPath == $"script/chunk/0/proto/0/0/{prototype}" &&
        site.Pc == pc && site.Extent.Offset == offset && site.Extent.Length == 4;

    private static SafeFileHandle Open(string directory, string name) =>
        File.OpenHandle(Path.Combine(directory, name), FileMode.Open, FileAccess.Read, FileShare.Read);

    private static string Digest(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static void Require(bool ok, string check)
    {
        if (!ok) throw new InvalidDataException("Pinned related evidence: " + check);
    }
}
