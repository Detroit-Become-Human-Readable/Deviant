using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Numerics;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Export.Models;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

/// <summary>A local two-row structural fixture. It contains locally reconstructed stock-derived
/// container bytes and must not be redistributed or registered beside the retail index.</summary>
public sealed record NativeRigidArchiveBundle(ReadOnlyMemory<byte> Index,ReadOnlyMemory<byte> Volume,
    ReadOnlyMemory<byte> Dependencies,ResourceRecord CatalogRow,ResourceRecord ContainerRow,
    string CatalogSha256,string ContainerSha256,string IndexSha256,string VolumeSha256,string DependencySha256)
{
    public string NativeWrite=>"Unsupported";
    public string NativeCompatibility=>"Unverified";
    public string SidecarSemantics=>"OpaqueReferenceWordsPreserved";
    public bool RetailIdCollision=>true;
    public bool CanRegisterLive=>false;
}

/// <summary>Builds a bounded detached structural preview of one self-contained type-3 catalog
/// and its type-29 resource. The source is read-only. The original keys and uninterpreted DEP
/// reference words are preserved, so this is not yet a collision-free game mod.</summary>
public static class NativeRigidArchivePreview
{
    private const int Alignment=2048;
    public static async Task<NativeRigidArchiveBundle> CreateAsync(ArchiveSnapshot snapshot,
        NativeRigidMeshRecipe recipe,AssetMemoryBudget budget,CancellationToken token=default)
        => await CreateCoreAsync(snapshot,recipe,budget,null,token).ConfigureAwait(false);

    /// <summary>Compose distinct mesh and optional NODE placement recipes for one exact original catalog and
    /// container in a single detached archive. The order of supplied recipes is immaterial.
    /// No source files are changed and registration beside retail remains unsupported.</summary>
    public static Task<NativeRigidArchiveBundle> CreateBatchAsync(ArchiveSnapshot snapshot,
        IReadOnlyList<NativeRigidMeshRecipe> recipes,AssetMemoryBudget budget,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(recipes);
        ArgumentNullException.ThrowIfNull(budget);token.ThrowIfCancellationRequested();
        var sorted=ValidateBatch(recipes);
        return CreateCoreAsync(snapshot,sorted[0],budget,null,token,sorted);
    }

    internal static NativeRigidMeshRecipe[] ValidateBatch(IReadOnlyList<NativeRigidMeshRecipe> recipes)
    {
        ArgumentNullException.ThrowIfNull(recipes);
        if(recipes.Count is <2 or >16||recipes.Any(x=>x==null))
            throw Bad("Choose between two and sixteen distinct mesh recipes.");
        var sorted=recipes.OrderBy(x=>x.Receipt.NativeMeshId).ToArray();
        var r=sorted[0].Receipt;
        if(sorted.Select(x=>x.Receipt.NativeMeshId).Distinct().Count()!=sorted.Length||
            sorted.Any(x=>x.Receipt.IndexContentId!=r.IndexContentId||
                x.Receipt.CatalogOrdinal!=r.CatalogOrdinal||x.Receipt.CatalogId!=r.CatalogId||
                x.Receipt.ContainerOrdinal!=r.ContainerOrdinal||x.Receipt.ContainerId!=r.ContainerId||
                x.Receipt.AlternativeSize!=r.AlternativeSize||
                x.Receipt.CatalogTableSha256!=r.CatalogTableSha256||
                x.Receipt.DependencySha256!=r.DependencySha256||
                x.Receipt.OriginalContainerSha256!=r.OriginalContainerSha256))
            throw Bad("Batch recipes must select different meshes of the same exact original container.");
        if(sorted.Any(x=>x.Receipt.Version!=2&&
            !(x.Receipt.Version==3&&x.Receipt.Placement is {MeshRecipeVersion:2})))
            throw Bad("Batch requires variable mesh recipes, optionally with qualified NODE placement.");
        var placed=sorted.Where(x=>x.Receipt.Placement!=null).Select(x=>x.Receipt.Placement!).ToArray();
        if(placed.Select(x=>x.NodeId).Distinct().Count()!=placed.Length||
            placed.Select(x=>x.NodeMemberPath).Distinct(StringComparer.Ordinal).Count()!=placed.Length)
            throw Bad("Batch recipes cannot edit the same native NODE twice.");
        return sorted;
    }

