using System.IO;
using System.Reflection;
using System.Windows;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;
using System.Numerics;
using Slot=Deviant.Browser.CinematicSequenceSession.SlotFrame;
using Model=HelixToolkit.Wpf.SharpDX.InstancingMeshGeometryModel3D;

partial class Program
{
    sealed partial class MaterialFixture:ICutscenePreviewSource,ICinematicRigLayoutSource,IDisposable
    {
        public string Name=>"Stored material check";
        public List<CutscenePreviewActor> Actors {get;}=[];
        public IReadOnlyList<CutscenePreviewActor> PreviewActors=>Actors;
        public double KnownStart=>Start;
        public double KnownEnd=>End;
        public double Start=>11.8333330078125;
        public double End=>19.766666015625;
        public bool HasStoredClock=>true;
        public bool HasExperimentalOverlapCandidate=>false;
        public int UnspecifiedEnds=>0;
        public int OmittedStoredRoles=>0;
        public readonly List<Func<double,bool,CancellationToken,(Slot,CinematicRigLayout.Input)>> Samplers=[];
        readonly Stack<IDisposable> retained=new();
        public T Own<T>(T item)where T:IDisposable{retained.Push(item);return item;}
        public void Dispose(){while(retained.TryPop(out var d))d.Dispose();}
        public void ReleaseRigLayout(){}
        CinematicRigLayout.Input[]? current;
        public Task<ICutscenePreviewFrame> SamplePreviewAsync(double elapsed,bool experimental,bool inPlace,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var slots=new Slot?[Actors.Count];
            var inputs=new CinematicRigLayout.Input[Actors.Count];
            try
            {
                for(int i=0;i<slots.Length;i++)(slots[i],inputs[i])=Samplers[i](Start+elapsed,inPlace,token);
                current=inputs;
                return Task.FromResult<ICutscenePreviewFrame>(new CameraFixtureFrame(
                    new DirectedFrame(Start+elapsed,slots),CameraTimeline?.SampleStored(Start+elapsed)));
            }
            catch{foreach(var slot in slots)slot?.Pose.Dispose();throw;}
        }
        public Task<CinematicRigLayout> GetRigLayoutAsync(ICutscenePreviewFrame frame,CancellationToken token)=>
            Task.FromResult(CinematicRigLayout.Project(current!,frame.TimelineSeconds,token));

        static void CheckControlPositions(CutsceneSequencePreviewWindow window)
        {
            var root=(FrameworkElement)window.Content;
            T Field<T>(string name)=>(T)window.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            var status=Field<System.Windows.Controls.TextBlock>("status");
            var material=Field<System.Windows.Controls.TextBlock>("materialStatus");
            var slider=Field<System.Windows.Controls.Slider>("slider");
            var original=(status.Text,material.Text,window.PlaybackButton.Content);
            foreach(var size in new[]{new Size(730,460),new Size(1380,680)})
            {
                Rect Bounds(FrameworkElement item)=>item.TransformToAncestor(root).TransformBounds(new Rect(item.RenderSize));
                (Rect Play,Rect Seek,Rect Toggle) Layout()
                {
                    root.Measure(size);root.Arrange(new Rect(size));root.UpdateLayout();
                    return (Bounds(window.PlaybackButton),Bounds(slider),Bounds(window.NativeMaterialsCheckBox));
                }
                status.Text="At start";material.Text="Preview textures";window.PlaybackButton.Content="Play";
                var shortText=Layout();
                status.Text=string.Join("\n",Enumerable.Repeat("A long stored camera or marker description.",12));
                material.Text=new string('W',380);window.PlaybackButton.Content="Pause";
                var longText=Layout();
                if(shortText!=longText||longText.Play.Width<1||longText.Seek.Height<1||
                    !new Rect(size).Contains(longText.Play)||!new Rect(size).Contains(longText.Seek)||
                    window.IsVisible)throw new InvalidDataException($"Unstable playback controls at {size}: {shortText} / {longText}");
            }
            (status.Text,material.Text,window.PlaybackButton.Content)=original;
            Console.WriteLine("PASS unshown compact and wide Play, seek and material controls remain fixed across marker changes.");
        }

