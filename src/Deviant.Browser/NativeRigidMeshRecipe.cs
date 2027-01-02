using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Export.Models;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

/// <summary>Portable exact source identity and authored GLB only. The installed game supplies
/// every original native material, metadata and dependency byte during replay.</summary>
public sealed record NativeRigidMeshReceipt(int Version,string IndexContentId,long CatalogOrdinal,uint CatalogId,
    long ContainerOrdinal,uint ContainerId,uint NativeMeshId,uint AlternativeSize,string CatalogTableSha256,
    string DependencySha256,string OriginalContainerSha256,string OriginalMetadataSha256,string OriginalGpuSha256,
    string AuthoredGlbSha256);

public sealed class NativeRigidMeshRecipe:IDisposable
{
    private const int HeaderLength=80,ManifestLimit=64*1024;
    private static readonly JsonSerializerOptions Json=new(){RespectRequiredConstructorParameters=true,MaxDepth=16};
    private IDisposable? held;
    private readonly byte[] manifest,glb;
    private NativeRigidMeshRecipe(NativeRigidMeshReceipt receipt,byte[] manifest,byte[] glb,IDisposable held)
    {Receipt=receipt;this.manifest=manifest;this.glb=glb;this.held=held;}
    public NativeRigidMeshReceipt Receipt{get;}
    public ReadOnlyMemory<byte> Manifest=>manifest;
    public ReadOnlyMemory<byte> AuthoredGlb=>glb;
    public string NativeWrite=>"Unsupported";
    public string NativeCompatibility=>"Unverified";
    public void Dispose()=>Interlocked.Exchange(ref held,null)?.Dispose();

