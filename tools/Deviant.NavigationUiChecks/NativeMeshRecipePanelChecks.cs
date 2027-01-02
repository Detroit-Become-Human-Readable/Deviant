using System.IO;
using System.Numerics;
using System.Security.Cryptography;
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

internal static class NativeMeshRecipePanelChecks
{
    internal static void Run(string indexPath,string authoredPath,string output,string? blenderExe=null,string? expectedPath=null,bool placementUnsupported=false)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        var dispatcher=Dispatcher.CurrentDispatcher;var previous=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var pump=new DispatcherFrame();var work=ExerciseAsync(app,indexPath,authoredPath,output,blenderExe,expectedPath,placementUnsupported);
            _=work.ContinueWith(_=>dispatcher.BeginInvoke(new Action(()=>pump.Continue=false)),TaskScheduler.Default);
            Dispatcher.PushFrame(pump);work.GetAwaiter().GetResult();
            Need(app.Windows.Count==0,"Unexpected visible UI.");
        }
        finally{SynchronizationContext.SetSynchronizationContext(previous);ThemePalette.Dispose();}
    }
    private static async Task ExerciseAsync(Application app,string indexPath,string authoredPath,string output,string? blenderExe,string? expectedPath,bool placementUnsupported)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));var token=deadline.Token;
        var budget=new AssetMemoryBudget(768L<<20);
        var source=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Expected exact local archive.");
        var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        Directory.CreateDirectory(output);
        var expected=await File.ReadAllBytesAsync(expectedPath??Path.Combine(Path.GetDirectoryName(authoredPath)!,"menu-"+Path.GetFileNameWithoutExtension(authoredPath)["original-".Length..]+".dmsh"),token);
        int expectedVertices,expectedIndices;
        NativeRigidMeshReceipt receipt;
        NativeRigidPlacementEvidence? expectedPlacement=null;
        using(var originalRecipe=NativeRigidMeshRecipe.Read(expected,budget,token))
        using(var imported=Deviant.Export.Models.AuthoredStaticMeshImporter.ReadGlb(originalRecipe.AuthoredGlb,budget.Reserve,token))
        {
            receipt=originalRecipe.Receipt;
            if(placementUnsupported)
            {
                try
                {
                    await originalRecipe.WithPlacementAsync(source,new(.4f,.3f,.2f),budget,token);
                    throw new InvalidOperationException("Unqualified source placement was accepted.");
                }
                catch(InvalidDataException error) when(error.Message.Contains("not qualified",StringComparison.Ordinal)){}
            }
            else
            {
                byte[] placedWire=await originalRecipe.WithPlacementAsync(source,new(.4f,.3f,.2f),budget,token);
                using var placed=NativeRigidMeshRecipe.Read(placedWire,budget,token);
                expectedPlacement=NativeRigidPlacementProjection.InspectCandidate(await placed.ReplayArchiveAsync(source,budget,token),token);
                if(expectedPath==null)
                    Need(expectedPlacement.CatalogWorld.Translation==new Vector3(.4f,.3f,.2f)&&
                        expectedPlacement.Node.MemberPath!.EndsWith("/2002/15005",StringComparison.Ordinal)&&
                        expectedPlacement.Entity.MemberPath!.EndsWith("/2009/10151",StringComparison.Ordinal),
                        "Pinned menu fixture placement changed.");
            }
            expectedVertices=imported.Geometry.Primitives.Single().Positions.Count;
            expectedIndices=imported.Geometry.Primitives.Single().Indices.Count;
        }
        string invalid=Path.Combine(output,"invalid.glb");
        using(var file=new FileStream(invalid,FileMode.CreateNew,FileAccess.Write,FileShare.None))file.Write(new byte[32]);
        await using(var refs=new CatalogReferenceProvider(source,budget))
        await using(var catalogs=new TextureCatalogSession(source,rev,referenceProvider:refs))
        using(var paused=catalogs.PauseBackgroundDiscovery())
        await using(var textures=new NativeTextureSession(catalogs))
        using(var lease=await NativeContainerLease.OpenMetadataAsync(source,new(source.IndexContentId,receipt.ContainerOrdinal),budget,token))
        {
            var selected=lease.Directory.Objects.Single(x=>x.NativeType==2130&&x.NativeId==receipt.NativeMeshId);
            var loader=new NativeModelSession(textures,budget);
            using var snapshot=await loader.LoadSnapshotAsync(lease,new(source.IndexContentId,receipt.CatalogOrdinal),
                [new NativeModelSelection(selected.Identity,0)],token:token);
            foreach(bool light in new[]{false,true})
            {
                ThemePalette.Dispose();ThemePalette.Initialize(app,light);
                var panel=new NativeMeshRecipePanel();
                Need(panel.Attach(source,snapshot)&&panel.Choose.IsEnabled&&!panel.Save.IsEnabled,"Native selection did not attach.");
                async Task Click(Button button)
                {
                    Need(button.IsEnabled,"Disabled "+button.Content);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await panel.Running.WaitAsync(token);
                }
                panel.ChooseInput=()=>null;await Click(panel.Choose);Need(!panel.HasRecipe,"Picker cancel prepared a recipe.");
                panel.ChooseInput=()=>authoredPath;await Click(panel.Choose);
                if(blenderExe!=null)
                {
                    panel.ChooseBlender=()=>blenderExe;
                    var fbxPath=Path.ChangeExtension(authoredPath,".fbx");
                    panel.ChooseInput=()=>fbxPath;await Click(panel.Choose);
                    Need(panel.HasRecipe&&panel.Save.IsEnabled&&panel.Status.Text.StartsWith("Validated",StringComparison.Ordinal),"Direct FBX import failed: "+panel.Status.Text);
                    Console.WriteLine("PASS direct FBX import through selected local Blender.");
                }
                Need(panel.HasRecipe&&panel.Save.IsEnabled&&panel.Status.Text.StartsWith("Validated",StringComparison.Ordinal),"Actual source/import failed: "+panel.Status.Text);
                bool shown=false;
                panel.PresentPreview=(preview,ct)=>
                {
                    ct.ThrowIfCancellationRequested();shown=true;
                    var actual=preview.Meshes.Values.Single().Geometry.Primitives.Single();
                    var original=snapshot.Meshes.Values.Single().Geometry.Primitives.Single();
                    Need(actual.Positions.Count==expectedVertices&&actual.Indices.Count==expectedIndices&&
                        !actual.Positions.SequenceEqual(original.Positions)&&preview.Materials.Values.Single().PreparationComplete&&
                        preview.IncompletePreviewReason?.Contains("Detached authored",StringComparison.Ordinal)==true&&
                        preview.Occurrences.Single().PlacementOrigin==RenderPlacementOrigin.ModelLocal,
                        "Preview didn't retain exact detached native geometry/material.");
                    return Task.CompletedTask;
                };
                await Click(panel.Preview);
                Need(shown&&panel.HasRecipe&&panel.Status.Text.StartsWith("Validated",StringComparison.Ordinal),"Actual prepared preview failed: "+panel.Status.Text);
                if(placementUnsupported)
                {
                    panel.OffsetX.Text=".4";panel.OffsetY.Text=".3";panel.OffsetZ.Text=".2";
                    await Click(panel.ApplyPlacement);
                    Need(panel.Status.Text.Contains("not qualified",StringComparison.Ordinal)&&
                        panel.Status.Text.Contains("Previous recipe remains ready",StringComparison.Ordinal)&&panel.HasRecipe&&panel.Save.IsEnabled,
                        "Unsupported placement lost geometry draft: "+panel.Status.Text);
                foreach(int width in new[]{280,540})
                {
                    var size=new Size(width,580);panel.Measure(size);panel.Arrange(new Rect(size));panel.UpdateLayout();
                    foreach(var control in new Control[]{panel.Choose,panel.ApplyPlacement,panel.ResetPlacement,panel.OffsetX,panel.OffsetY,panel.OffsetZ,panel.Preview,panel.Save,panel.Cancel})
                    {
                        var bounds=control.TransformToAncestor(panel).TransformBounds(new Rect(control.RenderSize));
                        Need(bounds.Width>0&&bounds.Height>0&&new Rect(size).Contains(bounds),"Clipped mesh recipe control.");
                    }
                    var raster=new RenderTargetBitmap(width,580,96,96,PixelFormats.Pbgra32);raster.Render(panel);
                    byte[] pixels=new byte[width*580*4];raster.CopyPixels(pixels,width*4,0);Need(pixels.Distinct().Count()>16,"Blank UI capture.");
                    var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(raster));
                    using var file=new FileStream(Path.Combine(output,$"mesh-recipe-{(light?"light":"dark")}-{width}.png"),FileMode.CreateNew,FileAccess.Write);png.Save(file);
                }
                    string retained=Path.Combine(output,light?"light-mesh-only.dmsh":"dark-mesh-only.dmsh");
                    panel.ChooseOutput=()=>retained;await Click(panel.Save);
                    Need(File.ReadAllBytes(retained).SequenceEqual(expected),"Rejected placement changed the mesh recipe.");
                    await Click(panel.ResetPlacement);
                    Need(panel.Status.Text.Contains("offset cleared",StringComparison.Ordinal),"Mesh-only reset failed.");
                    panel.ChooseInput=()=>retained;await Click(panel.Choose);
                    Need(panel.Status.Text.Contains("Recipe reopened",StringComparison.Ordinal)&&panel.OffsetX.Text=="0"&&panel.OffsetY.Text=="0"&&panel.OffsetZ.Text=="0","Mesh-only recipe did not reopen.");
                    shown=false;await Click(panel.Preview);Need(shown,"Mesh-only preview disappeared after rejected placement.");
                    Console.WriteLine("PASS unqualified source refused placement; import, preview, save and reopen remain usable.");
                }
                else
                {
                panel.OffsetX.Text=".4";panel.OffsetY.Text=".3";panel.OffsetZ.Text=".2";
                await Click(panel.ApplyPlacement);
                Need(panel.Status.Text.StartsWith("Validated",StringComparison.Ordinal)&&panel.Details.Text.Contains("Local offset: 0.4, 0.3, 0.2",StringComparison.Ordinal),
                    "Placed recipe failed: "+panel.Status.Text);
                shown=false;
                panel.PresentPreview=(preview,ct)=>
                {
                    ct.ThrowIfCancellationRequested();shown=true;var occurrence=preview.Occurrences.Single();
                    Need(occurrence.World==expectedPlacement!.CatalogWorld&&
                        occurrence.Node==expectedPlacement!.Node&&
                        occurrence.Entity==expectedPlacement!.Entity&&
                        preview.IncompletePreviewReason?.Contains("Detached catalog-local",StringComparison.Ordinal)==true&&
                        preview.Meshes.Values.Single().Geometry.Primitives.Single().Positions.Count==expectedVertices,
                        "Placed UI preview did not project exact native NODE.");
                    return Task.CompletedTask;
                };
                await Click(panel.Preview);Need(shown&&panel.Status.Text.StartsWith("Validated",StringComparison.Ordinal),"Actual placed preview failed: "+panel.Status.Text);
                string placedTarget=Path.Combine(output,light?"light-placed.dmsh":"dark-placed.dmsh");
                panel.ChooseOutput=()=>placedTarget;await Click(panel.Save);
                byte[] placedBytes=File.ReadAllBytes(placedTarget);
                using(var placed=NativeRigidMeshRecipe.Read(placedBytes,budget,token))
                {
                    Need(placed.Receipt.Version==3&&placed.Receipt.Placement?.Delta==new Vector3(.4f,.3f,.2f),"Placed UI save differs.");
                    var replay=await placed.ReplayArchiveAsync(source,budget,token);
                    Need(NativeRigidPlacementProjection.InspectCandidate(replay,token).CatalogWorld==expectedPlacement!.CatalogWorld,"Placed UI recipe did not replay.");
                }
                foreach(int width in new[]{280,540})
                {
                    var size=new Size(width,580);panel.Measure(size);panel.Arrange(new Rect(size));panel.UpdateLayout();
                    foreach(var control in new Control[]{panel.Choose,panel.ApplyPlacement,panel.ResetPlacement,panel.OffsetX,panel.OffsetY,panel.OffsetZ,panel.Preview,panel.Save,panel.Cancel})
                    {
                        var bounds=control.TransformToAncestor(panel).TransformBounds(new Rect(control.RenderSize));
                        Need(bounds.Width>0&&bounds.Height>0&&new Rect(size).Contains(bounds),"Clipped mesh recipe control.");
                    }
                    var raster=new RenderTargetBitmap(width,580,96,96,PixelFormats.Pbgra32);raster.Render(panel);
                    byte[] pixels=new byte[width*580*4];raster.CopyPixels(pixels,width*4,0);Need(pixels.Distinct().Count()>16,"Blank UI capture.");
                    var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(raster));
                    using var file=new FileStream(Path.Combine(output,$"mesh-recipe-{(light?"light":"dark")}-{width}.png"),FileMode.CreateNew,FileAccess.Write);png.Save(file);
                }
                panel.OffsetX.Text="NaN";await Click(panel.ApplyPlacement);
                Need(panel.Status.Text.Contains("previous recipe is unchanged",StringComparison.Ordinal)&&panel.Save.IsEnabled,
                    "Invalid position discarded validated draft.");
                string retainedTarget=Path.Combine(output,light?"light-retained.dmsh":"dark-retained.dmsh");
                panel.ChooseOutput=()=>retainedTarget;await Click(panel.Save);
                Need(File.ReadAllBytes(retainedTarget).SequenceEqual(placedBytes),"Invalid position altered previous recipe.");
                await Click(panel.ResetPlacement);
                Need(panel.Status.Text.Contains("offset cleared",StringComparison.Ordinal),"Reset placement failed: "+panel.Status.Text);
                Console.WriteLine("PASS applied actual native local offset, previewed, saved, invalid input retained previous and zero reset.");
                panel.ChooseInput=()=>placedTarget;await Click(panel.Choose);
                Need(panel.Status.Text.Contains("Recipe reopened",StringComparison.Ordinal)&&panel.OffsetX.Text=="0.4"&&
                    panel.OffsetY.Text=="0.3"&&panel.OffsetZ.Text=="0.2","Placed recipe did not reopen in UI.");
                shown=false;await Click(panel.Preview);Need(shown,"Reopened placed recipe preview did not load.");
                string corrupt=Path.Combine(output,light?"light-corrupt.dmsh":"dark-corrupt.dmsh");
                var damaged=placedBytes.ToArray();damaged[^1]^=1;
                using(var f=new FileStream(corrupt,FileMode.CreateNew,FileAccess.Write,FileShare.None))f.Write(damaged);
                panel.ChooseInput=()=>corrupt;await Click(panel.Choose);
                Need(panel.Status.Text.StartsWith("Unable",StringComparison.Ordinal)&&panel.Save.IsEnabled&&panel.OffsetX.Text=="0.4",
                    "Corrupt reopened recipe discarded previous draft.");
                var reopenedTarget=Path.Combine(output,light?"light-reopened.dmsh":"dark-reopened.dmsh");
                panel.ChooseOutput=()=>reopenedTarget;await Click(panel.Save);
                Need(File.ReadAllBytes(reopenedTarget).SequenceEqual(placedBytes),"Reopened recipe lost exact wire bytes.");
                await Click(panel.ResetPlacement);
                Need(panel.Status.Text.Contains("offset cleared",StringComparison.Ordinal),"Reopened offset did not reset.");
                Console.WriteLine("PASS existing recipe reopen, exact preservation, corrupt input rejection and reset.");
                }
                var originalBuild=panel.Build;
                panel.Build=async(_,_,_,_,_,ct)=>
                {await Task.Delay(Timeout.InfiniteTimeSpan,ct);throw new InvalidOperationException("Cancellation never delivered.");};
                panel.ChooseInput=()=>authoredPath;
                panel.Choose.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Need(panel.Cancel.IsEnabled&&!panel.Save.IsEnabled,"Busy UI allowed concurrent save.");
                panel.Cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await panel.Running.WaitAsync(token);
                Need(panel.HasRecipe&&panel.Save.IsEnabled&&panel.Status.Text.StartsWith("Cancelled",StringComparison.Ordinal),
                    "Cancellation lost the previous validated draft.");
                panel.Build=originalBuild;                panel.ChooseInput=()=>invalid;await Click(panel.Choose);
                Need(panel.HasRecipe&&panel.Save.IsEnabled&&panel.Status.Text.StartsWith("Unable",StringComparison.Ordinal),"Invalid import removed previous draft.");
                string target=Path.Combine(output,light?"light.dmsh":"dark.dmsh");
                panel.ChooseOutput=()=>target;await Click(panel.Save);
                Need(File.ReadAllBytes(target).SequenceEqual(expected),"Actual saved recipe differs.");
                panel.ChooseOutput=()=>target;await Click(panel.Save);
                Need(File.ReadAllBytes(target).SequenceEqual(expected)&&panel.Status.Text.StartsWith("Unable",StringComparison.Ordinal),"Existing recipe overwritten or invalid status.");
                panel.ChooseOutput=()=>Path.Combine(source.SourceRoot,"deviant-fixture-not-installed-"+Guid.NewGuid().ToString("N")+".dmsh");
                await Click(panel.Save);Need(panel.Status.Text.Contains("outside the installed game",StringComparison.Ordinal),"Retail destination guard missed.");
                await panel.DetachAsync();Need(!panel.HasRecipe&&!panel.Choose.IsEnabled&&!panel.Save.IsEnabled,"Detach retained draft or actions.");
            }
            await using(var modelView=new AssetModelView())
            {
                modelView.SnapshotLoadAsyncOverride=(_,_)=>Task.CompletedTask;
                await modelView.LoadAsync(snapshot,token);
                modelView.EnableMaterialProject(textures);
                var tab=(TabItem)modelView.FindName("MeshRecipeTab")!;
                Need(tab.Visibility==Visibility.Visible&&tab.Content is NativeMeshRecipePanel integrated&&integrated.Choose.IsEnabled,
                    "Normal model browser did not expose the qualified mesh tab.");
                await modelView.UnloadAsync();
                Need(tab.Visibility==Visibility.Collapsed,"Model unload did not hide mesh authoring.");
                Console.WriteLine("PASS Mesh tab integration through normal model view and unload.");
            }
            Console.WriteLine("PASS actual Mesh panel: source-derived exact recipe and detached native preview, dark/light 280/540px, picker/action cancellation preserves draft, invalid import preserves draft, existing/output retail refusal, detach.");
        }
        Need(budget.UsedBytes==0,"Mesh panel budget leaked: "+budget.UsedBytes);
    }
    private static void Need(bool value,string why){if(!value)throw new InvalidOperationException(why);}
}
