using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

namespace Deviant.Desktop;

public sealed partial class MixedCutscenePreviewWindow
{
    private readonly Grid viewGrid=new();
    private readonly TextBlock viewDescription;
    private readonly AssetMemoryBudget memory;
    private readonly AssetViewportService? viewportService;
    private CinematicRigCanvas? storedCanvas;
    private IDisposable? storedCpu,storedGpu;
    private Func<CinematicMixedPreviewGroupFrame,CancellationToken,Task<CinematicMixedStoredLayout>>? storedProvider;
    private bool changingMode;
    private string SeparateDescription=>$"Common stored interval [{plan.Start:0.###}, {plan.End:0.###}) s. Each source is framed independently. Items show geometry only. Scene placement, attachments, runtime retargeting and animation offsets are omitted.";
    public CheckBox StoredView {get;}=new(){Content="Shared view (stored address estimate)",Visibility=Visibility.Collapsed,
        ToolTip="Use the recorded address for all roles. Requires a standalone reference and rigid motion. No game camera or attachments.",
        Margin=new Thickness(15,4,0,4),VerticalAlignment=VerticalAlignment.Center,IsEnabled=false};
    public CinematicMixedStoredLayout? PublishedStoredLayout=>PublicationBlank?null:publishedLayout;
    private CinematicMixedStoredLayout? publishedLayout;

    internal void EnableStoredView(Func<CinematicMixedPreviewGroupFrame,CancellationToken,Task<CinematicMixedStoredLayout>> provider)
    {
        if(pair!=null||plan.TimingOnly||storedProvider!=null||initialization!=null)throw new InvalidOperationException("Unexpected shared view source.");
        if(plan.AbsoluteCandidate)
        {
            StoredView.Content="Shared view (stored absolute roots)";
            StoredView.ToolTip="Show the stored root tracks in one orbit camera. This does not simulate hand attachments or the game camera.";
        }
        storedProvider=provider;
        StoredView.Visibility=Visibility.Visible;
        StoredView.Checked+=ChangeMode;
        StoredView.Unchecked+=ChangeMode;
    }

    private async void ChangeMode(object sender,RoutedEventArgs args)
    {
        if(changingMode||disposed||lifetime.IsCancellationRequested||!StoredView.IsEnabled)return;
        controller.Pause();
        Hide("Switching views…");
        try
        {
            if(StoredView.IsChecked!=true){DisableSceneObjects();ReleaseStoredView();viewDescription.Text=SeparateDescription;}
            await SeekAsync(displayedTime==plan.End?plan.Start:displayedTime);
        }
        catch(OperationCanceledException){ }
        catch(Exception error){Fail(error);}
    }

    private void ReleaseStoredView()
    {
        if(storedCanvas!=null)
        {
            storedCanvas.Present(null);viewGrid.Children.Remove(storedCanvas);
            storedCanvas=null;tiles.Visibility=Visibility.Visible;
        }
        publishedLayout=null;
        storedGpu?.Dispose();storedGpu=null;storedCpu?.Dispose();storedCpu=null;
    }

    private static MatrixTransform3D Transform(Matrix4x4 m)=>new(new Matrix3D(m.M11,m.M12,m.M13,m.M14,
        m.M21,m.M22,m.M23,m.M24,m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44));

