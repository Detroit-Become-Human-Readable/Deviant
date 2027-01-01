using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Kind = Deviant.Formats.Narrative.MovieRelativeTargetKind;
using Node = Deviant.Formats.Narrative.QdPropertyValueNode;
using Tag = Deviant.Formats.Narrative.QdPropertyValueKind;

namespace Deviant.Formats.Narrative;

/// <summary>Read explicitly selected animation frames from one immutable 4288 snapshot.
/// No archive I/O, registry search, invocation or scene-space matrix construction.</summary>
public static partial class MovieAddressEvidenceReader
{
    public const int MaximumActions = 2048;
    public const int MaximumTrailerBytes = 2 << 20;
    public const long MaximumPropertyBytes = 32L << 20;

    /// <summary>Offsets must name distinct MOVIE_PLAY_ANIM_ACTION frames, not enclosing list offsets.
    /// The caller pins the archive revision. The reader checks the payload hash and sorts by script offset.
    /// Invalid framing rejects the request. A broken individual target is reported on its own actions.</summary>
    public static MovieAddressEvidence Read(byte[] script, ResourceRecord row, ResourceIdentity identity,
        SourceRevision revision, SourceExtent source, IReadOnlyList<int> animationOffsets,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(animationOffsets);
        token.ThrowIfCancellationRequested();
        if (animationOffsets.Count is < 1 or > MaximumActions)
            throw new InvalidDataException("Selected animation count outside address inspection limit.");
        var (body, trailer, references, resolver) = OpenScript(script, row, identity, revision, source, token);
        uint Word(int at) => BinaryPrimitives.ReadUInt32LittleEndian(script.AsSpan(at));
        var timeline = new MovieTimelineReader();
        var targets = new Dictionary<ulong, MovieRelativeTarget>();
        var actions = new List<MovieActionAddress>();
        int previousEnd = body;
        foreach (int start in animationOffsets.Order())
        {
            token.ThrowIfCancellationRequested();
            if (start < previousEnd || start > trailer - 8 || Word(start) != 0xFBA || Word(start + 4) != 6)
                throw new InvalidDataException("Overlapping or invalid animation action location.");
            var action = timeline.DecodeActionFromSnapshot(row.Type, script, start, token);
            if (action.EndOffset > trailer || action.AnimationReference is not { Type: 2033, Id: > 0 } clip ||
                references.GetValueOrDefault(clip) != 1 || action.StoredAliasKeys is not { } keys ||
                action.StoredAliasKeysOffset is not int at)
                throw new InvalidDataException("Unqualified animation action or clip reference.");
            previousEnd = action.EndOffset;
            if (!targets.TryGetValue(keys.Secondary, out var target))
                targets.Add(keys.Secondary, target = resolver.Resolve(keys.Secondary));
            actions.Add(new(start, previousEnd, Hash(action.EncodedAction.Span), clip, keys, at, target));
        }
        token.ThrowIfCancellationRequested();
        return new(identity, row.Id, revision, source, trailer, Hash(script.AsSpan(trailer)), actions.AsReadOnly());
    }

    /// <summary>Validate direct external targets and local fallback items against one
    /// pinned movie. Reject a script-local shadow or conflicting alias slot.</summary>
    public static void VerifyExternalReferences(byte[] script, ResourceRecord row, ResourceIdentity identity,
        SourceRevision revision, SourceExtent source, IReadOnlyList<MovieAliasEntry> external,
        IReadOnlyList<MovieStoredObjectTarget> items, CancellationToken token = default)
    {
        if (external.Count is < 1 or > MaximumActions || items.Count is < 1 or > MaximumActions)
            throw new InvalidDataException("Invalid external reference scope.");
        VerifyReferences(script, row, identity, revision, source, external, items, token);
    }

    /// <summary>Check unique direct registry aliases without requiring a local fallback item.</summary>
    public static void VerifyExternalAliases(byte[] script, ResourceRecord row, ResourceIdentity identity,
        SourceRevision revision, SourceExtent source, IReadOnlyList<MovieAliasEntry> external,
        CancellationToken token = default)
    {
        if (external.Count is < 1 or > MaximumActions || external.Select(a => a.Key).Distinct().Count() != external.Count)
            throw new InvalidDataException("Invalid direct alias scope.");
        VerifyReferences(script, row, identity, revision, source, external, [], token);
    }

