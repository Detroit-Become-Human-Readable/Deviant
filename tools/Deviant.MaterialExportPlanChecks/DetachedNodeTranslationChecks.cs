using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Containers;
using Deviant.Formats.Scenes;

internal static class DetachedNodeTranslationChecks
{
    private static void Need(bool value,string message){if(!value)throw new InvalidDataException(message);}
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Reject(Action action){try{action();}catch(InvalidDataException){return;}throw new Exception("Unqualified translation accepted.");}

    internal static void RunFixtures()
    {
        var id=new ResourceIdentity(new string('a',64),1);
        var rev=new SourceRevision(id.IndexContentId,new string('b',64));
        byte[] Node(uint node,uint? parent,uint? child,Matrix4x4 matrix)
        {
            var bytes=new byte[196];Word(bytes,0,1);"NODE    "u8.CopyTo(bytes.AsSpan(4));Word(bytes,12,5);Word(bytes,16,8);
            var local=SceneTransformMath.ToSource(matrix).Elements;var world=SceneTransformMath.ToSource(Matrix4x4.Identity).Elements;
            for(int i=0;i<16;i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(32+4*i),local[15-i]);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(96+4*i),world[15-i]);
            }
            if(parent is {} p){Word(bytes,160,2002);Word(bytes,164,p);}
            Word(bytes,168,uint.MaxValue);
            if(child is {} ch){Word(bytes,172,2002);Word(bytes,176,ch);}
            return bytes;
        }
        var rotation=new Matrix4x4(0,0,-1,0,0,1,0,0,1,0,0,0,2,1,3,1);
        byte[] root=Node(1,null,2,rotation);
        byte[] child=Node(2,1,null,Matrix4x4.CreateTranslation(1,0,0));
        byte[] suffix=[10,20,30,40];
        var prefix=new byte[24+16+16+2*(13+196)];
        "DC_INFO "u8.CopyTo(prefix);Word(prefix,8,3);Word(prefix,12,24);Word(prefix,20,2);
        Word(prefix,24,2002);Word(prefix,28,1);Word(prefix,32,2002);Word(prefix,36,2);
        "DC_DATA "u8.CopyTo(prefix.AsSpan(40));Word(prefix,48,23);Word(prefix,52,(uint)(prefix.Length-56+suffix.Length));
        Word(prefix,56,196);root.CopyTo(prefix,69);Word(prefix,265,196);child.CopyTo(prefix,278);
        using var compressed=new MemoryStream();
        using(var zlib=new ZLibStream(compressed,CompressionLevel.Optimal,true))zlib.Write(prefix);
        byte[] body=compressed.ToArray();var stored=new byte[32+body.Length+suffix.Length];
        "segs"u8.CopyTo(stored);BinaryPrimitives.WriteUInt16LittleEndian(stored.AsSpan(4),1);
        BinaryPrimitives.WriteUInt16LittleEndian(stored.AsSpan(6),1);
        Word(stored,8,(uint)prefix.Length);Word(stored,12,(uint)body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(stored.AsSpan(16),(ushort)body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(stored.AsSpan(18),(ushort)prefix.Length);
        Word(stored,20,1);body.CopyTo(stored,32);suffix.CopyTo(stored,32+body.Length);
        var source=new SourceExtent("fixture.dat",0,stored.Length,Hash(stored));
        var member=id with{MemberPath="dc-object/1/2002/2"};
        var delta=new Vector3(1,0,0);
        var result=DetachedNodeTranslationWriter.Translate(stored,id,rev,source,(uint)suffix.Length,member,Hash(child),delta);
        var original=result.OriginalHierarchy.Nodes.Single(n=>n.Identity==member);
        var moved=result.RebuiltHierarchy.Nodes.Single(n=>n.Identity==member);
        Need(SceneTransformMath.TryRead(original.WorldTransform!,out var oldWorld)&SceneTransformMath.TryRead(moved.WorldTransform!,out var newWorld),
            "Rotated fixture world evidence unavailable.");
        Need(newWorld.Translation-oldWorld.Translation==new Vector3(0,0,-1)&&
            result.RebuiltHierarchy.Nodes[0].WorldTransform!.Elements.SequenceEqual(result.OriginalHierarchy.Nodes[0].WorldTransform!.Elements)&&
            moved.Record.StoredWorldTransform.Elements.SequenceEqual(original.Record.StoredWorldTransform.Elements),
            "Parent-basis translation or unrelated root preservation failed.");
        Reject(()=>DetachedNodeTranslationWriter.Translate(stored,id,rev,source,(uint)suffix.Length,member,Hash(child),Vector3.Zero));
        Reject(()=>DetachedNodeTranslationWriter.Translate(stored,id,rev,source,(uint)suffix.Length,member,Hash(child),new(10001,0,0)));
        Reject(()=>DetachedNodeTranslationWriter.Translate(stored,id,rev,source,(uint)suffix.Length,member,new string('0',64),delta));
        try{DetachedNodeTranslationWriter.Translate(stored,id,rev,source,(uint)suffix.Length,member,Hash(child),delta,new(true));throw new Exception("Canceled translation accepted.");}
        catch(OperationCanceledException){}
        Console.WriteLine("PASS detached NODE translation: rotated parent basis, unchanged parent and stored world cache, bad/no-op/stale/cancel refusal.");
        static void Word(byte[] b,int at,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at),value);
    }

    internal static async Task RunAsync(string index,string? recipePath=null)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=deadline.Token;
        var budget=new AssetMemoryBudget(512L<<20);
        var snapshot=await new ArchiveReader().OpenAsync(index,cancellationToken:token);
        Need(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Expected pinned index.");
        foreach(var (ordinal,root,leaf) in new (long,uint,uint)[]{(1619,9279,9279),(39059,15004,15005),(137158,57387,57388)})
        {
            using var lease=await NativeContainerLease.OpenAsync(snapshot,new(snapshot.IndexContentId,ordinal),budget,token);
            var source=lease.StoredSource;var owner=lease.Directory.Identity;
            foreach(uint nodeId in new[]{root,leaf}.Distinct())
            {
                var frame=lease.Directory.Objects.Single(x=>x.NativeType==2002&&x.NativeId==nodeId);
                string hash=Hash(frame.RawPayload.Span);
                var delta=nodeId==root?new Vector3(.75f,1.25f,-.5f):new Vector3(-.25f,.5f,1.5f);
                var row=snapshot.RequireRecord(ordinal);
                var result=DetachedNodeTranslationWriter.Translate(source.OriginalBytes.Span,owner,lease.Revision,source.Extent,row.AlternativeSize,
                    frame.Identity,hash,delta,token);
                Need(result.NativeWrite=="Unsupported"&&result.NativeCompatibility=="Unverified"&&result.AlternativeSize==row.AlternativeSize&&
                    result.RebuiltHierarchy.Nodes.Count==result.OriginalHierarchy.Nodes.Count,"Detached translation receipt differs.");
                int changed=0;
                foreach(var node in result.RebuiltHierarchy.Nodes)
                {
                    var old=result.OriginalHierarchy.Nodes.Single(x=>x.Identity==node.Identity);
                    Need(SceneTransformMath.TryRead(node.WorldTransform!,out var world)&SceneTransformMath.TryRead(old.WorldTransform!,out var original),
                        "Composed transform unavailable.");
                    var desired=node.Record.NativeId==nodeId||nodeId==root?delta:Vector3.Zero;
                    Need(world.Translation-original.Translation==desired,"Unexpected descendant or unrelated placement.");
                    if(desired!=Vector3.Zero)changed++;
                    Need(node.Record.StoredWorldTransform.Elements.SequenceEqual(old.Record.StoredWorldTransform.Elements),"Stored world-cache bytes changed.");
                }
                Reject(()=>DetachedNodeTranslationWriter.Translate(source.OriginalBytes.Span,owner,lease.Revision,source.Extent,row.AlternativeSize,
                    frame.Identity,new string('0',64),delta,token));
                Reject(()=>DetachedNodeTranslationWriter.Translate(source.OriginalBytes.Span,owner,lease.Revision,source.Extent,row.AlternativeSize,
                    frame.Identity,hash,new(float.NaN,0,0),token));
                var candidateSource=source.Extent with{Length=result.StoredBytes.Length,PayloadSha256=result.StoredSha256};
                var moved=result.RebuiltHierarchy.Nodes.Single(n=>n.Identity==frame.Identity).Record;
                var reversed=DetachedNodeTranslationWriter.Translate(result.StoredBytes.Span,owner,lease.Revision,candidateSource,row.AlternativeSize,
                    frame.Identity,Hash(moved.RawPayload.Span),-delta,token);
                var seg=new SegsContainerReader().Parse(reversed.StoredBytes.Span,owner,lease.Revision,
                    candidateSource with{Length=reversed.StoredBytes.Length,PayloadSha256=reversed.StoredSha256},row.AlternativeSize,
                    new(1<<20,1<<20,16),token).Value??throw new InvalidDataException("Reversed translation parse failed.");
                Need(seg.DecodedPrefix.AsSpan().SequenceEqual(lease.Segments!.Value!.DecodedPrefix)&&
                    seg.RawSuffix.AsSpan().SequenceEqual(lease.Segments.Value.RawSuffix),"Reversed local translation did not restore exact metadata/GPU bytes.");
                Console.WriteLine($"PASS DETACHED PLACEMENT {ordinal}/{nodeId}: {changed} moved nodes, preserved identity and stored world cache, exact inverse; delta={delta}; native={result.StoredSha256}.");
            }
            lease.EnsureUnchanged();
        }
        // The actual menu scene contains nonidentity local matrices and a mixed stored-world cache
        // profile, unlike the small identity-pose prop catalogs. Do not infer runtime cache semantics.
        using(var scene=await NativeContainerLease.OpenAsync(snapshot,new(snapshot.IndexContentId,137178),budget,token))
        {
            var row=snapshot.RequireRecord(137178);
            foreach(uint nodeId in new uint[]{467727,467729,467794})
            {
                var frame=scene.Directory.Objects.Single(f=>f.NativeType==2002&&f.NativeId==nodeId);
                var delta=new Vector3(.125f,-.25f,.5f);
                var result=DetachedNodeTranslationWriter.Translate(scene.StoredSource.OriginalBytes.Span,scene.Directory.Identity,scene.Revision,
                    scene.StoredSource.Extent,row.AlternativeSize,frame.Identity,Hash(frame.RawPayload.Span),delta,token);
                var original=result.OriginalHierarchy.Nodes.Single(n=>n.Identity==frame.Identity);
                var updated=result.RebuiltHierarchy.Nodes.Single(n=>n.Identity==frame.Identity);
                Need(result.RebuiltHierarchy.Nodes.Count==16&&updated.Record.StoredWorldTransform.Elements.SequenceEqual(original.Record.StoredWorldTransform.Elements)&&
                    updated.LocalTransform!.Elements[12]!=original.LocalTransform!.Elements[12]&&
                    result.RebuiltHierarchy.Nodes.Where(n=>n.Identity!=frame.Identity).All(n=>n.WorldTransform!.Elements.SequenceEqual(
                        result.OriginalHierarchy.Nodes.Single(o=>o.Identity==n.Identity).WorldTransform!.Elements)),
                    "Actual scene leaf did not preserve unrelated placements and stored world-cache fields.");
                Console.WriteLine($"PASS ACTUAL MENU SCENE DETACHED LEAF {nodeId}: 16-node hierarchy, only selected composed pose changes; original stored world cache preserved.");
            }
            scene.EnsureUnchanged();
        }
        if(recipePath!=null)
        {
            byte[] wire=File.ReadAllBytes(recipePath);
            using var recipe=NativeRigidMeshRecipe.Read(wire,budget,token);
            Need(recipe.Receipt.Version==2&&recipe.Receipt.ContainerOrdinal==39059,"Expected menu variable recipe.");
            var mesh=await recipe.ReplayArchiveAsync(snapshot,budget,token);
            var owner=new ResourceIdentity(snapshot.IndexContentId,39059);
            using var source=await NativeContainerLease.OpenAsync(snapshot,owner,budget,token);
            var node=source.Directory.Objects.Single(f=>f.NativeType==2002&&f.NativeId==15004);
            var extent=source.StoredSource.Extent with{Length=mesh.StoredBytes.Length,PayloadSha256=mesh.StoredSha256};
            var translated=DetachedNodeTranslationWriter.Translate(mesh.StoredBytes.Span,owner,source.Revision,extent,(uint)mesh.AlternativeSize,
                node.Identity,Hash(node.RawPayload.Span),new(1,2,3),token);
            Need(translated.AlternativeSize==mesh.AlternativeSize&&translated.RebuiltHierarchy.Nodes.Count==2,
                "Combined asset/placement candidate differs.");
            foreach(var n in translated.RebuiltHierarchy.Nodes)
            {
                Need(SceneTransformMath.TryRead(n.WorldTransform!,out var world)&&world.Translation==new Vector3(1,2,3),"Combined mesh placement missing.");
            }
            var bundle=await NativeRigidArchivePreview.CreatePlacedAsync(snapshot,recipe,node.Identity,new(1,2,3),budget,token);
            Need(bundle.ContainerSha256==translated.StoredSha256&&bundle.ContainerRow.AlternativeSize==translated.AlternativeSize&&
                bundle.Volume.Span.Slice((int)bundle.ContainerRow.Offset,checked((int)bundle.ContainerRow.StoredSize)).SequenceEqual(translated.StoredBytes.Span)&&
                bundle.RetailIdCollision&&!bundle.CanRegisterLive,"Combined placed structural archive differs.");
            Console.WriteLine($"PASS COMBINED authored v2 mesh + detached native placement: {mesh.Mesh.Geometry.Primitives.Single().Positions.Count} vertices; both hierarchy nodes moved; GPU preserved; {translated.StoredSha256}.");
            source.EnsureUnchanged();
        }
        Need(budget.UsedBytes==0,"Detached placement tests leaked budget.");
    }
}
