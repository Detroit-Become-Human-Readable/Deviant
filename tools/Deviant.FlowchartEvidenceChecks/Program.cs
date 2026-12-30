using System.Security.Cryptography;
using System.Text;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;

if (args is ["--pinned-groups", var directory])
{
    PinnedGroupChecks.Run(directory);
    return;
}
if (args is ["--pinned-scripts", var scriptDirectory])
{
    PinnedScriptChecks.Run(scriptDirectory);
    return;
}
if (args is ["--pinned-browser", var browserDirectory])
{
    PinnedBrowserEvidenceChecks.Run(browserDirectory);
    return;
}
if (args is ["--pinned-acquisition", var acquisitionDirectory])
{
    PinnedAcquisitionChecks.RunAsync(acquisitionDirectory).GetAwaiter().GetResult();
    return;
}
if (args is ["--pinned-discovery", var discoveryDirectory])
{
    PinnedDiscoveryChecks.Run(discoveryDirectory);
    return;
}
if (args is ["--pinned-archive-discovery", var adapterDirectory])
{
    PinnedArchiveDiscoveryChecks.RunAsync(adapterDirectory).GetAwaiter().GetResult();
    return;
}
if (args is ["--pinned-fun-fair-catalog", var catalogDirectory])
{
    PinnedFunFairCatalogChecks.RunAsync(catalogDirectory).GetAwaiter().GetResult();
    return;
}
if (args is ["--pinned-related", var relatedDirectory])
{
    PinnedRelatedEvidenceChecks.Run(relatedDirectory);
    return;
}
if (args is ["--pinned-related-discovery", var relatedSource])
{
    PinnedRelatedDiscoveryChecks.RunAsync(relatedSource).GetAwaiter().GetResult();
    return;
}
if (args is ["--pinned-related-catalog", var relatedCatalog])
{
    PinnedRelatedCatalogChecks.RunAsync(relatedCatalog).GetAwaiter().GetResult();
    return;
}
if (args is ["--synthetic-acquisition"])
{
    DiscoveryChecks.CheckSyntheticArchiveAsync().GetAwaiter().GetResult();
    return;
}
if (args.Length != 0)
    throw new ArgumentException("Use no arguments for in-memory checks, --synthetic-acquisition for generated files or --pinned-groups, --pinned-scripts, --pinned-browser, --pinned-acquisition, --pinned-discovery, --pinned-archive-discovery, --pinned-fun-fair-catalog, --pinned-related, --pinned-related-discovery or --pinned-related-catalog with a directory.");

// Default checks use only synthetic Lua chunks and NOCHK v1 groups.
LuaOperandChecks.Run();
MessageEvidenceChecks.Run();
PinnedAcquisitionChecks.CheckPlan();
const ulong ownerId = 0xFE00000000000042, targetId = 0xAB00000000000042;
const string first = "11111111-2222-4333-8444-555555555555";
const string second = "aaaabbbb-cccc-4ddd-8eee-ffffffffffff";
const uint attributes = 0x08FD4173, value = 0x005C83B5, context = 0x0A65ACB4;
var revision = new SourceRevision("fixture-index", "fixture-volume");
var identity = new ResourceIdentity(revision.IndexContentId, 14);
var local = new FlowchartVariableOwner(ownerId, "");
int passed = 0;

void Check(bool condition, string what)
{
    if (!condition) throw new Exception(what);
    passed++;
}

void Reject<T>(Action action, string what, string? expected = null) where T : Exception
{
    try { action(); }
    catch (T ex)
    {
        Check(expected is null || ex.Message.Contains(expected, StringComparison.Ordinal), what + ": " + ex.Message);
        return;
    }
    throw new Exception("Accepted " + what);
}

FlowchartVariableContainer Read(byte[] input, FlowchartVariableOwner? owner = null,
    ResourceIdentity? key = null, SourceRevision? rev = null, SourceExtent? src = null,
    uint type = 19000, CancellationToken token = default)
{
    var row = new ResourceRecord(14, type, 1, 612, 0, 8192, input.Length, 0, "sample.dat");
    return FlowchartVariableBindingReader.Read(input, row, key ?? identity, rev ?? revision,
        src ?? Source(input), owner ?? local, token);
}

static SourceExtent Source(byte[] input) =>
    new("sample.dat", 8192, input.Length, Convert.ToHexString(SHA256.HashData(input)));

