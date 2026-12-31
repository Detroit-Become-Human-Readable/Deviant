using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Node = Deviant.Formats.Narrative.QdPropertyValueNode;
using Resolver = Deviant.Formats.Narrative.MovieAddressEvidenceReader.Resolver;
using Refusal = Deviant.Formats.Narrative.MovieAddressEvidenceReader.Refusal;
using Status = Deviant.Formats.Narrative.MovieConditionStatus;

namespace Deviant.Formats.Narrative;

public static class MovieConditionReader
{
    public const int MaximumActions = 256, MaximumGroups = 16, MaximumGroupBytes = 12 << 20;
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Read exact selected frames only. Refuse invalid framing instead of searching for a nearby pair.</summary>
    public static MovieConditionGraph Read(byte[] script, ResourceRecord row, ResourceIdentity identity,
        SourceRevision revision, SourceExtent source, IReadOnlyList<int> offsets, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(offsets);
        token.ThrowIfCancellationRequested();
        if (offsets.Count is < 1 or > MaximumActions) throw new InvalidDataException("Condition action count limit.");
        var (body, trailer, _, objects) = MovieAddressEvidenceReader.OpenScript(script, row, identity, revision, source, token);
        var aliases = new Dictionary<ulong, MovieRelativeTarget>();
        var references = new List<MovieConditionReference>();
        var reader = new MovieTimelineReader();
        int end = body;
        foreach (int start in offsets.Order())
        {
            token.ThrowIfCancellationRequested();
            if (start < end || start > trailer - 8 || BinaryPrimitives.ReadUInt32LittleEndian(script.AsSpan(start)) != 0x10F7)
                throw new InvalidDataException("Invalid or overlapping condition action.");
            var action = reader.DecodeActionFromSnapshot(row.Type, script, start, token);
            if (action.ScriptCondition is not { } keys || keys.PayloadOffset + 16 != action.EndOffset ||
                action.EndOffset > trailer) throw new InvalidDataException("Incomplete condition frame.");
            end = action.EndOffset;
            if (!aliases.TryGetValue(keys.RawConditionKey1, out var alias))
            {
                alias = keys.RawConditionKey1 == 0 ? new(MovieRelativeTargetKind.Null, "Zero condition alias key.") :
                    objects.Resolve(keys.RawConditionKey1, resolveAddress: false);
                aliases.Add(keys.RawConditionKey1, alias);
            }
            var status = alias.Kind switch
            {
                MovieRelativeTargetKind.DirectObject or MovieRelativeTargetKind.FallbackObject => Status.NeedsRegistry,
                MovieRelativeTargetKind.Null or MovieRelativeTargetKind.MissingTarget => Status.NoTarget,
                MovieRelativeTargetKind.MissingAlias => Status.MissingAlias,
                MovieRelativeTargetKind.NonLocalContext => Status.NonLocalContext,
                MovieRelativeTargetKind.Ambiguous => Status.Ambiguous,
                _ => Status.Malformed
            };
            var edge = new MovieConditionReference(start, end, Hash(action.EncodedAction.Span), action.PhysicalTiming,
                keys, alias, status, alias.Reason);
            if (status == Status.NeedsRegistry)
            {
                if (keys.RawConditionKey2 == 0)
                    edge = edge with { Status = Status.MissingExpression, Reason = "Zero expression entry key." };
                else edge = Lookup(objects, edge, identity, source, null, null, token);
            }
            references.Add(edge);
        }
        token.ThrowIfCancellationRequested();
        return new(identity, row.Id, revision, source, trailer, Hash(script.AsSpan(trailer)), references.AsReadOnly());
    }