    private async Task<bool> PresentStoredAsync(CinematicMixedPreviewGroupFrame frame,CancellationToken token)
    {
        var provider=storedProvider??throw new InvalidOperationException("No mixed source.");
        IDisposable? cpu=null,gpu=null;
        bool checkingSource=false;
        try
        {
            var layout=await Task.Run(()=>provider(frame,token),token);
            token.ThrowIfCancellationRequested();
            if(layout.TimelineSeconds!=frame.TimelineSeconds||layout.ItemOwners.Count!=items.Length||
                layout.AddressSource.IndexContentId!=frame.Plan.Entry.Revision.IndexContentId||
                layout.UsesAbsoluteOwners!=plan.AbsoluteCandidate||layout.UsesAbsoluteOwners&&layout.AddressSource!=plan.Entry.Script)
                throw new InvalidOperationException("Stored view source changed.");
            if((frame.SecondActor==null)!=(layout.SecondActorFromInPlace==null))
                throw new InvalidOperationException("Shared character count changed.");
            var actors=new List<(ModelAnimationFrame Pose,Matrix4x4 Transform,string Label)>
                {(frame.ActorPose,layout.ActorFromInPlace,Label(plan.Actor.ExactRow?.RoleName,"Character"))};
            if(frame.SecondActor is {} second)
                actors.Add((second.Pose,layout.SecondActorFromInPlace!.Value,Label(second.Plan.Clock.ExactRow?.RoleName,"Second character")));
            var partsToDraw=actors.SelectMany(a=>a.Pose.Primitives.Values);
            long vertices=partsToDraw.Sum(p=>(long)p.Positions.Count);
            long indices=partsToDraw.Sum(p=>(long)p.Indices.Count);
            int parts=actors.Sum(a=>a.Pose.Primitives.Count);
            foreach(var tile in items)
            {
                parts+=tile.Models.Count;
                vertices+=tile.Models.Values.Sum(p=>(long)p.Part.Positions.Count);
                indices+=tile.Models.Values.Sum(p=>(long)p.Part.Indices.Count);
            }
            if(parts>8192||vertices>350000||indices>2100000)
                throw new InvalidDataException("These meshes exceed the shared view size limit.");
            Task<Model3DGroup> BuildColors()
            {
                cpu=memory.Reserve(65536+vertices*128+indices*12+parts*2048L,"shared mixed meshes");
                gpu=viewportService?.ReserveGpu(65536+vertices*64+indices*4,"shared mixed meshes");
                return BuildStoredColorsAsync(frame,layout,actors,token);
            }

            // The GPU needs only the clocked transforms. Keep the original order of
            // budget admission for colored playback, which may omit optional objects.
            bool requested=Materials?.Toggle.IsChecked==true&&SceneObjectsView.IsChecked==true;
            Model3DGroup? models=requested?null:await BuildColors();
            var scene=await PrepareSceneObjectsAsync(frame,vertices,indices,parts,token);
            if(Materials is {} renderer)
            {
                if(scene!=null&&renderer.Toggle.IsChecked==true)
                    await renderer.PresentAsync(null,materialGroup,sceneMeshes!.Source,
                        new(plan,frame.ActorPose,layout.ActorFromInPlace,frame.SecondActor?.Pose,layout.SecondActorFromInPlace,
                            frame.Items[0].PrimitiveTransforms,scene.Poses),token);
                else if(renderer.View!=null)await renderer.ReleaseAsync();
            }
            token.ThrowIfCancellationRequested();
            Model3DGroup? withScene=null;
            if(Materials?.View==null)
            {
                // An optional material refusal retains the sampled clocks and roles.
                models??=await BuildColors();
                if(scene!=null)
                {
                    var source=sceneMeshes!;
                    try{withScene=await Task.Run(()=>source.Attach(models,scene,token),token);}
                    catch(Exception error)when(SceneRefusal(error))
                    {
                        token.ThrowIfCancellationRequested();RefuseSceneObjects(error);scene=null;
                    }
                }
            }
            checkingSource=true;
            if(scene!=null)
            {
                try{await Task.Run(sceneMeshes!.Source.EnsureCurrent,token);}
                catch(Exception error)when(SceneRefusal(error))
                {
                    token.ThrowIfCancellationRequested();
                    if(Materials!=null)await Materials.ReleaseAsync();
                    RefuseSceneObjects(error);scene=null;withScene=null;
                    // A scene refusal after a successful upload must not leave the GPU
                    // view visible, or reuse the previous pose as the new frame.
                    checkingSource=false;
                    models??=await BuildColors();
                    checkingSource=true;
                }
            }
            await Task.Run(ensureCurrent,token);
            checkingSource=false;
            token.ThrowIfCancellationRequested();
            if(storedCanvas==null)
            {
                storedCanvas=new CinematicRigCanvas(actors.Select(a=>a.Label).Concat(
                    items.Select((tile,i)=>$"Item {i+1} · {Label(tile.Source.ItemLink.Target.StoredObjectLabel,"Object")}")));
                viewGrid.Children.Insert(1,storedCanvas);
            }
            if(models!=null)
                storedCanvas.PresentMixed(layout.AddressId,withScene??models,layout.CameraLeadBounds,layout.UsesAbsoluteOwners,scene!=null);
            else if(storedCpu!=null)storedCanvas.Present(null);
            storedCanvas.Visibility=Materials?.View==null?Visibility.Visible:Visibility.Hidden;
            publishedLayout=layout;
            tiles.Visibility=Visibility.Hidden;
            storedCpu?.Dispose();storedGpu?.Dispose();
            storedCpu=cpu;storedGpu=gpu;cpu=gpu=null;
            viewDescription.Text=scene!=null?
                "Stored scene estimate · Green objects follow their own action intervals. Runtime substitutions, attachments and the game camera are unverified.":layout.UsesAbsoluteOwners?
                "Stored absolute roots · All tracks play in their original coordinates. No scene geometry, hand attachment or game camera is applied.":
                "Stored address estimate · All displayed roles share one orbit camera. Geometry only. Scene placement and attachments are unverified.";
            PublishSceneObjects(scene);
            return true;
        }
        catch(Exception error)when(!checkingSource&&error is InvalidDataException or ViewportGpuBudgetException or ArchiveException {Code:"AssetMemoryLimit"})
        {
            token.ThrowIfCancellationRequested();
            changingMode=true;
            try{StoredView.IsChecked=false;}
            finally{changingMode=false;}
            if(Materials!=null)await Materials.ReleaseAsync();
            DisableSceneObjects();ReleaseSceneObjects();
            viewDescription.Text="Separate views · "+(error is InvalidDataException?error.Message:"Not enough memory for the shared view.");
            return false;
        }
        finally{gpu?.Dispose();cpu?.Dispose();}
    }

