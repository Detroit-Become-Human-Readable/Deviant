using System.Buffers.Binary;
using System.Numerics;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Scenes;

internal static class NativeRigidPlacedBatchChecks
{
    internal static async Task RunAsync(string index,string firstPath,string secondPath,string outputDirectory)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(4));var token=deadline.Token;
        var source=await new ArchiveReader().OpenAsync(index,cancellationToken:token);
        Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unpinned source.");
        var budget=new AssetMemoryBudget(768L<<20);
        byte[] firstWire=await File.ReadAllBytesAsync(firstPath,token),secondWire=await File.ReadAllBytesAsync(secondPath,token);
        using(var first=NativeRigidMeshRecipe.Read(firstWire,budget,token))
        using(var second=NativeRigidMeshRecipe.Read(secondWire,budget,token))
        {
            Need(first.Receipt.NativeMeshId==189577&&second.Receipt.NativeMeshId==194742,"Wrong source mesh profiles.");
            var deltas=new[]{new Vector3(-2,0.25f,0),new Vector3(2,0.5f,0)};
            byte[] p1=await first.WithPlacementAsync(source,deltas[0],budget,token);
            byte[] p2=await second.WithPlacementAsync(source,deltas[1],budget,token);
            using var placed1=NativeRigidMeshRecipe.Read(p1,budget,token);
            using var placed2=NativeRigidMeshRecipe.Read(p2,budget,token);
            var pure=await NativeRigidArchivePreview.CreateBatchAsync(source,[first,second],budget,token);
            byte[] projectWire=await NativeRigidMeshProject.CreateVerifiedAsync(source,[p2,p1],budget,token);
            using var project=NativeRigidMeshProject.Read(projectWire,budget,token);
            var combined=await project.ReplayAsync(source,budget,token);
            var reverse=await NativeRigidArchivePreview.CreateBatchAsync(source,[placed1,placed2],budget,token);
            Need(combined.Volume.Span.SequenceEqual(reverse.Volume.Span)&&combined.Dependencies.Span.SequenceEqual(pure.Dependencies.Span)&&
                combined.ContainerSha256!=pure.ContainerSha256&&combined.RetailIdCollision&&!combined.CanRegisterLive,
                "Placed project composition, dependency bytes or receipt differs.");
            var mixed=await NativeRigidArchivePreview.CreateBatchAsync(source,[placed1,second],budget,token);
            Need(mixed.ContainerSha256!=combined.ContainerSha256&&mixed.ContainerSha256!=pure.ContainerSha256,
                "Mixed project did not retain only its intended placement.");
            string output=Path.GetFullPath(outputDirectory);var parent=Directory.GetParent(output);
            string relative=Path.GetRelativePath(source.SourceRoot,output);
            Need(parent!=null&&parent.Exists&&!Directory.Exists(output)&&!File.Exists(output)&&
                (Path.IsPathRooted(relative)||relative==".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)),
                "Choose a new output outside retail.");
            for(var d=parent;d!=null;d=d.Parent)Need((d.Attributes&FileAttributes.ReparsePoint)==0,"Redirected output.");
            Directory.CreateDirectory(output);
            Write(Path.Combine(output,"189577-placed.dmsh"),p1);
            Write(Path.Combine(output,"194742-placed.dmsh"),p2);
            Write(Path.Combine(output,"placed-project.dmproj"),projectWire);
            var pureDir=SaveArchive(output,"pure",pure);
            var fullDir=SaveArchive(output,"placed",combined);
            var mixedDir=SaveArchive(output,"mixed",mixed);
            var baseline=await new ArchiveReader().OpenAsync(Path.Combine(pureDir,"preview.idx"),cancellationToken:token);
            using var original=await NativeContainerLease.OpenAsync(baseline,new(baseline.IndexContentId,1),budget,token);
            foreach(var (dir,expected,receipts) in new[]{
                (fullDir,deltas,project.Receipts),
                (mixedDir,new[]{deltas[0],Vector3.Zero},new NativeRigidMeshReceipt[]{placed1.Receipt,second.Receipt})})
            {
                var cold=await new ArchiveReader().OpenAsync(Path.Combine(dir,"preview.idx"),cancellationToken:token);
                var owner=new ResourceIdentity(cold.IndexContentId,1);
                using(var lease=await NativeContainerLease.OpenAsync(cold,owner,budget,token))
                {
                    Need(lease.Directory.Objects.Count==original.Directory.Objects.Count&&lease.Segments!.Value!.RawSuffix.AsSpan().SequenceEqual(original.Segments!.Value!.RawSuffix),
                        "Project placement changed native GPU bytes or object count.");
                    foreach(var old in original.Directory.Objects)
                    {
                        var now=lease.Directory.Objects.Single(f=>f.NativeType==old.NativeType&&f.NativeId==old.NativeId);
                        Need(now.RawHeader.AsSpan().SequenceEqual(old.RawHeader),"Object header changed.");
                        byte[] wanted=old.RawPayload.ToArray();
                        if(old.NativeType==2002&&old.NativeId is 235529 or 235528)
                        {
                            var delta=expected[old.NativeId==235529?0:1];
                            if(delta!=Vector3.Zero)
                            {
                                foreach(var (offset,value) in new[]{(36,delta.Z),(40,delta.Y),(44,delta.X)})
                                {
                                    float before=BinaryPrimitives.ReadSingleLittleEndian(wanted.AsSpan(offset));
                                    BinaryPrimitives.WriteSingleLittleEndian(wanted.AsSpan(offset),before+value);
                                }
                            }
                        }
                        Need(now.RawPayload.Span.SequenceEqual(wanted),"Unexpected cold payload difference.");
                    }
                    lease.EnsureUnchanged();
                }
                var revision=new SourceRevision(cold.IndexContentId,cold.PhysicalSourceStamp);
                await using(var refs=new CatalogReferenceProvider(cold,budget))
                await using(var catalogs=new TextureCatalogSession(cold,revision,referenceProvider:refs))
                using(var pause=catalogs.PauseBackgroundDiscovery())
                await using(var textures=new NativeTextureSession(catalogs))
                using(var metadata=await NativeContainerLease.OpenMetadataAsync(cold,owner,budget,token))
                {
                    var selections=new[]{189577u,194742u}.Select(id=>new NativeModelSelection(metadata.Directory.Objects.Single(f=>f.NativeType==2130&&f.NativeId==id).Identity,0)).ToArray();
                    using var models=await new NativeModelSession(textures,budget).LoadSnapshotAsync(metadata,new(cold.IndexContentId,0),selections,token:token);
                    using var projected=NativeRigidPlacementProjection.CreateBatchPreview(models,metadata.Directory,receipts,metadata.SourceExtents,token);
                    Need(projected.Meshes.Count==2&&projected.Occurrences.Count==2&&projected.Materials.Values.All(m=>m.PreparationComplete),"Placed cold preview incomplete.");
                    foreach(var (selection,position) in selections.Zip(expected))
                    {
                        var mesh=projected.Meshes.Values.Single(m=>m.Identity==selection.MeshIdentity);
                        var occurrence=projected.Occurrences.Single(o=>o.GeometryKey==mesh.Key);
                        Need((occurrence.World.Translation-position).Length()<.0001f&&!occurrence.SourceVisibilityKnown,"Cold catalog-local placement differs.");
                    }
                    if(dir==fullDir)
                        Need(projected.Occurrences[0].WorldBounds.Maximum.X<projected.Occurrences[1].WorldBounds.Minimum.X,
                            "Separate placed objects overlap.");
                    Console.WriteLine($"PASS COLD PROJECT {Path.GetFileName(dir)}: {string.Join("; ",projected.Occurrences.Select(o=>o.World.Translation))}, 2 complete meshes/materials; index={cold.IndexContentId}");
                }
            }
            original.EnsureUnchanged();
            Console.WriteLine($"PASS PLACED BATCH {combined.ContainerSha256}; mixed {mixed.ContainerSha256}; no native registration.");
        }
        Need(budget.UsedBytes==0,"Placed project budget leaked.");
    }

    private static string SaveArchive(string output,string name,NativeRigidArchiveBundle bundle)
    {
        var dir=Path.Combine(output,name);Directory.CreateDirectory(dir);
        Write(Path.Combine(dir,"preview.idx"),bundle.Index.Span);
        Write(Path.Combine(dir,"preview.dat"),bundle.Volume.Span);
        Write(Path.Combine(dir,"preview.dep"),bundle.Dependencies.Span);return dir;
    }
    private static void Write(string path,ReadOnlySpan<byte> data)
    {using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);f.Write(data);f.Flush(true);}
    private static void Need(bool c,string reason){if(!c)throw new InvalidDataException(reason);}
}
