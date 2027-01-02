using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;

namespace Deviant.Formats.Narrative;

public sealed record GameObjectRegistryCatalog(uint CatalogId,DecodedExtent TypeExtent,DecodedExtent IdExtent);
public sealed record GameObjectRegistryChildPath(string StoredPath,ulong MeshGuid,MovieAliasTargetContextEvidence Context,
    DecodedExtent PathExtent,DecodedExtent MeshGuidExtent);
public enum GameObjectAuthoredPathStatus { Absent, Qualified, Malformed, Ambiguous }
public sealed record GameObjectAuthoredPathEntry(ulong Guid,uint Type,uint Id,DecodedExtent GuidExtent,DecodedExtent TypeExtent,DecodedExtent IdExtent);
public sealed record GameObjectAuthoredPath(ulong MeshGuid,MovieAliasTargetContextEvidence Context,DecodedExtent MeshGuidExtent,
    DecodedExtent ArrayExtent,IReadOnlyList<GameObjectAuthoredPathEntry> Entries);
public sealed record GameObjectRegistryObject(ResourceIdentity GroupIdentity,uint GroupNativeId,ulong Guid,ulong? ParentGuid,
    string? StoredLabel,DecodedExtent GuidExtent,GameObjectRegistryCatalog? Catalog,GameObjectRegistryChildPath? ChildPath){public GameObjectRegistryCatalog? CharacterCatalog{get;init;} public GameObjectAuthoredPath? AuthoredPath{get;init;} public GameObjectAuthoredPathStatus AuthoredPathStatus{get;init;}}
public sealed record GameObjectRegistryGroup(ResourceIdentity Identity,SourceRevision Revision,uint NativeId,SourceExtent Source,
    string? StoredName,string? GroupGuidText,IReadOnlyList<GameObjectRegistryObject> Objects,bool Complete,IReadOnlyList<string> Diagnostics);
public sealed record GameObjectRegistryCollectionMember(uint Type,uint Id,DecodedExtent Extent);
public sealed record GameObjectRegistryGuidMarker(ulong Guid,int ValueOffset);
public sealed record GameObjectRegistryCollection(ResourceIdentity Identity,SourceRevision Revision,uint NativeId,SourceExtent Source,
    IReadOnlyList<GameObjectRegistryCollectionMember> Members);

/// <summary>
/// Native GAME_OBJECT_GROUP (19000) and GAME_OBJECT_GROUP_COLLECTION (19001) metadata.
/// Read only the exact QD root Objects array. Component and attribute names are qualified native hash markers.
/// Unknown optional fields remain in their original source; no runtime activation or scene-node identity is inferred.
/// </summary>
public static class GameObjectRegistryReader
{
    public const uint GroupType=19000,CollectionType=19001;
    public const int MaximumGroupBytes=8*1024*1024,MaximumCollectionMembers=8192,MaximumAuthoredPathEntries=64;
    public const long MaximumGroupDecodeBytes=128L*1024*1024;
    private const uint ObjectsField=0x0590BAE3,NameField=0x00054835,GuidField=0x0004EBF4,
        ParentGuidField=0x0C5D8374,LabelField=0x005278BC,ComponentsField=0x076023F3,
        AttributesField=0x08FD4173,PropertiesField=0x06CCD6A3,IdHashField=0x04F8E898,
        TypeHashField=0x0069ED58,TypeField=0x0005C065,IdField=0x000004F4,
        ObjectIdField=0x090BADA4,ContextField=0x0A65ACB4,ValueField=0x005C83B5,PathField=0x000568A8,ArrayField=0x00489889;
    private const ulong MeshComponent=0x0B941A38,CharacterComponent=0x02DCBF62,ComInstanceAttribute=0x000106C5,CatalogAttribute=0x098A8317,
        ScriptObjectReference=0x0FCB7055,DynamicEntityPath=0x0B859988,QdTransform=0x080E6D0D,
        StringAttribute=0x048DDB57,GameObjectAttribute=0x050DC364,MeshAttribute=0x00053C98,ComInstanceArrayAttribute=0x0B3770A9;

