using System.Buffers.Binary;
using Deviant.Assets;
namespace Deviant.Formats.Narrative;

public enum MovieAliasResolutionStatus { NotApplicable, Unavailable, Missing, Unique, Ambiguous }
public enum MovieAliasNestedKeyStatus { Unavailable, Unique, Ambiguous }
public enum MovieAliasTargetContextStatus { Unavailable, Text, Numeric, Ambiguous }
public sealed record MovieAliasTargetContextEvidence(MovieAliasTargetContextStatus Status,
    ulong? Identifier=null,string? StoredText=null,long? ValueOffset=null);
public sealed record MovieAliasNestedKeyEvidence(MovieAliasNestedKeyStatus Status,ulong? Key=null,long? ValueOffset=null)
{
    // Key is GCA_GAME_OBJECT AliasTarget.ObjectId, not a resolved registry entry.
    public MovieAliasTargetContextEvidence Context { get; init; }=new(MovieAliasTargetContextStatus.Unavailable);
}
public sealed record MovieAliasEntry(ulong Key,string StoredName,long ValueOffset)
{
    // Serialized GC_ALIAS.AliasTarget object reference; registry target and scene/rig binding remain unresolved.
    public MovieAliasNestedKeyEvidence NestedKey { get; init; }=new(MovieAliasNestedKeyStatus.Unavailable);
}
public sealed record MovieAliasResolution(ulong Key,MovieAliasResolutionStatus Status,IReadOnlyList<MovieAliasEntry> Candidates);
public sealed record MovieAliasEvidence(bool Qualified,string Diagnostic,IReadOnlyList<MovieAliasEntry> Entries)
{
    public IReadOnlyList<MovieStoredObjectTarget> StoredObjectTargets {get;init;}=[];
    public MovieAliasResolution Resolve(ulong key)
    {
        if(key==0)return new(key,MovieAliasResolutionStatus.NotApplicable,[]);
        if(!Qualified)return new(key,MovieAliasResolutionStatus.Unavailable,[]);
        var matches=Entries.Where(e=>e.Key==key).ToArray();
        return new(key,matches.Length switch {0=>MovieAliasResolutionStatus.Missing,1=>MovieAliasResolutionStatus.Unique,_=>MovieAliasResolutionStatus.Ambiguous},Array.AsReadOnly(matches));
    }
}