        async Task CheckGuardsAsync(AssetMemoryBudget budget,CancellationToken token)
        {
            using var frame=await SamplePreviewAsync(0,false,false,token);
            var layout=await GetRigLayoutAsync(frame,token);
            var source=Actors[0].Model;
            var mesh=source.Meshes.Values.Single();
            var part=mesh.Geometry.Primitives.First(p=>source.Materials[mesh.MaterialsByPrimitive![p.Key]].Asset.SurfaceGraph?.TextureSlots.Count>0);
            var key=mesh.MaterialsByPrimitive![part.Key];
            var original=source.Materials[key];
            var slot=original.Asset.SurfaceGraph!.TextureSlots[0];
            void Probe(RenderMaterial replacement,bool stale)
            {
                var edited=source.Materials.ToDictionary(p=>p.Key,p=>p.Value);
                edited[key]=replacement;
                using var copy=new RenderAssetSnapshot(source.Revision,source.Meshes,source.Occurrences,edited,source.Region,[],
                    [],source.Coverage,source.SourceExtents,budget);
                var variant=Actors.ToArray();variant[0]=new("Test",copy);
                try
                {
                    using var partial=CinematicMaterialScene.Create(variant,layout,frame.Slots,token);
                    if(stale||partial.PreparedParts>=partial.TotalParts||
                        partial.Snapshot.Meshes[mesh.Key].MaterialsByPrimitive!.ContainsKey(part.Key))
                        throw new Exception("Wrong-source or missing texture admitted.");
                }
                catch(InvalidDataException)when(stale){}
            }
            long initial=budget.UsedBytes;
            var misses=original.TexturesBySlot.ToDictionary(p=>p.Key,p=>p.Value);
            misses.Remove(slot);
            Probe(original with{TexturesBySlot=misses},false);
            misses[slot]=original.TexturesBySlot[slot] with{CatalogIdentity=Actors[1].Model.Meshes.Values.Single().CatalogIdentity};
            Probe(original with{TexturesBySlot=misses},true);
            using(var scene=CinematicMaterialScene.Create(Actors,layout,frame.Slots,token))
            {
                try{scene.Pose(layout,frame.Slots,1,new CancellationToken(true));throw new Exception("Cancelled material pose accepted.");}
                catch(OperationCanceledException){}
                try{scene.Pose(layout,frame.Slots.Reverse().ToArray(),2,token);throw new Exception("Reversed actor pair accepted.");}
                catch(InvalidDataException){}
            }
            // Pressure a separate ledger so the reported peak remains the actual streaming high-water mark.
            var scarce=new AssetMemoryBudget(1024);
            var tiny=Actors.Select(a=>new CutscenePreviewActor(a.Label,new RenderAssetSnapshot(a.Model.Revision,
                a.Model.Meshes,a.Model.Occurrences,a.Model.Materials,a.Model.Region,[],[],a.Model.Coverage,a.Model.SourceExtents,scarce))).ToArray();
            try
            {
                using var attempt=CinematicMaterialScene.Create(tiny,layout,frame.Slots,token);
                throw new Exception("Material budget ignored.");
            }
            catch(ArchiveException e)when(e.Code=="AssetMemoryLimit"){}
            finally{foreach(var copy in tiny)copy.Model.Dispose();}
            if(budget.UsedBytes!=initial)throw new Exception("Candidate material guard leak.");
            Console.WriteLine("PASS missing texture falls back per part; wrong catalog, swapped roles, cancellation and exhausted budget refused.");
        }