    public static GameObjectRegistryGroup ReadGroup(byte[] raw,ResourceIdentity identity,SourceRevision revision,uint nativeId,
        SourceExtent source,CancellationToken token=default)
    {
        var doc=DecodeGroup(raw,identity,revision,source,token,out var physical);
        var nodes=doc.Nodes.ToDictionary(n=>n.NodeId);
        var children=doc.ChildEdges.ToLookup(e=>e.ParentNodeId,e=>nodes[e.TargetNodeId]);
        var root=nodes[doc.RootNodeId];
        if(root.Kind!=QdPropertyValueKind.Object||One(root,ObjectsField) is not {Kind:QdPropertyValueKind.Array} objects)
            throw new InvalidDataException("No unique root GAME_OBJECT_GROUP Objects array.");
        var records=new List<GameObjectRegistryObject>();var diagnostics=new List<string>();
        foreach(var obj in children[objects.NodeId])
        {
            token.ThrowIfCancellationRequested();
            var guid=One(obj,GuidField);
            if(obj.Kind!=QdPropertyValueKind.Object||obj.PropertyNameHash!=0||
                guid?.RawValueBytes.Length!=8||!Signed(guid,out var key)||key==0||guid.ValueExtent is null)
            {
                diagnostics.Add("Unqualified Objects member at "+obj.OwnExtent.Offset);
                continue;
            }
            ulong? parent=Signed(One(obj,ParentGuidField),out var parentValue)?parentValue:null;
            var label=Text(One(obj,LabelField));
            GameObjectRegistryCatalog? catalog=null,characterCatalog=null;GameObjectRegistryChildPath? childPath=null;GameObjectAuthoredPath? authoredPath=null;var authoredStatus=GameObjectAuthoredPathStatus.Absent;
            var mesh=Match(obj,ComponentsField,[(IdHashField,MeshComponent)]);
            if(mesh is not null)
            {
                var attribute=Match(mesh,AttributesField,[(TypeHashField,ComInstanceAttribute),(IdHashField,CatalogAttribute)]);
                if(attribute is not null)
                {
                    var type=One(attribute,TypeField);var id=One(attribute,IdField);
                    if(Signed(type,out ulong t)&&t==3&&Signed(id,out ulong c)&&c is >0 and <=uint.MaxValue&&
                        type!.ValueExtent is { } te&&id!.ValueExtent is { } ie)
                        catalog=new((uint)c,te,ie);
                }
            }
            // GC_CHARACTER registration and Catalog metadata prove a separate authored character catalog.
            // Never conflate this with GC_MESH scene-root lookup.
            var character=Match(obj,ComponentsField,[(IdHashField,CharacterComponent)]);
            if(character is not null)
            {
                var attribute=Match(character,AttributesField,[(TypeHashField,ComInstanceAttribute),(IdHashField,CatalogAttribute)]);
                if(attribute is not null)
                {
                    var type=One(attribute,TypeField);var id=One(attribute,IdField);
                    if(Signed(type,out ulong t)&&t==3&&Signed(id,out ulong c)&&c is >0 and <=uint.MaxValue&&type!.ValueExtent is {} te&&id!.ValueExtent is {} ie)
                        characterCatalog=new((uint)c,te,ie);
                }
            }
            var reference=Match(obj,ComponentsField,[(IdHashField,ScriptObjectReference)]);
            if(reference is not null)
            {
                var path=Match(reference,PropertiesField,[(TypeHashField,DynamicEntityPath),(IdHashField,QdTransform)]);
                if(path is not null)
                {
                    var name=Match(path,AttributesField,[(TypeHashField,StringAttribute),(IdHashField,NameField)]);
                    var meshRef=Match(path,AttributesField,[(TypeHashField,GameObjectAttribute),(IdHashField,MeshAttribute)]);
                    var value=name is null?null:One(name,ValueField);
                    var meshKey=meshRef is null?null:One(meshRef,ObjectIdField);
                    var context=meshRef is null?null:One(meshRef,ContextField);
                    (authoredStatus,authoredPath)=ReadAuthoredPath(path,meshKey,context);
                    if(Text(value) is {Length:>0} stored&&value!.ValueExtent is { } pe&&meshKey?.RawValueBytes.Length==8&&
                        Signed(meshKey,out var mg)&&mg!=0&&meshKey.ValueExtent is { } me)
                        childPath=new(stored,mg,ReadContext(context,token),pe,me);
                }
            }
            records.Add(new(identity,nativeId,key,parent,label,guid.ValueExtent,catalog,childPath){CharacterCatalog=characterCatalog,AuthoredPath=authoredPath,AuthoredPathStatus=authoredStatus});
        }
        return new(identity,revision,nativeId,physical,Text(One(root,NameField)),Text(One(root,GuidField)),
            records.AsReadOnly(),diagnostics.Count==0,diagnostics.AsReadOnly());

        // The native GCA_COM_INSTANCE_ARRAY authoring adapter looks up uppercase Type/Id.
        // It sign-extends compact integers and writes the exact 32-bit typed pair, while
        // preserving the 64-bit entry Guid. The data-holder serializer uses different
        // lowercase field markers; those are not accepted as this authored representation.
        (GameObjectAuthoredPathStatus,GameObjectAuthoredPath?) ReadAuthoredPath(QdPropertyValueNode property,QdPropertyValueNode? meshKey,QdPropertyValueNode? context)
        {
            var attributes=One(property,AttributesField);
            if(attributes is not {Kind:QdPropertyValueKind.Array})return (GameObjectAuthoredPathStatus.Malformed,null);
            var candidates=children[attributes.NodeId].Where(n=>n.Kind==QdPropertyValueKind.Object&&
                Fields(n,IdHashField).Any(v=>Signed(v,out var marker)&&marker==PathField)).ToArray();
            if(candidates.Length==0)return (GameObjectAuthoredPathStatus.Absent,null);
            if(candidates.Length!=1)return (GameObjectAuthoredPathStatus.Ambiguous,null);
            var a=candidates[0];
            if(Fields(a,IdHashField).Length!=1||Fields(a,TypeHashField).Length!=1||Fields(a,ArrayField).Length>1)
                return (GameObjectAuthoredPathStatus.Ambiguous,null);
            if(a.IsAliased||a.PropertyNameHash!=0||!Signed(One(a,TypeHashField),out var type)||type!=ComInstanceArrayAttribute||
                One(a,ArrayField) is not {Kind:QdPropertyValueKind.Array,IsAliased:false} array||!array.SubtreeExtentIsContiguous||
                array.SubtreeExtent is not {} ae||meshKey is not {IsAliased:false,RawValueBytes.Length:8,ValueExtent:{} me}||
                !Signed(meshKey,out var mg)||mg==0||context is null||context.IsAliased)
                return (GameObjectAuthoredPathStatus.Malformed,null);
            var ctx=ReadContext(context,token);
            if(!ExplicitLocal(ctx))return (GameObjectAuthoredPathStatus.Malformed,null);
            var entries=children[array.NodeId].ToArray();
            if(entries.Length is <1 or >MaximumAuthoredPathEntries||array.ChildCount!=entries.Length)
                return (GameObjectAuthoredPathStatus.Malformed,null);
            var result=new List<GameObjectAuthoredPathEntry>(entries.Length);var guids=new HashSet<ulong>();
            foreach(var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if(Fields(entry,GuidField).Length>1||Fields(entry,TypeField).Length>1||Fields(entry,IdField).Length>1)
                    return (GameObjectAuthoredPathStatus.Ambiguous,null);
                var guid=One(entry,GuidField);var entryType=One(entry,TypeField);var id=One(entry,IdField);
                if(entry.Kind!=QdPropertyValueKind.Object||entry.PropertyNameHash!=0||entry.IsAliased||
                    guid is not {IsAliased:false,RawValueBytes.Length:8,ValueExtent:{} ge}||!Signed(guid,out var g)||g==0||
                    entryType is not {IsAliased:false,ValueExtent:{} te}||!Signed(entryType,out var tv)||tv is 0 or >uint.MaxValue||
                    id is not {IsAliased:false,ValueExtent:{} ie}||!Signed(id,out var iv)||iv is 0 or >uint.MaxValue)
                    return (GameObjectAuthoredPathStatus.Malformed,null);
                if(!guids.Add(g))return (GameObjectAuthoredPathStatus.Ambiguous,null);
                result.Add(new(g,(uint)tv,(uint)iv,ge,te,ie));
            }
            return (GameObjectAuthoredPathStatus.Qualified,new(mg,ctx,me,ae,result.AsReadOnly()));
        }
        QdPropertyValueNode[] Fields(QdPropertyValueNode owner,uint hash)=>children[owner.NodeId].Where(n=>n.PropertyNameHash==hash).ToArray();
        QdPropertyValueNode? One(QdPropertyValueNode owner,uint hash)
        {var values=Fields(owner,hash);return values.Length==1?values[0]:null;}
        QdPropertyValueNode? Match(QdPropertyValueNode owner,uint field,(uint Hash,ulong Value)[] markers)
        {
            var array=One(owner,field);
            if(array is not {Kind:QdPropertyValueKind.Array})return null;
            QdPropertyValueNode? found=null;
            foreach(var c in children[array.NodeId])
            {
                token.ThrowIfCancellationRequested();
                if(c.Kind!=QdPropertyValueKind.Object||c.PropertyNameHash!=0)continue;
                if(!markers.All(m=>Fields(c,m.Hash).Any(f=>Signed(f,out var v)&&v==m.Value)))continue;
                if(found is not null||markers.Any(m=>Fields(c,m.Hash).Length!=1))return null;
                found=c;
            }
            return found;
        }
    }

