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