    private static async Task<DetachedRigidContainerCandidate> ReplayBatchAsync(ArchiveSnapshot snapshot,
        NativeRigidMeshRecipe[] recipes,AssetMemoryBudget budget,CancellationToken token)
    {
        var first=recipes[0].Receipt;
        var owner=new ResourceIdentity(first.IndexContentId,first.ContainerOrdinal);
        // Verify ALL independent receipts against the original archive before composing
        // any changes. A stale receipt cannot become valid against another recipe's result.
        using var scratch=budget.Reserve(checked((recipes.Length+2L)*(2L<<20)),"detached mesh batch");
        var expected=new Dictionary<uint,DetachedSimpleRigidMeshCandidate>();
        foreach(var recipe in recipes)
        {
            token.ThrowIfCancellationRequested();
            var verified=await recipe.ReplayArchiveAsync(snapshot,budget,token).ConfigureAwait(false);
            expected.Add(recipe.Receipt.NativeMeshId,verified.Mesh);
        }
        using var lease=await NativeContainerLease.OpenAsync(snapshot,owner,budget,token).ConfigureAwait(false);
        var original=lease.StoredSource.Extent;
        if(original.PayloadSha256!=first.OriginalContainerSha256)
            throw Bad("Original batch source changed.");
        ReadOnlyMemory<byte> current=lease.StoredSource.OriginalBytes;
        var currentExtent=original;
        uint alternative=first.AlternativeSize;
        DetachedRigidContainerCandidate? result=null;
        foreach(var recipe in recipes)
        {
            token.ThrowIfCancellationRequested();
            var r=recipe.Receipt;
            using var imported=AuthoredStaticMeshImporter.ReadGlb(recipe.AuthoredGlb,budget.Reserve,token);
            using var encoded=DetachedAuthoredGpuEncoder.Encode(imported.Geometry,imported.SourceSha256,
                budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit,token);
            result=DetachedRigidContainerWriter.RewriteVariable(current.Span,owner,lease.Revision,
                currentExtent,alternative,r.NativeMeshId,r.OriginalMetadataSha256,r.OriginalGpuSha256,encoded,token);
            var wanted=expected[r.NativeMeshId];
            if(!result.Mesh.MetadataBytes.Span.SequenceEqual(wanted.MetadataBytes.Span)||
                !result.Mesh.GpuPackageBytes.Span.SequenceEqual(wanted.GpuPackageBytes.Span))
                throw Bad("Batch selected mesh differs from its independent replay.");
            current=result.StoredBytes;alternative=(uint)result.AlternativeSize;
            currentExtent=original with{Length=current.Length,PayloadSha256=result.StoredSha256};
        }
        // Apply the separately validated exact NODE preimages only after every
        // mesh rewrite has succeeded. NODE translation changes no GPU payloads.
        foreach(var recipe in recipes.Where(x=>x.Receipt.Placement!=null))
        {
            token.ThrowIfCancellationRequested();
            var move=recipe.Receipt.Placement!;
            var node=lease.Directory.Objects.SingleOrDefault(f=>f.NativeType==2002&&
                f.NativeId==move.NodeId&&f.Identity.MemberPath==move.NodeMemberPath)
                ??throw Bad("Original batch placement NODE unavailable.");
            if(Hash(node.RawPayload.Span)!=move.OriginalNodeSha256)
                throw Bad("Original batch placement NODE changed.");
            var translated=DetachedNodeTranslationWriter.Translate(current.Span,owner,lease.Revision,currentExtent,
                alternative,node.Identity,move.OriginalNodeSha256,move.Delta,token);
            if(translated.AlternativeSize!=alternative||translated.StoredBytes.Length>1<<20)
                throw Bad("Combined batch placement exceeds qualified profile.");
            current=translated.StoredBytes;
            currentExtent=original with{Length=current.Length,PayloadSha256=translated.StoredSha256};
            result=(result??throw Bad("Missing batch geometry.")) with{StoredBytes=current,StoredSha256=translated.StoredSha256};
        }
        // Every rewrite verifies all unselected metadata and GPU bytes against its
        // predecessor. Distinct IDs and exact independent preimages prevent overwrite.
        lease.EnsureUnchanged();
        token.ThrowIfCancellationRequested();
        return result??throw Bad("Empty batch.");
    }
    /// <summary>Local structural archive proof of the combined authored mesh and selected
    /// NODE translation. Original native identities still collide and the archive cannot
    /// register live; this does not change the portable mesh recipe or source game.</summary>
    public static Task<NativeRigidArchiveBundle> CreatePlacedAsync(ArchiveSnapshot snapshot,
        NativeRigidMeshRecipe recipe,ResourceIdentity node,Vector3 localDelta,AssetMemoryBudget budget,CancellationToken token=default)
        =>CreateCoreAsync(snapshot,recipe,budget,(node,localDelta),token);

