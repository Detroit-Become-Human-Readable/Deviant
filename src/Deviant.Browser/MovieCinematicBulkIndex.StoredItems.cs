using System.Buffers.Binary;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Animation;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

public sealed record CinematicStoredNode(ResourceIdentity Identity,uint Word172,uint Word176,string Sha256);
public sealed record CinematicStoredCatalogSource(ResourceIdentity Catalog,string? CatalogSha256,
    ResourceIdentity? Container,int? CatalogEntry,int? NodeCount,int? SkeletonCount,int? NodeArrayCount,int? MeshDataCount,
    IReadOnlyList<CinematicStoredNode> Nodes,string Diagnostic)
{
    public bool MetadataQualified=>Container is not null&&NodeCount is not null;
}
public sealed record CinematicItemTrackMetadata(string? ClipSha256,int? TrackCount,IReadOnlyList<uint> Keys,string Diagnostic)
{
    // Only set for the fully framed one-owner inline variant. A missing child
    // match on a multi-channel clip can never become a root-only candidate.
    public byte? SingleOwnerFlags {get;init;}
    public bool OwnerOnly=>TrackCount==1&&Keys is [0u]&&SingleOwnerFlags is 0x14 or 0x17;

    internal static byte? QualifyOwner(AnimationVersion14Layout layout,AnimationVersion14StreamDescriptor stream,long size)
    {
        if(layout is not {Variant:2,Flags:0x4ACE,PrimaryCount20:1,SecondaryCount28:null,
            Timing.Count:>=2 and <=60000,PostTableRemainderResourceOffset:{} at,PostTableRemainderLength:{} length}||
            at<0||length<0||at+length!=size||length!=(long)stream.Sizing.AlignedSourceByteLength||
            stream.PrimaryFlags.Span is not [0x14 or 0x17]||!stream.SecondaryFlags.IsEmpty||
            layout.Tables.Any(t=>t.Kind!="0x40"&&t.DeclaredCount!=0))return null;
        var table=layout.Tables.SingleOrDefault(t=>t.Kind=="0x40");
        return table?.Rows is [{Fields:[{Bits:0},{Bits:0},{Bits:1}]}]?stream.PrimaryFlags.Span[0]:null;
    }
}
public sealed record CinematicStoredItemLink(MovieStoredObjectTarget Target,CinematicStoredCatalogSource Model,
    CinematicItemTrackMetadata Tracks,IReadOnlyList<CinematicStoredNode> MatchingTrackNodes)
{
    // Matching words are not proof of runtime track application. Do not use character rig binding for standalone objects.
    public bool PlaybackQualified=>false;
    public string PlaybackDiagnostic=>Model.MetadataQualified&&Model.SkeletonCount==0?
        (NativeRigidItemAnimationSession.CanAttempt(this)?
            Tracks.OwnerOnly?"One stored root track. Children keep their local transforms. Isolated source preview only, subject to hierarchy validation.":
            "Standalone object hierarchy; exact native track key match. Validate full inline clip before isolated preview/geometry FBX; scene placement unresolved.":
            "Standalone object hierarchy; complete track-key correspondence unavailable, preview/export disabled."):
        "Stored item/catalog relation only; exact animation binding and playback are not qualified.";
    internal static IReadOnlyList<CinematicStoredNode> MatchStandaloneNodes(CinematicStoredCatalogSource model,CinematicItemTrackMetadata tracks)
    {
        if(!model.MetadataQualified||model.SkeletonCount!=0||model.NodeArrayCount!=0||tracks.TrackCount is null||
            tracks.Keys.Count!=tracks.TrackCount||tracks.Keys.Distinct().Count()!=tracks.Keys.Count)return [];
        var matches=new List<CinematicStoredNode>();
        foreach(var key in tracks.Keys.Where(k=>k!=0))
        {
            var nodes=model.Nodes.Where(n=>n.Word172==key&&n.Word176==key).Take(2).ToArray();
            if(nodes.Length!=1)return [];
            matches.Add(nodes[0]);
        }
        return matches.AsReadOnly();
    }
}

public sealed partial class MovieCinematicBulkIndex
{
    private const long MaximumItemClipReadBytes=64L*1024*1024;
    private const int MaximumItemCatalogs=128;
    private const int MaximumItemCatalogNodes=4096;
    public long ItemClipBytesRead{get;private set;}
    public int StoredItemLinks=>rows.Sum(r=>r.StoredItems.Count);
    public int StoredItemCatalogs=>rows.SelectMany(r=>r.StoredItems).Select(i=>i.Model.Catalog).Distinct().Count();
    private int storedCatalogAttempts;