        public async Task VerifyAsync(AssetMemoryBudget budget,Func<long> bytes,CancellationToken token)
        {
            long before=bytes(),cpu=budget.UsedBytes;
            await CheckGuardsAsync(budget,token);
            using(var service=new AssetViewportService())
            {
                service.SetGpuMaximum(256L<<20);
                await using var window=new CutsceneSequencePreviewWindow(this,service,token);
                await window.InitializeAsync().WaitAsync(token);
                async Task Toggle(System.Windows.Controls.CheckBox box,bool value)
                {
                    ulong previous=window.PublishedSequence;
                    box.IsChecked=value;
                    while(window.PublishedSequence==previous&&window.LastFailure==null)await Task.Delay(5,token);
                    if(window.LastFailure!=null||window.IsVisible)throw new InvalidDataException(window.LastFailure??"Unexpected visible window.");
                }
                await Toggle(window.SharedRigCheckBox,true);
                await Toggle(window.SolidActorsCheckBox,true);
                await Toggle(window.NativeMaterialsCheckBox,true);
                CheckControlPositions(window);
                var view=(AssetViewport?)typeof(CutsceneSequencePreviewWindow).GetField("materialView",FrameMethods|BindingFlags.Instance)!.GetValue(window)
                    ??throw new InvalidDataException("No native viewport: "+window.MaterialStatus);
                var render=(HelixToolkit.Wpf.SharpDX.Viewport3DX)view.FindName("RenderView");
                var models=render.Items.OfType<Model>().ToArray();
                var originals=models.Select(m=>m.Material).ToArray();
                var tiles=(AssetViewport[])typeof(CutsceneSequencePreviewWindow).GetField("viewports",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
                var tileMaterials=tiles.SelectMany(t=>((HelixToolkit.Wpf.SharpDX.Viewport3DX)t.FindName("RenderView")).Items.OfType<Model>()).Select(m=>m.Material).ToArray();
                if(models.Length!=72||tileMaterials.Length!=72||!originals.Zip(tileMaterials).All(pair=>ReferenceEquals(pair.First,pair.Second)))
                    throw new InvalidDataException("Material instances were not reused from the three existing actor viewports.");
                long comparisons=0;float maximumError=0;
                void VerifyVertices(double time)
                {
                    if(window.PublishedTimelineSeconds!=time||window.PublishedRigLayout is not {} layout)
                        throw new InvalidDataException("Missing material pose.");
                    if(render.Camera is not HelixToolkit.Wpf.SharpDX.OrthographicCamera camera||
                        camera.LookDirection.X!=0||camera.LookDirection.Y!=0||camera.LookDirection.Z>=0)
                        throw new InvalidDataException("The common camera must start level.");
                    double halfWidth=camera.Width*.5,halfHeight=halfWidth*view.ActualHeight/view.ActualWidth;
                    int partIndex=0;
                    for(int i=0;i<Actors.Count;i++)
                    {
                        // Independently skin in place. The production path instead starts with owner-applied vertices.
                        using var plain=Samplers[i](time,true,token).Item1.Pose;
                        foreach(var sourcePart in Actors[i].Model.Meshes.Values.Single().Geometry.Primitives)
                        {
                            var primitive=plain.Primitives[sourcePart.Key];
                            var uploaded=models[partIndex++].Geometry??throw new Exception("No uploaded geometry.");
                            if(uploaded.Positions?.Count!=primitive.Positions.Count)throw new Exception("Wrong actor extent.");
                            for(int j=0;j<primitive.Positions.Count;j++)
                            {
                                if((j&1023)==0)token.ThrowIfCancellationRequested();
                                var expected=Vector3.Transform(primitive.Positions[j],layout.Poses[i].Owner);
                                if(Math.Abs(expected.X-camera.Position.X)>=halfWidth||
                                    Math.Abs(expected.Y-camera.Position.Y)>=halfHeight||
                                    camera.Position.Z-expected.Z<=camera.NearPlaneDistance||
                                    camera.Position.Z-expected.Z>=camera.FarPlaneDistance)
                                    throw new InvalidDataException($"Actor {i} escaped the preview at {time:R}.");
                                float error=Vector3.Distance(expected,uploaded.Positions[j]);
                                if(!float.IsFinite(error)||error>.00015f)throw new Exception($"Wrong posed vertex at {partIndex}/{j}: {error:R}.");
                                maximumError=Math.Max(maximumError,error);comparisons++;
                            }
                        }
                    }
                }
                static Vector3 First(Model m)=>m.Geometry?.Positions?[0]??throw new Exception("Actor vertex missing.");
                var initial=models.Select(First).ToArray();
                long started=bytes();
                // A real viewport input event, raised locally on this unshown control only.
                view.Width=1024;view.Height=260;
                view.Measure(new Size(1024,260));view.Arrange(new Rect(0,0,1024,260));view.UpdateLayout();
                VerifyVertices(Start);
                var manual=render.Camera as HelixToolkit.Wpf.SharpDX.OrthographicCamera
                    ??throw new InvalidDataException("Missing common camera.");
                render.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,120)
                    {RoutedEvent=System.Windows.Input.Mouse.PreviewMouseWheelEvent});
                manual.LookDirection=new(1,-2,-10);
                var direction=manual.LookDirection;
                await window.SeekAsync((End-Start)*.5);
                if(!ReferenceEquals(manual,render.Camera)||manual.LookDirection!=direction)
                    throw new InvalidDataException("Scrubbing overrode manual framing.");
                var reset=(System.Windows.Controls.Button)typeof(CutsceneSequencePreviewWindow)
                    .GetField("levelView",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
                reset.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                VerifyVertices(Start+(End-Start)*.5);
                await window.SeekAsync(0);
                Console.WriteLine("PASS manual camera preserved across seeks, level reset and wide viewport fit.");
                // Exercise the real DX11 render host without creating an HWND or showing a window.
                view.Width=720;view.Height=480;
                render.ShowViewCube=false;render.ShowCoordinateSystem=false;
                view.Measure(new Size(720,480));view.Arrange(new Rect(0,0,720,480));view.UpdateLayout();render.ApplyTemplate();
                var host=render.RenderHost??throw new Exception("No unshown render host.");
                try
                {
                    host.IsRendering=true;host.StartD3D(720,480);
                    ColorWitness Capture()
                    {
                        token.ThrowIfCancellationRequested();
                        if(window.IsVisible||view.IsLoaded||view.IsVisible)throw new Exception("Material proof must remain unshown.");
                        for(int i=0;i<2;i++){host.InvalidateRender();host.UpdateAndRender();}
                        if(view.LastRenderException!=null)throw view.LastRenderException;
                        return ReadTarget(host,service,budget);
                    }
                    VerifyVertices(Start);
                    var original=Capture();
                    var mode=(System.Windows.Controls.ComboBox)view.FindName("InspectionMode");
                    mode.SelectedIndex=5;var ids=Capture();mode.SelectedIndex=0;
                    await window.SeekAsync((End-Start)*.5);
                    VerifyVertices(Start+(End-Start)*.5);
                    var moved=Capture();
                    var changed=models.Where((m,i)=>First(m)!=initial[i]).Count();
                    if(changed==0)throw new InvalidDataException("No posed material motion.");
                    foreach(double offset in new[]{(End-Start)*.25,(End-Start)*.75,End-Start-.001})
                    {
                        await window.SeekAsync(offset);
                        VerifyVertices(Start+offset);
                    }
                    var late=Capture();
                    if(late.Pixels==0||late.ColorHash==moved.ColorHash)throw new InvalidDataException("Late pose missing.");
                    Console.WriteLine($"PASS five material samples including last millisecond, all actors inside the level camera. Late pixels {late.Pixels}.");
                    await window.SeekAsync(0);
                    VerifyVertices(Start);
                    var back=Capture();
                    Console.WriteLine($"Unshown DX11 initial/ID/midpoint/restored pixels {original.Pixels}/{ids.Pixels}/{moved.Pixels}/{back.Pixels}, color hashes {original.ColorHash}/{ids.ColorHash}/{moved.ColorHash}/{back.ColorHash}.");
                    if(original.Stamp>=ids.Stamp||ids.Stamp>=moved.Stamp||moved.Stamp>=back.Stamp||
                        !models.Select(First).SequenceEqual(initial)||original.ColorHash!=back.ColorHash||
                        original.ColorHash==ids.ColorHash||moved.ColorHash==original.ColorHash||
                        !models.Select(m=>m.Material).Zip(originals).All(p=>ReferenceEquals(p.First,p.Second))||bytes()!=started)
                        throw new InvalidDataException("Backward pose, material lifetime, render target or archive I/O changed.");
                    Console.WriteLine($"PASS native preparation, {changed}/{models.Length} moving parts, {comparisons} vertex checks (max {maximumError:R}), same materials across tiles and seeks. {window.MaterialStatus} GPU tracked {service.GpuBytes}, startup reads {started-before}.");
                    await CheckCameraPublication(window,render,Capture,original,token);
                    if(bytes()!=started)throw new InvalidDataException("Camera playback caused archive reads.");
                }
                finally{host.EndD3D();}
                await Toggle(window.NativeMaterialsCheckBox,false);
                if(window.PublishedMeshVertices!=133786||view.HasVisibleGeometry)throw new InvalidDataException("Material switch-off did not restore colors.");
                await CheckMeshCamera(window);
            }
            if(budget.UsedBytes!=cpu)throw new InvalidDataException($"Material view leaked {budget.UsedBytes-cpu} bytes.");
        }
    }

