using System.Numerics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>Read-only pose consumed by the isolated rigid viewport. Export is a separate capability.</summary>
public interface IRigidPreviewSource:IDisposable
{
    GeometryAsset Geometry {get;}
    AssetMemoryBudget MemoryBudget {get;}
    AuthoredCinematicSegment? PreviewSegment {get;}
    double Duration {get;}
    string StoredLabel {get;}
    string ClipName {get;}
    Matrix4x4[] WorldPose(double seconds,CancellationToken token=default);
    Matrix4x4 PrimitiveWorld(string key,IReadOnlyList<Matrix4x4> world);
}

public sealed record EnvironmentMeshBinding(ResourceIdentity Entity,ResourceIdentity Node,ResourceIdentity Data,
    uint Group,SourceExtent GpuExtent);

/// <summary>A selected typed scene occurrence, animated in isolation. The scene matrix is evidence
/// only. The clip's owner already occupies the root and is never multiplied by the scene twice.</summary>
public sealed partial class EnvironmentRolePreview:IRigidPreviewSource
{
    private sealed record Joint(ResourceIdentity Id,uint NativeId,int Parent,Matrix4x4 Rest,int? Track);
    private readonly List<IDisposable> held;
    private readonly NativeInlineAnimationClipSession clip;
    private readonly Joint[] joints;
    private readonly Dictionary<string,int> primitiveNodes;
    private bool disposed;
    public SceneAuthoredPathReceipt Occurrence {get;}
    public IReadOnlyList<EnvironmentMeshBinding> Meshes {get;}
    public GeometryAsset Geometry {get;}
    public AssetMemoryBudget MemoryBudget {get;}
    public AuthoredCinematicSegment PreviewSegment {get;}
    public string StoredLabel {get;}
    public string ClipName {get;}
    public SourceExtent ClipExtent=>clip.Extent;
    public double Duration=>clip.Samples.Timing.Duration;

    private EnvironmentRolePreview(CinematicActionReference row,NativeInlineAnimationClipSession clip,
        AuthoredCinematicSegment segment,SceneAuthoredPathReceipt occurrence,Joint[] joints,GeometryAsset geometry,
        List<EnvironmentMeshBinding> meshes,Dictionary<string,int> primitiveNodes,AssetMemoryBudget budget,List<IDisposable> held)
    {
        StoredLabel=row.RoleName;ClipName=row.StoredActionName??$"Clip {row.RawClip.Id}";
        this.clip=clip;PreviewSegment=segment;Occurrence=occurrence;this.joints=joints;Geometry=geometry;
        Meshes=meshes.AsReadOnly();this.primitiveNodes=primitiveNodes;MemoryBudget=budget;this.held=held;
    }

    public static bool CanInspect(CinematicActionReference row,CinematicRegistryRoleIndex registry)=>
        row is {AuxiliaryGraph:null,Keys.ParentEntity:0,ClipFrame.Qualified:true,Clip:not null,
            PrimaryRole.NestedKey:{Status:MovieAliasNestedKeyStatus.Unique,Key:{} guid}}&&
        registry.ForAction(row) is {Status:GameObjectRegistryStatus.Unique,AuthoredPath:{
            Status:CinematicAuthoredPathStatus.QualifiedSceneRoot,Evidence:{Child.Guid:var target,Root:not null,Path.Entries:var entries}}}&&
        guid==target&&entries.Count is >=2 and <=5&&entries[0].Type==2064&&entries.Skip(1).All(e=>e.Type==2207);

    public static Task<EnvironmentRolePreview> OpenAsync(ArchiveSnapshot source,MovieCinematicBulkIndex index,
        CinematicRegistryRoleIndex registry,CinematicActionReference row,AssetMemoryBudget budget,CancellationToken token=default)=>
        OpenCoreAsync(source,index,registry,row,budget,token,allowDirectRotation:false);

