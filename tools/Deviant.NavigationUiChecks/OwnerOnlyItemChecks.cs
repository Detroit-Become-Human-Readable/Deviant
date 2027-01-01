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

internal static class OwnerOnlyItemChecks
{
    private static void Check(bool ok,string error)
    {
        if(!ok)throw new InvalidOperationException(error);
    }

    // Detached WPF only. All actual script/catalog/clip work uses the ordinary
    // production index and item session. Never capture a desktop or write a mesh.
    public static void Run(string input)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=timeout.Token;
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        ThemePalette.Initialize(app,false);
        var budget=new AssetMemoryBudget(768L<<20);
        long reads=2*10465049L+26030856;
        using var admission=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0||Interlocked.Add(ref reads,n)>512L<<20)throw new InvalidOperationException("Item UI read cap");
        });
        try
        {
            var path=ArchiveReader.ResolveIndex(input);
            Check(new FileInfo(path).Length==10465049&&new FileInfo(Path.ChangeExtension(path,".dep")).Length==26030856,"metadata size");
            var source=Task.Run(()=>new ArchiveReader().OpenAsync(path,cancellationToken:token),token).GetAwaiter().GetResult();
            Check(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"&&
                source.ReliableVolumeStamps,"source revision");
            using var index=Task.Run(()=>MovieCinematicBulkIndex.ReadAsync(source,budget,token:token),token).GetAwaiter().GetResult();
            Check(index.CompleteCandidateScope,"incomplete cinematic index");
            using var pin=ArchiveSourceSession.Acquire(source,budget.Reserve);
            int cases=0;
            foreach(var action in index.Rows.Where(r=>r.StoredItems.Any(i=>i.Tracks.OwnerOnly)))
            {
                var item=action.StoredItems.Single();
                var entry=index.Cutscenes.SingleOrDefault(e=>e.Script==action.Script&&e.ExactIndexedAnimations.Any(a=>ReferenceEquals(a,action)));
                long held=budget.UsedBytes;
                using(var session=Task.Run(()=>NativeRigidItemAnimationSession.OpenAsync(source,index,action,item,budget,token,
                    previewStoredSegment:entry!=null),token).GetAwaiter().GetResult())
                using(var window=new RigidItemPreviewWindow(session))
                {
                    Check(session.OwnerOnly&&!window.IsVisible&&window.MeshCount>0,"standalone preview");
                    var content=(FrameworkElement)window.Content;
                    var view=Tree(content).OfType<Viewport3D>().Single();
                    var follow=Tree(content).OfType<CheckBox>().Single(c=>Equals(c.Content,"Follow item"));
                    Check(follow.IsChecked==true&&follow.Visibility==Visibility.Visible,"follow control");
                    var camera=(PerspectiveCamera)view.Camera;
                    double duration=session.PreviewSegment?.Duration??session.Duration;
                    var first=window.CurrentWorld.ToArray();
                    using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new InvalidOperationException("Unexpected camera read")))
                    foreach(var size in new[]{new Size(1050,690),new Size(720,500),new Size(1450,525)})
                    {
                        content.Measure(size);content.Arrange(new Rect(size));content.UpdateLayout();
                        for(int i=0;i<=8;i++)
                        {
                            token.ThrowIfCancellationRequested();
                            window.SetTime(duration*i/8);
                            var pose=window.CurrentWorld.ToArray();
                            CheckFrame();
                            follow.IsChecked=false;content.UpdateLayout();CheckFrame();
                            Check(window.OverviewSamples is >=2 and <=2048&&window.OverviewMarker is {} point&&
                                point.X>=0&&point.X<=view.ActualWidth&&point.Y>=0&&point.Y<=view.ActualHeight,
                                "overview trace or marker outside the viewport");
                            var root=pose[0].Translation;
                            var forward=camera.LookDirection;forward.Normalize();
                            var right=Vector3D.CrossProduct(forward,camera.UpDirection);right.Normalize();
                            var up=Vector3D.CrossProduct(right,forward);
                            var delta=new Point3D(root.X,root.Y,root.Z)-camera.Position;
                            double half=Vector3D.DotProduct(delta,forward)*Math.Tan(Math.PI*camera.FieldOfView/360);
                            var actual=window.OverviewMarker!.Value;
                            Check(Math.Abs((actual.X/(view.ActualWidth*.5)-1)*half-Vector3D.DotProduct(delta,right))<.0001&&
                                Math.Abs((view.ActualHeight-2*actual.Y)*half/view.ActualWidth-Vector3D.DotProduct(delta,up))<.0001,
                                "marker not at the actual sampled root");
                            follow.IsChecked=true;
                            Check(window.OverviewMarker==null,"trace not hidden in follow mode");
                            Check(pose.SequenceEqual(window.CurrentWorld),"camera changed the source");
                        }
                        window.SetTime(0);
                        Check(first.SequenceEqual(window.CurrentWorld),"reverse seek");
                    }
                    Console.WriteLine($"PASS OWNER {action.Script.Ordinal}@{action.ActionStart} {entry?.DisplayName??"full clip"} list={entry?.ListStart} {action.RoleName} {action.StoredActionName} native={action.RawClip.Id} full={session.Duration:F4} preview={duration:F4}");
                    cases++;

                    void CheckFrame()
                    {
                        var f=camera.LookDirection;f.Normalize();
                        var r=Vector3D.CrossProduct(f,camera.UpDirection);r.Normalize();
                        var u=Vector3D.CrossProduct(r,f);
                        double tx=Math.Tan(camera.FieldOfView*Math.PI/360),ty=tx*view.ActualHeight/view.ActualWidth;
                        var group=(Model3DGroup)((ModelVisual3D)view.Children[0]).Content;
                        foreach(var model in group.Children.OfType<GeometryModel3D>())
                        foreach(var p in ((MeshGeometry3D)model.Geometry).Positions)
                        {
                            var v=model.Transform.Transform(p)-camera.Position;
                            double depth=Vector3D.DotProduct(v,f);
                            Check(depth>camera.NearPlaneDistance&&depth<camera.FarPlaneDistance&&
                                Math.Abs(Vector3D.DotProduct(v,r))<depth*tx&&Math.Abs(Vector3D.DotProduct(v,u))<depth*ty,
                                "camera clipped an item vertex");
                        }
                    }
                }
                Check(budget.UsedBytes==held,"item presentation lease leak");
            }
            Check(cases==11&&app.Windows.Cast<Window>().All(w=>!w.IsVisible),"incomplete detached control set");
            pin.Session.EnsureCurrent();index.EnsureCurrent(source);
        }
        finally
        {
            ThemePalette.Dispose();
            Console.WriteLine($"OWNER UI charged {reads} peak {budget.PeakBytes} final {budget.UsedBytes}");
            Check(budget.UsedBytes==0,"UI ledger leak");
        }
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject node)
    {
        yield return node;
        foreach(var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach(var value in Tree(child))yield return value;
    }
}