    // The caller proves external registry uniqueness and collection membership. Only
    // re-open the exact pinned group, with the same typed field rules as local addresses.
    public static MovieStoredAddress ReadLiteralAddress(byte[] raw,SourceRevision revision,SourceExtent source,
        ulong guid,DecodedExtent declaration,CancellationToken token=default)
    {
        if(source.PayloadSha256 is not {Length:64}||guid==0||declaration.Length!=8)
            throw new InvalidDataException("An exact registry address source is required.");
        var doc=DecodeGroup(raw,declaration.Container,revision,source,token,out _);
        if(doc.ConsumedExtent.Length!=raw.Length-27)throw new InvalidDataException("Incomplete registry address group.");
        try
        {
            var resolver=new MovieAddressEvidenceReader.Resolver(doc,token);
            if(resolver.ObjectByGuid(guid) is not {} obj||resolver.Address(obj) is not
                {LiteralTransformOnly:true,Position.W.Value:1} address||address.GuidOffset!=declaration.Offset||
                address.ObjectGuid!=guid)
                throw new InvalidDataException("The shared reference is not a standalone literal address.");
            return address;
        }
        catch(MovieAddressEvidenceReader.Refusal ex){throw new InvalidDataException("Ambiguous or unsupported registry address.",ex);}
    }