/// <summary>
/// Optional bounded editor-property trailer on qualified MOV_MISC/MOV_ELEM scripts.
/// Numeric keys and alias names are linked only by exact QD child fields, not string searches.
/// This does not resolve an actual scene entity or skeleton.
/// </summary>
public static class MovieAliasEvidenceReader
{
    private const uint ParentGuidField=0x0C5D8374,GuidField=0x0004EBF4,LabelField=0x005278BC;
    private const uint ComponentsField=0x076023F3,AttributesField=0x08FD4173,IdHashField=0x04F8E898,
        TypeHashField=0x0069ED58,ObjectIdField=0x090BADA4,ContextField=0x0A65ACB4;
    private const ulong AliasComponentHash=0x093609D3,GameObjectAttributeHash=0x050DC364,AliasTargetHash=0x08E0A244;
    public static MovieAliasEvidence ReadTrailer(ReadOnlyMemory<byte> trailer,ResourceIdentity identity,SourceRevision revision,
        long offset,IReadOnlyList<SourceExtent> sources,CancellationToken token=default,
        int maximumTrailerBytes=MovieTimelineReader.MaximumInputBytes,QdPropertyValueReadOptions? options=null,bool includeStoredObjects=false)
    {
        token.ThrowIfCancellationRequested();
        MovieAliasEvidence Unavailable(string detail)=>new(false,detail,[]);
        if(maximumTrailerBytes is <9 or >MovieTimelineReader.MaximumBulkInputBytes)throw new ArgumentOutOfRangeException(nameof(maximumTrailerBytes));
        if(trailer.Length<9||trailer.Length>maximumTrailerBytes)return Unavailable("No bounded editor alias trailer.");
        var data=trailer.Span;
        if(data[0]!=0||data[1]!=0||data[^3]!=0||data[^2]!=0||data[^1]!=0)return Unavailable("Unqualified editor alias trailer framing.");
        uint n=BinaryPrimitives.ReadUInt32LittleEndian(data[2..]);
        if(n==0||n!=trailer.Length-9)return Unavailable("Editor alias payload length does not match the bounded trailer.");
        var value=new QdPropertyValueReader().Read(trailer.Slice(6,(int)n),identity,revision,new(identity,checked(offset+6),n),sources,
            options,cancellationToken:token);
        if(value.Value is not {} qd)return Unavailable("Editor alias property data was not decoded: "+string.Join("; ",value.Diagnostics));
        var aliases=FromProperties(qd,token);
        return includeStoredObjects?aliases with{StoredObjectTargets=MovieStoredObjectEvidenceReader.Read(qd,aliases,token)}:aliases;
    }
    public static MovieAliasEvidence FromProperties(QdPropertyValueDocument doc,CancellationToken token=default)
    {
        var indexed=doc.Nodes.ToDictionary(n=>n.NodeId);
        var children=doc.ChildEdges.ToLookup(e=>e.ParentNodeId,e=>indexed[e.TargetNodeId]);
        var records=new List<(ulong Parent,ulong Key,string Label,long Offset,QdPropertyValueNode Object)>();
        foreach(var obj in doc.Nodes.Where(n=>n.Kind==QdPropertyValueKind.Object))
        {
            token.ThrowIfCancellationRequested();
            var fields=children[obj.NodeId].ToLookup(n=>n.PropertyNameHash);
            var parent=fields[ParentGuidField].ToArray();var key=fields[GuidField].ToArray();var name=fields[LabelField].ToArray();
            if(parent.Length!=1||key.Length!=1||name.Length!=1||parent[0].Kind!=QdPropertyValueKind.SignedInteger||
                key[0].Kind!=QdPropertyValueKind.SignedInteger||key[0].RawValueBytes.Length!=8||
                parent[0].NumericBits is not {} pk||key[0].NumericBits is not {} k||k==0||
                name[0].Kind!=QdPropertyValueKind.String||name[0].StringIsValidUtf8!=true||name[0].StringDisplay is not {Length:>0} label)
                continue;
            records.Add((pk,k,label,key[0].ValueExtent?.Offset??key[0].OwnExtent.Offset,obj));
        }
        var groups=records.Where(r=>r.Parent==0&&r.Label=="Aliases").Select(r=>r.Key).ToArray();
        if(groups.Length!=1)return new(false,"No unique qualified alias group.",[]);
        var group=groups.Single();
        var entries=records.Where(r=>r.Parent==group&&r.Label.EndsWith(" - Alias",StringComparison.Ordinal))
            .Select(r=>new MovieAliasEntry(r.Key,r.Label,r.Offset)
            {NestedKey=ReadNestedKey(r.Object,children,token)}).ToArray();
        return new(true,$"{entries.Length} script-local aliases; scene entity binding not resolved.",Array.AsReadOnly(entries));
    }