    private static void VerifyReferences(byte[] script, ResourceRecord row, ResourceIdentity identity,
        SourceRevision revision, SourceExtent source, IReadOnlyList<MovieAliasEntry> external,
        IReadOnlyList<MovieStoredObjectTarget> items, CancellationToken token)
    {
        var resolver = OpenScript(script, row, identity, revision, source, token).Objects;
        try
        {
            foreach (var alias in external)
            {
                token.ThrowIfCancellationRequested();
                var target = resolver.Resolve(alias.Key, false);
                if (target is not { Kind: Kind.DirectObject, Primary: { ObjectId: > 0 } primary } ||
                    target.AliasGuidOffset != alias.ValueOffset || alias.NestedKey.Status != MovieAliasNestedKeyStatus.Unique ||
                    alias.NestedKey.Key != primary.ObjectId ||
                    alias.NestedKey.ValueOffset != primary.ObjectIdOffset || alias.NestedKey.Context != primary.Context ||
                    resolver.ObjectByGuid(primary.ObjectId.Value) != null)
                    throw new InvalidDataException("Expected a unique external registry reference.");
            }
            VerifyItems(resolver,items,token);
        }
        catch (Refusal error) { throw new InvalidDataException("Unqualified movie references.", error); }
    }

    /// <summary>Recheck an isolated item without requiring a shared external address.</summary>
    public static void VerifyFallbackItem(byte[] script,ResourceRecord row,ResourceIdentity identity,SourceRevision revision,
        SourceExtent source,MovieStoredObjectTarget item,MovieTypedReference clip,CancellationToken token=default)
    {
        var (_,_,references,resolver)=OpenScript(script,row,identity,revision,source,token);
        if(clip.Type!=2033||references.GetValueOrDefault(clip)!=1||references.GetValueOrDefault(new(3,item.CatalogId))!=1)
            throw new InvalidDataException("Expected unique typed item and clip references.");
        try{VerifyItems(resolver,[item],token);}
        catch(Refusal error){throw new InvalidDataException("Unqualified fallback object.",error);}
    }