    private static async Task<NativeRigidArchiveBundle> CreateCoreAsync(ArchiveSnapshot snapshot,
        NativeRigidMeshRecipe recipe,AssetMemoryBudget budget,(ResourceIdentity Node,Vector3 Delta)? placement,CancellationToken token,NativeRigidMeshRecipe[]? batch=null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(budget);token.ThrowIfCancellationRequested();
        var r=recipe.Receipt;
        if(snapshot.IndexContentId!=r.IndexContentId||snapshot.Version!=18)throw Bad("Foreign source archive.");
        var catalog=snapshot.FindRecord(r.CatalogOrdinal)??throw Bad("Catalog unavailable.");
        var container=snapshot.FindRecord(r.ContainerOrdinal)??throw Bad("Container unavailable.");
        if(catalog.Type!=3||catalog.Id!=r.CatalogId||catalog.StoredSize!=45||catalog.AlternativeSize!=0||
            container.Type!=29||container.Id!=r.ContainerId||container.AlternativeSize!=r.AlternativeSize||
            catalog.Flags!=1||container.Flags!=1||catalog.Offset%Alignment!=0||container.Offset%Alignment!=0)
            throw Bad("Only the complete observed one-reference PC v18 catalog profile is qualified.");
        var rebuilt=batch==null?await recipe.ReplayArchiveAsync(snapshot,budget,token).ConfigureAwait(false):await ReplayBatchAsync(snapshot,batch,budget,token).ConfigureAwait(false);
        if((r.Version==1&&rebuilt.AlternativeSize!=r.AlternativeSize)||rebuilt.AlternativeSize is <1 or >1<<20||rebuilt.StoredBytes.Length>1<<20)throw Bad("Native resource exceeds the detached profile.");
        if(placement is {} move)
        {
            if(r.Placement!=null)throw Bad("A placed recipe cannot receive a second placement override.");
            var identity=new ResourceIdentity(snapshot.IndexContentId,container.Ordinal);
            if(move.Node.IndexContentId!=identity.IndexContentId||move.Node.Ordinal!=identity.Ordinal||move.Node.MemberPath==null)
                throw Bad("Selected placement NODE is from another native container.");
            using var source=await NativeContainerLease.OpenAsync(snapshot,identity,budget,token).ConfigureAwait(false);
            if(source.StoredSource.Extent.PayloadSha256!=r.OriginalContainerSha256)
                throw Bad("Original placement source changed.");
            var frame=source.Directory.Objects.SingleOrDefault(f=>f.Identity==move.Node&&f.NativeType==2002)
                ??throw Bad("Selected placement NODE unavailable.");
            var original=source.StoredSource.Extent with{Length=rebuilt.StoredBytes.Length,PayloadSha256=rebuilt.StoredSha256};
            var translated=DetachedNodeTranslationWriter.Translate(rebuilt.StoredBytes.Span,identity,source.Revision,original,
                (uint)rebuilt.AlternativeSize,move.Node,Hash(frame.RawPayload.Span),move.Delta,token);
            if(translated.AlternativeSize!=rebuilt.AlternativeSize||translated.StoredBytes.Length>1<<20)
                throw Bad("Combined detached placement exceeds qualified profile.");
            rebuilt=rebuilt with{StoredBytes=translated.StoredBytes,StoredSha256=translated.StoredSha256};
            source.EnsureUnchanged();
        }
        var catalogId=new ResourceIdentity(snapshot.IndexContentId,catalog.Ordinal);
        var containerId=new ResourceIdentity(snapshot.IndexContentId,container.Ordinal);
        var resourceResolver=new ArchiveResourceResolver(snapshot);
        byte[] catalogBytes=await resourceResolver.ReadAsync(catalogId,0,45,token).ConfigureAwait(false);
        if(!catalogBytes.AsSpan(0,8).SequenceEqual("COM_CONT"u8)||U32(catalogBytes,8)!=6||
            U32(catalogBytes,12)!=13||U32(catalogBytes,16)!=1||U32(catalogBytes,20)!=29||
            U32(catalogBytes,24)!=container.Id||catalogBytes[28]!=1||
            !catalogBytes.AsSpan(29,8).SequenceEqual("LOADCONT"u8)||U32(catalogBytes,37)!=2||
            U32(catalogBytes,41)!=0||Hash(catalogBytes.AsSpan(0,29))!=r.CatalogTableSha256)
            throw Bad("Catalog contains unqualified fields or external resource references.");
        string path=Path.ChangeExtension(snapshot.IndexPath,".dep");
        var provider=new FileRevisionProvider();var stamp=provider.Capture(path);
        if(!stamp.Exists||!stamp.Reliable||stamp.Length is <28 or >64L<<20)throw Bad("Dependency source unavailable.");
        byte[] owner1,owner2;
        using(var scratch=budget.Reserve(checked(2*stamp.Length+(4L<<20)),"detached archive dependency source"))
        {
            byte[] dep=await File.ReadAllBytesAsync(path,token).ConfigureAwait(false);
            if(dep.LongLength!=stamp.Length||provider.Capture(path)!=stamp||Hash(dep)!=r.DependencySha256)
                throw Bad("Dependency source changed.");
            var reader=new SceneDependencyReader();
            var c=reader.Inspect(dep,snapshot,catalogId,Path.GetFileName(path),token:token).Value??throw Bad("Catalog DEP invalid.");
            var n=reader.Inspect(dep,snapshot,containerId,Path.GetFileName(path),token:token).Value??throw Bad("Native DEP invalid.");
            if(c.References is not [var link]||link.Words.Word0!=29||link.Words.Word1!=container.Id||
                link.TopLevelMatch.Status!=ReferenceStatus.Unique||link.TopLevelMatch.Candidates is not [var found]||found!=containerId)
                throw Bad("Catalog dependency closure includes another top-level resource.");
            if(n.References.Count is <1 or >128||n.References.Any(x=>x.TopLevelMatch.Status!=ReferenceStatus.Missing))
                throw Bad("Container dependency closure includes unqualified top-level resources.");
            owner1=dep.AsSpan(checked((int)c.OwnerExtent.Offset),checked((int)c.OwnerExtent.Length)).ToArray();
            owner2=dep.AsSpan(checked((int)n.OwnerExtent.Offset),checked((int)n.OwnerExtent.Length)).ToArray();
        }
        var result=Assemble(snapshot,catalog,container,catalogBytes,rebuilt,owner1,owner2,token);
        if(provider.Capture(path)!=stamp||provider.Capture(snapshot.IndexPath)!=snapshot.IndexStamp||
            snapshot.Volumes.Any(v=>provider.Capture(v.FilePath)!=v.Stamp))
            throw Bad("Source archive changed during detached assembly.");
        token.ThrowIfCancellationRequested();return result;
    }

