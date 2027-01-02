using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using HelixToolkit.Wpf.SharpDX;
using D3D=SharpDX.Direct3D11;
using DXGI=SharpDX.DXGI;

internal static class DetachedRigidMeshRenderChecks
{
    private const int Width=512,Height=512;
    internal static async Task RunAsync(string indexPath,string outputDirectory,bool placementCapture=false)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=timeout.Token;
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});

        var budget=new AssetMemoryBudget(384L<<20);
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        var fixture=snapshot.IndexContentId switch
        {
            "33bd9e829a2f5fe328914c51d9244f5fc57a4ec85e08e7830bb325f17eaf7569"=>("cube",24,36,false),
            "401f8b7ee902cfb9585f916ad4deeb65436b876c9e54cf85eb931d1d619dd0c5"=>("prism",36,60,false),
            "6261c691445b16fe0ff947bb496cd33e0656eafe25f25847dc3b9f4525236a4d"=>("column",72,132,false),
            "63dd3ed902a62a3771489ade9ac1e431a49a5e8edec1999636b42f8ca21bc11b"=>("prism",36,60,true),
            "a7c23d8b784840dbd80ddccaecd287cb92967a5d18d163206195a96643db6526"=>("column",72,132,true),
            "7854588aa78016e566658f5c0b32d1cb30bcb6391bfe38db2de58717747842d7"=>("prism-broad",36,60,false),
            "e8fbf0c74862e3b76dff74b4ff86601daa8d80310d2db5f415475de3ed6dd97d"=>("column-broad",72,132,false),
            "9dab6cb6f3048b238ca350de14596a16f5c81b46ddcaf7eae1981181f50a8c76"=>("prism-two-segment",36,60,false),
            "8f7a9f8a23576aba742bc69fe17b785a7d21fe55c30441e462b3ea0628a56afb"=>("column-two-segment",72,132,false),
            "26d8b038ebdf880a50eba789f9e26439cca37fcf9e3bad9cd954beac8f2c6375"=>("prism-four-package",36,60,false),
            "0002ec2c1bb44872af7928080dff9bea23a346b47b0e34a5cd6ea23ec571691b"=>("column-four-package",72,132,false),
            "5c5d623fa772a5b56fa1a011cf1d95857e85e0b6336d13c3d326799ac1bd8426" => ("combined-batch",108,192,false),
            "e31491f92cedf6c0fb370f6c2bce6bd742d3bfd2f6897c6b8d0f69be446f0ba5"=>("prism-pivot",36,60,true),
            "c204e76c9f0730285d74baa79a484fd92ec2ceba033a8ad6282cb82d4f540660"=>("column-pivot",72,132,true),
            "c8ae7e894c56b8922bd9b3e4c6a3995e55dd938a72b64e87259835f4e7e50d68"=>("placed-batch",108,192,false),
            _=>throw new InvalidDataException("Expected a pinned detached local fixture.")
        };
        if(snapshot.Records.Count!=2)
            throw new InvalidDataException("Expected the exact detached local fixture.");
        var output=Path.GetFullPath(outputDirectory);
        if(!Directory.Exists(output))throw new InvalidDataException("Existing output directory required.");
        var rev=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
        try
        {
            await using(var refs=new CatalogReferenceProvider(snapshot,budget))
            await using(var catalogs=new TextureCatalogSession(snapshot,rev,referenceProvider:refs))
            using(var paused=catalogs.PauseBackgroundDiscovery())
            await using(var textures=new NativeTextureSession(catalogs))
            using(var native=await NativeContainerLease.OpenMetadataAsync(snapshot,new(snapshot.IndexContentId,1),budget,token))
            {
                uint nativeId=fixture.Item1 switch{"prism-broad"=>194092u,"column-broad"=>194093u,"prism-two-segment" or "column-two-segment"=>227767u,"prism-four-package" or "prism-pivot"=>189577u,"column-four-package" or "column-pivot"=>194742u,_=>194069u};
                bool placedBatch=fixture.Item1=="placed-batch";
                bool batch=placedBatch||fixture.Item1=="combined-batch";
                var nativeIds=batch?new[]{189577u,194742u}:new[]{nativeId};
                var members=nativeIds.Select(id=>native.Directory.Objects.Single(x=>x.NativeType==2130&&x.NativeId==id)).ToArray();
                var member=members[0];
                var loader=new NativeModelSession(textures,budget);
                using var model=await loader.LoadSnapshotAsync(native,new(snapshot.IndexContentId,0),
                    members.Select(m=>new NativeModelSelection(m.Identity,0)).ToArray(),token:token);
                var geometry=model.Meshes.Values.First().Geometry.Primitives.Single();
                var primitives=model.Meshes.Values.Select(x=>x.Geometry.Primitives.Single()).ToArray();
                if(primitives.Length!=members.Length||primitives.Sum(x=>x.Positions.Count)!=fixture.Item2||
                    primitives.Sum(x=>x.Indices.Count)!=fixture.Item3||model.Materials.Values.Count(m=>m.PreparationComplete)!=members.Length)
                    throw new InvalidDataException("Normal browser did not prepare the exact detached authored mesh.");
                if(fixture.Item4&&!placementCapture)throw new InvalidDataException("Placed fixture requires explicit placement capture.");
                using var project=placedBatch?NativeRigidMeshProject.Read(await File.ReadAllBytesAsync(
                    Path.Combine(Directory.GetParent(Path.GetDirectoryName(Path.GetFullPath(indexPath))!)!.FullName,"placed-project.dmproj"),token),budget,token):null;
                using var placement=placedBatch?NativeRigidPlacementProjection.CreateBatchPreview(model,native.Directory,project!.Receipts,native.SourceExtents,token):
                    placementCapture?NativeRigidPlacementProjection.CreatePreview(model,
                    NativeRigidPlacementProjection.Inspect(native.Directory,member.Identity,0,geometry.Bounds!,native.SourceExtents,token)):null;
                if(placement!=null&&!placedBatch&&(placement.Occurrences.Single().World.Translation-(fixture.Item4?new Vector3(.4f,.3f,.2f):Vector3.Zero)).Length()>(fixture.Item1.EndsWith("-pivot",StringComparison.Ordinal)?.0001f:0))
                    throw new InvalidDataException("Native NODE placement differs from pinned fixture.");
                if(placedBatch&&(placement!.Occurrences.Count!=2||placement.Occurrences[0].WorldBounds.Maximum.X>=placement.Occurrences[1].WorldBounds.Minimum.X))
                    throw new InvalidDataException("Placed project does not have two distinct native bounds.");
                using var service=new AssetViewportService();service.SetGpuMaximum(128L<<20);
                await using var view=new AssetViewport{Width=Width,Height=Height};view.SetService(service);
                var render=view.Viewport;render.ShowCoordinateSystem=false;render.ShowViewCube=false;
                view.Measure(new Size(Width,Height));view.Arrange(new Rect(0,0,Width,Height));view.UpdateLayout();render.ApplyTemplate();
                await view.LoadSnapshotAsync(placement??model,token);
                var points=primitives.SelectMany(x=>x.Positions);var lo=placedBatch?placement!.Region.Minimum:points.Aggregate(Vector3.Min);var hi=placedBatch?placement!.Region.Maximum:points.Aggregate(Vector3.Max);
                var center=(lo+hi)*.5f;float radius=Math.Max((hi-lo).Length(),.01f);float d=radius*1.35f;
                void Camera(Vector3 offset)
                {
                    var eye=center+offset;
                    render.Camera=new PerspectiveCamera{Position=new(eye.X,eye.Y,eye.Z),LookDirection=new(-offset.X,-offset.Y,-offset.Z),
                        UpDirection=new(0,1,0),FieldOfView=36,NearPlaneDistance=.001,FarPlaneDistance=100};
                }
                Camera(new(d*.7f,d*.45f,d));
                var host=render.RenderHost??throw new InvalidDataException("Unshown render host missing.");
                try
                {
                    host.IsRendering=true;host.StartD3D(Width,Height);
                    using var device=host.Device!.QueryInterface<DXGI.Device>();using var adapter=device.Adapter;
                    Console.WriteLine("GPU "+adapter.Description.Description.TrimEnd('\0'));
                    var nodes=render.Items.OfType<InstancingMeshGeometryModel3D>().ToArray();
                    if(nodes.Length!=members.Length)throw new InvalidDataException("Incorrect number of native draw meshes.");
                    byte[] Capture()
                    {
                        token.ThrowIfCancellationRequested();
                        if(view.IsLoaded||view.IsVisible||app.Windows.Count!=0)throw new InvalidDataException("Unshown fixture unexpectedly became visible.");
                        for(int i=0;i<3;i++){host.InvalidateRender();host.UpdateAndRender();}
                        if(view.LastRenderException!=null)throw view.LastRenderException;
                        return ProjectMaterialChecks.ReadTarget(host,service);
                    }
                    var first=Capture();var repeat=Capture();
                    if(!first.AsSpan().SequenceEqual(repeat))throw new InvalidDataException("First camera render not stable.");
                    foreach(var node in nodes)node.Visibility=Visibility.Collapsed;
                    var empty=Capture();
                    if(batch)
                    {
                        var texture=host.RenderBuffer?.ColorBuffer?.Resource as D3D.Texture2D??throw new InvalidDataException("Missing render target.");
                        var isolatedFrames=new List<byte[]>();
                        for(int i=0;i<nodes.Length;i++)
                        {
                            nodes[i].Visibility=Visibility.Visible;
                            var isolated=Capture();nodes[i].Visibility=Visibility.Collapsed;isolatedFrames.Add(isolated);
                            int pixels=Changed(isolated,empty,isolated.Length/(Width*Height));
                            if(pixels<1000)throw new InvalidDataException("A batch mesh rendered blank.");
                            Save(isolated,texture.Description.Format,Path.Combine(output,$"detached-batch-mesh{i+1}.png"));
                            Console.WriteLine($"PASS BATCH DRAW {i+1}: {pixels} pixels.");
                        }
                        if(placedBatch)
                        {
                            int stride=empty.Length/(Width*Height),overlap=0;
                            for(int at=0;at<empty.Length;at+=stride)
                                if(!isolatedFrames[0].AsSpan(at,stride*3/4).SequenceEqual(empty.AsSpan(at,stride*3/4))&&
                                    !isolatedFrames[1].AsSpan(at,stride*3/4).SequenceEqual(empty.AsSpan(at,stride*3/4)))overlap++;
                            if(overlap>50)throw new InvalidDataException("Placed project silhouettes overlap: "+overlap);
                            Console.WriteLine($"PASS PLACED BATCH distinct silhouettes, overlap={overlap}.");
                        }
                    }
                    foreach(var node in nodes)node.Visibility=Visibility.Visible;
                    if(!Capture().AsSpan().SequenceEqual(first))throw new InvalidDataException("Visible draw was not restored.");
                    if(placementCapture)
                    {
                        int pixelStride=first.Length/(Width*Height);int pixels=0;long sx=0,sy=0;
                        for(int i=0;i<Width*Height;i++)
                        {
                            int offset=i*pixelStride;
                            if(first.AsSpan(offset,pixelStride*3/4).SequenceEqual(empty.AsSpan(offset,pixelStride*3/4)))continue;
                            pixels++;sx+=i%Width;sy+=i/Width;
                        }
                        if(pixels<1000)throw new InvalidDataException("Placed native object is blank.");
                        var backBuffer=host.RenderBuffer?.ColorBuffer?.Resource as D3D.Texture2D??throw new InvalidDataException("Render target unavailable.");
                        string stage=fixture.Item4?"after":"before";
                        Save(first,backBuffer.Description.Format,Path.Combine(output,$"detached-{fixture.Item1}-placement-{stage}.png"));
                        Save(empty,backBuffer.Description.Format,Path.Combine(output,$"detached-{fixture.Item1}-placement-{stage}-empty.png"));
                        Console.WriteLine($"PASS NATIVE NODE PLACEMENT {fixture.Item1} {stage}: pixels={pixels}, center={sx/(double)pixels:F3},{sy/(double)pixels:F3}, world={placement!.Occurrences.Single().World.Translation}, camera fixed, hash={Hash(first)}; no live game proof.");
                    }
                    else
                    {
                    Camera(new(-d,d*.6f,d*.4f));var second=Capture();
                    int bpp=first.Length/(Width*Height),foreground=Changed(first,empty,bpp),changed=Changed(first,second,bpp);
                    if(foreground<1000||changed<1000)throw new InvalidDataException($"Detached mesh frame is blank or static: foreground={foreground}, angles={changed}.");
                    var target=host.RenderBuffer?.ColorBuffer?.Resource as D3D.Texture2D??throw new InvalidDataException("No actual render target.");
                    var format=target.Description.Format;
                    Save(first,format,Path.Combine(output,$"detached-{fixture.Item1}-angle1.png"));
                    Save(second,format,Path.Combine(output,$"detached-{fixture.Item1}-angle2.png"));
                    Console.WriteLine($"PASS DETACHED AUTHORED NATIVE RENDER, {foreground} foreground pixels, {changed} cross-angle pixels, raw hash={Hash(first)} and {Hash(second)}, format={format}. No game render proof.");
                    }
                }
                finally{host.EndD3D();}
                await view.UnloadAsync();
            }
        }
        finally{Console.WriteLine($"Detached render CPU peak={budget.PeakBytes}, retained={budget.UsedBytes}.");}
        if(budget.UsedBytes!=0)throw new InvalidDataException("Detached viewport CPU budget leaked.");
    }
    private static int Changed(byte[] a,byte[] b,int stride)
    {
        if(a.Length!=b.Length||stride is not(4 or 8))throw new InvalidDataException("Invalid render target shape.");
        int count=0;for(int i=0;i<a.Length;i+=stride)if(!a.AsSpan(i,stride*3/4).SequenceEqual(b.AsSpan(i,stride*3/4)))count++;
        return count;
    }
    private static void Save(byte[] raw,DXGI.Format format,string path)
    {
        byte[] bgra=new byte[Width*Height*4];
        for(int i=0;i<Width*Height;i++)
        {
            int at=i*4;
            if(format==DXGI.Format.R16G16B16A16_Float)
            {
                for(int c=0;c<3;c++)
                {
                    float v=(float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(i*8+c*2)));
                    if(!float.IsFinite(v))throw new InvalidDataException("Nonfinite rendered color.");
                    bgra[at+2-c]=(byte)Math.Clamp((int)MathF.Round(Math.Clamp(v,0,1)*255),0,255);
                }
            }
            else if(format==DXGI.Format.R8G8B8A8_UNorm){bgra[at]=raw[at+2];bgra[at+1]=raw[at+1];bgra[at+2]=raw[at];}
            else if(format==DXGI.Format.B8G8R8A8_UNorm)raw.AsSpan(at,3).CopyTo(bgra.AsSpan(at));
            else throw new InvalidDataException("Unsupported PNG conversion.");
            bgra[at+3]=255;
        }
        var bmp=BitmapSource.Create(Width,Height,96,96,PixelFormats.Bgra32,null,bgra,Width*4);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);png.Save(file);
    }
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexStringLower(SHA256.HashData(b));
}
