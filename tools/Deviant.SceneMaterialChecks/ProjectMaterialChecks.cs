using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using D3D=SharpDX.Direct3D11;
using DXGI=SharpDX.DXGI;

internal static class ProjectMaterialChecks
{
    const int Width=512,Height=512;
    static void Require(bool ok,string message){if(!ok)throw new InvalidOperationException(message);}

    // One uncompressed 8x8 RGBA8 DX10 texture. No source pixels leave the process.
    static byte[] Image(byte value,bool srgb)
    {
        var dds=new byte[148+8*8*4];
        void Word(int offset,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(offset,4),v);
        "DDS "u8.CopyTo(dds);Word(4,124);Word(8,0x100f);Word(12,8);Word(16,8);Word(20,32);
        Word(76,32);Word(80,4);"DX10"u8.CopyTo(dds.AsSpan(84));Word(108,0x1000);
        Word(128,srgb?29u:28u);Word(132,3);Word(140,1);
        dds.AsSpan(148).Fill(value);
        return dds;
    }

    public static async Task RunAsync(string indexPath,string projectDirectory,bool ui,bool png)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var token=timeout.Token;
        var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        long charged=2*10465049;
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((name,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0 || Interlocked.Add(ref charged,n)>256L<<20)throw new InvalidOperationException("Archive bound at "+name);
        });
        var path=ArchiveReader.ResolveIndex(indexPath);
        using var index=SourceIdentity.OpenPinned(path);
        Require(RandomAccess.GetLength(index)==10465049,"Index size changed.");
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        Require(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4" &&
            source.IndexStamp.Reliable,"Source changed.");
        var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        var budget=new AssetMemoryBudget(768L<<20);
        ResourceIdentity Id(int ordinal)=>new(source.IndexContentId,ordinal);
        var project=ui?null:MaterialOverrideProject.Create(projectDirectory);
        if(ui)
        {
            Require(!Path.Exists(projectDirectory),"Expected a new fixture directory.");
            Directory.CreateDirectory(projectDirectory);
        }
        try
        {
            await using var pin=ArchiveSourceSession.Acquire(source,budget.Reserve);
            await using var refs=new CatalogReferenceProvider(source,budget);
            await using var catalog=new TextureCatalogSession(source,rev,referenceProvider:refs);
            using var pause=catalog.PauseBackgroundDiscovery();
            await using var textures=new NativeTextureSession(catalog);
            var loader=new NativeModelSession(textures,budget);
            using var service=new AssetViewportService();
            service.SetGpuMaximum(256L<<20);
            using var frames=budget.Reserve(32L<<20,"unshown project texture comparisons");
            foreach(var (cat,container,rig,digest) in new (int,int,uint,string)[]
            {
                (229453,229454,502,"fcf2a9e2df17643e863ecd0008b63e7c9d02e551b44217e0ee1196ef73ad598f"),
                (229093,229094,688,"df57a83bf8e189b1785c965cb88921727d68cced115e75f82226f80da7d115a7"),
                (40895,41096,429,"8fc42f27151e30910564e2c7b01cc52225ec0398c36b207f7241811e5c5790fa"),
                (110970,111071,642,"878fcddfb73e51380a97e3a267cb767eae317989843de6aa997348ed596c52a5")
            })
            {
                using var lease=await NativeContainerLease.OpenMetadataAsync(source,Id(container),budget,token);
                Require(Convert.ToHexStringLower(SHA256.HashData(lease.Directory.RawDirectory))==digest,"Directory mismatch.");
                var skeleton=lease.Directory.FindNative(2013,rig).Single();
                using var references=await refs.ReadAsync(Id(cat),token);
                var desc=new AssetDescriptor(skeleton.Identity,rev,"Characters","Control",null,
                    AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],lease.SourceExtents);
                var binding=new CharacterModelBindingReader().Read(lease,desc,Id(cat),references.Result,
                    new(IncludeAnimationLinks:false),token);
                var lod=binding.Lods.Single(l=>l.LodOrdinal==0);
                Require(lod.Selection!=null && binding.Diagnostic==null && lod.Diagnostic==null &&
                    lod.MeshDataResolution.Status==ReferenceStatus.Unique &&
                    lod.MeshDataResolution.Candidates.Single()==lod.Selection.MeshIdentity,"Missing LOD0.");
                using var sk=await NativeSkeletonBindingSession.FromContainerAsync(lease,binding,rev,token);
                using var retained=sk.AcquireLease();
                using var model=await loader.LoadSnapshotAsync(lease,Id(cat),[lod.Selection!],
                    token:token,maximumPreviewDimension:128,bindRig:retained);
                var mesh=model.Meshes.Values.Single();
                int chosen=cat switch{229453=>4,229093=>1,40895=>2,_=>0};
                bool color=cat!=229453;
                int slot=color?1:0;
                int resource=color?40202:22302;
                var target=mesh.Geometry.Primitives[chosen];
                var key=new MaterialSlotKey(container,mesh.Identity.MemberPath!,mesh.GroupIndex,chosen,slot);
                var proof=await NativeMaterialSlotReader.CaptureAsync(textures,lease,Id(cat),key,token);
                var material=model.Materials[mesh.MaterialsByPrimitive![target.Key]];
                var texture=material.TexturesBySlot[slot];
                Require(proof.TextureResource==resource && texture.SourceIdentity==Id(resource) &&
                    proof.MaterialMember==material.Asset.Identity.MemberPath &&
                    proof.TextureMember==texture.NativeIdentity.MemberPath,"Shared original mismatch.");
                await using var editor=ui?new AssetModelView():null;
                await using var standalone=ui?null:new AssetViewport();
                var view=editor?.Viewport??standalone!;
                view.Width=Width;view.Height=Height;
                view.SetService(service);
                var render=view.Viewport;
                render.ShowCoordinateSystem=false;render.ShowViewCube=false;
                view.Measure(new Size(Width,Height));view.Arrange(new Rect(0,0,Width,Height));view.UpdateLayout();render.ApplyTemplate();
                if(editor!=null)
                {
                    await editor.LoadAsync(model,token);
                    ProjectPanelChecks.Attach(editor,textures);
                }
                else await view.LoadSnapshotAsync(model,token);
                var lo=target.Positions.Aggregate(Vector3.Min);var hi=target.Positions.Aggregate(Vector3.Max);
                var center=(lo+hi)*.5f;var radius=Math.Max((hi-lo).Length(),.01f);
                var distance=radius*2;
                render.Camera=new HelixToolkit.Wpf.SharpDX.PerspectiveCamera
                {
                    Position=new(center.X-(color?0:distance),center.Y,center.Z+distance), LookDirection=new(color?0:distance,0,-distance),
                    UpDirection=new(0,1,0), FieldOfView=35, NearPlaneDistance=.001,FarPlaneDistance=10
                };
                var host=render.RenderHost??throw new InvalidOperationException("Unshown render host missing.");
                try
                {
                    host.IsRendering=true;host.StartD3D(Width,Height);
                    using var device=host.Device!.QueryInterface<DXGI.Device>();
                    using var adapter=device.Adapter;
                    Console.WriteLine($"Unshown {Width}x{Height} adapter {adapter.Description.Description.TrimEnd('\0')}.");
                    byte[] Capture()
                    {
                        token.ThrowIfCancellationRequested();
                        Require(!view.IsLoaded && !view.IsVisible && app.Windows.Count==0,"Visible window.");
                        for(int i=0;i<3;i++){host.InvalidateRender();host.UpdateAndRender();}
                        if(view.LastRenderException!=null)throw view.LastRenderException;
                        return ReadTarget(host,service);
                    }
                    var originalNodes=render.Items.OfType<HelixToolkit.Wpf.SharpDX.InstancingMeshGeometryModel3D>().ToArray();
                    Require(originalNodes.Length==mesh.Geometry.Primitives.Count,"Expected one part per primitive.");
                    // Isolate the actual selected primitive to avoid other geometry occluding
                    // the comparison, then restore visibility and compare the complete model.
                    var full=Capture();
                    var visibility=originalNodes.Select(n=>n.Visibility).ToArray();
                    for(int i=0;i<originalNodes.Length;i++)if(i!=chosen)originalNodes[i].Visibility=Visibility.Collapsed;
                    var original=Capture();
                    Require(Capture().SequenceEqual(original),"Unstable original.");
                    if(editor!=null)
                    {
                        await ProjectPanelChecks.ExerciseAsync(editor,projectDirectory,proof,Image(255,color),
                            Image(0,color),original,Capture,token,png);
                        for(int i=0;i<originalNodes.Length;i++)if(i!=chosen)originalNodes[i].Visibility=visibility[i];
                        Require(full.SequenceEqual(Capture()),"Complete model changed after UI test.");
                        Console.WriteLine($"PASS restored full model {cat} {Convert.ToHexStringLower(SHA256.HashData(full))}.");
                        continue;
                    }
                    var first=project!.Set(proof,Image(255,color),token);
                    project=MaterialOverrideProject.Open(projectDirectory,token);
                    Require(project.Revision==first.Revision,"Project reopen failed.");
                    var role=await view.PreviewMaterialAsync(textures,project,key,token);
                    Require(role==(color?MaterialTextureRole.BaseColor:MaterialTextureRole.Opacity),"Incorrect source role.");
                    var white=Capture();
                    var after=render.Items.OfType<HelixToolkit.Wpf.SharpDX.InstancingMeshGeometryModel3D>().ToArray();
                    Require(after.Length==originalNodes.Length&&after.Select((node,i)=>ReferenceEquals(node,originalNodes[i])!=(i==chosen)).All(x=>x),
                        "Changed a different primitive or reordered the draw list.");
                    project=project.Set(proof,Image(0,color),token);
                    await view.PreviewMaterialAsync(textures,project,key,token);
                    var black=Capture();
                    int bpp=white.Length/(Width*Height),changed=0;
                    for(int i=0;i<white.Length;i+=bpp)
                        if(!white.AsSpan(i,bpp*3/4).SequenceEqual(black.AsSpan(i,bpp*3/4)))changed++;
                    project=project.Undo(token);
                    await view.PreviewMaterialAsync(textures,MaterialOverrideProject.Open(projectDirectory,token),key,token);
                    Require(Capture().SequenceEqual(white),"Undo did not restore the first replacement.");
                    project=project.Undo(token);
                    await view.PreviewMaterialAsync(textures,null,key,token);
                    var back=Capture();
                    static string Hash(byte[] pixels)=>Convert.ToHexStringLower(SHA256.HashData(pixels));
                    Console.WriteLine($"CONTROL {cat} slot {key.Slot} source {proof.TextureResource} {role}, {changed} changed pixels, original/white/black/restored {Hash(original)} {Hash(white)} {Hash(black)} {Hash(back)}, tracked GPU {service.GpuBytes}.");
                    Require(original.SequenceEqual(back)&&ReferenceEquals(material.TexturesBySlot[slot],texture)&&
                        ReferenceEquals(model.Materials[material.Asset.Identity],material),"Original material or pixels changed.");
                    Require(changed>=100,"No substantial RGB render-target difference.");
                    if(cat!=110970)
                    {
                        var sceneKey=key with {Primitive=0,Slot=0};
                        var sceneUse=await NativeMaterialSlotReader.CaptureAsync(textures,lease,Id(cat),sceneKey,token);
                        Require(sceneUse.TextureResource==6760,"Scene-dependent use changed.");
                        try
                        {
                            project=project.Set(sceneUse,Image(255,false),token);
                            await view.PreviewMaterialAsync(textures,project,sceneKey,token);
                            throw new Exception("Scene-dependent slot admitted.");
                        }
                        catch(InvalidDataException e)when(e.Message.Contains("Scene-dependent"))
                        { Console.WriteLine("PASS resource 6760: "+e.Message); }
                        project=project.Undo(token);
                    }
                    if(cat==229453)
                    {
                        try
                        {
                            await view.PreviewMaterialAsync(textures,null,key with { Primitive=3,Slot=1 },token);
                            throw new Exception("Mixed color/opacity slot admitted.");
                        }
                        catch(InvalidDataException e){Console.WriteLine("PASS unsupported slot: "+e.Message);}
                        project=project.Set(proof,"not a texture"u8,token);
                        try
                        {
                            await view.PreviewMaterialAsync(textures,project,key,token);
                            throw new Exception("Malformed texture admitted.");
                        }
                        catch(IOException e){Console.WriteLine("PASS invalid texture: "+e.Message);}
                        project=project.Undo(token);
                        try
                        {
                            await view.PreviewMaterialAsync(textures,project,key,token);
                            throw new Exception("Missing project slot admitted.");
                        }
                        catch(InvalidDataException e){Console.WriteLine("PASS missing slot: "+e.Message);}
                        project=project.Set(proof with { EvidenceSha256=new string('0',64) },Image(255,false),token);
                        try
                        {
                            await view.PreviewMaterialAsync(textures,project,key,token);
                            throw new Exception("Stale native receipt admitted.");
                        }
                        catch(InvalidDataException e)when(e.Message.Contains("binding changed"))
                        { Console.WriteLine("PASS stale source: "+e.Message); }
                        project=project.Undo(token);
                        // Corrupt only a synthetic blob in a fresh, fixture-owned project.
                        var badPath=projectDirectory+"-invalid";
                        var bad=MaterialOverrideProject.Create(badPath).Set(proof,Image(128,false),token);
                        var file=Path.Combine(badPath,bad.Journal.Active().Single().ReplacementSha256+".blob");
                        File.WriteAllBytes(file,Image(127,false));
                        try
                        {
                            await view.PreviewMaterialAsync(textures,bad,key,token);
                            throw new Exception("Tampered replacement admitted.");
                        }
                        catch(InvalidDataException e)when(e.Message.Contains("digest mismatch"))
                        { Console.WriteLine("PASS tampered project asset refused."); }
                        File.Move(file,Path.Combine(badPath,$"pending-{Guid.NewGuid():N}.tmp"));
                        try
                        {
                            await view.PreviewMaterialAsync(textures,bad,key,token);
                            throw new Exception("Missing replacement admitted.");
                        }
                        catch(FileNotFoundException){Console.WriteLine("PASS missing project asset refused.");}
                        try
                        {
                            await view.PreviewMaterialAsync(textures,bad,key,new CancellationToken(true));
                            throw new Exception("Cancellation ignored.");
                        }
                        catch(OperationCanceledException){}
                        Require(Capture().SequenceEqual(original),"Refusal changed original pixels.");
                    }
                    for(int i=0;i<originalNodes.Length;i++)if(i!=chosen)originalNodes[i].Visibility=visibility[i];
                    Require(full.SequenceEqual(Capture()),"Full-model pixels changed after restoration.");
                    Console.WriteLine($"PASS restored complete model {cat} {Hash(full)}.");
                }
                finally{host.EndD3D();}
                await view.UnloadAsync();
            }
        }
        finally
        {
            Console.WriteLine($"Total {charged}, peak {budget.PeakBytes}, final {budget.UsedBytes}.");
            Require(budget.UsedBytes==0,"Leaked memory.");
        }
    }

    internal static byte[] ReadTarget(HelixToolkit.SharpDX.IRenderHost host,AssetViewportService service)
    {
        if(host.RenderContext is null||host.RenderBuffer?.ColorBuffer?.Resource is not D3D.Texture2D target||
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
        if (w!=Width||h!=Height)throw new Exception("Unexpected target dimensions.");
        using var gpu=(IDisposable)typeof(AssetViewportService).GetMethod("ReserveGpu",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service,[size*(desc.SampleDescription.Count>1?2:1),"directed color readback"])!;
        var single=new D3D.Texture2DDescription{Width=w,Height=h,Format=desc.Format,ArraySize=1,MipLevels=1,
            SampleDescription=new(1,0),Usage=D3D.ResourceUsage.Default};
        var dc=device.ImmediateContext; // borrowed, owned by Helix
        using var resolved=desc.SampleDescription.Count>1?new D3D.Texture2D(device,single):null;
        if(resolved!=null)dc.ResolveSubresource(target,0,resolved,0,desc.Format);
        single.Usage=D3D.ResourceUsage.Staging;single.CpuAccessFlags=D3D.CpuAccessFlags.Read;
        using var staging=new D3D.Texture2D(device,single);
        var pixels=new byte[checked((int)size)];
        dc.CopyResource(resolved??target,staging);
        var mapped=dc.MapSubresource(staging,0,D3D.MapMode.Read,D3D.MapFlags.None);
        try
        {
            if(mapped.DataPointer==IntPtr.Zero||mapped.RowPitch<w*bpp)throw new Exception("Invalid mapped texture.");
            for(int y=0;y<h;y++)Marshal.Copy(IntPtr.Add(mapped.DataPointer,y*mapped.RowPitch),pixels,y*w*bpp,w*bpp);
        }
        finally{dc.UnmapSubresource(staging,0);}
        return pixels;
    }
}
