using System.Security.Cryptography;
using System.Numerics;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;

internal static class NativeRigidArchivePreviewChecks
{
    internal static void RunNamespaceFixtures()
    {
        var rows=new ResourceRecord[]{
            new(0,3,1,7,0,0,20,0,"fixture.dat"),
            new(1,29,1,11,0,32,20,0,"fixture.dat")};
        var snapshot=new ArchiveSnapshot("fixture.idx",new string('a',64),18,0,new byte[73],2,rows,[],
            new(false,"",0,0,0,false),new string('b',64),[]);
        byte[] dep=new byte[28+36+56];
        IndexLayout.Magic.CopyTo(dep);
        void Word(int at,uint value)=>System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(dep.AsSpan(at),value);
        Word(20,18);Word(24,2);
        Word(28,3);Word(32,1);Word(36,7);Word(40,1);
        Word(44,29);Word(48,11);Word(52,202);Word(56,0);Word(60,1);
        Word(64,29);Word(68,1);Word(72,11);Word(76,2);
        Word(80,2002);Word(84,uint.MaxValue);Word(88,203);Word(92,0);Word(96,2);
        Word(100,2002);Word(104,19);Word(108,204);Word(112,6);Word(116,3);
        var reader=new SceneDependencyReader();var evidence=reader.InspectIdentityNamespaces(dep,snapshot,[3,29,2002,999]);
        if(evidence.TableRows!=2||evidence.TableReferences!=3||evidence.MaximumOpaqueWord2!=204||
            evidence.NonzeroOpaqueWord3!=1||evidence.Namespaces[0] is not {IndexRows:1,DependencyReferences:0,MaximumObservedId:7,NextUnobservedId:8}||
            evidence.Namespaces[1] is not {IndexRows:1,DependencyReferences:1,MaximumObservedId:11,NextUnobservedId:12}||
            evidence.Namespaces[2] is not {IndexRows:0,DependencyReferences:2,MaximumObservedId:uint.MaxValue,NextUnobservedId:null}||
            evidence.Namespaces[3].MaximumObservedId!=null||evidence.NativeAllocation!="Unqualified")
            throw new InvalidDataException("Typed namespace fixture differs.");
        // The native per-archive resolver accepts only positive signed IDs.
        // Preserve out-of-range census evidence, but never suggest an unresolvable next ID.
        foreach(var (observed,next) in new (uint,uint?)[]{(int.MaxValue-1u,int.MaxValue),(int.MaxValue,null),(0x80000000u,null)})
        {
            Word(84,observed);
            var boundary=reader.InspectIdentityNamespaces(dep,snapshot,[2002]).Namespaces.Single();
            if(boundary.MaximumObservedId!=observed||boundary.NextUnobservedId!=next)
                throw new InvalidDataException("Signed native identity candidate boundary differs.");
        }
        Word(84,uint.MaxValue);
        try{reader.InspectIdentityNamespaces(dep,snapshot,[3,3]);throw new Exception("Duplicate type accepted.");}catch(ArgumentException){}
        try{reader.InspectIdentityNamespaces(dep,snapshot,[3],new(true));throw new Exception("Canceled census accepted.");}catch(OperationCanceledException){}
        Word(68,0);try{reader.InspectIdentityNamespaces(dep,snapshot,[3]);throw new Exception("Broken owner accepted.");}catch(ArchiveException){}
        Console.WriteLine("PASS typed identity census: exact outer and nested maxima, absent/overflow types, duplicate/cancel/malformed owner refusal.");
    }    internal static async Task CreateFileFixtureAsync(string sourceIndex,string recipePath,string outputDirectory,bool placed=false)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=timeout.Token;
        var budget=new AssetMemoryBudget(384L<<20);
        var source=await new ArchiveReader().OpenAsync(sourceIndex,cancellationToken:token);
        using(var recipe=NativeRigidMeshRecipe.Read(await ReadRecipe(recipePath,token),budget,token))
        {
            var bundle=placed?await CreatePlacedFixtureAsync(source,recipe,budget,token):await NativeRigidArchivePreview.CreateAsync(source,recipe,budget,token);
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

    internal static async Task ColdVerifyAsync(string sourceIndex,string recipePath,string previewIndex,bool placed=false)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=timeout.Token;
        var budget=new AssetMemoryBudget(384L<<20);
        var source=await new ArchiveReader().OpenAsync(sourceIndex,cancellationToken:token);
        using(var recipe=NativeRigidMeshRecipe.Read(await ReadRecipe(recipePath,token),budget,token))
        {
            var expected=placed?await CreatePlacedFixtureAsync(source,recipe,budget,token):await NativeRigidArchivePreview.CreateAsync(source,recipe,budget,token);
            string sourceDepPath=Path.ChangeExtension(source.IndexPath,".dep");
            var stamp=new FileRevisionProvider().Capture(sourceDepPath);
            if(!stamp.Reliable||stamp.Length>64L<<20)throw new InvalidDataException("Source DEP census exceeds bound.");
            byte[] originalDep=await File.ReadAllBytesAsync(sourceDepPath,token);
            var sourceReader=new SceneDependencyReader();
            var census=sourceReader.InspectIdentityNamespaces(originalDep,source,[3,29,2002,2009,2064,2130,2133,2193],token);
            if(census.DependencySha256!=recipe.Receipt.DependencySha256||census.NativeAllocation!="Unqualified"||
                census.Namespaces.Any(x=>x.NextUnobservedId==null)||new FileRevisionProvider().Capture(sourceDepPath)!=stamp)
                throw new InvalidDataException("Native namespace census differs.");
            var next=census.Namespaces.Select(x=>(x.Type,x.NextUnobservedId!.Value)).ToArray();
            var absent=sourceReader.FindExactOwners(originalDep,source,next,token);
            if(absent.Matches.Any(x=>x.Count!=0)||source.Records.Any(x=>next.Contains((x.Type,x.Id))))
                throw new InvalidDataException("Proposed offline candidate intersects the observed namespace.");
            Console.WriteLine($"COMPLETE ID NAMESPACES: {census.TableRows} index rows, {census.TableReferences} DEP refs, max opaque word2={census.MaximumOpaqueWord2}, nonzero word3={census.NonzeroOpaqueWord3}; no native allocation claim.");
            foreach(var ns in census.Namespaces)Console.WriteLine($"TYPE {ns.Type}: top={ns.IndexRows}, refs={ns.DependencyReferences}, max={ns.MaximumObservedId}, unobserved candidate={ns.NextUnobservedId}");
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
                if(placed)
                {
                    var placement=NativeRigidPlacementProjection.Inspect(lease.Directory,frame.Identity,0,
                        actual.Bounds??throw new InvalidDataException("Geometry bounds missing."),[lease.StoredSource.Extent],token);
                    if(placement.CatalogWorld.Translation!=new Vector3(.4f,.3f,.2f)||placement.NodePath.Count!=2||
                        !placement.Node.MemberPath!.EndsWith("/2002/15005",StringComparison.Ordinal))
                        throw new InvalidDataException("Cold native mesh entity placement differs.");
                    Console.WriteLine($"COLD EXACT MODEL NODE: {placement.Node.MemberPath}; catalog-world {placement.CatalogWorld.Translation}; bounds {placement.WorldBounds}.");
                }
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
                var expectedMesh=(await recipe.ReplayArchiveAsync(source,budget,token)).Mesh.Geometry.Primitives.Single();
                if(!mesh.Geometry.Primitives.Single().Positions.SequenceEqual(expectedMesh.Positions)||
                    !mesh.Geometry.Primitives.Single().Indices.SequenceEqual(expectedMesh.Indices))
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
    private static async Task<NativeRigidArchiveBundle> CreatePlacedFixtureAsync(ArchiveSnapshot source,
        NativeRigidMeshRecipe recipe,AssetMemoryBudget budget,CancellationToken token)
    {
        if(recipe.Receipt.ContainerOrdinal!=39059||recipe.Receipt.NativeMeshId!=194069)
            throw new InvalidDataException("Expected pinned menu prop fixture.");
        var owner=new ResourceIdentity(source.IndexContentId,recipe.Receipt.ContainerOrdinal);
        using var lease=await NativeContainerLease.OpenAsync(source,owner,budget,token);
        var mesh=lease.Directory.Objects.Single(f=>f.NativeType==2130&&f.NativeId==recipe.Receipt.NativeMeshId);
        if(!new NativeMeshDataReader().TryRead(mesh,out var metadata,out _,token)||metadata==null)
            throw new InvalidDataException("Original mesh metadata missing.");
        using var gpu=await NativeGpuReader.ReadAsync(lease,mesh.Identity,token);
        var primitive=new NativeMeshGeometryDecoder().Decode(metadata,gpu.Decoded.Value!.DecodedPrefix,0,token).Primitives.Single();
        var placement=NativeRigidPlacementProjection.Inspect(lease.Directory,mesh.Identity,0,primitive.Bounds!,[lease.StoredSource.Extent],token);
        if(placement.CatalogWorld!=Matrix4x4.Identity||!placement.Node.MemberPath!.EndsWith("/2002/15005",StringComparison.Ordinal))
            throw new InvalidDataException("Pinned original placement differs.");
        lease.EnsureUnchanged();
        return await NativeRigidArchivePreview.CreatePlacedAsync(source,recipe,placement.Node,new(.4f,.3f,.2f),budget,token);
    }
    private static async Task<byte[]> ReadRecipe(string path,CancellationToken token)
    {
        var info=new FileInfo(path);
        if(!info.Exists||info.Length is <109 or >17L<<20)throw new InvalidDataException("Recipe input limit.");
        return await File.ReadAllBytesAsync(path,token);
    }
}
