using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Scenes;

internal static class EnvironmentRoleChecks
{
    private static void Need([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)]bool ok,string error)
    {if(!ok)throw new InvalidDataException(error);}

    // Explicit retail fixture, detached WPF only. No Show(), captures, exports or material loads.
    public static void Run(string input)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token=timeout.Token;
        var path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);
        using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        Need(RandomAccess.GetLength(idx)==10465049&&RandomAccess.GetLength(dep)==26030856,"metadata sizes");
        long charged=2*10465049+(128L<<20);
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0||Interlocked.Add(ref charged,n)>(1024L<<20))throw new InvalidOperationException("environment proof request cap");
        });
        var budget=new AssetMemoryBudget(768L<<20);
        var watch=Stopwatch.StartNew();
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        try
        {
            T Read<T>(Func<Task<T>> load)=>Task.Run(load,token).GetAwaiter().GetResult();
            var source=Read(()=>new ArchiveReader().OpenAsync(path,cancellationToken:token));
            Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"&&source.ReliableVolumeStamps,"index");
            using var cinema=Read(()=>MovieCinematicBulkIndex.ReadAsync(source,budget,token:token));
            using var registry=Read(()=>CinematicRegistryRoleIndex.ReadAsync(source,cinema,budget,token));
            var lists=cinema.Cutscenes.Where(c=>c.Script.Ordinal==114000&&c.ListStart==341||c.Script.Ordinal==240469&&c.ListStart==435).ToArray();
            foreach(var entry in lists)
            {
                string term=entry.Script.Ordinal==114000?"MusicStoreDoor":"StudioDoor";
                Need(CinematicAnimationLibraryView.MatchesCutsceneFilter(entry,term,false,true),"scene role search");
                Console.WriteLine($"LIST {entry.Script.Ordinal} {entry.DisplayName} search={term}");
            }
            var rows=lists.SelectMany(e=>e.ExactIndexedAnimations).Where(a=>a.RawClip.Id is 43161 or 18872 or 18916).ToArray();
            Need(cinema.CompleteCandidateScope&&rows.Select(r=>r.ActionStart).Order().SequenceEqual([2586,2955,8124,8490,8856]),"expected five exact actions");
            Console.WriteLine($"BASE charged={charged} retained={budget.UsedBytes}");
            var example=rows[0];
            long initial=charged;
            using(var cancelled=new CancellationTokenSource())
            {
                cancelled.Cancel();
                try{using var unexpected=Read(()=>EnvironmentRolePreview.OpenAsync(source,cinema,registry,example,budget,cancelled.Token));throw new Exception("accepted cancellation");}
                catch(OperationCanceledException){}
            }
            try{using var unexpected=Read(()=>EnvironmentRolePreview.OpenAsync(source,cinema,registry,example with{},budget,token));throw new Exception("accepted foreign row");}
            catch(InvalidDataException){}
            Need(charged==initial,"read on stale or cancelled action");
            var tiny=new AssetMemoryBudget(65536);
            try{using var unexpected=Read(()=>EnvironmentRolePreview.OpenAsync(source,cinema,registry,example,tiny,token));throw new Exception("ignored budget");}
            catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"){}
            Need(tiny.UsedBytes==0,"denied lease leak");
            var retained=budget.UsedBytes;
            using(var interrupt=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>interrupt.Cancel()))
            {
                try{using var unexpected=Read(()=>EnvironmentRolePreview.OpenAsync(source,cinema,registry,example,budget,interrupt.Token));throw new Exception("ignored cancellation during load");}
                catch(OperationCanceledException)when(interrupt.IsCancellationRequested){}
            }
            Need(retained==budget.UsedBytes,"cancelled load leak");
            int success=0,refused=0;
            foreach(var action in rows)
            {
                var before=budget.UsedBytes;var start=charged;
                bool mall=action.Script.Ordinal==114000;
                bool first=action.ActionStart is 2586 or 8124;
                Need(EnvironmentRolePreview.CanInspect(action,registry),"missing candidate");
                ThemePalette.Initialize(app,!first);
                try
                {
                    using var preview=Read(()=>EnvironmentRolePreview.OpenAsync(source,cinema,registry,action,budget,token));
                    Need(action.RawClip.Id!=18916,"chair mismatch accepted");
                    var digest=mall?"0feb17a28049eb7c039ef0019b132dea72f227fdb6498447f66a6f815164fdfc":
                        "3f2bad23c85b979f828563aaa148ed786f4f3f8296e3a15b4679b5c2e72290e2";
                    Need(preview.ClipExtent.PayloadSha256==digest,"clip digest");
                    using var independent=Read(()=>NativeInlineAnimationClipSession.OpenAsync(source,action.Clip!,action.RawClip.Id,budget,digest,token));
                    var occurrence=preview.Occurrence;
                    Need(occurrence.Scene.Ordinal==(mall?111716:121209)&&occurrence.InstancePath.Count==2&&
                        occurrence.Terminal.Ordinal==(mall?112811:123919)&&occurrence.ChildGuid==(mall?0x315ed3e7493e0969UL:
                            first?0xdc10dba5545e80d6UL:0x5d27188a03156f8dUL)&&
                        occurrence.AuthoredEntries.Select(e=>e.Id).SequenceEqual(mall?[12154u,12617,12622]:[first?9782u:9770u,22165,22263]),"wrong occurrence");
                    uint[] entities=mall?[269972,269973]:first?[241091,241092,241093]:[241079,241080,241081];
                    uint[] data=mall?[214267,214268]:first?[204519,207396,207397]:[204519,207388,207389];
                    Need(preview.Meshes.Count==entities.Length&&preview.Geometry.Primitives.Sum(p=>p.Positions.Count)==(mall?1133:256),"geometry count");
                    for(int i=0;i<entities.Length;i++)
                    {
                        var m=preview.Meshes[i];
                        Need(m.Entity.MemberPath!.EndsWith("/2009/"+entities[i],StringComparison.Ordinal)&&
                             m.Data.MemberPath!.EndsWith("/2130/"+data[i],StringComparison.Ordinal)&&
                             m.Group==(!mall&&i==0?(first?372u:366u):0u)&&m.GpuExtent.PayloadSha256?.Length==64,"wrong mesh group");
                    }
                    var seg=preview.PreviewSegment;
                    var (startAt,endAt,startFrame,endFrame)=action.ActionStart switch
                    {
                        2586=>(.1,31.999998046875,43,1000),2955=>(33.33333203125,36.3666640625,1000,1091),
                        8124=>(0d,9.966666015625,0,299),_=>(0d,5.8,125,299)
                    };
                    Need(seg.TimelineStart==startAt&&seg.TimelineEnd==endAt&&
                        Math.Abs(seg.SourceSeconds(0)-startFrame/30d)<.00001&&Math.Abs(seg.SourceSeconds(seg.Duration)-endFrame/30d)<.00001,"action trim");
                    CheckWindow(preview,independent,mall,token);
                    Console.WriteLine($"PASS {action.Script.Ordinal}/{action.ActionStart} {action.RoleName} {action.StoredActionName} [{startAt:R},{endAt:R}) groups={string.Join(',',preview.Meshes.Select(m=>m.Group))} read={charged-start}");
                    success++;
                }
                catch(InvalidDataException ex)when(action.RawClip.Id==18916&&ex.Message.Contains("2 child tracks",StringComparison.Ordinal))
                {Console.WriteLine($"PASS refusal {ex.Message}");refused++;}
                finally{ThemePalette.Dispose();}
                Need(budget.UsedBytes==before,"lease leak");
            }
            Need(success==4&&refused==1&&app.Windows.Cast<Window>().All(w=>!w.IsVisible),"scene object coverage");
        }
        finally
        {
            Console.WriteLine($"BUDGET reads={charged} peak={budget.PeakBytes} end={budget.UsedBytes} elapsed={watch.Elapsed.TotalSeconds:F2}");
            Need(budget.UsedBytes==0,"unsettled");
        }
    }

    private static void CheckWindow(EnvironmentRolePreview preview,NativeInlineAnimationClipSession independent,bool mall,CancellationToken token)
    {
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new Exception("archive read on seek"));
        using var window=new RigidItemPreviewWindow(preview);
        Need(!window.IsVisible&&!window.ExportToAsync("unavailable").GetAwaiter().GetResult(),"export or visibility");
        var content=(FrameworkElement)window.Content;
        var view=Tree(content).OfType<Viewport3D>().Single();
        Need(Tree(content).OfType<Button>().Single(b=>Equals(b.Content,"Export animated FBX")).Visibility==Visibility.Collapsed,"export offered");
        var camera=(PerspectiveCamera)view.Camera;
        var group=(Model3DGroup)((ModelVisual3D)view.Children[0]).Content;
        var meshes=group.Children.OfType<GeometryModel3D>().ToArray();
        var first=window.CurrentWorld.ToArray();
        var motion=independent.Samples;
        var seg=preview.PreviewSegment;
        Need(mall?Vector3.Distance(first[0].Translation,preview.Occurrence.StoredWorld.Translation)<.0001f:
            first[0].Translation.Length()<.0001f&&preview.Occurrence.StoredWorld.Translation.Length()>100,"clip vs scene root");
        Need(meshes.Length==preview.Geometry.Primitives.Count&&window.CurrentWorld.Count==(mall?5:6),"detached mesh count");
        var rest=preview.Geometry.Nodes.Select(n=>SceneTransformMath.TryRead(n.Transform!,out var matrix)?matrix:throw new Exception("rest transform")).ToArray();
        double peak=0;long tested=0;
        foreach(var size in new[]{new Size(1050,690),new Size(720,500),new Size(1450,525)})
        {
            content.Measure(size);content.Arrange(new Rect(size));content.UpdateLayout();
            for(int k=0;k<=32;k++)
            {
                token.ThrowIfCancellationRequested();
                var elapsed=seg.Duration*k/32;
                window.SetTime(elapsed);
                var seconds=seg.SourceSeconds(elapsed);
                var f=camera.LookDirection;f.Normalize();
                var r=Vector3D.CrossProduct(f,camera.UpDirection);r.Normalize();
                var u=Vector3D.CrossProduct(r,f);
                double tx=Math.Tan(camera.FieldOfView*Math.PI/360),ty=tx*view.ActualHeight/view.ActualWidth;
                Vector3 Track(uint key,Vector3 p)
                {
                    int ordinal=motion.Tracks.Select((t,i)=>(t.Key,i)).Single(t=>t.Key==key).i;
                    var sample=motion.Sample(seconds,ordinal);var q=sample.Rotation;var t=sample.Translation;
                    return Vector3.Transform(p,new System.Numerics.Quaternion(q.X,q.Y,q.Z,q.W))+new Vector3(t.X,t.Y,t.Z);
                }
                for(int i=0;i<meshes.Length;i++)
                {
                    var key=preview.Geometry.Primitives[i].Key;
                    int entity=Array.FindIndex(preview.Meshes.ToArray(),m=>key.StartsWith("entity-"+m.Entity.MemberPath!.Split('/')[^1]+"/",StringComparison.Ordinal));
                    Need(entity>=0,"primitive identity");
                    var visual=meshes[i];
                    int n=mall?entity==0?2:4:entity==0?1:entity==1?3:5;
                    foreach(var point in ((MeshGeometry3D)visual.Geometry).Positions)
                    {
                        var local=new Vector3((float)point.X,(float)point.Y,(float)point.Z);
                        var p=Vector3.Transform(local,rest[n]);
                        // Independent authored key chains, applied to points rather than
                        // copying the session's matrix products or selector lookup.
                        if(mall)p=Track(entity==0?0x5ff68a71u:0x59005a4au,p);
                        else if(entity!=0)p=Track(0xda977dde,entity==1?p:Track(0xd8d1c387,p));
                        var expected=Track(0,p);
                        var actual=visual.Transform.Transform(point);
                        Need(Vector3.DistanceSquared(expected,new((float)actual.X,(float)actual.Y,(float)actual.Z))<1e-8f,"wrong vertex or duplicate owner");
                        peak=Math.Max(peak,Vector3.Distance(expected,Vector3.Transform(local,first[n])));
                        var delta=actual-camera.Position;double z=Vector3D.DotProduct(delta,f);
                        Need(z>camera.NearPlaneDistance&&z<camera.FarPlaneDistance&&Math.Abs(Vector3D.DotProduct(delta,r))<z*tx&&
                            Math.Abs(Vector3D.DotProduct(delta,u))<z*ty,"camera clipped a scene object");
                        tested++;
                    }
                }
            }
            window.SetTime(0);
            Need(window.CurrentWorld.SequenceEqual(first),"reverse seek");
        }
        Need(peak>.5,"missing movement");
        Console.WriteLine($"PASS detached, per-vertex checks={tested}, max displacement={peak:F4}");
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject node)
    {
        yield return node;
        foreach(var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach(var value in Tree(child))yield return value;
    }
}