var a = Variable("shared_key", first);
var b = Variable("shared_key", second);
var pointer = Variable("binding", second, ObjectValue(targetId, ""));
var raw = Group(Owner(targetId, null, b), Owner(ownerId, "Scope", b), Owner(ownerId, null, a, pointer));
var copy = raw.ToArray();
var result = Read(raw);
Check(result.Owner == local && result.ContextExtent is null && result.Variables.Count == 2, "local owner");
Check(result.Identity == identity && result.Source == Source(raw) && result.Revision == revision &&
    result.GroupId == 612, "provenance");
var variable = result.Variables[0];
Check(variable.Name == "shared_key" && variable.Id == Guid.Parse(first), "paired fields");
Check(Encoding.UTF8.GetString(Slice(raw, variable.NameExtent)) == variable.Name &&
    Encoding.UTF8.GetString(Slice(raw, variable.IdExtent)) == first &&
    variable.EntryExtent.Container == identity && variable.EntryExtent.Offset > 27, "exact source spans");
Check(BitConverter.ToUInt64(Slice(raw, result.OwnerExtent)) == ownerId, "full unsigned bits");
Check(result.Variables[1].ObjectReference is { ContextExtent.Length: 0 } link &&
    link.Target == new FlowchartVariableOwner(targetId, "") &&
    BitConverter.ToUInt64(Slice(raw, link.ObjectIdExtent)) == targetId, "explicit local reference");
Check(Read(raw, new(targetId, "")).Variables.Single().Id == Guid.Parse(second), "same low bits, distinct owners");
var scoped = Read(raw, new(ownerId, "Scope"));
Check(scoped.ContextExtent is { Length: 5 } && scoped.Variables.Single().Id == Guid.Parse(second),
    "context disambiguates repeated owner and key");
Check(Read(Group(Owner(ownerId, "", a))).ContextExtent is { Length: 0 }, "authored empty declaration context");
var remote = Variable("other", first, ObjectValue(targetId, "Scope"));
Check(Read(Group(Owner(ownerId, null, remote))).Variables.Single().ObjectReference?.Target.Context == "Scope",
    "contextual target remains scoped");
var opaqueValue = Descriptor(value, 0x123456, Text(0x123, "unknown"));
var unknown = Group(Owner(ownerId, null, Variable("opaque", first, opaqueValue)));
var opaque = Read(unknown).Variables.Single();
Check(opaque.ValueTypeHash == 0x123456 && opaque.ObjectReference is null &&
    Slice(unknown, opaque.ValueAttributeExtent).SequenceEqual(opaqueValue), "opaque bytes locatable");
Check(raw.SequenceEqual(copy), "no input mutation");

Reject<InvalidDataException>(() => Read(raw, new(ownerId, "scope")), "wrong context case");
Reject<InvalidDataException>(() => Read(raw, new(0x42, "")), "truncated ID");
Reject<ArgumentException>(() => Read(raw, new(0, "")), "zero owner");
Reject<ArgumentException>(() => Read(raw, new(ownerId, null!)), "absent requested context");
Reject<InvalidDataException>(() => Read(raw, type: 63), "wrong type");
Reject<InvalidDataException>(() => Read(raw, key: identity with { Ordinal = 15 }), "foreign ordinal");
Reject<InvalidDataException>(() => Read(raw, key: identity with { MemberPath = "child" }), "member identity");
Reject<InvalidDataException>(() => Read(raw, rev: revision with { IndexContentId = "other" }), "foreign revision");
Reject<InvalidDataException>(() => Read(raw, src: Source(raw) with { Offset = 0 }), "foreign offset");
Reject<InvalidDataException>(() => Read(raw, src: Source(raw) with { RelativeSource = "elsewhere" }), "foreign volume");
Reject<InvalidDataException>(() => Read(raw, src: Source(raw) with { PayloadSha256 = null }), "no digest");
var changed = raw.ToArray();
changed[^1] ^= 1;
Reject<InvalidDataException>(() => Read(changed, src: Source(raw)), "digest mismatch");
Reject<InvalidDataException>(() => Read(raw[..^1]), "truncated envelope");
Reject<OperationCanceledException>(() => Read(raw, token: new(true)), "cancellation");
Reject<InvalidDataException>(() => Read(Group(Owner(ownerId, null, a), Owner(ownerId, "", b))), "duplicate owner");
Reject<InvalidDataException>(() => Read(Group(Obj(Int(0x4EBF4, 66)))), "narrow object declaration");
Reject<InvalidDataException>(() => Read(Group(Obj(Wide(0x4EBF4, ownerId), Int(context, 0)))), "wrong context type");

void Bad(string reason, params byte[][] variables) =>
    Reject<InvalidDataException>(() => Read(Group(Owner(ownerId, null, variables))), reason);