    // GC_ALIAS.AliasTarget is a GCA_GAME_OBJECT attribute (native registration
    // 0x1404A3510 and parser 0x1404510D0; documented with pinned binary evidence).
    // This establishes a serialized reference, not scene/rig identity.
    private static MovieAliasNestedKeyEvidence ReadNestedKey(QdPropertyValueNode alias,
        ILookup<string,QdPropertyValueNode> children,CancellationToken token)
    {
        var unavailable=new MovieAliasNestedKeyEvidence(MovieAliasNestedKeyStatus.Unavailable);
        var ambiguous=new MovieAliasNestedKeyEvidence(MovieAliasNestedKeyStatus.Ambiguous);
        var outerArrays=Fields(alias,ComponentsField);
        if(outerArrays.Length>1)return ambiguous;
        if(outerArrays.Length!=1||outerArrays[0].Kind!=QdPropertyValueKind.Array)return unavailable;
        var outerObjects=MatchingObjects(outerArrays[0],[(IdHashField,AliasComponentHash)],out var outerAmbiguous);
        if(outerAmbiguous||outerObjects.Length>1)return ambiguous;
        if(outerObjects.Length!=1)return unavailable;
        var innerArrays=Fields(outerObjects[0],AttributesField);
        if(innerArrays.Length>1)return ambiguous;
        if(innerArrays.Length!=1||innerArrays[0].Kind!=QdPropertyValueKind.Array)return unavailable;
        var innerObjects=MatchingObjects(innerArrays[0],[(TypeHashField,GameObjectAttributeHash),(IdHashField,AliasTargetHash)],out var innerAmbiguous);
        if(innerAmbiguous||innerObjects.Length>1)return ambiguous;
        if(innerObjects.Length!=1)return unavailable;
        var keys=Fields(innerObjects[0],ObjectIdField);
        if(keys.Length>1)return ambiguous;
        if(keys.Length!=1||!TryStoredSignedId(keys[0],out var key)||key==0||
            keys[0].ValueExtent is not {} valueExtent)return unavailable;
        var context=ReadContext(Fields(innerObjects[0],ContextField),token);
        return new(MovieAliasNestedKeyStatus.Unique,key,valueExtent.Offset){Context=context};

        QdPropertyValueNode[] Fields(QdPropertyValueNode owner,uint hash)=>
            children[owner.NodeId].Where(n=>n.PropertyNameHash==hash).ToArray();
        QdPropertyValueNode[] MatchingObjects(QdPropertyValueNode owner,(uint Hash,ulong Value)[] markers,out bool ambiguousMarker)
        {
            ambiguousMarker=false;
            var matches=new List<QdPropertyValueNode>();
            foreach(var candidate in children[owner.NodeId].Where(n=>n.Kind==QdPropertyValueKind.Object&&n.PropertyNameHash==0))
            {
                token.ThrowIfCancellationRequested();
                bool match=true,duplicate=false;
                foreach(var marker in markers)
                {
                    var fields=Fields(candidate,marker.Hash);
                    if(!fields.Any(f=>f.Kind==QdPropertyValueKind.SignedInteger&&f.NumericBits==marker.Value))
                    {match=false;break;}
                    if(fields.Length!=1)duplicate=true;
                }
                if(!match)continue;
                if(duplicate)ambiguousMarker=true;
                else matches.Add(candidate);
            }
            return matches.ToArray();
        }
    }

    private static bool TryStoredSignedId(QdPropertyValueNode node,out ulong value)
    {
        value=0;
        if(node.Kind!=QdPropertyValueKind.SignedInteger||
            node.RawValueBytes.Length is not (1 or 2 or 4 or 8)||node.SignedIntegerValue is not {} signed)return false;
        // The native compact integer reader sign extends 8/16/32-bit encodings.
        value=unchecked((ulong)signed);return true;
    }

    internal static MovieAliasTargetContextEvidence ReadContext(QdPropertyValueNode[] fields,CancellationToken token)
    {
        if(fields.Length>1)return new(MovieAliasTargetContextStatus.Ambiguous);
        if(fields.Length!=1||fields[0].ValueExtent is not {} extent)return new(MovieAliasTargetContextStatus.Unavailable);
        var node=fields[0];
        if(TryStoredSignedId(node,out var numeric))return new(MovieAliasTargetContextStatus.Numeric,numeric,ValueOffset:extent.Offset);
        if(node.Kind!=QdPropertyValueKind.String||node.StringIsValidUtf8!=true||node.StringDisplay is not {} text)
            return new(MovieAliasTargetContextStatus.Unavailable);
        // 0x14046AFA0 hashes the stored bytes with signed-byte ELF hashing;
        // empty is explicitly 0. Keep the source text and do not synthesize absent context.
        uint hash=0;
        var bytes=node.RawValueBytes.Span;
        for(var i=0;i<bytes.Length;i++)
        {
            if((i&255)==0)token.ThrowIfCancellationRequested();
            hash=unchecked((hash<<4)+(uint)(int)(sbyte)bytes[i]);
            uint high=hash&0xF0000000;
            if(high!=0)hash=(hash^(high>>24))&~high;
        }
        return new(MovieAliasTargetContextStatus.Text,hash,text,extent.Offset);
    }
}