    // Opt-in: only the pinned first-detail models. No general registry or texture catalog discovery.
    static async Task CheckActorMaterialsAsync(string path)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token=timeout.Token;
        long total=0;
        void Charge(string kind,long n)
        {
            token.ThrowIfCancellationRequested();
            if(n<0||Interlocked.Add(ref total,n)>256L<<20)throw new InvalidDataException("Actor material cap at "+kind);
        }
        using var gate=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(Charge);
        path=ArchiveReader.ResolveIndex(path);
        if(new FileInfo(path).Length!=10465049)throw new InvalidDataException("Index size changed.");
        Charge("Index",2L*10465049);
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||!source.IndexStamp.Reliable)
            throw new InvalidDataException("Index changed.");
        var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        ResourceIdentity Id(int ordinal)=>new(source.IndexContentId,ordinal);
        var budget=new AssetMemoryBudget(768L<<20);
        try
        {
            await using var pin=ArchiveSourceSession.Acquire(source,budget.Reserve);
            await using var refs=new CatalogReferenceProvider(source,budget);
            await using var catalog=new TextureCatalogSession(source,rev,referenceProvider:refs);
            using var paused=catalog.PauseBackgroundDiscovery();
            await using var textures=new NativeTextureSession(catalog);
            var loader=new NativeModelSession(textures,budget);
            using var fixture=new MaterialFixture();
            var boundActors=new Dictionary<uint,(CharacterModelBindingResult Binding,CutscenePreviewActor Actor)>();
            var row=source.Records[232613];
            if(row is not {Type:4288,Id:16453,StoredSize:102333})throw new InvalidDataException("Wrong script.");
            var bytes=await pin.Session.ReadAsync(Id(232613),0,102333,token);
            var doc=new MovieTimelineReader().DecodePrefix(4288,bytes,16919,60241,token);
            if(!doc.Complete||doc.ListSha256!="4983157d7a07eec34cedf84a10d2a209addd108df5a80c47503527d3d1a69dd6")throw new InvalidDataException("List revision changed.");
            var second=await pin.Session.ReadAsync(Id(39431),0,44650,token);
            if(RootHash(second)!="fdd8f5996979f20eab6c3df157e5659b86898ed84ea0d2e164ab0cd1542e67ea")
                throw new InvalidDataException("Second camera control changed.");
            var cameraOnly=new MovieTimelineReader().DecodePrefix(4288,bytes,60334,61075,token);
            if(!cameraOnly.Complete||cameraOnly.ListSha256!="4446afb3ea83d183b1a321be3f4128005df6e1a8f623433abe2c1147ebbd39cc")
                throw new InvalidDataException("Absolute camera control changed.");
            fixture.PrepareCameraChecks(doc,cameraOnly,new MovieTimelineReader().DecodeActionFromSnapshot(4288,second,3699,token),budget,token);
            var proof=MovieAddressEvidenceReader.Read(bytes,row,Id(232613),rev,
                new(row.VolumeName,row.Offset,row.StoredSize,"75e332e1cdffdc81d5a36cc1d48dde04626603a3c5c992fc456e8bec166ec71b"),
                [58598,59320,59679],token);
            async Task<MovieAddressEvidence> Control(int ordinal,uint id,int length,string hash,int[] offsets)
            {
                var record=source.Records[ordinal];
                if(record.Type!=4288||record.Id!=id||record.StoredSize!=length)throw new InvalidDataException("Control script changed.");
                return MovieAddressEvidenceReader.Read(await pin.Session.ReadAsync(Id(ordinal),0,length,token),record,Id(ordinal),rev,
                    new(record.VolumeName,record.Offset,length,hash),offsets,token);
            }
            var car=await Control(232195,15769,328682,"76979aee2cbc283756ba75223276003c34fa266d05a5841660cef7e5bf0268a4",[19280,20350,20713]);
            var item=await Control(129357,11631,3934,"bf93aab8f559b4271744a1f568477ac4087daf0936945e0c2af22644c42d2ccb",[357,731]);
            if(car.Actions[0].Keys.Secondary!=car.Actions[1].Keys.Primary||car.Actions[0].RelativeTo.Kind!=MovieRelativeTargetKind.DirectObject||
                car.Actions[1].RelativeTo.Address==null||car.Actions[2].RelativeTo.Kind!=MovieRelativeTargetKind.Null||
                item.Actions[1].Keys.Secondary!=item.Actions[0].Keys.Primary||item.Actions[1].RelativeTo.Kind!=MovieRelativeTargetKind.DirectObject)
                throw new InvalidDataException("Moving reference controls changed.");
            Console.WriteLine("PASS car and broom scripts: moving references are not admitted as fixed actor addresses.");
            foreach(var (label,cat,catalogId,container,rigId,digest) in new (string,int,uint,int,uint,string)[]{
                ("Car",229301,1613,229402,779,"8e667b6665060a60de55503d3e34ba41e62037b1df7ce95a2100b7a622bd081f"),
                ("Alice",177407,1250,177508,356,"0eb04814c823e6619133bb7669ee7686e737cf2d8cdd8bf267f6145c2280fefa"),
                ("Luther",229453,1750,229454,502,"fcf2a9e2df17643e863ecd0008b63e7c9d02e551b44217e0ee1196ef73ad598f"),
                ("Kara",229093,819,229094,688,"df57a83bf8e189b1785c965cb88921727d68cced115e75f82226f80da7d115a7")})
            {
                token.ThrowIfCancellationRequested();long before=total;
                if(source.Records[cat] is not {Type:3,StoredSize:>0 and <65536} r||r.Id!=catalogId||
                    source.Records[container].Type!=29)throw new InvalidDataException("Unqualified catalog.");
                using var lease=await NativeContainerLease.OpenMetadataAsync(source,Id(container),budget,token);
                if(RootHash(lease.Directory.RawDirectory)!=digest)throw new InvalidDataException("Model directory changed.");
                var skeleton=lease.Directory.FindNative(2013,rigId).Single();
                using var catalogRows=await refs.ReadAsync(Id(cat),token);
                var descriptor=new AssetDescriptor(skeleton.Identity,rev,"Characters",label,null,
                    AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],lease.SourceExtents);
                var binding=new CharacterModelBindingReader().Read(lease,descriptor,Id(cat),catalogRows.Result,
                    new(IncludeAnimationLinks:false),token);
                if(binding.Diagnostic!=null||binding.SelectedIdentity!=skeleton.Identity||binding.CatalogIdentity!=Id(cat))
                    throw new InvalidDataException(binding.Diagnostic??"Model source mismatch.");
                var lod=binding.Lods.First(x=>x.Selection!=null&&x.Diagnostic==null);
                if(lod.LodOrdinal!=0||lod.MeshDataResolution.Status!=ReferenceStatus.Unique||
                    lod.MeshDataResolution.Candidates.Single()!=lod.Selection!.MeshIdentity)throw new InvalidDataException("Not exact LOD0.");
                using var session=await NativeSkeletonBindingSession.FromContainerAsync(lease,binding,rev,token);
                using var rig=session.AcquireLease();
                var model=fixture.Own(await loader.LoadSnapshotAsync(lease,Id(cat),[lod.Selection!],token:token,maximumPreviewDimension:128,bindRig:rig));
                var mesh=model.Meshes.Values.Single();
                var data=mesh.SkinSourceMetadata??throw new InvalidDataException("Missing native mesh.");
                var resolver=new NativeReferenceResolver(lease.Directory);
                var parts=data.Groups[mesh.GroupIndex].Parts;
                int matched=0,complete=0,color=0,uv=0;
                for(int i=0;i<parts.Count;i++)
                {
                    var primitive=mesh.Geometry.Primitives[i];
                    var resolved=resolver.Resolve(parts[i].Material);
                    if(resolved.Status!=ReferenceStatus.Unique)continue;
                    var id=resolved.Candidates.Single();
                    if(mesh.MaterialsByPrimitive?[primitive.Key]!=id||!model.Materials.TryGetValue(id,out var material)||
                        material.Asset.Identity!=id||material.Asset.Revision!=rev)throw new InvalidDataException("Material source mismatch.");
                    matched++;
                    if(material.PreparationComplete)complete++;
                    foreach(var (slot,texture) in material.TexturesBySlot)
                    {
                        var native=resolver.Resolve(material.Asset.References[slot]);
                        if(native.Status!=ReferenceStatus.Unique||native.Candidates.Single()!=texture.NativeIdentity||
                            texture.CatalogIdentity!=Id(cat)||texture.Surface.Revision!=rev||texture.Surface.Identity!=texture.NativeIdentity)
                            throw new InvalidDataException("Texture slot source mismatch.");
                    }
                    if(material.Asset.SurfaceGraph?.BaseColor is {} graph)
                    {
                        var nodes=MaterialExpressionGraph.GetPostOrder(graph,token:token);
                        if(!nodes.Any(n=>n.Operation==MaterialExpressionOperation.TextureSample))continue;
                        color++;
                        if(nodes.All(n=>n.Input is null or >=MaterialInput.Uv0 and <=MaterialInput.Uv3))uv++;
                    }
                }
                var surfaces=model.Materials.Values.SelectMany(m=>m.TexturesBySlot.Values).DistinctBy(t=>t.NativeIdentity).ToArray();
                Console.WriteLine($"{label} {mesh.Identity.MemberPath} group {mesh.GroupIndex}: parts={parts.Count} exact={matched} complete={complete} colorGraphs={color} uvOnly={uv} materials={model.Materials.Count} textures={surfaces.Length} rgba={surfaces.Count(x=>x.Surface.HasRgba8)} dds={surfaces.Count(x=>x.Surface.EncodedDds!=null)} bytes={total-before} issues={string.Join(',',model.Issues.GroupBy(i=>i.Code).Select(g=>g.Key+"="+g.Count()))}");
                pin.Session.EnsureCurrent();lease.EnsureUnchanged();rig.EnsureUnchanged();
                if(matched!=parts.Count||color==0||surfaces.Length==0)throw new InvalidDataException("No material witness.");
                if(rigId==779){model.Dispose();continue;}
                var (actionIndex,clipIndex,sha)=rigId switch{
                    356=>(83,232627,"b691cf5ddc835f52408e0dad53f6b593e5fae49e5b0f73339a535e8c6d4e5040"),
                    502=>(84,232621,"be8fc8c84aea5566a9403385f1b83edc7734d5fc0ebe307eb55f6676cc767134"),
                    688=>(81,232623,"ca0007e6cc6b44b0aadf0e11ae3570aa36d24d002c5f6e9149f2992038298556"),
                    _=>throw new Exception("Unqualified actor.")};
                var action=doc.Actions[actionIndex];var receipt=proof.Actions.Single(a=>a.StartOffset==action.StartOffset);
                var clip=fixture.Own(await CompatibleArchiveClipSession.OpenAsync(source,binding,mesh,
                    new(clipIndex,receipt.Clip.Id,TopLevelInline:true,InlineSha256:sha),budget,token));
                var spec=AuthoredCinematicSegmentSpec.FromAction(action)!;
                var segment=spec.Bind(clip.Binding.Timing)??throw new InvalidDataException("Trim mismatch.");
                var makePose=typeof(CompatibleArchiveClipSession).GetMethod("CreateIsolatedFrame",BindingFlags.Instance|BindingFlags.NonPublic)!
                    .CreateDelegate<Func<float,CancellationToken,bool,ModelAnimationFrame>>(clip);
                fixture.Actors.Add(new(label,model));
                boundActors.Add(rigId,(binding,fixture.Actors[^1]));
                fixture.Samplers.Add((time,inPlace,ct)=>{
                    float seconds=segment.SourceSeconds(time-segment.TimelineStart);
                    return (new Slot(actionIndex,seconds,makePose(seconds,ct,inPlace),clip.Descriptor.Identity),
                        new CinematicRigLayout.Input(receipt,action.AnimationPlaybackProfile!,spec,clip.Binding,seconds,actionIndex));
                });
            }
            await fixture.VerifyAsync(budget,()=>total,token);
            await CheckAbsolutePlacementAsync(source,pin.Session,boundActors,budget,token);
        }
        finally
        {
            Console.WriteLine($"Actor materials charged {total}, peak memory {budget.PeakBytes}, final {budget.UsedBytes}.");
            if(budget.UsedBytes!=0)throw new Exception("Actor material reservation leak.");
        }
    }
}