Bad("duplicate key ignoring case", a, Variable("SHARED_KEY", second));
Bad("duplicate ID", a, Variable("other", first));
Bad("malformed GUID", Variable("test", "anything"));
Bad("empty GUID", Variable("test", Guid.Empty.ToString()));
Bad("empty name", Variable("", first));
Bad("embedded null", Variable("x\0y", first));
Bad("missing context", Variable("test", first, Descriptor(value, 0x50DC364, Wide(0x90BADA4, targetId))));
Bad("narrow target", Variable("test", first, Descriptor(value, 0x50DC364, Int(0x90BADA4, 66), Text(context, ""))));
Bad("zero target", Variable("test", first, ObjectValue(0, "")));
Bad("duplicate context", Variable("test", first, Descriptor(value, 0x50DC364,
    Wide(0x90BADA4, targetId), Text(context, ""), Text(context, ""))));
Bad("missing ID", Entry(NameField("key"), IntValue()));
Bad("missing name", Entry(IdField(first), IntValue()));
Bad("missing value descriptor", Entry(NameField("key"), IdField(first)));
Bad("duplicate name descriptor", Entry(NameField("key"), NameField("key"), IdField(first), IntValue()));
Bad("duplicate scalar", Entry(Descriptor(0x54835, 0x48DDB57, Text(value, "x"), Text(value, "y")), IdField(first), IntValue()));
Bad("invalid UTF-8", Entry(Descriptor(0x54835, 0x48DDB57, StringBytes(value, [0xff])), IdField(first), IntValue()));
Bad("wrong string type", Entry(Descriptor(0x54835, 9, Text(value, "name")), IdField(first), IntValue()));
Bad("missing entry type", Obj(ListOf(attributes, NameField("key"), IdField(first), IntValue())));
Bad("separate entries cannot lend fields", Entry(NameField("key")), Entry(IdField(first), IntValue()));
// Two relative offsets target the same Name scalar, with no unreachable padding.
byte[] aliasedName = [0x88, .. U32(0), 4, 0, 0, 0, 19, 0, 0, 28, 0, 0, 37, 0, 0, 37,
    .. Int(0x69ED58, 0x48DDB57), .. Int(0x4F8E898, 0x54835), .. Text(value, "key")];
var aliased = Group(Owner(ownerId, null, Entry(aliasedName, IdField(first), IntValue())));
Reject<InvalidDataException>(() => Read(aliased), "aliased field", "Ambiguous variable field");
var excessive = Group(Owner(ownerId, null,
    Enumerable.Repeat(Obj(), FlowchartVariableBindingReader.MaximumVariables + 1).ToArray()));
Reject<InvalidDataException>(() => Read(excessive), "variable count bound", "Variable count limit");
var duplicateTable = Descriptor(0x8F7EE43, 0xEC5A5A9, ListOf(0x489889, a));
var duplicateComponent = Obj(Int(0x4F8E898, 0x28D1A2), ListOf(attributes, duplicateTable));
var duplicateContainers = Group(Obj(Wide(0x4EBF4, ownerId),
    ListOf(0x76023F3, duplicateComponent, duplicateComponent)));
Reject<InvalidDataException>(() => Read(duplicateContainers), "duplicate container", "Duplicate variable marker");
var nonVariable = Obj(Int(0x4F8E898, 99), ListOf(attributes, duplicateTable));
var decoy = Group(Obj(Wide(0x4EBF4, ownerId), ListOf(0x76023F3, nonVariable)));
Reject<InvalidDataException>(() => Read(decoy), "unrelated component", "Missing variable marker");
Console.WriteLine($"Passed {passed} synthetic flowchart binding checks.");
CheckTargetedLookup();
BrowserEvidenceChecks.Run();
DiscoveryChecks.Run();
RelatedEvidenceChecks.Run();
DiscoveryChecks.RunRelatedDiscovery();

