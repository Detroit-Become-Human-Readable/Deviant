using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Scenes;

internal static class NativePivotTranslationChecks
{
    internal static void RunFixtures()
    {
        var owner=new ResourceIdentity(new string('a',64),1);
        var revision=new SourceRevision(owner.IndexContentId,new string('b',64));
        var member=owner with{MemberPath="dc-object/1/2002/2"};
        var parentBasis=new Matrix4x4(0,0,-1,0,0,1,0,0,1,0,0,0,2,1,3,1);
        var childBasis=new Matrix4x4(0,2,0,0,-3,0,0,0,0,0,4,0,1,2,3,1);
        var pivot=new Vector3(.3f,.4f,.5f);var delta=new Vector3(.4f,.3f,.2f);
        var root=Node(8,Vector3.Zero,parentBasis,null,2,-1);
        byte[] Make(uint flags,Vector3 p,Matrix4x4 basis,int attachment=-1)=>Node(flags,p,basis,1,null,attachment);
        DetachedNodeTranslationCandidate Write(byte[] child)
        {
            byte[] stored=Container(root,child);
            return DetachedNodeTranslationWriter.Translate(stored,owner,revision,new("fixture.dat",0,stored.Length,Hash(stored)),4,member,Hash(child),delta);
        }
        var result=Write(Make(268435465,pivot,childBasis));
        var before=result.OriginalHierarchy.Nodes.Single(n=>n.Identity==member);
        var after=result.RebuiltHierarchy.Nodes.Single(n=>n.Identity==member);
        Need(SceneTransformMath.TryRead(before.LocalTransform!,out var local)&SceneTransformMath.TryRead(after.LocalTransform!,out var changed)&
            SceneTransformMath.TryRead(after.Record.StoredLocalTransform,out var raw)&
            SceneTransformMath.TryRead(before.WorldTransform!,out var w0)&SceneTransformMath.TryRead(after.WorldTransform!,out var w1),
            "Pivot fixture transform unavailable.");
        // Independent scalar expected: p*B=(-1.2,.6,2), basis row lengths=(2,3,4).
        Near(local.Translation,new(1.9f,2.2f,3),"Native pivot correction formula differs.");
        Near(raw.Translation,childBasis.Translation+delta,"Serialized local translation used corrected position.");
        Near(changed.Translation-local.Translation,delta,"Pivot-corrected translation differs.");
        Near(w1.Translation-w0.Translation,new(.2f,.3f,-.4f),"Rotated parent delta differs.");
        Need(after.Record.Flags==before.Record.Flags&&after.Record.Pivot==pivot&&
            after.Record.StoredWorldTransform.Elements.SequenceEqual(before.Record.StoredWorldTransform.Elements),
            "Pivot or world-cache data changed.");
        // A real source can retain a pivot even with the native pivot bit off.
        var ignored=Write(Make(268435464,pivot,childBasis));
        var inactive=ignored.RebuiltHierarchy.Nodes.Single(n=>n.Identity==member);
        Need(SceneTransformMath.TryRead(inactive.LocalTransform!,out var inactiveLocal)&&inactive.Record.Pivot==pivot,
            "Inactive pivot was discarded.");
        Near(inactiveLocal.Translation,childBasis.Translation+delta,"Disabled pivot changed local position.");
        Reject(()=>Write(Make(268435467,pivot,childBasis)));
        Reject(()=>Write(Make(9,pivot,childBasis,0)));
        Reject(()=>Write(Make(9,new(float.NaN,0,0),childBasis)));
        var degenerate=childBasis;degenerate.M12=0;
        Reject(()=>Write(Make(9,pivot,degenerate)));
        Console.WriteLine("PASS pivot NODE synthetic: rotated/nonuniform basis, raw xyz, parent-world delta, exact pivot/cache, incompatible flags/attachment/degenerate basis refused.");
    }

