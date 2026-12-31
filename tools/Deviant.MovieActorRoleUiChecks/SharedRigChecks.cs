using System.IO;
using System.Numerics;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Deviant.Formats.Models;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;

partial class Program
{
    static void CheckRigTransform()
    {
        MovieAddressNumber N(float n)=>new(n,QdPropertyNumberEncoding.Float32,BitConverter.SingleToUInt32Bits(n),0);
        var address=new MovieStoredAddress(1,0,0,0,new(N(10),N(20),N(0),null,0),new(N(0),N(0),N(90),0),
            new(null,null,null,null,0)){LiteralTransformOnly=true};
        var a=CinematicRigLayout.StandaloneAddress(address);
        var owner=Matrix4x4.CreateTranslation(2,0,0);
        void Expect(Matrix4x4 m,Vector3 expected)
        {
            if(Vector3.Distance(Vector3.Transform(new Vector3(1,2,0),m),expected)>.00001f)throw new Exception("Wrong row-vector transform.");
        }
        Expect(owner*a,new(8,23,0));Expect(a*owner,new(10,21,0));Expect(a,new(8,21,0));Expect(owner*owner*a,new(8,25,0));
        var angles=address with{Rotation=new(N(17),N(23),N(41),0)};
        float radians=MathF.PI/180;
        var expected=Matrix4x4.CreateRotationZ(41*radians)*Matrix4x4.CreateRotationX(23*radians)*
            Matrix4x4.CreateRotationY(17*radians)*Matrix4x4.CreateTranslation(10,20,0);
        Expect(CinematicRigLayout.StandaloneAddress(angles),Vector3.Transform(new Vector3(1,2,0),expected));
        foreach(var bad in new[]{address with{LiteralTransformOnly=false},address with{Scale=new(N(1),null,null,null,0)},
            address with{Rotation=new(N(float.NaN),N(1),N(1),0)}})
        {
            try{CinematicRigLayout.StandaloneAddress(bad);throw new Exception("Unsupported address accepted.");}
            catch(InvalidDataException){}
        }
    }

