using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;

internal static class NativeRigidBatchChecks
{
    internal static void RunFixtures()
    {
        var budget=new AssetMemoryBudget(48L<<20);
        byte[] body=new byte[28];"glTF"u8.CopyTo(body);
        var h=new string('a',64);
        var receipt=new NativeRigidMeshReceipt(2,h,0,7,1,11,20,6,h,h,h,h,h,
            Convert.ToHexStringLower(SHA256.HashData(body)));
        byte[] Child(NativeRigidMeshReceipt r,bool additive=false)
        {
            string json=JsonSerializer.Serialize(r);
            if(additive)json=json[..^1]+",\"Optional\":{\"Something\":42}}";
            byte[] m=System.Text.Encoding.UTF8.GetBytes(json),wire=new byte[80+m.Length+body.Length];
            "DMSHRCP2"u8.CopyTo(wire);wire[7]=(byte)('0'+r.Version);BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(8),m.Length);
            BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(12),body.Length);
            SHA256.HashData(m).CopyTo(wire,16);SHA256.HashData(body).CopyTo(wire,48);
            m.CopyTo(wire,80);body.CopyTo(wire,80+m.Length);return wire;
        }
        byte[] Project(params byte[][] entries)
        {
            byte[] wire=new byte[16+entries.Sum(e=>36+e.Length)];
            "DMSHPRJ1"u8.CopyTo(wire);BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(8),entries.Length);
            BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(12),wire.Length);int at=16;
            foreach(var e in entries){BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(at),e.Length);
                SHA256.HashData(e).CopyTo(wire,at+4);e.CopyTo(wire,at+36);at+=36+e.Length;}
            return wire;
        }
        void RejectRead(byte[] wire)
        {try{using var invalid=NativeRigidMeshProject.Read(wire,budget);throw new Exception("Invalid project accepted.");}catch(InvalidDataException){}}
        var a=Child(receipt);var b=Child(receipt with{NativeMeshId=21},true);
        var good=Project(b,a);
        using(var project=NativeRigidMeshProject.Read(good,budget))
            Need(project.Receipts.Select(r=>r.NativeMeshId).SequenceEqual(new uint[]{20,21})&&
                !project.CanRegisterLive&&project.NativeCompatibility=="Unverified","Valid additive project rejected.");
        var placedA=receipt with{Version=3,Placement=new(2,30,"dc-object/2/2002/30",h,1,2,3)};
        var placedB=receipt with{Version=3,NativeMeshId=21,Placement=new(2,31,"dc-object/3/2002/31",h,-1,0,0)};
        using(var project=NativeRigidMeshProject.Read(Project(Child(placedA,true),Child(placedB)),budget))
            Need(project.Receipts.All(r=>r.Placement!=null),"Qualified placed project rejected.");
        using(var project=NativeRigidMeshProject.Read(Project(Child(placedA),b),budget))
            Need(project.Receipts.Count(r=>r.Placement!=null)==1,"Mixed project rejected.");
        RejectRead(Project(Child(placedA),Child(placedB with{Placement=placedB.Placement! with{NodeId=30,NodeMemberPath="dc-object/2/2002/30"}})));
        RejectRead(Project(Child(placedA with{Placement=placedA.Placement! with{MeshRecipeVersion=1}}),b));
        RejectRead(Project(a,a));RejectRead(Project(a));
        RejectRead(Project(a,Child(receipt with{NativeMeshId=21,ContainerId=12})));
        RejectRead(Project(a,Child(receipt with{NativeMeshId=21,OriginalContainerSha256=new string('b',64)})));
        var changed=good.ToArray();changed[^1]^=1;RejectRead(changed);
        changed=good.ToArray();BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(16),int.MaxValue);RejectRead(changed);
        RejectRead(good[..^1]);RejectRead([..good,0]);
        try{using var canceled=NativeRigidMeshProject.Read(good,budget,new(true));throw new Exception("Cancellation missed.");}catch(OperationCanceledException){}
        Need(budget.UsedBytes==0,"Project parsing leaked budget.");
        Console.WriteLine("PASS portable multi-mesh project: distinct common-origin entries, additive metadata, duplicate/foreign/malformed/oversized/digest/cancel rejection.");
    }
    internal static async Task RunAsync(string sourceIndex,string firstPath,string secondPath,string outputDirectory)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token=deadline.Token;var budget=new AssetMemoryBudget(768L<<20);
        var source=await new ArchiveReader().OpenAsync(sourceIndex,cancellationToken:token);
        Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unexpected pinned archive.");
        using(var first=NativeRigidMeshRecipe.Read(await File.ReadAllBytesAsync(firstPath,token),budget,token))
        using(var second=NativeRigidMeshRecipe.Read(await File.ReadAllBytesAsync(secondPath,token),budget,token))
        {
            Need(first.Receipt.ContainerOrdinal==111405&&second.Receipt.ContainerOrdinal==111405&&
                first.Receipt.NativeMeshId==189577&&second.Receipt.NativeMeshId==194742,"Unexpected pinned recipes.");
            var one=await first.ReplayArchiveAsync(source,budget,token);
            var two=await second.ReplayArchiveAsync(source,budget,token);
            var single=await NativeRigidArchivePreview.CreateAsync(source,first,budget,token);
            var combined=await NativeRigidArchivePreview.CreateBatchAsync(source,[first,second],budget,token);
            var reverse=await NativeRigidArchivePreview.CreateBatchAsync(source,[second,first],budget,token);
            Need(combined.Index.Span.SequenceEqual(reverse.Index.Span)&&combined.Volume.Span.SequenceEqual(reverse.Volume.Span)&&
                combined.Dependencies.Span.SequenceEqual(reverse.Dependencies.Span)&&combined.Dependencies.Span.SequenceEqual(single.Dependencies.Span)&&
                combined.RetailIdCollision&&!combined.CanRegisterLive&&combined.NativeWrite=="Unsupported",
                "Batch order, dependency inventory or safety state changed.");
            byte[] firstWire=await File.ReadAllBytesAsync(firstPath,token);
            byte[] secondWire=await File.ReadAllBytesAsync(secondPath,token);
            byte[] projectWire=await NativeRigidMeshProject.CreateVerifiedAsync(source,[secondWire,firstWire],budget,token);
            // Children remain verbatim after canonical ordering, including unknown manifest extensions.
            int at=16;
            foreach(var expected in new[]{firstWire,secondWire})
            {
                Need(U32(projectWire,at)==expected.Length&&projectWire.AsSpan(at+36,expected.Length).SequenceEqual(expected),
                    "Project stripped or rewrote a child recipe.");
                at+=36+expected.Length;
            }
            using(var project=NativeRigidMeshProject.Read(projectWire,budget,token))
            {
                var replay=await project.ReplayAsync(source,budget,token);
                Need(replay.Volume.Span.SequenceEqual(combined.Volume.Span)&&replay.Dependencies.Span.SequenceEqual(combined.Dependencies.Span),
                    "Portable project replay differs.");
            }
            Need(combined.ContainerSha256!=one.StoredSha256&&combined.ContainerSha256!=two.StoredSha256,"Only one mesh was retained.");
            await Reject(()=>NativeRigidArchivePreview.CreateBatchAsync(source,[first,first],budget,token));
            await Reject(()=>NativeRigidArchivePreview.CreateBatchAsync(source,[first],budget,token));
            using(var stale=NativeRigidMeshRecipe.Read(Wire(second,second.Receipt with{OriginalMetadataSha256=new string('0',64)}),budget,token))
                await Reject(()=>NativeRigidArchivePreview.CreateBatchAsync(source,[first,stale],budget,token));
            using(var foreign=NativeRigidMeshRecipe.Read(Wire(second,second.Receipt with{ContainerOrdinal=39059}),budget,token))
                await Reject(()=>NativeRigidArchivePreview.CreateBatchAsync(source,[first,foreign],budget,token));
            try{await NativeRigidArchivePreview.CreateBatchAsync(source,[first,second],budget,new(true));throw new Exception("Cancellation missed.");}
            catch(OperationCanceledException){}

            var output=Path.GetFullPath(outputDirectory);var parent=Directory.GetParent(output);
            Need(parent!=null&&parent.Exists&&!Directory.Exists(output)&&!File.Exists(output),"Choose a new local directory.");
            string relative=Path.GetRelativePath(source.SourceRoot,output);
            Need(Path.IsPathRooted(relative)||relative==".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal),
                "Do not write into the game archive.");
            for(var d=parent;d!=null;d=d.Parent)Need((d.Attributes&FileAttributes.ReparsePoint)==0,"Redirected output directory.");
            Directory.CreateDirectory(output);
            using(var projectFile=new FileStream(Path.Combine(output,"dual-mesh.dmproj"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {projectFile.Write(projectWire);projectFile.Flush(true);}
            foreach(var (name,bytes) in new[]{("preview.idx",combined.Index),("preview.dat",combined.Volume),("preview.dep",combined.Dependencies)})
            {
                using var file=new FileStream(Path.Combine(output,name),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                file.Write(bytes.Span);file.Flush(true);
            }
            var preview=await new ArchiveReader().OpenAsync(Path.Combine(output,"preview.idx"),cancellationToken:token);
            var nativeOwner=new ResourceIdentity(preview.IndexContentId,1);
            var origOwner=new ResourceIdentity(source.IndexContentId,111405);
            using(var original=await NativeContainerLease.OpenAsync(source,origOwner,budget,token))
            using(var cold=await NativeContainerLease.OpenAsync(preview,nativeOwner,budget,token))
            {
                Need(cold.StoredSource.Extent.PayloadSha256==combined.ContainerSha256,"Cold container differs.");
                Need(cold.Directory.Objects.Count==original.Directory.Objects.Count,"Directory extent changed.");
                var originalSeg=original.Segments!.Value!;var coldSeg=cold.Segments!.Value!;
                foreach(var old in original.Directory.Objects)
                {
                    var item=cold.Directory.Objects.Single(x=>x.NativeType==old.NativeType&&x.NativeId==old.NativeId);
                    var expected=old.NativeType==2130&&old.NativeId==189577?one.Mesh:
                        old.NativeType==2130&&old.NativeId==194742?two.Mesh:null;
                    Need(item.RawPayload.Span.SequenceEqual(expected==null?old.RawPayload.Span:expected.MetadataBytes.Span),
                        "Cold payload differs from independent expected result.");
                    if(old.WrapperFlag==1&&old.NativeType is 2130 or 2133)
                    {
                        int start=(int)U32(item.RawHeader,44),length=(int)U32(item.RawHeader,36);
                        var oldBytes=originalSeg.RawSuffix.AsSpan((int)U32(old.RawHeader,44),(int)U32(old.RawHeader,36));
                        Need(coldSeg.RawSuffix.AsSpan(start,length).SequenceEqual(expected==null?oldBytes:expected.GpuPackageBytes.Span),
                            "Cold selected or unselected GPU differs.");
                        if(expected==null)
                        {
                            var wanted=old.RawHeader.ToArray();
                            BinaryPrimitives.WriteUInt32LittleEndian(wanted.AsSpan(44),(uint)start);
                            Need(item.RawHeader.AsSpan().SequenceEqual(wanted),"Untouched GPU header changed outside its offset.");
                        }
                    }
                    else Need(item.RawHeader.AsSpan().SequenceEqual(old.RawHeader),"Unselected non-GPU header changed.");
                }
                var dep=await File.ReadAllBytesAsync(Path.Combine(output,"preview.dep"),token);
                var proof=new DependencyDirectoryCorrelator().Compare(new SceneDependencyReader().Inspect(dep,preview,nativeOwner,"preview.dep",token:token),
                    new DcInfoDirectoryReader().Inspect(coldSeg.DecodedPrefix,nativeOwner,cold.Revision,[cold.StoredSource.Extent],token:token),token).Value;
                Need(proof is {SamePairMultiset:true}&&proof.Matches.Count==cold.Directory.Objects.Count&&
                    proof.Matches.All(x=>x.Cardinality==ReferenceStatus.Unique),"Cold native dependency closure differs.");
                original.EnsureUnchanged();cold.EnsureUnchanged();
            }
            var revision=new SourceRevision(preview.IndexContentId,preview.PhysicalSourceStamp);
            await using(var refs=new CatalogReferenceProvider(preview,budget))
            await using(var catalogSession=new TextureCatalogSession(preview,revision,referenceProvider:refs))
            using(var pause=catalogSession.PauseBackgroundDiscovery())
            await using(var textures=new NativeTextureSession(catalogSession))
            using(var native=await NativeContainerLease.OpenMetadataAsync(preview,nativeOwner,budget,token))
            {
                var selections=new[]{189577u,194742u}.Select(id=>new NativeModelSelection(native.Directory.Objects.Single(x=>x.NativeType==2130&&x.NativeId==id).Identity,0)).ToArray();
                using var loaded=await new NativeModelSession(textures,budget).LoadAsync(native,new(preview.IndexContentId,0),selections,token:token);
                Need(loaded.Meshes.Count==2&&loaded.Issues.Count==0&&loaded.Materials.Values.All(x=>x.PreparationComplete),"Normal model loader did not resolve both meshes/materials.");
                foreach(var (selection,expected) in selections.Zip(new[]{one.Mesh,two.Mesh}))
                {
                    var wanted=expected.Geometry.Primitives.Single();
                    var actual=loaded.Meshes.Values.Single(x=>x.Identity==selection.MeshIdentity).Geometry.Primitives.Single();
                    Need(actual.Positions.SequenceEqual(wanted.Positions)&&actual.Indices.SequenceEqual(wanted.Indices)&&
                        actual.Normals!.SequenceEqual(wanted.Normals!)&&actual.TextureCoordinates![0].SequenceEqual(wanted.TextureCoordinates![0]),
                        "Normal model browser geometry differs.");
                    Console.WriteLine($"PASS COLD BATCH {selection.MeshIdentity.MemberPath}: {actual.Positions.Count} vertices, {actual.Indices.Count/3} triangles.");
                }
                Console.WriteLine($"NORMAL MODEL LOADER: {loaded.Meshes.Count} meshes, {loaded.Materials.Count} complete materials, {loaded.Issues.Count} issues.");
            }
            Console.WriteLine($"PASS BATCH order-independent, exact original preimages and dependency table; two edits, two original GPU payloads; candidate={combined.ContainerSha256}, index={combined.IndexSha256}. Detached only.");
        }
        Need(budget.UsedBytes==0,"Batch budget leaked.");
    }
    private static byte[] Wire(NativeRigidMeshRecipe recipe,NativeRigidMeshReceipt receipt)
    {
        byte[] manifest=JsonSerializer.SerializeToUtf8Bytes(receipt);
        var body=recipe.AuthoredGlb.Span;
        byte[] wire=new byte[80+manifest.Length+body.Length];
        "DMSHRCP2"u8.CopyTo(wire);
        BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(8),manifest.Length);
        BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(12),body.Length);
        SHA256.HashData(manifest).CopyTo(wire,16);SHA256.HashData(body).CopyTo(wire,48);
        manifest.CopyTo(wire,80);body.CopyTo(wire.AsSpan(80+manifest.Length));return wire;
    }
    private static async Task Reject(Func<Task<NativeRigidArchiveBundle>> action)
    {try{await action();throw new Exception("Invalid batch accepted.");}catch(InvalidDataException){}}
    private static uint U32(ReadOnlySpan<byte> b,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    private static void Need(bool value,string message){if(!value)throw new InvalidDataException(message);}
}
