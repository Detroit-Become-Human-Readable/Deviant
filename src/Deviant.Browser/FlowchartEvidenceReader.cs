using System.Globalization;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Node = Deviant.Formats.Narrative.QdPropertyValueNode;
using Kind = Deviant.Formats.Narrative.QdPropertyValueKind;
using Operation = Deviant.Formats.Narrative.FlowchartVariableOperation;

namespace Deviant.Browser;

/// <summary>Explicit candidate analysis only. Never follows references outside the supplied set.</summary>
public static class FlowchartEvidenceReader
{
    public const int MaximumResources = 32, MaximumInputBytes = 16 << 20;
    public const long MaximumRetainedBytes = 16L << 20, MaximumWorkingBytes = 192L << 20;
    private const int SemanticBytes = 32 << 20;
    // Contextual FC GUI variable IDs consumed by the initial and updated state callbacks.
    private static readonly Guid Active = new("97e8c13f-1a67-4cca-a28e-20a454bc2099");
    private static readonly Guid Saved = new("adce7df3-647c-4753-9574-739247794719");

    public static async Task<FlowchartEvidenceResult> ReadAsync(ArchiveSnapshot snapshot,
        FlowchartEvidenceRequest request, AssetMemoryBudget budget, Func<long, bool> isCurrent,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        request = Validate(request, isCurrent, token, out var rows);
        if (request.Revision != new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp) ||
            !snapshot.IndexStamp.Reliable) throw Invalid("Foreign or unreliable source revision");
        var wanted = rows.ToDictionary(r => (r.Type, r.Id));
        var ordinals = rows.Select(r => r.Ordinal).ToHashSet();
        var found = new HashSet<long>();
        foreach (var row in snapshot.Records)
        {
            if ((row.Ordinal & 1023) == 0) token.ThrowIfCancellationRequested();
            if (!ordinals.Contains(row.Ordinal) && !wanted.ContainsKey((row.Type, row.Id))) continue;
            if (!wanted.TryGetValue((row.Type, row.Id), out var expected) || row != expected ||
                !found.Add(row.Ordinal)) throw Invalid("Ambiguous or foreign resource");
        }
        if (found.Count != ordinals.Count) throw Invalid("Missing resource");
        foreach (var row in rows)
        {
            var volumes = snapshot.Volumes.Where(v => v.Package == row.Package).Take(2).ToArray();
            if (volumes is not [{ Stamp: { Exists: true, Reliable: true } } volume] ||
                volume.RelativeName != row.VolumeName ||
                !IndexLayout.InBounds(row.Offset, row.StoredSize, volume.Stamp.Length)) throw Invalid("Unqualified volume");
        }

