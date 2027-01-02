using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

namespace Deviant.Desktop;

/// <summary>One optional native renderer, driven by the owning window's serialized playback controller.</summary>
internal sealed class CinematicSurfaceView
{
    internal readonly Border Host=new(){Visibility=Visibility.Collapsed};
    internal readonly CheckBox Toggle=new(){Content="Preview materials",Visibility=Visibility.Collapsed,
        Margin=new Thickness(14,4,0,4),VerticalAlignment=VerticalAlignment.Center,
        ToolTip="Load verified surface graphs and preview textures. Unsupported surfaces are omitted. Turn off for complete colored geometry."};
    internal readonly TextBlock Status=new(){Visibility=Visibility.Collapsed,TextWrapping=TextWrapping.Wrap};
    private readonly AssetViewportService? service;
    private readonly NativeModelSession? models;
    private CinematicSurfaceBatch? batch;
    private CinematicPreviewFraming? framing;
    internal AssetViewport? View {get;private set;}
    private ulong sequence;
    private bool changing;
    private bool ready;
    private readonly Func<Task> refresh;

    internal CinematicSurfaceView(AssetViewportService? service,NativeModelSession? models,Func<Task> refresh)
    {
        this.service=service;this.models=models;this.refresh=refresh;
        Toggle.Checked+=Change;Toggle.Unchecked+=Change;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(Status,System.Windows.Automation.AutomationLiveSetting.Polite);
    }

    internal void Available(bool allowed)
    {
        Toggle.Visibility=allowed&&service!=null&&models!=null?Visibility.Visible:Visibility.Collapsed;
        if(!allowed)
        {
            changing=true;
            try{Toggle.IsChecked=false;Status.Visibility=Visibility.Collapsed;Host.Visibility=Visibility.Collapsed;}
            finally{changing=false;}
        }
    }

    private async void Change(object sender,RoutedEventArgs args)
    {
        if(changing||!Toggle.IsEnabled)return;
        Status.Visibility=Toggle.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
        Status.ToolTip=null;
        Status.Text=Toggle.IsChecked==true?"Preparing verified material inputs…":"";
        await refresh();
    }

    internal async Task ReleaseAsync()
    {
        Host.Dispatcher.VerifyAccess();
        ready=false;Host.Visibility=Visibility.Collapsed;
        var view=View;View=null;framing=null;
        Host.Child=null;
        try{if(view!=null)await view.DisposeAsync();}
        finally{batch?.Dispose();batch=null;}
    }

    internal async Task PresentAsync(CinematicActorSceneSession? pair,CinematicMixedPreviewGroupSession? group,
        CinematicMixedSceneObjects? objects,CinematicSurfaceBatch.Sample sample,CancellationToken token)
    {
        Host.Dispatcher.VerifyAccess();
        if(Toggle.IsChecked!=true){if(View!=null)await ReleaseAsync();return;}
        try
        {
            if(service==null||models==null)throw new InvalidOperationException("No material service.");
            if(!ready)
            {
                batch=await Task.Run(()=>CinematicSurfaceBatch.OpenAsync(models,pair,group,objects,token),token);
                token.ThrowIfCancellationRequested();
                View=new AssetViewport{UseSelectionTint=false,TransientGeometry=true};
                View.SetModelObjectControls(false);
                View.SetService(service);
                Host.Child=View;Host.Visibility=Visibility.Visible;
                await View.LoadSnapshotAsync(batch.Snapshot,token);
                token.ThrowIfCancellationRequested();
                View.ValidateCinematicMaterials(batch.Prepared);
                var fit=framing=new CinematicPreviewFraming{Angled=true};
                var view=View;
                view.SizeChanged+=(_,_)=>{if(ReferenceEquals(View,view))fit.Fit(view);};
                view.Viewport.PreviewMouseDown+=(_,_)=>fit.TakeControl();
                view.Viewport.PreviewMouseWheel+=(_,_)=>fit.TakeControl();
                view.Viewport.PreviewKeyDown+=(_,_)=>fit.TakeControl();
                ready=true;
            }
            var scene=batch!;var viewport=View!;
            var (actors,all)=scene.Pose(sample,++sequence,token);
            Host.Visibility=Visibility.Visible;
            viewport.PlaceCinematicObjects(actors,all);
            framing!.Present(viewport,all);
            if(!await viewport.UpdatePoseAsync(actors,token)||viewport.LastRenderException!=null)
                throw new InvalidDataException("Material viewport could not present the pose.");
            token.ThrowIfCancellationRequested();
            scene.EnsureCurrent();
            Status.Text=$"{scene.Summary} · {all.Primitives.Count} active";
            Status.ToolTip=scene.Details;
            System.Windows.Automation.AutomationProperties.SetHelpText(Status,scene.Details);
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested)
        {
            Host.Visibility=Visibility.Hidden;
            if(!ready)await ReleaseAsync();
            throw;
        }
        catch(ArchiveException e)when(e.Code=="SourceChanged"){await ReleaseAsync();throw;}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            await ReleaseAsync();
            token.ThrowIfCancellationRequested();
            changing=true;
            try{Toggle.IsChecked=false;}finally{changing=false;}
            Status.Visibility=Visibility.Visible;
            Status.Text=(error switch
            {
                ViewportGpuBudgetException=>"Not enough graphics memory.",
                ArchiveException{Code:"AssetMemoryLimit"}=>"Not enough asset memory.",
                OperationCanceledException=>"Material request timed out.",
                InvalidDataException when error.Message.Length<140=>error.Message,
                _=>"Material preview unavailable."
            })+" Showing colored geometry.";
            System.Diagnostics.Trace.TraceWarning("Cinematic material preview: "+error.Message);
        }
    }
}

