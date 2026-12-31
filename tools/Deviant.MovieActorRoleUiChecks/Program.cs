using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.ComponentModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Deviant.Formats.Narrative;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;
using Deviant.Formats.Animation;
using System.Buffers.Binary;
using Deviant.Export.Models;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;
using OverlayPose = Deviant.Browser.NativeAnimationRigBinding.ExperimentalReferenceOverlay;
using Slot = Deviant.Browser.CinematicSequenceSession.SlotFrame;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using D3D = SharpDX.Direct3D11;
using DXGI = SharpDX.DXGI;
partial class Program
{
 const System.Reflection.BindingFlags FrameMethods=System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic;
 static readonly Func<GeometryAsset,FbxSkeletonExportInput,NativeAnimationRigBinding,IReadOnlyDictionary<int,string>,float,bool,AssetMemoryBudget,CancellationToken,bool,ModelAnimationFrame>
    StrictFrame=typeof(ModelAnimationFrame).GetMethod("CreateIsolated",FrameMethods)!.CreateDelegate<Func<GeometryAsset,FbxSkeletonExportInput,
        NativeAnimationRigBinding,IReadOnlyDictionary<int,string>,float,bool,AssetMemoryBudget,CancellationToken,bool,ModelAnimationFrame>>();
 static readonly Func<GeometryAsset,FbxSkeletonExportInput,NativeAnimationRigBinding,IReadOnlyDictionary<int,string>,OverlayPose,AssetMemoryBudget,CancellationToken,bool,ModelAnimationFrame>
    OverlayFrame=typeof(ModelAnimationFrame).GetMethod("CreateExperimental",FrameMethods)!.CreateDelegate<Func<GeometryAsset,FbxSkeletonExportInput,
        NativeAnimationRigBinding,IReadOnlyDictionary<int,string>,OverlayPose,AssetMemoryBudget,CancellationToken,bool,ModelAnimationFrame>>();

 // Directed fixture only. The strict archive source and isolated production frame factories
 // are real. No cinematic registry, inferred performer assignment, materials or renderer.
 sealed record RootClip(int Ordinal,uint NativeId,int Bytes,string Sha);
 sealed record RootActor(string Name,ulong Role,int Catalog,uint CatalogId,int Container,uint ModelId,
    uint RigId,string SkeletonPath,int JointCount,string DirectoryHash,RootClip Primary,RootClip Secondary,
    (int First,int Second)[] Pairs);

 static string RootHash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

 static async Task CheckFunFairStoredRootAsync(string[] args)
 {
    bool gpu=args is [_, "--funfair-stored-root-gpu", "b1873f4779df8e91e5e0dcbe5dbf0fab27d45811928a2e5c6b793b60210ee717",
        "0fb38bad8fba235b1cadc9cb5054d660d271efa5fb9fd1dbe8800be04d2434eb"];
    bool plan=args is [_, "--funfair-stored-root", "--metadata"];
    if(!plan && !gpu && (args is not [_, "--funfair-stored-root", {Length:64}, {Length:64}] ||
        args.Skip(2).Any(hash=>!hash.All(Uri.IsHexDigit))))
        throw new ArgumentException("Use <index> --funfair-stored-root --metadata, then replace --metadata with both reviewed mesh digests.");
    RootActor[] actors=[
        new("Alice",0x66C13C05F53E1BD0,177407,1250,177508,2724,356,"dc-object/269/2013/356",492,
            "0eb04814c823e6619133bb7669ee7686e737cf2d8cdd8bf267f6145c2280fefa",
            new(232627,28535,57434,"b691cf5ddc835f52408e0dad53f6b593e5fae49e5b0f73339a535e8c6d4e5040"),
            new(232629,40797,736204,"284ad4bee1b366605a6374439a358e82c7671304cd02d9e05c9a2cab33bf2d94"),
            [(33,35),(53,55),(66,68)]),
        new("Luther",0x8005BFC839F67632,229453,1750,229454,3773,502,"dc-object/180/2013/502",400,
            "fcf2a9e2df17643e863ecd0008b63e7c9d02e551b44217e0ee1196ef73ad598f",
            new(232621,28532,57986,"be8fc8c84aea5566a9403385f1b83edc7734d5fc0ebe307eb55f6676cc767134"),
            new(205303,37156,259212,"974fd118abe8983e8f329fd464e299c0ba57beb014530d45f864b13f7079fcfc"),
            [(67,69)])];
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(plan?90:180));
    var token=deadline.Token;
    long limit=(plan?64L:512L)*1024*1024,read=0,projected=0;
    var budget=new AssetMemoryBudget(512L*1024*1024);
    var gate=new object();
    void Admit(string stage,long n)
    {
        lock(gate)
        {
            token.ThrowIfCancellationRequested();
            if(n<0||n>limit-read)throw new InvalidDataException($"FunFair read cap at {stage}, {read}+{n}/{limit}.");
            read+=n;
        }
    }
    using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(Admit);
    var path=ArchiveReader.ResolveIndex(args[0]);
    if(new FileInfo(path).Length!=10465049)throw new InvalidDataException("Unexpected index length.");
    Admit("IndexOpen",2L*10465049);
    var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
    if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||!source.IndexStamp.Reliable)
        throw new InvalidDataException("Unexpected archive index.");
    ResourceIdentity Id(int ordinal)=>new(source.IndexContentId,ordinal);
    void Pin(int ordinal,uint type,uint id,long? bytes=null)
    {
        var row=source.Records[ordinal];
        if(row.Ordinal!=ordinal||row.Type!=type||row.Id!=id||row.Validity!=Deviant.Core.ResourceValidity.Valid||
            bytes is {} length&&length!=row.StoredSize||source.Records.Count(r=>r.Type==type&&r.Id==id)!=1)
            throw new InvalidDataException($"Ambiguous or changed resource {ordinal}.");
    }
    Pin(232613,4288,16453,102333);
    foreach(var p in actors)
    {
        Pin(p.Catalog,3,p.CatalogId);Pin(p.Container,29,p.ModelId);
        if(source.Records[p.Catalog].StoredSize is <36 or >36884)throw new InvalidDataException("Catalog outside directed bounds.");
        foreach(var clip in new[]{p.Primary,p.Secondary})Pin(clip.Ordinal,2033,clip.NativeId,clip.Bytes);
    }
    int witnesses=0;
    try
    {
        using var shared=ArchiveSourceSession.Acquire(source,budget.Reserve);
        await using var provider=new CatalogReferenceProvider(source,budget);
        var resolver=new ArchiveResourceResolver(source);
        using var actionMemory=budget.Reserve(18L*1024*1024,"directed FunFair script");
        var script=await resolver.ReadAsync(Id(232613),0,102333,token);
        if(RootHash(script)!="75e332e1cdffdc81d5a36cc1d48dde04626603a3c5c992fc456e8bec166ec71b")
            throw new InvalidDataException("Script digest differs.");
        var doc=new MovieTimelineReader().DecodePrefix(4288,script,16919,60241,token);
        if(!doc.Complete||doc.Actions.Count!=86||doc.ListEnd!=60241||doc.ListSha256!="4983157d7a07eec34cedf84a10d2a209addd108df5a80c47503527d3d1a69dd6")
            throw new InvalidDataException("FunFair list differs.");
        // Keep the first actor's leases alive only for a simultaneous two-tile GPU proof.
        await ReadActor(0,null);
        if(!gpu)await ReadActor(1,null);
        async Task ReadActor(int i,PreviewTile? firstTile)
        {
            var p=actors[i];token.ThrowIfCancellationRequested();
            foreach(var (first,second) in p.Pairs)
            {
                var a=doc.Actions.Single(x=>x.Index==first);var b=doc.Actions.Single(x=>x.Index==second);
                if(a.StoredAliasKeys?.Primary!=p.Role||b.StoredAliasKeys?.Primary!=p.Role||
                    a.AnimationReference!=new MovieTypedReference(2033,p.Primary.NativeId)||b.AnimationReference!=new MovieTypedReference(2033,p.Secondary.NativeId)||
                    a.PhysicalTiming.StartSeconds is not double start||a.PhysicalTiming.EndSeconds is not double end||end<=start||
                    b.PhysicalTiming.StartSeconds!=start||b.PhysicalTiming.EndSeconds!=end||
                    !doc.Actions.Where(x=>x.AnimationReference!=null&&x.StoredAliasKeys?.Primary==p.Role&&
                        x.PhysicalTiming.StartSeconds<end&&x.PhysicalTiming.EndSeconds>start).Select(x=>x.Index).SequenceEqual(new[]{first,second}))
                    throw new InvalidDataException("FunFair action pair differs.");
            }
            var catalog=Id(p.Catalog);
            var bytes=await resolver.ReadAsync(catalog,0,(int)source.Records[p.Catalog].StoredSize,token);
            var links=MovieCinematicBulkIndex.ParseOuterReferences(bytes,out int last);
            if(links.GetValueOrDefault((29u,p.ModelId))!=1||links.Keys.Count(k=>k.Item1==29)!=1||
                last+16!=bytes.Length||!bytes.AsSpan(last,8).SequenceEqual("LOADCONT"u8))
                throw new InvalidDataException("Catalog link differs.");
            using var container=await NativeContainerLease.OpenMetadataAsync(source,Id(p.Container),budget,token);
            if(!container.IsMetadataOnly||RootHash(container.Directory.RawDirectory)!=p.DirectoryHash)
                throw new InvalidDataException("Model directory digest differs.");
            var skeleton=container.Directory.FindNative(2013,p.RigId).Single();
            if(skeleton.Identity.MemberPath!=p.SkeletonPath)throw new InvalidDataException("Wrong skeleton member.");
            using var refs=await provider.ReadAsync(catalog,token);
            var desc=new AssetDescriptor(skeleton.Identity,container.Revision,"Characters",p.Name,null,AssetAvailability.Available,
                AssetCompleteness.Partial,AssetCapabilities.Preview,[],container.SourceExtents);
            var binding=new CharacterModelBindingReader().Read(container,desc,catalog,refs.Result,new(),token);
            if(binding.Diagnostic!=null||binding.SelectedIdentity!=skeleton.Identity||binding.CatalogIdentity!=catalog)
                throw new InvalidDataException(binding.Diagnostic??"Unexpected model binding.");
            var lod=binding.Lods.First(l=>l.Selection!=null&&l.Diagnostic==null);
            var selection=lod.Selection!;
            if(lod.MeshDataResolution.Status!=ReferenceStatus.Unique||lod.MeshDataResolution.Candidates.Single()!=selection.MeshIdentity||
                lod.GroupIndex!=selection.GroupIndex||selection.MeshIdentity.Ordinal!=p.Container)
                throw new InvalidDataException("Ambiguous mesh selection.");
            using var session=await NativeSkeletonBindingSession.FromContainerAsync(container,binding,container.Revision,token);
            using var rig=session.AcquireLease();
            if(rig.Binding?.MatrixCount!=p.JointCount||rig.NodeArray?.Identity!=container.Directory.FindNative(2138,p.RigId).Single().Identity)
                throw new InvalidDataException("Rig or node array differs.");
            var frame=container.Directory.Objects.Single(x=>x.Identity==selection.MeshIdentity&&x.NativeType==2130);
            if(!new NativeMeshDataReader().TryRead(frame,out var data,out var error,token)||data is null)
                throw new InvalidDataException(error??"Mesh metadata unavailable.");
            var parts=data.Groups[selection.GroupIndex].Parts;
            var header=frame.RawHeader;
            if(frame.WrapperFlag!=1||frame.WrapperCount!=1||header.Length is not (51 or 52)||container.Directory.DeclaredRemainderExtent is not {} remainder)
                throw new InvalidDataException("Unsupported mesh package descriptor.");
            uint stored=BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan()[^16..]);
            uint decoded=BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan()[^12..]);
            uint offset=BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan()[^8..]);
            if(stored<16||decoded==0||offset>remainder.Length||stored>remainder.Length-offset)throw new InvalidDataException("Invalid mesh package range.");
            long extra=2L*(stored+p.Primary.Bytes+p.Secondary.Bytes);
            projected=checked(projected+extra);
            string description=FormattableString.Invariant($"{p.Name} LOD={lod.LodOrdinal} member={selection.MeshIdentity.MemberPath} group={selection.GroupIndex} parts={parts.Count} skinParts={parts.Count(x=>x.TopologySelector!=0)} vertices={parts.Sum(x=>(long)x.VertexCount)} offset={offset} stored={stored} decoded={decoded} extraReads={extra}");
            string digest=RootHash(System.Text.Encoding.UTF8.GetBytes($"{description}|{p.DirectoryHash}|{RootHash(frame.RawPayload.Span)}"));
            Console.WriteLine($"{description} digest={digest} readsSoFar={read}");
            if(plan)return;
            if(digest!=args[i+2]||extra>limit-read)throw new InvalidDataException("Reviewed mesh digest or available read allowance differs.");
            int count=await ProveActorAsync(p,doc.Actions,container,rig,selection,data,catalog,budget,token,gpu?UseTile:null);
            witnesses+=count;
            rig.EnsureUnchanged();container.EnsureUnchanged();
            async Task UseTile(PreviewTile tile)
            {
                if(firstTile is null){await ReadActor(1,tile);return;}
                long before=read;
                await CheckWindowGpuAsync(new DirectedSource([firstTile,tile]),budget,token);
                if(read!=before)throw new Exception("Unexpected archive reads during viewport playback.");
            }
        }
        token.ThrowIfCancellationRequested();
    }
    finally{Console.WriteLine($"FunFair charged reads={read}/{limit}, peakMemory={budget.PeakBytes}, finalLedger={budget.UsedBytes}");}
    if(budget.UsedBytes!=0)throw new Exception("FunFair ledger did not clear.");
    if(plan)Console.WriteLine($"METADATA ONLY projected total including verification={read+projected} bytes. No mesh or clip payload opened.");
    else if(witnesses==0)throw new Exception("No fully skinned nonidentity owner changed a vertex.");
    else Console.WriteLine($"PASS {witnesses} independent moving owner witnesses. Isolated hidden playback only.");
 }

 static async Task<int> ProveActorAsync(RootActor actor,IReadOnlyList<MovieTimelineAction> actions,NativeContainerLease container,
    NativeSkeletonBindingSession.NativeSkeletonBindingLease lease,NativeModelSelection selection,NativeMeshDataDocument data,
    ResourceIdentity catalog,AssetMemoryBudget budget,CancellationToken token,Func<PreviewTile,Task>? useTile)
 {
    var source=container.Snapshot;var revision=container.Revision;var rig=lease.Binding!;var body=lease.NodeArray!;
    Task<NativeInlineAnimationClipSession> Clip(RootClip clip)=>NativeInlineAnimationClipSession.OpenAsync(source,
        new(source.IndexContentId,clip.Ordinal),clip.NativeId,budget,clip.Sha,token);
    using var a=await Clip(actor.Primary);using var b=await Clip(actor.Secondary);
    using var scratch=budget.Reserve(checked(4L*1024*1024+rig.MatrixCount*4096L),"directed owner and palette checks");
    var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,revision,token)??throw new Exception("No exact selectors.");
    var raw=body.Nodes.Select(n=>Matrix4x4.CreateScale(n.Components.BasisScale())*Matrix4x4.CreateFromQuaternion(n.Components.QuaternionXyzw())*
        Matrix4x4.CreateTranslation(n.Components.Translation())).ToArray();
    Matrix4x4[] Globals(IReadOnlyList<Matrix4x4> locals,Matrix4x4 owner)
    {
        var result=new Matrix4x4[rig.MatrixCount];var state=new byte[result.Length];
        Matrix4x4 Global(int i)
        {
            token.ThrowIfCancellationRequested();if(state[i]==2)return result[i];if(state[i]==1)throw new Exception("Reference cycle.");
            state[i]=1;var parent=body.Nodes[i].StoredParent;
            result[i]=locals[i]*(parent==uint.MaxValue?owner:Global((int)parent));state[i]=2;return result[i];
        }
        for(int i=0;i<result.Length;i++)Global(i);
        return result;
    }
    var reference=NativeAnimationReferencePose.Create(body,Globals(raw,Matrix4x4.Identity),token:token);
    var strict=new NativeAnimationRigBinding(rig,a.Samples,a.Identity,revision,reference);
    var keys=strict.Joints.ToDictionary(j=>j.NodeOrdinal,j=>$"{rig.SkeletonIdentity.Key}/joint/{j.NodeOrdinal}");
    int group=selection.GroupIndex;
    var parts=data.Groups[group].Parts;
    using var retained=budget.Reserve(parts.Sum(x=>checked(x.VertexCount*128L+x.IndexCount*4L+4096L)),"directed mesh");
    using var gpu=await NativeGpuReader.ReadAsync(container,selection.MeshIdentity,token);
    var decoded=gpu.Decoded.Value??throw new Exception("GPU package unavailable.");
    var extent=new DecodedExtent(data.Identity,0,decoded.ActualDecodedLength);
    using var attributes=new NativeSkinningAttributeDecoder().Decode(data,decoded.DecodedPrefix,group,budget.Reserve,gpuExtent:extent,token:token);
    var geometry=new NativeMeshGeometryDecoder().DecodeSkinSource(data,decoded.DecodedPrefix,group,attributes.Document,token,extent);
    if(!GeometryValidator.Validate(geometry,token).IsValid||geometry.Primitives.Count!=parts.Count)throw new Exception("Invalid geometry.");
    var mesh=new RenderMesh(data.Identity,group,geometry){CatalogIdentity=catalog,SkinSourceGeometry=geometry,
        SkinSourceMetadata=data,SkinAttributes=attributes.Document};
    using var skin=NativeModelBindFbxInputs.Create(container,mesh,lease,budget,token);
    var skeleton=skin.Skeleton;bool full=skeleton.Skins.Count==geometry.Primitives.Count;
    Console.WriteLine($"{actor.Name} selected skin={skeleton.Skins.Count}/{geometry.Primitives.Count}, package={gpu.PhysicalExtent.Length}");
    var ordinals=keys.ToDictionary(x=>x.Value,x=>x.Key,StringComparer.Ordinal);
    static Matrix4x4 Bind(FbxBindMatrix m)
    {
        var e=m.Elements;
        return new((float)e[0],(float)e[1],(float)e[2],(float)e[3],(float)e[4],(float)e[5],(float)e[6],(float)e[7],
            (float)e[8],(float)e[9],(float)e[10],(float)e[11],(float)e[12],(float)e[13],(float)e[14],(float)e[15]);
    }
    var inverse=skeleton.Joints.Select(j=>Matrix4x4.Invert(Bind(j.BindWorld),out var inv)?inv:throw new Exception("Singular bind.")).ToArray();
    long compared=0,changed=0;int witnesses=0,nonidentity=0;
    void Verify(ModelAnimationFrame frame,IReadOnlyList<Matrix4x4> locals,Matrix4x4 owner,bool inPlace,ModelAnimationFrame? baseline=null)
    {
        bool applied=!inPlace&&full;
        if(frame.StoredRootMotionSource!=(applied?a.Identity:null)||
           (!inPlace&&!full?frame.StoredRootMotionRefusal?.Contains("skinning")!=true:frame.StoredRootMotionRefusal!=null))
            throw new Exception("Wrong stored owner receipt or partial skin fallback.");
        var globals=Globals(locals,applied?owner:Matrix4x4.Identity);
        long delta=0;
        foreach(var primitive in geometry.Primitives)
        {
            var actual=frame.Primitives[primitive.Key].Positions;
            var before=baseline?.Primitives[primitive.Key].Positions;
            var weights=skeleton.Skins.SingleOrDefault(s=>s.PrimitiveKey==primitive.Key);
            if(weights is null){if(!actual.SequenceEqual(primitive.Positions))throw new Exception("Unskinned part moved.");continue;}
            var palette=skeleton.Joints.Select((j,i)=>Bind(weights.MeshBindWorld)*inverse[i]*globals[ordinals[j.Key]]).ToArray();
            for(int v=0;v<primitive.Positions.Count;v++)
            {
                if((v&511)==0)token.ThrowIfCancellationRequested();
                Vector3 expected=default;double sum=0;
                foreach(var w in weights.VertexInfluences[v])
                {
                    expected+=Vector3.Transform(primitive.Positions[v],palette[w.JointOrdinal])*(float)w.Weight;sum+=w.Weight;
                }
                expected/=(float)sum;
                if(!float.IsFinite(expected.X)||!float.IsFinite(expected.Y)||!float.IsFinite(expected.Z)||expected!=actual[v])
                    throw new Exception($"Independent vertex mismatch {primitive.Key} {v}.");
                compared++;
                if(before!=null&&before[v]!=actual[v])
                {
                    if(!applied||owner==Matrix4x4.Identity)throw new Exception("Unqualified movement.");
                    if(Vector3.DistanceSquared(before[v],actual[v])>1e-12f)delta++;
                }
            }
        }
        if(delta>0){changed+=delta;witnesses++;}
    }
    foreach(var (first,second) in actor.Pairs)
    {
        if(useTile!=null&&first is not (66 or 67))continue;
        var left=actions.Single(x=>x.Index==first);var right=actions.Single(x=>x.Index==second);
        NativeAnimationRigBinding.ExperimentalTimedSource Input(NativeInlineAnimationClipSession clip,MovieTimelineAction action)=>
            new(NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,clip,action.AnimationPlaybackProfile,revision,token)
                ??throw new Exception("Exact source projection unavailable."),clip,action);
        var primary=Input(a,left);var secondary=Input(b,right);
        var seg=AuthoredCinematicSegmentSpec.FromAction(left)?.Bind(a.Samples.Timing)??throw new Exception("Trim unavailable.");
        int track=primary.Projection.Tracks.Single(x=>x is {TargetSelector:0,Status:NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible}).SourceTrack;
        if(a.Samples.Tracks[track].Key!=0||(a.Samples.Tracks[track].Flags&0x40)!=0||
            secondary.Projection.Tracks.Any(x=>x is {TargetSelector:0,Status:NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible}))
            throw new Exception("Owner selector mismatch.");
        (OverlayPose Pose,Matrix4x4 Owner,float Seconds) Sample(double elapsed,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            double t=Math.Min(seg.TimelineStart+elapsed,Math.BitDecrement(seg.TimelineEnd));
            var pose=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[primary,secondary],t,revision,ct)
                ??throw new Exception("Exact pair refused.");
            float seconds=seg.SourceSeconds(t-seg.TimelineStart);
            var v=a.Samples.Sample(seconds,track);
            var owner=Matrix4x4.CreateScale(v.Scale.X,v.Scale.Y,v.Scale.Z)*
                Matrix4x4.CreateFromQuaternion(new(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W))*
                Matrix4x4.CreateTranslation(v.Translation.X,v.Translation.Y,v.Translation.Z);
            if(pose.OwnerSource!=a.Identity||pose.OwnerLocal!=owner||strict.RootLocalAt(seconds)!=owner||
                pose.Sources[0].SourceSeconds!=seconds||pose.Sources[0].ClipIdentity!=a.Identity||pose.Sources[1].ClipIdentity!=b.Identity)
                throw new Exception("Independent selector-zero sample differs.");
            return (pose,owner,seconds);
        }
        int grid=(int)Math.Round(seg.Duration*30);double best=0;float bestDistance=-1;
        var origin=Sample(0,token).Owner;bool varies=false;
        for(int n=0;n<=grid;n++)
        {
            double elapsed=seg.Duration*n/grid;
            var m=Sample(elapsed,token).Owner;
            if(m!=Matrix4x4.Identity)nonidentity++;
            if(m!=origin)varies=true;
            float d=m.Translation.LengthSquared()+new Vector3(m.M11-1,m.M22-1,m.M33-1).LengthSquared();
            if(d>bestDistance){bestDistance=d;best=elapsed;}
        }
        var witness=Sample(best,token);
        Console.WriteLine($"{actor.Name} pair {first}/{second} owner={a.Identity.Ordinal}, varies={varies}, time={witness.Pose.TimelineSeconds:R}, ownerMatrix={witness.Owner}");
        var locals=strict.LocalPose(witness.Seconds);
        using(var baseline=StrictFrame(geometry,skeleton,strict,keys,witness.Seconds,true,budget,token,true))
        using(var original=ModelAnimationFrame.Create(geometry,skeleton,strict,keys,witness.Seconds,true,budget,token))
        using(var moved=StrictFrame(geometry,skeleton,strict,keys,witness.Seconds,true,budget,token,false))
        {
            foreach(var (key,part) in original.Primitives)if(!baseline.Primitives[key].Positions.SequenceEqual(part.Positions))
                throw new Exception("Strict default changed.");
            Verify(baseline,locals,witness.Owner,true);Verify(moved,locals,witness.Owner,false,baseline);
        }
        long prior=changed;
        await CheckHiddenClockAsync(seg,(elapsed,inPlace,ct)=>{
            var (pose,owner,_)=Sample(elapsed,ct);
            using var baseline=OverlayFrame(geometry,skeleton,strict,keys,pose,budget,ct,true);
            Verify(baseline,pose.LocalMatrices,owner,true);
            if(!inPlace)
            {
                using var moved=OverlayFrame(geometry,skeleton,strict,keys,pose,budget,ct,false);
                Verify(moved,pose.LocalMatrices,owner,false,baseline);
            }
        },best,token);
        if(full&&witness.Owner!=Matrix4x4.Identity&&changed==prior)throw new Exception("Nonidentity owner did not displace any overlay vertex.");
        Console.WriteLine($"{actor.Name} pair {first}/{second}: hidden playback changed={changed-prior}, default/off, reverse and cancelled seek passed.");
        if(useTile!=null)
        {
            if(!full||!varies||changed==prior)throw new Exception("No moving fully skinned actor.");
            using var snapshot=NeutralSnapshot(mesh,revision,budget,[..container.SourceExtents,gpu.PhysicalExtent]);
            Slot Prepare(double elapsed,bool inPlace,CancellationToken ct)
            {
                var (pose,owner,seconds)=Sample(elapsed,ct);
                var result=OverlayFrame(geometry,skeleton,strict,keys,pose,budget,ct,inPlace);
                try
                {
                    Verify(result,pose.LocalMatrices,owner,inPlace);
                    ct.ThrowIfCancellationRequested();
                    return new Slot(first,seconds,result,a.Identity){ExperimentalSources=pose.Sources};
                }
                catch{result.Dispose();throw;}
            }
            await useTile(new(new(actor.Name,snapshot),seg.TimelineStart,seg.TimelineEnd,Prepare));
        }
    }
    a.EnsureUnchanged();b.EnsureUnchanged();lease.EnsureUnchanged();container.EnsureUnchanged();
    Console.WriteLine($"{actor.Name}: nonidentity samples={nonidentity}, checked vertices={compared}, changed={changed}, moving frames={witnesses}.");
    return witnesses;
 }

 static async Task CheckHiddenClockAsync(AuthoredCinematicSegment segment,Action<double,bool,CancellationToken> verify,
     double witness,CancellationToken token)
 {
    await using var view=new AnimationPlaybackView();
    var toggle=(CheckBox)view.FindName("InPlaceToggle");var slider=(Slider)view.FindName("PositionSlider");
    var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    bool delay=false,cancelled=false;Exception? failure=null;
    var published=new List<(double Time,bool InPlace)>();
    view.PlaybackFailed+=(_,error)=>failure=error;
    async Task Update(double elapsed,bool inPlace,CancellationToken ct)
    {
        token.ThrowIfCancellationRequested();verify(elapsed,inPlace,ct);
        if(delay)
        {
            entered.TrySetResult();await release.Task.WaitAsync(token);
            cancelled=ct.IsCancellationRequested;
        }
        ct.ThrowIfCancellationRequested();token.ThrowIfCancellationRequested();
        published.Add((elapsed,inPlace));
    }
    async Task Expect(int prior,double elapsed,bool inPlace)
    {
        for(int i=0;i<500&&failure is null&&published.Count==prior;i++)await Task.Delay(10,token);
        await view.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background,token);
        if(failure!=null)throw new Exception("Hidden playback failed.",failure);
        if(published.Count!=prior+1||published[^1]!=(elapsed,inPlace)||toggle.IsChecked!=inPlace||slider.Value!=elapsed)
            throw new Exception($"Unexpected hidden playback publication at {elapsed:R}.");
    }
    await view.SetClipAsync(segment.Duration,Update,storedSegment:segment);
    if(view.IsVisible)throw new Exception("Unexpected visible view.");
    await Expect(0,0,true);
    toggle.IsChecked=false;await Expect(1,0,false);
    foreach(double elapsed in new[]{witness,segment.Duration*.8,segment.Duration*.2})
    {
        if(slider.Value==elapsed)continue;
        int prior=published.Count;slider.Value=elapsed;await Expect(prior,elapsed,false);
    }
    int before=published.Count;double late=segment.Duration*.6;
    try
    {
        delay=true;slider.Value=late;await entered.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if(published.Count!=before)throw new Exception("Pending pose published early.");
        delay=false;toggle.IsChecked=true;
    }
    finally{delay=false;release.TrySetResult();}
    await Expect(before,late,true);
    if(!cancelled)throw new Exception("Late moving pose survived switch-off.");
 }


 static RenderAssetSnapshot NeutralSnapshot(RenderMesh mesh,SourceRevision revision,AssetMemoryBudget budget,IReadOnlyList<SourceExtent> extents)
 {
    var bounds=PoseBounds(mesh.Geometry.Primitives);
    var occurrence=new RenderOccurrence("model-local/"+mesh.Key,mesh.Identity,mesh.Identity,"Isolated",mesh.Key,Matrix4x4.Identity,bounds,[])
        {PlacementOrigin=RenderPlacementOrigin.ModelLocal,ModelPlacement=new(mesh.Identity,mesh.GroupIndex),SourceVisibilityKnown=false};
    return new(revision,new Dictionary<string,RenderMesh>{{mesh.Key,mesh}},[occurrence],new Dictionary<ResourceIdentity,RenderMaterial>(),
        bounds,[],[],new(0,0,0,mesh.Geometry.Primitives.Count,1,0),extents,budget);
 }
 static GeometryBounds PoseBounds(IEnumerable<MeshPrimitive> primitives)
 {
    Vector3 lo=new(float.PositiveInfinity),hi=new(float.NegativeInfinity);
    foreach(var part in primitives)foreach(var v in part.Positions){lo=Vector3.Min(lo,v);hi=Vector3.Max(hi,v);}
    return new(lo,hi);
 }
 sealed record PreviewTile(CutscenePreviewActor Actor,double Start,double End,Func<double,bool,CancellationToken,Slot> Prepare);
 sealed class DirectedFrame(double time,Slot?[] slots):ICutscenePreviewFrame
 {
    public double TimelineSeconds=>time;
    public IReadOnlyList<Slot?> Slots=>slots;
    public IReadOnlyList<float> SourceSeconds {get;}=slots.OfType<Slot>().Select(s=>s.SourceSeconds).ToArray();
    public IReadOnlyList<string?> UnavailableReasons {get;}=slots.Select(s=>s==null?"Overlapping stored actions.":null).ToArray();
    public CinematicTimelinePreview.StoredFrame? Stored=>null;
    public void Dispose(){foreach(var slot in slots)slot?.Pose.Dispose();}
 }
 sealed class DirectedSource:ICutscenePreviewSource
 {
    readonly PreviewTile[] tiles;
    public string Name=>"Isolated stored overlap";
    public IReadOnlyList<CutscenePreviewActor> PreviewActors {get;}
    public double Start=>tiles[0].Start;
    public double End=>tiles[0].End;
    public double KnownStart=>Start;
    public double KnownEnd=>End;
    public bool HasStoredClock=>true;
    public int UnspecifiedEnds=>0;
    public int OmittedStoredRoles=>0;
    public bool HasExperimentalOverlapCandidate=>true;
    public DirectedSource(PreviewTile[] tiles)
    {
        this.tiles=tiles;
        if(tiles.Length!=2||End<=Start||tiles.Any(t=>t.Start!=Start||t.End!=End))throw new Exception("Expected one common stored overlap.");
        PreviewActors=Array.AsReadOnly(tiles.Select(t=>t.Actor).ToArray());
    }
    public Func<CancellationToken,Task>? BeforeReturn;
    public async Task<ICutscenePreviewFrame> SamplePreviewAsync(double elapsed,bool experimental,bool inPlace,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!double.IsFinite(elapsed)||elapsed<0||elapsed>End-Start)throw new ArgumentOutOfRangeException(nameof(elapsed));
        var slots=new Slot?[tiles.Length];
        try
        {
            if(experimental&&elapsed<End-Start)
                for(int i=0;i<tiles.Length;i++)slots[i]=tiles[i].Prepare(elapsed,inPlace,token);
            if(Interlocked.Exchange(ref BeforeReturn,null) is {} pause)await pause(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new DirectedFrame(Start+elapsed,slots);
        }
        catch{foreach(var slot in slots)slot?.Pose.Dispose();throw;}
    }
 }
 static async Task CancelMovingSeekAsync(CutsceneSequencePreviewWindow window,DirectedSource source,CancellationToken token)
 {
    var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    bool cancelled=false;
    source.BeforeReturn=async ct=>{entered.TrySetResult();await release.Task.WaitAsync(token);cancelled=ct.IsCancellationRequested;};
    var old=window.PublishedSequence;
    double t=(source.End-source.Start)*.25;
    var backward=window.SeekAsync(t);
    try
    {
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if(!window.PublicationPending||!window.ActorTilesBlank||window.PublishedRootMotionSources.Count!=0)
            throw new Exception("Partially prepared pair was visible.");
        var reset=window.SetStoredRootMotionAsync(false);
        release.TrySetResult();await Task.WhenAll(backward,reset).WaitAsync(token);
    }
    finally{release.TrySetResult();}
    if(!cancelled||window.PublishedSequence!=old+1||window.PublicationPending||window.PublishedTimelineSeconds!=source.Start+t||
       window.PublishedRootMotionSources.Any(x=>x!=null)||window.PublishedExperimentalSources.Any(x=>x?.Count!=2)||
       window.TileIsBlank(0)||window.TileIsBlank(1))throw new Exception("Late frame survived switch-off.");
 }
 static async Task CheckSyntheticWindowAsync(DirectedSource source)
 {
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var uploads=new List<(int Tile,ulong Serial,Vector3 Vertex)>();int loads=0;
    await using var window=new CutsceneSequencePreviewWindow(source,null,deadline.Token,
        (i,s,ct)=>{ct.ThrowIfCancellationRequested();if(!ReferenceEquals(s,source.PreviewActors[i].Model))throw new Exception("Wrong model.");loads++;return Task.CompletedTask;},
        (i,p,ct)=>{ct.ThrowIfCancellationRequested();uploads.Add((i,p.Sequence,p.Primitives["a"].Positions[0]));return Task.FromResult(true);});
    await window.InitializeAsync();
    if(window.IsVisible||loads!=2||uploads.Count!=0||!window.ActorTilesBlank||window.StoredRootMotionCheckBox.IsChecked!=false||
        window.CoverageCheckButton.IsEnabled||window.CoverageCheckButton.Visibility!=Visibility.Collapsed)
        throw new Exception("Preview adapter default/coverage changed.");
    void Check(Vector3 expected,bool moving)
    {
        var last=uploads.Where(x=>x.Serial==window.PublishedSequence).ToArray();
        if(window.PublicationPending||last.Length!=2||last.Select(x=>x.Tile).Distinct().Count()!=2||
            last.Any(x=>x.Vertex!=expected)||window.PublishedRootMotionSources.Any(id=>moving?id?.Ordinal!=4:id!=null))
            throw new Exception("Mixed adapter frame or incorrect root.");
    }
    await window.SetExperimentalOverlapAsync(true);Check(new(3,3,0),false);
    var previous=window.PublishedSequence;
    window.StoredRootMotionCheckBox.IsChecked=true;
    while(window.PublishedSequence==previous&&window.LastFailure==null)await Task.Delay(10,deadline.Token);
    Check(new(2,-3,0),true);
    await window.SeekAsync(.75);Check(new(6.5f,-3,0),true);
    await CancelMovingSeekAsync(window,source,deadline.Token);Check(new(3,3,0),false);
    await window.SeekAsync(1);
    if(!window.ActorTilesBlank||window.PublishedSourceSeconds.Count!=0)throw new Exception("Half-open adapter endpoint changed.");
    await window.SeekAsync(.5);await window.SetExperimentalOverlapAsync(false);
    if(!window.ActorTilesBlank||window.PublishedRootMotionSources.Any(x=>x!=null)||loads!=2)throw new Exception("Strict reset retained a source.");
    Console.WriteLine("PASS unshown synthetic two-tile window, strict gap, in-place default, owner switch, cancelled backward seek and endpoint.");
 }

 // This is an explicit opt-in hardware test. Never move or capture a user's window.
 [StructLayout(LayoutKind.Sequential)] struct WindowRect {public int Left,Top,Right,Bottom;}
 [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd,out WindowRect rect);
 [DllImport("user32.dll")] static extern IntPtr MonitorFromRect(ref WindowRect rect,uint flags);
 [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] static extern IntPtr GetStyle(IntPtr hwnd,int index);
 [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW")] static extern IntPtr SetStyle(IntPtr hwnd,int index,IntPtr value);
 const int NoActivate=0x08000000,ToolWindow=0x80,ExtendedStyle=-20;
 static void RequireOffscreen(IntPtr hwnd)
 {
    if(hwnd==IntPtr.Zero||GetForegroundWindow()==hwnd||!GetWindowRect(hwnd,out var r)||MonitorFromRect(ref r,0)!=IntPtr.Zero||
       r.Right-r.Left is <=0 or >2560||r.Bottom-r.Top is <=0 or >1600||(GetStyle(hwnd,ExtendedStyle).ToInt64()&NoActivate)==0)
        throw new InvalidOperationException("A bounded nonactivating offscreen host is required.");
 }
 sealed record ColorWitness(TimeSpan Stamp,int Width,int Height,int Pixels,double CenterX,string MaskHash,string ColorHash);
 static ColorWitness ReadTarget(HelixToolkit.SharpDX.IRenderHost host,AssetViewportService service,AssetMemoryBudget budget)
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
    using var gpu=(IDisposable)typeof(AssetViewportService).GetMethod("ReserveGpu",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
        .Invoke(service,[size*(desc.SampleDescription.Count>1?2:1),"directed color readback"])!;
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
    Vector3 Color(int i)
    {
        int at=i*bpp;
        return bpp==4?new(pixels[at]/255f,pixels[at+1]/255f,pixels[at+2]/255f):
            new((float)BitConverter.ToHalf(pixels,at),(float)BitConverter.ToHalf(pixels,at+2),(float)BitConverter.ToHalf(pixels,at+4));
    }
    var background=Color(0);long sum=0;int count=0;
    for(int i=0;i<mask.Length;i++)
    {
        float distance=Vector3.DistanceSquared(background,Color(i));
        if(!float.IsFinite(distance))throw new Exception("Nonfinite readback.");
        if(distance<=.0064f)continue;
        mask[i]=1;sum+=i%w;count++;
    }
    if(count<128||count>mask.Length/2)throw new Exception("No isolated actor silhouette in render target.");
    return new(context.TimeStamp,w,h,count,(double)sum/count,RootHash(mask),RootHash(pixels));
 }
 static async Task<ColorWitness> CaptureAsync(AssetViewport view,AssetViewportService service,AssetMemoryBudget budget,
     IntPtr handle,TimeSpan prior,CancellationToken token)
 {
    RequireOffscreen(handle);
    var viewport=view.Viewport;
    if(!viewport.IsLoaded||!viewport.IsVisible||viewport.EnableSwapChainRendering||
        viewport.RenderHost is not {IsRendering:true} host||view.LastRenderException!=null)
        throw new Exception("Missing active D3D viewport.");
    var result=new TaskCompletionSource<ColorWitness>(TaskCreationOptions.RunContinuationsAsynchronously);
    void Rendered(object? sender,EventArgs e)
    {
        if(result.Task.IsCompleted)return;
        try
        {
            RequireOffscreen(handle);viewport.Dispatcher.VerifyAccess();
            if(!ReferenceEquals(host,viewport.RenderHost)||!host.IsRendering||view.LastRenderException!=null)throw new Exception("Viewport changed.");
            if(host.RenderContext is {} context&&context.TimeStamp>prior)result.TrySetResult(ReadTarget(host,service,budget));
        }
        catch(Exception error){result.TrySetException(error);}
    }
    viewport.OnRendered+=Rendered;
    try
    {
        var timer=System.Diagnostics.Stopwatch.StartNew();
        while(!result.Task.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            if(timer.Elapsed>TimeSpan.FromSeconds(5))throw new TimeoutException("No newer completed D3D frame.");
            viewport.InvalidateRender();await Task.Delay(25,token);
        }
        return await result.Task;
    }
    finally{viewport.OnRendered-=Rendered;}
 }

 static async Task CheckWindowGpuAsync(DirectedSource source,AssetMemoryBudget budget,CancellationToken token)
 {
    if(!Environment.Is64BitProcess||source.Start!=6.89999951171875||source.End!=11.8333330078125)
        throw new Exception("Unexpected common interval or process.");
    using var service=new AssetViewportService();
    service.SetGpuMaximum(256L*1024*1024);
    var window=new CutsceneSequencePreviewWindow(source,service,token)
    {
        ShowActivated=false,ShowInTaskbar=false,WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,
        WindowStartupLocation=WindowStartupLocation.Manual,Left=20000,Top=20000,Width=960,Height=720
    };
    bool activated=false;
    window.Activated+=(_,_)=>activated=true;
    try
    {
        var handle=new WindowInteropHelper(window).EnsureHandle();
        SetStyle(handle,ExtendedStyle,new IntPtr(GetStyle(handle,ExtendedStyle).ToInt64()|NoActivate|ToolWindow));
        RequireOffscreen(handle);
        window.Show();RequireOffscreen(handle);
        await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded,token);
        await window.InitializeAsync().WaitAsync(token);
        RequireOffscreen(handle);
        if(activated||!window.ActorTilesBlank||window.LastFailure!=null||window.StoredRootMotionCheckBox.IsChecked!=false||
           window.ExperimentalOverlapCheckBox.IsChecked!=false)throw new Exception("Unexpected strict initial state.");
        var views=(AssetViewport[])typeof(CutsceneSequencePreviewWindow).GetField("viewports",
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
        if(views.Length!=2)throw new Exception("Expected two dedicated viewports.");
        // The footer wraps differently as the root status changes. Keep both actual D3D
        // canvases at a fixed size across the baseline, movement and restore captures.
        foreach(var view in views)
        {
            view.Width=400;view.Height=360;
            view.HorizontalAlignment=HorizontalAlignment.Center;view.VerticalAlignment=VerticalAlignment.Center;
        }
        window.UpdateLayout();
        await window.SetExperimentalOverlapAsync(true);
        double elapsed=(source.End-source.Start)*.8;
        await window.SeekAsync(elapsed);
        using var original=await source.SamplePreviewAsync(elapsed,true,true,token);
        using var moved=await source.SamplePreviewAsync(elapsed,true,false,token);
        var cameras=new HelixToolkit.Wpf.SharpDX.OrthographicCamera[2];
        var plain=new GeometryBounds[2];var shifted=new GeometryBounds[2];
        for(int i=0;i<2;i++)
        {
            var view=views[i];
            int parts=i==0?25:19;
            if(view.RenderedPartCount!=parts||view.VisiblePartCount!=parts||!view.HasVisibleGeometry||view.RenderedOccurrenceCount!=1)
                throw new Exception($"Incomplete actor {i}: {view.RenderedPartCount} parts.");
            var viewport=view.Viewport;
            viewport.ShowViewCube=false;
            ((ComboBox)view.FindName("InspectionMode")).SelectedIndex=1;
            plain[i]=PoseBounds(original.Slots[i]!.Pose.Primitives.Values);
            shifted[i]=PoseBounds(moved.Slots[i]!.Pose.Primitives.Values);
            var lo=Vector3.Min(plain[i].Minimum,shifted[i].Minimum);var hi=Vector3.Max(plain[i].Maximum,shifted[i].Maximum);
            var center=(lo+hi)*.5f;var span=hi-lo;
            double width=1.35*Math.Max(span.Z,span.Y*viewport.ActualWidth/viewport.ActualHeight);
            if(!double.IsFinite(width)||width<=0)throw new Exception("Invalid camera extent.");
            cameras[i]=new(){Position=new(center.X+10,center.Y,center.Z),LookDirection=new(-10,0,0),
                UpDirection=new(0,1,0),Width=width,NearPlaneDistance=.01,FarPlaneDistance=100};
            viewport.Camera=cameras[i];
        }
        var stamp=new TimeSpan[2];
        var hosts=views.Select(v=>v.Viewport.RenderHost).ToArray();
        using(var dxgi=hosts[0]!.Device!.QueryInterface<DXGI.Device>())
        using(var adapter=dxgi.Adapter)
            Console.WriteLine($"D3D hardware adapter={adapter.Description.Description}, tracked GPU bytes={service.GpuBytes}/{service.GpuLimitBytes}.");
        var generation=typeof(AssetViewportService).GetProperty("DeviceGeneration",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        var initialDevice=(int)generation.GetValue(service)!;
        async Task<ColorWitness[]> CapturePair(bool moving)
        {
            if(activated||window.LastFailure!=null||window.PublicationPending||window.PublishedTimelineSeconds!=source.Start+elapsed||
                window.PublishedExperimentalSources.Any(s=>s?.Count!=2)||window.PublishedRootMotionRefusals.Any(r=>r!=null))
                throw new Exception("Unqualified paired publication.");
            var published=window.PublishedSequence;
            var pair=new ColorWitness[2];
            for(int i=0;i<2;i++)
            {
                long? expected=moving?(i==0?232627L:232621L):null;
                if(window.TileIsBlank(i)||window.PublishedRootMotionSources[i]?.Ordinal!=expected||
                   !ReferenceEquals(views[i].Viewport.RenderHost,hosts[i])||
                   !ReferenceEquals(views[i].Viewport.Camera,cameras[i]))throw new Exception("Camera or owner changed.");
                pair[i]=await CaptureAsync(views[i],service,budget,handle,stamp[i],token);
                stamp[i]=pair[i].Stamp;
            }
            if(window.PublishedSequence!=published||activated||(int)generation.GetValue(service)! != initialDevice)
                throw new Exception("Mixed render generations.");
            return pair;
        }
        _=await CapturePair(false); // settle camera and unlit shading
        var baseline=await CapturePair(false);
        await window.SetStoredRootMotionAsync(true);var active=await CapturePair(true);
        await CancelMovingSeekAsync(window,source,token);
        await window.SeekAsync(elapsed);var restored=await CapturePair(false);
        for(int i=0;i<2;i++)
            Console.WriteLine($"D3D tile {i}: baseline {baseline[i]}, moved {active[i]}, restored {restored[i]}");
        for(int i=0;i<2;i++)
        {
            var first=baseline[i];var after=active[i];var reset=restored[i];
            double aspect=(double)first.Width/first.Height;
            var projection=HelixToolkit.Wpf.SharpDX.CameraExtensions.GetViewProjectionMatrix3D(cameras[i],aspect);
            double Project(GeometryBounds bounds)
            {
                var p=(bounds.Minimum+bounds.Maximum)*.5f;
                return (projection.Transform(new System.Windows.Media.Media3D.Point3D(p.X,p.Y,p.Z)).X+1)*first.Width*.5;
            }
            double expected=Project(shifted[i])-Project(plain[i]);double observed=after.CenterX-first.CenterX;
            if(first.Width!=after.Width||first.Height!=after.Height||first.Width!=reset.Width||first.Height!=reset.Height||
               Math.Abs(expected)<first.Width*.15||Math.Abs(observed-expected)>first.Width*.06||
               first.MaskHash==after.MaskHash||first.MaskHash!=reset.MaskHash)
                throw new Exception($"Actor {i} silhouette displacement or restore mismatch. Expected {expected}, observed {observed}.");
            Console.WriteLine($"D3D actor {i} {first.Width}x{first.Height} stamps={first.Stamp.Ticks}/{after.Stamp.Ticks}/{reset.Stamp.Ticks} pixels={first.Pixels}/{after.Pixels}/{reset.Pixels} deltaX={observed:F2} projected={expected:F2} exact mask restored.");
        }
        await window.SetExperimentalOverlapAsync(false);
        RequireOffscreen(handle);
        if(activated||!window.ActorTilesBlank||service.GpuBytes<=0)throw new Exception("Strict gap or GPU residency mismatch.");
    }
    finally
    {
        try{await window.DisposeAsync();}
        finally{window.Close();service.ReleaseUnusedResources();Console.WriteLine($"Window closed. Activated={activated}, retained GPU reservations={service.GpuBytes}.");}
    }
    if(service.GpuBytes!=0||activated)throw new Exception($"Unexpected activation or retained GPU bytes {service.GpuBytes}.");
    Console.WriteLine("PASS offscreen nonactivated cutscene window, two real D3D color targets and zero retained GPU reservations.");
 }

 static async Task CheckStoredRootMotionAsync(bool checkWindow=false)
 {
    var budget=new AssetMemoryBudget(16L*1024*1024);
    var rev=new SourceRevision("root-fixture","revision");
    ResourceIdentity Id(int n)=>new(rev.IndexContentId,n);
    var extent=new DecodedExtent(Id(2),0,40);
    NativeSkeletonNodeArrayBindingEntry Node(int i,uint parent,float y)
    {
        var bytes=new byte[40];
        foreach(int lane in new[]{0,7,8,9})BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(lane*4),1);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(20),y);
        uint key=(uint)i+1;
        return new(i,new(i,extent,new byte[64]),new(i,0,new(bytes,extent),0,parent,[],0,extent),
            new(key,0,0,0,extent),new(key,NativeSkeletonNodeNameMatchStatus.Missing,[]));
    }
    var rig=new NativeSkeletonNodeArrayBindingDocument(Id(1),Id(2),rev,new(IdentifierNamespace.Native,"2"),
        extent,extent,extent,extent,[Node(0,uint.MaxValue,0),Node(1,0,3),Node(2,uint.MaxValue,-2)],0);
    // Two wide frames. Key zero rotates 180 degrees around Z and translates by 5, then 11.
    // Key one is a constant joint translation. The child and second root use reference locals.
    byte[] header=new byte[91],stream=new byte[128];
    header[0]=0x11;header[1]=0x10;header[2]=1;header[7]=5;
    void F(int index,float value)=>BinaryPrimitives.WriteSingleLittleEndian(header.AsSpan(11+index*4),value);
    F(2,1);F(11,1);F(12,2);
    foreach(int lane in new[]{4,5,6,16,17,18})F(lane,1);
    BinaryPrimitives.WriteSingleLittleEndian(stream,5);BinaryPrimitives.WriteSingleLittleEndian(stream.AsSpan(12),11);
    AnimationScalarRow Row(int i,uint constant)=>new(i,0,[new(0,4,(uint)i),new(4,2,0),new(6,2,constant)]);
    var layout=new AnimationVersion14Layout(2,1,1,0xA42,2,2,BitConverter.SingleToUInt32Bits(1),null,
        [new("0x40",0,0,2,8,[Row(0,0),Row(1,2)])],0,0)
        {PostTableBlocks=[new("0x2",0,2,[]),new("U32",2,4,[]),new("U8",6,1,[]),new("0x200",7,84,[])]};
    var document=new AnimationDataDocument([new("ANIMDATA",14,0,0,(uint)header.Length,header)],[],header){Version14Layout=layout};
    using(var samples=AnimationWideSamples.Read(document,stream,budget.Reserve))
    {
        var binding=new NativeAnimationRigBinding(rig,samples,Id(3),rev,1);
        var keys=new Dictionary<int,string>{{0,"first"},{1,"child"},{2,"second"}};
        var bind=new FbxBindMatrix([1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]);
        var local=new SourceTransform(bind.Elements.Select(x=>(float)x).ToArray(),MatrixLayout.RowMajor,VectorMultiplicationSide.Row);
        MeshPrimitive Part(string name)=>new(name,PrimitiveTopology.Points,[Vector3.UnitX],[0],IndexElementFormat.UInt16,[],[Vector3.UnitY]);
        var geometry=new GeometryAsset(new("fixture","1"),[],[Part("a"),Part("b")],new Dictionary<string,string>());
        var full=new FbxSkeletonExportInput(Id(1),rev,
            [new("first",null,null,bind,local),new("child","first",null,bind,local),new("second",null,null,bind,local)],
            [new("a",bind,[[new(1,1)]]),new("b",bind,[[new(2,1)]])],_=>Task.CompletedTask);
        var partial=full with{Skins=[full.Skins[0]]};
        var strict=StrictFrame;var experimental=OverlayFrame;
        NativeAnimationRigBinding.ExperimentalReferenceOverlay Overlay(float t)=>new(Id(1),Id(2),rev,1,t,binding.LocalPose(t),binding.RootLocalAt(t),
            Id(4),[123],[0],[],[new(1,Id(3),t,1),new(2,Id(4),t,1)],[]);
        void Check(ModelAnimationFrame frame,Vector3 a,Vector3 b,ResourceIdentity? source,string? refusal=null,bool rotated=true)
        {
            using(frame)
            {
                if(frame.Primitives["a"].Positions.Single()!=a||frame.Primitives["b"].Positions.Single()!=b||
                   frame.Primitives["a"].Normals!.Single()!=(source is null||!rotated?Vector3.UnitY:-Vector3.UnitY)||
                   frame.StoredRootMotionSource!=source||(refusal is null?frame.StoredRootMotionRefusal is not null:frame.StoredRootMotionRefusal?.Contains(refusal)!=true))
                    throw new Exception($"Wrong isolated pose or owner receipt. {frame.StoredRootMotionSource} {frame.StoredRootMotionRefusal}");
            }
        }
        var initial=Overlay(0);
        foreach(var (time,inPlace) in new[]{(0f,true),(1f,false),(0f,false),(0f,true)})
        {
            var a=inPlace?new Vector3(3,3,0):new Vector3(time==0?2:8,-3,0);
            var b=inPlace?new Vector3(1,-2,0):new Vector3(time==0?4:10,2,0);
            Check(strict(geometry,full,binding,keys,time,true,budget,default,inPlace),a,b,inPlace?null:Id(3));
            Check(experimental(geometry,full,binding,keys,Overlay(time),budget,default,inPlace),a,b,inPlace?null:Id(4));
        }
        Check(strict(geometry,partial,binding,keys,0,true,budget,default,false),new(3,3,0),Vector3.UnitX,null,"skinning");
        Check(experimental(geometry,partial,binding,keys,initial,budget,default,false),new(3,3,0),Vector3.UnitX,null,"skinning");
        Check(strict(geometry,full,binding,keys,0,false,budget,default,false),new(3,3,0),new(1,-2,0),null,"track");
        Check(experimental(geometry,full,binding,keys,initial with{OwnerLocal=Matrix4x4.Identity},budget,default,false),
            new(3,3,0),new(1,-2,0),Id(4),rotated:false);
        Check(experimental(geometry,full,binding,keys,initial with{OwnerLocal=Matrix4x4.CreateScale(float.MaxValue)},budget,default,false),
            new(3,3,0),new(1,-2,0),null,"safely");
        foreach(var owner in new ResourceIdentity?[]{null,Id(99)})
            Check(experimental(geometry,full,binding,keys,initial with{OwnerSource=owner},budget,default,false),new(3,3,0),new(1,-2,0),null,"track");
        foreach(var invalid in new[]{Matrix4x4.Identity with{M14=0.001f},Matrix4x4.Identity with{M44=0},
            Matrix4x4.Identity with{M33=float.NaN},Matrix4x4.Identity with{M41=float.PositiveInfinity}})
            Check(experimental(geometry,full,binding,keys,initial with{OwnerLocal=invalid},budget,default,false),new(3,3,0),new(1,-2,0),null,"invalid");
        var cancelled=new CancellationToken(true);
        try{using var ignored=experimental(geometry,partial,binding,keys,initial,budget,cancelled,false);throw new Exception("Cancelled fallback accepted.");}catch(OperationCanceledException){}
        try{using var ignored=strict(geometry,full,binding,keys,0,true,budget,cancelled,false);throw new Exception("Cancelled movement accepted.");}catch(OperationCanceledException){}
        Check(experimental(geometry,full,binding,keys,initial,budget,default,false),new(2,-3,0),new(4,2,0),Id(4));
        if(checkWindow)
        {
            using var snapshot=NeutralSnapshot(new RenderMesh(Id(5),0,geometry),rev,budget,[]);
            Slot Prepare(double t,bool inPlace,CancellationToken ct)
            {
                var pose=Overlay((float)t);
                return new Slot(1,(float)t,experimental(geometry,full,binding,keys,pose,budget,ct,inPlace),Id(3)){ExperimentalSources=pose.Sources};
            }
            await CheckSyntheticWindowAsync(new DirectedSource([new(new("First",snapshot),4,5,Prepare),new(new("Second",snapshot),4,5,Prepare)]));
            var triangle=new MeshPrimitive("triangle",PrimitiveTopology.Triangles,[Vector3.UnitX,Vector3.UnitY,Vector3.Zero],
                [0,1,2],IndexElementFormat.UInt16,[],[Vector3.UnitZ,Vector3.UnitZ,Vector3.UnitZ]);
            var triangular=geometry with{Primitives=[triangle]};
            var weighted=full with{Skins=[new("triangle",bind,[[new(1,1)],[new(1,1)],[new(1,1)]])]};
            await CheckSharedMotionAsync(snapshot,(i,t,inPlace,ct)=>new Slot(i,(float)t,
                strict(triangular,weighted,binding,keys,(float)t,true,budget,ct,inPlace),Id(3)));
        }
    }
    if(budget.UsedBytes!=0)throw new Exception("Isolated root frame leaked memory.");
    Console.WriteLine("PASS isolated strict and experimental owner transforms, two roots, child, reverse seek, switch-off, missing/invalid owner, partial skin, cancellation and release.");
 }
 [STAThread] static void Main(string[] args){
  if(args is [var meshPath,"--shared-mesh",..])
  {
    if(args is not [_,_,"--metadata"]&&(args.Length!=5||args.Skip(2).Any(d=>d.Length!=64||!d.All(Uri.IsHexDigit))))
        throw new ArgumentException("Use --shared-mesh --metadata, then supply the three reviewed mesh digests.");
    CheckPinnedRigAsync(meshPath,args[2..]).GetAwaiter().GetResult();return;
  }
  if(args is [var rigPath,"--shared-rig"]){CheckRigDrawing(CheckPinnedRigAsync(rigPath).GetAwaiter().GetResult());return;}
  if(args is [var indexPath,"--shared-clock-metadata"]){CheckSharedClockMetadataAsync(indexPath).GetAwaiter().GetResult();return;}
  if(args is ["--stored-root-motion"]){CheckStoredRootMotionAsync().GetAwaiter().GetResult();return;}
  var app=new Application();int exit=1;var dispatcher=Dispatcher.CurrentDispatcher;
  app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml",UriKind.Absolute)});
  dispatcher.BeginInvoke(async()=>{try{
   if(args is [var materialPath,"--actor-materials"])
   {
    app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
    await CheckActorMaterialsAsync(materialPath);exit=0;return;
   }
   if(args.Contains("--funfair-stored-root")||args.Contains("--funfair-stored-root-gpu"))
   {
    app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
    await CheckFunFairStoredRootAsync(args);exit=0;return;
   }
   if(args.Length==2&&args[1]=="--secondary-scalar-proof")
   {
    using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=cancel.Token;
    long read=0;void Admit(string stage,long n){token.ThrowIfCancellationRequested();if(n<0||n>96L*1024*1024-read)throw new InvalidDataException("Exact secondary source read cap.");read+=n;}
    using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(Admit);
    var path=ArchiveReader.ResolveIndex(args[0]);Admit("IndexOpen",checked(2*new FileInfo(path).Length));
    var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
    if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||
       source.Records[177508] is not {Type:29,Id:2724}||source.Records[232629] is not {Type:2033,Id:40797,StoredSize:736204})throw new Exception("Unexpected exact secondary source.");
    var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);var scalarBudget=new AssetMemoryBudget(512L*1024*1024);
    ResourceIdentity Id(long n)=>new(source.IndexContentId,n);
    using(var lease=await NativeContainerLease.OpenMetadataAsync(source,Id(177508),scalarBudget,token))
    using(var rigScratch=scalarBudget.Reserve(64L*1024*1024,"directed secondary rig metadata"))
    using(var clip=await NativeInlineAnimationClipSession.OpenAsync(source,Id(232629),40797,scalarBudget,"284ad4bee1b366605a6374439a358e82c7671304cd02d9e05c9a2cab33bf2d94",token))
    {
        if(!lease.IsMetadataOnly||clip.SecondaryTrackCount!=14)throw new Exception("Exact secondary count/rig source changed.");
        var scalar=clip.Samples.Secondary;
        if(scalar is null||clip.Samples.SecondaryDiagnostic is not null)throw new Exception("Exact secondary source qualification unavailable: "+clip.Samples.SecondaryDiagnostic);
        Console.WriteLine($"EXACT scalar source tracks={scalar.Tracks.Count}, frames={scalar.Timing.Count}, per-window={scalar.FramesPerWindow}, dynamic={scalar.Tracks.Count(t=>t.Dynamic)}");
        int compared=0,changed=0;
        for(int track=0;track<scalar.Tracks.Count;track++)
        {
            bool varies=false;float first=scalar.RawSample(0,track);
            for(int frame=0;frame<scalar.Timing.Count;frame++)
            {
                token.ThrowIfCancellationRequested();float raw=scalar.RawSample(frame,track);
                float t=(float)((double)frame*scalar.Timing.Period);
                var interval=AnimationFrameIntervals.At(scalar.Timing,scalar.FramesPerWindow,t);
                float a=scalar.RawSample(interval.First,track),b=scalar.RawSample(interval.Second,track);
                if(!float.IsFinite(raw)||scalar.Sample(t,track)!=a+(b-a)*interval.Fraction)throw new Exception("Scalar source interpolation mismatch.");
                if(raw!=first)varies=true;compared++;
            }
            if(varies)changed++;if(!scalar.Tracks[track].Dynamic&&varies)throw new Exception("Static authored scalar changed.");
        }
        var skeleton=lease.Directory.FindNative(2013,356).Single();
        if(!new SceneEntityReader().TryRead(skeleton,out var entity,out var error,token)||entity is null)throw new InvalidDataException(error);
        if(!new NativeSkeletonReader().TryRead(skeleton,entity,out var sk,out error,token)||sk is null)throw new InvalidDataException(error);
        if(sk.EntityNode is not {} nodeRef||!uint.TryParse(nodeRef.Id,out var nodeId))throw new Exception("Exact typed NODEAR reference unavailable.");
        var body=new NativeNodeArrayBodyReader().Read(new NativeNodeArrayReader().Read(lease.Directory.FindNative(2138,nodeId).Single(),rev,lease.SourceExtents,token:token),token:token).Value??throw new InvalidDataException("Native node-array body unavailable.");
        if(!new NativeSkeletonNodeArrayBindingReader().TryRead(sk,rev,body,out var rig,out error,token)||rig is null||rig.Entries.Count!=492)throw new InvalidDataException(error??"Exact Alice rig key count differs.");
        var target=NativeSecondaryAnimationProjection.AuditBoundTarget(rig,body,rev,token)??throw new Exception("Exact secondary target table unavailable.");
        Console.WriteLine($"EXACT target scalar count={target.StoredScalarCount}, raw mirror outside bounds={target.Rows.Count(r=>r.RawMirrorOrdinal>=target.StoredScalarCount)}");
        // Only the known native generated index is exercised; no re-read of authored script/profile.
        var neutral=new MovieAnimationPlaybackProfile(0,0,0,0,0,0,0,0,0,2,0,2,new("",0),-1,0,0,new(0,0),new("",0),0,0,new(0,0),0,0,0,0,0,0,0);
        var headMask=CinematicIntervalSweep.ProjectStoredMask(neutral,rig.Entries.Select(e=>new CinematicIntervalSweep.MaskRigJoint(e.Descriptor.Key,e.Node.StoredParent)).ToArray(),token)??throw new Exception("Exact native generated mask2 unavailable.");
        var full=new CinematicIntervalSweep.MaskEligibility(Enumerable.Range(0,rig.MatrixCount).ToArray(),true);
        int targetSamples=0;
        foreach(var mask in new[]{full,headMask})
        {
            var projection=NativeSecondaryAnimationProjection.Project(target,rig,clip,mask,rev,token)??throw new Exception("Exact secondary projection unavailable.");
            Console.WriteLine($"TARGET mask {(ReferenceEquals(mask,full)?0:2)}: "+string.Join(", ",projection.Tracks.GroupBy(r=>r.Status).Select(g=>$"{g.Key}={g.Count()}")));
            var enabled=mask.RigOrdinals.Select(x=>(uint)x+1).ToHashSet();if(mask.SelectorZeroEligible)enabled.Add(0);
            foreach(var row in projection.Tracks)
            {
                var match=target.Rows.SingleOrDefault(x=>x.Key==row.Key);
                var expected=match is null?NativeSecondaryAnimationProjection.TrackStatus.Absent:enabled.Contains(match.PrimarySelector)?NativeSecondaryAnimationProjection.TrackStatus.Eligible:NativeSecondaryAnimationProjection.TrackStatus.MaskExcluded;
                if(row.Status!=expected||row.ScalarOrdinal!=match?.ScalarOrdinal||row.PrimarySelector!=match?.PrimarySelector)throw new Exception("Secondary target direct owner-mask join differs.");
            }
            foreach(float seconds in new[]{0f,scalar.Timing.Duration*.5f,scalar.Timing.Duration})
            {
                var values=NativeSecondaryAnimationProjection.Sample(projection,target,rig,clip,mask,seconds,rev,token)??throw new Exception("Exact secondary target sample unavailable.");
                if(values.Count!=target.StoredScalarCount)throw new Exception("Target scalar count changed.");
                foreach(var row in target.Rows)
                {
                    var matching=projection.Tracks.SingleOrDefault(x=>x.ScalarOrdinal==row.ScalarOrdinal&&x.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible);
                    float expected=matching is null?row.StoredDefault:scalar.Sample(seconds,matching.SourceTrack);
                    if(values[row.ScalarOrdinal]!=expected)throw new Exception("Independent target default/source scalar comparison differs.");
                    targetSamples++;
                }
            }
            if(NativeSecondaryAnimationProjection.Sample(projection,target,rig,clip,mask,0,rev with{PhysicalSourceStamp="stale"},token) is not null||
               NativeSecondaryAnimationProjection.Sample(projection with{Tracks=projection.Tracks.Select((r,i)=>i==0?r with{ScalarOrdinal=ushort.MaxValue}:r).ToArray()},target,rig,clip,mask,0,rev,token) is not null||
               NativeSecondaryAnimationProjection.Project(target,rig with{NodeArrayIdentity=new(source.IndexContentId,1)},clip,mask,rev,token) is not null)
                throw new Exception("Stale/malformed/foreign scalar projection accepted.");
        }
        using var stopped=new CancellationTokenSource();stopped.Cancel();try{NativeSecondaryAnimationProjection.Project(target,rig,clip,full,rev,stopped.Token);throw new Exception("Scalar cancellation ignored");}catch(OperationCanceledException){}
        lease.EnsureUnchanged();clip.EnsureUnchanged();
        Console.WriteLine($"PASS all source frame scalar samples={compared}, changing tracks={changed}, target/default/owner mask comparisons={targetSamples}; independent scalar buffer only, no render.");
    }
    if(scalarBudget.UsedBytes!=0)throw new Exception("Exact secondary clip/rig ledger leak.");Console.WriteLine($"PASS same exact scalar source+rig, bounded reads={read:N0}, ledger=0.");exit=0;return;
   }
   if(args.Length==2&&args[1]=="--compact-key-proof")
   {
    using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(60));var token=cancel.Token;
    long read=0;void Admit(string stage,long n){token.ThrowIfCancellationRequested();if(n<0||n>96L*1024*1024-read)throw new InvalidDataException("Exact compact rig read cap.");read+=n;}
    using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(Admit);
    var path=ArchiveReader.ResolveIndex(args[0]);Admit("IndexOpen",checked(2*new FileInfo(path).Length));
    var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
    if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||source.Records[177508] is not {Type:29,Id:2724})throw new Exception("Unexpected exact rig source.");
    var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);var compactBudget=new AssetMemoryBudget(512L*1024*1024);
    using(var lease=await NativeContainerLease.OpenMetadataAsync(source,new(source.IndexContentId,177508),compactBudget,token))
    using(var rigScratch=compactBudget.Reserve(64L*1024*1024,"directed skeleton compact-key coverage"))
    {
        if(!lease.IsMetadataOnly)throw new Exception("Metadata-only rig required.");
        var skeleton=lease.Directory.FindNative(2013,356).Single();
        if(!new SceneEntityReader().TryRead(skeleton,out var entity,out var error,token)||entity is null)throw new InvalidDataException(error);
        if(!new NativeSkeletonReader().TryRead(skeleton,entity,out var sk,out error,token)||sk is null)throw new InvalidDataException(error);
        if(sk.EntityNode is not {} nodeRef||!uint.TryParse(nodeRef.Id,out var nodeId))throw new Exception("Exact typed NODEAR reference unavailable.");
        var prefix=new NativeNodeArrayReader().Read(lease.Directory.FindNative(2138,nodeId).Single(),rev,lease.SourceExtents,token:token);
        var body=new NativeNodeArrayBodyReader().Read(prefix,token:token).Value??throw new InvalidDataException("Native node-array body unavailable.");
        if(!new NativeSkeletonNodeArrayBindingReader().TryRead(sk,rev,body,out var rig,out error,token)||rig is null||rig.Entries.Count!=492)throw new InvalidDataException(error??"Exact Alice rig key count differs.");
        var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,rev,token)??throw new Exception("Exact current compact selector audit unavailable.");
        var table=audit.Table;
        var expected=body.CompactRecords.Where(c=>c.Index16A==0||(rig.Entries[c.Index16A-1].Descriptor.Word16A&0xfff0)==0).ToArray();
        if(table.Normal.Count!=296||table.Special.Count!=197||body.CompactRecords.Count!=493||
           !table.Normal.Select(x=>(x.Key,x.Selector,x.RawMirrorSelector)).SequenceEqual(expected.Select(x=>(x.Key,x.Index16A,x.Index16B))))throw new Exception("Exact compact partition changed.");
        uint[] missingKeys=[0x122DA7F2,0x335FF68F,0x4458C619,0x652A9764,0xAA56A735,0xFC23C6DE];
        var diagnoses=NativeAnimationRigBinding.DiagnoseCompactPrimaryKeys(table,missingKeys,token)??throw new Exception("Exact compact key comparison unavailable.");
        if(diagnoses.Any(d=>d.Status!=NativeAnimationRigBinding.CompactPrimaryKeyStatus.Absent||d.NonmirroredSelector is not null)||
           missingKeys.Any(key=>body.CompactRecords.Any(c=>c.Key==key)))throw new Exception("Previously unresolved exact key set changed.");
        if(NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,rev with{PhysicalSourceStamp="stale"},token) is not null||
           NativeAnimationRigBinding.AuditBoundCompactSelectors(rig with{NodeArrayIdentity=new(source.IndexContentId,1)},body,rev,token) is not null||
           NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body with{CompactRecords=[body.CompactRecords[0] with{Extent=body.CompactRecords[0].Extent with{Length=7}}]},rev,token) is not null)
           throw new Exception("Foreign/stale/malformed compact table must stay unknown.");
        Console.WriteLine($"ACTUAL compact rig={audit.NodeArrayIdentity.Key}, rows={body.CompactRecords.Count}, normal={table.Normal.Count}, special={table.Special.Count}, storedFirstKey={table.Normal[0].Key:X8}, unique normal selectors={table.Normal.Select(c=>c.Selector).Distinct().Count()}, raw mirror values outside rig bound={table.Normal.Count(r=>r.RawMirrorSelector>table.RigJointCount)}");
        foreach(var d in diagnoses)Console.WriteLine($"KEY {d.Key:X8} {d.Status}");
        lease.EnsureUnchanged();
    }
    if(compactBudget.UsedBytes!=0)throw new Exception("Exact compact rig ledger leak.");Console.WriteLine($"PASS same exact NODEAR compact key metadata, bounded reads={read:N0}, ledger=0; no clip read or binding promotion.");exit=0;return;
   }
   if(args.Length==2&&args[1]=="--bulk-selected-overlap-proof")
   {
    using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=cancel.Token;
    long read=0;void Admit(string stage,long n){token.ThrowIfCancellationRequested();if(n<0||n>96L*1024*1024-read)throw new InvalidDataException("Exact bulk-selected source read cap.");read+=n;}
    using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(Admit);
    var path=ArchiveReader.ResolveIndex(args[0]);Admit("IndexOpen",checked(2*new FileInfo(path).Length));var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
    if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||source.Records[5045].Type!=29||source.Records[4944].Type!=3)throw new Exception("Exact bulk-selected model context changed.");
    var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);ResourceIdentity Id(long n)=>new(source.IndexContentId,n);
    const ulong role=0xF81F7CA0E91F1330UL;var proofBudget=new AssetMemoryBudget(512L*1024*1024);var script=source.Records[41578];
    if(script.Type!=4288||script.StoredSize>MovieTimelineReader.MaximumBulkInputBytes)throw new Exception("Exact bulk-selected script changed.");
    (MovieTimelineAction First,MovieTimelineAction Second,double Start,double End)[] pairs;
    using(var scratch=proofBudget.Reserve(checked(script.StoredSize*4+16L*1024*1024),"exact bulk-selected action proof"))
    {
        var bytes=await new ArchiveResourceResolver(source).ReadAsync(Id(41578),0,checked((int)script.StoredSize),token);
        var doc=new MovieTimelineReader().DecodePrefix(script.Type,bytes,334,2754,token);
        if(!doc.Complete||doc.ListSha256!="c302d4c3aab57fe1fe06ba3895a4e95cbf81df1fe910a6a065c389786aba3dbd")throw new Exception("Exact bulk-selected list changed.");
        pairs=new[]{(0,4,0d,36.2d),(1,4,36.2d,67.633328125d)}.Select(pair=>(doc.Actions.Single(x=>x.Index==pair.Item1),doc.Actions.Single(x=>x.Index==pair.Item2),pair.Item3,pair.Item4)).ToArray();
        var overlap=CinematicIntervalSweep.Plan(doc.Actions.Where(x=>x.AnimationReference is not null).Select(x=>new CinematicIntervalSweep.Action(x.Index,x.StoredAliasKeys?.Primary??0,x.PhysicalTiming.StartSeconds,x.PhysicalTiming.EndSeconds){Playback=x.AnimationPlaybackProfile}).ToArray(),0,67.633328125d,token);
        foreach(var (first,second,start,end) in pairs)
        {
            if(first.StoredAliasKeys?.Primary!=role||second.StoredAliasKeys?.Primary!=role||first.PhysicalTiming.StartSeconds>start||first.PhysicalTiming.EndSeconds<end||second.PhysicalTiming.StartSeconds>start||second.PhysicalTiming.EndSeconds<end||!overlap.Where(i=>i.Start<end&&i.End>start).All(i=>!i.UnknownRoleActive&&i.AmbiguousRoles.Contains(role)&&i.OverlapReasons[role]!=CinematicIntervalSweep.OverlapKind.UncertainInterval))throw new Exception("Exact selected active intervals changed.");
            var exact=doc.Actions.Where(x=>x.AnimationReference is not null&&x.StoredAliasKeys?.Primary==role&&x.PhysicalTiming.StartSeconds<end&&x.PhysicalTiming.EndSeconds>start).Select(x=>x.Index).ToArray();if(!exact.SequenceEqual(new[]{first.Index,second.Index}))throw new Exception("Exact selected active pair changed.");
            if(CinematicOverlapCensus.ClassifyProfile(first.AnimationPlaybackProfile)!=CinematicOverlapCensus.Profile.Candidate||CinematicOverlapCensus.ClassifyProfile(second.AnimationPlaybackProfile)!=CinematicOverlapCensus.Profile.Candidate)throw new Exception("Exact retained profile changed.");
        }
    }
    void CheckClip(MovieTimelineAction action,long ordinal,uint native){var r=source.Records[(int)ordinal];if(action.AnimationReference!=new MovieTypedReference(2033,native)||r.Type!=2033||r.Id!=native||r.Validity!=Deviant.Core.ResourceValidity.Valid||source.Records.Count(x=>x.Type==2033&&x.Id==native)!=1)throw new Exception("Exact clip join changed.");Console.WriteLine($"EXACT action{action.Index} -> ordinal{ordinal}, native2033:{native}, size={r.StoredSize}, volume={r.VolumeName}");}
    CheckClip(pairs[0].First,41579,4329);CheckClip(pairs[1].First,41581,4330);foreach(var pair in pairs)CheckClip(pair.Second,41532,5558);
    Console.WriteLine($"EXACT retained census role={role:X16}, GUID5AFCEAA713C44870, script41578 list334..2754; catalog4944 native3:{source.Records[4944].Id}, container5045 native29:{source.Records[5045].Id}");
    int qualified=0,refused=0;
    using(var lease=await NativeContainerLease.OpenMetadataAsync(source,Id(5045),proofBudget,token))
    using(var scratch=proofBudget.Reserve(64L*1024*1024,"exact bulk-selected rig projection"))
    using(var a=await NativeInlineAnimationClipSession.OpenAsync(source,Id(41579),4329,proofBudget,"3064136babe95b3a157272a00f977de9b5d57046e4bddb14d146e34856b8aba0",token))
    using(var b=await NativeInlineAnimationClipSession.OpenAsync(source,Id(41532),5558,proofBudget,"6d52e2d67007b0c1a91ac9152c2007de4dff7ec71f4232ee443a5eea6d8afa05",token))
    using(var c=await NativeInlineAnimationClipSession.OpenAsync(source,Id(41581),4330,proofBudget,"6006b037a7c1f0f5b39e0e6936324863691cb1a28c71fadfa41f5f48d1e70413",token))
    {
        if(!lease.IsMetadataOnly)throw new Exception("Metadata-only rig required.");var skel=lease.Directory.FindNative(2013,26).Single();
        if(!new SceneEntityReader().TryRead(skel,out var entity,out var error,token)||entity is null||!new NativeSkeletonReader().TryRead(skel,entity,out var sk,out error,token)||sk is null)throw new InvalidDataException(error);
        if(sk.EntityNode is not {} nodeRef||!uint.TryParse(nodeRef.Id,out var nodeId)||nodeId!=26)throw new Exception("Exact typed NODEAR identity changed.");var node=lease.Directory.FindNative(2138,nodeId).Single();
        var body=new NativeNodeArrayBodyReader().Read(new NativeNodeArrayReader().Read(node,rev,lease.SourceExtents,token:token),token:token).Value??throw new Exception("Exact NODEAR body unavailable.");
        if(!new NativeSkeletonNodeArrayBindingReader().TryRead(sk,rev,body,out var rig,out error,token)||rig is null)throw new InvalidDataException(error);
        if(rig.SkeletonIdentity.MemberPath!="dc-object/96/2013/26"||rig.NodeArrayIdentity.MemberPath!="dc-object/97/2138/26")throw new Exception("Exact retained census rig member changed.");
        Console.WriteLine($"EXACT rig={rig.SkeletonIdentity.Key} NODEAR={rig.NodeArrayIdentity.Key} joints={rig.Entries.Count}");foreach(var clip in new[]{a,b,c})Console.WriteLine($"SOURCE clip={clip.Identity.Ordinal}, sha={clip.Extent.PayloadSha256}, primary={clip.Samples.Tracks.Count}, secondary={clip.SecondaryTrackCount}, scalarDiagnostic={clip.Samples.SecondaryDiagnostic}, duration={clip.Samples.Timing.Duration:R}");
        var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,rev,token);var target=NativeSecondaryAnimationProjection.AuditBoundTarget(rig,body,rev,token);
        if(audit is null||target is null){Console.WriteLine($"BLOCKED rig compact={audit is not null}, scalar table={target is not null}");refused=2;}
        else
        {
          var raw=body.Nodes.Select(n=>System.Numerics.Matrix4x4.CreateScale(n.Components.BasisScale())*System.Numerics.Matrix4x4.CreateFromQuaternion(n.Components.QuaternionXyzw())*System.Numerics.Matrix4x4.CreateTranslation(n.Components.Translation())).ToArray();
          var globals=new System.Numerics.Matrix4x4[raw.Length];var state=new byte[raw.Length];
          System.Numerics.Matrix4x4 Global(int i){token.ThrowIfCancellationRequested();if(state[i]==2)return globals[i];if(state[i]==1)throw new InvalidDataException("Reference cycle.");state[i]=1;uint parent=body.Nodes[i].StoredParent;globals[i]=raw[i]*(parent==uint.MaxValue?System.Numerics.Matrix4x4.Identity:Global((int)parent));state[i]=2;return globals[i];}
          for(int i=0;i<raw.Length;i++)Global(i);var reference=NativeAnimationReferencePose.Create(body,globals,token:token);
          foreach(var (first,second,start,end) in pairs)
          {
            var firstSource=first.Index==0?a:c;var p=first.AnimationPlaybackProfile!;var q=second.AnimationPlaybackProfile!;
            Console.WriteLine($"PAIR {first.Index}/{second.Index} {start:R}..{end:R}, masks={p.AnimMask}/{q.AnimMask}, retarget={p.BodyRetarget}/{q.BodyRetarget}, offsets={p.UseAnimOffset}/{q.UseAnimOffset}, layers={p.LayerName.Text}/{q.LayerName.Text}");
            var sa=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,firstSource,p,rev,token);var sb=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,b,q,rev,token);
            var s0=AuthoredCinematicSegmentSpec.FromAction(first)?.Bind(firstSource.Samples.Timing);var s1=AuthoredCinematicSegmentSpec.FromAction(second)?.Bind(b.Samples.Timing);
            NativeSecondaryAnimationProjection.Projection? Scalars(NativeInlineAnimationClipSession clip,MovieAnimationPlaybackProfile profile){if(clip.SecondaryTrackCount==0)return null;var mask=CinematicIntervalSweep.ProjectStoredMask(profile with{BodyRetarget=0},rig.Entries.Select(e=>new CinematicIntervalSweep.MaskRigJoint(e.Descriptor.Key,e.Node.StoredParent)).ToArray(),token);return mask is null?null:NativeSecondaryAnimationProjection.Project(target,rig,clip,mask,rev,token);}
            var scalarA=Scalars(firstSource,p);var scalarB=Scalars(b,q);
            if(sa is null||sb is null||s0 is null||s1 is null){refused++;Console.WriteLine($"BLOCKED sparse={sa is not null}/{sb is not null}, trim={s0 is not null}/{s1 is not null}, scalar={scalarA is not null}/{scalarB is not null}");continue;}
            foreach(var pair in new[]{(Projection:sa,Scalar:scalarA),(Projection:sb,Scalar:scalarB)})Console.WriteLine($"SPARSE clip={pair.Projection.ClipIdentity.Ordinal}, stored limit={pair.Projection.StoredSelectorLimit}, minimum runtime count={pair.Projection.MinimumRuntimeSelectorCountForAllEligible}: "+string.Join(", ",pair.Projection.Tracks.GroupBy(r=>r.Status).Select(g=>$"{g.Key}={g.Count()}"))+"; scalar "+string.Join(", ",pair.Scalar?.Tracks.GroupBy(r=>r.Status).Select(g=>$"{g.Key}={g.Count()}")??[]));
            var primaryA=sa.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).ToArray();var primaryB=sb.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).ToArray();var secondaryA=scalarA?.Tracks.Where(r=>r.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible).ToArray()??[];var secondaryB=scalarB?.Tracks.Where(r=>r.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible).ToArray()??[];
            bool disjoint=NativeAnimationRigBinding.AreExperimentalSelectorsDisjoint([primaryA.Select(r=>r.TargetSelector!.Value).ToArray(),primaryB.Select(r=>r.TargetSelector!.Value).ToArray()],[secondaryA.Select(r=>r.ScalarOrdinal!.Value).ToArray(),secondaryB.Select(r=>r.ScalarOrdinal!.Value).ToArray()],rig.Entries.Count,target.StoredScalarCount,token);
            var inputs=new[]{new NativeAnimationRigBinding.ExperimentalTimedSource(sa,firstSource,first),new NativeAnimationRigBinding.ExperimentalTimedSource(sb,b,second)};
            var initial=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,start,rev,token);
            Console.WriteLine($"DISJOINT {disjoint}, primary intersection={string.Join(",",primaryA.Select(r=>r.TargetSelector).Intersect(primaryB.Select(r=>r.TargetSelector)))}, scalar intersection={string.Join(",",secondaryA.Select(r=>r.ScalarOrdinal).Intersect(secondaryB.Select(r=>r.ScalarOrdinal)))}, scalar target={target.StoredScalarCount}, trimA={s0.TimelineStart:R}..{s0.TimelineEnd:R}, trimB={s1.TimelineStart:R}..{s1.TimelineEnd:R}");
            if(initial is null){refused++;foreach(double t in new[]{start,(start+end)*.5,end})if(NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,t,rev,token) is not null)throw new Exception("Inconsistent exact pair refusal.");Console.WriteLine($"BLOCKED reference-local pair, disjoint={disjoint}, missing scalar={firstSource.SecondaryTrackCount!=0&&scalarA is null}/{b.SecondaryTrackCount!=0&&scalarB is null}");continue;}
            if(!disjoint)throw new Exception("Collision admitted.");
            var primaryRows=primaryA.Select(r=>(Source:firstSource,Profile:p,Segment:s0,Row:r)).Concat(primaryB.Select(r=>(Source:b,Profile:q,Segment:s1,Row:r))).ToDictionary(r=>r.Row.TargetSelector!.Value);
            var scalarRows=secondaryA.Select(r=>(Source:firstSource,Segment:s0,Row:r)).Concat(secondaryB.Select(r=>(Source:b,Segment:s1,Row:r))).ToDictionary(r=>r.Row.ScalarOrdinal!.Value);var defaultScalars=target.Rows.ToDictionary(r=>r.ScalarOrdinal,r=>r.StoredDefault);
            System.Numerics.Matrix4x4 Matrix(AnimationTransformSample v)=>System.Numerics.Matrix4x4.CreateScale(v.Scale.X,v.Scale.Y,v.Scale.Z)*System.Numerics.Matrix4x4.CreateFromQuaternion(new(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W))*System.Numerics.Matrix4x4.CreateTranslation(v.Translation.X,v.Translation.Y,v.Translation.Z);
            var strict=new NativeAnimationRigBinding(rig,firstSource.Samples,firstSource.Identity,firstSource.Revision,reference);
            int compared=0,untouched=0,scalarCompared=0,owners=0,reverse=0,strictControls=0,instants=61;
            for(int frame=0;frame<instants;frame++)
            {
              token.ThrowIfCancellationRequested();double t=frame==instants-1?end:start+(end-start)*frame/(instants-1);var got=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,t,rev,token)??throw new Exception("Qualified exact sample refused.");
              if(got.Sources.Count!=2||got.Sources[0].ActionIndex!=first.Index||got.Sources[1].ActionIndex!=second.Index||got.Sources[0].SourceSeconds!=s0.SourceSeconds(t-s0.TimelineStart)||got.Sources[1].SourceSeconds!=s1.SourceSeconds(t-s1.TimelineStart))throw new Exception("Source receipt mismatch.");
              for(int j=0;j<rig.MatrixCount;j++)
              {
                var expected=Matrix(reference.References[j]);
                if(primaryRows.TryGetValue(checked((ushort)(j+1)),out var row))
                {
                  var v=row.Source.Samples.Sample(row.Segment.SourceSeconds(t-row.Segment.TimelineStart),row.Row.SourceTrack);var basis=reference.References[j];
                  if((row.Source.Samples.Tracks[row.Row.SourceTrack].Flags&0x40)!=0){float ratio=row.Profile.BodyRetarget==1?AnimationRetargeting.TranslationRatio(row.Source.Samples.SourceHeight,reference.Height):1;var qr=System.Numerics.Quaternion.Multiply(new System.Numerics.Quaternion(basis.Rotation.X,basis.Rotation.Y,basis.Rotation.Z,basis.Rotation.W),new System.Numerics.Quaternion(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W));var tr=System.Numerics.Vector3.Transform(new System.Numerics.Vector3(v.Translation.X,v.Translation.Y,v.Translation.Z)*ratio,new System.Numerics.Quaternion(basis.Rotation.X,basis.Rotation.Y,basis.Rotation.Z,basis.Rotation.W))+new System.Numerics.Vector3(basis.Translation.X,basis.Translation.Y,basis.Translation.Z);expected=System.Numerics.Matrix4x4.CreateScale(new System.Numerics.Vector3(v.Scale.X,v.Scale.Y,v.Scale.Z)*new System.Numerics.Vector3(basis.Scale.X,basis.Scale.Y,basis.Scale.Z))*System.Numerics.Matrix4x4.CreateFromQuaternion(qr)*System.Numerics.Matrix4x4.CreateTranslation(tr);}else expected=Matrix(v);
                }else untouched++;
                if(got.LocalMatrices[j]!=expected)throw new Exception("Independent joint mismatch.");compared++;
              }
              for(ushort j=0;j<target.StoredScalarCount;j++){float expected=scalarRows.TryGetValue(j,out var row)?row.Source.Samples.Secondary!.Sample(row.Segment.SourceSeconds(t-row.Segment.TimelineStart),row.Row.SourceTrack):defaultScalars[j];if(got.IndependentSecondaryValues[j]!=expected)throw new Exception("Independent scalar mismatch.");scalarCompared++;}
              if(primaryRows.TryGetValue(0,out var own)){var expected=Matrix(own.Source.Samples.Sample(own.Segment.SourceSeconds(t-own.Segment.TimelineStart),own.Row.SourceTrack));if(got.OwnerLocal!=expected||got.OwnerSource!=own.Source.Identity)throw new Exception("Owner mismatch.");}else if(got.OwnerLocal!=System.Numerics.Matrix4x4.Identity||got.OwnerSource is not null)throw new Exception("Unowned mismatch.");owners++;
              var reordered=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs.Reverse().ToArray(),t,rev,token);if(reordered is null||!got.LocalMatrices.SequenceEqual(reordered.LocalMatrices)||!got.IndependentSecondaryValues.SequenceEqual(reordered.IndependentSecondaryValues)||got.OwnerLocal!=reordered.OwnerLocal)throw new Exception("Disjoint order changed pose.");reverse++;
              if(frame==0||frame==instants/2||frame==instants-1){float t0=s0.SourceSeconds(t-s0.TimelineStart);var expectedStrict=strict.LocalPose(t0);var alone=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[inputs[0]],t,rev,token);if(alone is null||!alone.LocalMatrices.SequenceEqual(expectedStrict)||alone.OwnerLocal!=strict.RootLocalAt(t0))throw new Exception("Strict positive single-source control differs.");strictControls+=expectedStrict.Length;}
            }
            if(NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,Math.BitDecrement(start),rev,token) is not null||NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,Math.BitIncrement(end),rev,token) is not null||NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[inputs[0],inputs[0]],start,rev,token) is not null)throw new Exception("Pair boundary or duplicate accepted.");
            try{NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,start,rev,new CancellationToken(true));throw new Exception("Cancellation ignored.");}catch(OperationCanceledException){}
            qualified++;Console.WriteLine($"PASS exact bulk-selected pair {first.Index}/{second.Index}: {instants} instants, {compared} independent local matrices ({untouched} untouched), {scalarCompared} scalar values, {owners} owner values, {reverse} reverse order, {strictControls} strict positive control matrices; {primaryRows.Count} primary selectors / {scalarRows.Count} scalar, no geometry/render/world claim.");
          }
        }
        a.EnsureUnchanged();b.EnsureUnchanged();c.EnsureUnchanged();lease.EnsureUnchanged();
    }
    if(proofBudget.UsedBytes!=0||qualified!=2||refused!=0)throw new Exception("Exact bulk-selected ledger or occurrence count changed.");Console.WriteLine($"Exact directed bulk-selected proof bounded read={read:N0}, final ledger=0, qualified={qualified}, refused={refused}.");exit=0;return;
   }
   if(args.Length==2&&args[1]=="--luther-overlap-proof")
   {
    using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=cancel.Token;
    long read=0;void Admit(string stage,long n){token.ThrowIfCancellationRequested();if(n<0||n>96L*1024*1024-read)throw new InvalidDataException("Exact Luther source read cap.");read+=n;}
    using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(Admit);
    var path=ArchiveReader.ResolveIndex(args[0]);Admit("IndexOpen",checked(2*new FileInfo(path).Length));
    var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
    if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||source.Records[229454].Type!=29||source.Records[229453].Type!=3)throw new Exception("Exact indexed Luther model context changed.");
    var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);ResourceIdentity Id(long n)=>new(source.IndexContentId,n);
    var lutherBudget=new AssetMemoryBudget(512L*1024*1024);var script=source.Records[232613];
    if(script.Type!=4288||script.StoredSize>MovieTimelineReader.MaximumBulkInputBytes)throw new Exception("Exact existing script changed.");
    (MovieTimelineAction First,MovieTimelineAction Second)[] pairs;
    using(var scratch=lutherBudget.Reserve(checked(script.StoredSize*4+16L*1024*1024),"exact Luther action proof"))
    {
        var bytes=await new ArchiveResourceResolver(source).ReadAsync(Id(232613),0,checked((int)script.StoredSize),token);
        var doc=new MovieTimelineReader().DecodePrefix(script.Type,bytes,16919,60241,token);
        if(!doc.Complete||doc.Actions.Count!=86||doc.ListSha256!="4983157d7a07eec34cedf84a10d2a209addd108df5a80c47503527d3d1a69dd6")throw new Exception("Existing exact FunFair list changed.");
        pairs=new[]{(34,36),(54,56),(67,69)}.Select(pair=>(doc.Actions.Single(x=>x.Index==pair.Item1),doc.Actions.Single(x=>x.Index==pair.Item2))).ToArray();
        var overlap=CinematicIntervalSweep.Plan(doc.Actions.Where(x=>x.AnimationReference is not null).Select(x=>new CinematicIntervalSweep.Action(x.Index,x.StoredAliasKeys?.Primary??0,x.PhysicalTiming.StartSeconds,x.PhysicalTiming.EndSeconds){Playback=x.AnimationPlaybackProfile}).ToArray(),0,27.866666015625,token);
        foreach(var (first,second) in pairs)
        {
            if(first.StoredAliasKeys?.Primary!=0x8005BFC839F67632UL||second.StoredAliasKeys?.Primary!=first.StoredAliasKeys?.Primary||first.PhysicalTiming.StartSeconds is not double start||first.PhysicalTiming.EndSeconds is not double end||start!=second.PhysicalTiming.StartSeconds||end!=second.PhysicalTiming.EndSeconds||
                !overlap.Where(interval=>interval.Start<end&&interval.End>start).All(interval=>!interval.UnknownRoleActive&&interval.AmbiguousRoles.Contains(0x8005BFC839F67632UL)&&interval.OverlapReasons[0x8005BFC839F67632UL]!=CinematicIntervalSweep.OverlapKind.UncertainInterval))throw new Exception("Exact Luther pair context changed.");
            var exact=doc.Actions.Where(x=>x.AnimationReference is not null&&x.StoredAliasKeys?.Primary==0x8005BFC839F67632UL&&x.PhysicalTiming.StartSeconds<end&&x.PhysicalTiming.EndSeconds>start).Select(x=>x.Index).ToArray();
            if(!exact.SequenceEqual(new[]{first.Index,second.Index}))throw new Exception("Exact Luther active pair changed.");
        }
    }
    uint CheckClip(MovieTimelineAction action,long ordinal)
    {
        var row=source.Records[(int)ordinal];if(action.AnimationReference is not {Type:2033} typed||row.Type!=2033||row.Id!=typed.Id||row.Validity!=Deviant.Core.ResourceValidity.Valid||source.Records.Count(r=>r.Type==2033&&r.Id==typed.Id)!=1)throw new Exception("Exact indexed clip join changed.");
        Console.WriteLine($"EXACT action{action.Index} -> ordinal{ordinal}, native2033:{typed.Id}, size={row.StoredSize}, volume={row.VolumeName}");return typed.Id;
    }
    uint id0=28532,id2=37156;
    foreach(var (first,second) in pairs)if(CheckClip(first,232621)!=id0||CheckClip(second,205303)!=id2)throw new Exception("Exact native clip identity changed.");
    Console.WriteLine($"EXACT role=8005BFC839F67632, script232613 16919..60241, rig container229454 native29:{source.Records[229454].Id}/skeleton502, catalog229453 native3:{source.Records[229453].Id}");
    int compatible=0,refused=0;
    using(var lease=await NativeContainerLease.OpenMetadataAsync(source,Id(229454),lutherBudget,token))
    using(var scratch=lutherBudget.Reserve(64L*1024*1024,"exact Luther rig projection"))
    using(var a=await NativeInlineAnimationClipSession.OpenAsync(source,Id(232621),id0,lutherBudget,"be8fc8c84aea5566a9403385f1b83edc7734d5fc0ebe307eb55f6676cc767134",token))
    using(var b=await NativeInlineAnimationClipSession.OpenAsync(source,Id(205303),id2,lutherBudget,"974fd118abe8983e8f329fd464e299c0ba57beb014530d45f864b13f7079fcfc",token))
    {
        if(!lease.IsMetadataOnly)throw new Exception("Exact metadata-only Luther rig required.");
        var skeleton=lease.Directory.FindNative(2013,502).Single();
        if(!new SceneEntityReader().TryRead(skeleton,out var entity,out var error,token)||entity is null)throw new InvalidDataException(error);
        if(!new NativeSkeletonReader().TryRead(skeleton,entity,out var sk,out error,token)||sk is null)throw new InvalidDataException(error);
        if(sk.EntityNode is not {} nodeRef||!uint.TryParse(nodeRef.Id,out var nodeId))throw new Exception("Exact typed Luther NODEAR reference unavailable.");
        var nodeArray=lease.Directory.FindNative(2138,nodeId).Single();
        var body=new NativeNodeArrayBodyReader().Read(new NativeNodeArrayReader().Read(nodeArray,rev,lease.SourceExtents,token:token),token:token).Value??throw new Exception("Exact NODEAR body unavailable.");
        if(!new NativeSkeletonNodeArrayBindingReader().TryRead(sk,rev,body,out var rig,out error,token)||rig is null)throw new InvalidDataException(error);
        Console.WriteLine($"EXACT rig={rig.SkeletonIdentity.Key} NODEAR={rig.NodeArrayIdentity.Key} joints={rig.Entries.Count} clipSHA={a.Extent.PayloadSha256}/{b.Extent.PayloadSha256} primaryTracks={a.Samples.Tracks.Count}/{b.Samples.Tracks.Count} secondary={a.SecondaryTrackCount}/{b.SecondaryTrackCount}");
        var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,rev,token)??throw new Exception("Native compact rig table unsupported.");
        var target=NativeSecondaryAnimationProjection.AuditBoundTarget(rig,body,rev,token)??throw new Exception("Native independent scalar target unavailable.");
        foreach(var (first,second) in pairs)
        {
        var p0=first.AnimationPlaybackProfile??throw new Exception("First profile unavailable.");var p2=second.AnimationPlaybackProfile??throw new Exception("Second profile unavailable.");
        Console.WriteLine($"EXACT pair{first.Index}/{second.Index}, {first.PhysicalTiming.StartSeconds:R}..{first.PhysicalTiming.EndSeconds:R}, masks={p0.AnimMask}/{p2.AnimMask}, BodyRetarget={p0.BodyRetarget}/{p2.BodyRetarget}; startBlend={p0.StartBlendEnabled}:{p0.StartBlendFrames:R}/{p2.StartBlendEnabled}:{p2.StartBlendFrames:R}, endBlend={p0.EndBlendEnabled}:{p0.EndBlendFrames:R}/{p2.EndBlendEnabled}:{p2.EndBlendFrames:R}");
        if(p0.HasStoredTransition||p2.EndBlendEnabled!=0||p2.StartBlendEnabled!=(first.Index==67?0:1)||first.Index!=67&&p2.StartBlendFrames!=5)throw new Exception("Exact authored Luther transition flags changed.");
        var sa=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,a,p0,rev,token);var sb=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,b,p2,rev,token);
        if(sa is null||sb is null)throw new Exception($"Exact sparse compact profile unsupported: first={sa is not null}, second={sb is not null}; profiles={p0}/{p2}");
        var s0=AuthoredCinematicSegmentSpec.FromAction(first)?.Bind(a.Samples.Timing);var s2=AuthoredCinematicSegmentSpec.FromAction(second)?.Bind(b.Samples.Timing);
        if(s0 is null||s2 is null||s0.TimelineStart!=s2.TimelineStart||s0.TimelineEnd!=s2.TimelineEnd)throw new Exception("Exact pair timing unavailable.");
        NativeSecondaryAnimationProjection.Projection? Scalars(NativeInlineAnimationClipSession clip,MovieAnimationPlaybackProfile profile)
        {
            if(clip.SecondaryTrackCount==0)return null;
            // Native BodyRetarget controls translation ratio only; it does not alter generated mask eligibility.
            var mask=CinematicIntervalSweep.ProjectStoredMask(profile with{BodyRetarget=0},rig.Entries.Select(e=>new CinematicIntervalSweep.MaskRigJoint(e.Descriptor.Key,e.Node.StoredParent)).ToArray(),token)??throw new Exception("Exact mask unavailable.");
            return NativeSecondaryAnimationProjection.Project(target,rig,clip,mask,rev,token)??throw new Exception("Exact independent scalar source projection unavailable.");
        }
        var scalarA=Scalars(a,p0);var scalarB=Scalars(b,p2);
        var primaryA=sa.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).ToArray();var primaryB=sb.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).ToArray();
        var secondaryA=scalarA?.Tracks.Where(r=>r.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible).ToArray()??[];var secondaryB=scalarB?.Tracks.Where(r=>r.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible).ToArray()??[];
        foreach(var pair in new[]{(Projection:sa,Scalar:scalarA),(Projection:sb,Scalar:scalarB)})
            Console.WriteLine($"SPARSE clip={pair.Projection.ClipIdentity.Ordinal}, stored limit={pair.Projection.StoredSelectorLimit}, minimum runtime count={pair.Projection.MinimumRuntimeSelectorCountForAllEligible}: "+string.Join(", ",pair.Projection.Tracks.GroupBy(r=>r.Status).Select(g=>$"{g.Key}={g.Count()}"))+"; scalar "+string.Join(", ",pair.Scalar?.Tracks.GroupBy(r=>r.Status).Select(g=>$"{g.Key}={g.Count()}")??[]));
        bool disjoint=NativeAnimationRigBinding.AreExperimentalSelectorsDisjoint([primaryA.Select(r=>r.TargetSelector!.Value).ToArray(),primaryB.Select(r=>r.TargetSelector!.Value).ToArray()],[secondaryA.Select(r=>r.ScalarOrdinal!.Value).ToArray(),secondaryB.Select(r=>r.ScalarOrdinal!.Value).ToArray()],rig.Entries.Count,target.StoredScalarCount,token);
        Console.WriteLine($"DISJOINT={disjoint}; primary intersection={string.Join(",",primaryA.Select(r=>r.TargetSelector).Intersect(primaryB.Select(r=>r.TargetSelector)))}, scalar intersection={string.Join(",",secondaryA.Select(r=>r.ScalarOrdinal).Intersect(secondaryB.Select(r=>r.ScalarOrdinal)))}; scalar target count={target.StoredScalarCount}");
        if(!disjoint||primaryA.Length!=79||primaryB.Length!=192||secondaryA.Length!=0||secondaryB.Length!=14||target.StoredScalarCount!=14||rig.MatrixCount!=400)throw new Exception("Exact Luther independent selector qualification changed.");
        var raw=body.Nodes.Select(n=>System.Numerics.Matrix4x4.CreateScale(n.Components.BasisScale())*System.Numerics.Matrix4x4.CreateFromQuaternion(n.Components.QuaternionXyzw())*System.Numerics.Matrix4x4.CreateTranslation(n.Components.Translation())).ToArray();
        var globals=new System.Numerics.Matrix4x4[raw.Length];var state=new byte[raw.Length];
        System.Numerics.Matrix4x4 Global(int i){token.ThrowIfCancellationRequested();if(state[i]==2)return globals[i];if(state[i]==1)throw new InvalidDataException("Reference cycle.");state[i]=1;uint parent=body.Nodes[i].StoredParent;globals[i]=raw[i]*(parent==uint.MaxValue?System.Numerics.Matrix4x4.Identity:Global((int)parent));state[i]=2;return globals[i];}
        for(int i=0;i<raw.Length;i++)Global(i);
        var reference=NativeAnimationReferencePose.Create(body,globals,token:token);var strict=new NativeAnimationRigBinding(rig,a.Samples,a.Identity,a.Revision,reference);
        var inputs=new[]{new NativeAnimationRigBinding.ExperimentalTimedSource(sa,a,first),new NativeAnimationRigBinding.ExperimentalTimedSource(sb,b,second)};
        var initial=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,s0.TimelineStart,rev,token);
        if(initial is not null&&(p0.HasStoredTransition||p2.HasStoredTransition))throw new Exception("Unsupported authored transition received pose.");
        if(initial is null){
            if(!p0.HasStoredTransition&&!p2.HasStoredTransition)throw new Exception("Transition-free exact pair refused; record blocker before further promotion.");
            if(!disjoint||sa.Tracks.Concat(sb.Tracks).Any(r=>r.Status!=NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible)||
                scalarA?.Tracks.Any(r=>r.Status!=NativeSecondaryAnimationProjection.TrackStatus.Eligible)==true||scalarB?.Tracks.Any(r=>r.Status!=NativeSecondaryAnimationProjection.TrackStatus.Eligible)==true)throw new Exception("Luther selector qualification changed.");
            foreach(double t in new[]{s0.TimelineStart,(s0.TimelineStart+s0.TimelineEnd)*.5,s0.TimelineEnd})if(NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,t,rev,token) is not null)throw new Exception("Unsupported authored blend was accepted.");
            refused++;Console.WriteLine($"BLOCKED exact experimental Luther pair{first.Index}/{second.Index}: disjoint={disjoint}; primary special/oob={sa.Tracks.Concat(sb.Tracks).Count(r=>r.Status is NativeAnimationRigBinding.SparseCompactTrackStatus.SpecialTableOnly or NativeAnimationRigBinding.SparseCompactTrackStatus.OutsideStoredSelectorBound)}, scalar absent={(scalarA?.Tracks.Count(r=>r.Status==NativeSecondaryAnimationProjection.TrackStatus.Absent)??0)+(scalarB?.Tracks.Count(r=>r.Status==NativeSecondaryAnimationProjection.TrackStatus.Absent)??0)}; exact timing accepted; flags reset={p0.ResetToStartAtEnd}/{p2.ResetToStartAtEnd}, startBlend={p0.StartBlendEnabled}/{p2.StartBlendEnabled}, endBlend={p0.EndBlendEnabled}/{p2.EndBlendEnabled}, attachments={p0.AttachAtStart},{p0.DetachAtStart},{p0.AttachAtEnd},{p0.DetachAtEnd}/{p2.AttachAtStart},{p2.DetachAtStart},{p2.AttachAtEnd},{p2.DetachAtEnd}; no forced pose.");}
        else
        {
            if(!disjoint)throw new Exception("Collision accepted by experimental reconstruction.");
            var primaryRows=primaryA.Select(r=>(Source:a,Profile:p0,Segment:s0,Row:r)).Concat(primaryB.Select(r=>(Source:b,Profile:p2,Segment:s2,Row:r))).ToDictionary(r=>r.Row.TargetSelector!.Value);
            var scalarRows=secondaryA.Select(r=>(Source:a,Segment:s0,Row:r)).Concat(secondaryB.Select(r=>(Source:b,Segment:s2,Row:r))).ToDictionary(r=>r.Row.ScalarOrdinal!.Value);
            var defaultScalars=target.Rows.ToDictionary(r=>r.ScalarOrdinal,r=>r.StoredDefault);
            System.Numerics.Matrix4x4 Matrix(AnimationTransformSample v)=>System.Numerics.Matrix4x4.CreateScale(v.Scale.X,v.Scale.Y,v.Scale.Z)*System.Numerics.Matrix4x4.CreateFromQuaternion(new(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W))*System.Numerics.Matrix4x4.CreateTranslation(v.Translation.X,v.Translation.Y,v.Translation.Z);
            int compared=0,unchanged=0,scalarCompared=0,owners=0,reverse=0,controls=0,frames=checked((int)Math.Round(s0.Duration*30));
            for(int frame=0;frame<=frames;frame++)
            {
                token.ThrowIfCancellationRequested();double t=frame==frames?s0.TimelineEnd:s0.TimelineStart+s0.Duration*frame/frames;
                var got=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,t,rev,token)??throw new Exception("Exact compatible-pair frame refused.");
                var ta=s0.SourceSeconds(t-s0.TimelineStart);var strictA=strict.LocalPose(ta);
                if(got.Sources.Count!=2||got.Sources[0].ActionIndex!=first.Index||got.Sources[1].ActionIndex!=second.Index||got.Sources[0].SourceSeconds!=ta||got.Sources[1].SourceSeconds!=s2.SourceSeconds(t-s2.TimelineStart))throw new Exception("Exact source timing receipt differs.");
                for(int j=0;j<rig.MatrixCount;j++)
                {
                    var expected=Matrix(reference.References[j]);
                    if(primaryRows.TryGetValue(checked((ushort)(j+1)),out var row))
                    {
                        var value=row.Source.Samples.Sample(row.Segment.SourceSeconds(t-row.Segment.TimelineStart),row.Row.SourceTrack);var basis=reference.References[j];
                        if((row.Source.Samples.Tracks[row.Row.SourceTrack].Flags&0x40)!=0){float ratio=row.Profile.BodyRetarget==1?AnimationRetargeting.TranslationRatio(row.Source.Samples.SourceHeight,reference.Height):1;
                            var q=System.Numerics.Quaternion.Multiply(new System.Numerics.Quaternion(basis.Rotation.X,basis.Rotation.Y,basis.Rotation.Z,basis.Rotation.W),new System.Numerics.Quaternion(value.Rotation.X,value.Rotation.Y,value.Rotation.Z,value.Rotation.W));
                            var tr=System.Numerics.Vector3.Transform(new System.Numerics.Vector3(value.Translation.X,value.Translation.Y,value.Translation.Z)*ratio,new System.Numerics.Quaternion(basis.Rotation.X,basis.Rotation.Y,basis.Rotation.Z,basis.Rotation.W))+new System.Numerics.Vector3(basis.Translation.X,basis.Translation.Y,basis.Translation.Z);
                            expected=System.Numerics.Matrix4x4.CreateScale(new System.Numerics.Vector3(value.Scale.X,value.Scale.Y,value.Scale.Z)*new System.Numerics.Vector3(basis.Scale.X,basis.Scale.Y,basis.Scale.Z))*System.Numerics.Matrix4x4.CreateFromQuaternion(q)*System.Numerics.Matrix4x4.CreateTranslation(tr);}
                        else expected=Matrix(value);
                        if(row.Source==a&&strictA[j]!=expected)throw new Exception("Strict positive source local control differs.");
                    }else unchanged++;
                    if(got.LocalMatrices[j]!=expected)throw new Exception("Independent reference-local joint mismatch.");compared++;
                }
                for(ushort j=0;j<target.StoredScalarCount;j++){float expected=scalarRows.TryGetValue(j,out var row)?row.Source.Samples.Secondary!.Sample(row.Segment.SourceSeconds(t-row.Segment.TimelineStart),row.Row.SourceTrack):defaultScalars[j];if(got.IndependentSecondaryValues[j]!=expected)throw new Exception("Independent scalar state differs.");scalarCompared++;}
                if(primaryRows.TryGetValue(0,out var own)){var expected=Matrix(own.Source.Samples.Sample(own.Segment.SourceSeconds(t-own.Segment.TimelineStart),own.Row.SourceTrack));if(got.OwnerLocal!=expected||got.OwnerSource!=own.Source.Identity)throw new Exception("Separate owner receipt differs.");}else if(got.OwnerLocal!=System.Numerics.Matrix4x4.Identity||got.OwnerSource is not null)throw new Exception("Unowned overlay differs.");owners++;
                var reordered=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs.Reverse().ToArray(),t,rev,token);if(reordered is null||!got.LocalMatrices.SequenceEqual(reordered.LocalMatrices)||!got.IndependentSecondaryValues.SequenceEqual(reordered.IndependentSecondaryValues)||got.OwnerLocal!=reordered.OwnerLocal)throw new Exception("Disjoint source order changed overlay.");reverse++;
                if(frame is 0||frame==frames/2||frame==frames){var alone=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[inputs[0]],t,rev,token);if(alone is null||!alone.LocalMatrices.SequenceEqual(strictA)||alone.OwnerLocal!=strict.RootLocalAt(ta))throw new Exception("Strict positive single-source control differs.");controls+=strictA.Length;}
            }
            if(NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,Math.BitIncrement(s0.TimelineEnd),rev,token) is not null||NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[inputs[0],inputs[0]],s0.TimelineStart,rev,token) is not null)throw new Exception("Exact boundary/duplicate refusal changed.");
            try{NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,s0.TimelineStart,rev,new CancellationToken(true));throw new Exception("Cancellation ignored.");}catch(OperationCanceledException){}
            compatible++;Console.WriteLine($"PASS SECOND exact experimental reference overlay Luther pair{first.Index}/{second.Index}: {frames+1} instants, {compared} independent local matrices ({unchanged} untouched), {scalarCompared} independent scalar values, {owners} separate owner, {reverse} reversed-order, {controls} strict control matrices; {primaryRows.Count} primary selectors and {scalarRows.Count} secondary; offline only, no renderer/world/layers.");
        }
        }
        a.EnsureUnchanged();b.EnsureUnchanged();lease.EnsureUnchanged();
    }
    if(lutherBudget.UsedBytes!=0||compatible!=1||refused!=2)throw new Exception("Exact Luther ledger or occurrence count changed.");Console.WriteLine($"Exact Luther bounded read={read:N0}, final ledger=0, compatible={compatible}, refused={refused}.");exit=0;return;
   }
   if(args.Length==2&&args[1]=="--mask-channel-coverage")
   {
    using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=cancel.Token;
    long read=0;void Admit(string stage,long n){token.ThrowIfCancellationRequested();if(n<0||n>96L*1024*1024-read)throw new InvalidDataException("Exact mask source read cap.");read+=n;}
    using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(Admit);
    var path=ArchiveReader.ResolveIndex(args[0]);Admit("IndexOpen",checked(2*new FileInfo(path).Length));
    var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
    if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4")throw new Exception("Unexpected exact source.");
    var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
    ResourceIdentity Id(long n)=>new(source.IndexContentId,n);
    foreach(var (id,ordinal,size) in new[]{(28535u,232627,57434),(40797u,232629,736204)})
    {
        var rows=source.Records.Where(r=>r.Type==2033&&r.Id==id).ToArray();
        if(rows.Length!=1||rows[0].Validity!=Deviant.Core.ResourceValidity.Valid||rows[0].Ordinal!=ordinal||rows[0].StoredSize!=size)throw new Exception("Exact native mask occurrence clip unavailable or ambiguousKeys.");
    }
    var maskBudget=new AssetMemoryBudget(512L*1024*1024);
    var scriptRow=source.Records[232613];if(scriptRow.Type!=4288||scriptRow.StoredSize>MovieTimelineReader.MaximumBulkInputBytes)throw new Exception("Exact script unavailable");
    MovieAnimationPlaybackProfile p0,p2;AuthoredCinematicSegmentSpec? spec0,spec2;MovieTimelineAction action0,action2;
    using(var scratch=maskBudget.Reserve(checked(scriptRow.StoredSize*4+16L*1024*1024),"exact animation property fixture"))
    {
      var bytes=await new ArchiveResourceResolver(source).ReadAsync(Id(232613),0,checked((int)scriptRow.StoredSize),token);
      var doc=new MovieTimelineReader().DecodePrefix(scriptRow.Type,bytes,16919,60241,token);
      if(!doc.Complete||doc.Actions.Count!=86||doc.ListEnd!=60241||doc.ListSha256!="4983157d7a07eec34cedf84a10d2a209addd108df5a80c47503527d3d1a69dd6")throw new Exception("Exact retained FunFair list changed.");
      var a=doc.Actions.Single(a=>a.Index==33);var b=doc.Actions.Single(a=>a.Index==35);
      if(a.StoredAliasKeys?.Primary!=0x66C13C05F53E1BD0UL||b.StoredAliasKeys?.Primary!=a.StoredAliasKeys?.Primary||
         a.AnimationReference?.Id!=28535||b.AnimationReference?.Id!=40797||
         a.PhysicalTiming.StartSeconds!=0||b.PhysicalTiming.StartSeconds!=0||
         a.PhysicalTiming.EndSeconds!=b.PhysicalTiming.EndSeconds||a.AnimationPlaybackProfile is not {} ap||b.AnimationPlaybackProfile is not {} bp)
         throw new Exception("Exact authored mask overlap changed.");
      p0=ap;p2=bp;action0=a;action2=b;spec0=AuthoredCinematicSegmentSpec.FromAction(a);spec2=AuthoredCinematicSegmentSpec.FromAction(b);
      Console.WriteLine($"Exact authored overlap 0..{a.PhysicalTiming.EndSeconds:R}, masks {p0.AnimMask}/{p0.SecondaryMaskRaw} and {p2.AnimMask}/{p2.SecondaryMaskRaw}");
    }
    if(source.Records[177508] is not {Type:29,Id:2724})throw new Exception("Exact Alice rig container differs.");
    using(var lease=await NativeContainerLease.OpenMetadataAsync(source,Id(177508),maskBudget,token))
    using(var rigScratch=maskBudget.Reserve(64L*1024*1024,"directed skeleton node-array coverage"))
    using(var a=await NativeInlineAnimationClipSession.OpenAsync(source,Id(232627),28535,maskBudget,token:token))
    using(var b=await NativeInlineAnimationClipSession.OpenAsync(source,Id(232629),40797,maskBudget,token:token))
    {
        if(!lease.IsMetadataOnly)throw new Exception("Metadata-only rig required.");
        var skeleton=lease.Directory.FindNative(2013,356).Single();
        if(!new SceneEntityReader().TryRead(skeleton,out var entity,out var error,token)||entity is null)throw new InvalidDataException(error);
        if(!new NativeSkeletonReader().TryRead(skeleton,entity,out var sk,out error,token)||sk is null)throw new InvalidDataException(error);
        if(sk.EntityNode is not {} nodeRef||!uint.TryParse(nodeRef.Id,out var nodeId))throw new Exception("Exact typed NODEAR reference unavailable.");
        var nodeArray=lease.Directory.FindNative(2138,nodeId).Single();
        var prefix=new NativeNodeArrayReader().Read(nodeArray,rev,lease.SourceExtents,token:token);
        var body=new NativeNodeArrayBodyReader().Read(prefix,token:token).Value??throw new InvalidDataException("Native node-array body unavailable.");
        if(!new NativeSkeletonNodeArrayBindingReader().TryRead(sk,rev,body,out var rig,out error,token)||rig is null||rig.Entries.Count!=492)throw new InvalidDataException(error??"Exact Alice rig key count differs.");
        var ab=new NativeAnimationRigBinding(rig,a.Samples,a.Identity,a.Revision,1f);
        var keyed=rig.Entries.GroupBy(x=>x.Descriptor.Key).ToDictionary(g=>g.Key,g=>g.Count());
        int missing=b.Samples.Tracks.Count(t=>t.Key!=0&&!keyed.ContainsKey(t.Key));
        int ambiguousKeys=b.Samples.Tracks.Count(t=>t.Key!=0&&keyed.GetValueOrDefault(t.Key)>1);
        Console.WriteLine($"ACTUAL rig={rig.SkeletonIdentity.Key} nodes={rig.Entries.Count} headKeys={rig.Entries.Count(x=>x.Descriptor.Key==0x9EC266B5)} lcHeadKeys={rig.Entries.Count(x=>x.Descriptor.Key==0x83207FFB)} rawClipTracks={a.Samples.Tracks.Count}/{b.Samples.Tracks.Count}");
        Console.WriteLine($"Second clip key classification: missing={missing}, ambiguousKeys={ambiguousKeys}, exact unique={b.Samples.Tracks.Count(t=>t.Key!=0&&keyed.GetValueOrDefault(t.Key)==1)}, selectorZero={b.Samples.Tracks.Count(t=>t.Key==0)}");
        Console.WriteLine($"Missing exact native keys: {string.Join(",",b.Samples.Tracks.Where(t=>t.Key!=0&&!keyed.ContainsKey(t.Key)).Select(t=>t.Key.ToString("X8")))}");
        Console.WriteLine($"Actual clip sourceSHA={a.Extent.PayloadSha256}/{b.Extent.PayloadSha256}");
        if(missing+ambiguousKeys==0)throw new Exception("Previously refused clip changed, reassess exact binding before qualifying.");
        try{_ = new NativeAnimationRigBinding(rig,b.Samples,b.Identity,b.Revision,1f);throw new Exception("Unresolved rig clip must remain refused.");}
        catch(InvalidDataException ex) when(ex.Message=="AnimationRigKeysUnavailable"){}
        var ca=ab.ProjectUnmaskedAuthoredCoverage(rev,token);
        Console.WriteLine($"First exact profile known={p0.MetadataQualified} mirror={p0.Mirror} retarget={p0.BodyRetarget} eyes={p0.DisableEyes} graph={p0.HasGraphReference} maskOverride={p0.EnableBlendMask} graphBlend={p0.BlendToMotionGraph} additive={p0.HasAdditiveReference} roots={rig.Entries.Count(e=>e.Node.StoredParent==uint.MaxValue)} firstParent={rig.Entries[0].Node.StoredParent}");
        if(p0.BodyRetarget!=1||ab.ProjectStoredChannelCoverage(p0,rev,token) is not null||ca is null||ca.Mask is not null)throw new Exception("Exact retarget remains unresolved; raw coverage should qualify independently.");
        int Count(NativeAnimationRigBinding.StoredChannel flags)=>System.Numerics.BitOperations.PopCount((uint)flags);
        Console.WriteLine($"QUALIFIED CLIP {ca.ClipIdentity.Ordinal} mask=<unapplied> availableTracks={ca.AvailableTrackCount} authoredTRS={ca.AvailableTrackCount*3} rawCoveredTracks={ca.CoveredTracks.Count} rawCoveredTRS={ca.CoveredTracks.Count*3} rawEncodedDynamic={ca.CoveredTracks.Sum(r=>Count(r.EncodedDynamic))} rawMeasuredChanging={ca.CoveredTracks.Sum(r=>Count(r.MeasuredChanging))}");
        if(ca.CoveredTracks.Any(r=>(r.MeasuredChanging&~r.EncodedDynamic)!=0))throw new Exception("Stored constant channel varied unexpectedly.");
        if(ab.ProjectUnmaskedAuthoredCoverage(rev with{PhysicalSourceStamp="stale"},token) is not null||
           NativeAnimationRigBinding.CompareStoredChannelCoverage(ca,ca with{SkeletonIdentity=new(source.IndexContentId,1)},rev,token) is not null||
           ab.ProjectStoredChannelCoverage(p0 with{EnableBlendMask=1},rev,token) is not null)
           throw new Exception("Stale/foreign/unsupported coverage must be refused.");
        using var stopped=new CancellationTokenSource();stopped.Cancel();
        try{ab.ProjectUnmaskedAuthoredCoverage(rev,stopped.Token);throw new Exception("Coverage cancellation ignored");}catch(OperationCanceledException){}
        // Exact native compact merge is a separate sparse source projection, never the strict binder.
        var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,rev,token)??throw new Exception("Exact compact audit unavailable.");
        var sa=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,a,p0,rev,token);
        var sb=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,b,p2,rev,token);
        if(sa is null||sb is null)throw new Exception($"Actual sparse compact profile unsupported: stored count {audit.StoredSelectorLimit}, second flags mirror={p2.Mirror} bodyRetarget={p2.BodyRetarget} disableEyes={p2.DisableEyes} graph={p2.HasGraphReference} blendMask={p2.EnableBlendMask} additive={p2.HasAdditiveReference}.");
        var segment0=spec0?.Bind(a.Samples.Timing);var segment2=spec2?.Bind(b.Samples.Timing);
        Console.WriteLine($"POSE PROFILE: secondaryTracks={a.SecondaryTrackCount}/{b.SecondaryTrackCount}; sourceHeights={a.Samples.SourceHeight:R}/{b.Samples.SourceHeight:R}; relativeTracks={a.Samples.Tracks.Count(t=>(t.Flags&64)!=0)}/{b.Samples.Tracks.Count(t=>(t.Flags&64)!=0)}; segments={segment0 is not null}/{segment2 is not null}; actionAbsolute={p0.Absolute}/{p2.Absolute}; offsets={p0.UseAnimOffset}/{p2.UseAnimOffset}; transitions={p0.HasStoredTransition}/{p2.HasStoredTransition}");
        Console.WriteLine($"Stored selector upper bound={sa.StoredSelectorLimit} (runtime request may be smaller), rig={rig.MatrixCount}, native scalar340={body.Scalar340}");
        int directSampleRows=0;
        var exactHead=rig.Entries.Single(e=>e.Descriptor.Key==0x9EC266B5).Ordinal;
        if(rig.Entries.Any(e=>e.Descriptor.Key==0x83207FFB))throw new Exception("Exact independent optional head-root fixture changed.");
        bool HeadDescendant(int ordinal){for(int i=ordinal;i>=0;){uint parent=rig.Entries[i].Node.StoredParent;if(parent==exactHead)return true;i=parent==uint.MaxValue?-1:(int)parent;}return false;}
        var rawCompact=body.CompactRecords.ToDictionary(r=>r.Key);
        foreach(var pair in new[]{(Projection:sa,Source:a,Profile:p0),(Projection:sb,Source:b,Profile:p2)})
        {
            var projected=pair.Projection;var samples=pair.Source.Samples;
            if(projected.Tracks.Count!=samples.Tracks.Count||projected.Tracks.Any(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible&&(r.MeasuredChanging is null||(r.MeasuredChanging.Value&~r.EncodedDynamic)!=0)))throw new Exception("Exact sparse source rows changed or constant channel varied.");
            Console.WriteLine($"SPARSE clip={projected.ClipIdentity.Ordinal} mask={projected.Mask} retarget={projected.BodyRetargetEnabled}: "+string.Join(", ",projected.Tracks.GroupBy(x=>x.Status).Select(g=>$"{g.Key}={g.Count()}")));
            Console.WriteLine($"  eligible stored TRS={projected.EligibleTracks*3} encodedDynamic={projected.Tracks.Where(r=>r.MeasuredChanging is not null).Sum(r=>Count(r.EncodedDynamic))} measuredChanging={projected.Tracks.Where(r=>r.MeasuredChanging is not null).Sum(r=>Count(r.MeasuredChanging!.Value))}");
            // Independent direct stored table and parent-chain check, not the projection's merge result.
            foreach(var r in projected.Tracks)
            {
                token.ThrowIfCancellationRequested();
                var actualStatus=NativeAnimationRigBinding.SparseCompactTrackStatus.Absent;ushort? actualSelector=null;
                if(rawCompact.TryGetValue(r.Key,out var compact))
                {
                    int selector=compact.Index16A;
                    if(selector!=0&&(rig.Entries[selector-1].Descriptor.Word16A&0xfff0)!=0)
                        actualStatus=NativeAnimationRigBinding.SparseCompactTrackStatus.SpecialTableOnly;
                    else
                    {
                        actualSelector=compact.Index16A;
                        actualStatus=selector>=body.Scalar340+1?NativeAnimationRigBinding.SparseCompactTrackStatus.OutsideStoredSelectorBound:
                            projected.Mask==2&&(selector==0||!HeadDescendant(selector-1))?NativeAnimationRigBinding.SparseCompactTrackStatus.MaskExcluded:
                            NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible;
                    }
                }
                if(r.Status!=actualStatus||r.TargetSelector!=actualSelector)throw new Exception("Sparse independent native selector/parent-chain comparison differs.");
            }
            if(projected.MinimumRuntimeSelectorCountForAllEligible!=projected.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).Max(r=>r.TargetSelector!.Value)+1||projected.MinimumRuntimeSelectorCountForAllEligible>projected.StoredSelectorLimit)throw new Exception("Runtime minimum selector count differs.");
            Console.WriteLine($"  owner selector eligible={projected.Tracks.Count(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible&&r.TargetSelector==0)}; minimum runtime request count to include all eligible={projected.MinimumRuntimeSelectorCountForAllEligible}");
            foreach(int frame in new[]{0,samples.Timing.Count/2,samples.Timing.Count-1}.Distinct())
            {
                var actual=NativeAnimationRigBinding.SampleSparseCompactSourceFrame(projected,pair.Source,audit,rig,pair.Profile,frame,rev,token)??throw new Exception("Exact sparse source frame unavailable.");
                directSampleRows+=actual.Count;
                if(actual.Count!=projected.EligibleTracks||actual.Any(r=>r.SourceValue!=samples.RawSample(frame,r.Track)||samples.Tracks[r.Track].Key!=r.Key||
                    audit.Table.Normal.Count(n=>n.Key==r.Key&&n.Selector==r.TargetSelector)!=1))throw new Exception("Sparse source frame differs from exact decoded values/selector.");
            }
        }
        var sparseShared=sa.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible)
            .Select(r=>(r.Key,r.TargetSelector)).Intersect(sb.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).Select(r=>(r.Key,r.TargetSelector))).Count();
        if(sa.StoredSelectorLimit!=313||sa.EligibleTracks!=83||sb.EligibleTracks!=186||sb.Tracks.Count(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Absent)!=6||sparseShared!=0||
            sa.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).Select(r=>r.TargetSelector).Intersect(sb.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).Select(r=>r.TargetSelector)).Any()||
            NativeAnimationRigBinding.SampleSparseCompactSourceFrame(sa,b,audit,rig,p0,0,rev,token) is not null||
            NativeAnimationRigBinding.SampleSparseCompactSourceFrame(sa,a,audit,rig,p0,0,rev with{PhysicalSourceStamp="stale"},token) is not null||
            NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,a,p0 with{Mirror=1},rev,token) is not null||
            NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,a,p0,rev with{PhysicalSourceStamp="stale"},token) is not null||
            NativeAnimationRigBinding.SampleSparseCompactSourceFrame(sa,a,audit,rig,p0,-1,rev,token) is not null)
            throw new Exception("Sparse exact source controls failed.");
        // Malformed receipt cannot silently substitute a selector, source, rig, flags or status.
        var badRows=sa.Tracks.Select((r,i)=>i==0?r with{TargetSelector=ushort.MaxValue}:r).ToArray();
        if(NativeAnimationRigBinding.SampleSparseCompactSourceFrame(sa with{Tracks=badRows},a,audit,rig,p0,0,rev,token) is not null||
           NativeAnimationRigBinding.SampleSparseCompactSourceFrame(sa with{SkeletonIdentity=new(source.IndexContentId,1)},a,audit,rig,p0,0,rev,token) is not null||
           NativeAnimationRigBinding.SampleSparseCompactSourceFrame(sa,a,audit,rig,p0 with{BodyRetarget=0},0,rev,token) is not null)
            throw new Exception("Malformed sparse source receipt was accepted.");
        try{NativeAnimationRigBinding.SampleSparseCompactSourceFrame(sa,a,audit,rig,p0,0,rev,stopped.Token);throw new Exception("Sparse sample cancellation ignored");}catch(OperationCanceledException){}
        try{NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,a,p0,rev,stopped.Token);throw new Exception("Sparse projection cancellation ignored");}catch(OperationCanceledException){}
        Console.WriteLine($"Independent direct source frame rows={directSampleRows}; exact compact selector and stored parent-chain cross-check complete.");
        Console.WriteLine($"SPARSE eligible source selector overlap={sparseShared}, authored TRS={sparseShared*3}; pre-retarget source samples verified, no target or blended pose.");
        // Source-qualified reference expansion must match the existing strict control,
        // with the owner separate and no interpretation of UseAnimOffset as world placement.
        if(segment0 is null||segment2 is null||a.SecondaryTrackCount!=0||b.SecondaryTrackCount!=14)
            throw new Exception("Previously qualified actual primary/secondary/segment gate changed.");
        var rawLocals=new System.Numerics.Matrix4x4[body.Nodes.Count];var referenceGlobals=new System.Numerics.Matrix4x4[body.Nodes.Count];var refStates=new byte[body.Nodes.Count];
        for(int i=0;i<rawLocals.Length;i++)
        {
            var node=body.Nodes[i];rawLocals[i]=System.Numerics.Matrix4x4.CreateScale(node.Components.BasisScale())*
                System.Numerics.Matrix4x4.CreateFromQuaternion(node.Components.QuaternionXyzw())*
                System.Numerics.Matrix4x4.CreateTranslation(node.Components.Translation());
        }
        System.Numerics.Matrix4x4 Global(int i)
        {
            token.ThrowIfCancellationRequested();if(refStates[i]==2)return referenceGlobals[i];if(refStates[i]==1)throw new InvalidDataException("Reference cycle.");
            refStates[i]=1;uint parent=body.Nodes[i].StoredParent;
            referenceGlobals[i]=rawLocals[i]*(parent==uint.MaxValue?System.Numerics.Matrix4x4.Identity:Global(checked((int)parent)));refStates[i]=2;
            return referenceGlobals[i];
        }
        for(int i=0;i<rawLocals.Length;i++)Global(i);
        var reference=NativeAnimationReferencePose.Create(body,referenceGlobals,token:token);
        var strict=new NativeAnimationRigBinding(rig,a.Samples,a.Identity,a.Revision,reference);
        System.Numerics.Matrix4x4 ReferenceMatrix(int ordinal)
        {
            var v=reference.References[ordinal];return System.Numerics.Matrix4x4.CreateScale(v.Scale.X,v.Scale.Y,v.Scale.Z)*
                System.Numerics.Matrix4x4.CreateFromQuaternion(new(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W))*
                System.Numerics.Matrix4x4.CreateTranslation(v.Translation.X,v.Translation.Y,v.Translation.Z);
        }
        int localCompared=0,untouchedCompared=0,ownerCompared=0;
        var replacedOrdinals=sa.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible&&r.TargetSelector>0)
            .Select(r=>(int)r.TargetSelector!.Value-1).Order().ToArray();
        foreach(double elapsed in new[]{0d,segment0.Duration*.5,segment0.Duration})
        {
            var t=segment0.SourceSeconds(elapsed);var input=new NativeAnimationRigBinding.SparseReferenceSource(sa,a,p0,t);
            var local=NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[input],rev,token)??throw new Exception("Exact positive sparse source reference-local pose unavailable.");
            var direct= strict.LocalPose(t);
            if(local.ReferenceLocalMatrices.Count!=rig.MatrixCount||!local.ReplacedOrdinals.SequenceEqual(replacedOrdinals)||
               local.OmittedAbsentTracks!=0||local.TranslationRatios.Count!=1||local.TranslationRatios[0]!=strict.TranslationScale||
               local.OwnerLocal!=strict.RootLocalAt(t))throw new Exception("Exact strict positive source owner/retarget/replaced set differs.");
            ownerCompared++;
            for(int i=0;i<direct.Length;i++)
            {
                if(local.ReferenceLocalMatrices[i]!=direct[i])throw new Exception($"Sparse target-local matrix differs from strict control at {i}, t={t:R}.");
                localCompared++;
                if(!replacedOrdinals.Contains(i))
                {
                    if(local.ReferenceLocalMatrices[i]!=ReferenceMatrix(i))throw new Exception("Untouched reference matrix was changed.");
                    untouchedCompared++;
                }
            }
            var pairInput=new NativeAnimationRigBinding.SparseReferenceSource(sb,b,p2,segment2.SourceSeconds(elapsed));
            if(NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[pairInput],rev,token) is not null||
               NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[input,pairInput],rev,token) is not null||
               NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[input,input],rev,token) is not null||
               NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[input with{SourceSeconds=float.NaN}],rev,token) is not null||
               NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[input with{Profile=p0 with{StartBlendEnabled=1}}],rev,token) is not null||
               NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[input with{Profile=p0 with{RefAnimData=new(2033,42)}}],rev,token) is not null||
               NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig with{NodeArrayIdentity=new(source.IndexContentId,1)},reference,[input],rev,token) is not null||
               NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[input],rev with{PhysicalSourceStamp="stale"},token) is not null)
                throw new Exception("Unsupported secondary/pair/duplicate/invalid time/stale reference overlay was accepted.");
        }
        try{NativeAnimationRigBinding.ReconstructSparseReferenceOverlay(audit,rig,reference,[new(sa,a,p0,0)],rev,stopped.Token);throw new Exception("Reference pose cancellation ignored");}catch(OperationCanceledException){}
        Console.WriteLine($"TARGET LOCAL exact positive 232627: referenceHeight={reference.Height:R}, sourceHeight={a.Samples.SourceHeight:R}, appliedRatio={strict.TranslationScale:R}; strict matrix comparisons={localCompared}, untouched reference={untouchedCompared}, separate owner={ownerCompared}; UseAnimOffset retained but not placement.");
        Console.WriteLine("Legacy single-source pose path still refuses the 14 secondary channels; testing separate opt-in reference overlay only.");
        var experimentalA=new NativeAnimationRigBinding.ExperimentalTimedSource(sa,a,action0);
        var experimentalB=new NativeAnimationRigBinding.ExperimentalTimedSource(sb,b,action2);
        var scalarSource=b.Samples.Secondary??throw new Exception("Exact optional second scalar source unavailable.");
        if(b.Samples.SecondaryDiagnostic is not null||scalarSource.Tracks.Count!=14||segment0.TimelineStart!=segment2.TimelineStart||segment0.TimelineEnd!=segment2.TimelineEnd)
            throw new Exception("Exact experimental pair source/timing changed.");
        var directScalarDefaults=body.RemainingTables.Single(x=>x.Name=="SecondaryWords");
        var directScalarDescriptors=body.RemainingTables.Single(x=>x.Name=="SecondaryFourWordRecords");
        var directScalarKeys=body.RemainingTables.Single(x=>x.Name=="SecondaryKeyIndexRecords");
        var scalarDefaults=new float[directScalarDefaults.Count];var scalarSourceByOrdinal=new Dictionary<int,int>();
        for(int i=0;i<scalarDefaults.Length;i++)scalarDefaults[i]=BinaryPrimitives.ReadSingleLittleEndian(directScalarDefaults.RawBytes.Span[(i*4)..]);
        for(int sourceTrack=0;sourceTrack<scalarSource.Tracks.Count;sourceTrack++)
        {
            uint key=scalarSource.Tracks[sourceTrack].Key;int targetIndex=-1;
            for(int i=0;i<directScalarKeys.Count;i++)
            {
                var row=directScalarKeys.RawBytes.Span.Slice(i*8,8);
                if(BinaryPrimitives.ReadUInt32LittleEndian(row)!=key)continue;
                if(targetIndex>=0)throw new Exception("Independent scalar keys ambiguous.");targetIndex=BinaryPrimitives.ReadUInt16LittleEndian(row[4..]);
            }
            if(targetIndex<0||targetIndex>=scalarDefaults.Length)throw new Exception("Independent scalar key absent.");
            uint primarySelector=BinaryPrimitives.ReadUInt32LittleEndian(directScalarDescriptors.RawBytes.Span[(targetIndex*16+4)..]);
            if(primarySelector==0||primarySelector>rig.MatrixCount||!HeadDescendant((int)primarySelector-1)||!scalarSourceByOrdinal.TryAdd(targetIndex,sourceTrack))
                throw new Exception("Independent scalar owner/mask discrimination differs.");
        }
        var bByOrdinal=sb.Tracks.Where(r=>r.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible)
            .ToDictionary(r=>(int)r.TargetSelector!.Value-1,r=>r.SourceTrack);
        if(bByOrdinal.Keys.Any(replacedOrdinals.Contains)||bByOrdinal.Count!=186||scalarSourceByOrdinal.Count!=14)
            throw new Exception("Exact experimental eligible coverage changed.");
        var combinedOrdinals=replacedOrdinals.Concat(bByOrdinal.Keys).Order().ToArray();
        uint[] expectedAbsent=[0x122DA7F2,0x335FF68F,0x4458C619,0x652A9764,0xAA56A735,0xFC23C6DE];
        float bRatio=AnimationRetargeting.TranslationRatio(b.Samples.SourceHeight,reference.Height);
        System.Numerics.Matrix4x4 DirectB(int node,float t)
        {
            int track=bByOrdinal[node];var value=b.Samples.Sample(t,track);var basis=reference.References[node];float ratio=bRatio;
            var q=new System.Numerics.Quaternion(value.Rotation.X,value.Rotation.Y,value.Rotation.Z,value.Rotation.W);
            var t3=new System.Numerics.Vector3(value.Translation.X,value.Translation.Y,value.Translation.Z);
            var scale=new System.Numerics.Vector3(value.Scale.X,value.Scale.Y,value.Scale.Z);
            if((b.Samples.Tracks[track].Flags&0x40)!=0)
            {
                var r=new System.Numerics.Quaternion(basis.Rotation.X,basis.Rotation.Y,basis.Rotation.Z,basis.Rotation.W);
                q=System.Numerics.Quaternion.Multiply(r,q);
                t3=System.Numerics.Vector3.Transform(t3*ratio,r)+new System.Numerics.Vector3(basis.Translation.X,basis.Translation.Y,basis.Translation.Z);
                scale*=new System.Numerics.Vector3(basis.Scale.X,basis.Scale.Y,basis.Scale.Z);
            }
            return System.Numerics.Matrix4x4.CreateScale(scale)*System.Numerics.Matrix4x4.CreateFromQuaternion(q)*System.Numerics.Matrix4x4.CreateTranslation(t3);
        }
        int overlayFrames=0,overlayLocals=0,overlayScalars=0,overlayUntouched=0,overlayOwners=0,reordered=0,defaultControls=0;
        // Exact stored physical grid covers 107 frame intervals plus the closed terminal sample.
        int frameSpan=checked((int)Math.Round(segment0.Duration*30d));
        if(frameSpan!=107)throw new Exception("Exact authored interval span changed.");
        for(int frame=0;frame<=frameSpan;frame++)
        {
            token.ThrowIfCancellationRequested();double timeline=frame==frameSpan?segment0.TimelineEnd:segment0.TimelineStart+segment0.Duration*frame/frameSpan;
            float ta=segment0.SourceSeconds(timeline-segment0.TimelineStart),tb=segment2.SourceSeconds(timeline-segment2.TimelineStart);
            var overlay=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA,experimentalB],timeline,rev,token)
                ??throw new Exception($"Exact experimental pair refused: reset={p0.ResetToStartAtEnd}/{p2.ResetToStartAtEnd}, attachments={p0.AttachAtStart},{p0.DetachAtStart},{p0.AttachAtEnd},{p0.DetachAtEnd}/{p2.AttachAtStart},{p2.DetachAtStart},{p2.AttachAtEnd},{p2.DetachAtEnd}");
            if(overlay.TimelineSeconds!=timeline||overlay.RoleKey!=0x66C13C05F53E1BD0ul||
                !overlay.ReplacedPrimaryOrdinals.SequenceEqual(combinedOrdinals)||!overlay.ReplacedScalarOrdinals.SequenceEqual(Enumerable.Range(0,14).Select(i=>(ushort)i))||
                !overlay.AbsentPrimaryTracks.Select(r=>r.Key).SequenceEqual(expectedAbsent)||overlay.AbsentPrimaryTracks.Any(r=>r.ClipIdentity!=b.Identity||r.ActionIndex!=35)||
                overlay.Sources.Count!=2||overlay.Sources[0].SourceSeconds!=ta||overlay.Sources[1].SourceSeconds!=tb||
                overlay.Sources[0].TranslationRatio!=strict.TranslationScale||overlay.Sources[1].TranslationRatio!=bRatio||
                overlay.OwnerSource!=a.Identity||overlay.OwnerLocal!=strict.RootLocalAt(ta))
                throw new Exception("Experimental exact timing/coverage/owner absent receipt mismatch.");
            overlayOwners++;
            var directA=strict.LocalPose(ta);
            for(int i=0;i<rig.MatrixCount;i++)
            {
                var expected=bByOrdinal.ContainsKey(i)?DirectB(i,tb):directA[i];
                if(overlay.LocalMatrices[i]!=expected)throw new Exception($"Experimental source-local overlay differs at joint{i}, timeline={timeline:R}.");
                overlayLocals++;
                if(!combinedOrdinals.Contains(i)){if(overlay.LocalMatrices[i]!=ReferenceMatrix(i))throw new Exception("Untouched reference joint changed.");overlayUntouched++;}
            }
            for(int i=0;i<scalarDefaults.Length;i++)
            {
                float expected=scalarSourceByOrdinal.TryGetValue(i,out int st)?scalarSource.Sample(tb,st):scalarDefaults[i];
                if(overlay.IndependentSecondaryValues[i]!=expected)throw new Exception($"Experimental independent scalar target differs at {i}.");
                overlayScalars++;
            }
            // Check reversal across the entire authored interval, not a single chosen pose.
            var reversed=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalB,experimentalA],timeline,rev,token);
            if(reversed is null||!reversed.LocalMatrices.SequenceEqual(overlay.LocalMatrices)||reversed.OwnerLocal!=overlay.OwnerLocal||
                !reversed.IndependentSecondaryValues.SequenceEqual(overlay.IndependentSecondaryValues)||
                !reversed.Sources.SequenceEqual(overlay.Sources)||!reversed.AbsentPrimaryTracks.SequenceEqual(overlay.AbsentPrimaryTracks))
                throw new Exception("Disjoint source order changed the offline reference overlay.");
            reordered++;
            if(frame is 0 or 53 or 107)
            {
                var alone=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA],timeline,rev,token);
                if(alone is null||alone.ReplacedScalarOrdinals.Count!=0||!alone.IndependentSecondaryValues.SequenceEqual(scalarDefaults)||
                    !alone.LocalMatrices.SequenceEqual(directA)||alone.OwnerLocal!=strict.RootLocalAt(ta))throw new Exception("Scalar defaults or positive strict single-source control changed.");
                defaultControls+=scalarDefaults.Length;
            }
            overlayFrames++;
        }
        if(NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA,experimentalB],Math.BitDecrement(segment0.TimelineStart),rev,token) is not null||
           NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA,experimentalB],Math.BitIncrement(segment0.TimelineEnd),rev,token) is not null||
           NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA,experimentalA],0,rev,token) is not null||
           NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA,experimentalB],0,rev with{PhysicalSourceStamp="stale"},token) is not null||
           NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA with{Source=b},experimentalB],0,rev,token) is not null||
           NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA with{Action=action0 with{AnimationPlaybackProfile=p0 with{RefAnimData=new(2033,42)}}},experimentalB],0,rev,token) is not null)
            throw new Exception("Experimental out-of-span, duplicate, stale, foreign or additive input accepted.");
        try{NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,[experimentalA,experimentalB],0,rev,stopped.Token);throw new Exception("Experimental cancellation ignored");}catch(OperationCanceledException){}
        Console.WriteLine($"EXPERIMENTAL OFFLINE REFERENCE OVERLAY: frames={overlayFrames}, exact local matrix comparisons={overlayLocals}, unchanged-reference comparisons={overlayUntouched}, independent scalar comparisons={overlayScalars}, owner={overlayOwners}, reversed-order={reordered}, default scalar controls={defaultControls}; 268 replaced skeletal selectors, 14 scalar selectors, 6 exact absent keys skipped only here; ratios={strict.TranslationScale:R}/{bRatio:R}.");
        Console.WriteLine("Offline reference overlay approximation only; no native layer weight/precedence, world placement, renderer or final visual claim.");

        Console.WriteLine("Legacy strict whole-clip path still refuses the second exact clip; no default renderer promotion.");
        lease.EnsureUnchanged();a.EnsureUnchanged();b.EnsureUnchanged();
    }
    if(maskBudget.UsedBytes!=0)throw new Exception("Exact mask comparison ledger leak.");
    Console.WriteLine($"PASS exact authored pair positive/negative strict binding and experimental reference overlay, current rig, no geometry/runtime/render composition, bounded reads={read:N0}, ledger=0.");exit=0;return;
   }
   if(args.Length==2&&args[1]=="--animation-profiles")
   {
    using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(30));var token=cancel.Token;
    var source=await new ArchiveReader().OpenAsync(args[0],cancellationToken:token);
    if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4")throw new Exception("Unexpected exact source.");
    var row=source.Records[232613];if(row.Type!=4288||row.StoredSize>MovieTimelineReader.MaximumBulkInputBytes)throw new Exception("Exact script unavailable");
    var metadataBudget=new AssetMemoryBudget(512L*1024*1024);
    using(var scratch=metadataBudget.Reserve(checked(row.StoredSize*4+16L*1024*1024),"exact animation property fixture"))
    {
      var bytes=await new ArchiveResourceResolver(source).ReadAsync(new(source.IndexContentId,232613),0,checked((int)row.StoredSize),token);
      var doc=new MovieTimelineReader().DecodePrefix(row.Type,bytes,16919,60241,token);
      if(!doc.Complete||doc.Actions.Count!=86||doc.ListEnd!=60241)throw new Exception("Exact retained FunFair list changed.");
      var animations=doc.Actions.Where(a=>a.AnimationReference is not null).ToArray();
      if(animations.Any(a=>a.AnimationPlaybackProfile is null))throw new Exception("Missing exact playback metadata");
      var finite=doc.Actions.Select(a=>a.PhysicalTiming).Where(c=>c.StartSeconds is not null&&c.EndSeconds is not null&&c.EndSeconds>=c.StartSeconds).ToArray();
      var intervals=CinematicIntervalSweep.Plan(animations.Select(a=>new CinematicIntervalSweep.Action(a.Index,a.StoredAliasKeys?.Primary??0,a.PhysicalTiming.StartSeconds,a.PhysicalTiming.EndSeconds){Playback=a.AnimationPlaybackProfile}).ToArray(),
        finite.Min(c=>c.StartSeconds!.Value),finite.Max(c=>c.EndSeconds!.Value),token);
      var overlapping=intervals.SelectMany(i=>i.OverlapReasons.Select(r=>(Interval:i,Role:r.Key,Reason:r.Value))).ToArray();
      if(overlapping.Length==0||overlapping.Any(x=>x.Interval.UniqueActions.ContainsKey(x.Role)))throw new Exception("Overlapping actions must remain unresolved");
      Console.WriteLine($"ACTUAL profiles={animations.Length} qualified={animations.Count(a=>a.AnimationPlaybackProfile!.MetadataQualified)} unresolved-role-spans={overlapping.Length} listSHA={doc.ListSha256}");
      foreach(var g in overlapping.GroupBy(x=>x.Reason))Console.WriteLine($"REASON {g.Key}: {g.Count()}");
      foreach(var x in overlapping.GroupBy(x=>x.Reason).Select(g=>g.First()))
      {
        var members=animations.Where(a=>a.StoredAliasKeys?.Primary==x.Role&&a.PhysicalTiming.StartSeconds<x.Interval.End&&a.PhysicalTiming.EndSeconds>x.Interval.Start).ToArray();
        Console.WriteLine($"OVERLAP role={x.Role:X16} {x.Interval.Start:R}..{x.Interval.End:R} {x.Reason}");
        foreach(var a in members.Take(4)){var q=a.AnimationPlaybackProfile!;Console.WriteLine($"  action={a.Index} clip={a.AnimationReference!.Value.Id} layer={q.LayerName.Text??"<unqualified>"} priority={q.LayerPriority} mask={q.AnimMask}/{q.SecondaryMaskRaw} enableMask={q.EnableBlendMask} namedMask={q.BlendMaskName.Text} blend={q.StartBlendEnabled}:{q.StartBlendFrames:R}/{q.EndBlendEnabled}:{q.EndBlendFrames:R} graph={q.RawMotionGraph.Type}/{q.RawMotionGraph.Id} additive={q.RefAnimData.Type}/{q.RefAnimData.Id}");}
      }
    }
    if(metadataBudget.UsedBytes!=0)throw new Exception("Exact metadata fixture ledger leak.");
    Console.WriteLine("PASS actual animation overlap properties retained; no new actor pose qualification.");
    exit=0;return;
   }
   if(args.Contains("--interval-sweep"))
   {
    await CheckStoredRootMotionAsync(checkWindow:true);
    var filterView=new CinematicAnimationLibraryView();
    ((RadioButton)filterView.FindName("BrowseByCutscene")).IsChecked=true;
    var filters=new[]{"ActorPreviewCandidates","PotentialCombinedAnimations","SequentialActorCandidates"}
        .Select(name=>(CheckBox)filterView.FindName(name)).ToArray();
    if(filters.Any(box=>box.IsChecked!=false))throw new Exception("Cutscene filtering changed the default.");
    foreach(var box in new[]{filters[0],filters[2],filters[1],filters[2],filters[0]})
    {
        box.IsChecked=true;
        if(filters.Single(c=>c.IsChecked==true)!=box||((Button)filterView.FindName("PreviewCutscene")).IsEnabled)
            throw new Exception("Cutscene filter conflict or unavailable sequence enabled.");
    }
    filterView.Cancel();
    Console.WriteLine("PASS unshown single actor filter defaults, mutually exclusive overlap filters and no-source refusal.");
    var p=new MovieAnimationPlaybackProfile(0,0,0,0,0,0,0,0,0,0,0,0,new("StoredA",7),2,0,0,new(0,0),new("",0),0,0,new(0,0),0,0,0,0,0,0,0);
    if(CinematicIntervalSweep.ClassifyOverlap([p,p])!=CinematicIntervalSweep.OverlapKind.SameNamedLayer||
       CinematicIntervalSweep.ClassifyOverlap([p,p with{LayerName=new("StoredB",7)}])!=CinematicIntervalSweep.OverlapKind.DifferentNamedLayers||
       CinematicIntervalSweep.ClassifyOverlap([p,p with{LayerName=new("",0)}])!=CinematicIntervalSweep.OverlapKind.ContextSelectedLayer||
       CinematicIntervalSweep.ClassifyOverlap([p,p with{EnableBlendMask=1}])!=CinematicIntervalSweep.OverlapKind.GraphMaskOrAdditive||
       CinematicIntervalSweep.ClassifyOverlap([p,p with{RefAnimData=new(2033,42)}])!=CinematicIntervalSweep.OverlapKind.GraphMaskOrAdditive||
       CinematicIntervalSweep.ClassifyOverlap([p,p with{StartBlendEnabled=7}])!=CinematicIntervalSweep.OverlapKind.UnknownProperties||
       CinematicIntervalSweep.ClassifyOverlap([p,null])!=CinematicIntervalSweep.OverlapKind.UnknownProperties)throw new Exception("Exact stored overlap classification failed");
    // Native key/parent projection only; a selected joint does not prove an encoded channel or final blended pose.
    const uint head=0x9EC266B5,lcHead=0x83207FFB;
    CinematicIntervalSweep.MaskRigJoint[] maskRig=[new(1,uint.MaxValue),new(head,0),new(3,1),new(4,2),new(5,0),new(lcHead,4),new(7,5)];
    var mask0=CinematicIntervalSweep.ProjectStoredMask(p,maskRig);
    var mask2=p with{AnimMask=2,SecondaryMaskRaw=2};var mask8=p with{AnimMask=8,SecondaryMaskRaw=8};
    var selected=CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig);
    if(mask0 is null||!mask0.SelectorZeroEligible||!mask0.RigOrdinals.SequenceEqual(Enumerable.Range(0,7))||
       selected is null||selected.SelectorZeroEligible||!selected.RigOrdinals.SequenceEqual([2,3,5,6])||
       !CinematicIntervalSweep.ProjectStoredMask(mask8,maskRig)!.RigOrdinals.SequenceEqual(selected.RigOrdinals)||
       !CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig[..5])!.RigOrdinals.SequenceEqual([2,3])||
       !selected.RigOrdinals.All(mask0.RigOrdinals.Contains)||
       !CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig.Select((r,i)=>i==4?r with{DescriptorKey=3}:r).ToArray())!.RigOrdinals.SequenceEqual(selected.RigOrdinals))throw new Exception("Native generated mask eligibility mismatch.");
    if(CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig.Select((r,i)=>i==1?r with{DescriptorKey=42}:r).ToArray()) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig.Select((r,i)=>i==4?r with{DescriptorKey=head}:r).ToArray()) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig.Select((r,i)=>i==3?r with{StoredParent=3}:r).ToArray()) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig.Select((r,i)=>i==3?r with{StoredParent=99}:r).ToArray()) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig.Select((r,i)=>i==1?r with{StoredParent=3}:r).ToArray()) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2,[]) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2 with{AnimMask=9,SecondaryMaskRaw=9},maskRig) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2 with{SecondaryMaskRaw=0},maskRig) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2 with{DisableEyes=1},maskRig) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2 with{EnableBlendMask=1},maskRig) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2 with{RefAnimData=new(2033,42)},maskRig) is not null||
       CinematicIntervalSweep.ProjectStoredMask(p with{BodyRetarget=1},maskRig) is not null||
       CinematicIntervalSweep.ProjectStoredMask(mask2,Enumerable.Repeat(new CinematicIntervalSweep.MaskRigJoint(1,0),8193).ToArray()) is not null)
       throw new Exception("Unsupported/ambiguous rig mask must remain unknown.");
    using(var maskCancel=new CancellationTokenSource()){maskCancel.Cancel();try{CinematicIntervalSweep.ProjectStoredMask(mask2,maskRig,maskCancel.Token);throw new Exception("Mask cancellation ignored");}catch(OperationCanceledException){}}
    Console.WriteLine("PASS generated native masks 0,2,8 exact joint eligibility, root selector, descendants, optional LC subtree, overlap, ambiguity, cap and cancellation; not composition");
    var testRev=new SourceRevision("fixture-index","fixture-current");var testRig=new ResourceIdentity(testRev.IndexContentId,1);
    var aCoverage=new NativeAnimationRigBinding.StoredChannelCoverage(new(testRev.IndexContentId,2),testRig,testRev,0,3,[
        new(0,0,NativeAnimationRigBinding.StoredChannel.Translation,NativeAnimationRigBinding.StoredChannel.Translation),
        new(2,10,NativeAnimationRigBinding.StoredChannel.All,NativeAnimationRigBinding.StoredChannel.Rotation),
        new(3,11,NativeAnimationRigBinding.StoredChannel.None,NativeAnimationRigBinding.StoredChannel.None)]);
    var bCoverage=new NativeAnimationRigBinding.StoredChannelCoverage(new(testRev.IndexContentId,3),testRig,testRev,2,3,[
        new(2,10,NativeAnimationRigBinding.StoredChannel.Rotation,NativeAnimationRigBinding.StoredChannel.Rotation),
        new(3,11,NativeAnimationRigBinding.StoredChannel.None,NativeAnimationRigBinding.StoredChannel.None)]);
    if(NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage,testRev) is not {SharedTracks:2,SharedAuthoredChannels:6,SharedEncodedDynamicChannels:1,SharedMeasuredChangingChannels:1,BothMasksApplied:true}||
       NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage with{Mask=null},bCoverage,testRev) is not {SharedTracks:2,SharedAuthoredChannels:6,BothMasksApplied:false}||
       NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage,testRev with{PhysicalSourceStamp="other"}) is not null||
       NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage with{SkeletonIdentity=new(testRev.IndexContentId,99)},testRev) is not null||
       NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage with{CoveredTracks=[new(2,99,0,0)]},testRev) is not null||
       NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage with{CoveredTracks=[bCoverage.CoveredTracks[0],bCoverage.CoveredTracks[0]]},testRev) is not null||
       NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage with{CoveredTracks=[new(3,11,0,NativeAnimationRigBinding.StoredChannel.Scale)]},testRev) is not null||
       NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage with{AvailableTrackCount=8194},testRev) is not null||
       NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage with{Mask=9},testRev) is not null)
       throw new Exception("Exact stored channel coverage comparison failed.");
    using(var coverCancel=new CancellationTokenSource()){coverCancel.Cancel();try{NativeAnimationRigBinding.CompareStoredChannelCoverage(aCoverage,bCoverage,testRev,coverCancel.Token);throw new Exception("Channel comparison cancellation ignored");}catch(OperationCanceledException){}}
    Console.WriteLine("PASS exact pointer-free channel coverage comparison retains authored constant TRS, separate varying bits, rejects stale/mismatched/ambiguous/malformed/capped data.");
    ushort[] compactFlags=[0,0x000F,0x0010,0x0101,0];
    NativeAnimationRigBinding.CompactSelectorRow[] compactRows=[new(0,0,0),new(10,1,2),new(15,3,65535),new(20,2,1),new(35,4,4),new(40,5,5)];
    var compactAudit=NativeAnimationRigBinding.AuditCompactSelectors(compactFlags,compactRows);
    if(compactAudit is null||!compactAudit.Normal.Select(r=>r.Key).SequenceEqual([0u,10u,20u,40u])||
       !compactAudit.Special.Select(r=>r.Key).SequenceEqual([15u,35u])||
       compactAudit.Special[0].RawMirrorSelector!=65535)throw new Exception("Native compact exact normal/special filter mismatch.");
    var compactCoverage=NativeAnimationRigBinding.DiagnoseCompactPrimaryKeys(compactAudit,[0,5,10,15,20,35,40,99]);
    if(compactCoverage is null||compactCoverage.Count!=8||compactCoverage[0] is not {Status:NativeAnimationRigBinding.CompactPrimaryKeyStatus.NormalTableCandidate,NonmirroredSelector:0}||
       compactCoverage[1] is not {Status:NativeAnimationRigBinding.CompactPrimaryKeyStatus.Absent,NonmirroredSelector:null}||
       compactCoverage[2] is not {Status:NativeAnimationRigBinding.CompactPrimaryKeyStatus.NormalTableCandidate,NonmirroredSelector:1}||
       compactCoverage[3] is not {Status:NativeAnimationRigBinding.CompactPrimaryKeyStatus.SpecialTableOnly,NonmirroredSelector:null}||
       compactCoverage[4] is not {Status:NativeAnimationRigBinding.CompactPrimaryKeyStatus.NormalTableCandidate,NonmirroredSelector:2}||
       compactCoverage[6] is not {Status:NativeAnimationRigBinding.CompactPrimaryKeyStatus.NormalTableCandidate,NonmirroredSelector:5}||
       compactCoverage[^1].Status!=NativeAnimationRigBinding.CompactPrimaryKeyStatus.Absent)
        throw new Exception("Exact sorted native compact merge classification mismatch.");
    if(NativeAnimationRigBinding.AuditCompactSelectors(compactFlags,compactRows.Select((r,i)=>i==1?r with{Selector=6}:r).ToArray()) is not null||
       NativeAnimationRigBinding.AuditCompactSelectors(compactFlags,compactRows.Select((r,i)=>i==3?r with{Key=10}:r).ToArray()) is not null||
       NativeAnimationRigBinding.AuditCompactSelectors(compactFlags,compactRows.Select((r,i)=>i==3?r with{Selector=1}:r).ToArray()) is not null||
       NativeAnimationRigBinding.AuditCompactSelectors(compactFlags,compactRows.Select((r,i)=>i==3?r with{Key=5}:r).ToArray()) is not null||
       NativeAnimationRigBinding.AuditCompactSelectors(compactFlags,compactRows[1..]) is not null||
       NativeAnimationRigBinding.AuditCompactSelectors(new ushort[8193],compactRows) is not null||
       NativeAnimationRigBinding.DiagnoseCompactPrimaryKeys(compactAudit,[10,10]) is not null||
       NativeAnimationRigBinding.DiagnoseCompactPrimaryKeys(compactAudit,[20,10]) is not null||
       NativeAnimationRigBinding.DiagnoseCompactPrimaryKeys(compactAudit,Enumerable.Range(0,8194).Select(x=>(uint)x).ToArray()) is not null)
        throw new Exception("Malformed or capped compact diagnostics must stay unknown.");
    using(var compactCancel=new CancellationTokenSource()){compactCancel.Cancel();try{NativeAnimationRigBinding.AuditCompactSelectors(compactFlags,compactRows,compactCancel.Token);throw new Exception("Compact audit cancellation ignored");}catch(OperationCanceledException){}}
    Console.WriteLine("PASS bounded native compact key metadata: canonical owner, selectors, low-nibble filter, normal sorted candidates, special/absent, malformed/duplicate/capped/cancel; strict clip binding unchanged.");
    var sparseKeys=new uint[]{0,5,10,15,20,35,40,99};
    var sparseMask=new CinematicIntervalSweep.MaskEligibility([0,1,4],false);
    var sparseRows=NativeAnimationRigBinding.DiagnoseSparseCompactEligibility(compactAudit,sparseKeys,sparseMask,3);
    if(sparseRows is null||!sparseRows.Select(r=>r.Status).SequenceEqual([
        NativeAnimationRigBinding.SparseCompactTrackStatus.MaskExcluded,NativeAnimationRigBinding.SparseCompactTrackStatus.Absent,
        NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible,NativeAnimationRigBinding.SparseCompactTrackStatus.SpecialTableOnly,
        NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible,NativeAnimationRigBinding.SparseCompactTrackStatus.SpecialTableOnly,
        NativeAnimationRigBinding.SparseCompactTrackStatus.OutsideStoredSelectorBound,NativeAnimationRigBinding.SparseCompactTrackStatus.Absent])||
       NativeAnimationRigBinding.DiagnoseSparseCompactEligibility(compactAudit,[20],new([0],true),6)?[0] is not {TargetSelector:2,Status:NativeAnimationRigBinding.SparseCompactTrackStatus.MaskExcluded}||
       NativeAnimationRigBinding.DiagnoseSparseCompactEligibility(compactAudit,[0],new([],true),3)?[0] is not {TargetSelector:0,Status:NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible}||
       NativeAnimationRigBinding.DiagnoseSparseCompactEligibility(compactAudit,sparseKeys,new([0,0],true),3) is not null||
       NativeAnimationRigBinding.DiagnoseSparseCompactEligibility(compactAudit,sparseKeys,new([5],true),3) is not null||
       NativeAnimationRigBinding.DiagnoseSparseCompactEligibility(compactAudit,sparseKeys,sparseMask,7) is not null)
        throw new Exception("Sparse compact exact mask/bound outcome mismatch.");
    using(var sparseCancel=new CancellationTokenSource()){sparseCancel.Cancel();try{NativeAnimationRigBinding.DiagnoseSparseCompactEligibility(compactAudit,sparseKeys,sparseMask,3,sparseCancel.Token);throw new Exception("Sparse cancellation ignored");}catch(OperationCanceledException){}}
    Console.WriteLine("PASS sparse native compact statuses: owner, normal, special, absent, mask excluded, outside stored bound, malformed and cancel.");
    // Synthetic wide stream: one constant TRS, one dynamic scalar and one constant scalar,
    // two anchor windows. Independent expected native metadata offsets and values.
    (AnimationDataDocument Doc,byte[] Stream) ScalarFixture(bool badOffset=false,bool badScalar=false,bool duplicate=false,bool primaryDynamic=false,bool badIndex=false,bool badConstant=false)
    {
        const int vAt=2056,vecStart=vAt+4;var encoded=new byte[vecStart+96];var stream=new byte[128];
        void U(byte[] b,int off,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off),value);
        void F(byte[] b,int off,float value)=>BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(off),value);
        encoded[0]=(byte)(primaryDynamic?0x11:0x10);encoded[1]=0x11;encoded[2]=0x10;U(encoded,3,3);encoded[7]=0;
        F(encoded,8+4,-1);F(encoded,1032+4,1);U(encoded,vAt,6);
        F(encoded,vecStart+12,1);for(int n=0;n<4;n++){F(encoded,vecStart+32+n*4,1);if(primaryDynamic)F(encoded,vecStart+16+n*4,1);}
        U(encoded,vecStart+48,(uint)(primaryDynamic?12:0)+(badOffset?1u:0u));
        U(encoded,vecStart+52,primaryDynamic?3u:0u);U(encoded,vecStart+56,primaryDynamic?3u:0u);
        F(encoded,vecStart+80,badConstant?float.NaN:.25f);
        if(primaryDynamic)
        {
            for(int i=0;i<4;i++){stream[i]=1;stream[28+i]=1;}
            F(stream,4,10);F(stream,8,20);F(stream,12,30);F(stream,16,badScalar?float.NaN:2);
            stream[20]=0;stream[21]=128;stream[22]=255;stream[23]=0;
            stream[24]=255;stream[25]=0;stream[26]=128;stream[27]=255;
            F(stream,32,40);F(stream,36,50);F(stream,40,60);F(stream,44,4);
            stream[48]=128;stream[49]=255;stream[50]=0;stream[51]=128;
        }
        else
        {
            stream[0]=1;F(stream,4,badScalar?float.NaN:2);stream[8]=0;stream[9]=255;
            stream[10]=1;F(stream,14,4);stream[18]=128;
        }
        AnimationScalarRow Row(int i,uint key,ushort index)=>new(i,0,[new(0,4,key),new(4,2,0),new(6,2,index)]);
        AnimationScalarTable[] tables=[new("0x40",0,0,1,8,[Row(0,1,0)]),new("0x400+0x40",0,0,2,8,[Row(0,10,4),Row(1,duplicate?10u:20u,(ushort)(badIndex?7:5))])];
        AnimationDataBlock[] blocks=[new("0x2",0,3,[]),new("U32",3,4,[]),new("U8",7,1,[]),new("1024-A",8,1024,[]),new("1024-B",1032,1024,[]),new("0x200",vAt,100,[])];
        var layout=new AnimationVersion14Layout(2,1,1,0xE42,5,1,BitConverter.SingleToUInt32Bits(1f/30f),2,tables,0,0){PostTableBlocks=blocks};
        return (new AnimationDataDocument([new("ANIMDATA",14,0,0,(uint)encoded.Length,encoded)],[],encoded){Version14Layout=layout},stream);
    }
    var scalarFixtureBudget=new AssetMemoryBudget(16L*1024*1024);var sf=ScalarFixture();
    AnimationTransformSample primaryControl;
    using(var decoded=AnimationWideSamples.Read(sf.Doc,sf.Stream,scalarFixtureBudget.Reserve))
    {
        primaryControl=decoded.RawSample(0,0);var scalar=decoded.Secondary;
        if(scalar is null||decoded.SecondaryDiagnostic is not null||scalar.Tracks.Count!=2||
           scalar.RawSample(0,0)!=2||scalar.RawSample(1,0)!=1||scalar.RawSample(2,0)!=3||scalar.RawSample(3,0)!=4||
           scalar.RawSample(4,0)!=4+(128/255f*2-1)||Enumerable.Range(0,5).Any(i=>scalar.RawSample(i,1)!=.25f)||
           scalar.Sample(2.5f/30f,0)!=3.5f)throw new Exception("Synthetic native scalar anchor/delta/constant/window comparison failed.");
    }
    foreach(var malformed in new[]{ScalarFixture(badOffset:true),ScalarFixture(badScalar:true),ScalarFixture(duplicate:true),ScalarFixture(badIndex:true),ScalarFixture(badConstant:true)})
    {
        using var decoded=AnimationWideSamples.Read(malformed.Doc,malformed.Stream,scalarFixtureBudget.Reserve);
        if(decoded.Secondary is not null||string.IsNullOrWhiteSpace(decoded.SecondaryDiagnostic)||decoded.RawSample(0,0)!=primaryControl)
            throw new Exception("Malformed optional scalar data poisoned or promoted unchanged primary decode.");
    }
    using(var decoded=AnimationWideSamples.Read(sf.Doc,sf.Stream,(n,c)=>c=="secondary animation scalar samples"?throw new Deviant.Core.ArchiveException("AssetMemoryLimit","test optional cap"):scalarFixtureBudget.Reserve(n,c)))
    {if(decoded.Secondary is not null||decoded.SecondaryDiagnostic!="SecondaryScalarMemoryLimit"||decoded.RawSample(0,0)!=primaryControl)throw new Exception("Optional scalar memory refusal changed primary output.");}
    // Dynamic primary TRS regression: compare all five actual primary frames when
    // optional secondary decoding succeeds, declines, or encounters malformed bytes.
    var dynamicScalarFixture=ScalarFixture(primaryDynamic:true);
    AnimationTransformSample[] dynamicPrimary;
    using(var decoded=AnimationWideSamples.Read(dynamicScalarFixture.Doc,dynamicScalarFixture.Stream,scalarFixtureBudget.Reserve))
    {
        if(decoded.Secondary is not {} ds||ds.RawSample(4,0)!=4+(128/255f*2-1))throw new Exception("Mixed dynamic primary/secondary scalar decode failed.");
        dynamicPrimary=Enumerable.Range(0,5).Select(i=>decoded.RawSample(i,0)).ToArray();
        if(dynamicPrimary[0].Translation!=new System.Numerics.Vector4(10,20,30,0)||
           dynamicPrimary[1].Translation.X!=9||dynamicPrimary[1].Translation.Z!=31||
           dynamicPrimary[3].Translation!=new System.Numerics.Vector4(40,50,60,0))
            throw new Exception("Primary dynamic anchor/delta values changed.");
    }
    foreach(var variant in new[]{ScalarFixture(primaryDynamic:true,badOffset:true),ScalarFixture(primaryDynamic:true,badScalar:true),ScalarFixture(primaryDynamic:true,badIndex:true)})
    {
        using var decoded=AnimationWideSamples.Read(variant.Doc,variant.Stream,scalarFixtureBudget.Reserve);
        if(decoded.Secondary is not null||!Enumerable.Range(0,5).Select(i=>decoded.RawSample(i,0)).SequenceEqual(dynamicPrimary))throw new Exception("Malformed optional scalar changed dynamic primary frames.");
    }
    using(var decoded=AnimationWideSamples.Read(dynamicScalarFixture.Doc,dynamicScalarFixture.Stream,(n,c)=>c=="secondary animation scalar samples"?throw new Deviant.Core.ArchiveException("AssetMemoryLimit","test optional cap"):scalarFixtureBudget.Reserve(n,c)))
    {if(decoded.Secondary is not null||!Enumerable.Range(0,5).Select(i=>decoded.RawSample(i,0)).SequenceEqual(dynamicPrimary))throw new Exception("Optional scalar budget refusal changed dynamic primary frames.");}
    if(scalarFixtureBudget.UsedBytes!=0)throw new Exception("Synthetic scalar budget leak.");
    NativeSecondaryAnimationProjection.TargetRow[] targetRows=[new(10,1,0,0,.3f,0,0,0),new(20,0,1,2,.5f,0,0,0)];
    var targetMask=new CinematicIntervalSweep.MaskEligibility([1],false);
    var td=NativeSecondaryAnimationProjection.Diagnose(2,2,targetRows,[10,15,20],targetMask);
    if(td is null||td[0] is not {ScalarOrdinal:1,PrimarySelector:0,Status:NativeSecondaryAnimationProjection.TrackStatus.MaskExcluded}||
       td[1].Status!=NativeSecondaryAnimationProjection.TrackStatus.Absent||td[2] is not {ScalarOrdinal:0,PrimarySelector:2,Status:NativeSecondaryAnimationProjection.TrackStatus.Eligible}||
       NativeSecondaryAnimationProjection.Diagnose(2,2,[targetRows[0],targetRows[1] with{ScalarOrdinal=1}],[10],targetMask) is not null||
       NativeSecondaryAnimationProjection.Diagnose(2,2,[targetRows[0],targetRows[1] with{PrimarySelector=3}],[10],targetMask) is not null||
       NativeSecondaryAnimationProjection.Diagnose(2,2,targetRows,[10,10],targetMask) is not null||
       NativeSecondaryAnimationProjection.Diagnose(2,2,targetRows,[10],new([2],true)) is not null)throw new Exception("Exact independent secondary target/mask controls failed.");
    Console.WriteLine("PASS synthetic scalar anchor/delta/constant/cross-window, optional malformed/overbudget preserves primary, exact zero-based target/owner mask, duplicate/bounds refusal.");
    if(!NativeAnimationRigBinding.AreExperimentalSelectorsDisjoint([new ushort[]{0,1},new ushort[]{2}],[new ushort[]{0},new ushort[]{1}],2,2)||
       NativeAnimationRigBinding.AreExperimentalSelectorsDisjoint([new ushort[]{0},new ushort[]{0}],[new ushort[]{0},new ushort[]{1}],2,2)||
       NativeAnimationRigBinding.AreExperimentalSelectorsDisjoint([new ushort[]{1},new ushort[]{2}],[new ushort[]{1},new ushort[]{1}],2,2)||
       NativeAnimationRigBinding.AreExperimentalSelectorsDisjoint([new ushort[]{3}],[new ushort[]{}],2,0)||
       NativeAnimationRigBinding.AreExperimentalSelectorsDisjoint([new ushort[]{1}],[new ushort[]{0}],2,0))
        throw new Exception("Experimental distinct primary/owner/scalar collision/bound controls failed.");
    Console.WriteLine("PASS experimental separate primary/owner and scalar namespaces, disjoint order, duplicate and bound refusal.");
    // Metadata-only multi-role candidate schedule; one deterministic alternate at a time.
    var e1=new CinematicSequenceSession.ExperimentalOverlapInterval(0,10,11,0,3);var e2=new CinematicSequenceSession.ExperimentalOverlapInterval(0,12,13,3,5);
    var e3=new CinematicSequenceSession.ExperimentalOverlapInterval(1,20,21,1,8);var e4=new CinematicSequenceSession.ExperimentalOverlapInterval(2,30,31,8,9);
    var choices=new[]{e4,e2,e3,e1};bool[] blank=[true,true,true];
    if(CinematicSequenceSession.ChooseExperimentalOverlap(choices,0,blank)!=e1||CinematicSequenceSession.ChooseExperimentalOverlap(choices,1.5,blank)!=e1||
       CinematicSequenceSession.ChooseExperimentalOverlap(choices,3,blank)!=e2||CinematicSequenceSession.ChooseExperimentalOverlap(choices,Math.BitDecrement(3),blank)!=e1||
       CinematicSequenceSession.ChooseExperimentalOverlap(choices,5,blank)!=e3||CinematicSequenceSession.ChooseExperimentalOverlap(choices,8,blank)!=e4||
       CinematicSequenceSession.ChooseExperimentalOverlap(choices,9,blank) is not null||CinematicSequenceSession.ChooseExperimentalOverlap(choices.Reverse().ToArray(),3,blank)!=e2||
       CinematicSequenceSession.ChooseExperimentalOverlap(choices,3,[false,true,true])!=e3||CinematicSequenceSession.ChooseExperimentalOverlap([e1,e1,e3],1.5,blank)!=e3||
       CinematicSequenceSession.ChooseExperimentalOverlap([e1 with{End=double.NaN}],0,blank) is not null||CinematicSequenceSession.ChooseExperimentalOverlap(Enumerable.Repeat(e1,33).ToArray(),0,blank) is not null)
        throw new Exception("Experimental multi-actor half-open deterministic selection failed.");
    try{CinematicSequenceSession.ChooseExperimentalOverlap(choices,1,blank,new CancellationToken(true));throw new Exception("Experimental schedule cancellation ignored.");}catch(OperationCanceledException){}
    Console.WriteLine("PASS bounded experimental schedule: multi-role deterministic selection, distinct occurrence boundaries, reverse seek, strict slot exclusion, ambiguous pair, finite cap and cancellation.");
    CinematicSequenceSession.ExperimentalOverlapInterval[] three=[e1,e3,e4 with{Start=0,End=4}];
    if(!CinematicSequenceSession.ChooseExperimentalOverlaps(three,1.5,blank).SequenceEqual(new[]{e1,e3})||
       !CinematicSequenceSession.ChooseExperimentalOverlaps(three.Reverse().ToArray(),1.5,blank).SequenceEqual(new[]{e1,e3})||
       !CinematicSequenceSession.ChooseExperimentalOverlaps(three,1.5,[false,true,true]).SequenceEqual(new[]{e3,three[2]})||
       !CinematicSequenceSession.ChooseExperimentalOverlaps([e1,e1,e3,three[2]],1.5,blank).SequenceEqual(new[]{e3,three[2]})||
       CinematicSequenceSession.ChooseExperimentalOverlaps(Enumerable.Repeat(e1,33).ToArray(),1.5,blank).Count!=0||
       CinematicSequenceSession.ChooseExperimentalOverlaps(choices,9,blank).Count!=0)throw new Exception("Experimental simultaneous independent two-actor cap failed.");
    try{CinematicSequenceSession.ChooseExperimentalOverlaps(three,1,blank,new CancellationToken(true));throw new Exception("Experimental two-role selection cancellation ignored.");}catch(OperationCanceledException){}
    Console.WriteLine("PASS simultaneous experimental selection: two independent roles, stable ordering, cap, ambiguity, strict-slot exclusion and cancellation.");
    var alternateSameActor=e1 with{FirstAction=14,SecondAction=15};
    if(!CinematicSequenceSession.ChooseExperimentalOverlaps(three,1.5,blank,rememberedContentRefusals:[e1]).SequenceEqual(new[]{e3,three[2]})||
       !CinematicSequenceSession.ChooseExperimentalOverlaps([e1,alternateSameActor,e3,three[2]],1.5,blank,rememberedContentRefusals:[e1]).SequenceEqual(new[]{e3,three[2]})||
       CinematicSequenceSession.ChooseExperimentalOverlaps([e1,e3],1.5,blank,rememberedContentRefusals:[e1,e3]).Count!=0||
       !CinematicSequenceSession.ChooseExperimentalOverlaps(three,1.5,blank,rememberedContentRefusals:[e1 with{Start=.5}]).SequenceEqual(new[]{e1,e3}))throw new Exception("Exact cached refusal consumed a cap slot, relaxed ambiguity or matched a different occurrence.");
    Console.WriteLine("PASS remembered exact content refusal does not consume a simultaneous role slot, cannot resolve same-role ambiguity and never matches a different occurrence.");
    var profiled=CinematicIntervalSweep.Plan([new CinematicIntervalSweep.Action(1,1,0,5){Playback=p},new CinematicIntervalSweep.Action(2,1,1,3){Playback=p with{LayerName=new("StoredB",7)}}],0,5);
    if(profiled.Single(i=>i.Start==1&&i.End==3) is not {} profileOverlap||profileOverlap.UniqueActions.ContainsKey(1)||profileOverlap.OverlapReasons[1]!=CinematicIntervalSweep.OverlapKind.DifferentNamedLayers||
       !CinematicIntervalSweep.DescribeOverlap(profileOverlap.OverlapReasons[1]).Contains("unverified"))throw new Exception("Stored overlap must remain unresolved");
    Console.WriteLine("PASS exact stored layer/mask/additive/unknown classification; no newly qualified blended action");
    var intervals=CinematicIntervalSweep.Plan([new CinematicIntervalSweep.Action(1,1,0,10),new CinematicIntervalSweep.Action(2,2,0,10),new CinematicIntervalSweep.Action(3,2,3,5),new CinematicIntervalSweep.Action(4,1,6,null),new CinematicIntervalSweep.Action(5,0,8,9),new CinematicIntervalSweep.Action(6,2,2,2)],0,10);
    var before=intervals.Single(i=>i.Start==0&&i.End==2);var overlap=intervals.Single(i=>i.Start==3);var clear=intervals.Single(i=>i.Start==5);var unknownEnd=intervals.Single(i=>i.Start==6);var unknownRole=intervals.Single(i=>i.Start==8);var after=intervals.Single(i=>i.Start==9);
    if(before.UniqueActions.Count!=2||overlap.UniqueActions.Count!=1||!overlap.AmbiguousRoles.Contains(2UL)||clear.UniqueActions.Count!=2||unknownEnd.UniqueActions.Count!=1||!unknownEnd.AmbiguousRoles.Contains(1UL)||!unknownRole.UnknownRoleActive||unknownRole.UniqueActions.Count!=0||after.UnknownRoleActive||after.UniqueActions.Count!=1)throw new Exception("Half-open activity multiplicity or unknown timing guard failed.");
    var missingStart=CinematicIntervalSweep.Plan([new CinematicIntervalSweep.Action(1,1,null,4),new CinematicIntervalSweep.Action(2,2,0,10)],0,10);
    if(!missingStart[0].AmbiguousRoles.Contains(1UL)||missingStart[^1].AmbiguousRoles.Contains(1UL)||missingStart[^1].UniqueActions.Count!=1)throw new Exception("Unknown start was guessed.");
    var reversed=CinematicIntervalSweep.Plan([new CinematicIntervalSweep.Action(1,1,8,2),new CinematicIntervalSweep.Action(2,2,0,10)],0,10);
    if(reversed.Any(i=>!i.AmbiguousRoles.Contains(1UL)||i.UniqueActions.ContainsKey(1)))throw new Exception("Invalid interval was guessed inactive.");
    try{CinematicIntervalSweep.Plan(Enumerable.Range(0,513).Select(i=>new CinematicIntervalSweep.Action(i,1,0,10)).ToArray(),0,10);throw new Exception("Action cap not enforced.");}catch(InvalidDataException){}
    try{CinematicIntervalSweep.Plan(Enumerable.Range(0,400).Select(i=>new CinematicIntervalSweep.Action(i,(ulong)i+1,i/100d,10-i/100d)).ToArray(),0,10);throw new Exception("Retained interval entry cap not enforced.");}catch(InvalidDataException){}
    try{CinematicIntervalSweep.Plan([new CinematicIntervalSweep.Action(1,1,0,10)],0,10,new CancellationToken(true));throw new Exception("Cancellation not enforced.");}catch(OperationCanceledException){}
    var rev=new SourceRevision("rank-fixture","stamp");var script=new ResourceIdentity("rank-fixture",1);
    CinematicActionReference Row(ulong key,int ordinal)=>new(script,"script",ordinal,ordinal+1,"action","name",new MovieAnimationAliasKeys(key,0),new MovieTypedReference(2033,(uint)ordinal),new ResourceIdentity("rank-fixture",ordinal),new CinematicClipFrame(true,14,"fixture"),MovieAliasResolutionStatus.Unique,null,null,null,null,100,"trailer");
    var r1=Row(0x100000000UL,1);var r2=Row(0x200000000UL,2);var r3=Row(0x300000000UL,3);
    CinematicCutsceneActionClock C(CinematicActionReference row,int i,double? start,double? end,bool direct=true)=>new(i,row.Keys.Primary,start,end,direct,row);
    CinematicCutsceneEntry E(int offset,params CinematicCutsceneActionClock[] clocks)=>new CinematicCutsceneEntry(rev,script,"script",100,"trailer",offset,offset+10,"list","fixture",clocks.Length,clocks.Length,true,clocks.Length,clocks.Select(c=>c.ExactRow!).ToArray()){Activity=new(0,10,clocks)};
    ulong? GuidFor(CinematicActionReference row)=>row.Keys.Primary;
    var mixed=E(10,C(r1,1,0,10),C(r2,2,1,8),C(r3,3,3,5));var result=CinematicSequenceDiscovery.Describe(mixed,GuidFor)??throw new Exception("Rank fixture refused.");
    if(result.MaximumRoles!=3||result.OverlapSeconds!=7||result.RoleSeconds!=16)throw new Exception("Stored timing overlap totals incorrect.");
    if(CinematicSequenceDiscovery.Describe(E(20,C(r1,1,0,4),C(r2,2,4,10)),GuidFor) is not null||CinematicSequenceDiscovery.Describe(mixed,_=>1UL) is not null)throw new Exception("Touching intervals or duplicate GUID counted as overlapping distinct roles.");
    var unknown=Row(0,4);if(CinematicSequenceDiscovery.Describe(E(30,C(r1,1,0,10),C(r2,2,0,10),C(unknown,4,0,null)),GuidFor) is not null)throw new Exception("Unknown role ignored.");
    if(CinematicSequenceDiscovery.Describe(E(31,C(r1,1,0,10),C(r2,2,0,10),C(r1,3,0,null,false)),GuidFor) is not null)throw new Exception("Unqualified conflicting action ignored.");
    var rankMemory=new AssetMemoryBudget(16L*1024*1024);var rank=CinematicSequenceDiscovery.Rank(Enumerable.Range(0,140).Select(i=>mixed with{ListStart=i}).ToArray(),GuidFor,rankMemory);
    if(rank.Ranked.Count!=128||rank.Qualified!=140||rank.Ranked[0].Entry.ListStart!=0||rank.Ranked[^1].Entry.ListStart!=127||rankMemory.UsedBytes!=0)throw new Exception("Bounded ranking order or ledger wrong.");
    try{_=CinematicSequenceDiscovery.Rank([mixed],GuidFor,rankMemory,new CancellationToken(true));throw new Exception("Ranking cancellation ignored.");}catch(OperationCanceledException){}
    var r1b=Row(r1.Keys.Primary,5);var r2b=Row(r2.Keys.Primary,6);var third=Row(r1.Keys.Primary,7);
    CinematicCutsceneActionClock CC(CinematicActionReference row,int index,double? start,double? end,CinematicOverlapCensus.Profile profile=CinematicOverlapCensus.Profile.Candidate,bool direct=true)=>C(row,index,start,end,direct) with{OverlapProfile=profile};
    CinematicOverlapCensus.Binding? Bind(CinematicActionReference row)=>new(row.Keys.Primary,script,script,script,script,row!=r1b);
    var pair=E(100,CC(r1,1,0,10),CC(r1b,2,2,8));var single=pair with{Activity=null,SingleRoleOverlapActivity=pair.Activity};
    var two=E(101,CC(r1,1,0,10),CC(r1b,2,2,8),CC(r2,3,0,10),CC(r2b,4,4,6));
    var census=CinematicOverlapCensus.Analyze([single,two,E(102,CC(r1,1,0,10),CC(r1b,2,2,8,CinematicOverlapCensus.Profile.Transition)),E(103,CC(r1,1,0,10),CC(r1b,2,2,8),CC(third,3,2,8)),E(104,CC(r1,1,0,10),CC(r1b,2,2,null)),E(105,CC(r1,1,0,10),CC(r1b,2,2,8,CinematicOverlapCensus.Profile.Unknown)),E(106,CC(r1,1,0,10),CC(r1b,2,2,8,CinematicOverlapCensus.Profile.Unsupported)),E(107,CC(r1,1,0,10),CC(r1b,2,2,8) with{ExactRow=null}),E(108,CC(r1,1,0,4),CC(r1b,2,4,10)),pair with{Complete=false},pair with{Activity=null},E(109,CC(r1,1,0,10)),E(110,CC(r1,1,0,10),CC(r1,2,2,8)),E(111,CC(r1,1,0,10),CC(r1b,2,2,8),CC(unknown,3,3,4))],Bind,rankMemory);
    if(census.Lists!=14||census.CompleteLists!=13||census.MissingActivityLists!=2||census.KnownNoPairLists!=1||census.AnalyzedLists!=11||census.CandidateLists!=3||census.CandidateRoles!=4||census.CandidateActions!=8||census.DistinctObjects!=2||census.MultiCandidateRoleLists!=1||census.UnknownRoleIntervals!=1||census.RoleSeconds[CinematicOverlapCensus.Outcome.ExactMetadataCandidate]!=19||census.Spans[CinematicOverlapCensus.Outcome.MoreThanTwoActions]!=1||census.Spans[CinematicOverlapCensus.Outcome.Transition]!=1||census.Spans[CinematicOverlapCensus.Outcome.UnknownProfile]!=1||census.Spans[CinematicOverlapCensus.Outcome.UnsupportedProfileOrClock]!=1||census.Spans[CinematicOverlapCensus.Outcome.MissingExactRow]!=1||census.Spans[CinematicOverlapCensus.Outcome.RepeatedClip]!=1||rankMemory.UsedBytes!=0)throw new Exception("Same-role overlap census classification or half-open totals incorrect: "+System.Text.Json.JsonSerializer.Serialize(census with{Ranked=[],RankedLists=[]}));
    var refused=CinematicOverlapCensus.Analyze([pair,two],row=>Bind(row) is {} b?b with{ObjectGuid=1}:null,rankMemory);
    if(refused.CandidateLists!=1||refused.Spans[CinematicOverlapCensus.Outcome.MissingOrAmbiguousBinding]==0||CinematicOverlapCensus.Analyze([pair],row=>Bind(row) is {} b?b with{StrictAnchor=false}:null,rankMemory).Spans[CinematicOverlapCensus.Outcome.NoStrictAnchor]!=1||CinematicOverlapCensus.Analyze([pair],_=>null,rankMemory).Spans[CinematicOverlapCensus.Outcome.MissingOrAmbiguousBinding]!=1)throw new Exception("Binding collision, missing or strict anchor counted as candidate.");
    var rankedCensus=CinematicOverlapCensus.Analyze(Enumerable.Range(0,140).Select(i=>pair with{ListStart=i}).ToArray(),Bind,rankMemory);
    if(rankedCensus.CandidateLists!=140||rankedCensus.Ranked.Count!=128||rankedCensus.Ranked[0].Entry.ListStart!=0||rankedCensus.Ranked[^1].Entry.ListStart!=127||rankMemory.UsedBytes!=0)throw new Exception("Census rank cap or ledger incorrect.");
    {
      var all=Enumerable.Range(0,140).Select(i=>pair with{ListStart=i}).ToArray();
      var firstKeys=rankedCensus.Ranked.Select(CinematicOverlapQualification.KeyFor).ToArray();
      var history=firstKeys.ToDictionary(x=>x,_=>CinematicOverlapQualification.Qualification.SampledReferenceLocal);
      history[firstKeys[0]]=CinematicOverlapQualification.Qualification.BudgetRefused;
      var next=CinematicOverlapQualification.RankContinuation(all,Bind,history,rankMemory);
      if(next.RetryDeferred||next.Census.RankedEligibleSpans!=12||next.Census.Ranked.Count!=12||next.Census.Ranked[0].Entry.ListStart!=128||next.Census.Ranked[^1].Entry.ListStart!=139||next.Census.CandidateLists!=140||!next.Census.RankedLists.SequenceEqual(rankedCensus.RankedLists)||next.MaximumOccurrences!=16||rankMemory.UsedBytes!=0)throw new Exception("Fresh continuation stopped at top128, retried transient too early, or changed ordinary rank.");
      foreach(var c in next.Census.Ranked)history.Add(CinematicOverlapQualification.KeyFor(c),CinematicOverlapQualification.Qualification.UnsupportedClip);
      var retry=CinematicOverlapQualification.RankContinuation(all,Bind,history,rankMemory);
      if(!retry.RetryDeferred||retry.Census.RankedEligibleSpans!=1||CinematicOverlapQualification.KeyFor(retry.Census.Ranked.Single())!=firstKeys[0]||retry.Census.CandidateLists!=140||rankMemory.UsedBytes!=0)throw new Exception("Deferred retry did not wait for fresh eligibility or lost exact identity.");
      history[firstKeys[0]]=CinematicOverlapQualification.Qualification.SampledReferenceLocal;
      var exhausted=CinematicOverlapQualification.RankContinuation(all,Bind,history,rankMemory);
      if(exhausted.RetryDeferred||exhausted.Census.RankedEligibleSpans!=0||exhausted.Census.CandidateLists!=140)throw new Exception("Settled exact spans repeated or changed candidate totals.");
      try{_=CinematicOverlapQualification.RankContinuation(all,Bind,history,rankMemory,new CancellationToken(true));throw new Exception("Continuation cancellation ignored.");}catch(OperationCanceledException){}
      var key=firstKeys[0];if(!CinematicOverlapQualification.RankedForContinuation(key with{Start=key.Start+.001},history,false)||!CinematicOverlapQualification.RankedForContinuation(key with{First=key.First with{NativeId=key.First.NativeId+1}},history,false)||!CinematicOverlapQualification.RankedForContinuation(key with{Role=key.Role+1},history,false))throw new Exception("Exact occurrence identity collapsed distinct authored intervals/native IDs/roles.");
      try{_=CinematicOverlapQualification.RankContinuation(all,Bind,new Dictionary<CinematicOverlapQualification.ExactOccurrenceKey,CinematicOverlapQualification.Qualification>{{key with{Revision=key.Revision with{PhysicalSourceStamp="foreign"}},CinematicOverlapQualification.Qualification.SampledReferenceLocal}},rankMemory);throw new Exception("Stale continuation source admitted.");}catch(Deviant.Core.ArchiveException e)when(e.Code=="SourceChanged"){}      Console.WriteLine("PASS fresh continuation beyond top128, unchanged default/list aggregates, exact identities and deferred-only retry after fresh exhaustion.");
    }
    try{_=CinematicOverlapCensus.Analyze([pair],Bind,rankMemory,new CancellationToken(true));throw new Exception("Census cancellation ignored.");}catch(OperationCanceledException){}
    Console.WriteLine("PASS metadata-only same-role overlap census, exact binding/transition/unknown/multiplicity/half-open/rank and budget guards.");
    if(census.RankedLists.Count!=3||!census.RankedLists.Select(c=>c.Entry.ListStart).SequenceEqual(new[]{101,100,111})||!census.RankedLists.Select(c=>c.ActorSeconds).SequenceEqual(new[]{8d,6d,5d})||census.RankedLists[0].Roles!=2||census.RankedLists[0].Actions!=4||census.RankedLists[1].Roles!=1||census.RankedLists[1].Actions!=2||census.RankedLists[1].Spans!=1||census.RankedLists[1].SingleStoredRoleLabel is not null)throw new Exception("Distinct per-list combined candidate summaries lost exact role/span totals or ranked order.");
    {
      ResourceIdentity Id(long n,string? member=null)=>new("plan-fixture",n,member);
      var planRevision=new SourceRevision("plan-fixture","immutable");
      CinematicOverlapQualification.Clip Clip(long n)=>new(Id(n),(uint)n,new(Id(n),1,8));
      CinematicOverlapQualification.Rig Rig(long n)=>new(Id(n),Id(n+1),Id(n+1,"skeleton"),Id(n+1,"node"),(uint)n,new string('a',64));
      CinematicOverlapQualification.Request Read(long n,long bytes)=>new(Id(n),29,(uint)n,"fixture",0,bytes,bytes);
      CinematicOverlapQualification.Candidate Candidate(long rig,long clip,long script,double seconds,long sharedCost=100,long occurrenceCost=10)
      {
        var a=Clip(clip);var b=Clip(clip+1);var target=Rig(rig);
        CinematicOverlapQualification.ActionReceipt Action(int index,CinematicOverlapQualification.Clip c)=>new(index,index*10,index*10+5,new string('b',64),c,Id(999),Id(998),new(Id(999),0,8),new(target.Catalog,0,9));
        return new(new(target,a,b),new(planRevision,Id(script),new string('c',64),0,100,new string('d',64),7,8,"fixture",0,seconds,Action(0,a),Action(1,b),[Read(script,occurrenceCost)]),[Read(rig,sharedCost)]);
      }
      var p1=Candidate(1,100,1000,40);var p2=Candidate(1,100,1001,30);var p3=Candidate(1,200,1002,90);var p4=Candidate(2,300,1003,20);
      var plan=CinematicOverlapQualification.Plan([p1,p2,p3,p4,p1],5,0,rankMemory);
      if(plan.Groups.Count!=3||plan.Groups[0].Pair!=p3.Pair||plan.Groups[1].Pair!=p4.Pair||plan.Groups[2].Pair!=p1.Pair||plan.Groups[2].Occurrences.Count!=2||plan.Groups[2].RequestedBytes!=120||plan.RequestedBytes!=340||plan.DeferredSpans!=1||rankMemory.UsedBytes!=0)throw new Exception("Bulk plan grouping, exact occurrence dedup, diversity or shared costs failed.");
      var reverse=CinematicOverlapQualification.Plan([p4,p3,p2,p1,p1],5,0,rankMemory);
      if(!reverse.Groups.Select(g=>g.Pair).SequenceEqual(plan.Groups.Select(g=>g.Pair)))throw new Exception("Bulk plan depends on input ordering.");
      var limited=CinematicOverlapQualification.Plan([p3,p4],2,0,rankMemory,maximumBytes:110);
      if(limited.Groups.Count!=1||limited.RequestedBytes!=110||limited.DeferredSpans!=1)throw new Exception("Bulk planned read cap ignored.");
      var caps=CinematicOverlapQualification.Plan(Enumerable.Range(0,30).Select(i=>Candidate(i/2+10,100+i/2*2,2000+i,20)).ToArray(),30,0,rankMemory);
      if(caps.Groups.Count!=8||caps.Groups.Sum(g=>g.Occurrences.Count)!=16||caps.DeferredSpans!=14||rankMemory.UsedBytes!=0)throw new Exception("Bulk group/occurrence caps failed.");
      var invalid=CinematicOverlapQualification.Plan([p1 with{Occurrence=p1.Occurrence with{End=double.NaN}},p2 with{Shared=[Read(1,long.MaxValue)]}],2,0,rankMemory);
      if(invalid.Groups.Count!=0||invalid.RequestedBytes!=0)throw new Exception("Invalid bulk planning input admitted.");
      try{_=CinematicOverlapQualification.Plan([p1],1,0,rankMemory,new CancellationToken(true));throw new Exception("Bulk plan cancellation ignored.");}catch(OperationCanceledException){}
      using(var scarce=rankMemory.Reserve(15L*1024*1024,"planner pressure")){try{_=CinematicOverlapQualification.Plan([p1],1,0,rankMemory);throw new Exception("Bulk planning budget ignored.");}catch(Deviant.Core.ArchiveException e)when(e.Code=="AssetMemoryLimit"){}if(rankMemory.UsedBytes!=scarce.Bytes)throw new Exception("Bulk planning budget leaked.");}
      {
        var key=CinematicOverlapQualification.KeyFor(p1.Pair,p1.Occurrence);
        var empty=new Dictionary<CinematicOverlapQualification.ExactOccurrenceKey,CinematicOverlapQualification.Qualification>();
        CinematicOverlapQualification.BatchResult Batch(CinematicOverlapQualification.Candidate c,CinematicOverlapQualification.Qualification outcome)=>new("fixture",[new(c.Pair,[new(c.Occurrence,outcome,null)])],0,false);
        var transient=CinematicOverlapQualification.MergeReceipts(empty,Batch(p1,CinematicOverlapQualification.Qualification.BudgetRefused),planRevision);
        if(transient.Count!=1||CinematicOverlapQualification.Settled(transient[key])||CinematicOverlapQualification.RankedForContinuation(key,transient,false)||!CinematicOverlapQualification.RankedForContinuation(key,transient,true)||empty.Count!=0)throw new Exception("Budget refusal memoized as content or altered prior history.");
        var qualified=CinematicOverlapQualification.MergeReceipts(transient,Batch(p1,CinematicOverlapQualification.Qualification.SampledReferenceLocal),planRevision);
        var next=CinematicOverlapQualification.MergeReceipts(qualified,Batch(p2,CinematicOverlapQualification.Qualification.UnsupportedClip),planRevision);
        if(next.Count!=2||qualified.Count!=1||next.Values.Count(CinematicOverlapQualification.Settled)!=2||CinematicOverlapQualification.KeyFor(p2.Pair,p2.Occurrence)==key)throw new Exception("Exact repeated pair occurrences collapsed or prior receipts mutated.");
        void RefusedMerge(Action f){try{f();throw new Exception("Invalid continuation merge admitted.");}catch(InvalidDataException){}}
        RefusedMerge(()=>CinematicOverlapQualification.MergeReceipts(next,Batch(p1,CinematicOverlapQualification.Qualification.BudgetRefused),planRevision));
        RefusedMerge(()=>CinematicOverlapQualification.MergeReceipts(empty,new("fixture",[new(p1.Pair,[new(p1.Occurrence,CinematicOverlapQualification.Qualification.UnsupportedClip,null),new(p1.Occurrence,CinematicOverlapQualification.Qualification.UnsupportedClip,null)])],0,false),planRevision));
        RefusedMerge(()=>CinematicOverlapQualification.MergeReceipts(empty,Batch(p1 with{Occurrence=p1.Occurrence with{Revision=planRevision with{PhysicalSourceStamp="foreign"}}},CinematicOverlapQualification.Qualification.UnsupportedClip),planRevision));
        var full=Enumerable.Range(0,CinematicOverlapQualification.MaximumRetainedOccurrences).ToDictionary(i=>key with{ListStart=i+10000},_=>CinematicOverlapQualification.Qualification.SampledReferenceLocal);
        RefusedMerge(()=>CinematicOverlapQualification.MergeReceipts(full,Batch(p1,CinematicOverlapQualification.Qualification.UnsupportedClip),planRevision));
        if(CinematicOverlapQualification.Plan([p1,p2,p3,p4],4,0,rankMemory,maximumOccurrences:1).Groups.Sum(g=>g.Occurrences.Count)!=1||rankMemory.UsedBytes!=0)throw new Exception("Remaining receipt capacity not respected.");
        Console.WriteLine("PASS bounded immutable receipt merge, transient retry, repeated pair exact occurrences, duplicate/foreign/cap refusal and remaining batch capacity.");
      }
      var stamp=new Deviant.Core.FileStamp(true,"fixture",50,1,1,true);string approvedPlan=CinematicOverlapQualification.Digest(plan);
      var correctedPlan=CinematicOverlapQualification.ChargeIndexVerification(plan,stamp,approvedPlan,50);
      if(correctedPlan.RequestedBytes!=490||correctedPlan.IndexVerificationBytes!=50||correctedPlan.Groups[0].RequestedBytes!=160||CinematicOverlapQualification.Digest(plan)!=approvedPlan||correctedPlan.Groups[0].Shared!=plan.Groups[0].Shared)throw new Exception("Full index charge changed reviewed resources or miscounted bytes.");
      foreach(var invalidStamp in new[]{stamp with{Reliable=false},stamp with{Exists=false},stamp with{Length=51}}){try{_=CinematicOverlapQualification.ChargeIndexVerification(plan,invalidStamp,approvedPlan,50);throw new Exception("Unsafe or changed index stamp accepted.");}catch(Deviant.Core.ArchiveException e)when(e.Code=="SourceChanged"){} }
      try{_=CinematicOverlapQualification.ChargeIndexVerification(plan,stamp,new string('0',64),50);throw new Exception("Changed manifest accepted.");}catch(Deviant.Core.ArchiveException e)when(e.Code=="SourceChanged"){}
      try{_=CinematicOverlapQualification.ChargeIndexVerification(plan,stamp with{Length=512L*1024*1024},approvedPlan,512L*1024*1024);throw new Exception("Index verification cap ignored.");}catch(CinematicOverlapQualification.ReadLimitException){}
      var guard=new CinematicOverlapQualification.RequestGuard(200);
      void Refuse(Action f){try{f();throw new Exception("Read admission guard bypassed.");}catch(CinematicOverlapQualification.ReadLimitException){}}
      Refuse(()=>guard.Admit("VerificationRead",1));guard.Begin(correctedPlan.Groups[0]);guard.Admit("VerificationRead",50);Refuse(()=>guard.Begin(correctedPlan.Groups[1]));Refuse(()=>guard.Admit("ArchiveRead",111));if(guard.GroupRequestedBytes!=50||guard.End()!=50||guard.Active||guard.TotalRequestedBytes!=50)throw new Exception("Group refusal accounting changed.");
      Refuse(()=>guard.Begin(correctedPlan.Groups[1]));guard.Begin(correctedPlan.Groups[1] with{RequestedBytes=150});guard.Admit("ArchiveRead",150);Refuse(()=>guard.Admit("ArchiveRead",1));if(guard.End()!=150||guard.TotalRequestedBytes!=200||guard.Active)throw new Exception("Total refusal accounting changed.");
      if(CinematicOverlapQualification.ResourceAllowanceForIndex(stamp)!=512L*1024*1024-400)throw new Exception("Dynamic compatibility allowance omitted full eight index charges.");
      try{_=CinematicOverlapQualification.ResourceAllowanceForIndex(stamp with{Reliable=false});throw new Exception("Unreliable dynamic index accepted.");}catch(Deviant.Core.ArchiveException e)when(e.Code=="SourceChanged"){}
      try{_=CinematicOverlapQualification.ResourceAllowanceForIndex(stamp with{Length=512L*1024*1024});throw new Exception("Dynamic index budget bypassed.");}catch(CinematicOverlapQualification.ReadLimitException){}
      int upstream=0,local=0;using(var outer=AssetLoadDiagnostics.UseArchiveReadAdmission((_,n)=>{upstream++;if(n==2)throw new CinematicOverlapQualification.ReadLimitException("upstream refuses");}))
      {
        using(var inner=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,n)=>{local++;if(n==3)throw new CinematicOverlapQualification.ReadLimitException("local refuses");}))
        {
          AssetLoadDiagnostics.Measure("VerificationRead",requestedBytes:1)?.Dispose();
          Refuse(()=>AssetLoadDiagnostics.Measure("VerificationRead",requestedBytes:2)?.Dispose());
          Refuse(()=>AssetLoadDiagnostics.Measure("VerificationRead",requestedBytes:3)?.Dispose());
          if(upstream!=3||local!=2)throw new Exception("Composed admission removed/refused upstream guard ordering.");
        }
        AssetLoadDiagnostics.Measure("VerificationRead",requestedBytes:1)?.Dispose();if(upstream!=4||local!=2)throw new Exception("Composed admission scope did not restore upstream.");
      }
      Console.WriteLine("PASS dynamic full-index allowance and composed upstream/local admission refusal/restoration.");
      Console.WriteLine("PASS exact reviewed index charge, reliable stamp/digest guards, full group and total admission/refusal accounting.");      Console.WriteLine("PASS bulk manifest pure grouping/dedup/rig diversity/stable order, exact caps, malformed cost, cancellation and budget cleanup.");
    }
    var cappedLists=CinematicOverlapCensus.Analyze(Enumerable.Range(0,530).Select(i=>pair with{ListStart=i}).ToArray(),Bind,rankMemory);
    if(cappedLists.CandidateLists!=530||cappedLists.RankedLists.Count!=CinematicOverlapCensus.MaximumRankedLists||cappedLists.RankedLists[0].Entry.ListStart!=0||cappedLists.RankedLists[^1].Entry.ListStart!=511||cappedLists.RankedLists.Select(c=>c.Entry.ListStart).Distinct().Count()!=512||rankMemory.UsedBytes!=0)throw new Exception("Combined list result cap/order/budget failed.");
    using(var scarce=rankMemory.Reserve(12L*1024*1024,"fixture pressure")){try{_=CinematicOverlapCensus.Analyze([pair],Bind,rankMemory);throw new Exception("Combined metadata budget bypassed.");}catch(Deviant.Core.ArchiveException e)when(e.Code=="AssetMemoryLimit"){}if(rankMemory.UsedBytes!=scarce.Bytes)throw new Exception("Refused census leaked memory.");}
    Console.WriteLine("PASS distinct combined candidate list summaries and ranked paging cap, honest actor time, budget refusal/cleanup.");
    var adjacent=E(112,CC(r1,1,0,4),CC(third,3,4,10),CC(r1b,2,0,10));adjacent=adjacent with{Activity=null,SingleRoleOverlapActivity=adjacent.Activity};
    if(!ReferenceEquals(CinematicOverlapCensus.FindSingleActorAnchor(adjacent,row=>Bind(row) is {} b?b with{StrictAnchor=true}:null),r1b)||CinematicOverlapCensus.FindSingleActorAnchor(adjacent,_=>null) is not null||CinematicOverlapCensus.FindSingleActorAnchor(adjacent with{Complete=false},Bind) is not null||CinematicOverlapCensus.FindSingleActorAnchor(two,Bind) is not null||!ReferenceEquals(CinematicOverlapCensus.FindSingleActorAnchor(E(113,CC(r1,1,0,4),CC(third,3,4,10),CC(r1b,2,0,10),CC(r2,4,0,10)),row=>Bind(row) is {} b?b with{StrictAnchor=true}:null),r1b)||CinematicSequenceDiscovery.Describe(adjacent,GuidFor) is not null)throw new Exception("Single role exact shared anchor or separate ranked multi-role gate failed.");
    var oneIntervals=new[]{new CinematicSequenceSession.ExperimentalOverlapInterval(0,1,2,0,4),new CinematicSequenceSession.ExperimentalOverlapInterval(0,2,3,4,10)};
    if(CinematicSequenceSession.ChooseExperimentalOverlaps(oneIntervals,Math.BitDecrement(4d),[true]).Single()!=oneIntervals[0]||CinematicSequenceSession.ChooseExperimentalOverlaps(oneIntervals,4,[true]).Single()!=oneIntervals[1]||CinematicSequenceSession.ChooseExperimentalOverlaps(oneIntervals,10,[true]).Count!=0||CinematicSequenceSession.ChooseExperimentalOverlaps(oneIntervals,4,[false]).Count!=0)throw new Exception("Single-role opt-in half-open schedule failed.");
    Console.WriteLine("PASS single-role strict anchor ranking and half-open one-slot opt-in; multi-role ranking unchanged.");
    var cacheMemory=new AssetMemoryBudget(16L*1024*1024);using(var cache=new BoundedAlternateClipCache<ResourceIdentity,AssetMemoryBudget.Reservation>())
    {
      var a=new ResourceIdentity("source",123);var b=new ResourceIdentity("source",124);var foreign=new ResourceIdentity("foreign",123);
      var first=await cache.AdmitAsync(a,_=>Task.FromResult(cacheMemory.Reserve(65536,"alternate fixture")));
      if(cache.Count!=1||!ReferenceEquals(cache.Find(a),first)||cache.Find(foreign) is not null||cacheMemory.UsedBytes!=65536)throw new Exception("Alternate exact identity cache mismatch.");
      var same=await cache.AdmitAsync(a,_=>throw new Exception("Already admitted exact clip reopened."));if(!ReferenceEquals(first,same))throw new Exception("Cached exact clip substituted.");
      try{_=await cache.AdmitAsync(b,_=>{if(cacheMemory.UsedBytes!=0)throw new Exception("Old alternate retained during new admission.");throw new InvalidDataException("fixture refusal");});throw new Exception("Refused clip returned stale pose.");}catch(InvalidDataException){}
      if(cache.Count!=0||cacheMemory.UsedBytes!=0||cache.Find(a) is not null)throw new Exception("Refused alternate retained old clip or budget.");
      using(var cancel=new CancellationTokenSource())
      {
        try{_=await cache.AdmitAsync(b,_=>{var lease=cacheMemory.Reserve(32768,"alternate fixture");cancel.Cancel();return Task.FromResult(lease);},cancel.Token);throw new Exception("Cancelled alternate admitted.");}catch(OperationCanceledException){}
      }
      if(cache.Count!=0||cacheMemory.UsedBytes!=0)throw new Exception("Late cancelled alternate leaked.");
      _=await cache.AdmitAsync(a,_=>Task.FromResult(cacheMemory.Reserve(16384,"alternate fixture")));
      _=await cache.AdmitAsync(b,_=>{if(cacheMemory.UsedBytes!=0)throw new Exception("Cache exceeded single slot.");return Task.FromResult(cacheMemory.Reserve(32768,"alternate fixture"));});
      if(cache.Count!=1||cache.Find(a) is not null||cacheMemory.UsedBytes!=32768)throw new Exception("Alternate eviction proof failed.");
    }
    if(cacheMemory.UsedBytes!=0)throw new Exception("Alternate cache disposal leaked.");
    var gridClock=MoviePhysicalTiming.FromRaw(220266.65625f,0,234133.328125f);
    var gridSpec=new AuthoredCinematicSegmentSpec(gridClock,new MovieAnimationTiming(1,1,0,416));
    float period=1f/30f;var sourceTiming=new Deviant.Formats.Animation.AnimationVersion14Timing(417,period,417*period);
    var corrected=gridSpec.Bind(sourceTiming)??throw new Exception("Proven integer 30fps terminal normalization refused.");
    if(!corrected.UsesNativeGridTerminalNormalization||corrected.SourceSeconds(0)!=0||corrected.SourceSeconds(corrected.Duration)!=416*period||corrected.SourceSeconds(Math.BitDecrement(corrected.Duration))!=416*period)throw new Exception("Proven terminal representation did not normalize to exact authored frame.");
    double interior=corrected.Duration*.4;float rawInterior=((float)((corrected.TimelineStart+interior)*1000)-(float)(corrected.TimelineStart*1000))/1000f;
    if(corrected.SourceSeconds(interior)!=rawInterior)throw new Exception("Normalization changed ordinary interior native chronology.");
    var oneFrameTooLong=MoviePhysicalTiming.FromRaw(220266.65625f,0,234166.65625f);
    double nonGridEnd=gridClock.EndSeconds!.Value+0.0000001;var nonGrid=gridClock with{EndSeconds=nonGridEnd,DurationSeconds=nonGridEnd-gridClock.StartSeconds!.Value};
    var negativeProfiles=new[]{
      new AuthoredCinematicSegmentSpec(oneFrameTooLong,gridSpec.Animation),gridSpec with{Clock=nonGrid},
      gridSpec with{Animation=gridSpec.Animation with{EndFrame=415}},
      gridSpec with{Animation=gridSpec.Animation with{EndFrame=415.99f}},
      gridSpec with{Animation=gridSpec.Animation with{Speed=MathF.BitIncrement(1f)}},
      gridSpec with{Animation=gridSpec.Animation with{Speed=-1f}},
      gridSpec with{Animation=gridSpec.Animation with{Loops=2}},
      gridSpec with{Clock=gridClock with{LocalOffsetSeconds=.000001d}},
      gridSpec with{Clock=gridClock with{EndSeconds=null,DurationSeconds=null}},
      gridSpec with{Clock=gridClock with{LocalOffsetSeconds=null}}
    };
    if(negativeProfiles.Any(s=>s.Bind(sourceTiming) is not null)||gridSpec.Bind(sourceTiming with{Period=MathF.BitDecrement(period)}) is not null||gridSpec.Bind(sourceTiming with{Count=416}) is not null||gridSpec.Bind(sourceTiming with{Duration=13f}) is not null)throw new Exception("Terminal normalization admitted non-grid, genuine overflow, wrong period/count/duration/speed/offset, loop, reverse or unknown profile.");
    try{_=corrected.SourceSeconds(Math.BitIncrement(corrected.Duration));throw new Exception("Out-of-window elapsed time accepted.");}catch(ArgumentOutOfRangeException){}
    var ordinaryGrid=new AuthoredCinematicSegmentSpec(MoviePhysicalTiming.FromRaw(0,0,1000),new MovieAnimationTiming(1,1,0,60)).Bind(new(61,period,61*period));
    if(ordinaryGrid is null||ordinaryGrid.UsesNativeGridTerminalNormalization||ordinaryGrid.SourceSeconds(.5)!=.5f)throw new Exception("Ordinary valid profile changed.");
    await CheckHiddenClockAsync(ordinaryGrid,(_,_,ct)=>ct.ThrowIfCancellationRequested(),.5,CancellationToken.None);
    Console.WriteLine("PASS archive-free hidden playback default, toggle, reverse and cancelled pending frame.");
    Console.WriteLine("PASS native grid terminal proof: exact integer frames/period/endpoints and ULP-only correction, interior unchanged, genuine and unsupported overflow still rejected.");
    Console.WriteLine("PASS alternate cache exact identity, single slot eviction-before-load, refusal, late cancellation, budget cleanup.");
    Console.WriteLine("PASS rank metadata: full-width roles, distinct GUID, exact half-open overlap, conflicting unknown/ineligible action, cap and ledger.");
    Console.WriteLine("PASS pure exact role interval sweep: partial overlaps, half-open boundary, zero length, unknown role/end, capacity and cancellation; no archive opened.");exit=0;return;
   }
   var snapshot=await new ArchiveReader().OpenAsync(args[0]);var budget=new AssetMemoryBudget(args.Length>1&&args[1]=="--library"?2L*1024*1024*1024:AssetMemoryBudget.DefaultMaximumBytes);var view=new AnimationRecordView();await view.LoadAsync(snapshot,default,budget);
   if(args.Length>1&&args[1]=="--segment-preview")
   {
    // Independent synthetic admission: absent, duplicate, nonmonotone and capped channels never become guessed values.
    MovieShotCurve Curve(string name,params MovieCurveKey[] keys)=>new(1,ReadOnlyMemory<byte>.Empty,name,keys);
    MovieCurveKey Key(float t,float v)=>new(t,v,0,0,0,0);
    var primary=new MovieShotCurveBlock(1,ReadOnlyMemory<byte>.Empty,"fixture",ReadOnlyMemory<byte>.Empty,"Fixture",[
      Curve("Pos X",Key(0,10)),Curve("Pos Y",Key(0,20)),Curve("Pos Y",Key(0,30)),Curve("Pos Z"),
      Curve("Rot X",Key(0,10),Key(.5f,20)),Curve("Rot Y",Key(1,10),Key(0,20)),Curve("Fov",Key(0,38))]);
    var shot=new MovieShotEntry(0,0,primary,7,0,0,[],[],17,0,[]);
    var act=new MovieTimelineAction(0,1,2,0xfbc,"MOVIE_PLAY_SHOT_ACTION",6,1000,1000,2000,1000,null,ReadOnlyMemory<byte>.Empty){Shot=new MovieShotAction(0,[shot],0)};
    var cameraProfile=StoredCameraProfile.Create(act,100)??throw new Exception("Synthetic stored camera profile refused.");
    var camera=cameraProfile.Sample(1.25)??throw new Exception("Synthetic stored camera sample refused.");
    if(camera.LocalSeconds!=1.25||!camera.RelativeTarget||camera.Values[0].Value!=10||camera.Values[1].Value is not null||camera.Values[2].Value is not null||camera.Values[3].Value!=20||!camera.Values[3].EndpointHeld||camera.Values[4].Value is not null||camera.Values[5].Value is not null||camera.Values[6].Value!=38||!camera.Describe().Contains("target unresolved")||cameraProfile.Sample(2) is not null||cameraProfile.Sample(.999) is not null||cameraProfile.Sample(double.NaN) is not null||StoredCameraProfile.Create(act,0) is not null||StoredCameraProfile.Create(act with{StoredEnd=-1},100) is not null||StoredCameraProfile.Create(act with{Shot=new MovieShotAction(0,[shot,shot],0)},100) is not null)throw new Exception("Synthetic curve admission, cutoff, relative or units guard failed.");
    Console.WriteLine("PASS stored camera missing/duplicate/nonmonotone, relative target, endpoint hold, finite half-open interval, single entry and cap guards.");
    await using var playback=new AnimationPlaybackView();
    var spec=new AuthoredCinematicSegmentSpec(Deviant.Formats.Narrative.MoviePhysicalTiming.FromRaw(10000,1000,12000),new(1,1,0,240));
    var segment=spec.Bind(new Deviant.Formats.Animation.AnimationVersion14Timing(301,.033333335f,10.000001f))??throw new Exception("Exact WPF segment fixture refused.");
    var slider=(Slider)playback.FindName("PositionSlider");var label=(TextBlock)playback.FindName("TimeText");var samples=new List<float>();
    Task Update(double elapsed,bool _,CancellationToken ct){ct.ThrowIfCancellationRequested();samples.Add(segment.SourceSeconds(elapsed));return Task.CompletedTask;}
    await playback.SetClipAsync(segment.Duration,Update,storedSegment:segment);
    if(slider.Maximum!=segment.Duration||MathF.Abs(samples[^1]-1)>1e-6f||!label.Text.Contains("Cutscene")||!label.Text.Contains("source"))throw new Exception("Segment slider/time label not bound.");
    slider.Value=segment.Duration;await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
    if(MathF.Abs(samples[^1]-3)>1e-5f||!label.Text.Contains("12")||label.ToolTip is not string hint||!hint.Contains("full source clip"))throw new Exception("Segment end/source time/export label incorrect.");
    var restore=typeof(AnimationPlaybackView).GetMethod("RestorePausedPositionAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
    await (Task)restore.Invoke(playback,[segment.Duration*.25])!;
    if(MathF.Abs(samples[^1]-1.5f)>1e-6f||!label.Text.Contains("10.5"))throw new Exception("Paused segment playhead restore lost timing.");
    var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var published=new List<double>();
    await playback.SetClipAsync(segment.Duration,async(elapsed,_,ct)=>{if(elapsed>1.5){started.TrySetResult();await release.Task;}ct.ThrowIfCancellationRequested();published.Add(elapsed);},storedSegment:segment);
    slider.Value=1.9;await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    slider.Value=.25;release.TrySetResult();
    for(int i=0;i<100&&published.LastOrDefault()!=.25;i++)await Task.Delay(10);
    await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
    if(published.Contains(1.9)||published.LastOrDefault()!=.25||!label.Text.Contains("10.25"))throw new Exception("Late forward seek published over backward seek.");
    Console.WriteLine("PASS delayed forward seek invalidated; backward pose/time published together.");
    await playback.SetClipAsync(10,(_,_,_)=>Task.CompletedTask);
    if(slider.Maximum!=10||label.Text.Contains("Cutscene")||label.ToolTip is not null)throw new Exception("Ordinary clip failed to restore full-source mode.");
    try{await playback.SetClipAsync(segment.Duration,(_,_,ct)=>Task.FromException(new OperationCanceledException(ct)),storedSegment:segment);throw new Exception("Cancel ignored.");}catch(OperationCanceledException){}
    if(slider.IsEnabled||label.Text.Contains("Cutscene")||label.ToolTip is not null)throw new Exception("Canceled segment retained stale controls.");
    await view.DisposeAsync();if(budget.UsedBytes!=0)throw new Exception("Workspace ledger retained.");
    Console.WriteLine("PASS stored segment time/source scrub, full-source ordinary mode, cancel/clear, no visible window.");exit=0;return;
   }
   if(args.Length>1&&args[1]=="--owner-motion")
   {
    await using var playback=new AnimationPlaybackView();
    var toggle=(CheckBox)playback.FindName("InPlaceToggle");var hint=(TextBlock)playback.FindName("OwnerMotionHint");
    var frames=new List<bool>();
    Task Update(double seconds,bool inPlace,CancellationToken ct){ct.ThrowIfCancellationRequested();frames.Add(inPlace);return Task.CompletedTask;}
    await playback.SetClipAsync(2,Update,ownerOnly:true);
    if(toggle.IsChecked!=false||frames.LastOrDefault()!=false||hint.Visibility!=Visibility.Visible||!hint.Text.Contains("stored root"))throw new Exception("Proven owner-only clip did not reveal its root motion by default.");
    await playback.SetClipAsync(2,Update,ownerOnly:false);
    if(toggle.IsChecked!=true||frames.LastOrDefault()!=true||hint.Visibility!=Visibility.Collapsed)throw new Exception("Ordinary character lost in-place default after automatic owner preference.");
    await playback.SetClipAsync(2,Update,ownerOnly:true);
    toggle.IsChecked=true;await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
    if(frames.LastOrDefault()!=true||!hint.Text.Contains("hides that movement"))throw new Exception("Manual in-place override or root hint failed.");
    await playback.SetClipAsync(2,Update,ownerOnly:true);
    if(toggle.IsChecked!=true||frames.LastOrDefault()!=true)throw new Exception("Manual in-place preference was overwritten by another owner clip.");
    await playback.SetClipAsync(2,Update,ownerOnly:false);
    toggle.IsChecked=false;await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
    await playback.SetClipAsync(2,Update,ownerOnly:false);
    if(toggle.IsChecked!=false||frames.LastOrDefault()!=false||hint.Visibility!=Visibility.Collapsed)throw new Exception("Manual ordinary character preference not preserved.");
    try{await playback.SetClipAsync(2,(_,_,ct)=>Task.FromException(new OperationCanceledException(ct)),ownerOnly:true);throw new Exception("Cancelled owner clip accepted.");}
    catch(OperationCanceledException){}
    if(hint.Visibility!=Visibility.Collapsed||((Button)playback.FindName("PlayButton")).IsEnabled)throw new Exception("Cancelled owner clip retained controls/hint.");
    await playback.SetClipAsync(2,Update,ownerOnly:false);
    if(toggle.IsChecked!=false||frames.LastOrDefault()!=false)throw new Exception("Cancel changed explicit preference.");
    await view.DisposeAsync();if(budget.UsedBytes!=0)throw new Exception("Owner-motion fixture retained workspace budget.");
    Console.WriteLine("PASS owner-only default off, ordinary default restored, explicit toggle sticky both ways, canceled clip clears hint/controls, no visible window.");exit=0;return;
   }
   if(args.Length>1&&args[1]=="--library")
   {
    var tabs=(TabControl)view.FindName("WorkspaceTabs");
    async Task Capture(string suffix)
    {
        if(args.Length<3||args[2].StartsWith("--",StringComparison.Ordinal))return;
        var theme=typeof(AnimationRecordView).Assembly.GetType("Deviant.Desktop.ThemePalette")!;
        theme.GetMethod("Dispose",System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.Static)!.Invoke(null,null);theme.GetMethod("Initialize",System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.Static)!.Invoke(null,new object?[]{app,true});
        view.SetResourceReference(Control.BackgroundProperty,"WindowBackground");
        view.Measure(new Size(1440,800));view.Arrange(new Rect(0,0,1440,800));view.UpdateLayout();
        await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Render);
        var bitmap=new RenderTargetBitmap(1440,800,96,96,PixelFormats.Pbgra32);bitmap.Render(view);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var image=new FileStream(args[2]+suffix+".png",FileMode.CreateNew);encoder.Save(image);
    }
    if(tabs.SelectedItem!=view.FindName("CinematicTab")||tabs.Items.Count!=3||view.ScriptRoles.CurrentCinematicIndex is not null)
      throw new Exception("Default workspace should expose ordinary browsing, not launch research/index work.");
    var library=(CinematicAnimationLibraryView)view.FindName("CinematicLibrary");
    var modelBox=(ListBox)library.FindName("Models");var animationBox=(ListBox)library.FindName("Animations");
    var modelSearch=(TextBox)library.FindName("ModelSearch");var animSearch=(TextBox)library.FindName("AnimationSearch");
    var preview=(Button)library.FindName("PreviewAnimation");var export=(Button)library.FindName("ExportAnimation");
    if(preview.IsEnabled||export.IsEnabled||library.ModelChoices.Count!=0)throw new Exception("Empty browser enabled action.");await Capture("-Default");
    var byCutscene=(RadioButton)library.FindName("BrowseByCutscene");var cutsceneList=(ListBox)library.FindName("CutsceneList");var cutsceneSearch=(TextBox)library.FindName("CutsceneSearch");var cutsceneCount=(TextBlock)library.FindName("CutsceneCount");var cutsceneCoverage=(TextBlock)library.FindName("CutsceneCoverage");var cutsceneModels=(ComboBox)library.FindName("CutsceneModels");var cutsceneCandidateStatus=(TextBlock)library.FindName("CutsceneCandidateStatus");var cutsceneNext=(Button)library.FindName("NextCutscenePage");var cutscenePrev=(Button)library.FindName("PreviousCutscenePage");
    byCutscene.IsChecked=true;if(!library.IsCutsceneFirst||cutsceneList.Items.Count!=0||preview.IsEnabled||!cutsceneCoverage.Text.Contains("Find animations")||view.ScriptRoles.CurrentCinematicIndex is not null)throw new Exception("Unbuilt cutscene mode triggered index work or stale selection.");
    ((RadioButton)library.FindName("BrowseByModel")).IsChecked=true;

    using(var canceled=new CancellationTokenSource()){canceled.Cancel();await library.FindAsync(canceled.Token);}
    if(library.ModelChoices.Count!=0||library.IsProcessing)throw new Exception("Cancelled library published rows.");
    await library.FindAsync();
    if(args.Contains("--overlap-continuation-manifest-only")||args.Contains("--overlap-continuation-ui"))
    {
      var idx=view.ScriptRoles.CurrentCinematicIndex!;var reg=view.ScriptRoles.CurrentRegistryRoleIndex!;var cmp=view.ScriptRoles.CurrentRigCompatibilityIndex!;
      long reads=0;bool permitSecond=false;using var guard=AssetLoadDiagnostics.UseArchiveReadAdmission((_,n)=>{if(!permitSecond||n<=0||n>418633256-reads)throw new CinematicOverlapQualification.ReadLimitException("Continuation source admission outside reviewed second batch or cap.");reads+=n;});
      long before=budget.UsedBytes;var all=idx.Cutscenes.OrderBy(e=>e.DisplayName,StringComparer.OrdinalIgnoreCase).ThenBy(e=>e.Script.Ordinal).ThenBy(e=>e.ListStart).ToArray();
      var first=CinematicOverlapCensus.Analyze(all,a=>CinematicOverlapCensus.FromRetained(a,reg,cmp),budget);
      long allowance=CinematicOverlapQualification.ResourceAllowanceForIndex(snapshot.IndexStamp);
      var previous=CinematicOverlapQualification.BuildManifest(snapshot,idx,reg,cmp,first,budget,maximumResourceRequestedBytes:allowance);
      const string reviewed="d998ffb18d2f6a83eef7314d79af412adc5d6e4e7f85f12de9a7bb73805e7767";
      if(CinematicOverlapQualification.Digest(previous)!=reviewed||previous.Groups.Count!=8||previous.Groups.Sum(g=>g.Occurrences.Count)!=12||first.RankedEligibleSpans!=496)throw new Exception("Original exact reviewed batch or scope changed.");
      // Prior receipt is derived from the previously verified exact manifest (all12 sampled); no payload rerun.
      var receipts=previous.Groups.SelectMany(g=>g.Occurrences.Select(o=>CinematicOverlapQualification.KeyFor(g.Pair,o))).ToDictionary(k=>k,_=>CinematicOverlapQualification.Qualification.SampledReferenceLocal);
      var next=CinematicOverlapQualification.RankContinuation(all,a=>CinematicOverlapCensus.FromRetained(a,reg,cmp),receipts,budget);
      if(next.RetryDeferred||next.Census.RankedEligibleSpans!=484||next.Census.Ranked.Count!=128||next.Census.CandidateLists!=172||!next.Census.RankedLists.SequenceEqual(first.RankedLists)||next.Census.Ranked.Any(c=>receipts.ContainsKey(CinematicOverlapQualification.KeyFor(c))))throw new Exception("Continuation ranking did not exclude exactly12 previously qualified spans / maintain original metadata rank.");
      var manifest=CinematicOverlapQualification.BuildManifest(snapshot,idx,reg,cmp,next.Census,budget,maximumResourceRequestedBytes:allowance,maximumOccurrences:next.MaximumOccurrences);
      string digest=CinematicOverlapQualification.Digest(manifest);var charged=CinematicOverlapQualification.ChargeIndexVerification(manifest,snapshot.IndexStamp,digest,snapshot.IndexStamp.Length);
      var selected=manifest.Groups.SelectMany(g=>g.Occurrences.Select(o=>CinematicOverlapQualification.KeyFor(g.Pair,o))).ToArray();
      if(selected.Length==0||selected.Length>16||selected.Distinct().Count()!=selected.Length||selected.Any(receipts.ContainsKey)||charged.RequestedBytes>512L*1024*1024||budget.UsedBytes!=before||reads!=0)throw new Exception("Continuation second manifest repeated settled span/read payload or exceeded cap.");
      Console.WriteLine($"CONTINUATION eligible={next.Census.RankedEligibleSpans}/496, previously checked={receipts.Count}, groups={manifest.Groups.Count}, occurrences={selected.Length}, resource request={manifest.RequestedBytes}, total indexed={charged.RequestedBytes}, manifest SHA={digest}; zero post-index reads.");
      Console.WriteLine("SECOND MANIFEST "+System.Text.Json.JsonSerializer.Serialize(manifest));
      if(args.Contains("--overlap-continuation-ui"))
      {
        const string reviewedSecond="9dd34632e08e214774065b65af96583e16ff1126d554cd933d83cdde3ce74049";
        long[] reviewedCaps=[52719463,46556031,51413321,62221785,52582005,50296697,55279785,47564169];
        if(digest!=reviewedSecond||charged.RequestedBytes!=418633256||manifest.Groups.Count!=8||selected.Length!=14||!charged.Groups.Select(g=>g.RequestedBytes).SequenceEqual(reviewedCaps))throw new Exception("Second reviewed exact manifest changed. No payload admission.");
        var combined=(CheckBox)library.FindName("PotentialCombinedAnimations");var check=(Button)library.FindName("CheckCombinedCompatibility");var cancel=(Button)library.FindName("CancelOperation");
        byCutscene.IsChecked=true;combined.IsChecked=true;
        async Task Settle(){for(int i=0;i<150&&cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal);i++)await Task.Delay(20);if(cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal))throw new Exception("Cutscene query did not settle.");}
        await Settle();
        CinematicAnimationLibraryView.CutsceneChoice[] Page()=>cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().ToArray();
        var original=Page();if(!check.IsEnabled||!Equals(check.Content,"Check compatibility")||original.Length!=128)throw new Exception("Initial compatibility UI changed.");
        // Seed only the exact PREVIOUSLY VERIFIED 12 receipts, from the independently pinned first manifest.
        // This avoids re-admitting the first batch in this fixture; the actual Check more runs normally.
        var reflect=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public;
        var field=typeof(CinematicAnimationLibraryView).GetField("combinedChecks",reflect)!;
        var stateType=field.FieldType;
        var lists=receipts.GroupBy(r=>(r.Key.Script,r.Key.ListStart,r.Key.ListEnd,r.Key.ListSha256)).ToDictionary(g=>g.Key,g=>new CinematicAnimationLibraryView.CheckedOverlap(g.Count(),0));
        var lease=budget.Reserve(CinematicOverlapQualification.ContinuationReceiptBytes,"cutscene compatibility receipts");
        try{field.SetValue(library,stateType.GetConstructors(reflect).Single(c=>c.GetParameters().Length==8).Invoke([idx,reg,cmp,"",receipts,496,lists,lease]));}
        catch{lease.Dispose();throw;}
        typeof(CinematicAnimationLibraryView).GetMethod("RefreshCutsceneList",reflect)!.Invoke(library,[null]);
        IReadOnlyDictionary<CinematicOverlapQualification.ExactOccurrenceKey,CinematicOverlapQualification.Qualification> History()=> (IReadOnlyDictionary<CinematicOverlapQualification.ExactOccurrenceKey,CinematicOverlapQualification.Qualification>)stateType.GetProperty("Receipts",reflect)!.GetValue(field.GetValue(library))!;
        if(!Equals(check.Content,"Check more")||!check.IsEnabled||History().Count!=12||!History().Keys.ToHashSet().SetEquals(receipts.Keys)||!Page().Any(c=>c.Entry.Script.Ordinal==41578&&c.Checked is {Sampled:1,Refused:0})||reads!=0)throw new Exception("Seeded exact current first receipts not reflected in Check more.");
        long retained=budget.UsedBytes;
        await library.CheckCombinedCompatibilityAsync(new CancellationToken(true),reviewedSecond);
        if(reads!=0||History().Count!=12||budget.UsedBytes!=retained||!Equals(check.Content,"Check more"))throw new Exception("Pre-cancel cleared prior exact results.");
        await library.CheckCombinedCompatibilityAsync(expectedManifestDigest:new string('0',64));
        if(reads!=0||History().Count!=12||budget.UsedBytes!=retained||!library.ActivityStatus.Contains("batch changed"))throw new Exception("Mismatched second scope did not preserve prior settled receipts.");
        permitSecond=true;var run=library.CheckCombinedCompatibilityAsync(expectedManifestDigest:reviewedSecond);
        if(!library.IsProcessing||check.IsEnabled||!cancel.IsEnabled)throw new Exception("Check more did not share progress/cancel controls.");
        bool progress=false;while(!run.IsCompleted){if(library.ActivityStatus.Contains("Checking compatibility: rig"))progress=true;await Task.WhenAny(run,Task.Delay(20));}
        await run;permitSecond=false;
        var history=History();
        if(library.IsProcessing||!progress||reads<=0||reads>418633256||history.Count!=26||receipts.Any(p=>!history.TryGetValue(p.Key,out var value)||value!=p.Value)||!history.Keys.ToHashSet().SetEquals(receipts.Keys.Concat(selected))||!Equals(check.Content,"Check more")||!budget.CategoryUsage.TryGetValue("cutscene compatibility receipts",out long held)||held!=CinematicOverlapQualification.ContinuationReceiptBytes)throw new Exception("Actual second exact UI receipts failed: "+library.ActivityStatus);
        foreach(var key in selected)Console.WriteLine($"SECOND RESULT script{key.Script.Ordinal}:{key.ListStart} role={key.Role:X16} actions{key.First.Index}/{key.Second.Index}, clips{key.First.Clip.Ordinal}/{key.Second.Clip.Ordinal}, {key.Start:R}..{key.End:R}: {history[key]}");
        int sampled=selected.Count(k=>history[k]==CinematicOverlapQualification.Qualification.SampledReferenceLocal),refused=selected.Count(k=>CinematicOverlapQualification.Settled(history[k])&&history[k]!=CinematicOverlapQualification.Qualification.SampledReferenceLocal),deferred=selected.Count(k=>history[k]==CinematicOverlapQualification.Qualification.BudgetRefused);
        double seconds=selected.Where(k=>history[k]==CinematicOverlapQualification.Qualification.SampledReferenceLocal).Sum(k=>k.End-k.Start);
        if(sampled+refused+deferred!=14||!Page().Select(c=>c.Entry).SequenceEqual(original.Select(c=>c.Entry))||!library.ActivityStatus.Contains($"{12+sampled} overlaps sampled compatible, {refused} refused")||!library.ActivityStatus.Contains($"{484-sampled-refused} retained metadata candidates unchecked")||!library.ActivityStatus.Contains("rendering and complete playback are not verified"))throw new Exception("Cumulative sampled-only counts/rank mismatch: "+library.ActivityStatus);
        long admitted=reads;var checkedPage=Page();cutsceneNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));cutscenePrev.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(!Page().Select(c=>c.Checked).SequenceEqual(checkedPage.Select(c=>c.Checked))||reads!=admitted)throw new Exception("Continuation page receipts changed or reopened payload.");
        cutsceneSearch.Text="IDLE";if(budget.CategoryUsage.ContainsKey("cutscene compatibility receipts"))throw new Exception("Continuation query did not release retained ledger.");await Settle();
        if(field.GetValue(library) is not null||Page().Any(x=>x.Checked is not null)||!Equals(check.Content,"Check compatibility")||reads!=admitted)throw new Exception("Continuation query invalidation failed.");
        combined.IsChecked=false;await Settle();
        await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Continuation UI ledger retained.");await view.DisposeAsync();
        Console.WriteLine($"PASS actual second UI batch only: {sampled} sampled, {refused} refused, {deferred} budget-deferred, {seconds:R} sampled candidate actor-seconds; cumulative prior12 + new14 exact receipts, requested {reads}/418633256, all leases clear. No first batch rerun, geometry/render/persistence.");exit=0;return;
      }
      await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Continuation manifest ledger retained.");await view.DisposeAsync();Console.WriteLine("PASS metadata-only second exact batch manifest; all leases released, zero clip/geometry admission.");exit=0;return;
    }
    if(args.Contains("--overlap-manifest-only")||args.Contains("--overlap-qualification"))
    {
      var idx=view.ScriptRoles.CurrentCinematicIndex!;var reg=view.ScriptRoles.CurrentRegistryRoleIndex!;var cmp=view.ScriptRoles.CurrentRigCompatibilityIndex!;
      var readGuard=new CinematicOverlapQualification.RequestGuard(399544588);CinematicOverlapQualification.Group? active=null;
      using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(readGuard.Admit);
      long before=budget.UsedBytes;
      var census=CinematicOverlapCensus.Analyze(idx.Cutscenes,a=>CinematicOverlapCensus.FromRetained(a,reg,cmp),budget);
      var manifest=CinematicOverlapQualification.BuildManifest(snapshot,idx,reg,cmp,census,budget);
      if(manifest.Groups.Count==0||manifest.Groups.Count>8||manifest.Groups.Sum(g=>g.Occurrences.Count)>16||manifest.RequestedBytes>512L*1024*1024||readGuard.TotalRequestedBytes!=0||budget.UsedBytes!=before)throw new Exception("Manifest missing, oversized or not read-only.");
      string digest=CinematicOverlapQualification.Digest(manifest);
      Console.WriteLine($"MANIFEST corpus={census.CandidateLists} lists, {census.Spans[CinematicOverlapCensus.Outcome.ExactMetadataCandidate]} spans, ranked={manifest.RankedSpans}, rejected={manifest.RejectedMetadata}, deferred={manifest.DeferredSpans}, groups={manifest.Groups.Count}, occurrences={manifest.Groups.Sum(g=>g.Occurrences.Count)}, planned requested bytes={manifest.RequestedBytes}, sha256={digest}");
      if(args.Contains("--overlap-manifest-only"))
      {
        Console.WriteLine("MANIFEST "+System.Text.Json.JsonSerializer.Serialize(manifest));
        await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Manifest retained workspace ledger.");await view.DisposeAsync();Console.WriteLine("PASS manifest-only; zero post-index source reads, ledger0; no clip/geometry admissions.");exit=0;return;
      }
      const string approved="d998ffb18d2f6a83eef7314d79af412adc5d6e4e7f85f12de9a7bb73805e7767";
      if(digest!=approved||manifest.Groups.Count!=8||manifest.Groups.Sum(g=>g.Occurrences.Count)!=12||manifest.RequestedBytes!=315824196)throw new Exception("Reviewed exact manifest changed. No payload admissions allowed.");
      var corrected=CinematicOverlapQualification.ChargeIndexVerification(manifest,snapshot.IndexStamp,approved,10465049);
      long[] caps=[52614839,43082215,52617599,46597215,45638237,46759077,60822597,51412809];
      if(corrected.RequestedBytes!=399544588||corrected.IndexVerificationBytes!=10465049||!corrected.Groups.Select(g=>g.RequestedBytes).SequenceEqual(caps)||corrected.ReviewedResourceManifestSha256!=approved)throw new Exception("Reviewed index-charge correction changed.");
      Console.WriteLine($"CORRECTED full index verification={corrected.IndexVerificationBytes} per group, total={corrected.RequestedBytes}; identical original manifest.");      void Progress(CinematicOverlapQualification.Group? group)
      {
        if(group is not null){if(active is not null)throw new Exception("Overlapping group leases.");active=group;readGuard.Begin(group);Console.WriteLine($"BEGIN exact group rig={group.Pair.Rig.Container.Ordinal}, clips={group.Pair.First.Identity.Ordinal}/{group.Pair.Second.Identity.Ordinal}, cap={group.RequestedBytes}");}
        else{if(active is null)throw new Exception("No active group.");Console.WriteLine($"END exact group requested={readGuard.End()} / {active.RequestedBytes}");active=null;}
      }
      try{_=await CinematicOverlapQualification.QualifyAsync(snapshot,idx,reg,cmp,census,new string('0',64),10465049,budget,Progress);throw new Exception("Changed manifest admitted.");}catch(Deviant.Core.ArchiveException e)when(e.Code=="SourceChanged"){}
      try{_=await CinematicOverlapQualification.QualifyAsync(snapshot,idx,reg,cmp,census,approved,10465049,budget,Progress,new CancellationToken(true));throw new Exception("Cancelled manifest admitted.");}catch(OperationCanceledException){}
      if(active is not null||readGuard.TotalRequestedBytes!=0||budget.UsedBytes!=before)throw new Exception("Preflight refused manifest leaked or read payload.");
      using var wall=new CancellationTokenSource(TimeSpan.FromMinutes(3));
      var result=await CinematicOverlapQualification.QualifyAsync(snapshot,idx,reg,cmp,census,approved,10465049,budget,Progress,wall.Token);
      if(active is not null||budget.UsedBytes!=before||result.ManifestSha256!=approved)throw new Exception("Batch failed to release leases.");
      var outcomes=result.Groups.SelectMany(g=>g.Occurrences).ToArray();
      foreach(var r in outcomes)Console.WriteLine($"RESULT {r.Occurrence.Label}, script{r.Occurrence.Script.Ordinal}:{r.Occurrence.ListStart} actions{r.Occurrence.First.Index}/{r.Occurrence.Second.Index}, {r.Occurrence.Start:R}..{r.Occurrence.End:R}, {r.Outcome}: {r.Diagnostic??"three-sample offline reference-local only"}, clip SHA={r.FirstClipSha256}/{r.SecondClipSha256}, samples={r.Samples}, matrices={r.Matrices} ({r.UntouchedMatrices} untouched), scalars={r.Scalars}, primary selectors={r.PrimarySelectors}, scalar selectors={r.ScalarSelectors}, native-skip absent primary={r.AbsentPrimary}");
      var qualified=outcomes.Where(r=>r.Outcome==CinematicOverlapQualification.Qualification.SampledReferenceLocal).ToArray();
      if(qualified.Any(r=>r.Samples!=3||r.Matrices==0||r.FirstClipSha256 is not {Length:64}||r.SecondClipSha256 is not {Length:64})||result.DeferredOccurrences+outcomes.Length!=12||(!result.Cancelled&&outcomes.Length!=12))throw new Exception("Invalid qualification accounting.");
      var control=qualified.SingleOrDefault(r=>r.Occurrence.Script.Ordinal==41578&&r.Occurrence.First.Index==0&&r.Occurrence.Second.Index==4);
      if(control is null||control.Matrices!=870||control.Scalars!=42||control.PrimarySelectors!=137||control.ScalarSelectors!=14)throw new Exception("Known independent NPC positive control did not match.");
      Console.WriteLine($"BATCH groups={result.Groups.Count}/8, occurrences={outcomes.Length}/12, qualified={qualified.Length}, refused={outcomes.Length-qualified.Length}, deferred={result.DeferredOccurrences}, cancelled={result.Cancelled}, sampled candidate actor-seconds={qualified.Sum(r=>r.Occurrence.End-r.Occurrence.Start):R}, matrices={qualified.Sum(r=>r.Matrices)}, untouched={qualified.Sum(r=>r.UntouchedMatrices)}, scalars={qualified.Sum(r=>r.Scalars)}, requested={readGuard.TotalRequestedBytes}/399544588");
      await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Qualification retained workspace ledger.");await view.DisposeAsync();Console.WriteLine("PASS reviewed exact batch only, current receipts and independent samples, final ledger0; no geometry, rendered playback, world placement or persistent cache.");exit=0;return;
    }
    if(args.Contains("--overlap-census-only"))
    {
      var censusIndex=view.ScriptRoles.CurrentCinematicIndex!;var censusRegistry=view.ScriptRoles.CurrentRegistryRoleIndex!;var censusCompatibility=view.ScriptRoles.CurrentRigCompatibilityIndex!;var censusEntries=censusIndex.Cutscenes;long censusScriptBytes=censusIndex.ScriptBytesRead,censusClipBytes=censusIndex.ClipHeaderBytesRead;
      var censusRank=CinematicSequenceDiscovery.Rank(censusEntries,a=>CinematicSequenceRequest.CandidateObjectGuid(a,censusRegistry,censusCompatibility),budget);
      Console.WriteLine($"Actual cutscene coverage: {censusIndex.CutsceneScriptsIndexed}/{censusIndex.Scope.Candidates.Count} scripts, {censusIndex.CutsceneScriptsOmitted} omitted, {censusEntries.Count} lists ({censusEntries.Count(x=>x.Complete)} complete/{censusEntries.Count(x=>!x.Complete)} partial), retained {censusIndex.CutsceneRetainedBytes} bytes, diagnostic {censusIndex.CutsceneCoverageDiagnostic??"none"}.");
      Console.WriteLine($"Actual retained overlap discovery: {censusRank.Qualified}/{censusRank.WithActivity} lists with activity, {censusRank.Visited} retained lists visited, {censusRank.BoundedOmissions} bounded omissions, top {censusRank.Ranked.Count}.");
      long before=budget.UsedBytes,registryBytes=censusRegistry.RegistryBytes,rigBytes=censusCompatibility.RigReadBytes,clipBytes=censusCompatibility.ClipReadBytes;
      var census=CinematicOverlapCensus.Analyze(censusEntries,a=>CinematicOverlapCensus.FromRetained(a,censusRegistry,censusCompatibility),budget);
      Console.WriteLine("OVERLAP CENSUS "+System.Text.Json.JsonSerializer.Serialize(census with{Ranked=[],RankedLists=[]}));
      foreach(var item in census.Ranked.Where(c=>c.Target.Container.Ordinal!=177508&&c.Target.Container.Ordinal!=229454&&c.Entry.Script.Ordinal!=232613).Take(5))
        Console.WriteLine($"  exact metadata candidate {item.Entry.DisplayName} script={item.Entry.Script.Ordinal} list={item.Entry.ListStart}..{item.Entry.ListEnd} sha={item.Entry.ListSha256} role={item.Role:X16} guid={item.Target.ObjectGuid:X16} catalog={item.Target.Catalog.Ordinal} container={item.Target.Container.Ordinal} rig={item.Target.Skeleton.MemberPath} node={item.Target.NodeArray.MemberPath} actions={item.FirstAction}/{item.SecondAction} clips={item.First.Clip!.Ordinal}/{item.Second.Clip!.Ordinal} native={item.First.RawClip.Id}/{item.Second.RawClip.Id} names={item.First.RoleName}/{item.Second.RoleName} stored={item.Start:R}..{item.End:R}");
      if(census.CandidateLists==0||census.Ranked.Count==0||budget.UsedBytes!=before||censusIndex.ScriptBytesRead!=censusScriptBytes||censusIndex.ClipHeaderBytesRead!=censusClipBytes||censusRegistry.RegistryBytes!=registryBytes||censusCompatibility.RigReadBytes!=rigBytes||censusCompatibility.ClipReadBytes!=clipBytes)throw new Exception("Census missing or reopened retained source.");
      await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Census retained workspace memory.");await view.DisposeAsync();Console.WriteLine("PASS bounded census only; source read counters unchanged, all leases clear; no candidate clip admission.");exit=0;return;
    }
    if(library.ModelChoices.Count<100||library.ModelChoices.Select(x=>(x.Catalog,x.Container,x.RigId)).Distinct().Count()!=library.ModelChoices.Count)
      throw new Exception("Library did not retain distinct actual exact models: "+library.ActivityStatus);
    if(args.Contains("--overlap-compatibility-ui"))
    {
      var idx=view.ScriptRoles.CurrentCinematicIndex!;var reg=view.ScriptRoles.CurrentRegistryRoleIndex!;var cmp=view.ScriptRoles.CurrentRigCompatibilityIndex!;
      var combined=(CheckBox)library.FindName("PotentialCombinedAnimations");var check=(Button)library.FindName("CheckCombinedCompatibility");var cancel=(Button)library.FindName("CancelOperation");
      var find=(Button)library.FindName("FindAnimations");
      if(check.Visibility!=Visibility.Collapsed||check.IsEnabled)throw new Exception("Compatibility action cluttered default mode.");
      byCutscene.IsChecked=true;if(check.Visibility!=Visibility.Collapsed||check.IsEnabled)throw new Exception("Compatibility action cluttered default cutscene browse.");
      async Task Settle(){for(int i=0;i<150&&cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal);i++)await Task.Delay(20);if(cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal))throw new Exception("Search did not settle.");}
      combined.IsChecked=true;await Settle();if(check.Visibility!=Visibility.Visible||!check.IsEnabled||!cutsceneCount.Text.Contains("172 cutscenes")||!cutsceneCount.Text.Contains("metadata only"))throw new Exception("Compatibility action not available on potential candidates.");
      CinematicAnimationLibraryView.CutsceneChoice[] Page()=>cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().ToArray();
      var initial=Page();var sorted=idx.Cutscenes.OrderBy(e=>e.DisplayName,StringComparer.OrdinalIgnoreCase).ThenBy(e=>e.Script.Ordinal).ThenBy(e=>e.ListStart).ToArray();
      long read=0;
      // Independent fixture guard is never removed or overwritten by the UI's local budget scope.
      using var outer=AssetLoadDiagnostics.UseArchiveReadAdmission((_,n)=>{if(n<=0||n>399544588-read)throw new CinematicOverlapQualification.ReadLimitException("Reviewed UI batch outer bound exceeded.");read+=n;});
      var census=CinematicOverlapCensus.Analyze(sorted,a=>CinematicOverlapCensus.FromRetained(a,reg,cmp),budget);
      var allowance=CinematicOverlapQualification.ResourceAllowanceForIndex(snapshot.IndexStamp);
      var manifest=CinematicOverlapQualification.BuildManifest(snapshot,idx,reg,cmp,census,budget,maximumResourceRequestedBytes:allowance);
      const string approved="d998ffb18d2f6a83eef7314d79af412adc5d6e4e7f85f12de9a7bb73805e7767";
      if(CinematicOverlapQualification.Digest(manifest)!=approved||CinematicOverlapQualification.ChargeIndexVerification(manifest,snapshot.IndexStamp,approved,10465049).RequestedBytes!=399544588||read!=0)throw new Exception("Reviewed actual UI batch changed; no additional source may be opened.");
      long baseline=budget.UsedBytes;
      await library.CheckCombinedCompatibilityAsync(new CancellationToken(true),approved);
      if(read!=0||library.IsProcessing||!check.IsEnabled||!library.ActivityStatus.Contains("cancelled")||budget.UsedBytes!=baseline)throw new Exception("Pre-cancel UI operation retained work or read payload.");
      await library.CheckCombinedCompatibilityAsync(expectedManifestDigest:new string('0',64));
      if(read!=0||library.IsProcessing||!library.ActivityStatus.Contains("batch changed")||budget.UsedBytes!=baseline)throw new Exception("Foreign exact plan admitted or retained work.");
      // Simulate query change during a pre-cancelled operation; no additional source is admitted.
      var stale=library.CheckCombinedCompatibilityAsync(new CancellationToken(true),approved);cutsceneSearch.Text="IDLE";await stale;await Settle();
      if(read!=0||Page().Any(x=>x.Checked is not null)||budget.CategoryUsage.ContainsKey("cutscene compatibility receipts")||library.ActivityStatus.Contains("sampled compatible"))throw new Exception("Stale compatibility query published after invalidation.");
      cutsceneSearch.Text="";await Settle();if(!Page().Select(c=>c.Entry).SequenceEqual(initial.Select(c=>c.Entry)))throw new Exception("Original rank changed.");
      var run=library.CheckCombinedCompatibilityAsync(expectedManifestDigest:approved);
      if(!library.IsProcessing||check.IsEnabled||!cancel.IsEnabled||find.IsEnabled||preview.IsEnabled||export.IsEnabled)throw new Exception("Compatibility operation did not share existing progress/cancel controls.");
      bool sawProgress=false;
      while(!run.IsCompleted){if(library.ActivityStatus.Contains("Checking compatibility: rig"))sawProgress=true;await Task.WhenAny(run,Task.Delay(20));}
      await run;
      if(library.IsProcessing||!check.IsEnabled||!Equals(check.Content,"Check more")||cancel.IsEnabled||!sawProgress||read<=0||read>399544588||!library.ActivityStatus.Contains("12 overlaps sampled compatible, 0 refused, across 8/8 planned rigs")||!library.ActivityStatus.Contains("rendering and complete playback are not verified")||!budget.CategoryUsage.ContainsKey("cutscene compatibility receipts"))throw new Exception("Reviewed UI qualification did not publish verified sampled-only summary: "+library.ActivityStatus);
      var checkedPage=Page();
      if(!checkedPage.Select(c=>c.Entry).SequenceEqual(initial.Select(c=>c.Entry))||checkedPage.Where(c=>c.Checked is not null).Any(c=>c.Checked!.Refused!=0||c.Checked.Sampled<=0||!c.DisplayLabel.Contains("sampled compatible"))||!checkedPage.Any(c=>c.Entry.Script.Ordinal==41578&&c.Checked is {Sampled:1,Refused:0}))throw new Exception("Exact row receipts or rank changed.");
      long admitted=read;cutsceneNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));cutscenePrev.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      if(read!=admitted||!Page().Select(c=>c.Checked).SequenceEqual(checkedPage.Select(c=>c.Checked)))throw new Exception("Page turn lost sampled receipts or reopened payload.");
      cutsceneSearch.Text="IDLE";if(budget.CategoryUsage.ContainsKey("cutscene compatibility receipts"))throw new Exception("Changed query kept prior compatibility receipts.");await Settle();
      if(Page().Any(x=>x.Checked is not null)||library.ActivityStatus.Contains("sampled compatible")||read!=admitted)throw new Exception("Prior qualification leaked into changed query.");
      combined.IsChecked=false;await Settle();if(check.Visibility!=Visibility.Collapsed||check.IsEnabled||Page().Any(x=>x.Checked is not null))throw new Exception("Default mode retained optional compatibility status.");
      ((RadioButton)library.FindName("BrowseByModel")).IsChecked=true;if(check.Visibility!=Visibility.Collapsed||budget.CategoryUsage.ContainsKey("cutscene compatibility receipts"))throw new Exception("Mode navigation retained compatibility.");
      await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Compatibility UI ledger retained.");await view.DisposeAsync();Console.WriteLine($"PASS hidden user-facing compatibility action: exact same 8 rigs/12 overlaps, sampled-only status, progress/cancel, foreign and stale rejection, rank and export unchanged, upstream guard observed {read}/399544588 bytes, final ledger0; no geometry or render.");exit=0;return;
    }
    if(args.Contains("--overlap-filter-only"))
    {
      var idx=view.ScriptRoles.CurrentCinematicIndex!;var reg=view.ScriptRoles.CurrentRegistryRoleIndex!;var cmp=view.ScriptRoles.CurrentRigCompatibilityIndex!;var all=idx.Cutscenes;
      var multiActorFilter=(CheckBox)library.FindName("ActorPreviewCandidates");var combinedFilter=(CheckBox)library.FindName("PotentialCombinedAnimations");
      if(multiActorFilter.IsChecked==true||combinedFilter.IsChecked==true)throw new Exception("Combined metadata filter was not default off.");
      long scriptBytes=idx.ScriptBytesRead,clipBytes=idx.ClipHeaderBytesRead,registryBytes=reg.RegistryBytes,rigBytes=cmp.RigReadBytes,keyBytes=cmp.ClipReadBytes;
      long postIndexReads=0;using var noReads=AssetLoadDiagnostics.UseArchiveReadAdmission((_,n)=>{postIndexReads+=n;throw new InvalidDataException("Retained cutscene filtering must not read archive payloads.");});
      var defaultOrder=all.OrderBy(e=>e.DisplayName,StringComparer.OrdinalIgnoreCase).ThenBy(e=>e.Script.Ordinal).ThenBy(e=>e.ListStart).Take(128).ToArray();
      CinematicAnimationLibraryView.CutsceneChoice[] Page()=>cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().ToArray();
      async Task Wait(){for(int i=0;i<150&&cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal);i++)await Task.Delay(20);if(cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal))throw new Exception("Metadata filter did not settle.");}
      byCutscene.IsChecked=true;if(!Page().Select(c=>c.Entry).SequenceEqual(defaultOrder)||Page().Any(c=>c.Combined is not null||c.Opportunity is not null))throw new Exception("Default alphabetic order changed.");
      var census=CinematicOverlapCensus.Analyze(all,a=>CinematicOverlapCensus.FromRetained(a,reg,cmp),budget);if(census.CandidateLists!=172||census.RankedLists.Count!=172||census.CompleteLists!=6998||census.MissingActivityLists!=9767)throw new Exception("Expected bounded actual corpus unavailable; report before new reads.");
      combinedFilter.IsChecked=true;await Wait();var first=Page();if(first.Length!=128||!first.Select(c=>c.Entry).SequenceEqual(census.RankedLists.Take(128).Select(c=>c.Entry))||first.Any(c=>c.Combined is null||c.Opportunity is not null||!c.DisplayLabel.Contains("unverified"))||!cutsceneCount.Text.Contains("172 cutscenes with potential combined animations")||!cutsceneCount.Text.Contains("metadata only")||!cutsceneNext.IsEnabled||multiActorFilter.IsChecked==true)throw new Exception("Actual combined metadata filter ordering, wording or page failed.");
      if(!budget.CategoryUsage.TryGetValue("cutscene combined ranking",out long rankingBytes)||rankingBytes<=0)throw new Exception("Optional combined rank result was not budgeted.");
      cutsceneNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var second=Page();if(second.Length!=44||!second.Select(c=>c.Entry).SequenceEqual(census.RankedLists.Skip(128).Select(c=>c.Entry))||second.Any(c=>first.Any(f=>ReferenceEquals(f.Entry,c.Entry)))||cutsceneNext.IsEnabled||!cutscenePrev.IsEnabled)throw new Exception("Actual combined results page duplicated/lost entries.");
      if(!budget.CategoryUsage.TryGetValue("cutscene combined ranking",out long nextRankingBytes)||nextRankingBytes!=rankingBytes)throw new Exception("Next page changed the ranked cache budget.");
      cutscenePrev.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var returned=Page();
      if(returned.Length!=128||!returned.Zip(first).All(p=>ReferenceEquals(p.First.Combined,p.Second.Combined))||!budget.CategoryUsage.TryGetValue("cutscene combined ranking",out long returnedBytes)||returnedBytes!=rankingBytes)throw new Exception("Previous page repeated the combined sweep instead of reusing exact ranked rows.");
      cutsceneSearch.Text="IDLE";if(budget.CategoryUsage.ContainsKey("cutscene combined ranking"))throw new Exception("Changed query retained the old ranked lease before debounce.");await Wait();var idle=Page();var exact=idle.SingleOrDefault(c=>c.Entry.Script.Ordinal==41578&&c.Entry.ListStart==334);if(exact?.Combined is not {Roles:1,Actions:4,Spans:3} summary||summary.ActorSeconds!=75.8||!exact.DisplayLabel.Contains("NPCCrimeSceneMan05")||!exact.DisplayLabel.Contains("75.8")||!exact.DisplayLabel.Contains("unverified")||idle.Any(c=>!c.Entry.DisplayName.Contains("IDLE",StringComparison.OrdinalIgnoreCase)))throw new Exception("Search before ranking lost exact NPC candidate or friendly metadata label.");
      cutsceneList.SelectedItem=exact;cutsceneSearch.Text="no-combined-candidate-fixture";if(cutsceneList.SelectedItem is not null||preview.IsEnabled||export.IsEnabled||budget.CategoryUsage.ContainsKey("cutscene combined ranking"))throw new Exception("Pending combined search kept stale selection.");await Wait();if(Page().Length!=0||!cutsceneCount.Text.Contains("No retained metadata candidates"))throw new Exception("Combined filter no-match failed.");
      cutsceneSearch.Text="";multiActorFilter.IsChecked=true;await Wait();if(combinedFilter.IsChecked==true||budget.CategoryUsage.ContainsKey("cutscene combined ranking")||Page().Any(c=>c.Opportunity is null||c.Combined is not null)||!cutsceneCount.Text.Contains("619")||Page().Length!=128)throw new Exception("Existing ranked multi-actor filter changed or modes combined.");
      combinedFilter.IsChecked=true;await Wait();if(multiActorFilter.IsChecked==true||Page().Any(c=>c.Combined is null||c.Opportunity is not null))throw new Exception("Combined filter not mutually exclusive.");
      cutsceneSearch.Text="IDLE";((RadioButton)library.FindName("BrowseByModel")).IsChecked=true;await Task.Delay(300);if(Page().Length!=0||budget.CategoryUsage.ContainsKey("cutscene search page")||budget.CategoryUsage.ContainsKey("bounded retained same-role overlap census")||budget.CategoryUsage.ContainsKey("cutscene combined ranking"))throw new Exception("Navigation did not cancel pending combined search or leaked page/scratch.");
      byCutscene.IsChecked=true;await Wait();if(!Page().Any(c=>ReferenceEquals(c.Entry,exact.Entry)))throw new Exception("Return to cutscene did not restore filter/query from retained rows.");
      combinedFilter.IsChecked=false;cutsceneSearch.Text="";await Wait();if(multiActorFilter.IsChecked==true||budget.CategoryUsage.ContainsKey("cutscene combined ranking")||!Page().Select(c=>c.Entry).SequenceEqual(defaultOrder)||Page().Any(c=>c.Combined is not null||c.Opportunity is not null))throw new Exception("Combined switch-off changed default alphabetical order.");
      if(postIndexReads!=0||idx.ScriptBytesRead!=scriptBytes||idx.ClipHeaderBytesRead!=clipBytes||reg.RegistryBytes!=registryBytes||cmp.RigReadBytes!=rigBytes||cmp.ClipReadBytes!=keyBytes)throw new Exception("Combined metadata filter reopened archive sources.");
      await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Combined filter final ledger leaked.");await view.DisposeAsync();Console.WriteLine($"PASS hidden optional combined filter: {census.CandidateLists} distinct metadata cutscenes / {census.CandidateRoles} stored role-list pairs, paged128+44+128 with exact cached result reference reuse, IDLE75.8s, default/mutual exclusion/search/no-match/navigation/cancellation, zero post-index reads, ledger0; no clip or model admission.");exit=0;return;
    }
    if(args.Contains("--single-overlap-preview"))
    {
      var idx=view.ScriptRoles.CurrentCinematicIndex!;var reg=view.ScriptRoles.CurrentRegistryRoleIndex!;var cmp=view.ScriptRoles.CurrentRigCompatibilityIndex!;
      var entry=idx.Cutscenes.Single(e=>e.Script.Ordinal==41578&&e.ListStart==334&&e.ListEnd==2754&&e.ListSha256=="c302d4c3aab57fe1fe06ba3895a4e95cbf81df1fe910a6a065c389786aba3dbd");
      var anchor=CinematicSequenceRequest.FindIsolatedAnchor(entry,reg,cmp);
      Console.WriteLine($"NPC retained metadata: activity={entry.Activity is not null}, single={entry.SingleRoleOverlapActivity is not null}, isolated anchor={anchor?.Clip?.Ordinal}, normal multi={CinematicSequenceDiscovery.Describe(entry,a=>CinematicSequenceRequest.CandidateObjectGuid(a,reg,cmp)) is not null}");
      foreach(var clock in (entry.Activity??entry.SingleRoleOverlapActivity)!.Actions){var retainedRow=clock.ExactRow;var evidence=retainedRow is null?null:CinematicOverlapCensus.FromRetained(retainedRow,reg,cmp);Console.WriteLine($"  stored action={clock.ActionIndex}, role={clock.RoleKey:X16}, clip={retainedRow?.Clip?.Ordinal}, exact typed binding={evidence?.ObjectGuid:X16}, strict={evidence?.StrictAnchor}, profile={clock.OverlapProfile}, direct={clock.DirectSegmentCandidate}");}
      if(anchor?.Clip?.Ordinal!=41532||reg.ForAction(anchor) is not {ObjectGuid:0x5AFCEAA713C44870UL,Model.Catalog.Ordinal:4944,Model.Container.Ordinal:5045}||!CinematicSequenceRequest.CanAttempt(entry,reg,cmp)||CinematicSequenceDiscovery.Describe(entry,a=>CinematicSequenceRequest.CandidateObjectGuid(a,reg,cmp)) is not null)throw new Exception("Exact NPC anchor or separate ranked scope changed.");
      var rank=CinematicSequenceDiscovery.Rank(idx.Cutscenes,a=>CinematicSequenceRequest.CandidateObjectGuid(a,reg,cmp),budget);if(rank.Qualified!=619||rank.WithActivity!=2087||rank.Ranked.Any(r=>ReferenceEquals(r.Entry,entry)))throw new Exception("Existing ranked multi-role coverage changed; no geometry admitted.");
      long baseline=budget.UsedBytes;bool opened=false;string? failure=null;
      view.ScriptRoles.SequenceProvider=async(request,ct)=>{
       try{
        if(!ReferenceEquals(request.Entry,entry))throw new Exception("Unexpected single-role list admission.");using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(180));var token=deadline.Token;
        long read=0;using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission((stage,n)=>{token.ThrowIfCancellationRequested();if(n<0||n>256L*1024*1024-read)throw new InvalidDataException("Exact NPC preview read cap.");read+=n;});
        await using var refs=new CatalogReferenceProvider(snapshot,budget);await using var catalog=new TextureCatalogSession(snapshot,new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp),referenceProvider:refs);using var pause=catalog.PauseBackgroundDiscovery();await using var texture=new NativeTextureSession(catalog);var models=new NativeModelSession(texture,budget);
        using var seq=await CinematicSequenceSession.OpenAsync(snapshot,request,refs,models,budget,token);
        if(seq.Actors.Count!=1||seq.OmittedStoredRoles!=1||seq.Actors[0].Request.Clip.Ordinal!=41532||seq.Actors[0].Request.SourceRig.MemberPath!="dc-object/96/2013/26"||seq.Actors[0].Request.Role.ObjectGuid!=0x5AFCEAA713C44870UL||seq.Actors[0].Model.Meshes.Values.Single().Identity.MemberPath!="dc-object/95/2130/4715"||seq.Actors[0].Model.Meshes.Values.Single().GroupIndex!=0||seq.Actors[0].Clip.Skin.Geometry.Value?.Primitives.Count!=14)throw new Exception("Exact LOD0/anchor/skin source changed.");
        var actor=seq.Actors[0];Console.WriteLine($"Exact NPC LOD0: {actor.Model.Meshes.Values.Single().Identity.Key}, group0, {actor.Clip.Skin.Geometry.Value!.Primitives.Count} parts, {actor.Clip.Skin.Skeleton.Skins.Count} skinned primitives, anchor {actor.Clip.Descriptor.Identity.Ordinal}.");
        var pairs=new[]{(First:0,Second:4,Clip:41579L,Start:0d,End:36.2d),(First:1,Second:4,Clip:41581L,Start:36.2d,End:67.633328125d),(First:1,Second:5,Clip:41581L,Start:67.633328125d,End:75.8d)};
        if(seq.KnownStart!=0||seq.KnownEnd<75.833328125d||!seq.HasExperimentalOverlapCandidate||!seq.ExperimentalOverlapCandidates.SequenceEqual(pairs.Select(p=>new CinematicSequenceSession.ExperimentalOverlapInterval(0,p.First,p.Second,p.Start,p.End))))throw new Exception("Exact NPC overlap schedule changed.");
        int checkedVertices=0,changed=0,strictControls=0;int CompareSkin(IReadOnlyList<System.Numerics.Matrix4x4> locals,ModelAnimationFrame frame)
        {
          var skin=actor.Clip.Skin.Skeleton;var mesh=actor.Clip.Skin.Geometry.Value!;var joints=actor.Clip.Binding.Joints;var globals=new System.Numerics.Matrix4x4[joints.Count];var done=new bool[joints.Count];
          System.Numerics.Matrix4x4 Global(int ordinal){if(done[ordinal])return globals[ordinal];var parent=joints[ordinal].ParentOrdinal;globals[ordinal]=locals[ordinal]*(parent is int p?Global(p):System.Numerics.Matrix4x4.Identity);done[ordinal]=true;return globals[ordinal];}
          var nativeByKey=joints.ToDictionary(j=>$"{skin.Identity.Key}/joint/{j.NodeOrdinal}",j=>j.NodeOrdinal,StringComparer.Ordinal);
          static System.Numerics.Matrix4x4 Matrix(Deviant.Export.Models.FbxBindMatrix matrix){var a=matrix.Elements;return new((float)a[0],(float)a[1],(float)a[2],(float)a[3],(float)a[4],(float)a[5],(float)a[6],(float)a[7],(float)a[8],(float)a[9],(float)a[10],(float)a[11],(float)a[12],(float)a[13],(float)a[14],(float)a[15]);}
          int count=0;foreach(var primitive in mesh.Primitives){var actual=frame.Primitives[primitive.Key];var weights=skin.Skins.SingleOrDefault(x=>x.PrimitiveKey==primitive.Key);if(weights is null){if(!actual.Positions.SequenceEqual(primitive.Positions))throw new Exception("Unskinned primitive changed.");continue;}
              var palette=new System.Numerics.Matrix4x4[skin.Joints.Count];for(int j=0;j<palette.Length;j++){var joint=skin.Joints[j];if(!System.Numerics.Matrix4x4.Invert(Matrix(joint.BindWorld),out var inv))throw new Exception("Independent bind singular.");palette[j]=Matrix(weights.MeshBindWorld)*inv*Global(nativeByKey[joint.Key]);}
              for(int v=0;v<primitive.Positions.Count;v++){System.Numerics.Vector3 expected=default;double sum=0;foreach(var influence in weights.VertexInfluences[v]){expected+=System.Numerics.Vector3.Transform(primitive.Positions[v],palette[influence.JointOrdinal])*(float)influence.Weight;sum+=influence.Weight;}expected/=(float)sum;if(expected!=actual.Positions[v]||!float.IsFinite(expected.X)||!float.IsFinite(expected.Y)||!float.IsFinite(expected.Z))throw new Exception("Independent exact skin vertex mismatch.");count++;}
          }return count;
        }
        foreach(var pair in pairs)
        {
          foreach(double t in new[]{pair.Start,(pair.Start+pair.End)*.5,Math.BitDecrement(pair.End)})
          {
            using(var strictBlank=seq.SampleStoredClock(t))if(strictBlank.Slots.Count!=1||strictBlank.Slots[0] is not null)throw new Exception("Default strict preview accepted same-role overlap.");
            NativeAnimationRigBinding.ExperimentalReferenceOverlay? witness=null;using var actual=await seq.SampleExperimentalStoredClockAsync(t,token,w=>witness=w);var slot=actual.Slots[0]??throw new Exception("Exact NPC joint-only pose unavailable: "+actual.UnavailableReasons[0]);
            if(witness is null||witness.RoleKey!=0xF81F7CA0E91F1330UL||slot.ExperimentalSources is not {Count:2} receipts||!receipts.Select(r=>r.ActionIndex).SequenceEqual(new[]{pair.First,pair.Second})||!receipts.Select(r=>r.ClipIdentity.Ordinal).SequenceEqual(new[]{pair.Clip,41532L})||actual.TimelineSeconds!=t||seq.RetainedExperimentalAlternateCount!=1||actor.RetainedAlternateClipCount!=0)throw new Exception("Exact single-role source receipt or lease mismatch.");
            checkedVertices+=CompareSkin(witness.LocalMatrices,slot.Pose);float anchorTime=receipts[1].SourceSeconds;using var solo=actor.Clip.CreateFrame(anchorTime,true,token);strictControls+=CompareSkin(actor.Clip.Binding.LocalPose(anchorTime),solo);
            foreach(var (key,primitive) in slot.Pose.Primitives)changed+=primitive.Positions.Zip(solo.Primitives[key].Positions).Count(p=>p.First!=p.Second);
          }
        }
        if(seq.ExperimentalAlternateOpenCount!=2||checkedVertices==0||strictControls!=checkedVertices||changed==0||seq.VerifiedAlternateCoverage.Any(s=>s.Start<75.8d))throw new Exception("Adjacent experimental source reuse, strict coverage or changed vertices failed.");
        using(var tail=await seq.SampleExperimentalStoredClockAsync(75.8d,token)){if(tail.Slots[0]?.Clip.Ordinal!=41581||tail.Slots[0]?.ExperimentalSources is not null||seq.RetainedExperimentalAlternateCount!=0||actor.RetainedAlternateClipCount!=1)throw new Exception("Exact half-open transition to strict tail or alternate lease exclusivity failed.");}
        using(var back=await seq.SampleExperimentalStoredClockAsync(0,token)){if(back.Slots[0]?.ExperimentalSources?.First().ClipIdentity.Ordinal!=41579||actor.RetainedAlternateClipCount!=0||seq.RetainedExperimentalAlternateCount!=1)throw new Exception("Backward experimental seek did not retire strict alternate.");}
        using(var cancel=new CancellationTokenSource()){try{using var rejected=await seq.SampleExperimentalStoredClockAsync(36.2,cancel.Token,_=>cancel.Cancel());throw new Exception("Late experimental cancellation ignored.");}catch(OperationCanceledException){}if(seq.RetainedExperimentalAlternateCount!=0||actor.RetainedAlternateClipCount!=0)throw new Exception("Cancellation retained alternate sources.");}
        using(var strict=await seq.SampleStoredClockAsync(0,token))if(strict.Slots[0] is not null||seq.RetainedExperimentalAlternateCount!=0||actor.RetainedAlternateClipCount!=0)throw new Exception("Strict switch-off retained experimental source.");
        bool hold=false;var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);int uploads=0;
        await using var window=new CutsceneSequencePreviewWindow(seq,null,token,(i,m,c)=>{c.ThrowIfCancellationRequested();if(i!=0||!ReferenceEquals(m,actor.Model))throw new Exception("Wrong single-tile model");return Task.CompletedTask;},async(i,p,c)=>{if(i!=0)throw new Exception("Wrong tile");if(hold){entered.TrySetResult();await release.Task;}c.ThrowIfCancellationRequested();uploads++;return true;});
        await window.InitializeAsync();if(window.IsVisible||window.PublicationPending||!window.ActorTilesBlank||window.ExperimentalOverlapCheckBox.IsChecked!=false||window.ExperimentalOverlapCheckBox.Visibility!=Visibility.Visible||window.PublishedActorSlots.Count!=1)throw new Exception("Hidden one-tile strict default changed.");
        await window.SetExperimentalOverlapAsync(true);if(window.ActorTilesBlank||window.PublishedExperimentalSources.Single()?.First().ClipIdentity.Ordinal!=41579)throw new Exception("Single-tile opt-in failed.");
        await window.SeekAsync(36.2);if(window.ActorTilesBlank||window.PublishedExperimentalSources.Single()?.First().ClipIdentity.Ordinal!=41581)throw new Exception("Single-tile exact adjacent source switch failed.");
        hold=true;var late=window.SeekAsync(50);try{await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));if(!window.PublicationPending||window.PublishedTimelineSeconds is not null)throw new Exception("Late single-tile state published early");hold=false;var reverse=window.SeekAsync(1);release.TrySetResult();await Task.WhenAll(late,reverse);}finally{release.TrySetResult();}
        if(window.ActorTilesBlank||window.PublicationPending||window.PublishedTimelineSeconds!=1||window.PublishedExperimentalSources.Single()?.First().ClipIdentity.Ordinal!=41579)throw new Exception("Backward single-tile publication mixed generations.");
        await window.SetExperimentalOverlapAsync(false);if(!window.ActorTilesBlank||window.PublishedExperimentalSources.Single() is not null||seq.RetainedExperimentalAlternateCount!=0||actor.RetainedAlternateClipCount!=0)throw new Exception("Single-tile switch-off did not blank and retire leases.");
        Console.WriteLine($"PASS exact NPC ordinary isolated actor preview 0..75.8 (one other raw role omitted), {checkedVertices} independent finite skin vertices, {strictControls} strict controls, {changed} changed vs anchor, {uploads} hidden tile uploads, one alternate at a time; bounded read {read:N0}, no GPU/world/scalar render claim.");opened=true;
       }catch(Exception error){failure=error.ToString();throw;}
      };
      byCutscene.IsChecked=true;cutsceneSearch.Text="IDLE";for(int i=0;i<100&&cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal);i++)await Task.Delay(20);
      while(cutscenePrev.IsEnabled)cutscenePrev.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));CinematicAnimationLibraryView.CutsceneChoice? choice=null;
      for(int p=0;p<256;p++){choice=cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().SingleOrDefault(x=>ReferenceEquals(x.Entry,entry));if(choice is not null)break;if(!cutsceneNext.IsEnabled)break;cutsceneNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}
      if(choice is null)throw new Exception("Exact alphabetic NPC list unavailable.");cutsceneList.SelectedItem=choice;var button=(Button)library.FindName("PreviewCutscene");if(!button.IsEnabled||preview.IsEnabled||export.IsEnabled)throw new Exception("Single-role selected entry or strict separate action state incorrect.");button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
      view.ScriptRoles.SequenceProvider=null;if(!opened)throw new Exception("Exact ordinary NPC preview refused: "+failure+" / "+library.ActivityStatus);if(budget.UsedBytes>baseline+512*1024)throw new Exception("Single-role session leaked retained memory.");
      await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Single-role final ledger leak.");await view.DisposeAsync();Console.WriteLine("PASS user path exact alphabetic list -> Preview cutscene -> default-off experimental checkbox; ranking unchanged, ledger0.");exit=0;return;
    }
    var model=library.ModelChoices.Single(x=>x.Catalog.Ordinal==229093&&x.Container.Ordinal==229094&&x.RigId==688);
    if(model.HeadContext?.StoredPrefix!="_CHA_:KARA_EXT02_HEAD_BS"||!model.Label.StartsWith("Kara EXT02",StringComparison.Ordinal)||
       library.ModelChoices.Where(x=>x.HeadContext is not null).Any(x=>x.IsRigid||x.HeadContext!.Mesh.Ordinal!=x.Container.Ordinal)||
       library.ModelNameReadBytes>256L*1024*1024||library.ModelChoices.Where(x=>x.HeadContext is null).Count()==0||
       !library.ActivityStatus.Contains("stored head-context name",StringComparison.Ordinal))
      throw new Exception("Actual exact native name, optional fallback, identity or metadata read cap failed: "+library.ActivityStatus);
    var namedModels=library.ModelChoices.Where(x=>x.HeadContext is not null).ToArray();
    if(namedModels.Length<=19)throw new Exception("Alternate native profiles did not improve actual model-name coverage.");
    foreach(var (catalog,container,rig,label) in new[]{(177407L,177508L,356u,"Alice EXT02"),(110970L,111071L,642u,"Hank INT03"),(145365L,145366L,340u,"Todd 02")})
    {
        var exact=library.ModelChoices.Single(x=>x.Catalog.Ordinal==catalog&&x.Container.Ordinal==container&&x.RigId==rig);
        if(exact.HeadContext is null||!exact.Label.StartsWith(label,StringComparison.Ordinal))
            throw new Exception("Exact model-authored markerless label unavailable: "+label);
    }
    var north=library.ModelChoices.SingleOrDefault(x=>x.Catalog.Ordinal==209884&&x.Container.Ordinal==209985&&x.RigId==463);
    if(north is not null)
    {
        if(north.HeadContext?.StoredPrefix!="NORTH_INT01_HEAD_BS"||!north.Label.StartsWith("North INT01",StringComparison.Ordinal)||
           !north.HeadContext.LeftLabel.EndsWith("BS1",StringComparison.Ordinal))throw new Exception("Role alias replaced exact North model identity.");
        modelSearch.Text="North INT01";if(!modelBox.Items.Contains(north))throw new Exception("Exact numbered model name not searchable.");
    }
    Console.WriteLine($"Actual native head-context labels: {library.ModelChoices.Count(x=>x.HeadContext is not null)}/{library.ModelChoices.Count}, physical name metadata {library.ModelNameReadBytes:N0} bytes; Kara EXT02 exact, fallback preserved.");
    var chosenLibraryClip=model.Clips.First(x=>x.Action.Clip!.Ordinal==146112);
    if(!chosenLibraryClip.Name.Contains("KARA",StringComparison.OrdinalIgnoreCase))throw new Exception("Exact Kara animation label lost.");
    modelSearch.Text="Kara";if(!modelBox.Items.Contains(model)||modelBox.Items.Cast<CinematicAnimationLibraryView.ModelChoice>().Take(3).Any(m=>!m.Label.StartsWith("Kara",StringComparison.OrdinalIgnoreCase)))throw new Exception("Character name search missed or buried exact authored variant.");
    modelBox.SelectedItem=model;animSearch.Text=chosenLibraryClip.Name;animationBox.SelectedItem=chosenLibraryClip;
    var calls=0;view.ScriptRoles.AuthoredClipProvider=(request,isExport,token)=>{
       token.ThrowIfCancellationRequested();if(request.Catalog!=model.Catalog||request.SourceRig.Ordinal!=model.Container.Ordinal||request.Clip!=chosenLibraryClip.Action.Clip||request.ExportClipName!=chosenLibraryClip.Name||request.PreviewStoredSegment)throw new Exception("Simple action changed exact identity or ordinary full-source mode.");
       calls++;return Task.CompletedTask;};
    // Re-select to evaluate newly connected provider.
    animationBox.SelectedItem=null;animationBox.SelectedItem=chosenLibraryClip;
    if(!preview.IsEnabled||!export.IsEnabled)throw new Exception("Exact simple clip actions not available.");await Capture("-Kara");
    preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    if(calls!=2)throw new Exception("Simple action handoff did not run twice.");
    view.ScriptRoles.AuthoredClipProvider=(request,isExport,token)=>throw new InvalidOperationException("QA unsupported motion profile");
    preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    if(!library.ActivityStatus.Contains("QA unsupported motion profile"))throw new Exception("Simple preview failure hidden.");
    view.ScriptRoles.AuthoredClipProvider=null;
    animSearch.Text="no-such-animation-qa";if(animationBox.Items.Count!=0||preview.IsEnabled||export.IsEnabled)throw new Exception("No-match selection remained actionable.");
    var objects=library.ModelChoices.Where(m=>m.IsRigid).ToArray();
    if(objects.Length<3||objects.Any(m=>m.Clips.Any(c=>c.Item is null||!NativeRigidItemAnimationSession.CanAttempt(c.Item))))
      throw new Exception("Ordinary library omitted exact animated objects or exposed unsupported links.");
    var broomModel=objects.Single(m=>m.Container.Ordinal==33237&&m.Clips.Any(c=>c.Action.Clip?.Ordinal==33627));
    var broomClip=broomModel.Clips.First(c=>c.Action.Clip?.Ordinal==33627);
    modelSearch.Text="Broom";if(!modelBox.Items.Contains(broomModel)||!broomModel.DisplayLabel.Contains("object"))throw new Exception("Animated object name search/display failed.");
    modelBox.SelectedItem=broomModel;animSearch.Text=broomClip.Name;animationBox.SelectedItem=broomClip;
    var rigidCalls=0;
    view.ScriptRoles.LibraryRigidItemPresenter=async(session,isExport,token)=>{
       if(session.Catalog!=broomModel.Catalog||session.Clip!=broomClip.Action.Clip||session.ClipName!=broomClip.Name||session.PreviewSegmentRequested||session.PreviewSegment is not null)throw new Exception("Ordinary object action changed exact native identity or full-source mode.");
       var before=session.WorldPose(0,token);var after=session.WorldPose(session.Duration/2,token);
       if(before.Length!=5||before.Zip(after).All(p=>p.First==p.Second))throw new Exception("Actual Broom did not move.");
       if(isExport){using var inputs=await session.CreateFbxInputsAsync(token:token);if(inputs.Animation.Identity!=session.Clip||inputs.Animation.GeometryIdentity!=session.Catalog||inputs.Animation.Tracks.Count!=2)throw new Exception("Exact rigid export inputs changed.");}
       rigidCalls++;
    };
    if(!preview.IsEnabled||!export.IsEnabled)throw new Exception("Ordinary object actions were disabled despite exact link.");
    preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    if(rigidCalls!=2)throw new Exception("Ordinary object preview/export route failed: "+library.ActivityStatus);
    using(var canceled=new CancellationTokenSource())
    {
      canceled.Cancel();
      try{await view.ScriptRoles.RunLibraryRigidItemAsync(broomClip.Action,broomClip.Item!,false,canceled.Token);throw new Exception("Canceled object selection accepted.");}
      catch(OperationCanceledException){}
    }
    Console.WriteLine($"PASS ordinary animated objects: {objects.Length} exact distinct models / {objects.Sum(m=>m.Clips.Count)} named clip choices, actual Broom preview/export inputs through direct controls.");
    // Animation-first is the same exact candidate projection, never a guessed cross-model pairing.
    var byModel=(RadioButton)library.FindName("BrowseByModel");var byAnimation=(RadioButton)library.FindName("BrowseByAnimation");
    var nextPage=(Button)library.FindName("NextAnimationPage");var prevPage=(Button)library.FindName("PreviousAnimationPage");
    var pageStatus=(TextBlock)library.FindName("AnimationPageStatus");var associated=(TextBlock)library.FindName("AssociatedModelCount");
    if(!byModel.IsChecked.GetValueOrDefault()||library.IsAnimationFirst)throw new Exception("Model-first default changed.");
    var flattened=library.ModelChoices.SelectMany(m=>m.Clips.Select(c=>(Model:m,Clip:c))).ToArray();
    var sharedAnimation=flattened.GroupBy(x=>(x.Clip.Action.Clip,x.Clip.Name))
        .Where(g=>g.Select(x=>x.Model).Distinct().Count()>=2&&g.Count(x=>!x.Model.IsRigid)>=2&&g.Key.Name.Length>10)
        .OrderByDescending(g=>g.Count()).ThenBy(g=>g.Key.Name,StringComparer.Ordinal).First();
    var duplicate=flattened.GroupBy(x=>x.Clip.Name,StringComparer.OrdinalIgnoreCase)
        .Where(g=>g.Select(x=>(x.Clip.Action.Clip,x.Clip.Name)).Distinct().Count()>1&&g.Key.Length>10)
        .OrderBy(g=>g.Key,StringComparer.Ordinal).First();
    var baselineNames=library.ModelNameReadBytes;var baselineModels=library.ModelChoices.ToArray();
    async Task WaitSearch()
    {
        for(int i=0;i<100&&((TextBlock)library.FindName("AnimationCount")).Text.StartsWith("Searching",StringComparison.Ordinal);i++)await Task.Delay(20);
        if(((TextBlock)library.FindName("AnimationCount")).Text.StartsWith("Searching",StringComparison.Ordinal))throw new Exception("Animation search debounce timeout.");
    }
    async Task<CinematicAnimationLibraryView.GlobalClipChoice> FindGlobal(ResourceIdentity clip,string name)
    {
        animSearch.Text=name;await WaitSearch();while(prevPage.IsEnabled)prevPage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for(int p=0;p<250;p++)
        {
            var row=animationBox.Items.Cast<CinematicAnimationLibraryView.GlobalClipChoice>().SingleOrDefault(x=>x.Clip==clip&&x.Name==name);
            if(row is not null)return row;
            if(!nextPage.IsEnabled)break;nextPage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        throw new Exception("Exact global clip/name missing: "+name);
    }
    byAnimation.IsChecked=true;
    if(!library.IsAnimationFirst||animationBox.SelectedItem is not CinematicAnimationLibraryView.GlobalClipChoice broomResult||
       broomResult.Clip!=broomClip.Action.Clip||broomResult.Name!=broomClip.Name||!ReferenceEquals(modelBox.SelectedItem,broomModel)||!preview.IsEnabled||!export.IsEnabled)
        throw new Exception("Switch from model-first lost the exact Broom choice.");
    preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    if(rigidCalls!=4)throw new Exception("Reverse animation-first Broom route did not perform exact preview and export.");
    animSearch.Text="";if(preview.IsEnabled||export.IsEnabled||modelBox.Items.Count!=0)throw new Exception("Pending search kept stale Broom selected.");
    await WaitSearch();
    if(animationBox.Items.Count!=CinematicAnimationLibraryView.GlobalAnimationPageSize||!nextPage.IsEnabled||prevPage.IsEnabled||!pageStatus.Text.StartsWith("Page 1",StringComparison.Ordinal))
        throw new Exception("Global animation browse failed bounded initial page.");
    var firstGlobalPage=animationBox.Items.Cast<CinematicAnimationLibraryView.GlobalClipChoice>().Select(x=>(x.Clip,x.Name)).ToHashSet();
    nextPage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    if(animationBox.Items.Count>CinematicAnimationLibraryView.GlobalAnimationPageSize||!prevPage.IsEnabled||animationBox.Items.Cast<CinematicAnimationLibraryView.GlobalClipChoice>().Any(x=>firstGlobalPage.Contains((x.Clip,x.Name))))
        throw new Exception("Global paging overlapped or exceeded its bounds.");
    prevPage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    if(!animationBox.Items.Cast<CinematicAnimationLibraryView.GlobalClipChoice>().Select(x=>(x.Clip,x.Name)).ToHashSet().SetEquals(firstGlobalPage))
        throw new Exception("Global paging was not stable.");
    var expectedShared=sharedAnimation.Select(x=>x.Model).Distinct().ToHashSet();
    var global=await FindGlobal(sharedAnimation.Key.Clip!,sharedAnimation.Key.Name);
    if(global.ModelCount!=expectedShared.Count)throw new Exception("Global exact shared animation model count differs.");
    animationBox.SelectedItem=global;
    if(!modelBox.Items.Cast<CinematicAnimationLibraryView.ModelChoice>().ToHashSet().SetEquals(expectedShared)||
       modelBox.SelectedItem is not null||!associated.Text.Contains($"{expectedShared.Count:N0} stored")||preview.IsEnabled||export.IsEnabled)
        throw new Exception("Global association list inferred or omitted exact models or auto-selected a performer.");
    int reverseCalls=0;
    foreach(var candidate in sharedAnimation.Where(x=>!x.Model.IsRigid).DistinctBy(x=>x.Model).Take(2))
    {
        view.ScriptRoles.AuthoredClipProvider=(request,isExport,token)=>{
            token.ThrowIfCancellationRequested();if(request.Catalog!=candidate.Model.Catalog||request.SourceRig.Ordinal!=candidate.Model.Container.Ordinal||
                request.Clip!=candidate.Clip.Action.Clip||request.ExportClipName!=candidate.Clip.Name||request.PreviewStoredSegment)
                throw new Exception("Animation-first selected model/clip identity changed.");reverseCalls++;return Task.CompletedTask;};
        modelBox.SelectedItem=candidate.Model;
        if(!preview.IsEnabled||!export.IsEnabled)throw new Exception("Stored exact model candidate unavailable in reverse browser.");
        preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
        export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    }
    if(reverseCalls!=4)throw new Exception("Two distinct authored models did not receive the same exact clip.");
    Console.WriteLine($"Actual shared animation {global.Name}: {global.ModelCount} stored exact variants in candidate library; two separate preview/export handoffs passed.");
    var dupKeys=duplicate.Select(x=>(x.Clip.Action.Clip,x.Clip.Name)).Distinct().ToArray();
    var versionRows=new List<CinematicAnimationLibraryView.GlobalClipChoice>();
    foreach(var key in dupKeys)
        versionRows.Add(await FindGlobal(key.Clip!,key.Name));
    if(versionRows.Any(x=>x.VersionLabel is null)||versionRows.Select(x=>x.VersionLabel).Distinct().Count()!=versionRows.Count)
        throw new Exception("Different exact clip identities with the same stored display name merged.");
    Console.WriteLine($"Actual duplicate animation label {duplicate.Key}: {versionRows.Count} exact separately selectable versions.");
    animSearch.Text="no-such-animation-qa-reverse";if(preview.IsEnabled||export.IsEnabled||modelBox.Items.Count!=0)throw new Exception("Global no-match kept stale model/clip.");
    await WaitSearch();if(animationBox.Items.Count!=0||modelBox.Items.Count!=0||preview.IsEnabled||nextPage.IsEnabled)
        throw new Exception("Global no-match state failed.");
    // Navigation cancels the pending debounce without losing the mode/query; return fulfills it from retained in-memory choices.
    animSearch.Text=sharedAnimation.Key.Name;tabs.SelectedItem=view.FindName("NamedGameplayTab");await Task.Delay(300);
    if(animationBox.Items.Count!=0||modelBox.Items.Count!=0)throw new Exception("Hidden animation search executed after navigation cancel.");
    tabs.SelectedItem=view.FindName("CinematicTab");await WaitSearch();
    if(!library.IsAnimationFirst)throw new Exception("Navigation lost animation-first state.");
    global=await FindGlobal(sharedAnimation.Key.Clip!,sharedAnimation.Key.Name);animationBox.SelectedItem=global;
    var restore=sharedAnimation.First(x=>!x.Model.IsRigid);modelBox.SelectedItem=restore.Model;
    byModel.IsChecked=true;
    if(library.IsAnimationFirst||!ReferenceEquals(modelBox.SelectedItem,restore.Model)||!ReferenceEquals(animationBox.SelectedItem,restore.Clip)||
       budget.CategoryUsage.ContainsKey("global animation search page")||budget.CategoryUsage.ContainsKey("global animation search scratch")||
       library.ModelNameReadBytes!=baselineNames||!library.ModelChoices.SequenceEqual(baselineModels))
        throw new Exception("Return to model-first lost exact selection, changed projection, reread names or leaked global search data.");
    view.ScriptRoles.AuthoredClipProvider=null;
    Console.WriteLine("PASS animation-first exact model/object search, stable bounded paging, no-match, cancellation/navigation, model-first round trip and budget release.");
    // A single ordinary already-completed library build also produced bounded optional cutscene metadata.
    var cutIndex=view.ScriptRoles.CurrentCinematicIndex!;var cutRegistry=view.ScriptRoles.CurrentRegistryRoleIndex!;var cutCompatibility=view.ScriptRoles.CurrentRigCompatibilityIndex!;
    var cutEntries=cutIndex.Cutscenes;long originalScriptBytes=cutIndex.ScriptBytesRead,originalClipBytes=cutIndex.ClipHeaderBytesRead;
    Console.WriteLine($"Actual cutscene coverage: {cutIndex.CutsceneScriptsIndexed}/{cutIndex.Scope.Candidates.Count} scripts, {cutIndex.CutsceneScriptsOmitted} omitted, {cutEntries.Count} lists ({cutEntries.Count(x=>x.Complete)} complete/{cutEntries.Count(x=>!x.Complete)} partial), retained {cutIndex.CutsceneRetainedBytes} bytes, diagnostic {cutIndex.CutsceneCoverageDiagnostic??"none"}.");
    if(cutEntries.Count==0)throw new Exception("Optional cutscene corpus unavailable after one authorized library pass; report coverage before changing limits.");
    var overlapRank=CinematicSequenceDiscovery.Rank(cutEntries,a=>CinematicSequenceRequest.CandidateObjectGuid(a,cutRegistry,cutCompatibility),budget);
    if(overlapRank.Qualified==0||overlapRank.WithActivity==0||overlapRank.Visited!=cutEntries.Count||cutIndex.ScriptBytesRead!=originalScriptBytes||cutIndex.ClipHeaderBytesRead!=originalClipBytes)throw new Exception("Retained overlap discovery unavailable or reopened index sources.");
    Console.WriteLine($"Actual retained overlap discovery: {overlapRank.Qualified}/{overlapRank.WithActivity} lists with activity, {overlapRank.Visited} retained lists visited, {overlapRank.BoundedOmissions} bounded omissions, top {overlapRank.Ranked.Count}.");
    foreach(var rank in overlapRank.Ranked.Take(8))Console.WriteLine($"  candidate {rank.Entry.DisplayName} script={rank.Entry.Script.Ordinal} list={rank.Entry.ListStart} roles={rank.MaximumRoles} overlap={rank.OverlapSeconds:R}s roleSeconds={rank.RoleSeconds:R} previewRoleSeconds={rank.PreviewRoleSeconds:R}");
    var alternate=overlapRank.Ranked.FirstOrDefault(x=>x.OverlapSeconds>=1&&x.Entry.Script.Ordinal!=232613&&x.Entry.Script.Ordinal!=232195)??throw new Exception("No alternate role-overlap candidate.");Console.WriteLine($"Data-ranked alternate {alternate.Entry.DisplayName}: script={alternate.Entry.Script.Ordinal}, list={alternate.Entry.ListStart}");
    if(alternate.Entry.Activity is {} alternateActivity)
    {
      var byAction=alternateActivity.Actions.ToDictionary(a=>a.ActionIndex);
      var plan=CinematicIntervalSweep.Plan(alternateActivity.Actions.Select(a=>new CinematicIntervalSweep.Action(a.ActionIndex,a.RoleKey,a.Start,a.End)).ToArray(),alternateActivity.Start,alternateActivity.End);
      foreach(var i in plan.Take(12))Console.WriteLine($"Alternate retained interval {i.Start:R}..{i.End:R}: "+string.Join(" | ",i.UniqueActions.Select(k=>{var c=byAction[k.Value];var row=c.ExactRow;var proof=row is null?null:cutCompatibility.ForAction(row,cutRegistry);return $"{row?.RoleName} key={k.Key:X16} action={k.Value} clip={row?.Clip?.Ordinal} rig={proof?.Pair.Container.Ordinal}:{proof?.Pair.RigId} eligible={row is not null&&c.DirectSegmentCandidate&&CinematicSequenceRequest.CandidateObjectGuid(row,cutRegistry,cutCompatibility) is not null}";})));
    }
    var batchRoles=new[]{0xBB9865555F914F1AUL,0x45616BADA60AAF50UL};
    var batchRows=new Dictionary<int,CinematicCutsceneActionClock>();
    var batchPlan=new List<(double Start,double End,int?[] Expected)>();
    long batchExplicitUpper=0,batchModelExtentSum=0;
    if(args.Contains("--batch-manifest")||args.Contains("--batch-lazy-alternate")||args.Contains("--refusal-diagnostics")||args.Contains("--coverage-check"))
    {
      if(alternate.Entry.Script.Ordinal!=274040||alternate.Entry.ListStart!=24581||alternate.Entry.DisplayName!="mCyc_2"||alternate.Entry.Activity is not {} activity)throw new Exception("Exact batch source changed; do not substitute.");
      var allActions=activity.Actions.ToDictionary(a=>a.ActionIndex);
      var anchors=new[]{allActions[12].ExactRow!,allActions[44].ExactRow!};
      var anchorProofs=anchors.Select(a=>cutRegistry.ForAction(a)??throw new Exception("Exact batch role missing.")).ToArray();
      if(anchorProofs.Any(r=>r.ObjectGuid is null)||anchorProofs.Select(r=>r.ObjectGuid).Distinct().Count()!=2||anchors.Select(a=>a.Keys.Primary).SequenceEqual(batchRoles)==false)throw new Exception("Exact batch role identities changed.");
      var sweep=CinematicIntervalSweep.Plan(activity.Actions.Select(a=>new CinematicIntervalSweep.Action(a.ActionIndex,a.RoleKey,a.Start,a.End)).ToArray(),activity.Start,activity.End);
      if(sweep.Count>64)throw new Exception("Batch span cap exceeded.");
      foreach(var interval in sweep)
      {
        var expected=new int?[2];
        for(int i=0;i<2;i++)
        {
          if(interval.UnknownRoleActive||!interval.UniqueActions.TryGetValue(batchRoles[i],out int action)||!allActions.TryGetValue(action,out var clock)||!clock.DirectSegmentCandidate||clock.ExactRow is not {} batchRow)continue;
          var role=cutRegistry.ForAction(batchRow);var pair=cutCompatibility.ForAction(batchRow,cutRegistry);var initial=anchorProofs[i];
          if(role is null||pair is null||!AuthoredCinematicClipRequest.CanAttempt(role,pair)||role.ObjectGuid!=initial.ObjectGuid||role.Group!=initial.Group||role.Collection!=initial.Collection||role.GuidExtent!=initial.GuidExtent||role.Model?.Catalog!=initial.Model?.Catalog||role.Model?.DirectorySha256!=initial.Model?.DirectorySha256||pair.Pair.Container.Ordinal!=40338||pair.Pair.RigId!=301||pair.SkeletonIdentity!=cutCompatibility.ForAction(anchors[i],cutRegistry)?.SkeletonIdentity)continue;
          expected[i]=action;batchRows.TryAdd(action,clock);
        }
        batchPlan.Add((interval.Start,interval.End,expected));
      }
      if(batchRows.Count is <2 or >64||batchPlan.Count==0)throw new Exception("Batch distinct action cap or coverage unavailable.");
      long[] reviewedClips=[274095,274059,274075,274079,274083,274091,274099,274099,274087,274087,274043,274067,274051,274043,274043,274107,274123,274103,274139,274111,274127,274119,274119,274115,274135,274131,274057,274065,274049];
      int[] reviewedActions=[0,1,2,3,4,5,6,7,8,9,11,12,13,14,15,32,33,34,35,36,37,38,39,40,41,42,43,44,45];
      if(alternate.Entry.ListSha256!="03a67a33c71dfbe7e0b4536431493b7d2ec7df5fbaab7f836a0d59a81ff24289"||anchorProofs[0].ObjectGuid!=0xF24F0AE586E8F279UL||anchorProofs[1].ObjectGuid!=0x1D87215463A612B2UL||batchPlan.Count!=26||!batchRows.Keys.Order().SequenceEqual(reviewedActions)||!batchRows.OrderBy(x=>x.Key).Select(x=>x.Value.ExactRow!.Clip!.Ordinal).SequenceEqual(reviewedClips))throw new Exception("Exact reviewed batch manifest changed; no new source admitted.");
      Console.WriteLine($"BATCH MANIFEST {reviewedClips.Distinct().Count()} unique exact clip resources.");
      Console.WriteLine($"BATCH MANIFEST exact source {alternate.Entry.Script.Ordinal}:{alternate.Entry.ListStart}..{alternate.Entry.ListEnd}; list={alternate.Entry.ListSha256}; role GUIDs {anchorProofs[0].ObjectGuid:X16}/{anchorProofs[1].ObjectGuid:X16}; catalog={anchorProofs[0].Model!.Catalog!.Ordinal}/{anchorProofs[1].Model!.Catalog!.Ordinal}; rig40338:301; {batchPlan.Count} spans, {batchRows.Count} exact selected actions.");
      var scriptRecord=snapshot.Records[(int)alternate.Entry.Script.Ordinal];if(scriptRecord.Type!=4288||scriptRecord.StoredSize>8*1024*1024)throw new Exception("Batch script extent unsupported.");
      foreach(var (index,clock) in batchRows.OrderBy(r=>r.Key))
      {
        var batchRow=clock.ExactRow!;var proof=cutRegistry.ForAction(batchRow)!;var pair=cutCompatibility.ForAction(batchRow,cutRegistry)!;
        var clipRecord=snapshot.Records[(int)batchRow.Clip!.Ordinal];var group=snapshot.Records[(int)proof.Group!.Ordinal];var batchCollection=snapshot.Records[(int)proof.Collection!.Ordinal];var batchModel=snapshot.Records[(int)pair.Pair.Container.Ordinal];
        if(clipRecord.Type!=2033||clipRecord.Id!=batchRow.RawClip.Id||clipRecord.Validity!=Deviant.Core.ResourceValidity.Valid||clipRecord.StoredSize is <48 or >8*1024*1024||group.Type!=19000||group.StoredSize>GameObjectRegistryReader.MaximumGroupBytes||batchCollection.Type!=19001||batchCollection.StoredSize>1024*1024||batchModel.Type!=29)throw new Exception("Exact batch record bounds unavailable.");
        long explicitUpper=checked(scriptRecord.StoredSize+group.StoredSize+batchCollection.StoredSize+9+4*clipRecord.StoredSize);
        batchExplicitUpper=checked(batchExplicitUpper+explicitUpper);batchModelExtentSum=checked(batchModelExtentSum+batchModel.StoredSize);
        Console.WriteLine($"  action={index} role={clock.RoleKey:X16} clip={batchRow.Clip.Ordinal} native={batchRow.RawClip.Id} extent={clipRecord.VolumeName}:{clipRecord.Offset}+{clipRecord.StoredSize} clock={clock.Start:R}..{clock.End:R} sourceRequestsUpper={explicitUpper}");
        // One reverse seek may reacquire only the observed first alternate pair; include its upper bound.
        if(index is 13 or 45){batchExplicitUpper=checked(batchExplicitUpper+explicitUpper);batchModelExtentSum=checked(batchModelExtentSum+batchModel.StoredSize);}
      }
      if(batchExplicitUpper>512L*1024*1024)throw new Exception("Explicit clip/script/registry source request cap exceeded.");
      Console.WriteLine($"BATCH MANIFEST explicit source-request upper {batchExplicitUpper:N0} bytes (script/group/collection/catalog + four clip extents per admission incl one reverse pair); rig container extent sum {batchModelExtentSum:N0} bytes, not native internal physical I/O.");
      if(args.Contains("--batch-manifest"))
      {
        await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Batch manifest retained workspace memory.");await view.DisposeAsync();Console.WriteLine("PASS bounded manifest only; all leases clear, no batch clip admission.");exit=0;return;
      }
    }
    if(cutIndex.CutsceneRetainedBytes>CinematicCutsceneCatalog.MaximumTotalRetainedBytes||cutIndex.CutsceneActivityBytes>CinematicCutsceneCatalog.MaximumActivityBytes||cutEntries.Count>CinematicCutsceneCatalog.MaximumLists)throw new Exception("Optional cutscene limits exceeded.");
    byCutscene.IsChecked=true;
    if(!library.IsCutsceneFirst||!cutsceneCoverage.Text.Contains("Not every game cutscene")||cutsceneList.Items.Count>128||preview.IsEnabled)throw new Exception("Cutscene mode initial coverage/paging failed.");
    var firstCutscenePage=cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().Select(x=>(x.Entry.Script,x.Entry.ListStart)).ToHashSet();
    if(cutsceneNext.IsEnabled){cutsceneNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));if(cutsceneList.Items.Count>128||cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().Any(x=>firstCutscenePage.Contains((x.Entry.Script,x.Entry.ListStart))))throw new Exception("Cutscene page overlap or bound failed.");cutscenePrev.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}
    async Task WaitCutsceneSearch(){for(int i=0;i<100&&cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal);i++)await Task.Delay(20);if(cutsceneCount.Text.StartsWith("Searching",StringComparison.Ordinal))throw new Exception("Cutscene search did not settle.");}
    async Task<CinematicAnimationLibraryView.CutsceneChoice> FindCutscene(CinematicCutsceneEntry e)
    {
      cutsceneSearch.Text=e.DisplayName;await WaitCutsceneSearch();while(cutscenePrev.IsEnabled)cutscenePrev.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      for(int p=0;p<256;p++)
      {
       var choice=cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().SingleOrDefault(x=>ReferenceEquals(x.Entry,e));if(choice is not null)return choice;
       if(!cutsceneNext.IsEnabled)break;cutsceneNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      }
      throw new Exception("Exact cutscene selection missing: "+e.DisplayName);
    }
    var actorFilter=(CheckBox)library.FindName("ActorPreviewCandidates");actorFilter.IsChecked=true;await WaitCutsceneSearch();
    var rankedRows=cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().ToArray();
    if(rankedRows.Length!=overlapRank.Ranked.Count||rankedRows.Where((r,i)=>!ReferenceEquals(r.Entry,overlapRank.Ranked[i].Entry)||r.Opportunity is null).Any()||!cutsceneCount.Text.Contains("stored overlap candidates")||cutIndex.ScriptBytesRead!=originalScriptBytes||cutIndex.ClipHeaderBytesRead!=originalClipBytes)throw new Exception("Task-first ranked filter substituted candidates or reread indexed sources.");
    cutsceneSearch.Text=alternate.Entry.DisplayName;await WaitCutsceneSearch();if(!cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().Any(r=>ReferenceEquals(r.Entry,alternate.Entry)))throw new Exception("Ranked name search lost exact candidate.");
    if(args.Contains("--ranked-alternate"))
    {
      // The ranked retained entry alone decides the candidate. Pin the observed exact identity before opening any new source.
      if(alternate.Entry.Script.Ordinal!=274040||alternate.Entry.ListStart!=24581||alternate.Entry.DisplayName!="mCyc_2")throw new Exception("Ranked alternate changed; do not substitute an unreviewed source.");
      cutsceneList.SelectedItem=cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().Single(r=>ReferenceEquals(r.Entry,alternate.Entry));
      bool qualifiedAlternate=false;view.ScriptRoles.SequenceProvider=async(request,ct)=>{
        if(!ReferenceEquals(request.Entry,alternate.Entry))throw new Exception("Alternate source substituted.");
        bool batchMode=args.Contains("--batch-lazy-alternate"),diagnoseRefusals=args.Contains("--refusal-diagnostics"),checkMode=args.Contains("--coverage-check");using var batchDeadline=CancellationTokenSource.CreateLinkedTokenSource(ct);if(batchMode||diagnoseRefusals||checkMode)batchDeadline.CancelAfter(TimeSpan.FromSeconds(diagnoseRefusals?60:180));var batchWatch=System.Diagnostics.Stopwatch.StartNew();var runToken=batchDeadline.Token;
        await using var refs=new CatalogReferenceProvider(snapshot,budget);
        await using var catalog=new TextureCatalogSession(snapshot,new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp),referenceProvider:refs);
        using var pause=catalog.PauseBackgroundDiscovery();await using var texture=new NativeTextureSession(catalog);var models=new NativeModelSession(texture,budget);
        using var seq=await CinematicSequenceSession.OpenAsync(snapshot,request,refs,models,budget,runToken);
        if(seq.Actors.Count<2||seq.Actors.Select(a=>a.Request.Role.ObjectGuid).Distinct().Count()!=seq.Actors.Count||seq.Duration<=0)throw new Exception("Alternate exact role binding refused.");
        foreach(double elapsed in new[]{0,seq.Duration*.5,seq.Duration*.2,seq.Duration})
        {
          using var frame=seq.Sample(elapsed,runToken);if(!frame.HasQualifiedActors||frame.Slots.Count!=seq.Actors.Count)throw new Exception("Alternate shared frame incomplete.");
          for(int i=0;i<seq.Actors.Count;i++)
          {
            var actor=seq.Actors[i];var slot=frame.Slots[i]??throw new Exception("Alternate actor slot absent.");
            float time=actor.Segment.SourceSeconds(frame.TimelineSeconds-actor.Segment.TimelineStart);if(time!=slot.SourceSeconds)throw new Exception("Alternate clock mismatch.");
            using var direct=actor.Clip.CreateFrame(time,true,runToken);foreach(var (key,p) in slot.Pose.Primitives){var q=direct.Primitives[key];if(p.Positions.Count!=q.Positions.Count||p.Positions.Zip(q.Positions).Any(v=>v.First!=v.Second||!float.IsFinite(v.First.X)||!float.IsFinite(v.First.Y)||!float.IsFinite(v.First.Z)))throw new Exception("Alternate actual source vertex mismatch.");}
          }
        }
        if(diagnoseRefusals)
        {
          int[] exactActions=[3,5,7,15,32,42];long[] exactClips=[274079,274091,274099,274043,274107,274131];
          if(!exactActions.Select(i=>batchRows[i].ExactRow!.Clip!.Ordinal).SequenceEqual(exactClips)||seq.Actors.Count!=2||seq.Actors.Any(a=>a.Request.SourceRig.Ordinal!=40338||a.Request.Catalog.Ordinal!=40337))throw new Exception("Exact refusal diagnostic manifest changed.");
          int classified=0,recovered=0;
          foreach(int index in exactActions)
          {
            runToken.ThrowIfCancellationRequested();
            var stored=batchRows[index].ExactRow!;var candidate=request.Candidates.Single(c=>ReferenceEquals(c.Action,stored));
            var owner=seq.Actors.Single(a=>a.Request.Action.Keys.Primary==stored.Keys.Primary);
            if(candidate.Role.ObjectGuid!=owner.Request.Role.ObjectGuid||candidate.SourceRig!=owner.Request.SourceRig||candidate.Catalog!=owner.Request.Catalog)throw new Exception("Refusal actor identity changed.");
            string stage="exact authored occurrence revalidation";
            try
            {
              var spec=await candidate.RevalidateAsync(snapshot,budget,runToken);
              if(spec is null){classified++;Console.WriteLine($"REFUSAL action={index} clip={candidate.Clip.Ordinal} stage={stage}: exact stored segment not supported.");continue;}
              stage="exact inline clip decoding";
              Deviant.Formats.Animation.AnimationVersion14Timing timing;CompatibleArchiveClipSelector selector;
              using(var inline=await NativeInlineAnimationClipSession.OpenAsync(snapshot,candidate.Clip,candidate.Action.RawClip.Id,budget,token:runToken))
              {timing=inline.Samples.Timing;selector=candidate.Selector with{InlineSha256=inline.Extent.PayloadSha256};}
              stage="exact authored source trim";
              var a=spec.Animation;var t=spec.Clock;float trimStart=a.StartFrame*timing.Period,trimEnd=a.EndFrame*timing.Period;
              float first=trimStart+(float)(t.LocalOffsetSeconds!.Value*1000)/1000f*a.Speed;
              float last=trimStart+((float)(t.EndSeconds!.Value*1000)-(float)(t.StartSeconds!.Value*1000)+(float)(t.LocalOffsetSeconds.Value*1000))/1000f*a.Speed;
              var segment=spec.Bind(timing);
              if(segment is null)
              {
                string reason=a.EndFrame>timing.Count-1?"authored end frame exceeds decoded source frame count":!float.IsFinite(trimStart)||!float.IsFinite(trimEnd)||trimEnd>timing.Duration||trimEnd<=trimStart?"authored frame trim exceeds decoded source duration":!float.IsFinite(first)||!float.IsFinite(last)||first<trimStart||last<first?"authored mapped source interval invalid":last>trimEnd?"authored mapped terminal time exceeds exact trim end":"other strict source timing prerequisite";
                classified++;Console.WriteLine($"REFUSAL action={index} clip={candidate.Clip.Ordinal} stage={stage}: {reason}; movie={t.StartSeconds:R}..{t.EndSeconds:R} offset={t.LocalOffsetSeconds:R}s loops={a.Loops} speed={a.Speed:R} frames={a.StartFrame:R}..{a.EndFrame:R}; decodedCount={timing.Count} period={timing.Period:R} duration={timing.Duration:R}; trim={trimStart:R}..{trimEnd:R} mapped={first:R}..{last:R} delta={last-trimEnd:R}s.");
                continue;
              }
              if(!segment.UsesNativeGridTerminalNormalization||last<=trimEnd||segment.SourceSeconds(segment.Duration)!=trimEnd||segment.SourceSeconds(Math.BitDecrement(segment.Duration))!=trimEnd)throw new InvalidDataException("Exact terminal correction witness missing.");
              stage="exact compatible source model/rig admission";
              var container=owner.Clip.ModelContainer;container.EnsureUnchanged();
              var rigFrame=container.Directory.FindNative(2013,candidate.Evidence.Pair.RigId).Single(f=>f.Identity==candidate.SourceRig);
              using var catalogRefs=await refs.ReadAsync(candidate.Catalog,runToken);
              var descriptor=new AssetDescriptor(rigFrame.Identity,candidate.Revision,"Characters",candidate.DisplayName,null,AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],container.SourceExtents);
              var binding=new CharacterModelBindingReader().Read(container,descriptor,candidate.Catalog,catalogRefs.Result,new(),runToken);
              if(binding.Diagnostic is not null||binding.SelectedIdentity!=candidate.SourceRig||binding.CatalogIdentity!=candidate.Catalog)throw new InvalidDataException(binding.Diagnostic??"Exact binding differs.");
              var detail=binding.Lods.First(l=>l.Selection is not null&&l.Diagnostic is null);var mesh=owner.Model.Meshes.Values.Single(m=>m.Identity==detail.MeshDataIdentity&&m.GroupIndex==detail.GroupIndex);
              using var admitted=await CompatibleArchiveClipSession.OpenAsync(snapshot,binding,mesh,selector,budget,runToken);
              if(admitted.Descriptor.Identity!=candidate.Clip||admitted.Binding.SkeletonIdentity!=candidate.SourceRig)throw new InvalidDataException("Diagnostic exact clip/rig identity differs.");
              stage="exact finite pose sampling";
              foreach(double time in new[]{0d,segment.Duration*.5,Math.BitDecrement(segment.Duration),segment.Duration})
              {using var frame=admitted.CreateFrame(segment.SourceSeconds(time),true,runToken);if(frame.Primitives.Count==0||frame.Primitives.Values.SelectMany(p=>p.Positions).Any(v=>!float.IsFinite(v.X)||!float.IsFinite(v.Y)||!float.IsFinite(v.Z)))throw new InvalidDataException("Corrected source pose is nonfinite.");}
              classified++;recovered++;Console.WriteLine($"RECOVERED action={index} clip={candidate.Clip.Ordinal}: exact integer stored grid {a.StartFrame:R}..{a.EndFrame:R}, decodedCount={timing.Count}, period={timing.Period:R}; prior mapped terminal={last:R}, authored trim={trimEnd:R}, raw delta={last-trimEnd:R}s; corrected endpoint={segment.SourceSeconds(segment.Duration):R}. Actual finite source poses at start/mid/last/end.");
            }
            catch(Exception error)when(error is not Deviant.Core.ArchiveException {Code:"SourceChanged"}&&(error is InvalidDataException or IOException))
            {classified++;Console.WriteLine($"REFUSAL action={index} clip={candidate.Clip.Ordinal} stage={stage}: {error.GetType().Name} {error.Message}");}
          }
          if(classified!=exactActions.Length||recovered!=exactActions.Length||batchWatch.Elapsed.TotalSeconds>60)throw new Exception("Exact six terminal recovery proofs incomplete or time bound exceeded.");
          Console.WriteLine($"PASS six exact previously refused source poses recovered in {batchWatch.Elapsed.TotalSeconds:0.000}s with integer-grid/ULP proof only.");qualifiedAlternate=true;return;
        }
        var initialModels=seq.Actors.Select(a=>a.Model).ToArray();double nextBoundary=13.5999990234375,nextEnd=24.266666015625;
        if(args.Contains("--lazy-alternate"))
        {
          var retained=alternate.Entry.Activity!.Actions.Where(a=>a.ActionIndex is 13 or 45).OrderBy(a=>a.ActionIndex).ToArray();
          if(retained.Length!=2||retained[0].ExactRow?.Clip?.Ordinal!=274051||retained[1].ExactRow?.Clip?.Ordinal!=274049||retained.Any(a=>a.Start!=nextBoundary||a.End!=nextEnd))throw new Exception("Exact observed alternate actions changed; do not substitute.");
          if(seq.VerifiedAlternateCoverage.Count!=0||seq.Actors.Any(a=>a.RetainedAlternateClipCount!=0))throw new Exception("Alternate clips eagerly loaded before seek.");
          try{using var cancelled=await seq.SampleStoredClockAsync(nextBoundary,new CancellationToken(true));throw new Exception("Precancelled lazy seek admitted.");}catch(OperationCanceledException){}
          if(seq.Actors.Any(a=>a.RetainedAlternateClipCount!=0))throw new Exception("Precancelled seek retained alternate.");
          foreach(double t in new[]{nextBoundary,(nextBoundary+nextEnd)*.5,Math.BitDecrement(nextEnd)})
          {
            using var frame=await seq.SampleStoredClockAsync(t-seq.KnownStart,ct);
            if(!frame.HasQualifiedActors||frame.TimelineSeconds!=t)throw new Exception("Exact adjacent alternate interval refused.");
            for(int i=0;i<seq.Actors.Count;i++)
            {
              var actor=seq.Actors[i];var slot=frame.Slots[i]??throw new Exception("Exact alternate slot absent.");var expected=retained.Single(a=>a.RoleKey==actor.Request.Action.Keys.Primary);
              if(slot.ActionIndex!=expected.ActionIndex||slot.Clip!=expected.ExactRow!.Clip||!ReferenceEquals(initialModels[i],actor.Model)||actor.RetainedAlternateClipCount!=1)throw new Exception("Alternate source/model substitution.");
              var admitted=actor.FindAdmittedAlternate(slot.ActionIndex,slot.Clip)??throw new Exception("Exact admitted alternate source unavailable.");
              using var direct=admitted.CreateFrame(slot.SourceSeconds,true,ct);foreach(var (key,p) in slot.Pose.Primitives){var q=direct.Primitives[key];if(p.Positions.Count!=q.Positions.Count||p.Positions.Zip(q.Positions).Any(v=>v.First!=v.Second||!float.IsFinite(v.First.X)||!float.IsFinite(v.First.Y)||!float.IsFinite(v.First.Z)))throw new Exception("Alternate independent source vertices differ.");}
            }
          }
          if(seq.VerifiedAlternateCoverage.Count!=2||seq.VerifiedAlternateCoverage.Any(i=>i.Start!=nextBoundary||i.End!=nextEnd))throw new Exception("Exact alternate source coverage not retained.");
          using(var back=await seq.SampleStoredClockAsync(Math.BitDecrement(nextBoundary)-seq.KnownStart,ct))
            if(!back.HasQualifiedActors||back.Slots.Where((s,i)=>s?.Clip!=seq.Actors[i].Request.Clip).Any())throw new Exception("Backward seek retained stale alternate source.");
          Console.WriteLine($"PASS exact adjacent lazy mCyc_2 transition {nextBoundary:R}..{nextEnd:R}, clips274051/274049, exact finite vertices, same retained actor meshes and one alternate each.");
        }
        bool holdAlternate=false,failCoverageSource=false;var enteredAlternate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var releaseAlternate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var window=new CutsceneSequencePreviewWindow(seq,null,runToken,(i,s,t)=>{t.ThrowIfCancellationRequested();if(!ReferenceEquals(s,seq.Actors[i].Model))throw new Exception("Wrong alternate displayed model.");return Task.CompletedTask;},async(i,p,t)=>{if(holdAlternate&&i==1){enteredAlternate.TrySetResult();await releaseAlternate.Task;}t.ThrowIfCancellationRequested();if(failCoverageSource)throw new Deviant.Core.ArchiveException("SourceChanged","Simulated hidden fixture source change.");return true;});
        await window.InitializeAsync();await window.SeekAsync(seq.Start-seq.KnownStart+seq.Duration*.75);await window.SeekAsync(seq.Start-seq.KnownStart+seq.Duration*.25);
        if(window.IsVisible||window.PublicationPending||window.PublishedSourceSeconds.Count!=seq.Actors.Count)throw new Exception("Alternate hidden shared clock not published.");
        if(checkMode)
        {
          if(seq.Actors.Count!=2||seq.Actors.Any(a=>a.Request.SourceRig.Ordinal!=40338||a.Request.Catalog.Ordinal!=40337)||!seq.Actors.Select(a=>a.Request.Role.ObjectGuid).Order().SequenceEqual(new ulong?[]{0x1D87215463A612B2UL,0xF24F0AE586E8F279UL}))throw new Exception("Coverage test exact role/model identity changed.");
          using(var limited=await seq.CheckCoverageAsync(token:runToken,maximumSpans:1))
          {if(limited.Complete||limited.TotalIntervals!=26||limited.CheckedIntervals!=1||limited.PartialReason!="Interval limit reached."||Math.Abs(limited.VerifiedCommonSeconds-nextBoundary)>1e-8||!budget.CategoryUsage.ContainsKey("cutscene coverage check metadata"))throw new Exception("Coverage interval cap or retained result ledger wrong.");}
          using(var limited=await seq.CheckCoverageAsync(token:runToken,maximumActions:1))
          {if(limited.Complete||limited.CheckedIntervals!=0||limited.PartialReason!="Action limit reached."||limited.VerifiedCommonSeconds!=0)throw new Exception("Coverage action cap ignored.");}
          using(var preCancelled=await seq.CheckCoverageAsync(token:new CancellationToken(true)))
          {if(preCancelled.Complete||preCancelled.CheckedIntervals!=0||preCancelled.PartialReason!="Cancelled.")throw new Exception("Coverage pre-cancel was not partial.");}
          if(budget.CategoryUsage.ContainsKey("cutscene coverage check metadata"))throw new Exception("Capped coverage result retained ledger after disposal.");
          var button=window.CoverageCheckButton;double restoreTime=window.PublishedTimelineSeconds??throw new Exception("Coverage prior frame absent.");
          var priorClips=window.PublishedActorClips.ToArray();if(!button.IsEnabled)throw new Exception("Coverage button unavailable after preview.");
          button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var cancelTask=window.CoverageCheckTask??throw new Exception("Coverage button did not start check.");
          for(int i=0;i<500&&window.CoverageCheckActive&&(window.CoverageProgress?.CheckedIntervals??0)<1;i++)await Task.Delay(10,runToken);
          if(!window.CoverageCheckActive||(window.CoverageProgress?.CheckedIntervals??0)<1||!window.PublicationPending)throw new Exception("Coverage progress or pending barrier unavailable.");
          if(window.StoredRootMotionCheckBox.IsEnabled||window.PublishedRootMotionSources.Count!=0)throw new Exception("Coverage retained the root control or published motion.");
          try{await window.SeekAsync(restoreTime-seq.KnownStart);throw new Exception("Concurrent preview seek accepted during coverage.");}catch(InvalidOperationException e)when(e.Message.Contains("coverage check")){}
          button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await cancelTask.WaitAsync(TimeSpan.FromSeconds(30),runToken);
          var cancelled=window.LastCoverageCheck??throw new Exception("Cancelled coverage did not report partial result.");
          if(!window.StoredRootMotionCheckBox.IsEnabled)throw new Exception("Root control unavailable after coverage cancellation.");
          if(cancelled.Complete||cancelled.CheckedIntervals<1||cancelled.CheckedIntervals>=26||cancelled.PartialReason!="Cancelled."||window.CoverageCheckActive||!button.IsEnabled||window.PublicationPending||window.PublishedTimelineSeconds!=restoreTime||!window.PublishedActorClips.SequenceEqual(priorClips)||!window.CoverageCheckStatus.Contains("Partial"))throw new Exception("Coverage cancel did not restore prior exact preview or label only checked intervals.");
          Console.WriteLine($"PASS WPF coverage cancel after {cancelled.CheckedIntervals}/26 intervals, restore exact prior time and clips, concurrent scrub refused.");
          button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var retry=window.CoverageCheckTask??throw new Exception("Coverage retry did not start.");await retry.WaitAsync(TimeSpan.FromSeconds(180),runToken);
          var result=window.LastCoverageCheck??throw new Exception("Coverage retry result absent.");
          if(!result.Complete||result.TotalIntervals!=26||result.CheckedIntervals!=26||Math.Abs(result.VerifiedCommonSeconds-242.76665625)>1e-8||Math.Abs(result.VerifiedActorSeconds-486.899984375)>1e-8||result.RejectedSlots!=0||result.UnboundSlots!=1||result.UncheckedIntervals!=0||Math.Abs(result.CandidateCommonSeconds-242.76665625)>1e-8||window.PublicationPending||window.PublishedTimelineSeconds!=restoreTime||!window.PublishedActorClips.SequenceEqual(priorClips)||seq.Actors.Any(a=>a.RetainedAlternateClipCount>1)||!window.CoverageCheckStatus.Contains("1 unbound"))throw new Exception("Actual coverage retry summary or restore disagrees with verified batch.");
          Console.WriteLine($"PASS WPF Check animation coverage: {result.CheckedIntervals}/{result.TotalIntervals}, common {result.VerifiedCommonSeconds:R}s, actor-seconds {result.VerifiedActorSeconds:R}, rejected {result.RejectedSlots}, unbound {result.UnboundSlots}; exact prior time/clip restored, same models and cache bound.");
          failCoverageSource=true;
          try{await window.SeekAsync(restoreTime-seq.KnownStart);throw new Exception("Simulated source change accepted.");}catch(Deviant.Core.ArchiveException e)when(e.Code=="SourceChanged"){}
          if(window.StoredRootMotionCheckBox.IsEnabled||window.PublishedRootMotionSources.Count!=0)throw new Exception("Source change retained root motion.");
          if(window.LastCoverageCheck is not null||button.IsEnabled||!window.ActorTilesBlank||!window.PublicationPending||window.PublishedActorClips.Any(c=>c is not null)||!window.CoverageCheckStatus.Contains("source changed")||budget.CategoryUsage.ContainsKey("cutscene coverage check metadata"))throw new Exception("Source change retained stale coverage summary, tile or ledger.");
          Console.WriteLine("PASS simulated source-changed receipt invalidates prior checked result/tiles and releases coverage ledger; original source untouched.");
        }
        if(batchMode)
        {
          if(seq.Actors.Count!=2||seq.Actors.Any(a=>a.Request.SourceRig.Ordinal!=40338||a.Request.Catalog.Ordinal!=40337)||!seq.Actors.Select(a=>a.Request.Role.ObjectGuid).Order().SequenceEqual(new ulong?[]{0x1D87215463A612B2UL,0xF24F0AE586E8F279UL})||budget.MaximumBytes!=2L*1024*1024*1024)throw new Exception("Batch actual actor/model/budget identity changed; no alternate read.");
          int[] slotToRole=seq.Actors.Select(a=>Array.IndexOf(batchRoles,a.Request.Action.Keys.Primary)).ToArray();if(slotToRole.Any(i=>i<0)||slotToRole.Distinct().Count()!=2||seq.KnownStart!=batchPlan[0].Start||seq.KnownEnd!=batchPlan[^1].End)throw new Exception("Batch stored role or clock identity changed.");
          if(seq.Actors.Any(a=>a.RetainedAlternateClipCount!=0)||seq.VerifiedAlternateCoverage.Count!=0)throw new Exception("Batch alternate opened eagerly.");
          double common=0;double[] actorSeconds=new double[2];int visited=0,qualifiedSpans=0,qualifiedSlots=0,refusedSlots=0,metadataOmittedSlots=0;
          var verifiedActions=new HashSet<int>();var refusedActions=new HashSet<int>();var perIntervalTimes=new List<double>();long sampledPeak=budget.UsedBytes,batchStart=sampledPeak;
          foreach(var interval in batchPlan)
          {
            runToken.ThrowIfCancellationRequested();if(batchWatch.Elapsed.TotalSeconds>=165)break;
            var spanWatch=System.Diagnostics.Stopwatch.StartNew();bool[] passed=interval.Expected.Select(a=>a is not null).ToArray();string?[] reasons=new string?[2];double midpoint=(interval.Start+interval.End)*.5;
            foreach(double time in new[]{interval.Start,midpoint,Math.BitDecrement(interval.End)})
            {
              using var frame=await seq.SampleStoredClockAsync(time-seq.KnownStart,runToken);
              if(frame.TimelineSeconds!=time||frame.Slots.Count!=2||seq.Actors.Any(a=>a.RetainedAlternateClipCount>1))throw new Exception("Batch frame clock or alternate slot bound violated.");
              for(int i=0;i<2;i++)
              {
                int role=slotToRole[i];var slot=frame.Slots[i];int? wanted=interval.Expected[role];
                if(wanted is null){if(slot is not null)throw new Exception("Batch invented pose outside exact manifest.");continue;}
                if(slot is null){passed[role]=false;reasons[role]=frame.UnavailableReasons[i]??"Unqualified source pose";continue;}
                var expected=batchRows[wanted.Value].ExactRow!;var actor=seq.Actors[i];
                if(slot.ActionIndex!=wanted||slot.Clip!=expected.Clip||!ReferenceEquals(actor.Model,initialModels[i])||!float.IsFinite(slot.SourceSeconds))throw new Exception("Batch source or displayed model substituted.");
                var directClip=slot.Clip==actor.Request.Clip?actor.Clip:actor.FindAdmittedAlternate(slot.ActionIndex,slot.Clip)??throw new Exception("Batch admitted exact clip missing.");
                if(directClip.Descriptor.Identity!=slot.Clip||directClip.Binding.SkeletonIdentity!=actor.Request.SourceRig)throw new Exception("Batch alternate source rig changed.");
                using var direct=directClip.CreateFrame(slot.SourceSeconds,true,runToken);
                foreach(var (key,p) in slot.Pose.Primitives){var q=direct.Primitives[key];if(p.Positions.Count!=q.Positions.Count||p.Positions.Zip(q.Positions).Any(v=>v.First!=v.Second||!float.IsFinite(v.First.X)||!float.IsFinite(v.First.Y)||!float.IsFinite(v.First.Z)))throw new Exception("Batch independent source vertices differ.");}
                sampledPeak=Math.Max(sampledPeak,budget.UsedBytes);
              }
            }
            await window.SeekAsync(midpoint-seq.KnownStart);runToken.ThrowIfCancellationRequested();
            if(window.PublicationPending||window.PublishedTimelineSeconds!=midpoint||window.PublishedActorClips.Count!=2)throw new Exception("Batch shared midpoint receipt missing.");
            for(int i=0;i<2;i++)
            {
              int role=slotToRole[i];int? wanted=interval.Expected[role];var receipt=window.PublishedActorClips[i];
              if(wanted is null){if(receipt is not null||!window.TileIsBlank(i))throw new Exception("Batch unqualified tile published.");metadataOmittedSlots++;continue;}
              if(receipt is null){if(!window.TileIsBlank(i))throw new Exception("Batch missing clip left old tile visible.");passed[role]=false;reasons[role]=window.PublishedUnavailableReasons[i]??"Unqualified midpoint receipt";}
              else if(receipt!=batchRows[wanted.Value].ExactRow!.Clip||window.PublishedActorActions[i]!=wanted||window.TileIsBlank(i))throw new Exception("Batch shared receipt substituted clip/action.");
              if(passed[role]){actorSeconds[role]+=interval.End-interval.Start;verifiedActions.Add(wanted.Value);qualifiedSlots++;}
              else {refusedActions.Add(wanted.Value);refusedSlots++;}
            }
            if(passed.All(x=>x)){common+=interval.End-interval.Start;qualifiedSpans++;}
            visited++;perIntervalTimes.Add(spanWatch.Elapsed.TotalSeconds);
            Console.WriteLine($"BATCH SPAN {interval.Start:R}..{interval.End:R} actions={string.Join("/",interval.Expected.Select(a=>a?.ToString()??"none"))} roles={string.Join("/",passed.Select((p,i)=>p?"verified":reasons[i]??"unbound/ambiguous"))} seconds={spanWatch.Elapsed.TotalSeconds:0.000} retained={budget.UsedBytes:N0}");
          }
          // Reverse to the already reviewed first alternate pair, then delay one upload and cancel back to exact primary clips.
          bool reversePassed=false;
          if(batchWatch.Elapsed.TotalSeconds<165)
          {
            await window.SeekAsync(nextBoundary-seq.KnownStart);runToken.ThrowIfCancellationRequested();
            if(!window.PublishedActorClips.Select(c=>c?.Ordinal).Order().SequenceEqual(new long?[]{274049,274051})||seq.Actors.Any(a=>a.RetainedAlternateClipCount!=1))throw new Exception("Batch reverse reload did not re-admit exact first pair.");
            holdAlternate=true;var late=window.SeekAsync(nextBoundary-seq.KnownStart);
            try
            {
              await enteredAlternate.Task.WaitAsync(TimeSpan.FromSeconds(5),runToken);if(!window.PublicationPending||window.PublishedActorClips.Any(c=>c is not null))throw new Exception("Batch delayed alternate exposed partial receipt.");
              holdAlternate=false;var back=window.SeekAsync(Math.BitDecrement(nextBoundary)-seq.KnownStart);releaseAlternate.TrySetResult();await Task.WhenAll(late,back);
            }
            finally{releaseAlternate.TrySetResult();}
            if(window.PublicationPending||!window.PublishedActorClips.Select(c=>c?.Ordinal).Order().SequenceEqual(new long?[]{274065,274067})||!window.PublishedActorActions.Order().SequenceEqual(new int?[]{12,44}))throw new Exception("Batch delayed alternate published stale clip/action after reverse seek.");
            reversePassed=true;
          }
          runToken.ThrowIfCancellationRequested();
          Console.WriteLine($"BATCH RESULT spans visited {visited}/{batchPlan.Count}, both qualified {qualifiedSpans}; common={common:R}s, role1={actorSeconds[0]:R}s, role2={actorSeconds[1]:R}s, successful actor-seconds={actorSeconds.Sum():R}; qualified slots={qualifiedSlots}, refused slots={refusedSlots}, unbound/ambiguous slots={metadataOmittedSlots}, unvisited spans={batchPlan.Count-visited}; verified actions={verifiedActions.Except(refusedActions).Count()}/{batchRows.Count}, refused actions={string.Join(",",refusedActions.Order())}; reverse+late cancellation={reversePassed}; elapsed={batchWatch.Elapsed.TotalSeconds:0.000}s, mean interval={perIntervalTimes.DefaultIfEmpty().Average():0.000}s, max interval={perIntervalTimes.DefaultIfEmpty().Max():0.000}s; start ledger={batchStart:N0}, sampled peak={sampledPeak:N0}, workspace high-water={budget.PeakBytes:N0}/{budget.MaximumBytes:N0}; explicit source-request upper={batchExplicitUpper:N0}, rig extent sum={batchModelExtentSum:N0}. No scene placement, prop binding or runtime blend claim.");
          if(common<nextEnd-nextBoundary||!reversePassed||budget.PeakBytes>budget.MaximumBytes||batchWatch.Elapsed.TotalSeconds>180)throw new Exception("Bounded batch did not preserve previously qualified minimum coverage/reverse/ledger/time.");
        }
        if(args.Contains("--lazy-alternate")){await window.SeekAsync(nextBoundary-seq.KnownStart);if(window.PublicationPending||window.PublishedActorClips.Select(i=>i?.Ordinal).Order().SequenceEqual(new long?[]{274049,274051})==false)throw new Exception("Shared window did not publish alternate clip identities.");await window.SeekAsync(Math.BitDecrement(nextBoundary)-seq.KnownStart);if(window.PublicationPending||window.PublishedActorClips.Select(i=>i?.Ordinal).Order().SequenceEqual(new long?[]{274065,274067})==false)throw new Exception("Shared window retained stale alternate across backward seek.");holdAlternate=true;var pendingAlternate=window.SeekAsync(nextBoundary-seq.KnownStart);
          try
          {
            await enteredAlternate.Task.WaitAsync(TimeSpan.FromSeconds(5));if(!window.PublicationPending||window.PublishedActorClips.Any(c=>c is not null))throw new Exception("Partial alternate frame published before all actors.");
            holdAlternate=false;var backward=window.SeekAsync(Math.BitDecrement(nextBoundary)-seq.KnownStart);releaseAlternate.TrySetResult();await Task.WhenAll(pendingAlternate,backward);
          }
          finally{releaseAlternate.TrySetResult();}
          if(window.PublicationPending||!window.PublishedActorClips.Select(i=>i?.Ordinal).Order().SequenceEqual(new long?[]{274065,274067})||!window.PublishedActorActions.Order().SequenceEqual(new int?[]{12,44}))throw new Exception("Late alternate upload overwrote backward primary frame.");
          Console.WriteLine("PASS shared hidden preview adjacent clip boundary, delayed alternate cancellation and backward exact published clip/action identities.");}
        qualifiedAlternate=true;Console.WriteLine($"PASS data-derived alternate actual preview {seq.Name}, {seq.Start:R}..{seq.End:R}: {string.Join(" + ",seq.Actors.Select(a=>$"{a.Label} clip={a.Request.Clip.Ordinal} rig={a.Request.SourceRig.Ordinal}"))}, independently matched source vertices and backward clock.");
      };
      try{cutsceneList.SelectedItem=null;cutsceneList.SelectedItem=cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().Single(r=>ReferenceEquals(r.Entry,alternate.Entry));var button=(Button)library.FindName("PreviewCutscene");if(!button.IsEnabled)throw new Exception("Ranked alternate button unavailable.");button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);if(!qualifiedAlternate)throw new Exception("Ranked alternate actual admission refused: "+library.ActivityStatus);}
      finally{view.ScriptRoles.SequenceProvider=null;}
      if(args.Contains("--batch-lazy-alternate")||args.Contains("--refusal-diagnostics")||args.Contains("--coverage-check")){await view.ClearAsync();if(budget.UsedBytes!=0)throw new Exception("Batch workspace ledger did not clear.");await view.DisposeAsync();Console.WriteLine("PASS batch all clip, model, timeline and workspace leases released to zero.");exit=0;return;}
    }
    actorFilter.IsChecked=false;await WaitCutsceneSearch();if(cutsceneList.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().Any(r=>r.Opportunity is not null))throw new Exception("Ordinary search no longer alphabetical.");
    Console.WriteLine("PASS optional task-first ranked filter, exact result identity, name search, ordinary return and no reread.");
    var selectedCut=cutEntries.Where(e=>e.Complete&&e.StoredName is {Length:>0}).SelectMany(e=>e.ExactIndexedAnimations.Select(a=>(Entry:e,Action:a)))
      .Where(x=>!string.IsNullOrWhiteSpace(x.Action.StoredActionName)&&x.Action.ClipFrame.Qualified&&x.Action.Clip is not null&&AuthoredCinematicClipRequest.CanAttempt(cutRegistry.ForAction(x.Action),cutCompatibility.ForAction(x.Action,cutRegistry)))
      .Select(x=>(x.Entry,x.Action,Pair:cutCompatibility.ForAction(x.Action,cutRegistry)!))
      .Select(x=>(x.Entry,x.Action,Model:library.ModelChoices.SingleOrDefault(m=>!m.IsRigid&&m.Catalog==x.Pair.Pair.Catalog&&m.Container==x.Pair.Pair.Container&&m.RigId==x.Pair.Pair.RigId)))
      .OrderByDescending(x=>x.Action.Script.Ordinal==232195&&x.Action.ActionStart is 263182 or 280535 or 95699)
      .FirstOrDefault(x=>x.Model is not null&&x.Model.Clips.Any(c=>c.Action.Clip==x.Action.Clip&&c.Name==x.Action.StoredActionName&&!ReferenceEquals(c.Action,x.Action)));
    if(selectedCut.Model is null)throw new Exception("No exact cutscene occurrence with a different model-first representative survived optional cap; do not infer a route.");
    var listChoice=await FindCutscene(selectedCut.Entry);cutsceneList.SelectedItem=listChoice;
    if(!listChoice.DisplayLabel.Contains("complete")||!((TextBlock)library.FindName("AnimationCount")).Text.Contains($"{selectedCut.Entry.QualifiedActions}/{selectedCut.Entry.DeclaredActions}"))throw new Exception("Exact cutscene coverage not visible.");
    animSearch.Text=selectedCut.Action.StoredActionName!;var occurrence=animationBox.Items.Cast<CinematicAnimationLibraryView.CutsceneActionChoice>().Single(x=>ReferenceEquals(x.Action,selectedCut.Action));animationBox.SelectedItem=occurrence;
    var candidateChoice=cutsceneModels.Items.Cast<CinematicAnimationLibraryView.CutsceneModelChoice>().Single(x=>ReferenceEquals(x.Model,selectedCut.Model));
    int cutCalls=0;bool selectedSkinnedSegment=false;
    view.ScriptRoles.AuthoredClipProvider=async(request,isExport,token)=>{
      token.ThrowIfCancellationRequested();if(!ReferenceEquals(request.Action,selectedCut.Action)||request.Catalog!=selectedCut.Model.Catalog||request.SourceRig.Ordinal!=selectedCut.Model.Container.Ordinal||request.Clip!=selectedCut.Action.Clip)throw new Exception("Cutscene preview substituted deduplicated model-first representative.");if(request.PreviewStoredSegment==isExport)throw new Exception("Only explicit cutscene preview requests segment mode.");
      var spec=await request.RevalidateAsync(snapshot,budget,token);
      if(isExport&&spec is not null)throw new Exception("Direct Export received a segment spec.");
      if(!isExport&&spec is not null)
      {
          using var inline=await NativeInlineAnimationClipSession.OpenAsync(snapshot,request.Clip,request.Action.RawClip.Id,budget,token:token);
          var segment=spec.Bind(inline.Samples.Timing);selectedSkinnedSegment=segment is not null;
          if(request.Action.Script.Ordinal==232195&&request.Action.ActionStart is 263182 or 280535 or 95699&&segment is null)
             throw new Exception("Previously verified exact skinned segment refused at actual request handoff.");
          if(segment is not null){
            if(!ReferenceEquals(request.Cutscene,selectedCut.Entry))throw new Exception("Exact cutscene timeline request identity lost.");
            using var timeline=await CinematicTimelinePreview.OpenAsync(snapshot,request.Cutscene!,request.Action,budget,token);
            var frame=timeline.Sample(segment,segment.Duration*.5);
            if(frame.SourceSeconds!=segment.SourceSeconds(segment.Duration*.5)||frame.TimelineSeconds!=segment.TimelineStart+segment.Duration*.5)throw new Exception("Shared timeline clock diverged from actor sample.");
            Console.WriteLine($"PASS exact shared actor occurrence {frame.ActorOccurrence}, t={frame.TimelineSeconds:R}, source={frame.SourceSeconds:R}, shot={frame.Shot}.");
          }
          if(segment is not null)Console.WriteLine($"Actual selected skinned occurrence {request.Action.Script.Ordinal}:{request.Action.ActionStart} cutscene {segment.TimelineStart:R}..{segment.TimelineEnd:R}s, source {segment.SourceSeconds(0):R}..{segment.SourceSeconds(segment.Duration):R}s.");
      }
      cutCalls++;
    };
    cutsceneModels.SelectedItem=candidateChoice;
    if(!preview.IsEnabled||!export.IsEnabled)throw new Exception("Exact cutscene/model candidate disabled.");
    preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    if(cutCalls!=2)throw new Exception("Cutscene exact original occurrence provider handoff failed: "+library.ActivityStatus);
    Console.WriteLine($"PASS actual cutscene {selectedCut.Entry.DisplayName} {selectedCut.Entry.QualifiedActions}/{selectedCut.Entry.DeclaredActions}, {occurrence.DisplayName}, exact model {candidateChoice.DisplayLabel}; preview/export preserved original action, not model-first dedup representative.");
    var funFair=cutEntries.Single(e=>e.Script.Ordinal==232613&&e.StoredName=="LookForFunFair"&&e.ListStart==16919&&e.ListEnd==60241&&e.Complete);
    // The exact scene-linked route was independently qualified by SceneLinkedScriptUiChecks.
    // Here only the retained list identity is used: no new scene source reads.
    var linkedLocator=new CinematicCutsceneLocator(funFair.Revision,funFair.Script,funFair.ScriptSha256,funFair.TrailerStart,funFair.TrailerSha256,funFair.ListStart,funFair.ListEnd,funFair.ListSha256,funFair.DeclaredActions,funFair.QualifiedActions,funFair.Complete)
    {SceneContext=new(new(funFair.Revision.IndexContentId,61016),funFair.Revision,"Fun Fair Outside")};
    var linkedContextLine=(TextBlock)library.FindName("LinkedSceneContext");
    if(view.PrepareExactCutscene(linkedLocator,CancellationToken.None) is {} linkedRefusal)throw new Exception("Exact linked destination unavailable: "+linkedRefusal);
    if(linkedContextLine.Visibility!=Visibility.Visible||linkedContextLine.Text!="Linked scene: Fun Fair Outside. Actor placement unverified."||cutsceneList.SelectedItem is not CinematicAnimationLibraryView.CutsceneChoice linkedChoice||!ReferenceEquals(linkedChoice.Entry,funFair))throw new Exception("Exact linked scene context was not published with its selected cutscene.");
    animSearch.Text="Kara";if(linkedContextLine.Visibility!=Visibility.Visible)throw new Exception("Filtering same cutscene cleared linked context.");animSearch.Text="";
    if(view.PrepareExactCutscene(linkedLocator with{ListSha256=new string('0',64)},CancellationToken.None) is null||linkedContextLine.Visibility!=Visibility.Collapsed)throw new Exception("New incorrect digest retained older linked context.");
    if(view.PrepareExactCutscene(linkedLocator,CancellationToken.None) is not null||linkedContextLine.Visibility!=Visibility.Visible)throw new Exception("Exact linked context retry failed.");
    cutsceneList.SelectedItem=null;if(linkedContextLine.Visibility!=Visibility.Collapsed||linkedContextLine.Text!="")throw new Exception("Deselected exact cutscene retained stale context.");
    if(view.PrepareExactCutscene(linkedLocator with{ListSha256=new string('0',64)},CancellationToken.None) is null||linkedContextLine.Visibility!=Visibility.Collapsed)throw new Exception("Incorrect list digest accepted stale linked context.");
    Console.WriteLine("PASS WPF exact scene-linked destination, friendly context, same-cutscene filtering and stale list/selection guards");
    var fairBytes=await new ArchiveResourceResolver(snapshot).ReadAsync(funFair.Script,0,checked((int)snapshot.Records[(int)funFair.Script.Ordinal].StoredSize));
    var fairDoc=new Deviant.Formats.Narrative.MovieTimelineReader().DecodePrefix(4288,fairBytes,funFair.ListStart,funFair.ListEnd);
    var cutTime=fairDoc.Actions[17].PhysicalTiming.EndSeconds!.Value;
    if(Math.Abs(cutTime-3.5666665)>1e-5||fairDoc.Actions[17].Shot!.Shots.Single().Primary.Curves.SelectMany(c=>c.Keys).Max(k=>k.PositionTime)<4.13f)throw new Exception("Actual first cut or outgoing curve roll changed.");
    var testedSides=new HashSet<string>();
    foreach(var candidate in funFair.ExactIndexedAnimations.Where(a=>AuthoredCinematicClipRequest.CanAttempt(cutRegistry.ForAction(a),cutCompatibility.ForAction(a,cutRegistry))))
    {
      var act=fairDoc.Actions.Single(a=>a.StartOffset==candidate.ActionStart);var physical=act.PhysicalTiming;
      if(physical.StartSeconds is not double begin||physical.EndSeconds is not double end||end<=begin)continue;
      const double epsilon=.001;
      var times=new[]{(Time:cutTime-epsilon,Expected:"MARCHE2"),(Time:cutTime+epsilon,Expected:"2 SHOT")}.Where(t=>t.Time>=begin&&t.Time<=end&&!testedSides.Contains(t.Expected)).ToArray();
      if(times.Length==0)continue;
      if(times.Any(t=>t.Expected=="MARCHE2"))times=times.Append((2.0666675567627,"MARCHE2")).ToArray();
      var request=AuthoredCinematicClipRequest.Create(snapshot,cutIndex,cutRegistry,cutCompatibility,candidate,true,funFair);
      var spec=await request.RevalidateAsync(snapshot,budget);if(spec is null)continue;
      using var inline=await NativeInlineAnimationClipSession.OpenAsync(snapshot,request.Clip,request.Action.RawClip.Id,budget);
      var segment=spec.Bind(inline.Samples.Timing);if(segment is null)continue;
      using var context=await CinematicTimelinePreview.OpenAsync(snapshot,funFair,candidate,budget);
      cutsceneList.SelectedItem=await FindCutscene(funFair);animSearch.Text=candidate.StoredActionName!;
      animationBox.SelectedItem=animationBox.Items.Cast<CinematicAnimationLibraryView.CutsceneActionChoice>().Single(x=>ReferenceEquals(x.Action,candidate));
      var pair=cutCompatibility.ForAction(candidate,cutRegistry)!.Pair;
      var fairModel=library.ModelChoices.SingleOrDefault(m=>!m.IsRigid&&m.Catalog==pair.Catalog&&m.Container==pair.Container&&m.RigId==pair.RigId);
      if(fairModel is null)throw new Exception("FunFair exact qualified model not selectable.");
      cutsceneModels.SelectedItem=cutsceneModels.Items.Cast<CinematicAnimationLibraryView.CutsceneModelChoice>().Single(c=>ReferenceEquals(c.Model,fairModel));
      bool verifiedHandoff=false;
      view.ScriptRoles.AuthoredClipProvider=async(actual,exporting,ct)=>{
        if(exporting||!ReferenceEquals(actual.Cutscene,funFair)||!ReferenceEquals(actual.Action,candidate))throw new Exception("FunFair UI selected another occurrence.");
        var actualSpec=await actual.RevalidateAsync(snapshot,budget,ct);if(actualSpec?.Bind(inline.Samples.Timing) is not {} actualSegment)throw new Exception("FunFair selected segment not qualified.");
        await using var playback=new AnimationPlaybackView();var uiClock=(TextBlock)playback.FindName("TimeText");var uiTimeline=(TextBlock)playback.FindName("TimelineText");
        var storedContext=await CinematicTimelinePreview.OpenAsync(snapshot,funFair,actual.Action,budget,ct);
        bool holdSeek=false;var inFlight=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var letFinish=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        float sampled=-1;await playback.SetClipAsync(actualSegment.Duration,async(t,_,token)=>{if(holdSeek&&t>3){inFlight.TrySetResult();await letFinish.Task;}token.ThrowIfCancellationRequested();sampled=actualSegment.SourceSeconds(t);},storedSegment:actualSegment,storedTimeline:storedContext);
        var panel=(Expander)playback.FindName("CameraValuesPanel");var cameraText=(TextBlock)playback.FindName("CameraValuesText");
        if(panel.IsExpanded||panel.Visibility!=Visibility.Visible)throw new Exception("Stored camera details not optional by default.");panel.IsExpanded=true;
        var slider=(Slider)playback.FindName("PositionSlider");
        foreach(var t in times){slider.Value=t.Time-begin;await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);if(!uiTimeline.Text.Contains(t.Expected)||!uiClock.Text.Contains("source")||sampled!=actualSegment.SourceSeconds(t.Time-begin)||!cameraText.Text.Contains("Position XYZ (raw units)")||!cameraText.Text.Contains("Rotation XYZ (degrees)")||!cameraText.Text.Contains("FOV (degrees)")||!cameraText.Text.Contains("viewport unchanged"))throw new Exception("FunFair UI shot, pose request and time publication diverged.");}
        if(times.Length==2&&times.All(t=>t.Expected=="MARCHE2"))
        {
          holdSeek=true;slider.Value=times[0].Time-begin;await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
          if(!cameraText.Text.Contains("not yet published")||!uiClock.Text.Contains("Updating"))throw new Exception("Pending camera snapshot showed stale data.");
          slider.Value=times[1].Time-begin;letFinish.TrySetResult();
          for(int i=0;i<100&&cameraText.Text.Contains("not yet published");i++)await Task.Delay(10);
          if(sampled!=actualSegment.SourceSeconds(times[1].Time-begin)||!cameraText.Text.Contains("Stored camera time: 2.067")||!uiTimeline.Text.Contains("MARCHE2"))throw new Exception("Stale camera or actor published after backward seek.");
          Console.WriteLine("PASS delayed actual stored camera/actor seek cancelled; backward published together.");
        }
        verifiedHandoff=true;
      };
      if(!preview.IsEnabled)throw new Exception("FunFair exact occurrence preview unavailable in real controls.");
      preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);if(!verifiedHandoff)throw new Exception("FunFair preview handoff not verified: "+library.ActivityStatus);
      foreach(var t in times){var f=context.Sample(segment,t.Time-begin);
        var cam=f.Camera??throw new Exception("Qualified actual stored camera sample unavailable.");
        var shotStart=t.Expected=="MARCHE2"?0:cutTime;
        if(Math.Abs(cam.LocalSeconds-(t.Time-shotStart))>1e-9||cam.RelativeTarget||cam.Values.Any(v=>v.Value is null))throw new Exception("Stored camera clock/channel qualification mismatch.");
        if(t.Time==2.0666675567627){double[] expected=[1.01464056968689,1.17136859893799,-259.48713684082,1.36209577322006,-129.558006286621,.736375898122788,37.9999771118164];if(cam.Values.Select(v=>v.Value!.Value).Zip(expected).Any(v=>Math.Abs(v.First-v.Second)>1e-5))throw new Exception("Independent MARCHE2 camera sample differed.");Console.WriteLine("PASS independent MARCHE2 midpoint camera XYZ, rotation degrees and FOV degrees within 1e-5.");}if(f.Shot!=t.Expected||f.ActorOccurrence!=act.Index||f.SourceSeconds!=segment.SourceSeconds(t.Time-begin))throw new Exception($"Exact cut boundary mismatched {f.Shot} expected {t.Expected}.");testedSides.Add(t.Expected);Console.WriteLine($"PASS FunFair actual overlapping action {act.Index}, movie {f.TimelineSeconds:R}, source {f.SourceSeconds:R}, stored shot {f.Shot}");}
      if(testedSides.Count==2)break;
    }
    if(testedSides.Count!=2)throw new Exception("No verified isolated actor occurrence on one or both sides of actual first FunFair cut: "+string.Join(",",testedSides));
    long beforeSequence=0;
    {
      var sequenceButton=(Button)library.FindName("PreviewCutscene");bool openedSequence=false;
      view.ScriptRoles.SequenceProvider=async(seqRequest,seqToken)=>{
      if(!ReferenceEquals(seqRequest.Entry,funFair))throw new Exception("Cutscene button substituted stored list.");
      openedSequence=true;
      await using var refs=new CatalogReferenceProvider(snapshot,budget);
      await using var texCatalog=new TextureCatalogSession(snapshot,new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp),referenceProvider:refs);
      using var pause=texCatalog.PauseBackgroundDiscovery();await using var texture=new NativeTextureSession(texCatalog);
      var loader=new NativeModelSession(texture,budget);
      var available=budget.MaximumBytes-budget.UsedBytes;
      using(var pressure=budget.Reserve(Math.Max(0,available-8*1024*1024),"sequence budget refusal fixture"))
      {
        long occupied=budget.UsedBytes;
        try{using var refused=await CinematicSequenceSession.OpenAsync(snapshot,seqRequest,refs,loader,budget,seqToken);throw new Exception("Sequence exceeded the authorized memory budget.");}
        catch(Deviant.Core.ArchiveException e) when(e.Code=="AssetMemoryLimit"){}
        if(budget.CategoryUsage.ContainsKey("sequence exact list proof")||budget.CategoryUsage.ContainsKey("two-actor cutscene session metadata"))throw new Exception("Budget-refused sequence retained its own memory.");
        Console.WriteLine($"PASS bounded sequence budget refused before list proof; other provider ledger {occupied:N0} -> {budget.UsedBytes:N0}.");
      }
      using(var pairOnly=await CinematicSequenceSession.OpenAsync(snapshot,seqRequest,refs,loader,budget,seqToken,maximumActors:2))
      {
        using var frame=pairOnly.Sample(pairOnly.Duration*.5);if(pairOnly.Actors.Count!=2||frame.Poses.Count!=2||!frame.HasQualifiedActors||pairOnly.RoleCoverage.Any(c=>c.ThirdAction is not null))throw new Exception("Bounded two-role fallback changed.");
        Console.WriteLine("PASS exact two-role fallback with optional third disabled.");
      }
      using var sequence=await CinematicSequenceSession.OpenAsync(snapshot,seqRequest,refs,loader,budget,seqToken);
      if(sequence.Actors.Count!=3||sequence.Actors.Select(a=>a.Request.Action.Keys.Primary).Distinct().Count()!=3||sequence.Actors.Select(a=>a.Request.Role.ObjectGuid).Distinct().Count()!=3||sequence.Duration<=0)throw new Exception("Distinct exact actor sequence refused.");
      foreach(double elapsed in new[]{0d,sequence.Duration*.6,sequence.Duration*.2,sequence.Duration})
      {
        using var frame=sequence.Sample(elapsed);if(frame.Poses.Count!=3||frame.SourceSeconds.Count!=3||frame.TimelineSeconds<sequence.Start||frame.TimelineSeconds>=sequence.End||frame.Timeline is {} timelineFrame&&timelineFrame.TimelineSeconds!=frame.TimelineSeconds)throw new Exception("Shared actor/shot clock mismatch.");
        for(int a=0;a<sequence.Actors.Count;a++){
          var actor=sequence.Actors[a];var mapped=actor.Segment.SourceSeconds(frame.TimelineSeconds-actor.Segment.TimelineStart);
          if(mapped!=frame.SourceSeconds[a])throw new Exception("Distinct source clock mismatch.");
          using var direct=actor.Clip.CreateFrame(mapped,true);foreach(var (key,primitive) in frame.Poses[a].Primitives){var q=direct.Primitives[key];if(primitive.Positions.Count!=q.Positions.Count||primitive.Positions.Zip(q.Positions).Any(v=>v.First!=v.Second||!float.IsFinite(v.First.X)||!float.IsFinite(v.First.Y)||!float.IsFinite(v.First.Z)))throw new Exception("Shared frame and independent source skin mismatch.");}
        }
      }
      try{using var cancelled=sequence.Sample(0,new CancellationToken(true));throw new Exception("Sequence cancellation ignored.");}catch(OperationCanceledException){}
      if(!sequence.HasStoredClock||sequence.KnownStart!=0||sequence.KnownEnd<=sequence.End||sequence.UnspecifiedEnds!=1)throw new Exception("Actual complete stored timeline finite extent/unspecified end lost.");
      double actorOffset=sequence.Start-sequence.KnownStart,actorEnd=sequence.End-sequence.KnownStart;
      if(sequence.Coverage.Count==0||sequence.Coverage.Zip(sequence.Coverage.Skip(1)).Any(v=>v.First.End>v.Second.Start))throw new Exception("Verified interval list overlaps or is empty.");
      bool Covered(double t)=>sequence.Coverage.Any(c=>c.Start<=t&&t<c.End);
      double gapTime=new[]{3.56766650390625,1d,7d,10d}.Where(t=>!Covered(t)&&t<sequence.Start).Select(t=>t-sequence.KnownStart).FirstOrDefault(double.NaN);
      if(!double.IsFinite(gapTime))throw new Exception("Actual prior unresolved gap not found.");
      string gapShot;using(var proof=sequence.SampleStoredClock(gapTime))gapShot=proof.Stored?.Shot??throw new Exception("Earlier stored shot unavailable.");
      int karaIndex=Enumerable.Range(0,2).Single(i=>sequence.Actors[i].Request.Action.Keys.Primary==0xE24E912719812319UL),aliceIndex=Enumerable.Range(0,2).Single(i=>i!=karaIndex),lutherIndex=2;
      if(sequence.Actors[lutherIndex].Request.Action.Keys.Primary!=0x8005BFC839F67632UL||sequence.Actors[lutherIndex].Request.Clip.Ordinal!=232621)throw new Exception("Additional exact Luther role substituted.");
      int? KaraAction(CinematicSequenceSession.RoleCoverageInterval interval)=>karaIndex==0?interval.FirstAction:interval.SecondAction;
      int? AliceAction(CinematicSequenceSession.RoleCoverageInterval interval)=>aliceIndex==0?interval.FirstAction:interval.SecondAction;
      var karaSpans=sequence.RoleCoverage.Where(s=>KaraAction(s) is not null).ToArray();
      if(karaSpans.Length!=4||karaSpans.Select(KaraAction).Distinct().Count()!=4||karaSpans[0].Start!=0||karaSpans.Zip(karaSpans.Skip(1)).Any(v=>v.First.End!=v.Second.Start)||karaSpans[^1].End!=sequence.End)throw new Exception("Four exact Kara authored occurrences did not qualify contiguously.");
      foreach(var coverage in karaSpans)
      {
        var action=fairDoc.Actions.Single(a=>a.Index==KaraAction(coverage));var actor=sequence.Actors[karaIndex];
        if(action.StoredAliasKeys?.Primary!=actor.Request.Action.Keys.Primary||action.AnimationReference!=actor.Request.Action.RawClip)throw new Exception("Kara source identity changed across repeated occurrence.");
        var segment=AuthoredCinematicSegmentSpec.FromAction(action)?.Bind(actor.Clip.Binding.Timing)??throw new Exception("Exact Kara occurrence trim refused.");
        foreach(double time in new[]{coverage.Start,(coverage.Start+coverage.End)*.5,Math.BitDecrement(coverage.End)})
        {
          using var frame=sequence.SampleStoredClock(time-sequence.KnownStart);var slot=frame.Slots[karaIndex]??throw new Exception("Kara slot absent.");
          if(slot.ActionIndex!=action.Index||slot.SourceSeconds!=segment.SourceSeconds(frame.TimelineSeconds-segment.TimelineStart))throw new Exception("Kara repeated occurrence clock changed.");
          using var direct=actor.Clip.CreateFrame(slot.SourceSeconds,true);foreach(var (key,p) in slot.Pose.Primitives){var q=direct.Primitives[key];if(p.Positions.Count!=q.Positions.Count||p.Positions.Zip(q.Positions).Any(v=>v.First!=v.Second||!float.IsFinite(v.First.X)||!float.IsFinite(v.First.Y)||!float.IsFinite(v.First.Z)))throw new Exception("Kara occurrence independent source vertex mismatch.");}
          if(coverage.Start<sequence.Start&&(frame.Slots[lutherIndex] is not null||!frame.UnavailableReasons[lutherIndex]!.Contains("overlap",StringComparison.OrdinalIgnoreCase)))throw new Exception($"Earlier Luther strict gap changed: pose={frame.Slots[lutherIndex] is not null}, reason={frame.UnavailableReasons[lutherIndex]}.");
          if(coverage.Start<sequence.Start&&(frame.Slots[aliceIndex] is not null||!frame.UnavailableReasons[aliceIndex]!.Contains("overlap",StringComparison.OrdinalIgnoreCase)||AliceAction(coverage) is not null))throw new Exception("Ambiguous Alice appeared during earlier Kara walk.");
        }
        Console.WriteLine($"PASS exact Kara occurrence {action.Index} {coverage.Start:R}..{coverage.End:R}; independently sampled finite source vertices, Alice {(coverage.Start<sequence.Start?"blank":"qualified")}.");
      }
      foreach(var coverage in sequence.Coverage)
      {
        using var frame=sequence.SampleStoredClock((coverage.Start+coverage.End)*.5-sequence.KnownStart);
        if(!frame.HasQualifiedActors||frame.Timeline?.ActorOccurrence!=coverage.FirstAction)throw new Exception("Verified sweep span did not publish exact occurrence.");
        for(int a=0;a<2;a++)
        {
          var actor=sequence.Actors[a];var action=fairDoc.Actions.Single(v=>v.Index==(a==0?coverage.FirstAction:coverage.SecondAction));
          if(action.StoredAliasKeys?.Primary!=actor.Request.Action.Keys.Primary||action.AnimationReference!=actor.Request.Action.RawClip)throw new Exception("Expanded interval changed exact role/clip identity.");
          var segment=AuthoredCinematicSegmentSpec.FromAction(action)?.Bind(actor.Clip.Binding.Timing)??throw new Exception("Expanded occurrence physical trim unavailable.");
          float expected=segment.SourceSeconds(frame.TimelineSeconds-segment.TimelineStart);
          if(frame.SourceSeconds[a]!=expected)throw new Exception("Expanded occurrence retained prior source time.");
          using var direct=actor.Clip.CreateFrame(expected,true);foreach(var (key,p) in frame.Poses[a].Primitives)if(p.Positions.Zip(direct.Primitives[key].Positions).Any(v=>v.First!=v.Second||!float.IsFinite(v.First.X)||!float.IsFinite(v.First.Y)||!float.IsFinite(v.First.Z)))throw new Exception("Expanded exact source vertex mismatch.");
        }
        using(var start=sequence.SampleStoredClock(coverage.Start-sequence.KnownStart))if(!start.HasQualifiedActors||start.Timeline?.ActorOccurrence!=coverage.FirstAction)throw new Exception("Exact sweep start did not select current occurrence.");
        var adjacent=sequence.Coverage.SingleOrDefault(c=>c.Start==coverage.End);
        using(var end=sequence.SampleStoredClock(coverage.End-sequence.KnownStart))if(adjacent is null?end.HasQualifiedActors:!end.HasQualifiedActors||end.Timeline?.ActorOccurrence!=adjacent.FirstAction)throw new Exception("Half-open adjacent action boundary retained old occurrence.");
        Console.WriteLine($"Qualified exact swept pair {coverage.FirstAction}/{coverage.SecondAction}: {coverage.Start:R}..{coverage.End:R}.");
      }
      Console.WriteLine($"PASS actual scalable role sweep {sequence.Coverage.Count} verified interval(s); independent source clocks, finite vertices and adjacent boundaries.");
      var activity=CinematicIntervalSweep.Plan(fairDoc.Actions.Where(a=>a.AnimationReference is not null).Select(a=>new CinematicIntervalSweep.Action(a.Index,a.StoredAliasKeys?.Primary??0,a.PhysicalTiming.StartSeconds,a.PhysicalTiming.EndSeconds)).ToArray(),sequence.KnownStart,sequence.KnownEnd);
      var roles=funFair.ExactIndexedAnimations.GroupBy(a=>a.Keys.Primary).OrderBy(g=>g.Key).ToArray();
      foreach(var role in roles)
      {
        int eligible=role.Count(a=>AuthoredCinematicClipRequest.CanAttempt(cutRegistry.ForAction(a),cutCompatibility.ForAction(a,cutRegistry)));
        int rigid=role.Count(a=>a.StoredItems.Any(NativeRigidItemAnimationSession.CanAttempt));
        Console.WriteLine($"Retained role {role.First().RoleName}: {role.Count()} exact actions, {eligible} metadata-qualified skinned candidates, {rigid} rigid candidates; no new source opened.");
      }
      foreach(var role in roles)
      {
        double unique=activity.Where(i=>i.UniqueActions.ContainsKey(role.Key)).Sum(i=>i.End-i.Start),ambiguous=activity.Where(i=>i.AmbiguousRoles.Contains(role.Key)).Sum(i=>i.End-i.Start);
        Console.WriteLine($"Role-wide {role.First().RoleName} {role.Key:X16}: unique={unique:R}s ambiguous={ambiguous:R}s");
        foreach(var row in role)
        {
          var raw=fairDoc.Actions.Single(a=>a.StartOffset==row.ActionStart&&a.EndOffset==row.ActionEnd);var proof=cutCompatibility.ForAction(row,cutRegistry);var roleProof=cutRegistry.ForAction(row);
          Console.WriteLine($"  action {raw.Index} {raw.PhysicalTiming.StartSeconds:R}..{raw.PhysicalTiming.EndSeconds:R} uniqueSeconds={activity.Where(i=>i.UniqueActions.GetValueOrDefault(role.Key,-1)==raw.Index).Sum(i=>i.End-i.Start):R} clip={row.Clip?.Ordinal} catalog={proof?.Pair.Catalog.Ordinal} rig={proof?.Pair.RigId} status={proof?.Status} primary={proof?.PrimaryTracks} nonroot={proof?.NonRootKeys} missing={proof?.MissingKeys} ambiguousKeys={proof?.AmbiguousKeys} flags={proof?.TrackFlagsQualified} rootRelative={proof?.RootRelativeFlag} external={proof?.ExternalReference is not null} eligible={AuthoredCinematicClipRequest.CanAttempt(roleProof,proof)}");
        }
      }
      foreach(var interval in activity.Where(i=>i.Start<sequence.Start))
      {
        var state=sequence.Actors.Select(actor=>{ulong key=actor.Request.Action.Keys.Primary;if(interval.AmbiguousRoles.Contains(key))return actor.Label+": multiple/unknown";if(!interval.UniqueActions.TryGetValue(key,out int index))return actor.Label+": absent";var raw=fairDoc.Actions.Single(a=>a.Index==index);var row=funFair.ExactIndexedAnimations.SingleOrDefault(a=>a.ActionStart==raw.StartOffset&&a.ActionEnd==raw.EndOffset);return actor.Label+":"+(row is not null&&row.Clip==actor.Request.Clip?" same exact clip":" other/unavailable clip");});
        Console.WriteLine($"Stored activity {interval.Start:R}..{interval.End:R}: {string.Join(" | ",state)}.");
      }
      var lutherCoverage=sequence.RoleCoverage.Single(c=>c.ThirdAction==84);if(lutherCoverage.Start!=sequence.Start||lutherCoverage.End!=sequence.End)throw new Exception("Luther exact coverage differs.");
      foreach(double t in new[]{lutherCoverage.Start,(lutherCoverage.Start+lutherCoverage.End)*.5,Math.BitDecrement(lutherCoverage.End)})
      {
        using var frame=sequence.SampleStoredClock(t-sequence.KnownStart);var slot=frame.Slots[lutherIndex]??throw new Exception("Luther slot absent.");var actor=sequence.Actors[lutherIndex];var raw=fairDoc.Actions.Single(a=>a.Index==84);var segment=AuthoredCinematicSegmentSpec.FromAction(raw)?.Bind(actor.Clip.Binding.Timing)??throw new Exception("Luther trim refused.");
        if(slot.ActionIndex!=84||slot.SourceSeconds!=segment.SourceSeconds(frame.TimelineSeconds-segment.TimelineStart))throw new Exception("Luther exact clock mismatch.");using var direct=actor.Clip.CreateFrame(slot.SourceSeconds,true);foreach(var (key,p) in slot.Pose.Primitives){var q=direct.Primitives[key];if(p.Positions.Count!=q.Positions.Count||p.Positions.Zip(q.Positions).Any(v=>v.First!=v.Second||!float.IsFinite(v.First.X)||!float.IsFinite(v.First.Y)||!float.IsFinite(v.First.Z)))throw new Exception("Luther independent source vertex mismatch.");}
      }
      Console.WriteLine("PASS exact Luther action84 independently sampled at start, midpoint and last-before-end; earlier ambiguity blank.");
      using(var before=sequence.SampleStoredClock(Math.BitDecrement(actorOffset)))if(before.HasQualifiedActors!=Covered(before.TimelineSeconds)||before.Stored is null)throw new Exception("Pose before verified actor start.");
      using(var at=sequence.SampleStoredClock(actorOffset))if(!at.HasQualifiedActors||at.TimelineSeconds!=sequence.Start||at.Stored?.Shot!="Crane NEW")throw new Exception("Exact actor/shot start boundary incorrect.");
      using(var last=sequence.SampleStoredClock(Math.BitDecrement(actorEnd)))if(!last.HasQualifiedActors||last.TimelineSeconds>=sequence.End)throw new Exception("Last qualified half-open actor interval unavailable.");
      using(var after=sequence.SampleStoredClock(actorEnd))if(after.HasQualifiedActors||after.Poses.Count!=0||after.TimelineSeconds!=sequence.End||after.Stored?.Shot!="Crane NEW")throw new Exception("Actor coverage end retained stale pose or lost stored shot.");
      using(var gap=sequence.SampleStoredClock(gapTime))if(gap.HasQualifiedActors||gap.Poses.Count!=1||gap.SourceSeconds.Count!=1||gap.Slots[karaIndex] is null||gap.Slots[aliceIndex] is not null||gap.Stored?.Shot!=gapShot||gap.Stored.Camera is null)throw new Exception("Unqualified gap lost exact stored camera/shot or invented actor pose.");
      using(var end=sequence.SampleStoredClock(sequence.KnownDuration))if(end.HasQualifiedActors||end.TimelineSeconds!=sequence.KnownEnd)throw new Exception("Known finite endpoint inferred actor continuation.");
      try{using var cancelled=sequence.SampleStoredClock(gapTime,new CancellationToken(true));throw new Exception("Gap cancellation ignored.");}catch(OperationCanceledException){}
      Console.WriteLine($"PASS exact finite stored clock {sequence.KnownStart:R}..{sequence.KnownEnd:R}, {sequence.UnspecifiedEnds} unspecified end, verified half-open actor start/end and independent partial actor camera.");
      var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      bool hold=false,fail=false,holdExperimental=false;var uploaded=new List<(int Actor,ulong Sequence)>();
      await using var window=new CutsceneSequencePreviewWindow(sequence,null,seqToken,
        (actor,model,ct)=>{ct.ThrowIfCancellationRequested();if(!ReferenceEquals(model,sequence.Actors[actor].Model))throw new Exception("Mismatched exact tiled model.");return Task.CompletedTask;},
        async(actor,pose,ct)=>{if(hold&&actor==lutherIndex||holdExperimental&&actor==aliceIndex){entered.TrySetResult();await release.Task;}ct.ThrowIfCancellationRequested();if(fail&&actor==lutherIndex)return false;uploaded.Add((actor,pose.Sequence));return true;});
      await window.InitializeAsync();if(window.IsVisible||window.PublicationPending||window.PublishedTimelineSeconds!=sequence.Start||window.PublishedSourceSeconds.Count!=3)throw new Exception("Hidden three-tile initial frame not jointly published.");
      if(window.StoredRootMotionCheckBox.IsChecked!=false||!window.StoredRootMotionCheckBox.IsEnabled||
         window.PublishedRootMotionSources.Any(x=>x is not null)||window.PublishedRootMotionRefusals.Any(x=>x is not null))
          throw new Exception("Stored motion changed the initial in-place preview.");
      await window.SetStoredRootMotionAsync(true);
      if(window.PublishedTimelineSeconds!=sequence.Start||window.PublishedActorClips.Where((id,i)=>
          window.PublishedRootMotionSources[i] is {} owner?owner!=id:window.PublishedRootMotionRefusals[i] is null).Any())
          throw new Exception("Strict root request changed the clock or lacked a per-actor result.");
      hold=true;var forward=window.SeekAsync(actorOffset+sequence.Duration*.8);
      try{
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if(!window.PublicationPending||window.PublishedTimelineSeconds is not null||window.PublishedSourceSeconds.Count!=0||
           window.PublishedRootMotionSources.Count!=0||window.PublishedRootMotionRefusals.Count!=0)throw new Exception("Actor frame published before all receipts.");
        hold=false;var backward=window.SeekAsync(actorOffset+sequence.Duration*.2);release.TrySetResult();await Task.WhenAll(forward,backward);
      }finally{release.TrySetResult();}
      using(var expected=sequence.Sample(sequence.Duration*.2))if(window.PublicationPending||window.PublishedTimelineSeconds!=expected.TimelineSeconds||!window.PublishedSourceSeconds.SequenceEqual(expected.SourceSeconds)||window.PublishedShot!=expected.Timeline?.Shot||uploaded.Where(a=>a.Sequence==window.PublishedSequence).Select(a=>a.Actor).Distinct().Count()!=3)throw new Exception("Backward seek published mixed actor/shot generations.");
      await window.SetStoredRootMotionAsync(false);
      if(window.PublishedRootMotionSources.Any(x=>x is not null)||window.PublishedRootMotionRefusals.Any(x=>x is not null))
          throw new Exception("Stored root receipt survived switch-off.");
      fail=true;try{await window.SeekAsync(actorOffset+sequence.Duration*.4);throw new Exception("Partial tile rejection accepted.");}catch(InvalidOperationException e)when(e.Message.Contains("Not all actor tiles")){}
      if(!window.PublicationPending||window.PublishedTimelineSeconds is not null)throw new Exception("Rejected tile exposed partial publication.");
      fail=false;await window.SeekAsync(actorOffset+sequence.Duration*.3);if(window.PublicationPending||window.PublishedSourceSeconds.Count!=3)throw new Exception("Qualified shared preview did not recover after a rejected tile.");
      var beforeGapUploads=uploaded.Count;await window.SeekAsync(gapTime);
      if(window.PublicationPending||window.TileIsBlank(karaIndex)||!window.TileIsBlank(aliceIndex)||!window.TileIsBlank(lutherIndex)||window.PublishedTimelineSeconds!=gapTime+sequence.KnownStart||window.PublishedSourceSeconds.Count!=1||window.PublishedActorSlots[karaIndex] is null||window.PublishedActorSlots[aliceIndex] is not null||window.PublishedActorSlots[lutherIndex] is not null||!window.PublishedUnavailableReasons[aliceIndex]!.Contains("overlap",StringComparison.OrdinalIgnoreCase)||window.PublishedShot!=gapShot||uploaded.Count!=beforeGapUploads+1||uploaded.Single(a=>a.Sequence==window.PublishedSequence).Actor!=karaIndex)throw new Exception("Backward partial seek exposed stale Alice or failed to publish Kara/stored shot.");
      await window.SeekAsync(actorOffset);if(window.PublicationPending||window.ActorTilesBlank||window.PublishedSourceSeconds.Count!=3)throw new Exception("Return from gap did not restore all exact actors.");
      entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      hold=true;var late=window.SeekAsync(actorOffset+sequence.Duration*.7);
      try{await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));hold=false;var backGap=window.SeekAsync(gapTime);release.TrySetResult();await Task.WhenAll(late,backGap);}
      finally{release.TrySetResult();}
      if(window.PublicationPending||window.TileIsBlank(karaIndex)||!window.TileIsBlank(aliceIndex)||!window.TileIsBlank(lutherIndex)||window.PublishedSourceSeconds.Count!=1||window.PublishedActorSlots[aliceIndex] is not null||window.PublishedActorSlots[lutherIndex] is not null||window.PublishedShot!=gapShot||uploaded.Where(a=>a.Sequence==window.PublishedSequence).Select(a=>a.Actor).Single()!=karaIndex)throw new Exception("Late Alice upload reappeared across partial backward seek.");
      Console.WriteLine("PASS delayed three-actor frame invalidated by backward partial seek; Kara and stored shot publish, Alice/Luther blank with no stale receipt.");
      if(!sequence.HasExperimentalOverlapCandidate||window.ExperimentalOverlapCheckBox.Visibility!=Visibility.Visible||window.ExperimentalOverlapCheckBox.IsChecked!=false)throw new Exception("Exact optional overlap candidate not found/default changed.");
      var alice=sequence.Actors[aliceIndex];var luther=sequence.Actors[lutherIndex];int changedVertices=0,totalVertices=0,independentVertices=0,strictControlVertices=0,lutherChangedVertices=0,lutherVertices=0,lutherStrictControls=0;
      // Independent palette composition from exact retained local matrices and the authored FBX bind skin.
      // No call to the production experimental global/skinning helper.
      int ComparePalette(CinematicSequenceSession.Actor actor,IReadOnlyList<System.Numerics.Matrix4x4> locals,ModelAnimationFrame frame)
      {
          var skin=actor.Clip.Skin.Skeleton;var mesh=actor.Clip.Skin.Geometry.Value!;var joints=actor.Clip.Binding.Joints;var globals=new System.Numerics.Matrix4x4[joints.Count];var done=new bool[joints.Count];
          System.Numerics.Matrix4x4 Global(int ordinal){if(done[ordinal])return globals[ordinal];var parent=joints[ordinal].ParentOrdinal;globals[ordinal]=locals[ordinal]*(parent is int p?Global(p):System.Numerics.Matrix4x4.Identity);done[ordinal]=true;return globals[ordinal];}
          var nativeByKey=joints.ToDictionary(j=>$"{skin.Identity.Key}/joint/{j.NodeOrdinal}",j=>j.NodeOrdinal,StringComparer.Ordinal);
          static System.Numerics.Matrix4x4 Matrix(Deviant.Export.Models.FbxBindMatrix matrix){var a=matrix.Elements;return new((float)a[0],(float)a[1],(float)a[2],(float)a[3],(float)a[4],(float)a[5],(float)a[6],(float)a[7],(float)a[8],(float)a[9],(float)a[10],(float)a[11],(float)a[12],(float)a[13],(float)a[14],(float)a[15]);}
          int checkedVertices=0;
          foreach(var primitive in mesh.Primitives){var actual=frame.Primitives[primitive.Key];var weights=skin.Skins.SingleOrDefault(x=>x.PrimitiveKey==primitive.Key);if(weights is null){if(!actual.Positions.SequenceEqual(primitive.Positions))throw new Exception("Unskinned primitive changed.");continue;}
              var palette=new System.Numerics.Matrix4x4[skin.Joints.Count];for(int j=0;j<palette.Length;j++){var joint=skin.Joints[j];if(!System.Numerics.Matrix4x4.Invert(Matrix(joint.BindWorld),out var inv))throw new Exception("Independent bind singular.");palette[j]=Matrix(weights.MeshBindWorld)*inv*Global(nativeByKey[joint.Key]);}
              for(int v=0;v<primitive.Positions.Count;v++){System.Numerics.Vector3 expected=default;double sum=0;foreach(var influence in weights.VertexInfluences[v]){expected+=System.Numerics.Vector3.Transform(primitive.Positions[v],palette[influence.JointOrdinal])*(float)influence.Weight;sum+=influence.Weight;}expected/=(float)sum;if(expected!=actual.Positions[v])throw new Exception("Independent exact skin palette vertex mismatch.");checkedVertices++;}
          }return checkedVertices;
      }
      var alicePairs=new[]{(First:33,Second:35),(First:53,Second:55),(First:66,Second:68)}.Select(pair=>{
          var action=fairDoc.Actions.Single(a=>a.Index==pair.First);var other=fairDoc.Actions.Single(a=>a.Index==pair.Second);
          if(action.PhysicalTiming.StartSeconds!=other.PhysicalTiming.StartSeconds||action.PhysicalTiming.EndSeconds!=other.PhysicalTiming.EndSeconds)throw new Exception("Alice pair authored clock changed.");
          return (pair.First,pair.Second,Start:action.PhysicalTiming.StartSeconds!.Value,End:action.PhysicalTiming.EndSeconds!.Value);}).ToArray();
      var beforeOpen=sequence.ExperimentalAlternateOpenCount;
      foreach(var pair in alicePairs)
      {
        foreach(double t in new[]{pair.Start,(pair.Start+pair.End)*.5,Math.BitDecrement(pair.End)})
        {
          using var strict=sequence.SampleStoredClock(t);if(strict.Slots[aliceIndex] is not null||strict.Slots[lutherIndex] is not null)throw new Exception("Strict overlap behavior changed.");
          bool both=pair.First==66;var planChoices=CinematicSequenceSession.ChooseExperimentalOverlaps(sequence.ExperimentalOverlapCandidates,t,strict.Slots.Select(slot=>slot is null).ToArray());
          if(planChoices.Count!=(both?2:1)||planChoices[0].ActorIndex!=aliceIndex||planChoices[0].FirstAction!=pair.First||planChoices[0].SecondAction!=pair.Second||
             both&&(planChoices[1].ActorIndex!=lutherIndex||planChoices[1].FirstAction!=67||planChoices[1].SecondAction!=69))throw new Exception("Unexpected actual experimental source scope; refusing any other actor admission.");
          var witnesses=new Dictionary<ulong,NativeAnimationRigBinding.ExperimentalReferenceOverlay>();
          using var hybrid=await sequence.SampleExperimentalStoredClockAsync(t,seqToken,value=>witnesses.Add(value.RoleKey,value));var slot=hybrid.Slots[aliceIndex]??throw new Exception("Exact joint-only overlap unavailable at "+t+": "+hybrid.UnavailableReasons[aliceIndex]);
          if(witnesses.Count!=(both?2:1)||!witnesses.TryGetValue(0x66C13C05F53E1BD0UL,out var witness)||witness.TimelineSeconds!=t||witness.ReplacedPrimaryOrdinals.Count!=268||witness.ReplacedScalarOrdinals.Count!=14)throw new Exception("Actual overlay proof changed.");
          independentVertices+=ComparePalette(alice,witness.LocalMatrices,slot.Pose);
          if(slot.ExperimentalSources is not {Count:2} receipts||!receipts.Select(r=>r.ActionIndex).SequenceEqual(new[]{pair.First,pair.Second})||!receipts.Select(r=>r.ClipIdentity.Ordinal).SequenceEqual(new long[]{232627,232629})||hybrid.TimelineSeconds!=t||sequence.RetainedExperimentalAlternateCount!=(both?2:1))throw new Exception("Experimental overlap source/clock/lease mismatch.");
          if(!both){if(hybrid.Slots[lutherIndex] is not null||hybrid.UnavailableReasons[lutherIndex] is null)throw new Exception("Unsupported authored blend yielded Luther pose.");}
          else
          {
              var lutherSlot=hybrid.Slots[lutherIndex]??throw new Exception("Exact simultaneous Luther pose unavailable: "+hybrid.UnavailableReasons[lutherIndex]);
              if(lutherSlot.ExperimentalSources is not {Count:2} lr||!lr.Select(r=>r.ActionIndex).SequenceEqual(new[]{67,69})||!lr.Select(r=>r.ClipIdentity.Ordinal).SequenceEqual(new long[]{232621,205303})||
                 !witnesses.TryGetValue(0x8005BFC839F67632UL,out var lw)||lw.TimelineSeconds!=t||lw.ReplacedPrimaryOrdinals.Count!=270||lw.ReplacedScalarOrdinals.Count!=14||!hybrid.HasQualifiedActors)throw new Exception("Exact second actor overlap receipt changed.");
              lutherVertices+=ComparePalette(luther,lw.LocalMatrices,lutherSlot.Pose);using var lutherDirect=luther.Clip.CreateFrame(lr[0].SourceSeconds,true,seqToken);
              lutherStrictControls+=ComparePalette(luther,luther.Clip.Binding.LocalPose(lr[0].SourceSeconds),lutherDirect);
              foreach(var (key,primitive) in lutherSlot.Pose.Primitives){var original=lutherDirect.Primitives[key];if(primitive.Positions.Count!=original.Positions.Count)throw new Exception("Luther primitive mismatch.");foreach(var (a,b) in primitive.Positions.Zip(original.Positions)){if(!float.IsFinite(a.X)||!float.IsFinite(a.Y)||!float.IsFinite(a.Z))throw new Exception("Nonfinite simultaneous Luther skin.");if(a!=b)lutherChangedVertices++;}}
          }
          foreach(var receipt in receipts){var action=fairDoc.Actions.Single(a=>a.Index==receipt.ActionIndex);var segment=AuthoredCinematicSegmentSpec.FromAction(action)??throw new Exception("Actual authored trim changed.");
              if(segment.Clock.StartSeconds!=pair.Start||segment.Clock.EndSeconds!=pair.End)throw new Exception("Experimental occurrence clock changed.");}
          using var direct=alice.Clip.CreateFrame(receipts[0].SourceSeconds,true,seqToken);
          strictControlVertices+=ComparePalette(alice,alice.Clip.Binding.LocalPose(receipts[0].SourceSeconds),direct);
          foreach(var (key,primitive) in slot.Pose.Primitives){var original=direct.Primitives[key];if(primitive.Positions.Count!=original.Positions.Count)throw new Exception("Experimental primitive mismatch.");foreach(var (a,b) in primitive.Positions.Zip(original.Positions)){if(!float.IsFinite(a.X)||!float.IsFinite(a.Y)||!float.IsFinite(a.Z))throw new Exception("Nonfinite experimental skin.");if(a!=b)changedVertices++;totalVertices++;}}
        }
        Console.WriteLine($"PASS exact experimental Alice pair {pair.First}/{pair.Second} {pair.Start:R}..{pair.End:R}; finite independent skin samples and {(pair.First==66?2:1)} retained alternate(s).");
      }
      using(var reverse=await sequence.SampleExperimentalStoredClockAsync(alicePairs[0].Start,seqToken))if(reverse.Slots[aliceIndex]?.ExperimentalSources?.Select(r=>r.ActionIndex).SequenceEqual(new[]{33,35})!=true||sequence.ExperimentalAlternateOpenCount-beforeOpen!=2||sequence.RetainedExperimentalAlternateCount!=1||reverse.Slots[lutherIndex] is not null)throw new Exception("Adjacent/reverse same-source pairs reopened alternate or retained stale actor.");
      if(changedVertices==0||lutherChangedVertices==0||lutherVertices==0)throw new Exception("Experimental joint-only overlap did not change both actual actor skins.");
      double together=(alicePairs[2].Start+alicePairs[2].End)*.5;
      AssetMemoryBudget.Reservation? experimentalPressure=null;
      try{
          using var partial=await sequence.SampleExperimentalStoredClockAsync(together,seqToken,w=>{if(w.RoleKey==0x66C13C05F53E1BD0UL)experimentalPressure=budget.Reserve(budget.MaximumBytes-budget.UsedBytes,"experimental second-role pressure fixture");});
          if(partial.Slots[aliceIndex]?.ExperimentalSources is not {Count:2}||partial.Slots[lutherIndex] is not null||!partial.UnavailableReasons[lutherIndex]!.Contains("spare memory")||sequence.RetainedExperimentalAlternateCount!=1)throw new Exception("Second-role memory refusal discarded first actor or retained a failed alternate.");
      }finally{experimentalPressure?.Dispose();}
      using(var recovered=await sequence.SampleExperimentalStoredClockAsync(together,seqToken))if(recovered.Slots[aliceIndex]?.ExperimentalSources is not {Count:2}||recovered.Slots[lutherIndex]?.ExperimentalSources is not {Count:2}||sequence.RetainedExperimentalAlternateCount!=2)throw new Exception("Second-role memory refusal did not recover independently.");
      using(var strictCheck=await sequence.CheckCoverageAsync(token:seqToken,maximumSpans:1))
          if(strictCheck.CheckedIntervals!=1||strictCheck.Intervals[0].Verified[karaIndex]!=true||strictCheck.Intervals[0].Verified[aliceIndex]||strictCheck.Intervals[0].Verified[lutherIndex]||sequence.RetainedExperimentalAlternateCount!=0||budget.CategoryUsage.ContainsKey("experimental admitted action metadata"))
              throw new Exception("Strict coverage counted experimental roles or retained optional leases.");
      Console.WriteLine("PASS strict coverage check released both optional alternate leases and counted only exact strict Kara in the first interval.");
      using(var resampled=await sequence.SampleExperimentalStoredClockAsync(together,seqToken))if(resampled.Slots[aliceIndex]?.ExperimentalSources is not {Count:2}||resampled.Slots[lutherIndex]?.ExperimentalSources is not {Count:2})throw new Exception("Opt-in preview did not recover after strict coverage.");
      using(var lateCancel=new CancellationTokenSource()){
          try{using var cancelled=await sequence.SampleExperimentalStoredClockAsync(together,lateCancel.Token,w=>{if(w.RoleKey==0x66C13C05F53E1BD0UL)lateCancel.Cancel();});throw new Exception("Late combined sample cancellation ignored.");}catch(OperationCanceledException){}
          if(sequence.RetainedExperimentalAlternateCount!=0||budget.CategoryUsage.ContainsKey("experimental admitted action metadata"))throw new Exception("Cancelled combined experimental sample retained alternate lease.");
      }
      Console.WriteLine($"PASS simultaneous Alice+Luther partial memory fallback/recovery and cancellation; Luther {lutherChangedVertices}/{lutherVertices} independent finite changed vertices, {lutherStrictControls} strict palette controls.");
      using(var boundary=await sequence.SampleExperimentalStoredClockAsync(cutTime,seqToken))if(boundary.Slots[aliceIndex]?.ExperimentalSources?.Select(r=>r.ActionIndex).SequenceEqual(new[]{53,55})!=true)throw new Exception("Experimental next pair did not replace old half-open occurrence.");
      using(var endpoint=await sequence.SampleExperimentalStoredClockAsync(actorOffset,seqToken))if(endpoint.Slots[aliceIndex] is not {ExperimentalSources:null,ActionIndex:83}||sequence.RetainedExperimentalAlternateCount!=0)throw new Exception("Experimental overlap escaped endpoint or retained alternate during strict occurrence.");
      await window.SeekAsync(cutTime*.5);if(!window.TileIsBlank(aliceIndex))throw new Exception("Strict gap no longer blank before opt-in.");
      await window.SetExperimentalOverlapAsync(true);if(window.TileIsBlank(aliceIndex)||window.PublishedExperimentalSources[aliceIndex] is not {Count:2}||window.PublishedTimelineSeconds!=cutTime*.5)throw new Exception("Hidden WPF experimental joint-only slot did not publish.");
      var originalShot=window.PublishedShot;var originalSources=window.PublishedSourceSeconds;
      await window.SetStoredRootMotionAsync(true);
      bool fullySkinned=alice.Clip.Skin.Skeleton.Skins.Count==alice.Clip.Skin.Geometry.Value!.Primitives.Count;
      if(window.PublishedTimelineSeconds!=cutTime*.5||window.PublishedShot!=originalShot||!window.PublishedSourceSeconds.SequenceEqual(originalSources)||
         (fullySkinned?window.PublishedRootMotionSources[aliceIndex]?.Ordinal!=232627||window.PublishedRootMotionRefusals[aliceIndex] is not null:
          window.PublishedRootMotionSources[aliceIndex] is not null||window.PublishedRootMotionRefusals[aliceIndex]?.Contains("skinning")!=true))
          throw new Exception("Experimental root toggle changed the clock, lost its exact owner or moved a partial skin.");
      entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      holdExperimental=true;var movingSeek=window.SeekAsync(cutTime);
      try{
          await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
          if(!window.PublicationPending||window.PublishedRootMotionSources.Count!=0)throw new Exception("Pending root pose was published.");
          holdExperimental=false;var switchOff=window.SetStoredRootMotionAsync(false);release.TrySetResult();await Task.WhenAll(movingSeek,switchOff);
      }finally{holdExperimental=false;release.TrySetResult();}
      if(window.PublicationPending||window.PublishedTimelineSeconds!=cutTime||window.PublishedRootMotionSources.Any(x=>x is not null)||
         window.PublishedRootMotionRefusals.Any(x=>x is not null)||window.PublishedExperimentalSources[aliceIndex] is not {Count:2})
          throw new Exception("Late stored root frame survived switch-off or cleared the overlap.");
      Console.WriteLine("PASS hidden stored root toggle, clock, pending receipts and late switch-off.");
      await window.SeekAsync(cutTime);if(window.TileIsBlank(aliceIndex)||window.PublishedExperimentalSources[aliceIndex]?.Select(r=>r.ActionIndex).SequenceEqual(new[]{53,55})!=true)throw new Exception("Experimental WPF half-open boundary stale pose.");
      entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      hold=true;var simultaneous=window.SeekAsync(alicePairs[2].Start);
      try{await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));if(!window.PublicationPending||window.PublishedTimelineSeconds is not null||window.PublishedExperimentalSources.Count!=0)throw new Exception("Two experimental actors exposed mixed frame before all receipts.");
          hold=false;var back=window.SeekAsync(cutTime*.5);release.TrySetResult();await Task.WhenAll(simultaneous,back);}finally{hold=false;release.TrySetResult();}
      if(window.PublicationPending||window.TileIsBlank(aliceIndex)||!window.TileIsBlank(lutherIndex)||window.PublishedExperimentalSources[lutherIndex] is not null)throw new Exception("Late simultaneous upload survived backward seek.");
      await window.SeekAsync(alicePairs[2].Start);if(window.PublishedExperimentalSources[aliceIndex]?.Select(r=>r.ActionIndex).SequenceEqual(new[]{66,68})!=true||window.PublishedExperimentalSources[lutherIndex]?.Select(r=>r.ActionIndex).SequenceEqual(new[]{67,69})!=true||window.PublishedTimelineSeconds!=alicePairs[2].Start||uploaded.Where(x=>x.Sequence==window.PublishedSequence).Select(x=>x.Actor).Distinct().Count()!=3||sequence.RetainedExperimentalAlternateCount!=2)throw new Exception("Experimental WPF simultaneous pairs did not jointly publish.");
      await window.SetExperimentalOverlapAsync(false);if(!window.TileIsBlank(aliceIndex)||!window.TileIsBlank(lutherIndex)||sequence.RetainedExperimentalAlternateCount!=0||budget.CategoryUsage.ContainsKey("experimental admitted action metadata"))throw new Exception("Switch-off did not release both actor alternate leases.");
      await window.SetExperimentalOverlapAsync(true);
      await window.SeekAsync(actorOffset);if(window.TileIsBlank(aliceIndex)||window.PublishedExperimentalSources[aliceIndex] is not null||sequence.RetainedExperimentalAlternateCount!=0)throw new Exception("Experimental WPF endpoint did not restore strict pose/release alternate.");
      await window.SeekAsync(cutTime*.5);await window.SetExperimentalOverlapAsync(false);if(!window.TileIsBlank(aliceIndex)||window.PublishedExperimentalSources[aliceIndex] is not null||window.PublishedTimelineSeconds!=cutTime*.5)throw new Exception("Switch-off failed to restore strict gap at same clock.");
      if(budget.CategoryUsage.ContainsKey("experimental admitted action metadata"))throw new Exception("Switch-off retained optional action admission.");
      entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      holdExperimental=true;var optInLate=window.SetExperimentalOverlapAsync(true);
      try{await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));if(!window.PublicationPending||window.PublishedTimelineSeconds is not null)throw new Exception("Experimental upload published before receipt barrier.");holdExperimental=false;var off=window.SetExperimentalOverlapAsync(false);release.TrySetResult();await Task.WhenAll(optInLate,off);}finally{holdExperimental=false;release.TrySetResult();}
      if(window.PublicationPending||!window.TileIsBlank(aliceIndex)||window.PublishedExperimentalSources[aliceIndex] is not null||budget.CategoryUsage.ContainsKey("experimental admitted action metadata"))throw new Exception("Late experimental upload survived switch-off or retained optional lease.");
      try{using var cancelled=await sequence.SampleExperimentalStoredClockAsync(0,new CancellationToken(true));throw new Exception("Experimental cancellation ignored.");}catch(OperationCanceledException){}
      Console.WriteLine($"PASS experimental joint-only Alice exact 3 pairs/232627+232629, finite changed vertices {changedVertices}/{totalVertices}; independent pair palette {independentVertices} and strict A control {strictControlVertices} vertices; strict gap, half-open edge, hidden opt-in/off and cancellation verified.");
      await window.SeekAsync(actorEnd);if(window.PublicationPending||!window.ActorTilesBlank||window.PublishedSourceSeconds.Count!=0||window.PublishedShot!="Crane NEW")throw new Exception("Actor end boundary did not blank all tiles.");
      Console.WriteLine("PASS hidden three-tile shared publication barrier: delayed/rejected actor cannot expose mixed frame; backward seek and recovery exact.");
      // Test-only injected deterministic content refusal after the lower-index actor's proof;
      // the higher-index exact actor must still publish, and remain valid on later samples.
      using(var firstRefused=await sequence.SampleExperimentalStoredClockAsync(together,seqToken,w=>{if(w.RoleKey==0x66C13C05F53E1BD0UL)throw new InvalidDataException("Synthetic first-role content refusal.");}))
          if(firstRefused.Slots[aliceIndex] is not null||!firstRefused.UnavailableReasons[aliceIndex]!.Contains("could not be qualified")||firstRefused.Slots[lutherIndex]?.ExperimentalSources?.Select(r=>r.ActionIndex).SequenceEqual(new[]{67,69})!=true||sequence.RetainedExperimentalAlternateCount!=1)throw new Exception("First-role deterministic refusal starved second role.");
      using(var repeat=await sequence.SampleExperimentalStoredClockAsync(Math.BitIncrement(together),seqToken,w=>{if(w.RoleKey==0x66C13C05F53E1BD0UL)throw new Exception("Cached refusal was not retained.");}))
          if(repeat.Slots[aliceIndex] is not null||!repeat.UnavailableReasons[aliceIndex]!.Contains("could not be qualified")||repeat.Slots[lutherIndex]?.ExperimentalSources is not {Count:2}||sequence.RetainedExperimentalAlternateCount!=1)throw new Exception("Cached first-role refusal starved valid peer on subsequent sample.");
      using(var strict=await sequence.SampleStoredClockAsync(together,seqToken))if(strict.Slots[aliceIndex] is not null||strict.Slots[lutherIndex] is not null||sequence.RetainedExperimentalAlternateCount!=0)throw new Exception("Strict sample retained experimental admission after content refusal.");
      Console.WriteLine("PASS synthetic permanent first-role content refusal does not starve second exact actor across samples; strict mode releases remaining lease.");
      Console.WriteLine($"PASS actual simultaneous stored actor overlap {sequence.Name} {sequence.Start:R}..{sequence.End:R}: {string.Join(" + ",sequence.Actors.Select(a=>$"{a.Label} key {a.Request.Action.Keys.Primary:X} clip {a.Request.Clip.Ordinal} rig {a.Request.SourceRig.Ordinal}"))}; forward/backward source vertices independently matched.");
      };
      cutsceneList.SelectedItem=null;cutsceneList.SelectedItem=await FindCutscene(funFair);beforeSequence=budget.UsedBytes;
      if(!sequenceButton.IsEnabled)throw new Exception("One-click sequence preview not enabled for exact qualified roles.");
      sequenceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
      if(!openedSequence||!library.ActivityStatus.Contains("complete"))throw new Exception("Actual cutscene button sequence handoff failed: "+library.ActivityStatus);
      view.ScriptRoles.SequenceProvider=null;
    }
    if(budget.UsedBytes!=beforeSequence)throw new Exception($"Sequence resource ledger not released: {beforeSequence} -> {budget.UsedBytes}");
    // Exact Broom action, not a substituted rigid candidate. Existing presenter receives
    // a genuine fully opened product session; the existing Window remains unshown.
    var broomCut=cutEntries.SelectMany(e=>e.ExactIndexedAnimations.Select(a=>(Entry:e,Action:a)))
       .SingleOrDefault(x=>x.Action.Script.Ordinal==129357&&x.Action.ActionStart==731&&x.Action.ActionEnd==1098&&x.Action.Clip?.Ordinal==33627);
    if(broomCut.Action is null)throw new Exception("Optional index did not retain the exact Broom cutscene action; no substituted case or second scan.");
    cutsceneList.SelectedItem=await FindCutscene(broomCut.Entry);animSearch.Text=broomCut.Action.StoredActionName!;
    animationBox.SelectedItem=animationBox.Items.Cast<CinematicAnimationLibraryView.CutsceneActionChoice>().Single(x=>ReferenceEquals(x.Action,broomCut.Action));
    cutsceneModels.SelectedItem=cutsceneModels.Items.Cast<CinematicAnimationLibraryView.CutsceneModelChoice>().Single(x=>ReferenceEquals(x.Model,broomModel));
    int broomCutCalls=0;
    view.ScriptRoles.LibraryRigidItemPresenter=async(session,isExport,token)=>{
       token.ThrowIfCancellationRequested();
       if(session.Catalog.Ordinal!=33236||session.Clip.Ordinal!=33627||Math.Abs(session.Duration-11.133334)>1e-6||
          session.PreviewSegmentRequested==isExport)throw new Exception("Broom exact source or selected Preview mode changed.");
       if(isExport)
       {
           if(session.PreviewSegment is not null)throw new Exception("Direct Broom Export was trimmed.");
           using var inputs=await session.CreateFbxInputsAsync(token:token);
           if(inputs.Animation.Identity!=session.Clip||inputs.Animation.GeometryIdentity!=session.Catalog||inputs.Animation.DurationSeconds!=session.Duration||inputs.Animation.Tracks.Count!=2)throw new Exception("Broom direct export lost full source.");
       }
       else
       {
           var segment=session.PreviewSegment??throw new Exception("Verified Broom cutscene segment absent.");
           if(segment.Duration!=11.1||segment.TimelineStart!=0||segment.TimelineEnd!=11.1)throw new Exception("Broom selected interval changed.");
           using(var inputs=await session.CreateFbxInputsAsync(token:token))
             if(inputs.Animation.DurationSeconds!=session.Duration||inputs.Animation.DurationSeconds<=segment.Duration)throw new Exception("Segment preview's strict export input was trimmed.");
           using var broomTimeline=await CinematicTimelinePreview.OpenAsync(snapshot,broomCut.Entry,broomCut.Action,budget,token);
           using var window=new RigidItemPreviewWindow(session,broomTimeline);
           System.Numerics.Matrix4x4[]? initial=null;int moving=0;
           foreach(double elapsed in new[]{0d,5.55d,11.1d})
           {
               window.SetTime(elapsed);var expected=session.WorldPose(elapsed,token);
               if(window.IsVisible||window.Position!=elapsed||window.CurrentWorld.Count!=expected.Length||window.CurrentWorld.Zip(expected).Any(p=>p.First!=p.Second))throw new Exception("Unshown Broom preview scrub did not map exact source pose.");
               if(initial is null)initial=expected;
               else moving=Math.Max(moving,initial.Zip(expected).Count(p=>p.First!=p.Second));
           }
           if(moving==0||window.MeshCount!=3)throw new Exception("Actual Broom segment has no evaluated node motion/mesh.");
           Console.WriteLine("PASS unshown Broom exact segment window FitCamera/scrub, finite changing actual source poses and full-source strict export inputs.");
       }
       broomCutCalls++;
    };
    if(!preview.IsEnabled||!export.IsEnabled)throw new Exception("Exact Broom cutscene candidate unavailable.");
    preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(library.IsProcessing)await Task.Delay(20);
    if(broomCutCalls!=2)throw new Exception("Exact Broom cutscene Preview/Export provider failed: "+library.ActivityStatus);
    view.ScriptRoles.LibraryRigidItemPresenter=null;
    Console.WriteLine($"PASS real Broom stored action {broomCut.Entry.DisplayName}, exact Preview segment and direct full-source export; selected skinned bound segment {selectedSkinnedSegment}.");
    var partialEntry=cutEntries.FirstOrDefault(e=>!e.Complete&&e.StoredName is {Length:>0});if(partialEntry is null)throw new Exception("Optional corpus did not expose any partial list for safety fixture.");
    animSearch.Text="";cutsceneList.SelectedItem=await FindCutscene(partialEntry);if(!((TextBlock)library.FindName("AnimationCount")).Text.Contains("remaining actions unknown")||preview.IsEnabled)throw new Exception("Partial cutscene coverage or stale model invalid.");
    // A real indexed occurrence without an eligible model remains visible, never actionable.
    var unavailable=cutEntries.SelectMany(e=>e.ExactIndexedAnimations.Select(a=>(Entry:e,Action:a))).FirstOrDefault(x=>x.Entry.StoredName is {Length:>0}&&!string.IsNullOrWhiteSpace(x.Action.StoredActionName)&&!AuthoredCinematicClipRequest.CanAttempt(cutRegistry.ForAction(x.Action),cutCompatibility.ForAction(x.Action,cutRegistry))&&!x.Action.StoredItems.Any(NativeRigidItemAnimationSession.CanAttempt));
    if(unavailable.Action is not null){cutsceneList.SelectedItem=await FindCutscene(unavailable.Entry);animSearch.Text=unavailable.Action.StoredActionName!;animationBox.SelectedItem=animationBox.Items.Cast<CinematicAnimationLibraryView.CutsceneActionChoice>().First(x=>ReferenceEquals(x.Action,unavailable.Action));if(cutsceneModels.Items.Count!=0||preview.IsEnabled||!cutsceneCandidateStatus.Text.Contains("preview is unavailable"))throw new Exception("Unqualified stored action exposed guessed model.");}
    cutsceneSearch.Text="no-such-cutscene-qa";if(preview.IsEnabled||export.IsEnabled||cutsceneModels.Items.Count!=0)throw new Exception("Pending cutscene search retained stale candidate.");await WaitCutsceneSearch();if(cutsceneList.Items.Count!=0||!cutsceneCount.Text.Contains("No cutscenes"))throw new Exception("Cutscene no-match failed.");
    cutsceneSearch.Text=selectedCut.Entry.DisplayName;tabs.SelectedItem=view.FindName("NamedGameplayTab");await Task.Delay(300);if(cutsceneList.Items.Count!=0||preview.IsEnabled)throw new Exception("Hidden cutscene search executed after navigation cancel.");
    tabs.SelectedItem=view.FindName("CinematicTab");await WaitCutsceneSearch();if(!library.IsCutsceneFirst||!ReferenceEquals(view.ScriptRoles.CurrentCinematicIndex,cutIndex)||cutIndex.ScriptBytesRead!=originalScriptBytes||cutIndex.ClipHeaderBytesRead!=originalClipBytes)throw new Exception("Cutscene navigation silently rebuilt or reread index.");
    byModel.IsChecked=true;view.ScriptRoles.AuthoredClipProvider=null;
    if(library.IsCutsceneFirst||library.IsAnimationFirst||budget.CategoryUsage.Keys.Any(k=>k.StartsWith("cutscene ",StringComparison.Ordinal))||!library.ModelChoices.SequenceEqual(baselineModels))throw new Exception("Leaving cutscene mode leaked query leases or perturbed ordinary model choices.");
    Console.WriteLine("PASS cutscene partial, unavailable, search/no-match, navigation cancellation, no archive reread and existing model choice preservation.");

    tabs.SelectedItem=view.FindName("NamedGameplayTab");var graph=view.GameplayGraph;
    if(((Expander)graph.FindName("AssignmentExpander")).IsExpanded||((DataGridTextColumn)graph.FindName("GraphColumn")).Visibility!=Visibility.Collapsed)
        throw new Exception("Gameplay research exposed by default.");
    await graph.LoadAllGraphsAsync();
    var kara=graph.VerifiedAssignments.Single(a=>a.CatalogId==982&&a.Graph.Ordinal==158299);
    graph.SelectAssignedModels([kara.SourceRig]);graph.Filter="TOWALK135R";
    var row=graph.VisibleRows.Single(r=>r.ClipId==8928&&r.Name=="TOWALK135R");
    ((DataGrid)graph.FindName("GraphRows")).SelectedItem=row;
    graph.AssignedClipProvider=async(request,isExport,token)=>{var actual=await request.RevalidateAsync(snapshot,budget,token);if(actual.Model.CatalogId!=982||actual.RowIndex!=row.RowIndex||actual.Clip!=row.Evidence.ClipIdentity)throw new Exception("Exact gameplay revalidation changed identity.");calls++;};
    if(!graph.IsBulkMode||graph.CurrentAssignedClipRequest is not {Model.CatalogId:982,StoredGraphLabel:"TOWALK135R"}||!((Button)graph.FindName("PreviewAssignedClip")).IsEnabled)
        throw new Exception("Gameplay model/name choice still requires research graph selection.");
    await graph.RunAssignedClipAsync(false);if(calls!=3)throw new Exception("Direct gameplay clip did not revalidate.");
    await view.SelectResourceAsync(new(snapshot.IndexContentId,9161));
    if(tabs.SelectedItem!=view.FindName("ResearchTab")||((TabControl)view.FindName("InspectorTabs")).SelectedItem!=view.FindName("RawRecordsTab")||view.CurrentDocument?.Value is null)
        throw new Exception("Explicit exact record navigation no longer reveals research.");
    Console.WriteLine($"PASS default browse; {library.ModelChoices.Count} actual exact cinematic variants; model/name search, direct preview/export identities, direct gameplay revalidation, cancelled/no-match and retained research.");
    await view.ClearAsync();if(budget.UsedBytes!=0||library.ModelChoices.Count!=0)throw new Exception("Library clear leaked retained metadata.");
    await view.DisposeAsync();exit=0;return;
   }
   if(args.Length>1&&args[1]=="--timeline")
   {
    var timeline=(MovieTimelineInspectionView)view.FindName("MovieTimelineInspector");
    var ordinal=(TextBox)timeline.FindName("OrdinalBox");var start=(TextBox)timeline.FindName("StartBox");var end=(TextBox)timeline.FindName("EndBox");
    var inspect=(Button)timeline.FindName("InspectButton");var partial=(CheckBox)timeline.FindName("AllowPrefix");
    var status=(TextBlock)timeline.FindName("MovieStatus");var rows=(DataGrid)timeline.FindName("ActionRows");
    async Task Inspect(){inspect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));for(int i=0;!inspect.IsEnabled&&i<300;i++)await Task.Delay(20);if(!inspect.IsEnabled)throw new Exception("Timeline inspector timed out");}
    ordinal.Text="238101";start.Text="543";end.Text="3571";await Inspect();
    if(rows.ItemsSource is not null||!status.Text.Contains("Truncated movie record"))throw new Exception("Strict timeline incorrectly accepted truncated parameter action");
    partial.IsChecked=true;await Inspect();
    var actual=(rows.ItemsSource??throw new Exception("Timeline rows unavailable")).Cast<MovieTimelineInspectionView.ActionRow>().ToArray();
    if(actual.Length!=9||actual[0].ActionClass!="TIME_CONTROL_ACTION"||!actual[0].Parameters.Contains("RatioTarget 0.200000003")||actual[0].SourceExtent!="[614, 823)"||actual[1].SourceExtent!="[823, 1195)"||!actual[1].Reference.StartsWith("2033:38257")||actual[5].ActionClass!="MOVIE_PLAY_SOUND_ACTION"||!actual[5].Reference.Contains("1023:15137")||!actual[5].Parameters.Contains("BRICK_VOLUME")||actual[5].SourceExtent!="[2307, 2621)"||!status.Text.Contains("9/22")||!status.Text.Contains("3563")||!status.Text.Contains("Remaining declared actions are unknown"))throw new Exception("Actual bounded chase timeline row/status mismatch: "+status.Text+" first "+actual.FirstOrDefault());
    end.Text="7725";partial.IsChecked=false;await Inspect();
    var full=(rows.ItemsSource??throw new Exception("Full chase rows unavailable")).Cast<MovieTimelineInspectionView.ActionRow>().ToArray();
    if(full.Length!=22||!status.Text.Contains("22/22")||status.Text.Contains("Stopped before")||full[9].ActionClass!="PLAY_PARAMETER_CONTROL_ACTION"||full[9].Reference!="1025:170 â†’ archive ordinal 238105"||full[9].SourceExtent!="[3563, 3864)"||full[10].SourceExtent!="[3864, 4165)"||!full[9].Parameters.Contains("CURVE_RTPC Value, 3 keys")||!full[9].Parameters.Contains("Pos(0, 60)")||!full[9].Parameters.Contains("Entity 0x52A71CF706209D89")||!full[9].Parameters.Contains("EntityAsSoundComponent absent (0:0)"))throw new Exception("Actual full chase parameter curve UI mismatch: "+status.Text+" row "+full.ElementAtOrDefault(9));
    ordinal.Text="9187";start.Text="282";end.Text="1268";partial.IsChecked=false;await Inspect();
    if((rows.ItemsSource??throw new Exception("Timeline rows unavailable")).Cast<MovieTimelineInspectionView.ActionRow>().Count()!=3||!status.Text.Contains("3/3"))throw new Exception("Existing exact SWAT list regressed");
    ordinal.Text="232613";start.Text="513";end.Text="849";partial.IsChecked=false;await Inspect();
    var condition=(rows.ItemsSource??throw new Exception("Condition rows unavailable")).Cast<MovieTimelineInspectionView.ActionRow>().Single();
    if(condition.ActionClass!="MOVIE_SCRIPT_CONDITION"||condition.SourceExtent!="[585, 849)"||!condition.Parameters.Contains("0x20664C1F33DD2617 / 0x8B274BDE352E90D5")||!condition.Parameters.Contains("not evaluated")||!status.Text.Contains("1/1")||!status.Text.Contains("CONDITION_2"))throw new Exception("Actual complete condition UI mismatch: "+status.Text);
    ordinal.Text="232613";start.Text="4882";end.Text="5679";partial.IsChecked=true;await Inspect();
    var markerRows=(rows.ItemsSource??throw new Exception("Marker rows unavailable")).Cast<MovieTimelineInspectionView.ActionRow>().ToArray();
    if(markerRows.Length!=3||markerRows[0].ActionClass!="PLAY_SCRIPT_TOP"||!markerRows[0].Parameters.Contains("StringID: TopStopLutherDial")||!markerRows[1].Parameters.Contains("StringID: TopOverThere")||markerRows[0].SourceExtent!="[4954, 5157)"||markerRows[1].SourceExtent!="[5157, 5350)"||!status.Text.Contains("3/21")||!status.Text.Contains("5671")||!status.Text.Contains("0x1288"))throw new Exception("Actual marker prefix UI mismatch: "+status.Text);
    if(args.Length>2)
    {
        ((TabControl)view.FindName("WorkspaceTabs")).SelectedItem=view.FindName("ResearchTab");var tabs=(TabControl)view.FindName("InspectorTabs");tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(t=>ReferenceEquals(t.Content,timeline));
        timeline.SetResourceReference(Control.BackgroundProperty,"WindowBackground");timeline.Measure(new Size(1500,720));timeline.Arrange(new Rect(0,0,1500,720));timeline.UpdateLayout();await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Render);
        var bmp=new RenderTargetBitmap(1500,720,96,96,PixelFormats.Pbgra32);bmp.Render(timeline);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bmp));using var file=File.Create(args[2]);encoder.Save(file);
    }
    await view.ClearAsync();if(rows.ItemsSource is not null||budget.UsedBytes!=0)throw new Exception("Timeline clear retained rows or budget");await view.DisposeAsync();
    Console.WriteLine("Actual hidden chase timeline strict/prefix/legacy UI passed.");exit=0;return;
   }
   var roles=view.ScriptRoles;
   await roles.LoadScriptsAsync([9187,234473,238087,320161]);
   if(roles.VisibleRows.Count!=25||roles.VisibleRows.Any(r=>r.Character!="Unresolved"))throw new Exception("Actual scoped role data or ownership distinction failed.");
   roles.Filter="16272";var shared=roles.VisibleRows.ToArray();
   if(shared.Length!=2||!shared.Select(r=>r.RoleName).ToHashSet().SetEquals(new[]{"FinalNPCShared_ManAnd05 - Alias","FinalNPCShared_WomAnd05 - Alias"})||shared.Any(r=>r.ClipOrdinal!=44785))throw new Exception("Exact shared clip role filter failed.");
   var grid=(DataGrid)roles.FindName("RoleRows");var collection=CollectionViewSource.GetDefaultView(grid.ItemsSource);collection.SortDescriptions.Add(new SortDescription(nameof(MovieActorRoleView.Row.RoleName),ListSortDirection.Descending));
   var chosen=roles.VisibleRows.Single(r=>r.RoleName.Contains("WomAnd05"));grid.SelectedItem=chosen;
   if(args.Length>1){
    ((TabControl)view.FindName("WorkspaceTabs")).SelectedItem=view.FindName("ResearchTab");((TabControl)view.FindName("InspectorTabs")).SelectedItem=view.FindName("ScriptRoleTab");
    ((Expander)roles.FindName("RoleProvenanceExpander")).IsExpanded=true;
    view.SetResourceReference(Control.BackgroundProperty,"WindowBackground");view.Measure(new Size(1600,900));view.Arrange(new Rect(0,0,1600,900));view.UpdateLayout();await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Render);
    var bmp=new RenderTargetBitmap(1600,900,96,96,PixelFormats.Pbgra32);bmp.Render(view);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bmp));using var file=File.Create(args[1]);encoder.Save(file);
   }
   roles.Filter="";
   if(!ReferenceEquals(grid.SelectedItem,chosen)||CollectionViewSource.GetDefaultView(grid.ItemsSource).SortDescriptions.Count!=1||roles.SelectedClipIdentity!=new ResourceIdentity(snapshot.IndexContentId,44785))throw new Exception("Exact row selection/sort did not survive filter clear.");
   await roles.OpenSelectedClipAsync();if(view.SelectedIdentity!=new ResourceIdentity(snapshot.IndexContentId,44785)||view.CurrentDocument?.Value is null)throw new Exception("Open exact clip record did not select actual archive identity.");
   roles.Filter="Kara - Alias";if(roles.VisibleRows.Select(r=>r.ClipOrdinal).Distinct().Count()<3||roles.VisibleRows.Select(r=>r.ScriptOrdinal).Distinct().Count()!=2)throw new Exception("Same stored role label across distinct clip/script identities was collapsed.");
   roles.Filter="no-such-script-role-qa";if(roles.VisibleRows.Count!=0||roles.SelectedClipIdentity is not null||!(roles.StatusText.Contains("no matching",StringComparison.OrdinalIgnoreCase)))throw new Exception("No-match state fabricated role or stale selection.");
   await roles.LoadScriptsAsync([-1]);if(roles.VisibleRows.Count!=0||!roles.StatusText.Contains("unknown",StringComparison.OrdinalIgnoreCase))throw new Exception("Unqualified scope concealed unknown state.");
   await view.SelectResourceAsync(new(snapshot.IndexContentId,9161));
   ((TextBox)view.FindName("Search")).Text="no-such-loose-archive-row-qa";
   if(((Button)roles.FindName("FindSelected")).IsEnabled)throw new Exception("Raw list clear retained stale selected clip lookup.");
   await view.SelectResourceAsync(new(snapshot.IndexContentId,9161));await roles.LoadSelectedClipAsync();
   if(roles.VisibleRows.Count!=24||roles.VisibleRows.Any(r=>r.ClipOrdinal!=9161)||!roles.StatusText.Contains("bounded",StringComparison.OrdinalIgnoreCase))throw new Exception("Actual selected clip reverse search failed.");
   using(var cancel=new CancellationTokenSource()){cancel.CancelAfter(10);await roles.LoadBulkAsync(cancel.Token);if(roles.CurrentCinematicIndex is not null||roles.IsBulkMode)throw new Exception("Cancelled bulk index was partially published.");}
   var watch=System.Diagnostics.Stopwatch.StartNew();await roles.LoadBulkAsync();
   var cinematic=roles.CurrentCinematicIndex??throw new Exception("Cinematic bulk index unavailable: "+roles.StatusText);
   Console.WriteLine($"Actual cinematic index {cinematic.VisitedScripts}/{cinematic.Scope.Candidates.Count} in {watch.Elapsed.TotalSeconds:F2}s: {cinematic.Rows.Count} actions, {cinematic.KnownRoleRows} named role rows, {cinematic.FramedClipRows} framed exact refs/{cinematic.DistinctExactClips} unique clips; retained budget {budget.UsedBytes:N0}.");
   if(!cinematic.CompleteCandidateScope||cinematic.Scope.ScriptRoots!=5479||cinematic.Scope.Candidates.Count!=4721||cinematic.Scope.TypedClipIds!=19188||cinematic.QualifiedScripts!=4276||
      cinematic.Rows.Count!=149553||cinematic.KnownRoleRows!=149487||cinematic.ExactClipRows!=149547||cinematic.FramedClipRows!=149547||
      cinematic.DistinctExactClips!=16876||cinematic.RejectedActions!=927||cinematic.ScriptBytesRead!=352448045||cinematic.ClipHeaderBytesRead!=4320256)
    throw new Exception("Actual complete cinematic candidate coverage changed.");
   if(!roles.IsBulkMode||roles.BulkMatchingCount!=149553||roles.VisibleBulkRows.Count!=MovieActorRoleView.BulkPageSize||grid.CanUserSortColumns)throw new Exception("Bulk page did not bound actual rows or global sort.");
   var firstPage=roles.VisibleBulkRows[0].Evidence;grid.SelectedItem=roles.VisibleBulkRows[0];roles.ChangeBulkPage(1);
   if(roles.BulkPage!=1||roles.VisibleBulkRows[0].Evidence==firstPage||roles.SelectedClipIdentity is not null)throw new Exception("Pagination retained stale selection.");
   roles.SelectBulkSort(1,true);
   if(roles.VisibleBulkRows[0].ActionName!=cinematic.Rows.Select(a=>a.StoredActionName).OrderByDescending(n=>n,StringComparer.OrdinalIgnoreCase).First())throw new Exception("Global stored-action sort is only page-local.");
   roles.Filter="X0101X_WELCOME_SWAT_CT_X01SWATGUN12_WAITCYC02";
   if(roles.BulkMatchingCount==0||roles.VisibleBulkRows.Any(r=>!r.ActionName.Contains(roles.Filter,StringComparison.OrdinalIgnoreCase))||
      !roles.VisibleBulkRows.Any(r=>r.Evidence.Clip?.Ordinal==9188&&r.RoleName.Contains("SwatGun",StringComparison.OrdinalIgnoreCase)))
    throw new Exception("Exact named prop-role action/clip search failed.");
   var gun=roles.VisibleBulkRows.First(r=>r.Evidence.Clip?.Ordinal==9188&&r.RoleName.Contains("SwatGun",StringComparison.OrdinalIgnoreCase));grid.SelectedItem=gun;
   var pdata=((TextBox)roles.FindName("RoleProvenance")).Text;
   if(!pdata.Contains("not original clip filename")||!pdata.Contains("ParentEntity")||!pdata.Contains(gun.Evidence.ActionSha256)||gun.Evidence.CharacterModelIdentityVerified||!pdata.Contains("No actual character/prop model"))throw new Exception("Exact full alias/action provenance and unknown prop model distinction missing.");
   await roles.OpenSelectedClipAsync();if(view.SelectedIdentity!=new ResourceIdentity(snapshot.IndexContentId,9188)||view.CurrentDocument?.Value is null)throw new Exception("Bulk exact clip navigation failed.");
   roles.Filter="";roles.SelectBulkEvidence(7);
   if(roles.BulkMatchingCount<115)throw new Exception("Stored item/catalog relationships are not available in cinematic browser.");
   roles.Filter="Broom";
   if(!roles.VisibleBulkRows.Any(r=>r.ScriptOrdinal==129357&&r.ClipOrdinal==33627&&r.Character.Contains("Broom")))throw new Exception("Exact stored Broom action and catalog are not exposed.");
   var stored=cinematic.Rows.SelectMany(r=>r.StoredItems.Select(i=>(Row:r,Item:i))).ToArray();
   var catalogs=stored.GroupBy(x=>x.Item.Model.Catalog.Ordinal).Select(g=>g.First().Item.Model).ToArray();
   Console.WriteLine($"STORED item links {stored.Length}, unique catalogs {catalogs.Length}, exact clips {stored.Select(x=>x.Row.Clip).Distinct().Count()}, distinct scripts {stored.Select(x=>x.Row.Script).Distinct().Count()}, item clip bytes {cinematic.ItemClipBytesRead}, source metadata {catalogs.Count(m=>m.MetadataQualified)}/{catalogs.Length}.");
   foreach(var m in catalogs)Console.WriteLine($"CATALOG {m.Catalog.Ordinal}: container {m.Container?.Ordinal}, node {m.NodeCount}, skeleton {m.SkeletonCount}, nodearray {m.NodeArrayCount}, mesh {m.MeshDataCount}, {m.Diagnostic}");
   Console.WriteLine($"ITEM TRACKS {stored.Count(x=>x.Item.Tracks.TrackCount is not null)} links with tables, {stored.Count(x=>x.Item.MatchingTrackNodes.Count>0)} links with unique nonroot node word correspondence.");
   if(stored.Length!=115||catalogs.Length!=15||catalogs.Any(m=>!m.MetadataQualified||m.SkeletonCount!=0||m.NodeArrayCount!=0||m.MeshDataCount<=0)||stored.Any(x=>x.Item.PlaybackQualified)||stored.Any(x=>!x.Row.ClipFrame.Qualified)||stored.Count(x=>x.Item.MatchingTrackNodes.Count>0)!=73||stored.Select(x=>x.Row.Clip).Distinct().Count()!=74||stored.Select(x=>x.Row.Script).Distinct().Count()!=58)throw new Exception("Stored relation lost or promoted to unsupported playback.");
   var broom=stored.Single(x=>x.Row.Script.Ordinal==129357&&x.Row.ActionStart==731);
   if(broom.Item.Target.CatalogId!=1598||broom.Item.Target.ObjectGuid!=0xEA0DF6290D717B7E||broom.Row.Clip?.Ordinal!=33627||broom.Item.Target.Kind!=Deviant.Formats.Narrative.MovieStoredObjectTargetKind.Fallback||
      broom.Item.Model.Container?.Ordinal!=33237||broom.Item.Model.NodeCount!=5||broom.Item.Model.SkeletonCount!=0||broom.Item.Tracks.TrackCount!=2||broom.Item.MatchingTrackNodes.Single().Identity.MemberPath!="dc-object/14/2002/316619")
    throw new Exception("Exact real Broom catalog, standalone model and 2-track clip correspondence changed.");
   foreach(var label in new[]{"Bowl","localBall","Apple1","Apple2","Apple3"})
   {
    roles.Filter=label;if(!roles.VisibleBulkRows.Any(r=>r.Evidence.StoredItems.Any(i=>i.Target.StoredObjectLabel==label)))throw new Exception("Exact item search missed "+label);
   }
   roles.Filter="Broom";grid.SelectedItem=roles.VisibleBulkRows.First(r=>r.ScriptOrdinal==129357&&r.ActionOffset==731);
   if(!((TextBox)roles.FindName("RoleProvenance")).Text.Contains("not observed runtime selection")||!((TextBox)roles.FindName("RoleProvenance")).Text.Contains("Standalone object hierarchy"))throw new Exception("Stored vs runtime/model playback distinction absent");
   var previewButton=(Button)roles.FindName("PreviewStoredItem");
   if(!previewButton.IsEnabled)throw new Exception("Validated candidate Broom not actionable.");
   long retainedBeforeItem=budget.UsedBytes;
   using(var cancelled=new CancellationTokenSource())
   {
    cancelled.Cancel();try{using var no=await roles.OpenSelectedRigidItemAsync(cancelled.Token);throw new Exception("Rigid selection cancellation ignored.");}catch(OperationCanceledException){}
   }
   if(roles.IsProcessing||!previewButton.IsEnabled)throw new Exception("Cancelled rigid item retained processing or disabled valid selection.");
   var rigid=await roles.OpenSelectedRigidItemAsync();
   using(var preview=new RigidItemPreviewWindow(rigid))
   {
    if(preview.MeshCount==0||preview.CurrentWorld.Count!=5||Math.Abs(preview.CurrentWorld[0].M41-126.11271)>0.0001)
        throw new Exception("Actual hidden rigid window did not show source root pose.");
    var first=preview.CurrentWorld[0];preview.SetTime(rigid.Duration/2);var mid=preview.CurrentWorld[0];
    if(first==mid||Math.Abs(mid.M41-126.29595)>0.02)throw new Exception("Actual rigid preview scrub did not update source transform.");
    static IEnumerable<DependencyObject> Children(DependencyObject root)
    {
        yield return root;
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach(var nested in Children(child))yield return nested;
    }
    var playButton=Children(preview).OfType<Button>().Single(x=>Equals(x.Content,"Play"));
    preview.SetTime(0);playButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    await Task.Delay(220);if(preview.Position<=0||!Equals(playButton.Content,"Pause"))throw new Exception("Rigid timer playback did not advance.");
    playButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var stopped=preview.Position;
    await Task.Delay(120);if(preview.Position!=stopped)throw new Exception("Pause did not stop rigid timer.");
    var uiExport=Path.Combine(Path.GetTempPath(),"DeviantRigidBroomUi-"+Guid.NewGuid().ToString("N")+".fbx");
    try
    {
        using(var cancelExport=new CancellationTokenSource())
        {
            cancelExport.Cancel();if(await preview.ExportToAsync(uiExport,cancelExport.Token)||File.Exists(uiExport)||preview.IsProcessing)
                throw new Exception("Cancelled rigid FBX produced a file or retained processing.");
        }
        var busy=new List<bool>();preview.ProcessingChanged+=(_,_)=>busy.Add(preview.IsProcessing);
        if(!await preview.ExportToAsync(uiExport)||new FileInfo(uiExport).Length<1000||preview.IsProcessing||!busy.SequenceEqual(new[]{true,false}))
            throw new Exception("Actual window FBX export or processing lifecycle failed.");
    }
    finally{if(File.Exists(uiExport))File.Delete(uiExport);}
    preview.SetTime(rigid.Duration/2);
    if(args.Length>2&&preview.Content is FrameworkElement client)
    {
        client.Measure(new Size(1000,650));client.Arrange(new Rect(0,0,1000,650));client.UpdateLayout();
        await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Render);
        var image=new RenderTargetBitmap(1000,650,96,96,PixelFormats.Pbgra32);image.Render(client);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var file=File.Create(args[2]);encoder.Save(file);
    }
   }
   if(budget.UsedBytes!=retainedBeforeItem||roles.IsProcessing)throw new Exception("Rigid item preview leaked memory or workspace busy state.");
   var unsupported=stored.First(x=>!NativeRigidItemAnimationSession.CanAttempt(x.Item)).Row;
   roles.Filter=unsupported.StoredActionName??unsupported.RawClip.Id.ToString();grid.SelectedItem=roles.VisibleBulkRows.First(r=>ReferenceEquals(r.Evidence,unsupported));
   if(previewButton.IsEnabled)throw new Exception("Unsupported rigid track correspondence became actionable.");
   roles.Filter="Broom";grid.SelectedItem=roles.VisibleBulkRows.First(r=>r.ScriptOrdinal==129357&&r.ActionOffset==731);
   await roles.OpenSelectedClipAsync();if(view.SelectedIdentity!=new ResourceIdentity(snapshot.IndexContentId,33627)||view.CurrentDocument?.Value is null)throw new Exception("Exact Broom clip navigation failed.");
   roles.Filter="";roles.SelectBulkEvidence(8);if(roles.VisibleBulkRows.Any(r=>!r.Evidence.StoredItems.Any(i=>i.Target.Kind==Deviant.Formats.Narrative.MovieStoredObjectTargetKind.Fallback)))throw new Exception("Fallback filter mixed categories.");
   roles.SelectBulkEvidence(9);if(roles.VisibleBulkRows.Any(r=>!r.Evidence.StoredItems.Any(i=>i.Target.Kind==Deviant.Formats.Narrative.MovieStoredObjectTargetKind.Direct)))throw new Exception("Direct filter mixed categories.");
   roles.Filter="";roles.SelectBulkEvidence(2);if(roles.BulkMatchingCount!=66||roles.VisibleBulkRows.Any(r=>r.Evidence.PrimaryRole is not null))throw new Exception("Unknown role filter hid unresolved actions.");
   roles.SelectBulkEvidence(4);if(roles.BulkMatchingCount!=6||roles.VisibleBulkRows.Any(r=>r.Evidence.ClipFrame.Qualified))throw new Exception("Unknown clip framing filter hid unresolved actions.");
   var observations=cinematic.Rows.SelectMany(r=>cinematic.ObservedStarts(r)).ToArray();
   var unique=observations.Where(o=>o.UniqueInPriorDependencyScope).Select(o=>o.ObservationOrdinal).Distinct().Count();
   var ambiguous=observations.Where(o=>!o.UniqueInPriorDependencyScope).Select(o=>o.ObservationOrdinal).Distinct().Count();
   Console.WriteLine($"Independent runtime start observation matches: {unique} unique in prior scope, {ambiguous} ambiguous; {observations.Length} source candidates.");
   if(unique!=11||ambiguous!=7)throw new Exception("Independent scoped runtime evidence lost or conflated.");
   roles.SelectBulkEvidence(5);if(roles.BulkMatchingCount==0||roles.VisibleBulkRows.Any(r=>!r.Starts.Any(o=>o.UniqueInPriorDependencyScope)))throw new Exception("Observed scoped source filter incorrect.");
   var observed=roles.VisibleBulkRows.First().Evidence;
   if(cinematic.ObservedStarts(observed with{ActionSha256=new string('f',64)}).Count!=0||
      cinematic.ObservedStarts(observed with{Keys=observed.Keys with{ParentEntity=1}}).Count!=0||
      MovieCinematicObservedEvidence.Match(cinematic.Revision,"foreign",observed).Count!=0)throw new Exception("Foreign action, full key or dependency evidence matched.");
   roles.SelectBulkEvidence(6);if(roles.BulkMatchingCount<7||roles.VisibleBulkRows.Any(r=>!r.Starts.Any(o=>!o.UniqueInPriorDependencyScope)))throw new Exception("Repeated observed candidates incorrectly resolved.");
   roles.SelectBulkEvidence(0);roles.Filter="no-such-cinematic-action-qa";if(roles.BulkMatchingCount!=0||roles.VisibleBulkRows.Count!=0||roles.SelectedClipIdentity is not null)throw new Exception("No-match bulk filter retained stale source.");
   await roles.LoadScriptsAsync([9187]);if(roles.IsBulkMode||roles.VisibleRows.Count!=2||roles.CurrentCinematicIndex!=cinematic)throw new Exception("Existing scoped inspector lost when switching from cinematic index.");
   await roles.LoadBulkAsync();if(!ReferenceEquals(roles.CurrentCinematicIndex,cinematic)||!roles.IsBulkMode||roles.BulkMatchingCount!=149553)throw new Exception("Same archive revision bulk cache not reused.");
   await view.ClearAsync();if(roles.VisibleRows.Count!=0||roles.VisibleBulkRows.Count!=0||roles.CurrentCinematicIndex is not null||budget.UsedBytes!=0)throw new Exception("Workspace clear retained role data or budget.");await view.DisposeAsync();
   Console.WriteLine("Actual hidden WPF script-role/cinematic/rigid-item checks passed.");exit=0;
  }catch(Exception ex){Console.Error.WriteLine(ex);}finally{app.Shutdown(exit);}});app.Run();Environment.ExitCode=exit;
 }
}