    private Task<Model3DGroup> BuildStoredColorsAsync(CinematicMixedPreviewGroupFrame frame,CinematicMixedStoredLayout layout,
        IReadOnlyList<(ModelAnimationFrame Pose,Matrix4x4 Transform,string Label)> actors,CancellationToken token)
    {
        // Borrow only frozen rigid geometry on the worker. Never mutate live separate tiles.
        var props=new List<(Geometry3D Geometry,Matrix4x4 Matrix,int Color)>();
        for(int i=0;i<items.Length;i++)
            foreach(var (key,part) in items[i].Models)
            {
                token.ThrowIfCancellationRequested();
                props.Add((part.Model.Geometry,layout.FromRigidHierarchy(frame.Items[i].PrimitiveTransforms[key]),i+actors.Count));
            }
        return Task.Run(()=>
        {
            var group=new Model3DGroup();
            void Add(Geometry3D geometry,Matrix4x4 matrix,int color)
            {
                var material=new DiffuseMaterial(CinematicRigCanvas.ActorBrush(color));
                group.Children.Add(new GeometryModel3D(geometry,material){BackMaterial=material,Transform=Transform(matrix)});
            }
            for(int i=0;i<actors.Count;i++)
            foreach(var part in actors[i].Pose.Primitives.Values)
            {
                token.ThrowIfCancellationRequested();
                if(part.Topology!=PrimitiveTopology.Triangles||part.Positions.Count==0||part.Indices.Count==0||
                    part.Indices.Count%3!=0||part.Normals!=null&&part.Normals.Count!=part.Positions.Count)
                    throw new InvalidDataException("The actor needs complete triangle geometry.");
                var positions=new Point3DCollection(part.Positions.Count);
                var normals=new Vector3DCollection(part.Normals?.Count??0);
                var indices3D=new Int32Collection(part.Indices.Count);
                for(int j=0;j<part.Positions.Count;j++)
                {
                    if((j&1023)==0)token.ThrowIfCancellationRequested();
                    var p=part.Positions[j];
                    if(!float.IsFinite(p.LengthSquared()))throw new InvalidDataException("Invalid actor vertex.");
                    positions.Add(new(p.X,p.Y,p.Z));
                    if(part.Normals is not {} values)continue;
                    var normal=values[j];
                    if(!float.IsFinite(normal.LengthSquared()))throw new InvalidDataException("Invalid actor normal.");
                    normals.Add(new(normal.X,normal.Y,normal.Z));
                }
                for(int j=0;j<part.Indices.Count;j++)
                {
                    if((j&2047)==0)token.ThrowIfCancellationRequested();
                    uint index=part.Indices[j];
                    if(index>=positions.Count)throw new InvalidDataException("Invalid actor triangle.");
                    indices3D.Add((int)index);
                }
                Add(new MeshGeometry3D{Positions=positions,Normals=normals,TriangleIndices=indices3D},actors[i].Transform,i);
            }
            foreach(var prop in props){token.ThrowIfCancellationRequested();Add(prop.Geometry,prop.Matrix,prop.Color);}
            group.Freeze();return group;
        },token);
    }
}
