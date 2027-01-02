using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;

internal static class NativeMeshProjectPanelChecks
{
    internal static void Run(string index,string first,string second,string expected,string output)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        var dispatcher=Dispatcher.CurrentDispatcher;var prior=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var pump=new DispatcherFrame();var task=ExerciseAsync(app,index,first,second,expected,output);
            _=task.ContinueWith(_=>dispatcher.BeginInvoke(new Action(()=>pump.Continue=false)),TaskScheduler.Default);
            Dispatcher.PushFrame(pump);task.GetAwaiter().GetResult();Need(app.Windows.Count==0,"Unexpected visible window.");
        }finally{SynchronizationContext.SetSynchronizationContext(prior);ThemePalette.Dispose();}
    }
    private static async Task ExerciseAsync(Application app,string index,string first,string second,string expected,string output)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(4));var token=deadline.Token;
        var budget=new AssetMemoryBudget(768L<<20);
        var source=await new ArchiveReader().OpenAsync(index,cancellationToken:token);
        var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        Directory.CreateDirectory(output);
        byte[] projectWire=await File.ReadAllBytesAsync(expected,token);
        NativeRigidMeshReceipt[] requested;
        using(var project=NativeRigidMeshProject.Read(projectWire,budget,token))requested=project.Receipts.ToArray();
        bool placed=requested.Any(r=>r.Placement!=null);
        string corrupt=Path.Combine(output,"corrupt.dmproj");var damaged=projectWire.ToArray();damaged[^1]^=1;
        using(var f=new FileStream(corrupt,FileMode.CreateNew,FileAccess.Write))f.Write(damaged);
        var tmpBefore=Directory.GetDirectories(Path.GetTempPath(),"deviant-mesh-project-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
        await using(var refs=new CatalogReferenceProvider(source,budget))
        await using(var catalogs=new TextureCatalogSession(source,rev,referenceProvider:refs))
        using(var pause=catalogs.PauseBackgroundDiscovery())
        await using(var textures=new NativeTextureSession(catalogs))
        using(var native=await NativeContainerLease.OpenMetadataAsync(source,new(source.IndexContentId,111405),budget,token))
        {
            var member=native.Directory.Objects.Single(f=>f.NativeType==2130&&f.NativeId==189577);
            using var model=await new NativeModelSession(textures,budget).LoadSnapshotAsync(native,new(source.IndexContentId,111404),[new NativeModelSelection(member.Identity,0)],token:token);
            foreach(bool light in new[]{false,true})
            {
                ThemePalette.Dispose();ThemePalette.Initialize(app,light);
                var panel=new NativeMeshRecipePanel();
                Need(panel.Attach(source,model)&&panel.CombineProject.IsEnabled&&!panel.SaveProject.IsEnabled,"Project input did not attach.");
                panel.ProjectSection.IsExpanded=true;
                async Task Click(Button button)
                {Need(button.IsEnabled,"Disabled "+button.Content);button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await panel.Running.WaitAsync(token);}
                panel.ChooseProjectRecipes=()=>null;await Click(panel.CombineProject);Need(!panel.HasProject,"Picker cancel prepared a project.");
                panel.ChooseProjectRecipes=()=>[second,first];await Click(panel.CombineProject);
                Need(panel.HasProject&&panel.SaveProject.IsEnabled&&panel.ProjectStatus.Text.StartsWith("Validated 2",StringComparison.Ordinal),"Combine failed: "+panel.ProjectStatus.Text);
                bool presented=false;
                panel.PresentPreview=(snapshot,ct)=>
                {
                    Need(snapshot.Meshes.Count==2&&snapshot.Materials.Count==2&&snapshot.Materials.Values.All(m=>m.PreparationComplete),"Both meshes/materials not presented.");
                    Need(snapshot.Meshes.Values.Select(m=>m.Geometry.Primitives.Single().Positions.Count).Order().SequenceEqual(new[]{36,72}),"Unexpected preview geometry.");
                    if(placed)
                    {
                        Need(snapshot.IncompletePreviewReason?.Contains("catalog-local",StringComparison.Ordinal)==true&&
                            snapshot.Occurrences.Count==2,"Placed project preview mislabeled.");
                        foreach(var receipt in requested)
                        {
                            var mesh=snapshot.Meshes.Values.Single(m=>m.Identity.MemberPath!.EndsWith("/2130/"+receipt.NativeMeshId,StringComparison.Ordinal));
                            var occurrence=snapshot.Occurrences.Single(o=>o.GeometryKey==mesh.Key);
                            Need((occurrence.World.Translation-(receipt.Placement?.Delta??Vector3.Zero)).Length()<.0001f&&
                                occurrence.PlacementOrigin==RenderPlacementOrigin.SceneOccurrence&&!occurrence.SourceVisibilityKnown,
                                "Placed project lost native source coordinates.");
                        }
                    }
                    else Need(snapshot.Occurrences.All(o=>o.PlacementOrigin==RenderPlacementOrigin.ModelLocal),"Pure mesh project changed preview coordinate mode.");
                    presented=true;return Task.CompletedTask;
                };
                await Click(panel.PreviewProject);Need(presented&&panel.ProjectStatus.Text.StartsWith("Validated",StringComparison.Ordinal),"Preview failed: "+panel.ProjectStatus.Text);
                string target=Path.Combine(output,(light?"light":"dark")+".dmproj");
                panel.ChooseProjectOutput=()=>target;await Click(panel.SaveProject);
                Need(File.ReadAllBytes(target).SequenceEqual(projectWire),"Saved project differs.");
                panel.ChooseProjectInput=()=>target;await Click(panel.OpenProject);
                Need(panel.ProjectStatus.Text.StartsWith("Validated 2",StringComparison.Ordinal),"Reopen failed: "+panel.ProjectStatus.Text);
                panel.ChooseProjectInput=()=>corrupt;await Click(panel.OpenProject);
                Need(panel.HasProject&&panel.ProjectStatus.Text.StartsWith("Unable",StringComparison.Ordinal),"Bad project removed previous result.");
                panel.ChooseProjectRecipes=()=>[first,first];await Click(panel.CombineProject);
                Need(panel.HasProject&&panel.ProjectStatus.Text.StartsWith("Unable",StringComparison.Ordinal),"Duplicate replaced previous project.");
                panel.ChooseProjectRecipes=()=>[second,first];
                panel.CombineProject.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Need(panel.Cancel.IsEnabled&&!panel.SaveProject.IsEnabled,"Busy project allowed competing action.");
                panel.Cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await panel.Running.WaitAsync(token);
                Need(panel.HasProject&&panel.ProjectStatus.Text.StartsWith("Cancelled",StringComparison.Ordinal),"Cancellation discarded previous project.");
                panel.ChooseProjectOutput=()=>target;await Click(panel.SaveProject);
                Need(File.ReadAllBytes(target).SequenceEqual(projectWire)&&panel.ProjectStatus.Text.StartsWith("Unable",StringComparison.Ordinal),"Existing project overwritten.");
                panel.ChooseProjectInput=()=>expected;await Click(panel.OpenProject);
                foreach(int width in new[]{280,540})
                {
                    var size=new Size(width,580);panel.Measure(size);panel.Arrange(new Rect(size));panel.UpdateLayout();
                    var scroll=(ScrollViewer)panel.Content;scroll.ScrollToEnd();panel.UpdateLayout();
                    foreach(var control in new Control[]{panel.CombineProject,panel.OpenProject,panel.PreviewProject,panel.SaveProject})
                    {
                        var bounds=control.TransformToAncestor(panel).TransformBounds(new Rect(control.RenderSize));
                        Need(bounds.Width>0&&bounds.Height>0&&new Rect(size).Contains(bounds),"Clipped project control.");
                    }
                    var bitmap=new RenderTargetBitmap(width,580,96,96,PixelFormats.Pbgra32);bitmap.Render(panel);
                    byte[] pixels=new byte[width*580*4];bitmap.CopyPixels(pixels,width*4,0);Need(pixels.Distinct().Count()>16,"Blank UI capture.");
                    var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file=new FileStream(Path.Combine(output,$"mesh-project-{(light?"light":"dark")}-{width}.png"),FileMode.CreateNew,FileAccess.Write);png.Save(file);
                }
                await panel.DetachAsync();Need(!panel.HasProject&&!panel.SaveProject.IsEnabled&&!panel.CombineProject.IsEnabled,"Detach retained project.");
                Console.WriteLine($"PASS {(light?"light":"dark")} portable mesh project combine/save/reopen/preview, malformed/duplicate/cancel/no-overwrite, narrow/wide.");
            }
        }
        Need(Directory.GetDirectories(Path.GetTempPath(),"deviant-mesh-project-*").ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(tmpBefore),"Temporary project preview files leaked.");
        Need(budget.UsedBytes==0,"Project UI budget leaked: "+budget.UsedBytes);
    }
    private static void Need(bool c,string reason){if(!c)throw new InvalidOperationException(reason);}
}