    /// <summary>Only requests groups for unique, collection-qualified owners in an existing registry.
    /// A local owner with an absent or broken expression never falls through to a different declaration.</summary>
    public static async Task<MovieConditionGraph> ResolveExternalAsync(MovieConditionGraph graph,
        GameObjectRegistryGraph registry, Func<GameObjectRegistryGroup,CancellationToken,ValueTask<byte[]>> readGroup,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(readGroup);
        token.ThrowIfCancellationRequested();
        if (graph.References.Count > MaximumActions) throw new InvalidDataException("Condition action count limit.");
        var edges = graph.References.ToArray();
        var requests = new List<(int Index, GameObjectRegistryResolution Resolution)>();
        for (int i = 0; i < edges.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var edge = edges[i];
            if (edge.Status != Status.NeedsRegistry) continue;
            if (edge.Target is not { ObjectId: > 0 } target || !GameObjectRegistryReader.ExplicitLocal(target.Context))
                throw new InvalidDataException("Unqualified external condition request.");
            var resolved = registry.Resolve(target.ObjectId.Value, target.Context, graph.Revision);
            if (resolved.Status == GameObjectRegistryStatus.Foreign)
                throw new InvalidDataException("Foreign condition registry revision.");
            if (resolved.Status == GameObjectRegistryStatus.Unique)
            {
                requests.Add((i, resolved));
                continue;
            }
            edges[i] = edge with
            {
                Status = resolved.Status switch
                {
                    GameObjectRegistryStatus.Ambiguous => Status.Ambiguous,
                    GameObjectRegistryStatus.UnboundCollection => Status.UnboundCollection,
                    GameObjectRegistryStatus.Missing => Status.MissingOwner,
                    GameObjectRegistryStatus.ContextUnavailable => Status.NonLocalContext,
                    _ => Status.IncompleteScope
                },
                Reason = "Stored owner in supplied registry: " + resolved.Status
            };
        }

        int count = 0, bytes = 0;
        foreach (var batch in requests.GroupBy(r => r.Resolution.Group!.Identity).OrderBy(g => g.Key.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var group = batch.First().Resolution.Group!;
            if (group.Revision != graph.Revision || group.Identity.IndexContentId != graph.Script.IndexContentId ||
                group.Identity.MemberPath != null || group.Source.PayloadSha256 is not { Length: 64 } ||
                group.Source.Length is < 27 or > GameObjectRegistryReader.MaximumGroupBytes)
                throw new InvalidDataException("Invalid condition group receipt.");
            if (count == MaximumGroups || group.Source.Length > MaximumGroupBytes - bytes)
            {
                foreach (var (index, _) in batch)
                    edges[index] = edges[index] with { Status = Status.Limit, Reason = "Condition group budget reached." };
                continue;
            }
            count++;
            bytes += (int)group.Source.Length;
            var raw = await readGroup(group, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (raw.Length != group.Source.Length || !StringComparer.OrdinalIgnoreCase.Equals(Hash(raw),group.Source.PayloadSha256))
                throw new InvalidDataException("Condition group digest changed.");
            ResolveBatch(raw, group, batch, edges, token);
        }
        token.ThrowIfCancellationRequested();
        return graph with { References = Array.AsReadOnly(edges) };
    }

    private static void ResolveBatch(byte[] raw, GameObjectRegistryGroup group,
        IEnumerable<(int Index, GameObjectRegistryResolution Resolution)> batch, MovieConditionReference[] edges,
        CancellationToken token)
    {
        uint Word(int pos) => BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos));
        if (!raw.AsSpan(0,13).SequenceEqual("QZIP\0NOCHK___"u8) || Word(13)!=1 || Word(17)!=raw.Length-21 ||
            raw[21]!=0 || raw[22]!=0 || Word(23)!=raw.Length-27) throw new InvalidDataException("Invalid condition group envelope.");
        var tree = new QdPropertyValueReader().Read(raw.AsMemory(27),group.Identity,group.Revision,
            new(group.Identity,27,raw.Length-27),[group.Source],new(MaximumPayloadBytes:GameObjectRegistryReader.MaximumGroupBytes,
                MaximumNodes:400000,MaximumEdges:1000000,MaximumRetainedBytes:GameObjectRegistryReader.MaximumGroupDecodeBytes),token);
        if (tree.Value is not { } doc || doc.ConsumedExtent.Length != raw.Length-27)
            throw new InvalidDataException("Condition group could not be decoded.");
        var objects = new Resolver(doc,token);
        foreach (var (index, proof) in batch)
        {
            token.ThrowIfCancellationRequested();
            if (proof.Declaration is not { } owner || proof.Collection is not { } collection || proof.Membership is not { } member ||
                collection.Revision != group.Revision || collection.Identity.MemberPath != null ||
                collection.Source.PayloadSha256 is not { Length:64 } || member.Type != GameObjectRegistryReader.GroupType ||
                member.Id != group.NativeId || member.Extent.Container != collection.Identity ||
                member.Extent.Length != 8 || member.Extent.Offset < 25 || (member.Extent.Offset-25)%8 != 0 ||
                member.Extent.Offset > collection.Source.Length-8 || owner.GroupNativeId != group.NativeId ||
                owner.GroupIdentity != group.Identity || owner.Guid != edges[index].Target!.ObjectId)
                throw new InvalidDataException("Mismatched declaration or collection membership.");
            var membership = new MovieConditionMembership(group.NativeId,collection.Identity,collection.NativeId,
                collection.Source,member.Extent,proof.UsedNegativeMarkerCoverage);
            edges[index] = Lookup(objects,edges[index],group.Identity,group.Source,membership,owner.GuidExtent,token);
        }
    }

