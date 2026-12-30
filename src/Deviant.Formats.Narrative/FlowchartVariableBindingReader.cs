using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Node = Deviant.Formats.Narrative.QdPropertyValueNode;
using Kind = Deviant.Formats.Narrative.QdPropertyValueKind;

namespace Deviant.Formats.Narrative;

/// <summary>Reads one exact GAME_OBJECT_GROUP declaration and its GC_VARIABLE_CONTAINER.</summary>
public static class FlowchartVariableBindingReader
{
    public const int MaximumVariables = 4096;
    private const uint Objects = 0x0590BAE3, ObjectGuid = 0x0004EBF4, Context = 0x0A65ACB4,
        Components = 0x076023F3, Attributes = 0x08FD4173, ArrayField = 0x00489889,
        IdHash = 0x04F8E898, TypeHash = 0x0069ED58, Value = 0x005C83B5, ObjectId = 0x090BADA4,
        Name = 0x00054835, Id = 0x000004F4;
    private const uint Container = 0x0028D1A2, Variables = 0x08F7EE43, VariableArray = 0x0EC5A5A9,
        StringAttribute = 0x048DDB57, GameObjectAttribute = 0x050DC364;

    public static FlowchartVariableContainer Read(ReadOnlyMemory<byte> input, ResourceRecord row,
        ResourceIdentity identity, SourceRevision revision, SourceExtent source, FlowchartVariableOwner owner,
        CancellationToken token = default) =>
        ReadCore(input, row, identity, revision, source, owner, null, token);

    /// <summary>
    /// Validate the entire selected owner's array, returning just one typed GUID. Only
    /// unrelated collisions with consistent type descriptors may be retained as diagnostics.
    /// </summary>
    public static FlowchartVariableContainer ReadById(ReadOnlyMemory<byte> input, ResourceRecord row,
        ResourceIdentity identity, SourceRevision revision, SourceExtent source, FlowchartVariableOwner owner,
        Guid variableId, uint expectedValueTypeHash, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (variableId == Guid.Empty) throw new ArgumentException("A variable ID is required.", nameof(variableId));
        if (expectedValueTypeHash == 0) throw new ArgumentOutOfRangeException(nameof(expectedValueTypeHash));
        var result = ReadCore(input, row, identity, revision, source, owner, variableId, token);
        if (result.Variables.Count != 1) throw new InvalidDataException("Requested variable ID missing.");
        if (result.Variables[0].ValueTypeHash != expectedValueTypeHash)
            throw new InvalidDataException("Unexpected requested variable type.");
        return result;
    }