    private static QdPropertyValueDocument DecodeGroup(byte[] raw,ResourceIdentity identity,SourceRevision revision,
        SourceExtent source,CancellationToken token,out SourceExtent physical)
    {
        token.ThrowIfCancellationRequested();ValidateSource(raw,identity,revision,source);
        if(raw.Length<27||raw.Length>MaximumGroupBytes||!raw.AsSpan(0,13).SequenceEqual("QZIP\0NOCHK___"u8)||
            Word(raw,13)!=1||Word(raw,17)!=raw.Length-21||raw[21]!=0||raw[22]!=0||Word(raw,23)!=raw.Length-27)
            throw new InvalidDataException("Unqualified GAME_OBJECT_GROUP NOCHK v1 extent.");
        physical=source with{PayloadSha256=Hash(raw)};
        var result=new QdPropertyValueReader().Read(raw.AsMemory(27),identity,revision,new(identity,27,raw.Length-27),
            [physical],new(MaximumPayloadBytes:MaximumGroupBytes,MaximumNodes:400_000,MaximumEdges:1_000_000,
                MaximumRetainedBytes:MaximumGroupDecodeBytes),token);
        return result.Value??throw new InvalidDataException("GAME_OBJECT_GROUP QD unavailable: "+string.Join("; ",result.Diagnostics));
    }

