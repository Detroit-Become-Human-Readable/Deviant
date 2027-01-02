using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Media3D=System.Windows.Media.Media3D;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using D3D=SharpDX.Direct3D11;
using DXGI=SharpDX.DXGI;
using Model=HelixToolkit.Wpf.SharpDX.InstancingMeshGeometryModel3D;

internal static class PairMaterialsUiChecks
{
    private static void Need(bool ok,string why){if(!ok)throw new InvalidDataException(why);}
    private static string RootHash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static void Run(string input)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        ThemePalette.Initialize(app,false);
        var dispatcher=Dispatcher.CurrentDispatcher;var pump=new DispatcherFrame();
        var previous=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var run=CheckAsync(input);
            _=run.ContinueWith(_=>dispatcher.BeginInvoke(new Action(()=>pump.Continue=false)),TaskScheduler.Default);
            Dispatcher.PushFrame(pump);run.GetAwaiter().GetResult();
            Need(app.Windows.Cast<Window>().All(w=>!w.IsVisible),"Visible fixture window");
        }
        finally{SynchronizationContext.SetSynchronizationContext(previous);ThemePalette.Dispose();}
    }

    private static async Task CheckAsync(string input)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(300));var token=deadline.Token;
        var budget=new AssetMemoryBudget(768L<<20);
        string path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        Need(RandomAccess.GetLength(idx)==10465049&&RandomAccess.GetLength(dep)==26030856,"index sizes");
        var watch=Stopwatch.StartNew();
        long charged=2*10465049L+(128L<<20);
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0||Interlocked.Add(ref charged,n)>(1536L<<20))throw new InvalidOperationException("read cap");
        });
        try
        {
            var source=await Task.Run(()=>new ArchiveReader().OpenAsync(path,cancellationToken:token),token);
            Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"&&source.ReliableVolumeStamps,"revision");
            using var index=await Task.Run(()=>MovieCinematicBulkIndex.ReadAsync(source,budget,token:token),token);
            using var registry=await Task.Run(()=>CinematicRegistryRoleIndex.ReadAsync(source,index,budget,token),token);
            using var compatibility=await Task.Run(()=>CinematicRigCompatibilityIndex.ReadAsync(source,index,registry,budget,token),token);
            Need(index.CompleteCandidateScope&&!registry.AuthoredPathsPartial,"metadata scope");
            Console.WriteLine($"BASE {charged} bytes");
            foreach(var (ordinal,offset) in new[]{(304568,427),(292428,732),(114000,341),(240469,435)})
            {
                var entry=index.Cutscenes.Single(e=>e.Script.Ordinal==ordinal&&e.ListStart==offset);
                long before=budget.UsedBytes;
                ThemePalette.Dispose();ThemePalette.Initialize(Application.Current,ordinal is 292428 or 240469);
                using(var service=new AssetViewportService())
                await using(var refs=new CatalogReferenceProvider(source,budget))
                await using(var catalog=new TextureCatalogSession(source,entry.Revision,referenceProvider:refs))
                using(var pause=catalog.PauseBackgroundDiscovery())
                await using(var texture=new NativeTextureSession(catalog))
                {
                    service.SetGpuMaximum(256L<<20);
                    var models=new NativeModelSession(texture,budget);
                    if(ordinal is 304568 or 292428)
                    {
                        using var pair=await Task.Run(()=>CinematicActorSceneSession.OpenAsync(source,index,registry,compatibility,entry,refs,models,budget,token),token);
                        await using var w=new ActorScenePreviewWindow(pair,service,token,models);
                        await w.InitializeAsync();w.Shared.IsChecked=true;
                        await Verify(ordinal,w,w.Materials,w.RestPose,w.SeekAsync,()=>w.IsBlank,()=>w.LastFailure,()=>w.PublishedTime,
                            pair.Plan.End*.65,budget,service,()=>charged,token);
                    }
                    else
                    {
                        using var group=await Task.Run(()=>CinematicMixedPreviewGroupSession.OpenAsync(source,index,registry,compatibility,
                            entry,refs,models,budget,token),token);
                        await using var w=new MixedCutscenePreviewWindow(group.Plan,group.ActorModel,group.ItemGeometries,
                            group.SampleAt,group.EnsureCurrent,service,token,_=>Task.CompletedTask,(_,_)=>Task.FromResult(true),group.SecondActorModel);
                        w.EnableStoredView(group.GetStoredLayoutAsync);w.EnableSceneObjects(group.OpenSceneObjectsAsync);w.EnableSceneMaterials(group,models);
                        await w.InitializeAsync();
                        foreach(var mode in new[]{w.StoredView,w.SceneObjectsView})
                        {
                            mode.IsChecked=true;
                            while(w.PublicationBlank&&w.LastFailure==null)await Task.Delay(10,token);
                            Need(w.LastFailure==null&&mode.IsChecked==true,"mode unavailable "+w.LastFailure+" "+w.SceneDiagnostic);
                        }
                        await Verify(ordinal,w,w.Materials!,w.RestPose,w.SeekAsync,()=>w.PublicationBlank,()=>w.LastFailure,()=>w.PublishedTimelineSeconds,
                            ordinal==114000?31.9:2.9,budget,service,()=>charged,token);
                    }
                    service.DrainResourceCache();
                    Need(service.GpuBytes==0,"GPU reservation after close "+service.GpuBytes);
                }
                Need(budget.UsedBytes==before,"CPU leak "+(budget.UsedBytes-before));
            }
        }
        finally
        {
            Console.WriteLine($"BUDGET charged={charged} peak={budget.PeakBytes} end={budget.UsedBytes} elapsed={watch.Elapsed.TotalSeconds:F2}");
            Need(budget.UsedBytes==0,"CPU budget leak");
        }
    }

    private static async Task Verify(int ordinal,Window window,CinematicSurfaceView materials,CheckBox rest,
        Func<double,Task> seek,Func<bool> blank,Func<string?> error,Func<double?> time,double target,
        AssetMemoryBudget budget,AssetViewportService service,Func<long> bytes,CancellationToken token)
    {
        async Task Change(CheckBox toggle,bool enabled)
        {
            toggle.IsChecked=enabled;
            while(blank()&&error()==null)await Task.Delay(10,token);
            Need(error()==null,"pose failure "+error());
        }
        Media3D.Model3DGroup? Colored(bool expected)
        {
            const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
            object? Field(object owner,string name)=>owner.GetType().GetField(name,flags)!.GetValue(owner);
            bool pair=window is ActorScenePreviewWindow;
            var canvas=(CinematicRigCanvas)Field(window,pair?"shared":"storedCanvas")!;
            var content=((Media3D.ModelVisual3D)Field(canvas,"actors")!).Content as Media3D.Model3DGroup;
            Need((Field(window,pair?"frameCpu":"storedCpu")!=null)==expected&&
                (Field(window,pair?"frameGpu":"storedGpu")!=null)==expected&&
                (content!=null)==expected&&(canvas.Visibility==Visibility.Visible)==expected,"hidden colored mesh or reservation");
            return content;
        }
        string ColorPose()
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Visit(Media3D.Model3D node,Media3D.Matrix3D parent)
            {
                var world=node.Transform.Value*parent;
                if(node is Media3D.Model3DGroup group)
                {
                    foreach(var child in group.Children)Visit(child,world);
                    return;
                }
                var mesh=(Media3D.MeshGeometry3D)((Media3D.GeometryModel3D)node).Geometry;
                Span<double> xyz=stackalloc double[384];int used=0;
                foreach(var p in mesh.Positions)
                {
                    var v=world.Transform(p);
                    xyz[used++]=v.X;xyz[used++]=v.Y;xyz[used++]=v.Z;
                    if(used==xyz.Length){hash.AppendData(MemoryMarshal.AsBytes(xyz));used=0;}
                }
                hash.AppendData(MemoryMarshal.AsBytes(xyz[..used]));
            }
            Visit(Colored(true)!,Media3D.Matrix3D.Identity);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        Need(!window.IsVisible&&materials.Toggle.IsChecked!=true&&materials.View==null,"default");
        await seek(1);
        var originalBounds=Colored(true)!.Bounds;
        long gpu=service.GpuBytes;
        await Change(materials.Toggle,true);
        var view=materials.View??throw new Exception("Material refusal: "+materials.Status.Text);
        Console.WriteLine($"READY {ordinal} {materials.Status.Text} GPU={service.GpuBytes} CPU={budget.UsedBytes} reads={bytes()}");
        Need(materials.Toggle.IsChecked==true&&time()==1&&!window.IsVisible,"material publication");
        Colored(false);
        var render=view.Viewport;
        view.Width=720;view.Height=480;
        render.ShowViewCube=false;render.ShowCoordinateSystem=false;
        view.Measure(new Size(720,480));view.Arrange(new Rect(0,0,720,480));view.UpdateLayout();render.ApplyTemplate();
        var host=render.RenderHost??throw new Exception("no detached render host");
        var parts=render.Items.OfType<Model>().ToArray();
        var leases=parts.Select(p=>p.Material).ToArray();
        var transparent=parts.Where(m=>m.IsTransparent).ToArray();
        var expected=ordinal switch{304568=>(18,4),292428=>(25,5),114000=>(28,8),240469=>(24,10),_=>throw new Exception()};
        Need((parts.Length,transparent.Length)==expected&&materials.Status.ToolTip is string detail&&
            detail.Contains("omitted")&&detail.Contains("Scene object"),"transparency or missing-part reporting");
        var start=bytes();
        try
        {
            using var noReads=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new Exception("read while seeking"));
            host.IsRendering=true;host.StartD3D(720,480);
            ColorWitness Capture()
            {
                token.ThrowIfCancellationRequested();
                Need(!window.IsVisible&&!view.IsLoaded&&!view.IsVisible,"fixture must remain detached");
                for(int i=0;i<2;i++){host.InvalidateRender();host.UpdateAndRender();}
                if(view.LastRenderException!=null)throw view.LastRenderException;
                return ReadTarget(host,service,budget);
            }
            var initial=Capture();
            var keys=parts.ToDictionary(p=>p,p=>view.CinematicShader(p)!.MemberPath!.Split('/').Last());
            Need(materials.Status.ToolTip!.ToString()!.Contains("Additive lighting pass unavailable"),"missing overlay warning");
            if(ordinal==292428)
                Need(materials.Status.ToolTip.ToString()!.Contains("Hair density pass unavailable")&&
                    !keys.Values.Any(id=>id is "89465" or "73467" or "86877" or "86875" or "86874" or "81727"),
                    "unsupported density or additive shell reached GPU");
            Need(initial.Width==720&&initial.Height==480,"unexpected control dimensions");
            using(var scratch=budget.Reserve(720*480*20,"control pixels"))
            {
                byte[] baseline=[];
                _=ReadTarget(host,service,budget,(data,_)=>baseline=data);
                foreach(string id in ordinal switch
                {
                    292428=>new[]{"73470","86873"},
                    114000=>new[]{"88919","88921"},240469=>new[]{"63520","63524","86435","90780"},_=>new[]{"76952"}
                })
                {
                    var selected=parts.Where(p=>p.Visibility==Visibility.Visible&&keys[p]==id).ToArray();
                    Need(selected.Length>0&&selected.All(p=>p.IsTransparent==(id is not ("88921" or "86873" or "76952"))),
                        "missing or incorrect control "+id);
                    foreach(var p in selected)p.Visibility=Visibility.Collapsed;
                    var muted=Capture();
                    _=ReadTarget(host,service,budget,(pixels,bpp)=>{
                        int different=0,xmin=720,ymin=480,xmax=0,ymax=0;
                        for(int i=0;i<pixels.Length;i+=bpp)if(!pixels.AsSpan(i,bpp*3/4).SequenceEqual(baseline.AsSpan(i,bpp*3/4)))
                        {
                            int x=i/bpp%720,y=i/bpp/720;
                            xmin=Math.Min(xmin,x);ymin=Math.Min(ymin,y);xmax=Math.Max(xmax,x);ymax=Math.Max(ymax,y);different++;
                        }
                        Need(different>0,"no visible output for "+id);
                        Console.WriteLine($"CONTROL {ordinal} {id} pixels={different} extent={xmin},{ymin}..{xmax},{ymax} muted={muted.ColorHash}");
                    });
                    foreach(var p in selected)p.Visibility=Visibility.Visible;
                    Need(Capture().ColorHash==initial.ColorHash,"did not restore");
                    if(id is not ("88919" or "88921" or "63520" or "63524"))continue;
                    for(int leaf=0;leaf<selected.Length;leaf++)
                    {
                        // Isolate one leaf. Two stacked sliding panels at the initial seek
                        // can have four faces between the camera and the clear color.
                        var original=render.BackgroundColor;
                        var other=parts.Where(p=>p!=selected[leaf]&&p.Visibility==Visibility.Visible).ToArray();
                        foreach(var p in other)p.Visibility=Visibility.Collapsed;
                        var dark=new Vector3[720*480];
                        render.BackgroundColor=System.Windows.Media.Colors.Black;
                        Capture();
                        ReadTarget(host,service,budget,measure:color=>{
                            for(int i=0;i<dark.Length;i++)dark[i]=color(i);
                        });
                        render.BackgroundColor=System.Windows.Media.Colors.White;
                        Capture();
                        ReadTarget(host,service,budget,measure:color=>{
                            Need(dark[0].Length()<.01f&&color(0).Length()>1.70f,"background control");
                            int total=0,responding=0;double transmission=0;
                            for(int i=0;i<dark.Length;i++)
                            {
                                if(dark[i].Length()<.08f)continue;
                                total++;
                                var d=color(i)-dark[i];
                                float change=Math.Max(d.X,Math.Max(d.Y,d.Z));
                                if(change>.01f)responding++;
                                transmission+=change;
                            }
                            Console.WriteLine($"LIGHT {id} leaf={leaf} response={responding}/{total} mean={transmission/total:F5}");
                            Need(total>100&&(id=="88921"?responding<total/20:responding>total/2),"incorrect background response "+id);
                        });
                        render.BackgroundColor=original;
                        foreach(var p in other)p.Visibility=Visibility.Visible;
                        Need(Capture().ColorHash==initial.ColorHash,"background control leaked");
                    }
                }
            }
            var mode=(ComboBox)view.FindName("InspectionMode");
            mode.SelectedIndex=5;var ids=Capture();mode.SelectedIndex=0;
            Need(ids.ColorHash!=initial.ColorHash,"material mode did not change shading");
            foreach(var p in transparent)p.Visibility=Visibility.Collapsed;
            var without=Capture();
            foreach(var p in transparent)p.Visibility=Visibility.Visible;
            var restored=Capture();
            Need(initial.ColorHash==restored.ColorHash&&without.ColorHash!=initial.ColorHash,"no transparent contribution");
            await seek(target);
            Colored(false);
            var moved=Capture();
            Need(initial.ColorHash!=moved.ColorHash&&time()==target,"no motion");
            await Change(rest,true);var atRest=Capture();
            Need(time()==target,"rest changed time");
            if(ordinal!=304568)Need(moved.ColorHash!=atRest.ColorHash,"rest motion missing");
            await Change(rest,false);var animated=Capture();
            Need(moved.ColorHash==animated.ColorHash,"rest restore");
            if(ordinal==114000)
            {
                await seek(32.5);int gap=parts.Count(p=>p.Visibility==Visibility.Visible);
                await seek(34);Need(parts.Count(p=>p.Visibility==Visibility.Visible)>gap,"missing door gap");
            }
            await seek(1);var back=Capture();
            Need(back.ColorHash==initial.ColorHash&&back.Stamp>moved.Stamp&&initial.Stamp<moved.Stamp&&
                parts.Select(m=>m.Material).Zip(leases).All(p=>ReferenceEquals(p.First,p.Second))&&bytes()==start,"seek lifetime");
            Console.WriteLine($"PASS {ordinal} parts={parts.Length} transparent={transparent.Length} pixels={initial.Pixels}/{moved.Pixels}/{back.Pixels} "+
                $"initial={initial.ColorHash} id={ids.ColorHash} suppressed={without.ColorHash} moved={moved.ColorHash} rest={atRest.ColorHash} reverse={back.ColorHash} reads=0");
            // Fixed repeated seeks measure only the serialized preparation and upload.
            // Dispatcher, process-wide allocations and worker timing are included. This
            // is not a displayed frame rate or an independent GPU performance measure.
            var milliseconds=new double[24];var allocated=new long[24];
            for(int i=-4;i<24;i++)
            {
                double f=(i<0?i+4:i%12)/11.0;
                var t=ordinal switch{304568=>.15+1.91*f,292428=>.25+4.4*f,114000=>28.2+3.5*f,_=>.25+5.2*f};
                long before=GC.GetTotalAllocatedBytes(true),stamp=Stopwatch.GetTimestamp();
                await seek(t);
                double ms=Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
                long delta=GC.GetTotalAllocatedBytes(true)-before;
                Need(!blank()&&time()==t&&error()==null&&ReferenceEquals(materials.View,view),"warm seek");
                if(i>=0){milliseconds[i]=ms;allocated[i]=delta;}
                host.InvalidateRender();host.UpdateAndRender();
            }
            Array.Sort(milliseconds);Array.Sort(allocated);
            Console.WriteLine($"BENCH {ordinal} seeks=24 medianMs={(milliseconds[11]+milliseconds[12])*.5:F3} p95Ms={milliseconds[22]:F3} medianBytes={(allocated[11]+allocated[12])/2}");
            await seek(1);
            Need(Capture().ColorHash==initial.ColorHash&&bytes()==start,"repeated seek or source drift");
            Colored(false);
        }
        finally{host.EndD3D();}
        await Change(materials.Toggle,false);
        Need(time()==1&&materials.View==null&&service.GpuBytes==gpu,"toggle GPU leak "+(service.GpuBytes-gpu));
        Need(Colored(true)!.Bounds==originalBounds,"toggle did not reconstruct original shared geometry");
        if(ordinal is 304568 or 114000)
        {
            // Leave space for the old colored group and its replacement, but not for a material upload.
            service.SetGpuMaximum(gpu*2);
            try{await Change(materials.Toggle,true);}
            finally{service.SetGpuMaximum(256L<<20);}
            Need(materials.Toggle.IsChecked==false&&materials.View==null&&service.GpuBytes==gpu&&time()==1&&
                materials.Status.Text.Contains("Showing colored geometry"),"budget fallback "+materials.Status.Text);
            Console.WriteLine($"PASS {ordinal} GPU admission refusal restored colors. "+materials.Status.Text);
        }
        else
        {
            // Supersede during a real source request. Only the worker waits, never the dispatcher.
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>
            {
                if(entered.TrySetResult())resume.Task.Wait(token);
            }))
            {
                materials.Toggle.IsChecked=true;
                try
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(15),token);
                    Need(blank(),"pending material group visible");
                    materials.Toggle.IsChecked=false;
                }
                finally{resume.TrySetResult();}
                while(blank()&&error()==null)await Task.Delay(10,token);
            }
            Need(materials.View==null&&service.GpuBytes==gpu&&time()==1&&error()==null,"superseded scene published");
            Console.WriteLine($"PASS {ordinal} pending material load cancelled, original pose retained.");
        }
        Need(Colored(true)!.Bounds==originalBounds,"fallback restored a different pose");
        // Save an independent colored result. Fail a later upload on a different
        // timestamp from its last successful material frame, after all leases flipped.
        var startPose=ColorPose();
        await seek(target);
        var movedPose=ColorPose();
        Need(startPose!=movedPose,"negative control requires a moving pose");
        await seek(1);
        await Change(materials.Toggle,true);
        Need(materials.View!=null&&service.GpuBytes>gpu,"reopen failed "+materials.Status.Text);
        Colored(false);
        typeof(AssetViewport).GetField("renderException",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
            .SetValue(materials.View,new InvalidOperationException("Controlled detached render failure"));
        using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new Exception("read on fallback")))
        {
            await seek(target);
            Need(!blank()&&time()==target&&error()==null&&materials.View==null&&materials.Toggle.IsChecked==false&&
                materials.Status.Text.Contains("Showing colored geometry")&&service.GpuBytes==gpu&&ColorPose()==movedPose,
                "late renderer failure did not restore the exact moved pose");
            await seek(1);
            Need(ColorPose()==startPose,"backward colored pose after failure");
        }
        Console.WriteLine($"PASS {ordinal} late upload refusal · colored vertices {movedPose} reverse {startPose}");
        // The outer window's DisposeAsync now has to release a live material view.
        await Change(materials.Toggle,true);
        Need(materials.View!=null&&service.GpuBytes>gpu,"second reopen failed "+materials.Status.Text);
        Colored(false);
        if(window is MixedCutscenePreviewWindow mixed)
        {
            var slider=(Slider)typeof(MixedCutscenePreviewWindow).GetField("slider",
                System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(mixed)!;
            await seek(target);
            var actor=mixed.PublishedActorSeconds;var second=mixed.PublishedSecondActorSeconds;
            var item=mixed.PublishedItemSeconds;
            var roles=mixed.PublishedSceneObjects.Select(p=>p.Action.Row.ActionStart).ToArray();
            Need(time()==target&&roles.Length>0,"control target unavailable");
            // Same dispatcher turn, with no delay for the seek to complete.
            slider.Value=1;
            Need(blank(),"reverse scrub already published");
            await Change(materials.Toggle,false);
            Console.WriteLine($"SCRUB {ordinal} material off · prior={target:R} requested=1 timeline={time():R} slider={slider.Value:R}");
            Need(time()==1&&slider.Value==1&&mixed.PublishedStoredLayout?.TimelineSeconds==1&&
                materials.View==null&&ColorPose()==startPose,"reverse scrub and immediate material disable lost pending seek");
            slider.Value=target;
            Need(blank(),"forward scrub already published");
            await Change(materials.Toggle,true);
            Console.WriteLine($"SCRUB {ordinal} material on · prior=1 requested={target:R} timeline={time():R} slider={slider.Value:R}");
            Need(time()==target&&slider.Value==target&&mixed.PublishedStoredLayout?.TimelineSeconds==target&&
                mixed.PublishedActorSeconds==actor&&mixed.PublishedSecondActorSeconds==second&&mixed.PublishedItemSeconds==item&&
                mixed.PublishedSceneObjects.Select(p=>p.Action.Row.ActionStart).SequenceEqual(roles)&&materials.View!=null,
                "forward scrub and immediate material enable lost pending seek");
            Colored(false);
            Console.WriteLine($"PASS {ordinal} rapid material switch · {target} → 1 → {target} · actor={actor}/{second} item={item} active={roles.Length}");
        }
    }

    sealed record ColorWitness(TimeSpan Stamp,int Width,int Height,int Pixels,double CenterX,string MaskHash,string ColorHash);
    static ColorWitness ReadTarget(HelixToolkit.SharpDX.IRenderHost host,AssetViewportService service,AssetMemoryBudget budget,
        Action<byte[],int>? compare=null,Action<Func<int,Vector3>>? measure=null)
    {
       if(host.RenderContext is not {} context||host.RenderBuffer?.ColorBuffer?.Resource is not D3D.Texture2D target||
          host.Device is not {} device)throw new Exception("No render target.");
       using var dxgi=device.QueryInterface<DXGI.Device>();
       using var adapter=dxgi.Adapter;
       using var adapter1=adapter.QueryInterface<DXGI.Adapter1>();
       if((adapter1.Description1.Flags&DXGI.AdapterFlags.Software)!=0)throw new Exception("Software device is not hardware proof.");
       var desc=target.Description;int w=desc.Width,h=desc.Height;
       int bpp=desc.Format switch{
           DXGI.Format.R8G8B8A8_UNorm or DXGI.Format.B8G8R8A8_UNorm=>4,
           DXGI.Format.R16G16B16A16_Float=>8,
           _=>throw new Exception("Unsupported render target format "+desc.Format)};
       if(w is <128 or >1280||h is <128 or >1280||desc.ArraySize!=1||desc.MipLevels!=1||desc.SampleDescription.Count is <1 or >8)
           throw new Exception($"Render target outside bounded readback: {w}x{h}.");
       long size=(long)w*h*bpp;
       using var cpu=budget.Reserve(size+(long)w*h+65536,"directed color readback");
       using var gpu=service.ReserveGpu(size*(desc.SampleDescription.Count>1?2:1),"directed color readback");
       var single=new D3D.Texture2DDescription{Width=w,Height=h,Format=desc.Format,ArraySize=1,MipLevels=1,
           SampleDescription=new(1,0),Usage=D3D.ResourceUsage.Default};
       var dc=device.ImmediateContext; // borrowed, owned by Helix
       using var resolved=desc.SampleDescription.Count>1?new D3D.Texture2D(device,single):null;
       if(resolved!=null)dc.ResolveSubresource(target,0,resolved,0,desc.Format);
       single.Usage=D3D.ResourceUsage.Staging;single.CpuAccessFlags=D3D.CpuAccessFlags.Read;
       using var staging=new D3D.Texture2D(device,single);
       var pixels=new byte[checked((int)size)];var mask=new byte[w*h];
       dc.CopyResource(resolved??target,staging);
       var mapped=dc.MapSubresource(staging,0,D3D.MapMode.Read,D3D.MapFlags.None);
       try
       {
           if(mapped.DataPointer==IntPtr.Zero||mapped.RowPitch<w*bpp)throw new Exception("Invalid mapped texture.");
           for(int y=0;y<h;y++)Marshal.Copy(IntPtr.Add(mapped.DataPointer,y*mapped.RowPitch),pixels,y*w*bpp,w*bpp);
       }
       finally{dc.UnmapSubresource(staging,0);}
       compare?.Invoke(pixels,bpp);
       Vector3 Color(int i)
       {
           int at=i*bpp;
           return bpp==4?new(pixels[at]/255f,pixels[at+1]/255f,pixels[at+2]/255f):
               new((float)BitConverter.ToHalf(pixels,at),(float)BitConverter.ToHalf(pixels,at+2),(float)BitConverter.ToHalf(pixels,at+4));
       }
       measure?.Invoke(Color);
       var background=Color(0);long sum=0;int count=0;
       for(int i=0;i<mask.Length;i++)
       {
           float distance=Vector3.DistanceSquared(background,Color(i));
           if(!float.IsFinite(distance))throw new Exception("Nonfinite readback.");
           if(distance<=.0064f)continue;
           mask[i]=1;sum+=i%w;count++;
       }
       if(count<32||count>=mask.Length)throw new Exception("No isolated actor silhouette in render target.");
       return new(context.TimeStamp,w,h,count,(double)sum/count,RootHash(mask),RootHash(pixels));
    }

}
