using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Export.Models;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;

internal static class VariableRigidMeshChecks
{
    private static void Need(bool value,string message)
    {if(!value)throw new InvalidDataException(message);}
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static uint U32(ReadOnlySpan<byte> bytes,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static void Reject(Action test)
    {try{test();}catch(InvalidDataException){return;}throw new Exception("Unqualified topology accepted.");}

    internal static async Task DiscoverSourcesAsync(string indexPath)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        var budget=new AssetMemoryBudget(512L<<20);
        foreach(var ordinal in new long[]{28215,39255,234130,111405})
        {
            var id=new ResourceIdentity(snapshot.IndexContentId,ordinal);
            var row=snapshot.RequireRecord(ordinal);
            using var full=await NativeContainerLease.OpenAsync(snapshot,id,budget,token);
            Console.WriteLine($"SOURCE {ordinal}/{row.Id} size={row.StoredSize} alt={row.AlternativeSize} sha={full.StoredSource.Extent.PayloadSha256} suffix={full.Segments!.Value!.RawSuffix.Length}");
            foreach(var o in full.Directory.Objects)
                Console.WriteLine($"  {o.Identity.MemberPath} wrapper={o.WrapperFlag}/{o.WrapperCount} payload={o.RawPayload.Length} header={Convert.ToHexString(o.RawHeader)}");
            foreach(var frame in full.Directory.Objects.Where(x=>x.NativeType==2130))
            {
                using var gpu=await NativeGpuReader.ReadAsync(full,frame.Identity,token);
                if(new NativeMeshDataReader().TryRead(frame,out var meta,out _,token)&&meta!=null&&meta.Groups is [var g]&&g.Parts is [var part]&&meta.VertexBuffers is [var buffer])
                {
                    Console.WriteLine($"  PROFILE group={g.HeaderWord1}/{g.HeaderWord2}/{g.Flag1}/{g.Flag2}; part={part.LeadingWord}/{part.StoredByte}/{part.Flags}/{part.VertexBufferIndex}/{part.BaseVertex}/{part.IndexBufferIndex}/{part.FirstIndex}/{part.TopologySelector}/{part.Palette.Count}/{part.VectorCount}/{part.Control}; material={part.Material.ResourceType}/{part.Material.Id}; extra={part.Bounds.Extra}; buffer={buffer.Flag} desc={string.Join(',',buffer.Descriptors.Select(d=>d.Word.ToString("X8")))} strides={string.Join(',',buffer.Streams.Select(s=>s.Stride))}; ref={meta.ReferenceControl}/{meta.References.Count}/{meta.ReferenceFactor}; stored={meta.StoredWord}; name={meta.Name}; tail={meta.TailWord}/{meta.TailReference}/{meta.TailFlag1}/{meta.TailFlag2}/{meta.TailWord2}; cluster={meta.ClusterFlag}/{meta.ClusterMetadata?.Flag}/{meta.ClusterMetadata?.EntryCount}; blend={string.Join(',',meta.BlendShapeMetadata!.Groups.Select(x=>x.EntryCount))}");
                }
                var doc=gpu.Decoded.Value!;
                Console.WriteLine($"  SEGS v={doc.Version} tableEnd={doc.TableEndOffset} dataStart={doc.DataStartOffset} span={doc.DeclaredCompressedSpan} suffix={doc.RawSuffix.Length} chunks={string.Join(';',doc.Chunks.Select(c=>$"{c.Ordinal}:{c.CompressedLength}/{c.DecodedLengthWord}/{c.EncodedOffsetTag}/{c.DecodedExtent.Offset}"))} gaps={string.Join(';',doc.Gaps.Select(g=>$"{g.OrdinalBeforeChunk}:{g.Bytes.Length}/{g.Bytes.All(b=>b==0)}"))}");
                Console.WriteLine($"  MESH {frame.NativeId} metadata={Hash(frame.RawPayload.Span)} GPU={gpu.PhysicalExtent.PayloadSha256} stored={gpu.PhysicalExtent.Length} decoded={doc.DecodedPrefix.Length} segments={doc.SegmentCount} counts={U32(frame.RawPayload.Span,24)}/{U32(frame.RawPayload.Span,33)}/{U32(frame.RawPayload.Span,67)}/{U32(frame.RawPayload.Span,79)} control={U32(frame.RawPayload.Span,103)}");
            }
            var catalog=snapshot.FindRecord(ordinal-1);
            if(catalog?.Type==3)
            {
                using var reader=new LocalizationReferenceReader();
                var refs=await reader.ReadAsync(snapshot,new(snapshot.IndexContentId,ordinal-1),token);
                Console.WriteLine($" CATALOG {ordinal-1}/{catalog.Id} status={refs.Status} links={string.Join(',',refs.Relationships.Select(x=>x.Reference.ResourceType+"/"+x.Reference.Id))}");
            }
            full.EnsureUnchanged();
        }
        Need(budget.UsedBytes==0,"Source audit leaked memory.");
    }
    internal static async Task RunBroaderSourcesAsync(string indexPath,string directory,string cubePath,string? output=null)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        Need(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unpinned source.");
        var budget=new AssetMemoryBudget(768L<<20);
        if(output!=null)
        {
            output=Path.GetFullPath(output);
            string relative=Path.GetRelativePath(snapshot.SourceRoot,output);
            Need(Directory.Exists(output)&&(Path.IsPathRooted(relative)||relative==".."||
                relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)),
                "Fixture output must be an existing directory outside the installed game.");
            for(var d=new DirectoryInfo(output);d!=null;d=d.Parent)
                Need((d.Attributes&FileAttributes.ReparsePoint)==0,"Redirected fixture directory.");
        }
        foreach(var (ordinal,nativeId,vertices,indices,control,metaHash,gpuHash) in new (long,uint,uint,uint,uint,string,string)[]
        {
            (28215,194092,220,720,393539,"3409cb1ebede853a5bb0b08e30b8cbc0a1e95211ebe62dbe854d39f5bdf75421","fdd5697d48569c593fd7f49c1863966ce0785a3da9ae333c0790802678011ae3"),
            (39255,194093,560,2970,393537,"4247bd0d3ced73764c44b3e79cc7a0cf6594012c2163c88c6e3b1fd71718c4e4","a7465c6c21dde582285b24bf51287618300928a32d36a5b99343bd512bd9f330"),
            (234130,227767,2920,9006,393539,"ffdf118428a1fba232e61c97d82dd8698406be7589b42085bec5f6dc4af67fec","139d6d4dd10d2845445cbb7fad92f097080d4556d6d9b92a6edb73ddcb984f8a")
        })
        {
            var id=new ResourceIdentity(snapshot.IndexContentId,ordinal);
            using var full=await NativeContainerLease.OpenAsync(snapshot,id,budget,token);
            var stored=full.StoredSource;var row=snapshot.RequireRecord(ordinal);
            var frame=full.Directory.Objects.Single(x=>x.NativeType==2130&&x.NativeId==nativeId);
            Need(Hash(frame.RawPayload.Span)==metaHash&&U32(frame.RawPayload.Span,24)==vertices&&U32(frame.RawPayload.Span,33)==indices&&U32(frame.RawPayload.Span,103)==control,"Original metadata changed.");
            var tex=full.Directory.Objects.Single(x=>x.NativeType==2133&&x.WrapperFlag==1);
            int oldTexture=(int)U32(tex.RawHeader,44);
            byte[] cube=await File.ReadAllBytesAsync(cubePath,token);
            byte[] cubeWire=await NativeRigidMeshRecipe.CreateForSelectionAsync(snapshot,new(snapshot.IndexContentId,ordinal-1),frame.Identity,cube,budget,token);
            using(var cubeRecipe=NativeRigidMeshRecipe.Read(cubeWire,budget,token))
                Need(cubeRecipe.Receipt.Version==2,"Legacy version used for a larger source.");
            foreach(string fixture in new[]{"original-prism","original-column"})
            {
                byte[] glb=await File.ReadAllBytesAsync(Path.Combine(directory,fixture+".glb"),token);
                using var imported=AuthoredStaticMeshImporter.ReadGlb(glb,budget.Reserve,token);
                using var encoded=DetachedAuthoredGpuEncoder.Encode(imported.Geometry,imported.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit,token);
                int sourceGpuSize=(int)U32(frame.RawHeader,36);
                var gpuExtent=full.Segments!.Value!.RawSuffixExtent! with{Length=sourceGpuSize,PayloadSha256=gpuHash};
                var badMeta=frame.RawPayload.ToArray();BinaryPrimitives.WriteUInt32LittleEndian(badMeta.AsSpan(103),393538);
                // Correct digest alone must not authorize an unqualified byte layout.
                Reject(()=>DetachedSimpleRigidMeshWriter.RewriteVariable(frame with{RawPayload=badMeta},
                    full.Segments!.Value!.RawSuffix.AsSpan(0,sourceGpuSize),gpuExtent,full.Revision,Hash(badMeta),encoded,token));
                if(ordinal==234130)
                {
                    using var sourcePackage=await NativeGpuReader.ReadAsync(full,frame.Identity,token);
                    var doc=sourcePackage.Decoded.Value!;
                    Need(doc.SegmentCount==2&&doc.Chunks[0].DecodedLength==65536&&doc.Chunks[1].DecodedLength==10880&&
                        doc.Gaps is [{Bytes.Length:8}]&&doc.Gaps[0].Bytes.All(b=>b==0),"Pinned multi-segment source changed.");
                    byte[] corrupt=full.Segments!.Value!.RawSuffix.AsSpan(0,sourceGpuSize).ToArray();
                    int gapAt=checked((int)(doc.Gaps[0].PhysicalExtent.Offset-sourcePackage.PhysicalExtent.Offset));
                    // Header and chunk descriptors remain untrusted even if a new digest is provided.
                    foreach(var (at,value) in new (int,uint)[]{(8,76400),(12,38516),(28,32594)})
                    {
                        byte[] changed=corrupt.ToArray();
                        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(at),value);
                        Reject(()=>DetachedSimpleRigidMeshWriter.RewriteVariable(frame,changed,gpuExtent with{PayloadSha256=Hash(changed)},full.Revision,metaHash,encoded,token));
                    }
                    corrupt[gapAt]=1;
                    Reject(()=>DetachedSimpleRigidMeshWriter.RewriteVariable(frame,corrupt,gpuExtent with{PayloadSha256=Hash(corrupt)},full.Revision,metaHash,encoded,token));
                }
                var replacement=DetachedRigidContainerWriter.RewriteVariable(stored.OriginalBytes.Span,id,full.Revision,stored.Extent,row.AlternativeSize,nativeId,metaHash,gpuHash,encoded,token);
                var actual=replacement.Mesh.Geometry.Primitives.Single();var expected=encoded.Reconstructed.Primitives.Single();
                Need(actual.Positions.SequenceEqual(expected.Positions)&&actual.Indices.SequenceEqual(expected.Indices)&&actual.Normals!.SequenceEqual(expected.Normals!)&&actual.TextureCoordinates![0].SequenceEqual(expected.TextureCoordinates![0])&&U32(replacement.Mesh.MetadataBytes.Span,103)==control,"Authored geometry or control differs.");
                var parsed=new SegsContainerReader().Parse(replacement.StoredBytes.Span,id,full.Revision,stored.Extent with{Length=replacement.StoredBytes.Length,PayloadSha256=replacement.StoredSha256},(uint)replacement.AlternativeSize,new(1<<20,1<<20,16),token).Value!;
                int texture=(int)U32(parsed.DecodedPrefix,(int)tex.HeaderExtent.Offset+44);
                Need(parsed.RawSuffix.AsSpan(texture).SequenceEqual(full.Segments!.Value!.RawSuffix.AsSpan(oldTexture))&&texture%16==0,"Original texture changed.");
                byte[] wire=await NativeRigidMeshRecipe.CreateForSelectionAsync(snapshot,new(snapshot.IndexContentId,ordinal-1),frame.Identity,glb,budget,token);
                using var recipe=NativeRigidMeshRecipe.Read(wire,budget,token);
                Need(recipe.Receipt.Version==2&&(await recipe.ReplayArchiveAsync(snapshot,budget,token)).StoredSha256==replacement.StoredSha256,"Recipe replay differs.");
                var bundle=await NativeRigidArchivePreview.CreateAsync(snapshot,recipe,budget,token);
                Need(bundle.ContainerSha256==replacement.StoredSha256&&bundle.RetailIdCollision&&!bundle.CanRegisterLive,"Detached standalone preview differs.");
                Reject(()=>DetachedRigidContainerWriter.Rewrite(stored.OriginalBytes.Span,id,full.Revision,stored.Extent,row.AlternativeSize,nativeId,metaHash,gpuHash,encoded,token));
                Reject(()=>DetachedRigidContainerWriter.RewriteVariable(stored.OriginalBytes.Span,id,full.Revision,stored.Extent,row.AlternativeSize,nativeId,new string('0',64),gpuHash,encoded,token));
                if(output!=null)
                {
                    string target=Path.Combine(output,ordinal+"-"+fixture+".dmsh");
                    using var file=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    file.Write(wire);file.Flush(true);
                }
                Console.WriteLine($"PASS BROADER RIGID {ordinal} {vertices}v/{indices}i -> {fixture} {actual.Positions.Count}v/{actual.Indices.Count}i; exact texture, opaque control {control}, recipe={Hash(wire)}, candidate={replacement.StoredSha256}");
            }
            full.EnsureUnchanged();
        }
        Need(budget.UsedBytes==0,"Broader mesh QA leaked budget.");
    }
    internal static async Task RunMultiplePackagesAsync(string indexPath,string directory,string cubePath,string? output=null)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        Need(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unpinned source.");
        if(output!=null)
        {
            output=Path.GetFullPath(output);
            string relative=Path.GetRelativePath(snapshot.SourceRoot,output);
            Need(Directory.Exists(output)&&(Path.IsPathRooted(relative)||relative==".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)),"Fixture output must be outside the game.");
            for(var d=new DirectoryInfo(output);d!=null;d=d.Parent)
                Need((d.Attributes&FileAttributes.ReparsePoint)==0,"Redirected fixture directory.");
        }
        var budget=new AssetMemoryBudget(768L<<20);
        var id=new ResourceIdentity(snapshot.IndexContentId,111405);
        using(var full=await NativeContainerLease.OpenAsync(snapshot,id,budget,token))
        {
            var source=full.StoredSource;var row=snapshot.RequireRecord(id.Ordinal);var seg=full.Segments!.Value!;
            var packages=full.Directory.Objects.Where(x=>x.WrapperFlag==1&&x.NativeType is 2130 or 2133)
                .OrderBy(x=>U32(x.RawHeader,44)).ToArray();
            Need(packages.Length==4&&packages.Select(x=>U32(x.RawHeader,44)).SequenceEqual(new uint[]{0,224,448,53568}),
                "Pinned four-package inventory changed.");
            foreach(var (nativeId,metadataHash,fixture) in new (uint,string,string)[]
            {
                (189577,"b9902981b66f25a931747850563643f89ae0421474d621a1e0f9a669942cab89","original-prism"),
                (194742,"7ea73e8fa425b96b97f0d059a1b17674803f9b1f3a6cfc59ce75b74662b63cd3","original-column")
            })
            {
                var frame=packages.Single(x=>x.NativeType==2130&&x.NativeId==nativeId);
                using var originalGpu=await NativeGpuReader.ReadAsync(full,frame.Identity,token);
                string gpuHash=originalGpu.PhysicalExtent.PayloadSha256!;
                Need(gpuHash=="992388dab85fbb6a4234b4f720c55331a7400f0f946e3df8229c6a08028405ba"&&Hash(frame.RawPayload.Span)==metadataHash,"Pinned selected mesh differs.");
                var authored=await File.ReadAllBytesAsync(Path.Combine(directory,fixture+".glb"),token);
                using var imported=AuthoredStaticMeshImporter.ReadGlb(authored,budget.Reserve,token);
                using var encoded=DetachedAuthoredGpuEncoder.Encode(imported.Geometry,imported.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit,token);
                byte[] cube=await File.ReadAllBytesAsync(cubePath,token);
                using(var cubeRecipe=NativeRigidMeshRecipe.Read(await NativeRigidMeshRecipe.CreateForSelectionAsync(snapshot,new(snapshot.IndexContentId,111404),frame.Identity,cube,budget,token),budget,token))
                    Need(cubeRecipe.Receipt.Version==2,"Multi-package original selected the legacy fixed path.");
                if(nativeId==189577)
                {
                    byte[] bad=frame.RawPayload.ToArray();
                    int[] words=Enumerable.Range(0,bad.Length-3).Where(i=>U32(bad,i)==1232348160).ToArray();
                    Need(words.Length==1,"Opaque observed source control is not unique.");
                    BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(words[0]),2139095039);
                    int start=(int)U32(frame.RawHeader,44),length=(int)U32(frame.RawHeader,36);
                    Reject(()=>DetachedSimpleRigidMeshWriter.RewriteVariable(frame with{RawPayload=bad},
                        seg.RawSuffix.AsSpan(start,length),originalGpu.PhysicalExtent,full.Revision,Hash(bad),encoded,token));
                }
                var replacement=DetachedRigidContainerWriter.RewriteVariable(source.OriginalBytes.Span,id,full.Revision,
                    source.Extent,row.AlternativeSize,nativeId,metadataHash,gpuHash,encoded,token);
                var actual=replacement.Mesh.Geometry.Primitives.Single();var expected=encoded.Reconstructed.Primitives.Single();
                var placement=NativeRigidPlacementProjection.Inspect(full.Directory,frame.Identity,0,actual.Bounds!,full.SourceExtents,token);
                var node=full.Directory.Objects.Single(x=>x.Identity==placement.Node);
                var nodeMeta=new Deviant.Formats.Scenes.NodeRecordReader().Read(node,full.Revision,full.SourceExtents,token:token).Value!;
                Console.WriteLine($"  SOURCE NODE {placement.Node.MemberPath} flags={nodeMeta.Flags} pivot={nodeMeta.Pivot} attachment={nodeMeta.ParentAttachmentIndex} local={placement.Local.Translation}");
                Need(actual.Positions.SequenceEqual(expected.Positions)&&actual.Indices.SequenceEqual(expected.Indices)&&
                    actual.Normals!.SequenceEqual(expected.Normals!)&&actual.TextureCoordinates![0].SequenceEqual(expected.TextureCoordinates![0]),"Rebuilt selected geometry differs.");
                var parsed=new SegsContainerReader().Parse(replacement.StoredBytes.Span,id,full.Revision,
                    source.Extent with{Length=replacement.StoredBytes.Length,PayloadSha256=replacement.StoredSha256},
                    (uint)replacement.AlternativeSize,new(1<<20,1<<20,16),token).Value!;
                int cursor=0;
                foreach(var pkg in packages)
                {
                    int before=(int)U32(pkg.RawHeader,44),length=(int)U32(pkg.RawHeader,36),header=(int)pkg.HeaderExtent.Offset;
                    int after=(int)U32(parsed.DecodedPrefix,header+44),newLength=(int)U32(parsed.DecodedPrefix,header+36);
                    int aligned=(cursor+15)&~15;
                    Need(after==aligned&&parsed.RawSuffix.AsSpan(cursor,after-cursor).IndexOfAnyExcept((byte)0)<0,"Package order/padding changed.");
                    if(pkg.Identity!=frame.Identity)
                    {
                        Need(length==newLength&&parsed.RawSuffix.AsSpan(after,length).SequenceEqual(seg.RawSuffix.AsSpan(before,length)),"Unselected native GPU changed.");
                        byte[] headerExpected=pkg.RawHeader.ToArray();BinaryPrimitives.WriteUInt32LittleEndian(headerExpected.AsSpan(44),(uint)after);
                        Need(parsed.DecodedPrefix.AsSpan(header,headerExpected.Length).SequenceEqual(headerExpected)&&
                            parsed.DecodedPrefix.AsSpan((int)pkg.PayloadExtent.Offset,pkg.RawPayload.Length).SequenceEqual(pkg.RawPayload.Span),"Unselected native metadata or header changed outside offset.");
                    }
                    else Need(parsed.RawSuffix.AsSpan(after,newLength).SequenceEqual(replacement.Mesh.GpuPackageBytes.Span),"Selected GPU bytes differ.");
                    cursor=checked(after+newLength);
                }
                Need(cursor==parsed.RawSuffix.Length,"Unowned raw suffix bytes.");
                byte[] wire=await NativeRigidMeshRecipe.CreateForSelectionAsync(snapshot,new(snapshot.IndexContentId,111404),frame.Identity,authored,budget,token);
                using var recipe=NativeRigidMeshRecipe.Read(wire,budget,token);
                Need(recipe.Receipt.Version==2&&(await recipe.ReplayArchiveAsync(snapshot,budget,token)).StoredSha256==replacement.StoredSha256,"Multiple-package recipe replay differs.");
                var bundle=await NativeRigidArchivePreview.CreateAsync(snapshot,recipe,budget,token);
                Need(bundle.ContainerSha256==replacement.StoredSha256&&bundle.RetailIdCollision&&!bundle.CanRegisterLive,"Multiple-package detached bundle differs.");
                byte[] corrupt=source.OriginalBytes.ToArray();
                int gap=checked((int)(seg.RawSuffixExtent!.Offset-source.Extent.Offset))+218;
                corrupt[gap]=1;
                Reject(()=>DetachedRigidContainerWriter.RewriteVariable(corrupt,id,full.Revision,source.Extent with{PayloadSha256=Hash(corrupt)},
                    row.AlternativeSize,nativeId,metadataHash,gpuHash,encoded,token));
                Reject(()=>DetachedRigidContainerWriter.Rewrite(source.OriginalBytes.Span,id,full.Revision,source.Extent,row.AlternativeSize,nativeId,metadataHash,gpuHash,encoded,token));
                Reject(()=>DetachedRigidContainerWriter.RewriteVariable(source.OriginalBytes.Span,id,full.Revision,source.Extent,row.AlternativeSize,nativeId,metadataHash,new string('0',64),encoded,token));
                if(output!=null)
                {
                    using var file=new FileStream(Path.Combine(output,nativeId+"-"+fixture+".dmsh"),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    file.Write(wire);file.Flush(true);
                }
                Console.WriteLine($"PASS MULTI-PACKAGE {nativeId}: selected {fixture}, other 3 GPU packages exact, recipe={Hash(wire)}, candidate={replacement.StoredSha256}");
            }
            full.EnsureUnchanged();
        }
        Need(budget.UsedBytes==0,"Multi-package mesh QA leaked budget.");
    }
    internal static async Task RunAsync(string indexPath,string directory)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        Need(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unexpected source archive.");
        var budget=new AssetMemoryBudget(768L<<20);
        foreach(var (ordinal,nativeId,metaHash,gpuHash) in new (long,uint,string,string)[]
        {
            (1619,194150,"e32991f44bf6f7db38c4aceed274b7052759269026e552ae7e503e7289fa5efe","893034a737417dc945676b70cbc93b84ee4b13cbb56e34ac89d63345b7c40571"),
            (39059,194069,"2a1d0fe2f1df8918e2d3ce3b4829a2f33fe5abae611bd8291d19531b92c90006","631fc6309b1842cfb526b3e88611fb8416065b4280fbb3518a66c6f28c7e49a9")
        })
        {
            var id=new ResourceIdentity(snapshot.IndexContentId,ordinal);
            using var full=await NativeContainerLease.OpenAsync(snapshot,id,budget,token);
            var stored=full.StoredSource;
            var sourceSeg=full.Segments!.Value!;
            var tex=full.Directory.Objects.Single(x=>x.NativeType==2133&&x.WrapperFlag==1);
            int oldTexture=checked((int)U32(tex.RawHeader,44));
            var oldMeta=full.Directory.Objects.Single(x=>x.NativeType==2130&&x.NativeId==nativeId);
            foreach(string fixture in new[]{"original-prism","original-column"})
            {
                using var imported=AuthoredStaticMeshImporter.ReadGlb(File.ReadAllBytes(Path.Combine(directory,fixture+".glb")),budget.Reserve,token);
                using var encoded=DetachedAuthoredGpuEncoder.Encode(imported.Geometry,imported.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit,token);
                var input=imported.Geometry.Primitives.Single();
                Need(input.Positions.Count!=24&&input.Indices.Count!=36,"Expected non-cube topology.");
                var row=snapshot.RequireRecord(ordinal);
                Reject(()=>DetachedRigidContainerWriter.Rewrite(stored.OriginalBytes.Span,id,full.Revision,stored.Extent,row.AlternativeSize,nativeId,metaHash,gpuHash,encoded,token));
                var replacement=DetachedRigidContainerWriter.RewriteVariable(stored.OriginalBytes.Span,id,full.Revision,
                    stored.Extent,row.AlternativeSize,nativeId,metaHash,gpuHash,encoded,token);
                var mesh=replacement.Mesh;
                var output=mesh.Geometry.Primitives.Single();
                Need(output.Positions.SequenceEqual(input.Positions)&&output.Indices.SequenceEqual(input.Indices)&&
                    output.Normals!.SequenceEqual(encoded.Reconstructed.Primitives.Single().Normals!)&&
                    output.TextureCoordinates![0].SequenceEqual(encoded.Reconstructed.Primitives.Single().TextureCoordinates![0]),
                    "Independent native geometry differs.");
                Need(U32(mesh.MetadataBytes.Span,24)==input.Positions.Count&&U32(mesh.MetadataBytes.Span,33)==input.Indices.Count&&
                    U32(mesh.MetadataBytes.Span,67)==input.Positions.Count&&U32(mesh.MetadataBytes.Span,79)==input.Indices.Count&&
                    U32(mesh.MetadataBytes.Span,103)==U32(oldMeta.RawPayload.Span,103),"Count or opaque control mismatch.");
                var candidate=new SegsContainerReader().Parse(replacement.StoredBytes.Span,id,full.Revision,
                    stored.Extent with{Length=replacement.StoredBytes.Length,PayloadSha256=replacement.StoredSha256},(uint)replacement.AlternativeSize,
                    new(1<<20,1<<20,16),token).Value??throw new InvalidDataException("Independent outer package parse failed.");
                int newTexture=checked((int)U32(candidate.DecodedPrefix,(int)tex.HeaderExtent.Offset+44));
                Need(newTexture!=oldTexture&&newTexture%16==0&&replacement.AlternativeSize==candidate.RawSuffix.Length&&
                    candidate.RawSuffix.AsSpan(newTexture).SequenceEqual(sourceSeg.RawSuffix.AsSpan(oldTexture))&&
                    candidate.RawSuffix.AsSpan(mesh.GpuPackageBytes.Length,newTexture-mesh.GpuPackageBytes.Length).IndexOfAnyExcept((byte)0)<0&&
                    replacement.NativeWrite=="Unsupported"&&Hash(stored.OriginalBytes.Span)==stored.Extent.PayloadSha256,
                    "Unqualified relocation or texture/source modification.");
                Reject(()=>DetachedRigidContainerWriter.RewriteVariable(stored.OriginalBytes.Span,id,full.Revision,stored.Extent,
                    row.AlternativeSize+1,nativeId,metaHash,gpuHash,encoded,token));
                Reject(()=>DetachedRigidContainerWriter.RewriteVariable(stored.OriginalBytes.Span,id,full.Revision,stored.Extent,
                    row.AlternativeSize,nativeId,new string('0',64),gpuHash,encoded,token));
                if(ordinal==39059)
                {
                    byte[] wire=await NativeRigidMeshRecipe.CreateForSelectionAsync(snapshot,new(snapshot.IndexContentId,39058),
                        oldMeta.Identity,File.ReadAllBytes(Path.Combine(directory,fixture+".glb")),budget,token);
                    using var package=NativeRigidMeshRecipe.Read(wire,budget,token);
                    Need(package.Receipt.Version==2&&wire.AsSpan(0,8).SequenceEqual("DMSHRCP2"u8),"Version2 wire mismatch.");
                    byte[] wrongVersion=wire.ToArray();wrongVersion[7]=(byte)'1';
                    Reject(()=>{using var invalid=NativeRigidMeshRecipe.Read(wrongVersion,budget,token);});
                    var replay=await package.ReplayArchiveAsync(snapshot,budget,token);
                    Need(replay.StoredSha256==replacement.StoredSha256,"Version2 recipe replay differs.");
                    var bundle=await NativeRigidArchivePreview.CreateAsync(snapshot,package,budget,token);
                    Need(bundle.ContainerRow.AlternativeSize==replacement.AlternativeSize&&bundle.ContainerSha256==replacement.StoredSha256&&
                        bundle.RetailIdCollision&&!bundle.CanRegisterLive,"Version2 detached bundle differs.");
                    var target=Path.Combine(directory,"menu-"+fixture["original-".Length..]+".dmsh");
                    using var file=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    file.Write(wire);file.Flush(true);
                    Console.WriteLine($"PASS V2 RECIPE {wire.Length} bytes, exact replay and resized detached index alternative size.");
                }
                Console.WriteLine($"PASS VARIABLE RIGID {ordinal}/{nativeId} {fixture}: {input.Positions.Count}v/{input.Indices.Count/3}tri, GPU {encoded.GpuBytes.Length}, texture offset {oldTexture}->{newTexture}, alt {row.AlternativeSize}->{replacement.AlternativeSize}, exact geometry and texture, sha={replacement.StoredSha256}; detached only.");
            }
            full.EnsureUnchanged();
        }
        Need(budget.UsedBytes==0,"Variable mesh QA leaked budget.");
    }
}