void CheckTargetedLookup()
{
    int start = passed;
    const string third = "77d54a7c-5826-4b5f-bba3-b2ce7d346e22";
    const string fourth = "201cf234-b3e1-48cb-8fe8-9c84a2bf625f";
    const uint boolKind = 0x0773788C;
    var wanted = Guid.Parse(first);
    var target = Variable("target", first, Descriptor(value, boolKind));
    var other = Variable("repeat", second);
    var repeated = Variable("repeat", third);
    byte[] Table(params byte[][] entries) => Group(Owner(ownerId, null, entries));
    FlowchartVariableContainer Lookup(byte[] input, Guid? id = null, uint kind = boolKind,
        FlowchartVariableOwner? owner = null, SourceExtent? source = null, CancellationToken token = default) =>
        FlowchartVariableBindingReader.ReadById(input,
            new ResourceRecord(14, 19000, 1, 612, 0, 8192, input.Length, 0, "sample.dat"),
            identity, revision, source ?? Source(input), owner ?? local, id ?? wanted, kind, token);

    var bytes = Table(other, target, repeated);
    var before = bytes.ToArray();
    Reject<InvalidDataException>(() => Read(bytes), "strict reader still rejects repeated names", "Ambiguous variable");
    var one = Lookup(bytes);
    Check(one.SelectedVariableId == wanted && one.Variables is [{ Name: "target", ValueTypeHash: boolKind }] &&
        one.Variables[0].Id == wanted, "typed projection of one unique GUID");
    Check(one.Owner == local && one.Identity == identity && one.Revision == revision && one.Source == Source(bytes) &&
        Encoding.UTF8.GetString(Slice(bytes, one.Variables[0].IdExtent)) == first &&
        Encoding.UTF8.GetString(Slice(bytes, one.Variables[0].NameExtent)) == "target", "target source and field spans");
    var duplicate = one.UnrelatedCollisions.Single();
    Check(duplicate.Kind == FlowchartVariableCollisionKind.ExactName &&
        duplicate.First.Offset < duplicate.Duplicate.Offset && duplicate.First.Container == identity &&
        Encoding.UTF8.GetString(Slice(bytes, duplicate.First)) == "repeat" &&
        Encoding.UTF8.GetString(Slice(bytes, duplicate.Duplicate)) == "repeat", "both colliding name spans");
    var join = FlowchartRelatedEvidenceReader.Read(revision, local, wanted, [one], []);
    Check(join.Status == FlowchartRelatedStatus.NoPairInScope && join.UnrelatedCollisions.SequenceEqual(one.UnrelatedCollisions),
        "declaration diagnostic survives the join without inventing an access");
    Check(FlowchartRelatedEvidenceReader.Read(revision, local, Guid.Parse(second), [one], []).Status ==
        FlowchartRelatedStatus.Unresolved, "projection cannot answer another lookup");
    Check(Lookup(Table(other, Variable("REPEAT", third), target)).UnrelatedCollisions.Single().Kind ==
        FlowchartVariableCollisionKind.CaseInsensitiveName, "unrelated folded-name collision");
    var idCollision = Table(target, other, Variable("another", second));
    Reject<InvalidDataException>(() => Read(idCollision), "strict duplicate ID", "Ambiguous variable");
    Check(Lookup(idCollision).UnrelatedCollisions.Single().Kind == FlowchartVariableCollisionKind.Id,
        "unrelated duplicate GUID reported");
    Check(Lookup(Table(other, repeated, Variable("repeat", fourth), target)).UnrelatedCollisions.Count == 2,
        "do not stop on the first collision");
    Check(Lookup(Group(Owner(ownerId, "foreign", target), Owner(ownerId, null, target))).UnrelatedCollisions.Count == 0,
        "same target in a different context stays separate");
    Reject<InvalidDataException>(() => Lookup(Table(target, target)), "duplicate target", "Ambiguous requested");
    Reject<InvalidDataException>(() => Lookup(Table(target, Variable("renamed", first))), "conflicting target ID");
    Reject<InvalidDataException>(() => Lookup(Table(Variable("TARGET", second), target)), "target folded-name collision");
    Reject<InvalidDataException>(() => Lookup(Table(target, Variable("target", third))), "target exact-name collision");
    Reject<InvalidDataException>(() => Lookup(Table(other, Variable("repeat", third, Descriptor(value, boolKind)), target)),
        "conflicting name descriptors", "Conflicting variable type");
    Reject<InvalidDataException>(() => Lookup(Table(target, other, Variable("another", second, Descriptor(value, boolKind)))),
        "conflicting duplicate ID descriptors", "Conflicting variable type");
    Reject<InvalidDataException>(() => Lookup(bytes, kind: 0x73E7C12), "wrong target type", "Unexpected requested");
    Reject<InvalidDataException>(() => Lookup(bytes, Guid.Parse(fourth)), "absent target", "Requested variable ID missing");
    Reject<InvalidDataException>(() => Lookup(Table(target, Entry(NameField("broken"), IntValue()))),
        "malformed unrelated entry after match");
    Reject<InvalidDataException>(() => Lookup(Table(target, Variable("broken", "not-a-guid"))), "malformed ID after match");
    Reject<InvalidDataException>(() => Lookup(Table(Entry(NameField("target"), IdField(first)))), "missing target descriptor");
    Reject<InvalidDataException>(() => Lookup(Table(target, Variable("broken", second, ObjectValue(0, "")))),
        "malformed unrelated reference");
    Reject<InvalidDataException>(() => Lookup(Group(Owner(ownerId, null, target), Owner(ownerId, "", other))),
        "ambiguous owner");
    Reject<InvalidDataException>(() => Lookup(bytes, owner: new(ownerId, "different")), "foreign context");
    Reject<InvalidDataException>(() => Lookup(bytes, source: Source(bytes) with { Offset = 12 }), "foreign extent");
    Reject<InvalidDataException>(() => Lookup(bytes, source: Source(bytes) with { PayloadSha256 = new string('a',64) }),
        "changed bytes");
    Reject<ArgumentException>(() => Lookup(bytes, Guid.Empty), "empty target GUID");
    Reject<ArgumentOutOfRangeException>(() => Lookup(bytes, kind: 0), "missing expected type");
    Reject<OperationCanceledException>(() => Lookup(bytes, token: new(true)), "cancelled targeted lookup");
    Check(before.SequenceEqual(bytes), "unchanged source bytes");
    Console.WriteLine($"Passed {passed - start} synthetic targeted lookup checks.");
}