    // Geometry is acquired only by the separate opt-in --shared-mesh fixture.
    static async Task<CinematicRigLayout> CheckPinnedRigAsync(string path,string[]? meshDigests=null)
    {
        bool loadMeshes=meshDigests is {Length:3};
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(loadMeshes?120:60));
        var token=timeout.Token;
        long total=0;
        void Charge(string kind,long bytes)
        {
            token.ThrowIfCancellationRequested();
            if(bytes<0||Interlocked.Add(ref total,bytes)>(loadMeshes?128L:64L)<<20)throw new InvalidDataException("Shared rig read limit at "+kind);
        }
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(Charge);
        path=ArchiveReader.ResolveIndex(path);
        if(new FileInfo(path).Length!=10465049)throw new InvalidDataException("Unexpected index.");
        Charge("Index",2L*10465049);
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||!source.IndexStamp.Reliable)
            throw new InvalidDataException("Index changed.");
        ResourceIdentity Id(int ordinal)=>new(source.IndexContentId,ordinal);
        var budget=new AssetMemoryBudget((meshDigests==null?256L:512L)<<20);
        try
        {
            await using var lease=ArchiveSourceSession.Acquire(source,budget.Reserve);
            using var meshTest=meshDigests==null?null:new MeshProof(meshDigests,budget);
            using var scratch=budget.Reserve(80L<<20,"directed shared rig");
            var row=source.Records[232613];
            if(row is not {Type:4288,Id:16453,StoredSize:102333})throw new InvalidDataException("Script identity.");
            var script=await lease.Session.ReadAsync(Id(232613),0,102333,token);
            var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
            var doc=new MovieTimelineReader().DecodePrefix(4288,script,16919,60241,token);
            if(!doc.Complete||doc.ListSha256!="4983157d7a07eec34cedf84a10d2a209addd108df5a80c47503527d3d1a69dd6")throw new InvalidDataException("List changed.");
            var report=MovieAddressEvidenceReader.Read(script,row,Id(232613),rev,
                new(row.VolumeName,row.Offset,row.StoredSize,"75e332e1cdffdc81d5a36cc1d48dde04626603a3c5c992fc456e8bec166ec71b"),
                doc.Actions.Where(x=>x.AnimationReference!=null).Select(x=>x.StartOffset).ToArray(),token);
            // The parsed QD graph retires here. Only the compact actions and rig reference tables survive.
            scratch.ReduceTo(24L<<20);
            async Task<NativeAnimationRigBinding> Bind(int ordinal,uint id,uint rigId,string hash,NativeInlineAnimationClipSession clip)
            {
                if(source.Records[ordinal] is not {Type:29} r||r.Id!=id)throw new InvalidDataException("Rig container changed.");
                using var lease=await NativeContainerLease.OpenMetadataAsync(source,Id(ordinal),budget,token);
                if(!lease.IsMetadataOnly||RootHash(lease.Directory.RawDirectory)!=hash)throw new InvalidDataException("Directory mismatch.");
                var skeleton=lease.Directory.FindNative(2013,rigId).Single();
                if(!new SceneEntityReader().TryRead(skeleton,out var entity,out var error,token)||entity==null||
                    !new NativeSkeletonReader().TryRead(skeleton,entity,out var sk,out error,token)||sk==null)
                    throw new InvalidDataException(error);
                var array=lease.Directory.FindNative(2138,rigId).Single();
                var prefix=new NativeNodeArrayReader().Read(array,rev,lease.SourceExtents,token:token);
                var nodes=new NativeNodeArrayBodyReader().Read(prefix,token:token).Value??throw new InvalidDataException("Node array unavailable.");
                if(!new NativeSkeletonNodeArrayBindingReader().TryRead(sk,rev,nodes,out var rig,out error,token)||rig==null)throw new InvalidDataException(error);
                var globals=typeof(CompatibleArchiveClipSession).GetMethod("BuildReferenceGlobals",BindingFlags.NonPublic|BindingFlags.Static)!
                    .CreateDelegate<Func<NativeNodeArrayBodyDocument,CancellationToken,Matrix4x4[]>>()(nodes,token);
                var reference=NativeAnimationReferencePose.Create(nodes,globals,token:token);
                var binding=new NativeAnimationRigBinding(rig,clip.Samples,clip.Identity,rev,reference);
                if(meshTest!=null)await meshTest.AdmitAsync(lease,binding,rigId,token);
                return binding;
            }
            using var alice=await NativeInlineAnimationClipSession.OpenAsync(source,Id(232627),28535,budget,
                "b691cf5ddc835f52408e0dad53f6b593e5fae49e5b0f73339a535e8c6d4e5040",token);
            using var luther=await NativeInlineAnimationClipSession.OpenAsync(source,Id(232621),28532,budget,
                "be8fc8c84aea5566a9403385f1b83edc7734d5fc0ebe307eb55f6676cc767134",token);
            using var kara=await NativeInlineAnimationClipSession.OpenAsync(source,Id(232623),28533,budget,
                "ca0007e6cc6b44b0aadf0e11ae3570aa36d24d002c5f6e9149f2992038298556",token);
            var a=await Bind(177508,2724,356,"0eb04814c823e6619133bb7669ee7686e737cf2d8cdd8bf267f6145c2280fefa",alice);
            var b=await Bind(229454,3773,502,"fcf2a9e2df17643e863ecd0008b63e7c9d02e551b44217e0ee1196ef73ad598f",luther);
            var c=await Bind(229094,1737,688,"df57a83bf8e189b1785c965cb88921727d68cced115e75f82226f80da7d115a7",kara);
            if(a.TranslationScale!=1||b.TranslationScale!=1||MathF.Abs(c.TranslationScale-.9999737f)>1e-6f)
                throw new Exception("Stored height ratios changed.");
            var start=doc.Actions[83].PhysicalTiming.StartSeconds!.Value;
            var end=doc.Actions[83].PhysicalTiming.EndSeconds!.Value;
            CinematicRigLayout.Input Input(int index,NativeAnimationRigBinding binding,double t)
            {
                var raw=doc.Actions[index];var spec=AuthoredCinematicSegmentSpec.FromAction(raw)!;
                var entry=report.Actions.Single(e=>e.StartOffset==raw.StartOffset);
                if(raw.AnimationReference?.Id!=(binding==a?28535u:binding==b?28532u:28533u)||
                    raw.StoredAliasKeys?.Primary!=(binding==a?0x66C13C05F53E1BD0UL:binding==b?0x8005BFC839F67632UL:0xE24E912719812319UL))
                    throw new Exception("Actor differs.");
                return new(entry,raw.AnimationPlaybackProfile!,spec,binding,spec.Bind(binding.Timing)!.SourceSeconds(t-spec.Clock.StartSeconds!.Value),index);
            }
            int checkedJoints=0;
            CinematicRigLayout Sample(double t)
            {
                var inputs=new[]{Input(83,a,t),Input(84,b,t),Input(81,c,t)};
                var layout=CinematicRigLayout.Project(inputs,t,token);
                if(layout.AddressId!=0x5D3B822D4E4592CE||layout.Poses[0].Joints.Count!=492||layout.Poses[1].Joints.Count!=400||layout.Poses[2].Joints.Count!=435)
                    throw new Exception("Stored actor identity mismatch.");
                var anchor=Matrix4x4.CreateRotationZ(5.7747126e-5f*MathF.PI/180)*Matrix4x4.CreateRotationX(3.863002e-5f*MathF.PI/180)*
                    Matrix4x4.CreateRotationY(-9.472123f*MathF.PI/180)*Matrix4x4.CreateTranslation(-20.835447f,.1087358f,-171.247f);
                for(int i=0;i<inputs.Length;i++)
                {
                    var direct=inputs[i].Binding.GlobalPose(inputs[i].Seconds,false,token);
                    var correction=Vector3.Zero;
                    if(i==2)
                    {
                        // Independent correction in address coordinates, using the stored raw translations.
                        var initial=kara.Samples.RawSample(0,0).Translation;
                        var delta=kara.Samples.Sample(inputs[i].Seconds,0).Translation-initial;
                        correction=Vector3.TransformNormal(new Vector3(delta.X,delta.Y,delta.Z),anchor)*(.84944516f/.8494675f-1);
                    }
                    for(int j=0;j<direct.Length;j++)
                    {
                        if(Vector3.Distance((direct[j]*anchor).Translation+correction,layout.Poses[i].Joints[j])>.0001f)throw new Exception("Joint layout mismatch.");
                        checkedJoints++;
                    }
                }
                return layout;
            }
            var first=Sample(start);var middle=Sample((start+end)/2);Sample(Math.BitDecrement(end));var back=Sample(start);
            for(int i=0;i<3;i++)
                if(!first.Poses[i].Joints.SequenceEqual(back.Poses[i].Joints)||first.Poses[i].Owner==middle.Poses[i].Owner)throw new Exception("Stale seek.");
            var original=Input(83,a,start);var other=Input(84,b,start);
            foreach(var refused in new[]{original with{Seconds=0},original with{Profile=original.Profile with{Absolute=1}},
                original with{Action=report.Actions.Single(x=>x.StartOffset==58956)},original with{Action=report.Actions.Single(x=>x.StartOffset==50123)}})
            {
                try{CinematicRigLayout.Project([refused,other],start,token);throw new Exception("Unsupported occurrence accepted.");}
                catch(InvalidDataException){}
            }
            if(loadMeshes)
            {
                long before=total;
                await meshTest!.CheckAsync(t=>[Input(83,a,t),Input(84,b,t),Input(81,c,t)],start,end,token);
                if(total!=before)throw new Exception("Unexpected archive reads while drawing.");
            }
            lease.Session.EnsureCurrent();alice.EnsureUnchanged();luther.EnsureUnchanged();kara.EnsureUnchanged();
            Console.WriteLine($"PASS actions 81/83/84 at {start:R}..{end:R}, {checkedJoints} joint comparisons and negative controls.");
            return first;
        }
        finally
        {
            Console.WriteLine($"Shared rig read {total}, peak {budget.PeakBytes}, retained {budget.UsedBytes}.");
            if(budget.UsedBytes!=0)throw new Exception("Shared rig reservation leaked.");
        }
    }

    static void CheckRigDrawing(CinematicRigLayout layout)
    {
        var canvas=new CinematicRigCanvas(["Alice","Luther","Kara"]);
        canvas.Present(layout);
        canvas.Measure(new Size(840,480));canvas.Arrange(new Rect(0,0,840,480));canvas.UpdateLayout();
        var result=new RenderTargetBitmap(840,480,96,96,PixelFormats.Pbgra32);
        result.Render(canvas);var pixels=new byte[840*480*4];result.CopyPixels(pixels,840*4,0);
        int blue=0,orange=0,purple=0;
        for(int i=840*4*40;i<840*4*440;i+=4)
        {
            int b=pixels[i],g=pixels[i+1],r=pixels[i+2];
            if(b>120&&b-r>60&&g>r)blue++;
            if(r>120&&r-b>60)orange++;
            if(b>120&&b-r>20&&r-g>15)purple++;
        }
        if(blue<30||orange<30||purple<30)throw new Exception($"Missing actor drawing {blue}/{orange}/{purple}.");
        Console.WriteLine($"PASS unshown WPF projection {blue} blue, {orange} orange, {purple} purple pixels outside the labels.");
    }
}