    internal static async Task RunActualAsync(string index,string firstRecipe,string secondRecipe,string outputDir)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));var token=timeout.Token;
        var snapshot=await new ArchiveReader().OpenAsync(index,cancellationToken:token);
        Need(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unexpected source archive.");
        var budget=new AssetMemoryBudget(768L<<20);
        var records=0;var pivotRecords=0;var qualified=0;var adjusted=0;
        foreach(long ordinal in new long[]{1619,39059,28215,39255,234130,111405,137158,137178})
        {
            using var lease=await NativeContainerLease.OpenAsync(snapshot,new(snapshot.IndexContentId,ordinal),budget,token);
            foreach(var frame in lease.Directory.Objects.Where(f=>f.NativeType==2002))
            {
                var node=new NodeRecordReader().Read(frame,lease.Revision,lease.SourceExtents,token:token).Value;
                if(node==null)continue;records++;
                if(node.Pivot==Vector3.Zero)continue;pivotRecords++;
                if(node.Flags is not (9 or 268435465)||node.ParentAttachmentIndex!=-1||
                    !SceneTransformMath.TryRead(node.StoredLocalTransform,out var raw)||!SceneTransformMath.TryGetLocal(node,out var local))continue;
                qualified++;
                if(local.Translation!=raw.Translation)adjusted++;
                Console.WriteLine($"PIVOT {ordinal}/{frame.NativeId} flags={node.Flags} pivot={node.Pivot} raw={raw.Translation} corrected={local.Translation} stored-world-cache-not-ground-truth");
            }
            lease.EnsureUnchanged();
        }
        Need(pivotRecords>=2&&qualified>=2,"Insufficient actual nonzero-pivot source evidence.");
        Console.WriteLine($"ACTUAL NODE audit: {records} exact records; {pivotRecords} nonzero pivots; {qualified} selected flag/attachment, {adjusted} nontrivial correction.");
        var output=Path.GetFullPath(outputDir);var parent=Directory.GetParent(output);
        string relative=Path.GetRelativePath(snapshot.SourceRoot,output);
        Need(parent!=null&&parent.Exists&&!Directory.Exists(output)&&!File.Exists(output)&&
            (Path.IsPathRooted(relative)||relative==".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)),
            "Choose new output outside installed game.");
        for(var d=parent;d!=null;d=d.Parent)Need((d.Attributes&FileAttributes.ReparsePoint)==0,"Redirected output directory.");
        Directory.CreateDirectory(output);
        foreach(var recipePath in new[]{firstRecipe,secondRecipe})
        {
            byte[] actualWire=await File.ReadAllBytesAsync(recipePath,token);
            using var recipe=NativeRigidMeshRecipe.Read(actualWire,budget,token);
            var expectedId=recipe.Receipt.NativeMeshId;var delta=new Vector3(.4f,.3f,.2f);
            var original=await recipe.ReplayArchiveAsync(snapshot,budget,token);
            var before=NativeRigidPlacementProjection.InspectCandidate(original,token);
            using var source=await NativeContainerLease.OpenAsync(snapshot,new(snapshot.IndexContentId,recipe.Receipt.ContainerOrdinal),budget,token);
            var node=source.Directory.Objects.Single(f=>f.Identity==before.Node);
            var record=new NodeRecordReader().Read(node,source.Revision,source.SourceExtents,token:token).Value!;
            Need(record.Pivot!=Vector3.Zero&&record.Flags==268435465&&record.ParentAttachmentIndex==-1,"Pinned receipt has unexpected pivot profile.");
            byte[] placedWire=await recipe.WithPlacementAsync(snapshot,delta,budget,token);
            using var placed=NativeRigidMeshRecipe.Read(placedWire,budget,token);
            var moved=await placed.ReplayArchiveAsync(snapshot,budget,token);
            var after=NativeRigidPlacementProjection.InspectCandidate(moved,token);
            var manual=DetachedNodeTranslationWriter.Translate(original.StoredBytes.Span,source.Directory.Identity,source.Revision,
                source.StoredSource.Extent with{Length=original.StoredBytes.Length,PayloadSha256=original.StoredSha256},
                (uint)original.AlternativeSize,before.Node,Hash(node.RawPayload.Span),delta,token);
            Need(manual.StoredSha256==moved.StoredSha256&&after.Node==before.Node&&
                moved.Mesh.GpuPackageBytes.Span.SequenceEqual(original.Mesh.GpuPackageBytes.Span),"Portable pivot replay differs.");
            var origNode=manual.OriginalHierarchy.Nodes.Single(n=>n.Identity==before.Node);
            var afterNode=manual.RebuiltHierarchy.Nodes.Single(n=>n.Identity==before.Node);
            Need(SceneTransformMath.TryRead(origNode.Record.StoredLocalTransform,out var r0)&
                SceneTransformMath.TryRead(afterNode.Record.StoredLocalTransform,out var r1),"Raw pivot matrix missing.");
            Near(r1.Translation-r0.Translation,delta,"Actual raw xyz delta differs.");
            Near(after.Local.Translation-before.Local.Translation,delta,"Actual corrected local delta differs.");
            Need(origNode.Record.Pivot==afterNode.Record.Pivot&&origNode.Record.Flags==afterNode.Record.Flags&&
                origNode.Record.StoredWorldTransform.Elements.SequenceEqual(afterNode.Record.StoredWorldTransform.Elements),"Actual pivot/cache changed.");
            var reset=await placed.WithPlacementAsync(snapshot,Vector3.Zero,budget,token);
            Need(reset.AsSpan().SequenceEqual(actualWire),"Reset lost exact original recipe.");
            var bundle=await NativeRigidArchivePreview.CreateAsync(snapshot,placed,budget,token);
            Need(bundle.ContainerSha256==moved.StoredSha256&&!bundle.CanRegisterLive,"Placed pivot archive differs.");
            var dir=Path.Combine(output,expectedId.ToString());Directory.CreateDirectory(dir);
            foreach(var (name,bytes) in new[]{("preview.idx",bundle.Index),("preview.dat",bundle.Volume),("preview.dep",bundle.Dependencies),("placed.dmsh", (ReadOnlyMemory<byte>)placedWire)})
                using(var f=new FileStream(Path.Combine(dir,name),FileMode.CreateNew,FileAccess.Write,FileShare.None)){f.Write(bytes.Span);f.Flush(true);}
            var cold=await new ArchiveReader().OpenAsync(Path.Combine(dir,"preview.idx"),cancellationToken:token);
            using(var opened=await NativeContainerLease.OpenAsync(cold,new(cold.IndexContentId,1),budget,token))
            {
                var mesh=opened.Directory.Objects.Single(f=>f.NativeType==2130&&f.NativeId==expectedId);
                var evidence=NativeRigidPlacementProjection.Inspect(opened.Directory,mesh.Identity,0,moved.Mesh.Geometry.Primitives.Single().Bounds!,opened.SourceExtents,token);
                Need(evidence.CatalogWorld==after.CatalogWorld&&evidence.WorldBounds==after.WorldBounds,"Cold placement differs.");
                opened.EnsureUnchanged();
            }
            source.EnsureUnchanged();
            Console.WriteLine($"PASS ACTUAL PIVOT {expectedId}: node {after.Node.MemberPath}, local {before.Local.Translation} -> {after.Local.Translation}, world {before.CatalogWorld.Translation} -> {after.CatalogWorld.Translation}; exact reset/native replay {moved.StoredSha256}; idx={bundle.IndexSha256}.");
        }
        Need(budget.UsedBytes==0,"Actual pivot audit leaked budget.");
    }

    internal static async Task DiscoverActualAsync(string index)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(index,cancellationToken:token);
        Need(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unexpected archive.");
        var budget=new AssetMemoryBudget(512L<<20);
        var pool=snapshot.Records.Where(r=>r.Type==29&&r.Validity==ResourceValidity.Valid&&r.StoredSize is >=32 and <=1048576&&r.AlternativeSize<=1048576).ToArray();
        int attempted=0,parsed=0,nodes=0,pivots=0,nontrivial=0,proven=0;var profiles=new Dictionary<(uint Flags,int Attachment,bool Corrected),int>();var successes=new Dictionary<uint,int>();
        foreach(var entry in Enumerable.Range(0,384).Select(i=>pool[i*(pool.Length-1)/383]))
        {
            token.ThrowIfCancellationRequested();attempted++;
            try
            {
                using var lease=await NativeContainerLease.OpenAsync(snapshot,new(snapshot.IndexContentId,entry.Ordinal),budget,token);
                parsed++;
                foreach(var frame in lease.Directory.Objects.Where(f=>f.NativeType==2002))
                {
                    var node=new NodeRecordReader().Read(frame,lease.Revision,lease.SourceExtents,token:token).Value;
                    if(node==null)continue;nodes++;
                    if(node.Pivot==Vector3.Zero)continue;pivots++;
                    bool adjusted=SceneTransformMath.TryRead(node.StoredLocalTransform,out var rawProfile)&&SceneTransformMath.TryGetLocal(node,out var correctedProfile)&&(correctedProfile.Translation-rawProfile.Translation).Length()>.0001f;
                    var profile=(node.Flags,node.ParentAttachmentIndex,adjusted);profiles[profile]=profiles.GetValueOrDefault(profile)+1;
                    if(node.Flags is not (8 or 9 or 268435464 or 268435465)||node.ParentAttachmentIndex!=-1||
                        !SceneTransformMath.TryRead(node.StoredLocalTransform,out var raw)||
                        !SceneTransformMath.TryGetLocal(node,out var local))continue;
                    if((local.Translation-raw.Translation).Length()>=.0001f)nontrivial++;
                    if(successes.GetValueOrDefault(node.Flags)>=3)continue;
                    try
                    {
                        var delta=new Vector3(.125f,-.25f,.5f);
                        var moved=DetachedNodeTranslationWriter.Translate(lease.StoredSource.OriginalBytes.Span,lease.Directory.Identity,lease.Revision,
                            lease.StoredSource.Extent,entry.AlternativeSize,frame.Identity,Hash(frame.RawPayload.Span),delta,token);
                        var original=moved.OriginalHierarchy.Nodes.Single(n=>n.Identity==frame.Identity);
                        var changed=moved.RebuiltHierarchy.Nodes.Single(n=>n.Identity==frame.Identity);
                        Need(SceneTransformMath.TryRead(original.Record.StoredLocalTransform,out var r0)&
                            SceneTransformMath.TryRead(changed.Record.StoredLocalTransform,out var r1)&
                            SceneTransformMath.TryRead(original.LocalTransform!,out var t0)&
                            SceneTransformMath.TryRead(changed.LocalTransform!,out var t1),"Cohort transform unavailable.");
                        Near(r1.Translation-r0.Translation,delta,"Cohort raw delta differs.");
                        Near(t1.Translation-t0.Translation,delta,"Cohort pivot delta differs.");
                        Need(changed.Record.Pivot==original.Record.Pivot&&changed.Record.StoredWorldTransform.Elements.SequenceEqual(original.Record.StoredWorldTransform.Elements),"Cohort pivot/cache differs.");
                        Console.WriteLine($"PROVEN ACTUAL PIVOT PROFILE {entry.Ordinal}/{frame.NativeId} flags={node.Flags} pivot={node.Pivot} correction={local.Translation-raw.Translation} delta={delta}");
                        proven++;successes[node.Flags]=successes.GetValueOrDefault(node.Flags)+1;
                    }
                    catch(InvalidDataException error){Console.WriteLine($"UNQUALIFIED ACTUAL PIVOT {entry.Ordinal}/{frame.NativeId}: {error.Message}");}
                }
                lease.EnsureUnchanged();
            }
            catch(InvalidDataException){}
        }
        foreach(var pair in profiles.OrderByDescending(x=>x.Value).Take(25))Console.WriteLine($"PROFILE flags={pair.Key.Flags} attachment={pair.Key.Attachment} corrected={pair.Key.Corrected}: {pair.Value}");
        Need(budget.UsedBytes==0,"Cohort budget leaked.");
        Need(successes.GetValueOrDefault(268435464u)>=1&&successes.GetValueOrDefault(268435465u)>=1,"Missing actual enabled/disabled pivot profile translation.");
        Console.WriteLine($"SOURCE COHORT: {attempted} attempted, {parsed} native containers, {nodes} NODEs, {pivots} nonzero pivots, {nontrivial} qualifying nontrivial corrections, {proven} successfully translated detached.");
    }
    private static byte[] Node(uint flags,Vector3 pivot,Matrix4x4 matrix,uint? parent,uint? child,int attachment)
    {
        byte[] b=new byte[196];Word(b,0,1);"NODE    "u8.CopyTo(b.AsSpan(4));Word(b,12,5);Word(b,16,flags);
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(20),pivot.X);BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(24),pivot.Y);
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(28),pivot.Z);
        var local=SceneTransformMath.ToSource(matrix).Elements;var world=SceneTransformMath.ToSource(Matrix4x4.Identity).Elements;
        for(int i=0;i<16;i++){BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(32+i*4),local[15-i]);BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(96+i*4),world[15-i]);}
        if(parent is {} p){Word(b,160,2002);Word(b,164,p);}Word(b,168,unchecked((uint)attachment));
        if(child is {} c){Word(b,172,2002);Word(b,176,c);}return b;
    }
    private static byte[] Container(byte[] root,byte[] child)
    {
        byte[] suffix=[10,20,30,40],prefix=new byte[24+16+16+2*(13+196)];
        "DC_INFO "u8.CopyTo(prefix);Word(prefix,8,3);Word(prefix,12,24);Word(prefix,20,2);
        Word(prefix,24,2002);Word(prefix,28,1);Word(prefix,32,2002);Word(prefix,36,2);
        "DC_DATA "u8.CopyTo(prefix.AsSpan(40));Word(prefix,48,23);Word(prefix,52,(uint)(prefix.Length-56+suffix.Length));
        Word(prefix,56,196);root.CopyTo(prefix,69);Word(prefix,265,196);child.CopyTo(prefix,278);
        using var compressed=new MemoryStream();using(var z=new ZLibStream(compressed,CompressionLevel.Optimal,true))z.Write(prefix);
        byte[] body=compressed.ToArray(),stored=new byte[32+body.Length+suffix.Length];
        "segs"u8.CopyTo(stored);BinaryPrimitives.WriteUInt16LittleEndian(stored.AsSpan(4),1);BinaryPrimitives.WriteUInt16LittleEndian(stored.AsSpan(6),1);
        Word(stored,8,(uint)prefix.Length);Word(stored,12,(uint)body.Length);BinaryPrimitives.WriteUInt16LittleEndian(stored.AsSpan(16),(ushort)body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(stored.AsSpan(18),(ushort)prefix.Length);Word(stored,20,1);body.CopyTo(stored,32);suffix.CopyTo(stored,32+body.Length);return stored;
    }
    private static void Word(byte[] b,int at,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at),v);
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    private static void Near(Vector3 a,Vector3 b,string m)=>Need((a-b).Length()<.0001f,m+" "+a+" != "+b);
    private static void Reject(Action action){try{action();throw new Exception("Invalid pivot accepted.");}catch(InvalidDataException){}}
    private static void Need(bool c,string reason){if(!c)throw new InvalidDataException(reason);}
}