    private static NativeRigidArchiveBundle Assemble(ArchiveSnapshot snapshot,ResourceRecord catalog,ResourceRecord container,
        byte[] catalogBytes,DetachedRigidContainerCandidate rebuilt,byte[] owner1,byte[] owner2,CancellationToken token)
    {
        ValidateOwner(owner1,catalog);ValidateOwner(owner2,container);
        var newCatalog=catalog with{Ordinal=0,Offset=0,Package=0,VolumeName="preview.dat"};
        var newContainer=container with{Ordinal=1,Offset=Alignment,StoredSize=rebuilt.StoredBytes.Length,AlternativeSize=(uint)rebuilt.AlternativeSize,
            Package=0,VolumeName="preview.dat"};
        byte[] index=new byte[IndexLayout.HeaderLength+2*IndexLayout.RecordLength];
        IndexLayout.WriteHeader(index.AsSpan(0,IndexLayout.HeaderLength),snapshot.Version,
            snapshot.UnknownHeaderWord,snapshot.ReservedHeaderBytes,2);
        IndexLayout.WriteRecord(index.AsSpan(IndexLayout.HeaderLength,IndexLayout.RecordLength),newCatalog,0);
        IndexLayout.WriteRecord(index.AsSpan(IndexLayout.HeaderLength+IndexLayout.RecordLength,IndexLayout.RecordLength),newContainer,1);
        byte[] volume=new byte[checked(Alignment+rebuilt.StoredBytes.Length)];
        catalogBytes.CopyTo(volume,0);rebuilt.StoredBytes.Span.CopyTo(volume.AsSpan(Alignment));
        byte[] dep=new byte[checked(28+owner1.Length+owner2.Length)];
        IndexLayout.Magic.CopyTo(dep);BinaryPrimitives.WriteUInt32BigEndian(dep.AsSpan(20),18);
        BinaryPrimitives.WriteUInt32BigEndian(dep.AsSpan(24),2);
        owner1.CopyTo(dep,28);owner2.CopyTo(dep,28+owner1.Length);
        if(IndexLayout.ReadRecord(index.AsSpan(IndexLayout.HeaderLength,IndexLayout.RecordLength),0,"preview")!=newCatalog||
            IndexLayout.ReadRecord(index.AsSpan(IndexLayout.HeaderLength+IndexLayout.RecordLength,IndexLayout.RecordLength),1,"preview")!=newContainer||
            !volume.AsSpan(0,catalogBytes.Length).SequenceEqual(catalogBytes)||
            !volume.AsSpan(Alignment).SequenceEqual(rebuilt.StoredBytes.Span)||
            volume.AsSpan(catalogBytes.Length,Alignment-catalogBytes.Length).ContainsAnyExcept((byte)0))
            throw Bad("Detached archive assembly differs.");
        token.ThrowIfCancellationRequested();
        return new(index,volume,dep,newCatalog,newContainer,Hash(catalogBytes),rebuilt.StoredSha256,
            Hash(index),Hash(volume),Hash(dep));
    }
    private static void ValidateOwner(ReadOnlySpan<byte> owner,ResourceRecord row)
    {
        if(owner.Length<16||(owner.Length-16)%20!=0||B32(owner,0)!=row.Type||B32(owner,4)!=row.Flags||
            B32(owner,8)!=row.Id||B32(owner,12)!=(owner.Length-16)/20)
            throw Bad("Original dependency owner extent differs.");
    }
    private static uint U32(ReadOnlySpan<byte> b,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    private static uint B32(ReadOnlySpan<byte> b,int at)=>BinaryPrimitives.ReadUInt32BigEndian(b[at..]);
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    private static InvalidDataException Bad(string text)=>new(text);
}
