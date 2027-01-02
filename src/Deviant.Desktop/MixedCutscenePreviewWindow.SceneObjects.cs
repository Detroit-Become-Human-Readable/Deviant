using System.IO;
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
    public CheckBox SceneObjectsView {get;}=new(){Content="Show stored scene objects",Visibility=Visibility.Collapsed,
        IsEnabled=false,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(15,4,0,4),
        ToolTip="Check the original scene paths and object motion. Objects only appear during their verified action intervals."};
    private readonly TextBlock? coverage,omissions;
    internal CheckBox RestPose {get;}=new(){Content="Use objects’ scene poses",Visibility=Visibility.Collapsed,
        IsEnabled=false,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(15,4,0,4)};
    private Func<CancellationToken,Task<CinematicMixedSceneObjects>>? sceneProvider;
    private SceneMeshes? sceneMeshes;
    private string? sceneDiagnostic;
    internal CinematicSurfaceView? Materials {get;private set;}
    private CinematicMixedPreviewGroupSession? materialGroup;

    internal void EnableSceneMaterials(CinematicMixedPreviewGroupSession source,NativeModelSession models)
    {
        if(initialization!=null||Materials!=null||!ReferenceEquals(source.Plan,plan)||sceneProvider==null||
            !plan.AbsoluteCandidate||!ReferenceEquals(memory,models.MemoryBudget))
            throw new InvalidOperationException("Unexpected material source.");
        materialGroup=source;
        Materials=new(viewportService,models,async ()=>
        {
            if(disposed||lifetime.IsCancellationRequested)return;
            try{await SeekAsync(displayedTime==plan.End?plan.Start:displayedTime);}
            catch(OperationCanceledException){}
            catch(Exception error){Fail(error);}
        });
        var controls=(WrapPanel)RestPose.Parent;
        controls.Children.Add(Materials.Toggle);
        ((StackPanel)controls.Parent).Children.Insert(1,Materials.Status);
        viewGrid.Children.Insert(viewGrid.Children.IndexOf(shield),Materials.Host);
    }
    private IReadOnlyList<CinematicSceneObjectPose> scenePoses=[];
    internal IReadOnlyList<CinematicSceneObjectPose> PublishedSceneObjects=>PublicationBlank?[]:scenePoses;
    internal string? SceneDiagnostic=>sceneDiagnostic;

    internal void EnableSceneObjects(Func<CancellationToken,Task<CinematicMixedSceneObjects>> provider)
    {
        if(!plan.AbsoluteCandidate||storedProvider==null||sceneProvider!=null||initialization!=null)
            throw new InvalidOperationException("Unexpected scene object source.");
        sceneProvider=provider;
        SceneObjectsView.Checked+=ChangeObjects;
        SceneObjectsView.Unchecked+=ChangeObjects;
        RestPose.Checked+=ChangeObjects;
        RestPose.Unchecked+=ChangeObjects;
        ToolTipService.SetShowOnDisabled(RestPose,true);
    }

    private async void ChangeObjects(object sender,RoutedEventArgs args)
    {
        if(changingMode||disposed||lifetime.IsCancellationRequested||!SceneObjectsView.IsEnabled||StoredView.IsChecked!=true)return;
        if(sender==RestPose&&!RestPose.IsEnabled)return;
        if(sender!=RestPose)controller.Pause();
        sceneDiagnostic=null;
        try{await SeekAsync(displayedTime==plan.End?plan.Start:displayedTime);}
        catch(OperationCanceledException){}
        catch(Exception error){Fail(error);}
    }

    private void DisableSceneObjects()
    {
        Materials?.Available(false);
        SceneObjectsView.IsEnabled=false;
        SceneObjectsView.IsChecked=false;
        SceneObjectsView.Visibility=Visibility.Collapsed;
        ResetRestPose();
        sceneDiagnostic=null;
        ShowCoverage(null);
    }

    private void ResetRestPose()
    {
        RestPose.IsEnabled=false;
        RestPose.IsChecked=false;
        RestPose.Visibility=Visibility.Collapsed;
    }

    // Only called inside the controller's serialized update or after its drain.
    private void ReleaseSceneObjects()
    {
        sceneMeshes?.Dispose();sceneMeshes=null;scenePoses=[];
    }

    private sealed record SceneDraw(IReadOnlyList<CinematicSceneObjectPose> Poses,double Time);
    private sealed class SceneMeshes:IDisposable
    {
        internal readonly CinematicMixedSceneObjects Source;
        private readonly Dictionary<CinematicSceneObjectAction,Dictionary<string,MeshGeometry3D>> models=new();
        private readonly IDisposable cpu;
        private readonly IDisposable? gpu;

        // Reserve on the viewport dispatcher. Only the bounded metadata counts are
        // inspected here. Neither the worker nor its failure path touches the GPU ledger.
        internal SceneMeshes(CinematicMixedSceneObjects source,AssetMemoryBudget memory,AssetViewportService? service,
            long baseVertices,long baseIndices,int baseParts)
        {
            Source=source;
            var all=source.Actions.SelectMany(a=>a.Geometry.Primitives);
            long vertices=all.Sum(p=>(long)p.Positions.Count),indices=all.Sum(p=>(long)p.Indices.Count);
            int parts=all.Count();
            if(baseParts+parts>8192||baseVertices+vertices>350000||baseIndices+indices>2100000)
                throw new InvalidDataException("Scene objects exceed the shared mesh limit.");
            cpu=memory.Reserve(65536+vertices*128+indices*12+parts*4096L,"stored scene object meshes and transforms");
            try{gpu=service?.ReserveGpu(65536+vertices*64+indices*4,"stored scene object meshes");}
            catch{cpu.Dispose();throw;}
        }

        internal void BuildGeometry(CancellationToken token)
        {
            foreach(var action in Source.Actions)
            {
                var prepared=new Dictionary<string,MeshGeometry3D>(StringComparer.Ordinal);
                foreach(var part in action.Geometry.Primitives)
                {
                    token.ThrowIfCancellationRequested();
                    if(part.Topology!=PrimitiveTopology.Triangles||part.Positions.Count==0||part.Indices.Count==0||
                        part.Indices.Count%3!=0||part.Skin!=null||part.Normals!=null&&part.Normals.Count!=part.Positions.Count)
                        throw new InvalidDataException("Scene object mesh is incomplete.");
                    var mesh=new MeshGeometry3D
                    {
                        Positions=new Point3DCollection(part.Positions.Select(p=>new Point3D(p.X,p.Y,p.Z))),
                        TriangleIndices=new Int32Collection(part.Indices.Select(i=>checked((int)i)))
                    };
                    if(part.Normals is {} normals)mesh.Normals=new Vector3DCollection(normals.Select(v=>new Vector3D(v.X,v.Y,v.Z)));
                    mesh.Freeze();prepared.Add(part.Key,mesh);
                }
                models.Add(action,prepared);
            }
        }

        internal SceneDraw Prepare(CinematicMixedPreviewGroupFrame frame,CancellationToken token,bool rest=false)
        {
            var poses=Source.Sample(frame,token);
            if(rest)poses=poses.Select(p=>p with{Matrices=p.Action.SceneReference?.RestTransforms??
                throw new InvalidDataException("Scene reference unavailable.")}).ToArray();
            foreach(var pose in poses)
            {
                var parts=models[pose.Action];
                if(parts.Count!=pose.Matrices.Count)throw new InvalidDataException("Incomplete scene object frame.");
                foreach(var key in parts.Keys)
                {
                    token.ThrowIfCancellationRequested();
                    if(!pose.Matrices.TryGetValue(key,out var transform)||!Valid(transform))
                        throw new InvalidDataException("Missing scene object transform.");
                }
            }
            return new(poses,frame.TimelineSeconds);
        }

        internal Model3DGroup Attach(Model3DGroup original,SceneDraw draw,CancellationToken token)
        {
            if(draw.Poses.Count==0)return original;
            var group=new Model3DGroup();
            foreach(var child in original.Children)group.Children.Add(child);
            var material=new DiffuseMaterial(CinematicRigCanvas.ActorBrush(3));
            foreach(var pose in draw.Poses)
            foreach(var (key,mesh) in models[pose.Action])
            {
                token.ThrowIfCancellationRequested();
                group.Children.Add(new GeometryModel3D(mesh,material){Transform=Transform(pose.Matrices[key]),BackMaterial=material});
            }
            group.Freeze();return group;
        }

        public void Dispose(){gpu?.Dispose();cpu.Dispose();Source.Dispose();}
    }

    private async Task<SceneDraw?> PrepareSceneObjectsAsync(CinematicMixedPreviewGroupFrame frame,
        long vertices,long indices,int parts,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(SceneObjectsView.IsChecked!=true||sceneProvider is not {} provider)return null;
        try
        {
            if(sceneMeshes is {} loaded)
            {
                bool rest=RestPose.IsEnabled&&RestPose.IsChecked==true;
                return await Task.Run(()=>loaded.Prepare(frame,token,rest),token);
            }

            shieldText.Text="Checking stored scene objects…";
            var source=await Task.Run(()=>provider(token),token);
            SceneMeshes pending;
            try
            {
                token.ThrowIfCancellationRequested();
                pending=new SceneMeshes(source,memory,viewportService,vertices,indices,parts);
            }
            catch{source.Dispose();throw;}
            try
            {
                var draw=await Task.Run(()=>
                {
                    pending.BuildGeometry(token);
                    return pending.Prepare(frame,token);
                },token);
                // The serialized controller cancels superseded seeks and drains on close.
                token.ThrowIfCancellationRequested();
                sceneMeshes=pending;
                return draw;
            }
            catch{pending.Dispose();throw;}
        }
        catch(Exception e)when(SceneRefusal(e))
        {
            token.ThrowIfCancellationRequested();
            RefuseSceneObjects(e);
            return null;
        }
    }

    private static bool SceneRefusal(Exception e)=>e is InvalidDataException or IOException or ViewportGpuBudgetException
        or OperationCanceledException or InvalidOperationException or OverflowException;

    private void RefuseSceneObjects(Exception error)
    {
        changingMode=true;
        try{SceneObjectsView.IsChecked=false;}
        finally{changingMode=false;}
        ReleaseSceneObjects();
        sceneDiagnostic=error switch
        {
            ViewportGpuBudgetException=>"Not enough graphics memory for additional objects.",
            ArchiveException {Code:"AssetMemoryLimit"}=>"Not enough memory for additional objects.",
            ArchiveException {Code:"SceneObjectLimit"}=>"Scene objects exceed the preview read limit.",
            ArchiveException {Code:"SourceChanged"}=>"Scene object source changed. Reopen the preview.",
            OperationCanceledException=>"Scene object lookup timed out.",
            InvalidDataException when error.Message.Length<=180&&!error.Message.Any(char.IsControl)=>error.Message,
            InvalidOperationException=>"Scene objects could not be prepared. Reopen the preview to try again.",
            _=>"Scene objects could not be verified."
        };
    }

    private void PublishSceneObjects(SceneDraw? draw)
    {
        if(sceneProvider==null)return;
        SceneObjectsView.IsEnabled=true;
        SceneObjectsView.Visibility=Visibility.Visible;
        Materials?.Available(draw!=null);
        scenePoses=draw?.Poses??[];
        if(draw!=null&&sceneMeshes!=null)
        {
            var actions=sceneMeshes.Source.Actions;
            RestPose.Visibility=Visibility.Visible;
            RestPose.IsEnabled=actions.All(a=>a.SceneReference is {RootAligned:true});
            RestPose.ToolTip=RestPose.IsEnabled?"Compare the scene rest poses during the same action intervals.":
                actions.Select(a=>a.ReferenceRefusal).FirstOrDefault(s=>s!=null)??"Scene roots could not be matched.";
            if(RestPose.IsEnabled)
            {
                string name=ScenePoseDescription.Catalog(actions[0].SceneReference!);
                string label=Materials?.View!=null?"Scene objects":"Green objects";
                viewDescription.Text=$"{name} · "+label+(RestPose.IsChecked==true?" show their scene rest poses.":" follow their animation tracks.")+
                    " Clip and scene roots match. Runtime placement is unverified.";
            }
        }
        else ResetRestPose();
        ShowCoverage(draw);
    }

    private void ShowCoverage(SceneDraw? draw)
    {
        if(coverage==null||omissions==null)return;
        string info;
        if(draw!=null&&sceneMeshes!=null)
        {
            int active=draw.Poses.Count;
            int primary=plan.ActorCount+items.Length;
            coverage.Text=$"{primary+active} of {primary+plan.OmittedRoles.Count} roles active · {active} scene {(active==1?"object":"objects")}";
            var next=sceneMeshes.Source.Actions.Select(a=>a.Clock.TimelineStart).Where(t=>t>draw.Time).DefaultIfEmpty(double.NaN).Min();
            info=active==0?(double.IsFinite(next)?$"Next scene object action at {next:0.###} s.":"No further scene object actions."):
                string.Join(" · ",draw.Poses.Select(p=>Label(p.Action.Row.RoleName,"Scene object")));
            if(sceneMeshes.Source.Omitted.Count>0)info+=" · Omitted · "+string.Join(" · ",sceneMeshes.Source.Omitted);
        }
        else
        {
            coverage.Text=$"{plan.CoverageLabel} · Showing only the verified roles.";
            info=sceneDiagnostic??"Omitted · "+string.Join(" · ",plan.OmittedRoles);
        }
        omissions.Text=info;omissions.ToolTip=info;
        if(draw is {Poses.Count:>0}&&publishedLayout is {} layout&&RestPose.IsEnabled)
            omissions.ToolTip=string.Join("\n",draw.Poses.Select(p=>Label(p.Action.Row.RoleName,"Scene object")+" · "+
                ScenePoseDescription.Describe(p.Action.SceneReference!,layout.ActorFromInPlace,RestPose.IsChecked==true)))+
                (sceneMeshes!.Source.Omitted.Count>0?"\nOmitted · "+string.Join(" · ",sceneMeshes.Source.Omitted):"");
    }
}