public partial class AssetViewport
{
    internal bool TransientGeometry {get;init;}
    internal ResourceIdentity? CinematicShader(HelixToolkit.Wpf.SharpDX.InstancingMeshGeometryModel3D model)
    {
        Dispatcher.VerifyAccess();
        if(!TransientGeometry||snapshot==null)return null;
        var part=parts.Single(p=>ReferenceEquals(p.Model,model));
        return snapshot.Meshes[part.GeometryKey!].MaterialsByPrimitive![part.PrimitiveKey];
    }
    internal void ValidateCinematicMaterials(IReadOnlyDictionary<string,CinematicSurface> expected)
    {
        Dispatcher.VerifyAccess();
        if(parts.Count!=expected.Count||parts.Select(p=>p.PrimitiveKey).Distinct().Count()!=parts.Count)
            throw new InvalidDataException("Unexpected renderer part count.");
        foreach(var part in parts)
        {
            if(!expected.TryGetValue(part.PrimitiveKey,out var binding)||binding.Material?.Asset.SurfaceGraph is not {} graph||
                part.MaterialLease is not {SurfaceMapped:true,IsUnavailable:false,SuppressCoverage:false} lease||
                part.Occurrences.Count!=1||!part.Occurrences[0].World.IsIdentity||
                lease.IsTransparent!=(binding.Coverage is CinematicCoverage.Blended or CinematicCoverage.BlendedCutout)||
                graph.TextureSlots.Any(slot=>!lease.SamplesSlot(slot))||
                lease.Diagnostics.Any(d=>d.StartsWith("BaseColor:",StringComparison.Ordinal)))
                throw new InvalidDataException("Incomplete material or transparency pass.");
        }
    }

    // Rigid parts keep their immutable vertex and UV buffers. Update just the instance
    // matrix. Inactive occurrences stay loaded across gaps and are never drawn there.
    internal void PlaceCinematicObjects(ViewportPoseFrame actors,ViewportPoseFrame all)
    {
        Dispatcher.VerifyAccess();
        foreach(var part in parts)
        {
            if(actors.Primitives.ContainsKey(part.PrimitiveKey))continue;
            bool active=all.FromOwnerSpace!.TryGetValue(part.PrimitiveKey,out var world);
            SetVisibility(part.Occurrences[0].Key,active);
            if(active)
            {
                if(!float.IsFinite(world.Translation.LengthSquared())||!(Math.Abs(world.GetDeterminant()-1)<.001f))
                    throw new InvalidDataException("Invalid cinematic object matrix.");
                part.Model.Instances=new[]{ViewportGeometry.NativeMatrix(world)};
            }
        }
    }
}