    private async Task<CinematicStoredCatalogSource> ReadStoredCatalogAsync(ArchiveResourceResolver resolver,ResourceRecord catalog,
        Dictionary<(uint,uint),ResourceRecord[]> lookup,AssetMemoryBudget budget,CancellationToken token)
    {
        var id=new ResourceIdentity(source.IndexContentId,catalog.Ordinal);packages.Add(catalog.Package);
        string? hash=null;ResourceIdentity? containerId=null;int? entry=null;
        CinematicStoredCatalogSource Unknown(string message)=>new(id,hash,containerId,entry,null,null,null,null,[],message);
        if(++storedCatalogAttempts>MaximumItemCatalogs)return Unknown("Stored catalog metadata count limit reached.");
        try
        {
            if(catalog.StoredSize is <36 or >9260)return Unknown("Catalog frame extent outside supported profile.");
            using var reserve=budget.Reserve(catalog.StoredSize+65536,"stored item catalog metadata");
            var b=await resolver.ReadAsync(id,0,(int)catalog.StoredSize,token).ConfigureAwait(false);hash=Hash(b);
            if(!b.AsSpan(0,8).SequenceEqual("COM_CONT"u8)||U32(b,8)!=6)return Unknown("No supported catalog COM_CONT.");
            uint count=U32(b,16);if(count>1024||U32(b,12)!=4+count*9||20+count*9+16!=b.Length)return Unknown("Catalog COM_CONT extent unsupported.");
            var links=new List<(uint Id,int Entry)>();
            for(int i=0;i<count;i++)if(U32(b,20+i*9)==29)links.Add((U32(b,24+i*9),i));
            if(links.Count!=1||!lookup.TryGetValue((29,links[0].Id),out var cc)||cc.Length!=1||cc[0].Validity!=ResourceValidity.Valid)return Unknown("Unique exact type29 companion not established.");
            var container=cc[0];entry=links[0].Entry;containerId=new(source.IndexContentId,container.Ordinal);packages.Add(container.Package);
            using var lease=await NativeContainerLease.OpenMetadataAsync(source,containerId,budget,token).ConfigureAwait(false);
            var frames=lease.Directory.Objects;var nodeFrames=frames.Where(f=>f.NativeType==2002).ToArray();
            if(nodeFrames.Length>MaximumItemCatalogNodes)return Unknown("Standalone node count exceeds metadata bound.");
            var nodes=new List<CinematicStoredNode>();
            foreach(var node in nodeFrames)
            {
                token.ThrowIfCancellationRequested();var decoded=new NodeRecordReader().Read(node,Revision,lease.SourceExtents,token:token).Value;
                if(decoded is null)return Unknown("Unsupported standalone NODE frame; item catalog retained.");
                nodes.Add(new(node.Identity,decoded.Word172,decoded.Word176,Hash(node.RawPayload.Span)));
            }
            lease.EnsureUnchanged();return new(id,hash,containerId,entry,nodes.Count,frames.Count(f=>f.NativeType==2013),
                frames.Count(f=>f.NativeType==2138),frames.Count(f=>f.NativeType==2130),nodes.AsReadOnly(),
                "Exact catalog COM_CONT companion and native object directory validated; no geometry or runtime model identity assumed.");
        }
        catch(OperationCanceledException){throw;}
        catch(ArchiveException e)when(e.Code=="SourceChanged"){throw;}
        catch(Exception e)when(e is IOException or ArchiveException or InvalidDataException or OverflowException)
        {return Unknown(e.Message);}
    }

    private async Task<CinematicItemTrackMetadata> ReadItemTracksAsync(ArchiveResourceResolver resolver,ResourceRecord clip,AssetMemoryBudget budget,CancellationToken token)
    {
        CinematicItemTrackMetadata Unknown(string reason)=>new(null,null,[],reason);
        if(clip.StoredSize<48||clip.StoredSize>8*1024*1024||clip.StoredSize>MaximumItemClipReadBytes-ItemClipBytesRead)return Unknown("Item clip metadata read bound reached.");
        var id=new ResourceIdentity(source.IndexContentId,clip.Ordinal);
        try
        {
            using var reserve=budget.Reserve(checked(clip.StoredSize*16+2*1024*1024),"stored item clip table metadata");
            var b=await resolver.ReadAsync(id,0,(int)clip.StoredSize,token).ConfigureAwait(false);ItemClipBytesRead+=b.Length;
            var hash=Hash(b);
            var parsed=new AnimationDataReader().Decode(b,id,Revision,new(clip.VolumeName,clip.Offset,clip.StoredSize,hash),AnimationReadProfile.Version14Tables,token);
            var layout=parsed.Value?.Version14Layout;var table=layout?.Tables.SingleOrDefault(t=>t.Kind=="0x40");
            if(layout is null||table is null||table.DeclaredCount!=layout.PrimaryCount20||table.Rows.Count!=layout.PrimaryCount20||table.Rows.Count>4096)
                return new(hash,null,[],"Clip track table unavailable; framed clip identity retained.");
            var result=new CinematicItemTrackMetadata(hash,table.Rows.Count,Array.AsReadOnly(table.Rows.Select(r=>r.Fields[0].Bits).ToArray()),
                "Exact native ANIMDATA14 primary track key table; no curve playback claim.");
            if(result.Keys is not [0u])return result;
            // Reuse the exact stored bytes, keeping unsupported one-row metadata inspectable.
            try
            {
                var document=new AnimationDataReader().Decode(b,id,Revision,new(clip.VolumeName,clip.Offset,clip.StoredSize,hash),
                    AnimationReadProfile.Version14Blocks,token).Value;
                if(document?.Version14Layout is not {} owner)return result;
                var descriptor=AnimationVersion14Streams.ReadDescriptor(document,token);
                return result with{SingleOwnerFlags=CinematicItemTrackMetadata.QualifyOwner(owner,descriptor,b.Length)};
            }
            catch(InvalidDataException){return result;}
        }
        catch(OperationCanceledException){throw;}
        catch(ArchiveException e)when(e.Code=="SourceChanged"){throw;}
        catch(Exception e)when(e is IOException or ArchiveException or InvalidDataException or OverflowException)
        {return Unknown(e.Message);}
    }
}