    public static GameObjectRegistryCollection ReadCollection(byte[] raw,ResourceIdentity identity,SourceRevision revision,uint nativeId,
        SourceExtent source,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();ValidateSource(raw,identity,revision,source);
        if(raw.Length<25||!raw.AsSpan(0,13).SequenceEqual("QZIP\0GOGCCHK_"u8)||Word(raw,13)!=0||Word(raw,17)!=raw.Length-21)
            throw new InvalidDataException("Unqualified GAME_OBJECT_GROUP_COLLECTION GOGCCHK v0 extent.");
        uint count=Word(raw,21);
        if(count>MaximumCollectionMembers||25L+8L*count!=raw.Length)
            throw new InvalidDataException("Malformed collection member count.");
        var members=new GameObjectRegistryCollectionMember[count];
        for(int i=0;i<members.Length;i++)
        {
            token.ThrowIfCancellationRequested();int at=25+i*8;
            members[i]=new(Word(raw,at),Word(raw,at+4),new(identity,at,8));
        }
        return new(identity,revision,nativeId,source with{PayloadSha256=Hash(raw)},Array.AsReadOnly(members));
    }

    /// <summary>
    /// Negative coverage only for an exact NOCHK v1 body that could not be fully decoded.
    /// B1 is the only supported full-width signed QD Guid encoding. An exact marker hit is
    /// a possible conflict, never a declaration. Absence excludes that full-width profile only.
    /// </summary>
    public static IReadOnlyList<GameObjectRegistryGuidMarker> FindPotentialFullGuidMarkers(byte[] raw,
        ResourceIdentity identity,SourceRevision revision,SourceExtent source,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();ValidateSource(raw,identity,revision,source);
        if(raw.Length<27||raw.Length>MaximumGroupBytes||!raw.AsSpan(0,13).SequenceEqual("QZIP\0NOCHK___"u8)||
            Word(raw,13)!=1||Word(raw,17)!=raw.Length-21||raw[21]!=0||raw[22]!=0||Word(raw,23)!=raw.Length-27)
            throw new InvalidDataException("Unqualified group cannot establish negative Guid-marker coverage.");
        ReadOnlySpan<byte> marker=[0xB1,0xF4,0xEB,0x04,0x00];
        var candidates=new List<GameObjectRegistryGuidMarker>();int at=27;
        while(at<=raw.Length-13)
        {
            token.ThrowIfCancellationRequested();
            int relative=raw.AsSpan(at,raw.Length-at-8).IndexOf(marker);
            if(relative<0)break;
            int value=at+relative+5;
            if(candidates.Count>=200_000)throw new InvalidDataException("Unqualified Guid-marker candidate cap reached.");
            candidates.Add(new(BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(value,8)),value));
            at+=relative+1;
        }
        return candidates.AsReadOnly();
    }
    internal static bool ExplicitLocal(MovieAliasTargetContextEvidence context)=>
        context.ValueOffset is not null&&context.Identifier==0&&
        (context.Status==MovieAliasTargetContextStatus.Text&&context.StoredText==""||
            context.Status==MovieAliasTargetContextStatus.Numeric);

    private static MovieAliasTargetContextEvidence ReadContext(QdPropertyValueNode? node,CancellationToken token)
    {
        if(node?.ValueExtent is not {} extent)return new(MovieAliasTargetContextStatus.Unavailable);
        if(Signed(node,out var number))return new(MovieAliasTargetContextStatus.Numeric,number,ValueOffset:extent.Offset);
        if(Text(node) is not {} text)return new(MovieAliasTargetContextStatus.Unavailable);
        uint hash=0;var bytes=node.RawValueBytes.Span;
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&255)==0)token.ThrowIfCancellationRequested();hash=unchecked((hash<<4)+(uint)(int)(sbyte)bytes[i]);
            uint high=hash&0xF0000000;if(high!=0)hash=(hash^(high>>24))&~high;
        }
        return new(MovieAliasTargetContextStatus.Text,hash,text,extent.Offset);
    }
    private static string? Text(QdPropertyValueNode? n)=>n is {Kind:QdPropertyValueKind.String,StringIsValidUtf8:true}?n.StringDisplay:null;
    private static bool Signed(QdPropertyValueNode? n,out ulong value)
    {
        value=0;if(n is not {Kind:QdPropertyValueKind.SignedInteger,SignedIntegerValue:{} s}||
            n.RawValueBytes.Length is not(1 or 2 or 4 or 8))return false;value=unchecked((ulong)s);return true;
    }
    private static void ValidateSource(byte[] raw,ResourceIdentity id,SourceRevision revision,SourceExtent source)
    {
        ArgumentNullException.ThrowIfNull(raw);ArgumentNullException.ThrowIfNull(id);
        if(id.MemberPath is not null||id.IndexContentId!=revision.IndexContentId||source.Offset<0||
            source.Length!=raw.Length||source.Offset>long.MaxValue-source.Length||
            source.PayloadSha256 is {} expected&&!StringComparer.OrdinalIgnoreCase.Equals(expected,Hash(raw)))
            throw new InvalidDataException("GameObject registry source identity or extent mismatch.");
    }
    private static uint Word(byte[] b,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at,4));
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
}

