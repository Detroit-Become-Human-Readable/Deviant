using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;

internal static class NativeRigidArchivePreviewChecks
{
    internal static async Task CreateFileFixtureAsync(string sourceIndex,string recipePath,string outputDirectory)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=timeout.Token;
        var budget=new AssetMemoryBudget(384L<<20);
        var source=await new ArchiveReader().OpenAsync(sourceIndex,cancellationToken:token);
        using(var recipe=NativeRigidMeshRecipe.Read(await ReadRecipe(recipePath,token),budget,token))
        {
            var bundle=await NativeRigidArchivePreview.CreateAsync(source,recipe,budget,token);
            if(bundle.NativeWrite!="Unsupported"||bundle.CanRegisterLive||!bundle.RetailIdCollision||
                bundle.NativeCompatibility!="Unverified"||bundle.Index.Length!=161||
                bundle.ContainerRow.Offset!=2048||bundle.CatalogRow.Offset!=0)
                throw new InvalidDataException("Detached bundle status or layout differs.");
            var output=Path.GetFullPath(outputDirectory);var parent=Directory.GetParent(output);
            if(parent==null||!parent.Exists||Directory.Exists(output)||File.Exists(output))
                throw new InvalidDataException("Select a new local preview directory under an existing directory.");
            string game=Path.GetFullPath(source.SourceRoot);
            string relative=Path.GetRelativePath(game,output);
            if(!Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidDataException("Preview directory must remain outside the retail game.");
            for(var d=parent;d!=null;d=d.Parent)
                if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Preview output must not use redirected directories.");
            Directory.CreateDirectory(output);
            foreach(var (name,bytes) in new[]{("preview.idx",bundle.Index),("preview.dat",bundle.Volume),("preview.dep",bundle.Dependencies)})
            {
                token.ThrowIfCancellationRequested();
                using var file=new FileStream(Path.Combine(output,name),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                file.Write(bytes.Span);file.Flush(true);
            }
            Console.WriteLine($"DETACHED LOCAL ARCHIVE: index={bundle.Index.Length}/{bundle.IndexSha256}, data={bundle.Volume.Length}/{bundle.VolumeSha256}, dep={bundle.Dependencies.Length}/{bundle.DependencySha256}; original keys collide by design; no live registration.");
        }
        if(budget.UsedBytes!=0)throw new InvalidDataException("Detached archive preview budget leaked.");
    }

    internal static async Task ColdVerifyAsync(string sourceIndex,string recipePath,string previewIndex)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=timeout.Token;
        var budget=new AssetMemoryBudget(384L<<20);
        var source=await new ArchiveReader().OpenAsync(sourceIndex,cancellationToken:token);
        using(var recipe=NativeRigidMeshRecipe.Read(await ReadRecipe(recipePath,token),budget,token))
        {
            var expected=await NativeRigidArchivePreview.CreateAsync(source,recipe,budget,token);
            var preview=await new ArchiveReader().OpenAsync(previewIndex,cancellationToken:token);
            if(preview.Version!=18||preview.Records.Count!=2||preview.IndexContentId!=expected.IndexSha256||
                preview.Records[0]!=expected.CatalogRow||preview.Records[1]!=expected.ContainerRow||
                preview.Volumes.Count!=1||preview.Volumes[0].Stamp.Length!=expected.Volume.Length)
                throw new InvalidDataException("Cold preview index differs.");
            var verified=await ArchiveVerifier.VerifyContentAsync(preview,cancellationToken:token);
            if(verified.Files.Single(x=>x.Role=="volume").Sha256!=expected.VolumeSha256)
                throw new InvalidDataException("Cold preview volume digest differs.");
            string depPath=Path.ChangeExtension(preview.IndexPath,".dep");
            byte[] dep=await File.ReadAllBytesAsync(depPath,token);
            if(!dep.AsSpan().SequenceEqual(expected.Dependencies.Span))
                throw new InvalidDataException("Cold preview DEP differs.");
            var c=new ResourceIdentity(preview.IndexContentId,0);var n=new ResourceIdentity(preview.IndexContentId,1);
            using(var refs=new LocalizationReferenceReader())
            {
                var catalog=await refs.ReadAsync(preview,c,token);
                if(catalog.Status!=LocalizationReferenceReadStatus.Verified||
                    catalog.Relationships is not [var refLink]||refLink.Resolution.Status!=ReferenceStatus.Unique||
                    refLink.Resolution.Candidates is not [var refTarget]||refTarget!=n)
                    throw new InvalidDataException("Cold COM_CONT resolution differs.");
            }
            var depReader=new SceneDependencyReader();
            var owner=depReader.Inspect(dep,preview,c,"preview.dep",token:token).Value;
            if(owner?.References is not [var link]||link.TopLevelMatch.Status!=ReferenceStatus.Unique||
                link.TopLevelMatch.Candidates is not [var target]||target!=n)
                throw new InvalidDataException("Cold DEP catalog resolution differs.");
            using(var lease=await NativeContainerLease.OpenAsync(preview,n,budget,token))
            {
                var nativeDep=depReader.Inspect(dep,preview,n,"preview.dep",token:token);
                var dcDir=new DcInfoDirectoryReader().Inspect(lease.Segments!.Value!.DecodedPrefix,n,lease.Revision,
                    [lease.StoredSource.Extent],token:token);
                var proof=new DependencyDirectoryCorrelator().Compare(nativeDep,dcDir,token).Value;
                if(proof is not {SamePairMultiset:true}||proof.Matches.Count!=lease.Directory.Objects.Count||
                    proof.Matches.Any(x=>x.Cardinality!=ReferenceStatus.Unique)||lease.StoredSource.Extent.PayloadSha256!=expected.ContainerSha256)
                    throw new InvalidDataException("Cold native dependency or container differs.");
                var frame=lease.Directory.Objects.Single(x=>x.NativeType==2130&&x.NativeId==recipe.Receipt.NativeMeshId);
                if(!new NativeMeshDataReader().TryRead(frame,out var metadata,out _,token)||metadata==null)
                    throw new InvalidDataException("Cold mesh metadata not decoded.");
                using var gpu=await NativeGpuReader.ReadAsync(lease,frame.Identity,token);
                var decoded=new NativeMeshGeometryDecoder().Decode(metadata,gpu.Decoded.Value!.DecodedPrefix,0,token);
                var candidate=await recipe.ReplayArchiveAsync(source,budget,token);
                var actual=decoded.Primitives.Single();var wanted=candidate.Mesh.Geometry.Primitives.Single();
                if(!actual.Positions.SequenceEqual(wanted.Positions)||!actual.Indices.SequenceEqual(wanted.Indices)||
                    !actual.Normals!.SequenceEqual(wanted.Normals!)||!actual.TextureCoordinates![0].SequenceEqual(wanted.TextureCoordinates![0]))
                    throw new InvalidDataException("Cold preview geometry differs from original authored recipe.");
                lease.EnsureUnchanged();
                Console.WriteLine($"COLD DETACHED ARCHIVE: {preview.Records.Count} rows, {proof.Matches.Count} native dependencies, {actual.Positions.Count} vertices, {actual.Indices.Count/3} triangles, exact native bytes={expected.ContainerSha256}; no game-load proof.");
            }
            var revision=new SourceRevision(preview.IndexContentId,preview.PhysicalSourceStamp);
            await using(var refs=new CatalogReferenceProvider(preview,budget))
            await using(var catalogs=new TextureCatalogSession(preview,revision,referenceProvider:refs))
            using(var pause=catalogs.PauseBackgroundDiscovery())
            await using(var textures=new NativeTextureSession(catalogs))
            using(var native=await NativeContainerLease.OpenMetadataAsync(preview,n,budget,token))
            {
                var member=native.Directory.Objects.Single(x=>x.NativeType==2130&&x.NativeId==recipe.Receipt.NativeMeshId);
                var models=new NativeModelSession(textures,budget);
                using var loaded=await models.LoadAsync(native,c,[new NativeModelSelection(member.Identity,0)],token:token);
                var mesh=loaded.Meshes.Values.Single();
                if(mesh.Geometry.Primitives.Single().Positions.Count!=24||mesh.Geometry.Primitives.Single().Indices.Count!=36)
                    throw new InvalidDataException("Normal model browser failed to load the detached authored geometry.");
                Console.WriteLine($"NORMAL MODEL LOADER: {loaded.Meshes.Count} mesh, {loaded.Materials.Count} materials, {loaded.Materials.Values.Sum(m=>m.TexturesBySlot.Count)} textures, {loaded.Materials.Values.Count(m=>m.PreparationComplete)} complete materials, {loaded.Issues.Count} issues.");
                foreach(var material in loaded.Materials.Values)
                {
                    var graph=material.Asset.SurfaceGraph;var render=material.Asset.NativeRenderParameters;
                    Console.WriteLine($"MATERIAL profile={material.Asset.Profile}; slots={material.TexturesBySlot.Count}; diagnostics={string.Join(',',material.Asset.Diagnostics)}");
                    Console.WriteLine($"SURFACE color={Expr(graph?.BaseColor)}, opacity={Expr(graph?.Opacity)}, cutoff={Expr(graph?.AlphaCutoff)}, mode={render?.ProgramMode}, blend={render?.StoredBlendSelector}, draw={render?.DrawSwitch}, flags={render?.Flags}, unlit={graph?.IsUnlit}");
                }
                static string Expr(MaterialExpression? value)=>value==null?"<none>":
                    value.Operation+"("+string.Join(',',value.Constants??[])+(
                        value.Arguments.Count==0?"":";"+string.Join(',',value.Arguments.Select(Expr)))+")";
                foreach(var issue in loaded.Issues.Take(8))Console.WriteLine($"MODEL ISSUE {issue.Code}: {issue.Message}");
            }
        }
        if(budget.UsedBytes!=0)throw new InvalidDataException("Cold preview budget leaked.");
    }
    private static async Task<byte[]> ReadRecipe(string path,CancellationToken token)
    {
        var info=new FileInfo(path);
        if(!info.Exists||info.Length is <109 or >17L<<20)throw new InvalidDataException("Recipe input limit.");
        return await File.ReadAllBytesAsync(path,token);
    }
}