    internal static async Task<EnvironmentRolePreview> OpenCoreAsync(ArchiveSnapshot source,MovieCinematicBulkIndex index,
        CinematicRegistryRoleIndex registry,CinematicActionReference row,AssetMemoryBudget budget,CancellationToken token,bool allowDirectRotation)
    {
        token.ThrowIfCancellationRequested();index.EnsureCurrent(source);registry.EnsureCurrent(source);
        if(!index.Rows.Any(a=>ReferenceEquals(row,a))||!CanInspect(row,registry))
            throw new InvalidDataException("Select an exact scene object action.");
        var proof=registry.ForAction(row)!.AuthoredPath.Evidence!;
        if(proof.Revision!=index.Revision||proof.Revision!=registry.Revision)
            throw new ArchiveException("SourceChanged","The scene object source changed.");
        using var bound=CancellationTokenSource.CreateLinkedTokenSource(token);
        bound.CancelAfter(TimeSpan.FromSeconds(60));token=bound.Token;
        long charged=0;
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,bytes)=>
        {
            token.ThrowIfCancellationRequested();
            if(bytes<=0||Interlocked.Add(ref charged,bytes)>(192L<<20))
                throw new InvalidDataException("Scene object exceeds the preview read limit.");
        });
        await using var pin=ArchiveSourceSession.Acquire(source,budget.Reserve);
        var owned=new List<IDisposable>();
        try
        {
            owned.Add(budget.Reserve(512*1024,"scene animation receipts and node table"));
            var (link,spec)=await VerifyAsync(source,row,proof,budget,token).ConfigureAwait(false);
            var clip=await NativeInlineAnimationClipSession.OpenAsync(source,row.Clip!,row.RawClip.Id,budget,null,token).ConfigureAwait(false);
            owned.Add(clip);
            var segment=spec.Bind(clip.Samples.Timing)??throw new InvalidDataException("This action has no verified forward interval.");
            var preview=await TraverseAsync(source,row,link,clip,segment,budget,owned,token,allowDirectRotation).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();clip.EnsureUnchanged();pin.Session.EnsureCurrent();
            registry.EnsureCurrent(source);index.EnsureCurrent(source);
            return preview;
        }
        catch{Release(owned);throw;}
    }

    // Scope uniqueness comes from the current full registry index. Reopen only the two
    // declarations and their exact collection memberships, never infer uniqueness locally.
    private static async Task<(SceneScriptGameObjectLink,AuthoredCinematicSegmentSpec)> VerifyAsync(
        ArchiveSnapshot source,CinematicActionReference row,CinematicAuthoredPathEvidence proof,AssetMemoryBudget budget,CancellationToken token)
    {
        var root=proof.Root!;
        var resolver=new ArchiveResourceResolver(source);
        var revision=proof.Revision;
        var script=source.RequireRecord(row.Script.Ordinal);
        if(script.Type!=MovieTimelineReader.ScriptResourceType||script.StoredSize is <=0 or >MovieTimelineReader.MaximumBulkInputBytes)
            throw new InvalidDataException("Unsupported script.");
        AuthoredCinematicSegmentSpec spec;
        using(var scratch=budget.Reserve(checked(script.StoredSize*3+1048576),"scene action proof"))
        {
            var raw=await resolver.ReadAsync(row.Script,0,(int)script.StoredSize,token).ConfigureAwait(false);
            if(Hash(raw)!=row.ScriptSha256||row.TrailerStart is not {} at||at<0||at>=raw.Length||Hash(raw.AsSpan(at))!=row.TrailerSha256)
                throw new ArchiveException("SourceChanged","The selected action source changed.");
            var action=NativeRigidItemAnimationSession.ReadVerifiedAction(row,raw,token);
            spec=AuthoredCinematicSegmentSpec.FromAction(action)??throw new InvalidDataException("Unsupported scene action timing.");
            if(action.AnimationPlaybackProfile is not {MetadataQualified:true,Mirror:0,AnimMask:0,SecondaryMaskRaw:0,
                HasStoredTransition:false,HasGraphReference:false,HasAdditiveReference:false,EnableBlendMask:0,BlendToMotionGraph:0,
                AttachAtStart:0,DetachAtStart:0,AttachAtEnd:0,DetachAtEnd:0,LayerName.ByteLength:0,BlendMaskName.ByteLength:0})
                throw new InvalidDataException("This scene action needs an unsupported layer, attachment or playback profile.");
        }
        using var memory=budget.Reserve(checked(2L*GameObjectRegistryReader.MaximumGroupDecodeBytes+
            2*(proof.Child.GroupSource.Length+root.Mesh.GroupSource.Length)+(8L<<20)),"scene object registry proofs");
        var child=await VerifyDeclaration(proof.Child).ConfigureAwait(false);
        var mesh=await VerifyDeclaration(root.Mesh).ConfigureAwait(false);
        var catalog=root.Scene.CatalogTableExtent;
        if(catalog.Length is <20 or >36884)throw new InvalidDataException("Unsupported scene catalog.");
        await VerifiedBytes(root.Scene.Catalog,catalog,3,root.Scene.CatalogId,false).ConfigureAwait(false);
        var link=new SceneScriptGameObjectLink(row.Script,revision,row.ScriptSha256,row.TrailerStart!.Value,row.TrailerSha256!,
            row.PrimaryRole!,child.Status,child.Declaration,child.Group,child.Collection,mesh.Declaration,root.Scene)
            {TargetRegistryResolution=child,MeshRegistryResolution=mesh,
             UsedNegativeMarkerCoverage=child.UsedNegativeMarkerCoverage||mesh.UsedNegativeMarkerCoverage};
        if(SceneAuthoredPathProjection.ResolveLinkedMeshGroup(link,revision,out _,out var fresh)!=SceneAuthoredPathStatus.QualifiedObservedPath||
            fresh?.Child!=proof.Child||fresh.Root!=root||fresh.Path.MeshGuid!=proof.Path.MeshGuid||
            !fresh.Path.Entries.SequenceEqual(proof.Path.Entries))
            throw new InvalidDataException("The registry path no longer matches the selected action.");
        return(link,spec);

        async Task<GameObjectRegistryResolution> VerifyDeclaration(CinematicAuthoredDeclaration declaration)
        {
            if(declaration.GroupSource.Length>GameObjectRegistryReader.MaximumGroupBytes||declaration.CollectionSource.Length>1048576)
                throw new InvalidDataException("Registry source exceeds the scene object limit.");
            var bytes=await VerifiedBytes(declaration.Group,declaration.GroupSource,19000,declaration.GroupNativeId,true).ConfigureAwait(false);
            var group=GameObjectRegistryReader.ReadGroup(bytes,declaration.Group,revision,declaration.GroupNativeId,declaration.GroupSource,token);
            var collectionBytes=await VerifiedBytes(declaration.Collection,declaration.CollectionSource,19001,declaration.CollectionNativeId,true).ConfigureAwait(false);
            var collection=GameObjectRegistryReader.ReadCollection(collectionBytes,declaration.Collection,revision,declaration.CollectionNativeId,declaration.CollectionSource,token);
            var objects=group.Objects.Where(o=>o.Guid==declaration.Guid).Take(2).ToArray();
            var members=collection.Members.Where(m=>m.Type==19000&&m.Id==declaration.GroupNativeId).Take(2).ToArray();
            if(!group.Complete||objects.Length!=1||objects[0].GuidExtent!=declaration.GuidExtent||
                members.Length!=1||members[0].Extent!=declaration.MembershipExtent)
                throw new InvalidDataException("Ambiguous scene object or registry membership.");
            return new(GameObjectRegistryStatus.Unique,objects[0],group,collection,members[0])
                {UsedNegativeMarkerCoverage=declaration.UsedNegativeMarkerCoverage};
        }

        async Task<byte[]> VerifiedBytes(ResourceIdentity id,SourceExtent extent,uint type,uint nativeId,bool whole)
        {
            var record=source.RequireRecord(id.Ordinal);
            if(record.Type!=type||record.Id!=nativeId||record.VolumeName!=extent.RelativeSource||record.Offset!=extent.Offset||
                extent.Length<=0||record.StoredSize<extent.Length||whole&&record.StoredSize!=extent.Length)
                throw new InvalidDataException("Unexpected registry or catalog extent.");
            var bytes=await resolver.ReadAsync(id,0,checked((int)extent.Length),token).ConfigureAwait(false);
            if(Hash(bytes)!=extent.PayloadSha256)throw new ArchiveException("SourceChanged","The scene object declaration changed.");
            return bytes;
        }
    }

    private static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    private static void Release(List<IDisposable> held)
    {
        for(int i=held.Count-1;i>=0;i--)held[i].Dispose();
        held.Clear();
    }
    public void Dispose(){if(disposed)return;disposed=true;Release(held);}
}
