using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;

internal static class MixedSceneObjectChecks
{
    private static void Need(bool ok,string message)
    {if(!ok)throw new InvalidDataException(message);}

    // Opt in by setting DEVIANT_TEST_MIXED_SCENE_INDEX for --mixed-preview-ui.
    // Only the independent tile loads are detached. The shared WPF model, colors,
    // sources, clocks, scene graph and transforms all use the real presentation path.
    internal static async Task RunAsync(string input)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var ct=timeout.Token;
        var watch=Stopwatch.StartNew();
        long reads=2*10465049+(128L<<20);
        var path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);
        using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        Need(RandomAccess.GetLength(idx)==10465049&&RandomAccess.GetLength(dep)==26030856,"metadata sizes");
        using var limit=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,bytes)=>
        {
            ct.ThrowIfCancellationRequested();
            if(bytes<=0||Interlocked.Add(ref reads,bytes)>(1536L<<20))throw new InvalidOperationException("test read limit");
        });
        var memory=new AssetMemoryBudget(768L<<20);
        try
        {
            var source=await Task.Run(()=>new ArchiveReader().OpenAsync(path,cancellationToken:ct),ct);
            Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"&&source.ReliableVolumeStamps,"wrong archive");
            using var index=await Task.Run(()=>MovieCinematicBulkIndex.ReadAsync(source,memory,token:ct),ct);
            using var registry=await Task.Run(()=>CinematicRegistryRoleIndex.ReadAsync(source,index,memory,ct),ct);
            using var compatibility=await Task.Run(()=>CinematicRigCompatibilityIndex.ReadAsync(source,index,registry,memory,ct),ct);
            Need(index.CompleteCandidateScope&&!registry.AuthoredPathsPartial,"incomplete registry metadata");
            Console.WriteLine($"BASE charged={reads} retained={memory.UsedBytes}");
            foreach(bool mall in new[]{true,false})
            {
                var entry=index.Cutscenes.Single(e=>e.Script.Ordinal==(mall?114000:240469)&&e.ListStart==(mall?341:435));
                long before=memory.UsedBytes;
                await using(var refs=new CatalogReferenceProvider(source,memory))
                await using(var catalog=new TextureCatalogSession(source,entry.Revision,referenceProvider:refs))
                using(var pause=catalog.PauseBackgroundDiscovery())
                await using(var texture=new NativeTextureSession(catalog))
                using(var group=await Task.Run(()=>CinematicMixedPreviewGroupSession.OpenAsync(source,index,registry,compatibility,
                    entry,refs,new NativeModelSession(texture,memory),memory,ct),ct))
                {
                    Need(group.Plan.AbsoluteCandidate&&group.HasSceneObjectCandidates,"no absolute scene objects");
                    var theme=Application.Current;
                    ThemePalette.Dispose();ThemePalette.Initialize(theme,!mall);
                    Console.WriteLine($"GROUP {entry.Script.Ordinal} charged={reads} retained={memory.UsedBytes}");
                    await VerifyAsync(group,mall,memory,ct);
                }
                Need(memory.UsedBytes==before,"group leaked memory");
            }
            Need(Application.Current.Windows.Cast<Window>().All(w=>!w.IsVisible),"foreground window opened");
        }
        finally
        {
            Console.WriteLine($"BUDGET reads={reads} peak={memory.PeakBytes} end={memory.UsedBytes} seconds={watch.Elapsed.TotalSeconds:F2}");
            Need(memory.UsedBytes==0,"unsettled scene leases");
        }
    }

    private static async Task VerifyAsync(CinematicMixedPreviewGroupSession group,bool mall,AssetMemoryBudget memory,CancellationToken ct)
    {
        var plan=group.Plan;
        var openCount=0;
        CinematicMixedSceneObjects? loaded=null;
        using var service=new AssetViewportService();
        service.SetGpuMaximum(256L<<20);
        var lateSource=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var window=new MixedCutscenePreviewWindow(plan,group.ActorModel,group.ItemGeometries,group.SampleAt,
            group.EnsureCurrent,service,ct,_=>Task.CompletedTask,(_,_)=>Task.FromResult(true),group.SecondActorModel);
        window.EnableStoredView(group.GetStoredLayoutAsync);
        window.EnableSceneObjects(async token=>
        {
            openCount++;
            if(openCount==2)
            {
                if(!mall)Console.WriteLine($"Actual pre-pressure peak={memory.PeakBytes}");
                using var full=memory.Reserve(mall?memory.MaximumBytes+1:memory.MaximumBytes-memory.UsedBytes,"fixture budget control");
                return await group.OpenSceneObjectsAsync(token);
            }
            if(openCount==3)throw new ArchiveException("SourceChanged","fixture source drift");
            loaded=await group.OpenSceneObjectsAsync(token);
            if(openCount==5)
            {
                // Complete a real load after the user switched the scene layer back off.
                lateSource.SetResult();
                try{await resume.Task.WaitAsync(ct);}
                catch{loaded.Dispose();throw;}
            }
            return loaded;
        });
        await window.InitializeAsync();
        Need(!window.IsVisible&&window.SceneObjectsView.Visibility==Visibility.Collapsed&&openCount==0,"premature scene lookup");
        async Task Change(CheckBox toggle,bool enabled)
        {
            toggle.IsChecked=enabled;
            while(window.PublicationBlank&&window.LastFailure==null)await Task.Delay(5,ct);
            Need(window.LastFailure==null&&!window.PublicationBlank,"toggle failed: "+window.LastFailure);
        }
        await Change(window.StoredView,true);
        Need(openCount==0&&window.PublishedStoredLayout?.UsesAbsoluteOwners==true&&window.SceneObjectsView.IsEnabled,"shared default");
        await window.SeekAsync(1);
        var initial=window.PublishedStoredLayout!;
        var content=(FrameworkElement)window.Content;
        var size=new Size(1100,710);
        void Refresh(){content.Measure(size);content.Arrange(new Rect(size));content.UpdateLayout();}
        Refresh();
        var canvas=Tree(content).OfType<CinematicRigCanvas>().Single();
        var view=canvas.Children.OfType<Viewport3D>().Single();
        Model3DGroup Models()=>(Model3DGroup)((ModelVisual3D)view.Children[1]).Content;
        int baseCount=Models().Children.Count;
        long baseBytes=memory.UsedBytes;
        var baseline=memory.CategoryUsage;
        long baseGpu=service.GpuBytes;
        Need(baseGpu>0,"shared view did not use the real viewport service");
        await Change(window.SceneObjectsView,true);
        Need(window.SceneObjectsView.IsChecked==true&&loaded is {Actions.Count:2}&&loaded.RoleCount==(mall?1:2),
            "missing full scene: "+window.SceneDiagnostic+" "+string.Join(" | ",loaded?.Omitted??[]));
        Need(mall?loaded!.Omitted.Count==0:loaded!.Omitted.Count==1&&loaded.Omitted[0].Contains("2 child tracks",StringComparison.Ordinal),"chair coverage");
        var actions=loaded.Actions.OrderBy(a=>a.Row.ActionStart).ToArray();
        foreach(var action in actions)SceneReferenceChecks.Verify(action.SceneReference,action.Geometry,initial.ActorFromInPlace,action.Row.ActionStart);
        long sceneGpu=65536+actions.SelectMany(a=>a.Geometry.Primitives)
            .Sum(p=>p.Positions.Count*64L+p.Indices.Count*4L);
        Need(service.GpuBytes==baseGpu+sceneGpu,"missing or duplicated scene GPU reservation");
        Need(actions.Select(a=>a.Row.ActionStart).SequenceEqual(mall?[2586,2955]:new[]{8124,8490}),"wrong actions");
        Need(actions.All(a=>a.MaximumMatrixError<=.00001f&&a.Occurrence.RegistryBinding?.Root!=null),"unproved placement");
        Need(mall?actions.All(a=>a.Anchor==SceneObjectAnchor.FixedClipRoot&&a.Occurrence.ChildGuid==0x315ED3E7493E0969):
            actions[0].Anchor==SceneObjectAnchor.LocalAddress&&actions[1].Anchor==SceneObjectAnchor.RegistryAddress&&
            actions[0].Occurrence.ChildGuid==0xDC10DBA5545E80D6&&actions[1].Occurrence.ChildGuid==0x5D27188A03156F8D,"address mode");
        Need(window.PublishedStoredLayout!.ActorFromInPlace==initial.ActorFromInPlace&&
            window.PublishedStoredLayout.ItemOwners.SequenceEqual(initial.ItemOwners),"base actor or item changed");
        var check=typeof(EnvironmentRolePreview).GetMethod("CheckPlacement",BindingFlags.Static|BindingFlags.NonPublic)!;
        var scene=actions[0].Occurrence.StoredWorld;
        foreach(var mismatch in new[]{scene*scene,Matrix4x4.CreateRotationX(.01f)*scene,
            scene with{M34=1},scene with{M11=float.NaN},Matrix4x4.CreateScale(2)*scene})
        {
            try{check.Invoke(null,[Matrix4x4.Identity,mismatch,scene]);throw new Exception("invalid matrix accepted");}
            catch(TargetInvocationException error)when(error.InnerException is InvalidDataException){}
        }
        int GreenPixels()
        {
            Refresh();
            var image=new RenderTargetBitmap(480,280,96*480/canvas.ActualWidth,96*280/canvas.ActualHeight,PixelFormats.Pbgra32);
            image.Render(canvas);
            var buffer=new byte[480*280*4];image.CopyPixels(buffer,480*4,0);
            int count=0;
            for(int i=0;i<buffer.Length;i+=4)
                if(buffer[i+1]>buffer[i]+10&&buffer[i+1]>buffer[i+2]+20&&buffer[i+3]!=0)count++;
            return count;
        }
        int pixels=GreenPixels();
        Console.WriteLine($"DETACHED green={pixels} light={!mall}");
        Need(pixels>15,"scene object rendered edge-on");
        var times=actions.SelectMany(a=>new[]{a.Clock.TimelineStart,a.Clock.TimelineEnd}).Append(plan.Start).Append(plan.End).Distinct().Order().ToArray();
        var seeks=times.SelectMany(t=>new[]{Math.BitDecrement(t),t,Math.BitIncrement(t)})
            .Concat(times.Zip(times.Skip(1),(a,b)=>(a+b)*.5)).Where(plan.Contains).Distinct().Order().ToArray();
        var history=new Dictionary<double,Matrix3D[]>();
        using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new Exception("unexpected archive read during seek")))
        {
            Need(window.RestPose.IsEnabled&&window.RestPose.IsChecked==false,"scene pose default");
            var when=mall?31.9:2.9;
            await window.SeekAsync(when);
            var animated=Models().Children.Select(m=>m.Transform.Value).ToArray();
            await Change(window.RestPose,true);
            var rest=Models().Children.Select(m=>m.Transform.Value).ToArray();
            Need(window.PublishedTimelineSeconds==when&&animated.Take(baseCount).SequenceEqual(rest.Take(baseCount))&&
                !animated.Skip(baseCount).SequenceEqual(rest.Skip(baseCount))&&
                window.PublishedSceneObjects.All(p=>ReferenceEquals(p.Matrices,p.Action.SceneReference!.RestTransforms)),
                "rest comparison moved actors, source time or omitted the static pose");
            if(mall)
            {
                await window.SeekAsync(32.5);
                Need(window.PublishedSceneObjects.Count==0&&Models().Children.Count==baseCount,"rest comparison filled gap");
                await window.SeekAsync(when);
            }
            await Change(window.RestPose,false);
            Need(animated.SequenceEqual(Models().Children.Select(m=>m.Transform.Value)),"animated pose did not restore");
            foreach(var t in seeks.Concat(seeks.Reverse()))
            {
                await window.SeekAsync(t);
                int[] expected=mall?(t<.1?[]:t<31.999998046875?[2586]:t<33.33333203125?[]:[2955]):
                    t<5.8?[8124,8490]:t<9.966666015625?[8124]:[];
                var poses=window.PublishedSceneObjects;
                Need(window.PublishedTimelineSeconds==t&&window.PublishedStoredLayout?.TimelineSeconds==t&&
                    poses.Select(p=>p.Action.Row.ActionStart).SequenceEqual(expected),"wrong half-open interval");
                var model=Models();
                Need(model.IsFrozen&&model.Children.Count==baseCount+poses.Sum(p=>p.Matrices.Count),"partial scene");
                int i=baseCount;
                foreach(var pose in poses)
                {
                    var (start,trim)=pose.Action.Row.ActionStart switch{2586=>(.1,43),2955=>(33.33333203125,1000),8124=>(0d,0),_=>(0d,125)};
                    Need(Math.Abs(pose.SourceSeconds-(t-start+trim/30d))<.00001,"wrong action trim");
                    foreach(var part in pose.Action.Geometry.Primitives)
                    {
                        var matrix=pose.Matrices[part.Key];
                        var transform=model.Children[i++].Transform;
                        var v=part.Positions[0];
                        var p=transform.Transform(new Point3D(v.X,v.Y,v.Z));
                        Need(Vector3.DistanceSquared(new((float)p.X,(float)p.Y,(float)p.Z),Vector3.Transform(v,matrix))<1e-8f,
                            "wrong WPF primitive or doubled transform");
                    }
                }
                var matrices=model.Children.Select(m=>m.Transform.Value).ToArray();
                if(history.TryGetValue(t,out var previous))Need(previous.SequenceEqual(matrices),"reverse changed placement");
                else history[t]=matrices;
            }
            await window.SeekAsync(plan.End);
            Need(window.PublicationBlank&&window.PublishedSceneObjects.Count==0,"end leaked scene");
            await window.SeekAsync(1);
        }
        var camera=(OrthographicCamera)view.Camera;
        Need(Math.Abs(camera.LookDirection.X)>.01,"default edge-on view");
        typeof(CinematicRigCanvas).GetMethod("Orbit",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(canvas,[.15,.05]);
        typeof(CinematicRigCanvas).GetMethod("Zoom",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(canvas,[1.25]);
        var orientation=camera.LookDirection;orientation.Normalize();
        await Change(window.SceneObjectsView,false);
        var after=camera.LookDirection;after.Normalize();
        Need((orientation-after).Length<.00001&&
            (double)typeof(CinematicRigCanvas).GetField("zoom",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(canvas)! == 1.25,
            "manual orbit or zoom lost");
        Need(GreenPixels()==0,"switch-off left visible geometry");
        // Catalog tables are retained by the workspace source lease until group disposal.
        // Every other reservation must match the pre-toggle categories and byte counts.
        var restored=memory.CategoryUsage;
        long retainedTables=restored.GetValueOrDefault("archive metadata projection")-baseline.GetValueOrDefault("archive metadata projection");
        Need(retainedTables is >=0 and <=4194304,"unexpected archive table growth");
        foreach(var key in baseline.Keys.Union(restored.Keys).Where(k=>k!="archive metadata projection"))
            Need(baseline.GetValueOrDefault(key)==restored.GetValueOrDefault(key),"leaked scene category "+key);
        Need(window.PublishedStoredLayout?.ActorFromInPlace==initial.ActorFromInPlace&&Models().Children.Count==baseCount&&
            memory.UsedBytes==baseBytes+retainedTables,"toggle off did not restore baseline");
        Need(service.GpuBytes==baseGpu,"scene toggle leaked GPU bytes");
        foreach(var why in new[]{"memory","changed","graphics memory"})
        {
            // The retained base mesh and the next frame fit, but no additional scene meshes.
            if(why=="graphics memory")service.SetGpuMaximum(baseGpu*2);
            await Change(window.SceneObjectsView,true);
            service.SetGpuMaximum(256L<<20);
            Need(window.SceneObjectsView.IsChecked==false&&window.StoredView.IsChecked==true&&
                window.PublishedStoredLayout?.ActorFromInPlace==initial.ActorFromInPlace&&window.PublishedSceneObjects.Count==0&&
                window.SceneDiagnostic?.Contains(why,StringComparison.OrdinalIgnoreCase)==true&&memory.UsedBytes==baseBytes+retainedTables&&
                service.GpuBytes==baseGpu,
                "optional "+why+" failure changed playback: "+window.SceneDiagnostic);
        }
        window.SceneObjectsView.IsChecked=true;
        await lateSource.Task.WaitAsync(ct);
        window.SceneObjectsView.IsChecked=false;
        resume.SetResult();
        while(window.PublicationBlank&&window.LastFailure==null)await Task.Delay(5,ct);
        Need(window.LastFailure==null&&window.PublishedSceneObjects.Count==0&&Models().Children.Count==baseCount&&
            window.PublishedTimelineSeconds==1&&memory.UsedBytes==baseBytes+retainedTables&&service.GpuBytes==baseGpu,
            "superseded scene load published or leaked");
        try{loaded.EnsureCurrent();throw new Exception("retired source still open");}
        catch(ObjectDisposedException){}
        await Change(window.StoredView,false);
        Need(window.PublishedStoredLayout==null&&window.SceneObjectsView.Visibility==Visibility.Collapsed&&window.PublishedTimelineSeconds==1,
            "separate view regression");
        Need(service.GpuBytes==0,"leaked shared geometry");
        await Change(window.StoredView,true);
        await Change(window.SceneObjectsView,true);
        Need(service.GpuBytes==baseGpu+sceneGpu&&window.PublishedSceneObjects.Count==(mall?1:2),"scene reopen");
        await window.DisposeAsync();
        Need(service.GpuBytes==0,"active scene close leaked GPU bytes");
        Console.WriteLine($"PASS viewport service base={baseGpu} additional={sceneGpu} pressure, supersession, reopen and close GPU={service.GpuBytes}");
        Console.WriteLine($"PASS {plan.Entry.Script.Ordinal} anchors={string.Join('/',actions.Select(a=>a.Anchor))} "+
            $"max={actions.Max(a=>a.MaximumMatrixError):R} seeks={seeks.Length*2} greenPixels={pixels} base={baseBytes} tables={retainedTables} memory/drift/restore");
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject node)
    {
        yield return node;
        foreach(var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach(var value in Tree(child))yield return value;
    }
}