    /// <summary>Derive, rather than ask the editor to supply, every exact source hash from a
    /// selected current catalog and mesh member. No original archive files are changed.</summary>
    public static async Task<byte[]> CreateForSelectionAsync(ArchiveSnapshot snapshot,ResourceIdentity catalog,
        ResourceIdentity mesh,ReadOnlyMemory<byte> authoredGlb,AssetMemoryBudget budget,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(mesh);ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested();
        if(snapshot.Version!=18||!snapshot.IndexStamp.Reliable||!snapshot.ReliableVolumeStamps||
            catalog.IndexContentId!=snapshot.IndexContentId||mesh.IndexContentId!=snapshot.IndexContentId||
            catalog.MemberPath!=null||mesh.MemberPath==null||authoredGlb.Length is <28 or >AuthoredStaticMeshImporter.MaximumInputBytes)
            throw Bad("Select one current native catalog and mesh with a self-contained GLB.");
        var catalogRow=snapshot.FindRecord(catalog.Ordinal);var containerRow=snapshot.FindRecord(mesh.Ordinal);
        if(catalogRow?.Type!=3||catalogRow.Validity!=ResourceValidity.Valid||
            containerRow?.Type!=29||containerRow.Validity!=ResourceValidity.Valid||containerRow.StoredSize is <32 or >1<<20)
            throw Bad("This mesh does not meet the currently qualified small rigid-container profile.");
        using var input=budget.Reserve(authoredGlb.Length,"authored mesh selection input");
        byte[] authored=authoredGlb.ToArray();
        int recipeVersion;
        using(var imported=AuthoredStaticMeshImporter.ReadGlb(authored,budget.Reserve,token))
            recipeVersion=imported.Geometry.Primitives is [{Positions.Count:24,Indices.Count:36}]?1:2;
        var container=new ResourceIdentity(snapshot.IndexContentId,mesh.Ordinal);
        string catalogHash;
        using(var baseReader=new LocalizationReferenceReader())
        using(var reader=baseReader.CreateBudgetedReader(budget))
        {
            var refs=await reader.ReadAsync(snapshot,catalog,token).ConfigureAwait(false);
            var links=refs.Relationships.Where(x=>x.Reference.ResourceType==29).ToArray();
            if(refs.Status!=LocalizationReferenceReadStatus.Verified||!Digest(refs.ReferenceTableSha256)||
                links is not [var link]||link.Resolution.Status!=ReferenceStatus.Unique||
                link.Resolution.Candidates is not [var target]||target!=container)
                throw Bad("Selected catalog does not uniquely own the selected type-29 container.");
            catalogHash=refs.ReferenceTableSha256!;
        }
        string depHash;string path=Path.ChangeExtension(snapshot.IndexPath,".dep");
        var provider=new FileRevisionProvider();var stamp=provider.Capture(path);
        if(!stamp.Exists||!stamp.Reliable||stamp.Length is <28 or >64L<<20)throw Bad("Exact dependency table unavailable.");
        using(var scratch=budget.Reserve(stamp.Length,"mesh selection dependency digest"))
        {
            byte[] dep=await File.ReadAllBytesAsync(path,token).ConfigureAwait(false);
            if(dep.LongLength!=stamp.Length||provider.Capture(path)!=stamp)throw Bad("Dependency source changed.");
            depHash=Hash(dep);
        }
        NativeRigidMeshReceipt receipt;
        using(var lease=await NativeContainerLease.OpenAsync(snapshot,container,budget,token).ConfigureAwait(false))
        {
            var members=lease.Directory.Objects.Where(x=>x.Identity==mesh&&x.NativeType==2130).ToArray();
            if(members is not [var frame])throw Bad("The selected native mesh member is unavailable or ambiguous.");
            using var gpu=await NativeGpuReader.ReadAsync(lease,mesh,token).ConfigureAwait(false);
            receipt=new(recipeVersion,snapshot.IndexContentId,catalog.Ordinal,catalogRow.Id,container.Ordinal,containerRow.Id,
                frame.NativeId,containerRow.AlternativeSize,catalogHash,depHash,lease.StoredSource.Extent.PayloadSha256!,
                Hash(frame.RawPayload.Span),gpu.PhysicalExtent.PayloadSha256!,Hash(authored));
            lease.EnsureUnchanged();
        }
        // This reopens and validates the actual authored geometry, complete local metadata,
        // exact native DEP inventory and nested GPU buffers before returning recipe bytes.
        return await CreateVerifiedAsync(snapshot,receipt,authored,budget,token).ConfigureAwait(false);
    }
    /// <summary>Verifies the proposed receipt against a fresh local archive before publication.</summary>
    public static async Task<byte[]> CreateVerifiedAsync(ArchiveSnapshot snapshot,NativeRigidMeshReceipt receipt,
        ReadOnlyMemory<byte> authoredGlb,AssetMemoryBudget budget,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();Validate(receipt,authoredGlb.Span);
        byte[] json=JsonSerializer.SerializeToUtf8Bytes(receipt,Json);
        if(json.Length>ManifestLimit)throw Bad("Recipe manifest too large.");
        using var stored=budget.Reserve(checked(3L*authoredGlb.Length+2L*json.Length+HeaderLength),"rigid recipe creation");
        byte[] bytes=new byte[checked(HeaderLength+json.Length+authoredGlb.Length)];
        (receipt.Version==1?"DMSHRCP1"u8:"DMSHRCP2"u8).CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8),json.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12),authoredGlb.Length);
        SHA256.HashData(json).CopyTo(bytes,16);SHA256.HashData(authoredGlb.Span).CopyTo(bytes,48);
        json.CopyTo(bytes,HeaderLength);authoredGlb.Span.CopyTo(bytes.AsSpan(HeaderLength+json.Length));
        using var package=Read(bytes,budget,token);
        _=await package.ReplayArchiveAsync(snapshot,budget,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();return bytes;
    }

    public static NativeRigidMeshRecipe Read(ReadOnlyMemory<byte> bytes,AssetMemoryBudget budget,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var wire=bytes.Span;
        if(wire.Length<HeaderLength+29||wire.Length>HeaderLength+ManifestLimit+AuthoredStaticMeshImporter.MaximumInputBytes||
            (!wire[..8].SequenceEqual("DMSHRCP1"u8)&&!wire[..8].SequenceEqual("DMSHRCP2"u8)))throw Bad("Invalid native mesh recipe header.");
        int wireVersion=wire[7]-(byte)'0';
        int m=BinaryPrimitives.ReadInt32LittleEndian(wire[8..]),g=BinaryPrimitives.ReadInt32LittleEndian(wire[12..]);
        if(m is <1 or >ManifestLimit||g is <28 or >AuthoredStaticMeshImporter.MaximumInputBytes||
            (long)HeaderLength+m+g!=wire.Length)throw Bad("Invalid native mesh recipe extent.");
        var reservation=budget.Reserve(checked(2L*m+g+(1L<<20)),"retained native mesh recipe");
        try
        {
            byte[] json=wire.Slice(HeaderLength,m).ToArray(),body=wire.Slice(HeaderLength+m,g).ToArray();
            if(!SHA256.HashData(json).AsSpan().SequenceEqual(wire.Slice(16,32))||
                !SHA256.HashData(body).AsSpan().SequenceEqual(wire.Slice(48,32)))throw Bad("Recipe digest mismatch.");
            NativeRigidMeshReceipt r;
            try
            {
                using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=16});
                CheckNames(doc.RootElement);
                r=doc.RootElement.Deserialize<NativeRigidMeshReceipt>(Json)??throw Bad("Missing recipe receipt.");
            }
            catch(JsonException e){throw new InvalidDataException("Malformed native mesh recipe manifest.",e);}
            if(r.Version!=wireVersion)throw Bad("Recipe version does not match its header.");
            Validate(r,body);token.ThrowIfCancellationRequested();
            return new(r,json,body,reservation);
        }
        catch{reservation.Dispose();throw;}
    }

    public async Task<DetachedRigidContainerCandidate> ReplayArchiveAsync(ArchiveSnapshot snapshot,AssetMemoryBudget budget,CancellationToken token=default)
    {
        ObjectDisposedException.ThrowIf(held==null,this);token.ThrowIfCancellationRequested();
        var r=Receipt;Validate(r,glb);
        if(snapshot.Version!=18||!snapshot.IndexStamp.Reliable||!snapshot.ReliableVolumeStamps||
            snapshot.IndexContentId!=r.IndexContentId)throw Bad("Local archive identity changed.");
        var catalogRow=snapshot.FindRecord(r.CatalogOrdinal);var containerRow=snapshot.FindRecord(r.ContainerOrdinal);
        if(catalogRow?.Type!=3||catalogRow.Id!=r.CatalogId||catalogRow.Validity!=ResourceValidity.Valid||
            containerRow?.Type!=29||containerRow.Id!=r.ContainerId||containerRow.Validity!=ResourceValidity.Valid||
            containerRow.AlternativeSize!=r.AlternativeSize||containerRow.StoredSize is <32 or >1<<20)
            throw Bad("Local catalog or type-29 row changed.");
        var catalogId=new ResourceIdentity(r.IndexContentId,r.CatalogOrdinal);
        var containerId=new ResourceIdentity(r.IndexContentId,r.ContainerOrdinal);
        var provider=new FileRevisionProvider();string path=Path.ChangeExtension(snapshot.IndexPath,".dep");
        var stamp=provider.Capture(path);
        if(!stamp.Exists||!stamp.Reliable||stamp.Length is <28 or >64L<<20)throw Bad("Local DEP source unavailable.");
        using(var baseReader=new LocalizationReferenceReader())
        using(var catalogReader=baseReader.CreateBudgetedReader(budget))
        {
            var catalog=await catalogReader.ReadAsync(snapshot,catalogId,token).ConfigureAwait(false);
            var expected=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
            var links=catalog.Relationships.Where(x=>x.Reference.ResourceType==29).ToArray();
            if(catalog.Status!=LocalizationReferenceReadStatus.Verified||catalog.Revision!=expected||
                catalog.ReferenceTableSha256!=r.CatalogTableSha256||links is not [var link]||
                link.Reference.Id!=r.ContainerId.ToString(CultureInfo.InvariantCulture)||!link.Evidence.Verified||
                link.Resolution.Status!=ReferenceStatus.Unique||link.Resolution.Candidates is not [var target]||target!=containerId)
                throw Bad("Local COM_CONT ownership changed.");
        }
        using var lease=await NativeContainerLease.OpenAsync(snapshot,containerId,budget,token).ConfigureAwait(false);
        if(lease.StoredSource.Extent.PayloadSha256!=r.OriginalContainerSha256)throw Bad("Local original container digest changed.");
        using(var sourceBudget=budget.Reserve(checked(2L*stamp.Length+(4L<<20)),"native mesh dependency proof"))
        {
            byte[] dep=await File.ReadAllBytesAsync(path,token).ConfigureAwait(false);
            if(dep.LongLength!=stamp.Length||provider.Capture(path)!=stamp||Hash(dep)!=r.DependencySha256)
                throw Bad("Local DEP digest changed.");
            var reader=new SceneDependencyReader();
            var catalogDep=reader.Inspect(dep,snapshot,catalogId,Path.GetFileName(path),token:token).Value??throw Bad("Invalid catalog DEP.");
            var links=catalogDep.References.Where(x=>x.Words.Word0==29&&x.Words.Word1==r.ContainerId).ToArray();
            if(links is not [var link]||link.TopLevelMatch.Status!=ReferenceStatus.Unique||
                link.TopLevelMatch.Candidates is not [var target]||target!=containerId)throw Bad("Local catalog DEP link changed.");
            var nativeDep=reader.Inspect(dep,snapshot,containerId,Path.GetFileName(path),token:token);
            var dcDir=new DcInfoDirectoryReader().Inspect(lease.Segments!.Value!.DecodedPrefix,containerId,lease.Revision,
                [lease.StoredSource.Extent],token:token);
            var proof=new DependencyDirectoryCorrelator().Compare(nativeDep,dcDir,token).Value;
            if(proof is not {SamePairMultiset:true}||proof.Matches.Count!=lease.Directory.Objects.Count||
                proof.Matches.Any(x=>x.Cardinality!=ReferenceStatus.Unique))throw Bad("Local native DEP pair inventory changed.");
        }
        using var imported=AuthoredStaticMeshImporter.ReadGlb(glb,budget.Reserve,token);
        using var encoded=DetachedAuthoredGpuEncoder.Encode(imported.Geometry,imported.SourceSha256,budget.Reserve,
            AuthoredGpuStreamProfile.ObservedRigidSplit,token);
        var result=r.Version==1?DetachedRigidContainerWriter.Rewrite(lease.StoredSource.OriginalBytes.Span,containerId,lease.Revision,
            lease.StoredSource.Extent,r.AlternativeSize,r.NativeMeshId,r.OriginalMetadataSha256,r.OriginalGpuSha256,encoded,token):
            DetachedRigidContainerWriter.RewriteVariable(lease.StoredSource.OriginalBytes.Span,containerId,lease.Revision,
            lease.StoredSource.Extent,r.AlternativeSize,r.NativeMeshId,r.OriginalMetadataSha256,r.OriginalGpuSha256,encoded,token);
        lease.EnsureUnchanged();
        if(provider.Capture(path)!=stamp)throw Bad("Local DEP source changed during replay.");
        token.ThrowIfCancellationRequested();return result;
    }

    private static void Validate(NativeRigidMeshReceipt r,ReadOnlySpan<byte> glb)
    {
        ArgumentNullException.ThrowIfNull(r);
        if(r.Version is not (1 or 2)||r.CatalogOrdinal is <0 or >500000||r.ContainerOrdinal is <0 or >500000||
            r.CatalogOrdinal==r.ContainerOrdinal||r.AlternativeSize is <1 or >1<<20||
            !new[]{r.IndexContentId,r.CatalogTableSha256,r.DependencySha256,r.OriginalContainerSha256,
                r.OriginalMetadataSha256,r.OriginalGpuSha256,r.AuthoredGlbSha256}.All(Digest)||
            glb.Length is <28 or >AuthoredStaticMeshImporter.MaximumInputBytes||
            !glb[..4].SequenceEqual("glTF"u8)||Hash(glb)!=r.AuthoredGlbSha256)
            throw Bad("Malformed or mismatched native mesh recipe receipt.");
    }
    private static void CheckNames(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var p in value.EnumerateObject())
            {if(!names.Add(p.Name))throw Bad("Duplicate native mesh recipe property.");CheckNames(p.Value);}
        }
        else if(value.ValueKind==JsonValueKind.Array)foreach(var child in value.EnumerateArray())CheckNames(child);
    }
    private static bool Digest(string? value)=>value is {Length:64}&&value.All(x=>x is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string Hash(ReadOnlySpan<byte> value)=>Convert.ToHexStringLower(SHA256.HashData(value));
    private static InvalidDataException Bad(string message)=>new(message);
}