    private static void VerifyItems(Resolver resolver, IReadOnlyList<MovieStoredObjectTarget> items, CancellationToken token)
    {
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (item.Kind != MovieStoredObjectTargetKind.Fallback ||
                resolver.Resolve(item.AliasKey, false) is not { Kind: Kind.FallbackObject, Fallback: { } reference } ||
                reference.ObjectId != item.ObjectGuid || reference.ObjectIdOffset != item.AliasTargetOffset ||
                reference.Context != item.Context || resolver.ObjectByGuid(item.ObjectGuid) is not { } obj ||
                resolver.Required(obj, 0x076023F3) is not { ChildCount: 1 } components ||
                resolver.Required(obj, 0x0004EBF4).ValueExtent?.Offset != item.ObjectGuidOffset)
                throw new InvalidDataException("Each item needs a unique script-local fallback object.");
            var instance = resolver.Match(components, 0x08DE9AD5);
            var catalog = resolver.Match(resolver.Required(instance, 0x08FD4173), 0x098A8317, 0x000106C5);
            var type = resolver.Required(catalog, 0x5C065);
            var id = resolver.Required(catalog, 0x4F4);
            if (Resolver.Integer(type) != 3 || Resolver.Integer(id) != item.CatalogId ||
                type.ValueExtent?.Offset != item.CatalogTypeOffset || id.ValueExtent?.Offset != item.CatalogIdOffset)
                throw new InvalidDataException("The stored item catalog changed.");
        }
    }

    // A script's alias and object namespaces are shared by multiple kinds of action.
    internal static (int Body, int Trailer, Dictionary<MovieTypedReference,int> References, Resolver Objects)
        OpenScript(byte[] script, ResourceRecord row, ResourceIdentity identity, SourceRevision revision,
            SourceExtent source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        if (row.Type != MovieTimelineReader.ScriptResourceType || row.Validity != ResourceValidity.Valid ||
            row.Offset < 0 || row.Offset > long.MaxValue - script.Length || string.IsNullOrWhiteSpace(row.VolumeName) ||
            row.Ordinal < 0 || row.Ordinal != identity.Ordinal || identity.MemberPath != null ||
            identity.IndexContentId != revision.IndexContentId || string.IsNullOrWhiteSpace(revision.IndexContentId) ||
            string.IsNullOrWhiteSpace(revision.PhysicalSourceStamp) || source.Offset != row.Offset ||
            source.RelativeSource != row.VolumeName || source.Length != row.StoredSize || script.Length != row.StoredSize ||
            script.Length is < 29 or > MovieTimelineReader.MaximumBulkInputBytes ||
            !StringComparer.OrdinalIgnoreCase.Equals(source.PayloadSha256, Hash(script)))
            throw new InvalidDataException("Selected movie source does not match its receipt.");

        uint Word(int at) => BinaryPrimitives.ReadUInt32LittleEndian(script.AsSpan(at));
        uint size = Word(12), count = Word(16);
        if (!script.AsSpan(0, 8).SequenceEqual("COM_CONT"u8) || Word(8) != 6 || count > 4096 ||
            size < 4 + count * 9 || size > script.Length - 16 || !script.AsSpan(^3).SequenceEqual("\0\0\0"u8))
            throw new InvalidDataException("Unqualified movie container.");
        var references = new Dictionary<MovieTypedReference, int>();
        for (int i = 0; i < count; i++)
        {
            int at = 20 + i * 9;
            var key = new MovieTypedReference(Word(at), Word(at + 4));
            references[key] = references.GetValueOrDefault(key) + 1;
        }

        int body = (int)size + 16;
        int trailer = -1;
        // A final length-prefixed text field can also end at the trailer terminator.
        // Require room for the QD root object header and its actual object tag.
        for (int p = body; p <= script.Length - 16; p++)
        {
            if ((p & 4095) == 0) token.ThrowIfCancellationRequested();
            if (script[p] != 0 || script[p + 1] != 0 || Word(p + 2) != script.Length - p - 9 ||
                script[p + 6] is not (0x88 or 0xC8)) continue;
            if (trailer >= 0) throw new InvalidDataException($"Ambiguous movie trailers at {trailer} and {p} of {script.Length}.");
            trailer = p;
        }
        if (trailer < 0 || script.Length - trailer > MaximumTrailerBytes)
            throw new InvalidDataException("Missing or oversized movie trailer.");
        int length = script.Length - trailer - 9;
        var decoded = new QdPropertyValueReader().Read(script.AsMemory(trailer + 6, length), identity, revision,
            new(identity, trailer + 6, length), [source], new(MaximumPayloadBytes: MaximumTrailerBytes,
                MaximumStringBytes: 65536, MaximumNodes: 50000, MaximumEdges: 50000,
                MaximumRetainedBytes: MaximumPropertyBytes), token);
        if (decoded.Value is not { } doc || doc.ConsumedExtent.Length != length)
            throw new InvalidDataException("Incomplete movie address property tree.");
        return (body, trailer, references, new Resolver(doc, token));
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal sealed class Refusal(Kind kind, string reason) : Exception(reason)
    {
        internal Kind Kind { get; } = kind;
    }

    internal sealed class Resolver
    {
        private const uint GuidField = 0x4EBF4, Parent = 0xC5D8374, Label = 0x5278BC, Components = 0x76023F3,
            Attributes = 0x8FD4173, Properties = 0x6CCD6A3, Marker = 0x4F8E898, TypeHash = 0x69ED58,
            ObjectId = 0x90BADA4, Context = 0xA65ACB4;
        private readonly CancellationToken token;
        private readonly ILookup<string, Node> children;
        private readonly Dictionary<ulong, Node> objects = [];
        private readonly HashSet<ulong> duplicates = [];
        private readonly Dictionary<ulong, MovieStoredAddress?> addresses = [];
        private readonly List<ulong> aliasGroups = [];

        public Resolver(QdPropertyValueDocument doc, CancellationToken token)
        {
            this.token = token;
            var nodes = doc.Nodes.ToDictionary(n => n.NodeId);
            children = doc.ChildEdges.ToLookup(e => e.ParentNodeId, e => nodes[e.TargetNodeId]);
            try
            {
                var root = nodes[doc.RootNodeId];
                if (root.Kind != Tag.Object) throw Malformed("Expected a movie object root.");
                foreach (var obj in Members(Required(root, 0x590BAE3)))
                {
                    ulong id = GuidOf(obj);
                    if (!objects.TryAdd(id, obj)) duplicates.Add(id);
                    if (Optional(obj, Label) is { Kind: Tag.String, StringIsValidUtf8: true, StringDisplay: "Aliases" } &&
                        Integer(Required(obj, Parent)) == 0) aliasGroups.Add(id);
                }
            }
            catch (Refusal error) { throw new InvalidDataException(error.Message, error); }
        }

        internal Node? ObjectByGuid(ulong key) => duplicates.Contains(key)
            ? throw Ambiguous("Repeated target GUID in root Objects.") : objects.GetValueOrDefault(key);

        public MovieRelativeTarget Resolve(ulong key, bool resolveAddress = true)
        {
            if (key == 0) return new(Kind.Null, "No stored RelativeTo key.");
            long? aliasOffset = null;
            MovieAddressReference? primary = null, fallback = null;
            MovieAddressSlot? slot = null;
            try
            {
                if (aliasGroups.Count == 0 || !objects.TryGetValue(key, out var alias))
                    throw new Refusal(Kind.MissingAlias, "No matching script-local alias.");
                if (aliasGroups.Count != 1 || duplicates.Contains(aliasGroups[0]) || duplicates.Contains(key))
                    throw Ambiguous("Repeated alias group or alias GUID.");
                if (Integer(Required(alias, Parent)) != aliasGroups[0])
                    throw new Refusal(Kind.MissingAlias, "Object is outside the script alias group.");
                aliasOffset = Required(alias, GuidField).ValueExtent!.Offset;
                var component = Match(Required(alias, Components), 0x93609D3);
                var attributes = Required(component, Attributes);
                primary = Reference(attributes, 0x8E0A244);
                fallback = Reference(attributes, 0xDDDAA74);
                bool direct = primary.ObjectId is > 0;
                if (direct && fallback.ObjectId is > 0)
                    throw Ambiguous("Both primary and fallback references are populated.");
                var target = direct ? primary : fallback;
                if (target.ObjectId is not > 0)
                    throw new Refusal(Kind.MissingTarget, "Both reference slots are unassigned.");
                slot = direct ? MovieAddressSlot.Primary : MovieAddressSlot.Fallback;
                if (!GameObjectRegistryReader.ExplicitLocal(target.Context))
                    throw new Refusal(Kind.NonLocalContext, "Target context is not explicitly local.");
                ulong id = target.ObjectId.Value;
                if (duplicates.Contains(id)) throw Ambiguous("Repeated target GUID in root Objects.");
                if (!resolveAddress)
                    return new(direct ? Kind.DirectObject : Kind.FallbackObject, null, aliasOffset, primary, fallback, slot);
                if (!addresses.TryGetValue(id, out var address))
                    addresses.Add(id, address = objects.TryGetValue(id, out var obj) ? Address(obj) : null);
                if (address is null)
                    return new(direct ? Kind.DirectObject : Kind.FallbackObject,
                        "Stored object reference only. No local address transform qualified.", aliasOffset, primary, fallback, slot);
                return new(Kind.AddressCandidate, null, aliasOffset, primary, fallback, slot, address);
            }
            catch (Refusal error) { return new(error.Kind, error.Message, aliasOffset, primary, fallback, slot); }
        }

        private MovieAddressReference Reference(Node attributes, uint marker)
        {
            var attr = Match(attributes, marker, 0x50DC364);
            var id = Optional(attr, ObjectId);
            var scope = Optional(attr, Context);
            ulong? key = id is null ? null : Integer(id);
            if (key is > 0 && id!.RawValueBytes.Length != 8) throw Malformed("Truncated object ID.");
            var context = MovieAliasEvidenceReader.ReadContext(scope is null ? [] : [scope], token);
            if (context.Status == MovieAliasTargetContextStatus.Unavailable && (id != null || scope != null))
                throw Malformed("Invalid or absent reference context.");
            if (key is null && scope != null) throw Malformed("Context without object ID.");
            if (key == 0 && !GameObjectRegistryReader.ExplicitLocal(context))
                throw Malformed("Unassigned reference has a nonlocal context.");
            return new(attr.HeaderExtent.Offset, key, id?.ValueExtent?.Offset, context);
        }

        internal MovieStoredAddress? Address(Node obj)
        {
            var components = Optional(obj, Components);
            if (components is null || Find(components, 0x58DD3B3) is not { } address) return null;
            if (Optional(obj, Context) is { } scope &&
                !GameObjectRegistryReader.ExplicitLocal(MovieAliasEvidenceReader.ReadContext([scope], token)))
                throw new Refusal(Kind.NonLocalContext, "Address declares a foreign context.");
            var transform = Match(Required(address, Properties), 0x859AD0D, 0xFB1FD4D);
            var attrs = Required(transform, Attributes);
            var position = Match(attrs, 0x6A0AB2E, 0xAD40314);
            var rotation = Match(attrs, 0x6A8ABCE, 0x10C1DB3);
            var scale = Find(attrs, 0x599825, 0xAD40314);
            return new(GuidOf(obj), Required(obj, GuidField).ValueExtent!.Offset, address.HeaderExtent.Offset,
                transform.HeaderExtent.Offset, Vector(position, true),
                new(Number(Required(rotation, 0x4EB74)), Number(Required(rotation, 0x570A98)),
                    Number(Required(rotation, 0x5962C)), rotation.HeaderExtent.Offset),
                scale is null ? null : Vector(scale, false))
            {
                LiteralTransformOnly = scale != null && components!.ChildCount == 1 &&
                    Required(address, Properties).ChildCount == 1 && attrs.ChildCount == 3 &&
                    Only(obj, Parent, GuidField, Label, Components) &&
                    Only(address, Marker, GuidField, Properties) && Only(transform, TypeHash, Marker, GuidField, Attributes) &&
                    Only(position, TypeHash, Marker, GuidField, 'X', 'Y', 'Z', 'W') &&
                    Only(rotation, TypeHash, Marker, GuidField, 0x4EB74, 0x570A98, 0x5962C) &&
                    Only(scale, TypeHash, Marker, GuidField, 'X', 'Y', 'Z', 'W')
            };
        }

        internal bool Only(Node parent, params uint[] allowed) =>
            children[parent.NodeId].All(child => !child.IsAliased && allowed.Contains(child.PropertyNameHash));

        private MovieAddressVector Vector(Node attribute, bool requireXyz)
        {
            MovieAddressNumber? Axis(uint hash, bool required) =>
                (required ? Required(attribute, hash) : Optional(attribute, hash)) is { } node ? Number(node) : null;
            return new(Axis('X', requireXyz), Axis('Y', requireXyz), Axis('Z', requireXyz), Axis('W', false),
                attribute.HeaderExtent.Offset);
        }

        private static MovieAddressNumber Number(Node node)
        {
            if (node is not { Kind: Tag.Number, NumericIsFinite: true, NumberEncoding: { } encoding,
                NumericBits: { } bits, ValueExtent: { } extent }) throw Malformed("Invalid transform scalar.");
            double value = encoding switch
            {
                QdPropertyNumberEncoding.SignedInteger => node.SignedIntegerValue!.Value,
                QdPropertyNumberEncoding.ScaledInt16Hundredths => node.ScaledIntegerValue!.Value / 100d,
                QdPropertyNumberEncoding.Float32 => BitConverter.UInt32BitsToSingle((uint)bits),
                QdPropertyNumberEncoding.Float64 => BitConverter.UInt64BitsToDouble(bits),
                _ => throw Malformed("Unsupported transform scalar.")
            };
            return new(value, encoding, bits, extent.Offset);
        }

        internal ulong GuidOf(Node obj) => Required(obj, GuidField) is
            { Kind: Tag.SignedInteger, RawValueBytes.Length: 8, NumericBits: > 0 } id
                ? id.NumericBits.Value : throw Malformed("Missing full-width root object GUID.");

        internal static ulong Integer(Node node) => node is { Kind: Tag.SignedInteger, SignedIntegerValue: { } n }
            ? unchecked((ulong)n) : throw Malformed("Expected integer reference field.");

        internal Node Match(Node list, uint marker, uint? type = null) =>
            Find(list, marker, type) ?? throw Malformed($"Missing descriptor {marker:X8}.");

        internal Node? Find(Node list, uint marker, uint? type = null)
        {
            Node? found = null;
            foreach (var obj in Members(list))
            {
                if (Integer(Required(obj, Marker)) != marker) continue;
                if (found != null) throw Ambiguous($"Duplicate descriptor {marker:X8}.");
                if (type.HasValue && Integer(Required(obj, TypeHash)) != type)
                    throw Malformed($"Wrong type for descriptor {marker:X8}.");
                found = obj;
            }
            return found;
        }

        internal IEnumerable<Node> Members(Node list)
        {
            if (list.Kind != Tag.Array) throw Malformed("Expected typed object array.");
            foreach (var child in children[list.NodeId])
            {
                token.ThrowIfCancellationRequested();
                if (child.IsAliased) throw Ambiguous("Shared array member.");
                if (child is not { Kind: Tag.Object, PropertyNameHash: 0 }) throw Malformed("Invalid array member.");
                yield return child;
            }
        }

        internal Node Required(Node parent, uint hash) =>
            Optional(parent, hash) ?? throw Malformed($"Missing field {hash:X8}.");

        internal Node? Optional(Node parent, uint hash)
        {
            var fields = children[parent.NodeId].Where(n => n.PropertyNameHash == hash).Take(2).ToArray();
            if (fields.Length > 1 || fields is [{ IsAliased: true }]) throw Ambiguous($"Ambiguous field {hash:X8}.");
            return fields.FirstOrDefault();
        }

        private static Refusal Malformed(string reason) => new(Kind.Malformed, reason);
        private static Refusal Ambiguous(string reason) => new(Kind.Ambiguous, reason);
    }
}