        // Leave 16 MiB for the shared archive session's single in-flight read and verification scratch.
        var reservation = budget.Reserve(MaximumWorkingBytes - MaximumInputBytes, "Flowchart evidence");
        ArchiveSourceSession.Lease? lease = null;
        try
        {
            lease = ArchiveSourceSession.Acquire(snapshot);
            var inputs = new List<FlowchartEvidenceInput>();
            foreach (var row in rows)
            {
                Current(request, isCurrent, token);
                var id = new ResourceIdentity(snapshot.IndexContentId, row.Ordinal);
                var data = await lease.Session.ReadAsync(id, 0, (int)row.StoredSize, token).ConfigureAwait(false);
                inputs.Add(new(id, request.Revision,
                    new(row.VolumeName, row.Offset, row.StoredSize, Digest(data)), data));
            }
            var analysis = await Task.Run(() => Analyze(request, rows, inputs, true, token), token).ConfigureAwait(false);
            lease.Session.EnsureCurrent();
            Current(request, isCurrent, token);
            reservation.ReduceTo(analysis.Bytes);
            return new(analysis.Evidence, reservation, lease, isCurrent);
        }
        catch
        {
            try { lease?.Dispose(); }
            finally { reservation.Dispose(); }
            throw;
        }
    }

    /// <summary>Identical analysis of an explicit in-memory set. No file access or archive authentication.</summary>
    public static FlowchartEvidenceResult ReadSupplied(FlowchartEvidenceRequest request,
        IReadOnlyList<FlowchartEvidenceInput> inputs, AssetMemoryBudget budget, Func<long, bool> isCurrent,
        CancellationToken token = default)
    {
        request = Validate(request, isCurrent, token, out var rows);
        var reservation = budget.Reserve(MaximumWorkingBytes, "Supplied flowchart evidence");
        try
        {
            var analysis = Analyze(request, rows, inputs, false, token);
            Current(request, isCurrent, token);
            reservation.ReduceTo(analysis.Bytes);
            return new(analysis.Evidence, reservation, null, isCurrent);
        }
        catch { reservation.Dispose(); throw; }
    }

    private static void Current(FlowchartEvidenceRequest request, Func<long, bool> isCurrent, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!isCurrent(request.Generation)) throw new OperationCanceledException("Flowchart selection changed.", token);
        token.ThrowIfCancellationRequested();
    }

    private static InvalidDataException Invalid(string reason) => new("Flowchart evidence: " + reason);
    private static string Digest(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    internal static FlowchartEvidenceRequest Validate(FlowchartEvidenceRequest request, Func<long, bool> isCurrent,
        CancellationToken token, out ResourceRecord[] rows)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(isCurrent);
        Current(request, isCurrent, token);
        if (request.Groups.Count is < 1 or > MaximumResources || request.Scripts.Count is < 1 or > MaximumResources ||
            1 + request.Groups.Count + request.Scripts.Count > MaximumResources) throw Invalid("Candidate count limit");
        request = request with { Groups = request.Groups.ToArray(), Scripts = request.Scripts.ToArray() };
        if (request.Menu.Type != 18002 || request.Menu.StoredSize > 8 << 20 ||
            request.Groups.Any(g => g.Type != 19000 || g.StoredSize is < 27 or > 1048576) ||
            request.Scripts.Any(s => !request.Groups.Contains(s.Group) || s.Bundle.Type != 63 ||
                s.Bundle.StoredSize > 4 << 20 || s.Chunk < 0) ||
            request.GuiOwner.ObjectId == 0 || string.IsNullOrWhiteSpace(request.GuiOwner.Context))
            throw Invalid("Unqualified candidate or GUI context");
        rows = [request.Menu, .. request.Groups, .. request.Scripts.Select(s => s.Bundle)];
        if (rows.Any(r => r.Ordinal < 0 || r.Validity != ResourceValidity.Valid || r.StoredSize < 1 ||
                r.Offset < 0 || r.Offset > long.MaxValue - r.StoredSize || string.IsNullOrWhiteSpace(r.VolumeName) ||
                r.VolumeName.Length > 256 || r.VolumeName.IndexOfAny(['/', '\\', ':']) >= 0) ||
            rows.Sum(r => r.StoredSize) > MaximumInputBytes) throw Invalid("Resource validity or input limit");
        if (rows.DistinctBy(r => r.Ordinal).Count() != rows.Length ||
            rows.DistinctBy(r => (r.Type, r.Id)).Count() != rows.Length) throw Invalid("Duplicate candidate");
        foreach (var pair in rows.GroupBy(r => r.Package))
        {
            long end = 0;
            string name = pair.First().VolumeName;
            foreach (var row in pair.OrderBy(r => r.Offset))
            {
                if (row.VolumeName != name || row.Offset < end) throw Invalid("Inconsistent or overlapping resource extents");
                end = row.Offset + row.StoredSize;
            }
        }
        return request;
    }

    internal sealed record Input(ResourceRecord Row, FlowchartEvidenceSource Source, ReadOnlyMemory<byte> Bytes);

    internal sealed record GroupReference(ResourceIdentity Group, FlowchartVariableOwner Owner,
        DecodedExtent OwnerExtent, DecodedExtent TypeExtent, DecodedExtent IdExtent, uint Type, uint Id,
        ulong? ChunkKey, DecodedExtent? ChunkKeyExtent, FlowchartUpdateReference? Update = null)
    {
        public uint? ScriptRole { get; init; }
        public FlowchartTypedLink Bind(ResourceRecord row) =>
            row.Type == Type && row.Id == Id
                ? new(Group, Owner, OwnerExtent, TypeExtent, IdExtent, new(Group.IndexContentId, row.Ordinal))
                : throw Invalid("Foreign reference target");
    }

    internal static FlowchartVariableContainer Container(Input input, SourceRevision revision,
        FlowchartVariableOwner owner, CancellationToken token) =>
        FlowchartVariableBindingReader.Read(input.Bytes, input.Row, input.Source.Identity,
            revision, input.Source.Extent, owner, token);

    internal static (FlowchartVariableBinding Active, FlowchartVariableBinding Saved) GuiReferences(
        FlowchartVariableContainer gui)
    {
        FlowchartVariableBinding Reference(Guid id) =>
            gui.Variables.SingleOrDefault(v => v.Id == id) is { ObjectReference: not null } reference ? reference :
                throw Invalid("Missing GUI object reference");
        var active = Reference(Active);
        var saved = Reference(Saved);
        if (active.ObjectReference!.Target == saved.ObjectReference!.Target) throw Invalid("Active and saved owners coincide");
        return (active, saved);
    }

    internal static FlowchartVariableOwner ScriptOwner(Lua51ChunkDocument chunk)
    {
        var tag = chunk.RootPrototype.SourceName;
        if (tag.IsNull || tag.ContentBytes.Length < 18 || tag.ContentBytes[0] != '{' || tag.ContentBytes[17] != '}' ||
            !ulong.TryParse(tag.ContentBytes.AsSpan(1, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture,
                out ulong objectId) || objectId == 0) throw Invalid("Invalid script object tag");
        return new(objectId, "");
    }

    private static (FlowchartChapterEvidence Evidence, long Bytes) Analyze(FlowchartEvidenceRequest request,
        ResourceRecord[] rows, IReadOnlyList<FlowchartEvidenceInput> inputs, bool fromArchive, CancellationToken token)
    {
        if (inputs.Count != rows.Length) throw Invalid("Incomplete candidate set");
        var data = new Dictionary<long, Input>();
        foreach (var entry in inputs)
        {
            token.ThrowIfCancellationRequested();
            var row = rows.SingleOrDefault(r => r.Ordinal == entry.Identity.Ordinal);
            if (row is null || entry.Identity.MemberPath is not null || entry.Revision != request.Revision ||
                entry.Identity.IndexContentId != request.Revision.IndexContentId || data.ContainsKey(row.Ordinal) ||
                entry.Bytes.Length != row.StoredSize || entry.Source.RelativeSource != row.VolumeName ||
                entry.Source.Offset != row.Offset || entry.Source.Length != row.StoredSize) throw Invalid("Foreign input");
            // Session reads already return privately owned arrays. Snapshot only caller-owned buffers.
            ReadOnlyMemory<byte> raw = fromArchive ? entry.Bytes : entry.Bytes.ToArray();
            var digest = Digest(raw.Span);
            if (!StringComparer.OrdinalIgnoreCase.Equals(entry.Source.PayloadSha256, digest)) throw Invalid("Digest mismatch");
            data.Add(row.Ordinal, new(row, new(entry.Identity, row.Type, row.Id, entry.Source with { PayloadSha256 = digest }), raw));
        }

        foreach (var pin in request.DiscoveryPins)
            if (!data.TryGetValue(pin.Identity.Ordinal, out var actual) || actual.Source != pin)
                throw Invalid("Discovery source changed");
        var menu = data[request.Menu.Ordinal];
        var charts = new FlowchartMenuReader().ReadAll(menu.Bytes,
            new(MaximumXmlBytes: 256 << 10, MaximumTableItems: 50_000, MaximumXmlDepth: 64), token);
        if ((uint)request.ChartIndex >= charts.Count) throw Invalid("Chart index mismatch");
        var chart = charts[request.ChartIndex];
        if (chart.InputSha256 != request.MenuSha256 || chart.ContentSha256 != request.ContentSha256 ||
            chart.ChapterClass != request.ChapterClass || chart.ChartIndex != request.ChartIndex)
            throw Invalid("Chart or source mismatch");

        var groupData = request.Groups.Select(g => data[g.Ordinal]).ToArray();
        var owners = new Dictionary<FlowchartVariableOwner, Input>();
        var links = new List<GroupReference>();
        foreach (var group in groupData)
            ReadLinks(group, request.Revision, request.Scripts.Any(s => s.Group.Ordinal == group.Row.Ordinal),
                owners, links, token);
        var menuLinks = links.Where(l => l.Type == 18002 && l.Id == request.Menu.Id)
            .Select(l => l.Bind(request.Menu)).ToArray();
        if (menuLinks.Length != 1 || menuLinks[0].Owner != request.GuiOwner) throw Invalid("Missing or ambiguous GUI menu link");

        FlowchartVariableContainer Resolve(FlowchartVariableOwner owner)
        {
            if (!owners.TryGetValue(owner, out var input)) throw Invalid("Undeclared variable owner or context");
            return Container(input, request.Revision, owner, token);
        }

        var (active, saved) = GuiReferences(Resolve(request.GuiOwner));
        var variables = Resolve(active.ObjectReference!.Target);
        if (!request.Scripts.Any(s => s.Group.Ordinal == variables.Identity.Ordinal))
            throw Invalid("Missing update script candidate for active group");

        var index = charts.SelectMany(c => c.Nodes.Where(n => !string.IsNullOrEmpty(n.Variable))
            .Select(n => (c.ChartIndex, n.Id, n.Variable))).ToLookup(n => n.Variable!, StringComparer.OrdinalIgnoreCase);
        var variableIds = variables.Variables.ToDictionary(v => v.Id);
        var facts = new List<FlowchartAccessEvidence>();
        var dispatches = new List<FlowchartNodeDispatch>();
        var scripts = new List<FlowchartScriptSource>();
        var diagnostics = new List<Lua51OperandIssue>();
        long retained = 128 << 10;
        void Charge(long amount)
        {
            if (amount > MaximumRetainedBytes - retained) throw Invalid("Retained evidence limit");
            retained += amount;
        }
        foreach (var v in variables.Variables) Charge(1536L + 2L * (v.Name.Length + (v.ObjectReference?.Target.Context.Length ?? 0)));

        Charge(request.SceneHints.Count * 1536L);
        var messages = new FlowchartMessageCollector(Charge);
        foreach (var candidate in request.Scripts)
        {
            token.ThrowIfCancellationRequested();
            var input = data[candidate.Bundle.Ordinal];
            ScriptBundleInspectionResult selected;
            try
            {
                selected = new ScriptBundleInspectionReader().Read(input.Bytes, input.Source.Identity,
                    request.Revision, new(input.Source.Identity, 0, input.Bytes.Length), [input.Source.Extent], candidate.Chunk,
                    new(MaximumRetainedBytes: 32 << 20), new(MaximumRetainedBytes: 32 << 20), token);
            }
            catch (ArgumentOutOfRangeException error) when (error.ParamName == "selectedChunkIndex")
            {
                throw Invalid("Missing selected script chunk");
            }
            if (selected.LuaChunk?.Value is not { } chunk) throw Invalid("Malformed or unsupported selected script");
            var scriptOwner = ScriptOwner(chunk);
            if (selected.SelectedChunk is not { } member || selected.Bundle.Value is not { } bundle ||
                (candidate.ExpectedChunkKey is { } expected && member.OpaqueKey != expected) ||
                bundle.Chunks.Count(c => c.OpaqueKey == member.OpaqueKey) != 1)
                throw Invalid("Missing or ambiguous script chunk key");
            var declarations = links.Where(l => l.ChunkKey == member.OpaqueKey &&
                l.Group.Ordinal == candidate.Group.Ordinal && l.Type == 63 && l.Id == input.Row.Id &&
                l.Owner == scriptOwner).Select(l => l.Bind(input.Row)).ToArray();
            if (declarations.Length != 1) throw Invalid("Missing or ambiguous typed script link for source object and chunk");
            var operands = Lua51OperandReader.Read(selected.LuaChunk, new(MaximumAnalysisBytes: SemanticBytes), token);
            var report = FlowchartScriptEvidenceReader.Read(operands, token);
            Charge(4096L + declarations.Length * 512L);
            scripts.Add(new(report.Source, Array.AsReadOnly(declarations)));
            messages.Add(operands, declarations[0], member.OpaqueKey, null, token);
            foreach (var call in operands.Calls)
            {
                token.ThrowIfCancellationRequested();
                if (Dispatch(call, Charge) is { } dispatch) dispatches.Add(dispatch);
            }
            foreach (var issue in report.Issues)
            {
                Charge(512L + issue.Reason.Length * 2L);
                diagnostics.Add(issue);
            }
            foreach (var access in report.Accesses)
            {
                token.ThrowIfCancellationRequested();
                var call = access.Call;
                Charge(1024L + access.Owner.Context.Length * 2L);
                var (match, node) = Match(access);
                facts.Add(new(call.Site, access.Operation, access.Owner, access.VariableId,
                    access.IntegerValue, access.BooleanValue, Guards(call, Charge), match, node));
            }
        }
        var result = new FlowchartChapterEvidence(request.Revision, request.Generation, fromArchive,
            menuLinks[0], chart.InputSha256, chart.ChartIndex, chart.ChapterClass, chart.ContentSha256,
            active, saved, variables, Array.AsReadOnly(data.Values.Select(x => x.Source).ToArray()),
            scripts.AsReadOnly(), facts.AsReadOnly(), dispatches.AsReadOnly(), diagnostics.AsReadOnly())
            { Discovery = request.Discovery, SceneHints = request.SceneHints, Messages = messages.Report() };
        return (result, retained);

        (FlowchartAccessMatch, string?) Match(FlowchartVariableAccess access)
        {
            if (access.Owner != variables.Owner) return (FlowchartAccessMatch.OtherOwner, null);
            if (!variableIds.TryGetValue(access.VariableId, out var definition))
                return (FlowchartAccessMatch.UnknownVariable, null);
            bool integer = access.Operation is Operation.ReadInt or Operation.WriteInt;
            if (definition.ValueTypeHash != (integer ? 0x073E7C12u : 0x0773788Cu))
                return (FlowchartAccessMatch.IncompatibleValueType, null);
            var matches = index[definition.Name].Take(2).ToArray();
            if (matches.Length > 1) return (FlowchartAccessMatch.AmbiguousNode, null);
            if (matches.Length == 0)
                return (access.Operation is Operation.WriteInt or Operation.WriteBool ?
                    FlowchartAccessMatch.ScriptOnly : FlowchartAccessMatch.UnmatchedRead, null);
            return matches[0].ChartIndex == chart.ChartIndex ?
                (FlowchartAccessMatch.SelectedNode, matches[0].Id) : (FlowchartAccessMatch.OtherChart, null);
        }
    }

    internal static IReadOnlyList<FlowchartGuard> Guards(Lua51CallSite call, Action<long> charge)
    {
        charge(call.Conditions.Count * 512L);
        return Array.AsReadOnly(call.Conditions.Select(g => new FlowchartGuard(g.Site, g.Operation, g.Required,
            g.Left.Kind == Lua51ValueKind.CallResult ? g.Left.Site : null)).ToArray());
    }

    internal static FlowchartNodeDispatch? Dispatch(Lua51CallSite call, Action<long> charge)
    {
        // Only SELF has an implicit receiver with this exact transfer site. Do not
        // join the table field to a closure by spelling or call order.
        if (call.OpenArguments || call.Function is not
            { Kind: Lua51ValueKind.Index, Key: { Kind: Lua51ValueKind.String, Text: { Length: > 0 } method },
              Input: { Kind: Lua51ValueKind.Index, Key: { Kind: Lua51ValueKind.String, Text: { Length: > 0 } field },
                Input: { Kind: Lua51ValueKind.Index, Key: { Kind: Lua51ValueKind.String, Text: "nodes" },
                  Input: { Kind: Lua51ValueKind.Parameter, Bits: { } parameter } } } receiver } ||
            call.Arguments is not [{ Kind: Lua51ValueKind.Transfer } self, ..] ||
            self.Site != call.Function.Site || !ReferenceEquals(self.Input, receiver)) return null;
        charge(1024L + 2L * (method.Length + field.Length));
        return new(call.Site, parameter, field, method, Guards(call, charge));
    }

    // Traverse direct typed children only. Marker values are the observed QD component profile.
    internal static void ReadLinks(Input input, SourceRevision revision, bool includeScripts,
        Dictionary<FlowchartVariableOwner, Input> owners,
        List<GroupReference> links, CancellationToken token, Action<string>? reportEmptySlot = null,
        FlowchartVariableOwner? requiredUpdate = null, bool scriptOnly = false)
    {
        const uint objects = 0x590BAE3, guid = 0x4EBF4, context = 0xA65ACB4, components = 0x76023F3,
            attributes = 0x8FD4173, properties = 0x6CCD6A3, marker = 0x4F8E898,
            typeHash = 0x69ED58, type = 0x5C065, id = 0x4F4;
        var raw = input.Bytes;
        var source = input.Source;
        uint Word(int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(raw.Span[at..]);
        if (!raw.Span[..13].SequenceEqual("QZIP\0NOCHK___"u8) || Word(13) != 1 ||
            Word(17) != raw.Length - 21 || raw.Span[21] != 0 || raw.Span[22] != 0 || Word(23) != raw.Length - 27)
            throw Invalid("Invalid group framing");
        var result = new QdPropertyValueReader().Read(raw[27..], source.Identity, revision,
            new(source.Identity, 27, raw.Length - 27), [source.Extent],
            new(MaximumNodes: 50_000, MaximumEdges: 50_000, MaximumRetainedBytes: 64 << 20), token);
        var doc = result.Value ?? throw Invalid("Group property decoding failed");
        var nodes = doc.Nodes.ToDictionary(n => n.NodeId);
        var children = doc.ChildEdges.ToLookup(e => e.ParentNodeId, e => nodes[e.TargetNodeId]);
        var root = nodes[doc.RootNodeId];
        if (root.Kind != Kind.Object) throw Invalid("Invalid group root");
        foreach (var obj in Members(Field(root, objects)))
        {
            token.ThrowIfCancellationRequested();
            var key = Field(obj, guid);
            if (key.Kind != Kind.SignedInteger || key.RawValueBytes.Length != 8 || key.NumericBits is not > 0)
                throw Invalid("Incomplete group object ID");
            var scope = Optional(obj, context);
            if (scope is not null && (scope.Kind != Kind.String || scope.StringIsValidUtf8 != true ||
                scope.StringDisplay is not { Length: <= 256 } text || text.Any(char.IsControl)))
                throw Invalid("Malformed object context");
            var owner = new FlowchartVariableOwner(key.NumericBits.Value, scope?.StringDisplay ?? "");
            if (owners.Count >= 8192 || !owners.TryAdd(owner, input))
                throw Invalid("Duplicate owner/context or declaration limit");
            if (Optional(obj, components) is not { } list) continue;
            foreach (var component in Members(list))
            {
                FlowchartUpdateReference? update = null;
                switch (Number(Field(component, marker)))
                {
                    case 0x03C9B9F4: // GC_GUI_2D menu
                        if (scriptOnly) break;
                        foreach (var attr in Members(Field(component, attributes)))
                            if (Number(Field(attr, marker)) == 0x0CEE8A15 && Number(Field(attr, typeHash)) == 0x106C5)
                                Link(attr, 18002);
                        break;
                    case 0x00264484: // GC_SCRIPT_CONTEXT
                        if (!includeScripts || Optional(component, properties) is not { } props) break;
                        if (requiredUpdate is not null)
                        {
                            update = FindUpdateReference(component, obj, requiredUpdate);
                            if (update is null) break;
                        }
                        var roles = new HashSet<uint>();
                        foreach (var property in Members(props))
                        {
                            // Distinct outer properties can refer to the same bundle. Only the
                            // paired key in this nested property's own attributes selects a chunk.
                            uint role = Number(Field(property, marker));
                            if (role is not (0x0150D6D2 or 0x0BBC95D2)) continue;
                            if (!roles.Add(role)) throw Invalid("Ambiguous script property role");
                            if (Number(Field(property, typeHash)) != 0x04B4C942)
                                throw Invalid("Unexpected script property type");
                            var nestedProperties = Field(property, properties);
                            var nested = Tagged(nestedProperties, 0x0A71B4BD, 0x05142CAD);
                            var attrs = Field(nested, attributes);
                            var resource = Tagged(attrs, 0x0585E36E, 0x000106C5);
                            var chunkField = Tagged(attrs, 0x0A3B80D4, 0x073E7CE4);
                            // Only supplemental searches can report an unassigned pair.
                            // Both complete descriptors contain just TypeHash, IdHash and Guid.
                            // A missing key alone, a zero ID or a partial pair still fails below.
                            if (reportEmptySlot is not null && nestedProperties.ChildCount == 1 &&
                                nested.ChildCount == 4 && attrs.ChildCount == 2 && attrs.SubtreeExtentIsContiguous &&
                                FullGuid(nested) is not null && resource.ChildCount == 3 && chunkField.ChildCount == 3 &&
                                FullGuid(resource) is { } a && FullGuid(chunkField) is { } b && a != b &&
                                Optional(resource, type) is null && Optional(resource, id) is null &&
                                Optional(chunkField, 0x005C83B5) is null)
                            {
                                reportEmptySlot($"Unassigned script slot in group {source.Identity.Ordinal}, " +
                                    $"role {role:X8}, descriptor offsets {resource.HeaderExtent.Offset} and {chunkField.HeaderExtent.Offset}.");
                                continue;
                            }
                            var chunk = Field(chunkField, 0x005C83B5);
                            if (chunk.Kind != Kind.SignedInteger || chunk.RawValueBytes.Length != 8 ||
                                chunk.NumericBits is not > 0) throw Invalid("Invalid script chunk key");
                            Link(resource, 63, chunk.NumericBits.Value, chunk.ValueExtent, update, role);
                        }
                        break;
                }
            }

            void Link(Node attr, uint expected, ulong? chunkKey = null, DecodedExtent? chunkKeyExtent = null,
                FlowchartUpdateReference? update = null, uint? role = null)
            {
                var t = Field(attr, type);
                var i = Field(attr, id);
                if (Number(t) != expected) throw Invalid("Unexpected reference type");
                uint nativeId = Number(i);
                if (links.Count >= 4096) throw Invalid("Reference limit");
                links.Add(new(source.Identity, owner, key.ValueExtent!, t.ValueExtent!, i.ValueExtent!,
                    expected, nativeId, chunkKey, chunkKeyExtent, update){ScriptRole=role});
            }
        }

        // Only the same component's typed object array qualifies its script properties.
        FlowchartUpdateReference? FindUpdateReference(Node component, Node obj, FlowchartVariableOwner target)
        {
            if (Optional(component, attributes) is not { } attrs) return null;
            var matches = Members(attrs).Where(a => Number(Field(a, marker)) == 0x0E1D85A3).Take(2).ToArray();
            if (matches.Length == 0) return null;
            if (matches.Length != 1 || Number(Field(matches[0], typeHash)) != 0x0D3BB509)
                throw Invalid("Ambiguous script context references");
            if (Optional(matches[0], 0x489889) is not { } array) return null;
            FlowchartUpdateReference? found = null;
            foreach (var item in Members(array))
            {
                if (Optional(item, 0x90BADA4) is not { } idField || idField.NumericBits != target.ObjectId) continue;
                if (idField.Kind != Kind.SignedInteger || idField.RawValueBytes.Length != 8 ||
                    Field(item, context) is not { Kind: Kind.String, StringIsValidUtf8: true, StringDisplay: { } text } scope)
                    throw Invalid("Incomplete update object reference");
                if (text != target.Context) continue;
                if (found is not null) throw Invalid("Repeated update object reference");
                string? label = Optional(obj, 0x5278BC) is { Kind: Kind.String, StringIsValidUtf8: true,
                    StringDisplay: { Length: > 0 and <= 128 } name } && FlowchartMessageCollector.Safe(name) ? name : null;
                found = new(target, idField.ValueExtent!, scope.HeaderExtent, label);
            }
            return found;
        }

        Node? Optional(Node parent, uint hash)
        {
            var matches = children[parent.NodeId].Where(n => n.PropertyNameHash == hash).Take(2).ToArray();
            if (matches.Length > 1 || matches is [{ IsAliased: true }]) throw Invalid("Ambiguous group field");
            return matches.FirstOrDefault();
        }

        Node Field(Node parent, uint hash) => Optional(parent, hash) ?? throw Invalid("Missing group field");

        ulong? FullGuid(Node n) => Optional(n, guid) is { Kind: Kind.SignedInteger,
            RawValueBytes.Length: 8, NumericBits: > 0 } field ? field.NumericBits : null;

        Node Tagged(Node array, uint tag, uint expectedType)
        {
            var matches = Members(array).Where(m => Number(Field(m, marker)) == tag).Take(2).ToArray();
            if (matches.Length != 1 || Number(Field(matches[0], typeHash)) != expectedType)
                throw Invalid($"Missing, mistyped or ambiguous script descriptor {tag:X8}");
            return matches[0];
        }

        IEnumerable<Node> Members(Node array)
        {
            if (array.Kind != Kind.Array) throw Invalid("Malformed group array");
            foreach (var member in children[array.NodeId])
            {
                token.ThrowIfCancellationRequested();
                if (member.Kind != Kind.Object || member.PropertyNameHash != 0 || member.IsAliased)
                    throw Invalid("Unqualified group member");
                yield return member;
            }
        }

        static uint Number(Node n) => n is { Kind: Kind.SignedInteger, SignedIntegerValue: >= 0 and <= uint.MaxValue }
            ? (uint)n.SignedIntegerValue.Value : throw Invalid("Invalid reference marker");
    }
}