    private static MovieConditionReference Lookup(Resolver objects, MovieConditionReference edge, ResourceIdentity resource,
        SourceExtent source, MovieConditionMembership? membership, DecodedExtent? expectedGuid, CancellationToken token)
    {
        MovieConditionReference Fail(Status status, string reason) => edge with { Status = status, Reason = reason };
        const uint attributes=0x8FD4173, guid=0x4EBF4, entryType=0x54C1E0E;
        try
        {
            var id = edge.Target!.ObjectId!.Value;
            if (objects.ObjectByGuid(id) is not { } owner)
            {
                if (membership != null) throw new InvalidDataException("Registry owner missing in authenticated group.");
                return Fail(Status.NeedsRegistry,"No script-local object. A qualified registry owner is required.");
            }
            var ownerGuid = objects.Required(owner,guid).ValueExtent!;
            if (expectedGuid != null && ownerGuid != expectedGuid) throw new InvalidDataException("Registry GUID offset changed.");
            if (objects.Optional(owner,0xA65ACB4) is { } context &&
                !GameObjectRegistryReader.ExplicitLocal(MovieAliasEvidenceReader.ReadContext([context],token)))
                return Fail(Status.NonLocalContext,"Owner context differs from the local alias.");
            if (objects.Optional(owner,0x76023F3) is not { } components ||
                objects.Find(components,0x4C53493) is not { } component)
                return Fail(Status.MissingExpression,"Owner has no qualified expression component.");
            var expressions = objects.Match(objects.Required(component,attributes),0xCE513D3,0xEC5A5A9);
            if (Resolver.Integer(objects.Required(expressions,0x5C065)) != entryType)
                return Fail(Status.Malformed,"Unexpected expression array type.");
            var array = objects.Required(expressions,0x489889);
            Node? selected = null;
            foreach (var item in objects.Members(array))
            {
                if (objects.GuidOf(item) != edge.Keys.RawConditionKey2) continue;
                if (selected != null) return Fail(Status.Ambiguous,"Duplicate expression GUID in owner.");
                selected = item;
            }
            if (selected == null) return Fail(Status.MissingExpression,"No matching entry on the exact owner.");
            if (Resolver.Integer(objects.Required(selected,0x69ED58)) != entryType)
                return Fail(Status.Malformed,"Unexpected expression entry type.");
            var fields = objects.Required(selected,attributes);
            var expression = objects.Required(objects.Match(fields,0x8CE512E,0x48DDB57),0x5C83B5);
            if (expression is not { Kind: QdPropertyValueKind.String, StringIsValidUtf8: true, ValueExtent: { } extent })
                return Fail(Status.Malformed,"Invalid stored expression field.");
            string? name = null;
            // The optional display label is not part of either key.
            try
            {
                if (objects.Find(fields,0x54835,0x48DDB57) is { } label &&
                    objects.Optional(label,0x5C83B5) is { StringIsValidUtf8:true, StringDisplay:{Length:>0 and <=256} text } &&
                    !text.Any(char.IsControl)) name = text;
            }
            catch (Refusal) { name = null; }
            var declaration = new MovieExpressionDeclaration(resource,source,id,ownerGuid,component.HeaderExtent.Offset,
                array.HeaderExtent.Offset,edge.Keys.RawConditionKey2,objects.Required(selected,guid).ValueExtent!,name,
                extent,Hash(expression.RawValueBytes.Span),membership)
            {
                OwnerLabel = objects.Optional(owner,0x5278BC) is
                    { StringIsValidUtf8:true, StringDisplay:{Length:>0 and <=256} ownerName } &&
                    !ownerName.Any(char.IsControl) ? ownerName : null
            };
            return edge with { Status = membership == null ? Status.ScriptExpression : Status.RegistryExpression,
                Reason = null, Declaration = declaration };
        }
        catch (Refusal error)
        {
            return Fail(error.Kind == MovieRelativeTargetKind.Ambiguous ? Status.Ambiguous : Status.Malformed,error.Message);
        }
    }
}