public enum GameObjectRegistryStatus { Unique,Missing,Ambiguous,ContextUnavailable,Foreign,IncompleteScope,UnboundCollection }
public sealed record GameObjectRegistryResolution(GameObjectRegistryStatus Status,GameObjectRegistryObject? Declaration,
    GameObjectRegistryGroup? Group,GameObjectRegistryCollection? Collection,GameObjectRegistryCollectionMember? Membership)
{
    public bool UsedNegativeMarkerCoverage{get;init;}
}

/// <summary>Compact exact declaration and collection lookup. Context zero is explicit stored scope, not runtime activation.</summary>
public sealed record GameObjectDeclarationMatch(string? GroupName,GameObjectRegistryObject Declaration);
public sealed record GameObjectDeclarationPage(int MatchCount,IReadOnlyList<GameObjectDeclarationMatch> Matches,
    bool IncompleteScope,bool Truncated);
public sealed class GameObjectRegistryGraph
{
    private readonly SourceRevision revision;
    private readonly Dictionary<ulong,GameObjectRegistryObject[]> objects;
    private readonly Dictionary<ResourceIdentity,GameObjectRegistryGroup> groups;
    private readonly Dictionary<uint,GameObjectRegistryGroup[]> groupsById;
    private readonly Dictionary<uint,(GameObjectRegistryCollection Collection,GameObjectRegistryCollectionMember Member)[]> memberships;
    private readonly bool complete,collectionScopeComplete;
    private readonly IReadOnlySet<ulong>? unqualifiedGuidCandidates;
    private readonly HashSet<uint> ambiguousGroupIds,ambiguousCollectionIds;
    public GameObjectRegistryGraph(SourceRevision revision,IReadOnlyList<GameObjectRegistryGroup> groups,
        IReadOnlyList<GameObjectRegistryCollection> collections,bool completeScope=true,
        IReadOnlySet<ulong>? unqualifiedGuidCandidates=null,bool collectionScopeComplete=true,
        IReadOnlySet<uint>? ambiguousGroupIds=null,IReadOnlySet<uint>? ambiguousCollectionIds=null)
    {
        this.revision=revision;
        if(groups.Any(g=>g.Revision!=revision||g.Identity.IndexContentId!=revision.IndexContentId||
                g.Objects.Any(o=>o.GroupIdentity!=g.Identity||o.GroupNativeId!=g.NativeId))||
            collections.Any(c=>c.Revision!=revision||c.Identity.IndexContentId!=revision.IndexContentId))
            throw new ArgumentException("Foreign or inconsistent registry records.");
        this.groups=groups.ToDictionary(g=>g.Identity);
        groupsById=groups.GroupBy(g=>g.NativeId).ToDictionary(g=>g.Key,g=>g.ToArray());
        objects=groups.SelectMany(g=>g.Objects).GroupBy(o=>o.Guid).ToDictionary(g=>g.Key,g=>g.ToArray());
        memberships=collections.SelectMany(c=>c.Members.Where(m=>m.Type==GameObjectRegistryReader.GroupType).Select(m=>(Collection:c,Member:m)))
            .GroupBy(row=>row.Member.Id).ToDictionary(g=>g.Key,g=>g.ToArray());
        complete=completeScope&&groups.All(g=>g.Complete);
        this.collectionScopeComplete=collectionScopeComplete;
        this.unqualifiedGuidCandidates=unqualifiedGuidCandidates?.ToHashSet();
        this.ambiguousGroupIds=groupsById.Where(g=>g.Value.Length!=1).Select(g=>g.Key).ToHashSet();
        this.ambiguousGroupIds.UnionWith(ambiguousGroupIds??new HashSet<uint>());
        this.ambiguousCollectionIds=collections.GroupBy(c=>c.NativeId).Where(g=>g.Count()!=1).Select(g=>g.Key).ToHashSet();
        this.ambiguousCollectionIds.UnionWith(ambiguousCollectionIds??new HashSet<uint>());
    }
    /// <summary>Search retained authored declarations, not live actors. An incomplete source
    /// never proves absence and even a unique label is not a unique runtime instance.</summary>
    public GameObjectDeclarationPage Search(string term,int limit=128,bool includeGroupName=false,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        if(term.Length>120||limit is <1 or >512)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        var rows=new List<GameObjectDeclarationMatch>();int total=0;
        bool Has(string? text)=>text?.Contains(term,StringComparison.OrdinalIgnoreCase)==true;
        foreach(var group in groups.Values.OrderBy(g=>g.Identity.Ordinal))
        foreach(var item in group.Objects)
        {
            token.ThrowIfCancellationRequested();
            if(!Has(item.StoredLabel)&&!Has(item.ChildPath?.StoredPath)&&
                !(includeGroupName&&Has(group.StoredName)))continue;
            total++;
            if(rows.Count<limit)rows.Add(new(group.StoredName,item));
        }
        return new(total,rows.AsReadOnly(),!complete,total>rows.Count);
    }
    /// <summary>Matches only explicit typed mesh or character catalog references, never
    /// substrings of labels, raw words, runtime instances or unqualified declarations.</summary>
    public GameObjectDeclarationPage SearchCatalog(uint catalogId,int limit=128,bool includeCharacter=false,CancellationToken token=default)
    {
        if(limit is <1 or >512)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        var rows=new List<GameObjectDeclarationMatch>();int total=0;
        foreach(var group in groups.Values.OrderBy(g=>g.Identity.Ordinal))
        foreach(var item in group.Objects)
        {
            token.ThrowIfCancellationRequested();
            if(item.Catalog?.CatalogId!=catalogId&&(!includeCharacter||item.CharacterCatalog?.CatalogId!=catalogId))continue;
            total++;
            if(rows.Count<limit)rows.Add(new(group.StoredName,item));
        }
        return new(total,rows.AsReadOnly(),!complete,total>rows.Count);
    }
    public GameObjectRegistryResolution Resolve(ulong guid,MovieAliasTargetContextEvidence context,SourceRevision sourceRevision)
    {
        if(sourceRevision!=revision)return new(GameObjectRegistryStatus.Foreign,null,null,null,null);
        if(!GameObjectRegistryReader.ExplicitLocal(context))return new(GameObjectRegistryStatus.ContextUnavailable,null,null,null,null);
        bool negativeCoverage=!complete&&unqualifiedGuidCandidates is not null&&!unqualifiedGuidCandidates.Contains(guid);
        bool qualifiedScope=(complete||negativeCoverage)&&collectionScopeComplete;
        if(!objects.TryGetValue(guid,out var candidates))
            return new GameObjectRegistryResolution(qualifiedScope?GameObjectRegistryStatus.Missing:GameObjectRegistryStatus.IncompleteScope,null,null,null,null){UsedNegativeMarkerCoverage=negativeCoverage&&qualifiedScope};
        if(candidates.Length!=1)return new(GameObjectRegistryStatus.Ambiguous,null,null,null,null);
        var obj=candidates[0];var group=groups[obj.GroupIdentity];
        if(ambiguousGroupIds.Contains(group.NativeId))return new(GameObjectRegistryStatus.Ambiguous,obj,group,null,null);
        if(!memberships.TryGetValue(group.NativeId,out var membership)||membership.Length==0)
            return new(qualifiedScope?GameObjectRegistryStatus.UnboundCollection:GameObjectRegistryStatus.IncompleteScope,obj,group,null,null);
        if(membership.Length!=1||ambiguousCollectionIds.Contains(membership[0].Collection.NativeId))return new(GameObjectRegistryStatus.Ambiguous,obj,group,null,null);
        if(!qualifiedScope)return new(GameObjectRegistryStatus.IncompleteScope,obj,group,membership[0].Collection,membership[0].Member);
        return new GameObjectRegistryResolution(GameObjectRegistryStatus.Unique,obj,group,membership[0].Collection,membership[0].Member){UsedNegativeMarkerCoverage=negativeCoverage};
    }
}
