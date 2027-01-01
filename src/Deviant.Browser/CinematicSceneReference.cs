using System.Numerics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

/// <summary>Verified geometry of a specific native scene occurrence before the animation is applied.
/// A stored root agreement relates the preview to this section only. It cannot establish runtime activation.</summary>
public sealed class CinematicSceneReference
{
    private readonly Matrix4x4 inverse;
    public SceneAuthoredPathReceipt Occurrence {get;}
    public ResourceIdentity Environment {get;}
    public string CatalogName {get;}
    public IReadOnlyList<SourceExtent> SectionExtents {get;}
    public IReadOnlyDictionary<string,Matrix4x4> RestTransforms {get;}
    public float MaximumRestError {get;}
    public Matrix4x4 PlaybackRoot {get;}
    public float MaximumRootError {get;}
    public bool RootAligned=>MaximumRootError<=.00001f;
    public Vector3 RootDisplacement=>PlaybackRoot.Translation-Occurrence.StoredWorld.Translation;

    internal CinematicSceneReference(SceneAuthoredPathReceipt occurrence,ResourceIdentity environment,string catalog,
        IReadOnlyList<SourceExtent> extents,IReadOnlyDictionary<string,Matrix4x4> rest,float error,Matrix4x4 playback)
    {
        Occurrence=occurrence;Environment=environment;CatalogName=catalog;SectionExtents=extents;
        RestTransforms=rest;MaximumRestError=error;PlaybackRoot=playback;
        MaximumRootError=Difference(playback,occurrence.StoredWorld);
        Matrix4x4.Invert(occurrence.StoredWorld,out inverse); // Invertibility checked at capture.
    }

    internal static float Difference(Matrix4x4 a,Matrix4x4 b)
    {
        float maximum=0;
        for(int i=0;i<4;i++)
            for(int j=0;j<4;j++)maximum=MathF.Max(maximum,MathF.Abs(a[i,j]-b[i,j]));
        return maximum;
    }

    /// <summary>Row-vector transform into the selected object's rest axes. No fitting, retargeting or
    /// scene transform is applied to the input. Refuse if the clip disagrees with the rest anchor.</summary>
    public bool TryRelativeToObject(SourceRevision revision,ResourceIdentity section,Matrix4x4 actorRoot,out Matrix4x4 relative)
    {
        relative=default;
        if(!RootAligned||revision!=Occurrence.Revision||section!=Occurrence.Scene||
            !SceneCatalogOccurrenceLedger.TryCompose(actorRoot,inverse,out var value)||
            !(Difference(value*Occurrence.StoredWorld,actorRoot)<.0001f))return false;
        var basis=actorRoot;basis.Translation=Vector3.Zero;
        if(!(MathF.Abs(basis.GetDeterminant()-1)<.0001f&&
            Difference(basis*Matrix4x4.Transpose(basis),Matrix4x4.Identity)<.0001f))return false;
        relative=value;
        return true;
    }
}

public sealed partial class EnvironmentRolePreview
{
    private sealed record SceneOrigin(ResourceIdentity Environment,string Catalog,ResourceIdentity Instance,
        IReadOnlyList<SourceExtent> Extents);

    private static SceneOrigin? ReadOrigin(NativeContainerLease root,SceneCatalogInstance selected,CancellationToken token)
    {
        // Same typed scene-global and ENTCATLG readers as SceneSectionReader. Use the
        // selected branch's catalog name, never a label from another branch in the section.
        var directory=root.Directory;
        if(directory.Objects.Where(o=>o.NativeType==SceneEnvironmentReader.NativeType).Take(2).ToArray() is not [var frame]||
            !new SceneEnvironmentReader().TryRead(frame,out var environment,out _,token)||environment is not {Version:17}||
            environment.Extent.Container!=directory.Identity||root.PhysicalExtents.Count is <1 or >32||
            root.PhysicalExtents.Any(e=>e.PayloadSha256?.Length!=64))return null;
        var name=selected.CatalogName;
        if(string.IsNullOrWhiteSpace(name)||name.Length>128||name.Any(char.IsControl))name="Scene section";
        return new(environment.Identity,name,selected.Identity,Array.AsReadOnly(root.PhysicalExtents.ToArray()));
    }

    private SceneOrigin? sceneOrigin;
    private IReadOnlyDictionary<string,Matrix4x4>? restTransforms;
    private float maximumRestError;
    internal string ReferenceRefusal {get;private set;}="Scene section unavailable.";

    private void CaptureScenePose(SceneOrigin? origin,IReadOnlyDictionary<ResourceIdentity,SceneHierarchyNode> nodes,
        Matrix4x4 parent,CancellationToken token)
    {
        if(origin==null||Occurrence.RegistryBinding?.Root==null||Occurrence.InstancePath.Count==0||
            origin.Instance!=Occurrence.InstancePath[0]||origin.Environment.Ordinal!=Occurrence.Scene.Ordinal||
            origin.Environment.IndexContentId!=Occurrence.Revision.IndexContentId)return;
        ReferenceRefusal="The scene branch has no verified rigid rest pose.";
        if(!Rigid(Occurrence.StoredWorld)||!Rigid(parent)||!Matrix4x4.Invert(Occurrence.StoredWorld,out _))return;
        AssetMemoryBudget.Reservation? memory=null;
        try
        {
            memory=MemoryBudget.Reserve(checked(16384L+primitiveNodes.Count*192L+joints.Length*256L),"scene reference matrices");
            var relative=new Matrix4x4[joints.Length];
            var sceneWorld=new Matrix4x4[joints.Length];
            float maximum=0;
            for(int i=0;i<joints.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                var joint=joints[i];
                if(!nodes.TryGetValue(joint.Id,out var node)||node.Record.Revision!=Occurrence.Revision||
                    node.TransformStatus!=SceneTransformStatus.Available||node.Record.ParentAttachmentIndex>=0||
                    node.WorldTransform==null||joint.Parent>=i||joint.Parent<0&&joint.Id!=Occurrence.Node)return;
                // The scene renderer starts from the complete container hierarchy. The isolated
                // animation instead starts at the TRANSFOR endpoint. Both must agree at rest.
                sceneWorld[i]=SceneRenderSession.Compose(node.WorldTransform,parent);
                relative[i]=joint.Parent<0?Matrix4x4.Identity:joint.Rest*relative[joint.Parent];
                float error=CinematicSceneReference.Difference(sceneWorld[i],relative[i]*Occurrence.StoredWorld);
                if(!Rigid(sceneWorld[i])||!(error<.0001f))return;
                maximum=Math.Max(maximum,error);
            }
            var rest=new Dictionary<string,Matrix4x4>(primitiveNodes.Count,StringComparer.Ordinal);
            foreach(var (key,ordinal) in primitiveNodes)rest.Add(key,sceneWorld[ordinal]);
            sceneOrigin=origin;restTransforms=rest.AsReadOnly();maximumRestError=maximum;
            held.Add(memory);memory=null;
        }
        catch(ArchiveException e)when(e.Code=="AssetMemoryLimit")
        {ReferenceRefusal="Not enough memory for the scene comparison.";}
        finally{memory?.Dispose();}
    }

    internal CinematicSceneReference? ReferenceFor(Matrix4x4 playbackRoot)=>
        sceneOrigin is {} origin&&restTransforms is {} rest&&Rigid(playbackRoot)
            ?new(Occurrence,origin.Environment,origin.Catalog,origin.Extents,rest,maximumRestError,playbackRoot):null;
}