    private static FlowchartVariableContainer ReadCore(ReadOnlyMemory<byte> input, ResourceRecord row,
        ResourceIdentity identity, SourceRevision revision, SourceExtent source, FlowchartVariableOwner owner,
        Guid? selectedId,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(owner);
        token.ThrowIfCancellationRequested();
        if (owner.ObjectId == 0 || owner.Context is null || owner.Context.Length > 4096 ||
            owner.Context.Any(char.IsControl))
            throw new ArgumentException("An exact object and context are required.", nameof(owner));
        if (identity.MemberPath is not null || identity.IndexContentId != revision.IndexContentId ||
            identity.Ordinal != row.Ordinal || row.Type != GameObjectRegistryReader.GroupType ||
            row.Validity != ResourceValidity.Valid ||
            row.Ordinal < 0 || row.Offset < 0 || row.Offset > long.MaxValue - input.Length ||
            row.StoredSize != input.Length || input.Length is < 27 or > GameObjectRegistryReader.MaximumGroupBytes ||
            source.RelativeSource != row.VolumeName || source.Offset != row.Offset || source.Length != input.Length ||
            source.PayloadSha256 is not { Length: 64 })
            throw new InvalidDataException("Invalid variable group source or extent.");

        var raw = input.ToArray();
        if (!StringComparer.OrdinalIgnoreCase.Equals(source.PayloadSha256, Convert.ToHexString(SHA256.HashData(raw))))
            throw new InvalidDataException("Variable group digest mismatch.");
        uint Word(int at) => BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at));
        if (!raw.AsSpan(0, 13).SequenceEqual("QZIP\0NOCHK___"u8) || Word(13) != 1 ||
            Word(17) != raw.Length - 21 || raw[21] != 0 || raw[22] != 0 || Word(23) != raw.Length - 27)
            throw new InvalidDataException("Invalid variable group envelope.");

        var result = new QdPropertyValueReader().Read(raw.AsMemory(27), identity, revision,
            new(identity, 27, raw.Length - 27), [source],
            new(MaximumPayloadBytes: GameObjectRegistryReader.MaximumGroupBytes,
                MaximumNodes: 100_000, MaximumEdges: 100_000,
                MaximumRetainedBytes: GameObjectRegistryReader.MaximumGroupDecodeBytes), token);
        var doc = result.Value ?? throw new InvalidDataException(string.Join(", ", result.Diagnostics));
        var nodes = doc.Nodes.ToDictionary(n => n.NodeId);
        var children = doc.ChildEdges.ToLookup(e => e.ParentNodeId, e => nodes[e.TargetNodeId]);
        var root = Require(nodes[doc.RootNodeId], Kind.Object);
        Node? selected = null;
        Node? context = null;
        foreach (var obj in Entries(Field(root, Objects)))
        {
            token.ThrowIfCancellationRequested();
            if (FullId(Field(obj, ObjectGuid)) != owner.ObjectId) continue;
            var stored = Optional(obj, Context);
            // Local group declarations can omit Context. References must always specify it.
            if ((stored is null ? "" : Text(stored, true)) != owner.Context) continue;
            if (selected is not null) throw new InvalidDataException("Ambiguous variable owner.");
            selected = obj;
            context = stored;
        }
        if (selected is null) throw new InvalidDataException("Variable owner or context missing.");
        var component = Tagged(Field(selected, Components), Container);
        var attribute = Tagged(Field(component, Attributes), Variables);
        if (Marker(attribute, TypeHash) != VariableArray)
            throw new InvalidDataException("Unexpected variable array type.");
        var array = Field(attribute, ArrayField);
        if (array.ChildCount > MaximumVariables) throw new InvalidDataException("Variable count limit exceeded.");
        var bindings = new List<FlowchartVariableBinding>();
        var ids = new Dictionary<Guid, FlowchartVariableBinding>();
        var names = new Dictionary<string, FlowchartVariableBinding>(StringComparer.OrdinalIgnoreCase);
        var collisions = new List<FlowchartVariableCollision>();
        foreach (var entry in Entries(array))
        {
            token.ThrowIfCancellationRequested();
            var fields = Field(entry, Attributes);
            var name = StringField(fields, Name);
            var id = StringField(fields, Id);
            var value = Tagged(fields, Value);
            var key = Text(name);
            var idText = Text(id);
            if (idText.Length != 36 || !Guid.TryParseExact(idText, "D", out var guid) || guid == Guid.Empty)
                throw new InvalidDataException("Malformed variable ID.");
            if (selectedId is null && (ids.ContainsKey(guid) || names.ContainsKey(key)))
                throw new InvalidDataException("Ambiguous variable ID or name in owner.");
            var type = Marker(value, TypeHash);
            FlowchartObjectReference? reference = null;
            if (type == GameObjectAttribute)
            {
                var target = Field(value, ObjectId);
                var scope = Field(value, Context);
                reference = new(new(FullId(target), Text(scope, true)), target.ValueExtent!, scope.ValueExtent!);
            }
            var binding = new FlowchartVariableBinding(key, guid, Marker(entry, TypeHash), type, Span(entry),
                name.ValueExtent!, id.ValueExtent!, Span(value), reference);
            if (!ids.TryAdd(guid, binding)) Collision(ids[guid], binding, FlowchartVariableCollisionKind.Id);
            if (!names.TryAdd(key, binding))
            {
                var previous = names[key];
                Collision(previous, binding, previous.Name == key ? FlowchartVariableCollisionKind.ExactName :
                    FlowchartVariableCollisionKind.CaseInsensitiveName);
            }
            if (selectedId is null || guid == selectedId) bindings.Add(binding);
        }
        token.ThrowIfCancellationRequested();
        return new(identity, revision, row.Id, source, owner, Field(selected, ObjectGuid).ValueExtent!,
            context?.ValueExtent, Span(array), bindings.AsReadOnly())
        {
            SelectedVariableId = selectedId,
            UnrelatedCollisions = collisions.AsReadOnly()
        };

        void Collision(FlowchartVariableBinding first, FlowchartVariableBinding duplicate,
            FlowchartVariableCollisionKind kind)
        {
            if (selectedId is null || first.Id == selectedId || duplicate.Id == selectedId)
                throw new InvalidDataException("Ambiguous requested variable ID or name.");
            if (first.EntryTypeHash != duplicate.EntryTypeHash || first.ValueTypeHash != duplicate.ValueTypeHash)
                throw new InvalidDataException("Conflicting variable type descriptors.");
            bool byId = kind == FlowchartVariableCollisionKind.Id;
            collisions.Add(new(kind, byId ? first.IdExtent : first.NameExtent,
                byId ? duplicate.IdExtent : duplicate.NameExtent));
        }

        Node? Optional(Node parent, uint hash)
        {
            Node? match = null;
            foreach (var child in children[parent.NodeId])
            {
                if (child.PropertyNameHash != hash) continue;
                if (child.IsAliased || match is not null)
                    throw new InvalidDataException($"Ambiguous variable field {hash:X8}.");
                match = child;
            }
            return match;
        }

        Node Field(Node parent, uint hash) => Optional(parent, hash)
            ?? throw new InvalidDataException($"Missing variable field {hash:X8}.");

        IEnumerable<Node> Entries(Node parent)
        {
            foreach (var child in children[Require(parent, Kind.Array).NodeId])
            {
                if (child.PropertyNameHash != 0) throw new InvalidDataException("Named array member.");
                yield return Require(child, Kind.Object);
            }
        }

        uint Marker(Node parent, uint field)
        {
            var n = Require(Field(parent, field), Kind.SignedInteger);
            if (n.SignedIntegerValue is not (>= 0 and <= uint.MaxValue))
                throw new InvalidDataException("Invalid variable marker.");
            return (uint)n.SignedIntegerValue.Value;
        }

        Node Tagged(Node parent, uint tag)
        {
            Node? match = null;
            foreach (var child in Entries(parent))
            {
                if (Marker(child, IdHash) != tag) continue;
                if (match is not null) throw new InvalidDataException($"Duplicate variable marker {tag:X8}.");
                match = child;
            }
            return match ?? throw new InvalidDataException($"Missing variable marker {tag:X8}.");
        }

        Node StringField(Node parent, uint tag)
        {
            var field = Tagged(parent, tag);
            if (Marker(field, TypeHash) != StringAttribute)
                throw new InvalidDataException("Invalid variable string descriptor.");
            return Field(field, Value);
        }
    }

    private static Node Require(Node node, Kind expected) => node.Kind == expected && !node.IsAliased
        ? node : throw new InvalidDataException($"Expected an unaliased {expected}.");

    private static DecodedExtent Span(Node node) => node.SubtreeExtent
        ?? throw new InvalidDataException("Noncontiguous variable evidence.");

    private static ulong FullId(Node node) =>
        Require(node, Kind.SignedInteger).RawValueBytes.Length == 8 && node.NumericBits is > 0
            ? node.NumericBits.Value : throw new InvalidDataException("Missing or narrow object ID.");

    private static string Text(Node node, bool allowEmpty = false)
    {
        if (Require(node, Kind.String).StringIsValidUtf8 != true ||
            node.StringDisplay is not { Length: <= 4096 } text || text.Any(char.IsControl) ||
            (!allowEmpty || text.Length != 0) && string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("Invalid variable text.");
        return text;
    }
}