static ReadOnlySpan<byte> Slice(byte[] bytes, DecodedExtent e) =>
    bytes.AsSpan(checked((int)e.Offset), checked((int)e.Length));

static byte[] Group(params byte[][] objects)
{
    var payload = Obj(ListOf(0x590BAE3, objects));
    return [.. "QZIP\0NOCHK___"u8, .. U32(1), .. U32((uint)payload.Length + 6), 0, 0,
        .. U32((uint)payload.Length), .. payload];
}

static byte[] Owner(ulong id, string? scope, params byte[][] vars)
{
    var table = Descriptor(0x8F7EE43, 0xEC5A5A9, ListOf(0x489889, vars));
    var components = ListOf(0x76023F3, Obj(Int(0x4F8E898, 0x28D1A2), ListOf(attributes, table)));
    return scope is null ? Obj(Wide(0x4EBF4, id), components) :
        Obj(Wide(0x4EBF4, id), Text(context, scope), components);
}

static byte[] Variable(string name, string id, byte[]? data = null) =>
    Entry(IdField(id), data ?? IntValue(), NameField(name));
static byte[] Entry(params byte[][] fields) => Obj(Int(0x69ED58, 0x3A9E904), ListOf(attributes, fields));
static byte[] NameField(string name) => Descriptor(0x54835, 0x48DDB57, Text(value, name));
static byte[] IdField(string id) => Descriptor(0x4F4, 0x48DDB57, Text(value, id));
static byte[] IntValue() => Descriptor(value, 0x73E7C12);
static byte[] ObjectValue(ulong id, string scope) => Descriptor(value, 0x50DC364,
    Wide(0x90BADA4, id), Text(context, scope));
static byte[] Descriptor(uint marker, uint type, params byte[][] fields) =>
    Obj([Int(0x69ED58, type), Int(0x4F8E898, marker), .. fields]);
static byte[] Int(uint hash, uint number) => [0xA1, .. U32(hash), .. U32(number)];
static byte[] Wide(uint hash, ulong number) => [0xB1, .. U32(hash), .. BitConverter.GetBytes(number)];
static byte[] U32(uint value) => BitConverter.GetBytes(value);
static byte[] Text(uint hash, string text) => StringBytes(hash, Encoding.UTF8.GetBytes(text));
static byte[] StringBytes(uint hash, byte[] data) => [0x83, .. U32(hash), .. U32((uint)data.Length), .. data];
static byte[] Obj(params byte[][] fields) => Container(0x88, 0, fields);
static byte[] ListOf(uint hash, params byte[][] entries) => Container(0x89, hash, entries);

static byte[] Container(byte tag, uint hash, byte[][] children)
{
    using var buffer = new MemoryStream();
    using var writer = new BinaryWriter(buffer);
    writer.Write(tag);
    writer.Write(hash);
    writer.Write(checked((ushort)children.Length));
    var offset = 7 + 3 * children.Length;
    foreach (var child in children)
    {
        writer.Write((byte)(offset >> 16));
        writer.Write((byte)(offset >> 8));
        writer.Write((byte)offset);
        offset += child.Length;
    }
    foreach (var child in children) writer.Write(child);
    return buffer.ToArray();
}
