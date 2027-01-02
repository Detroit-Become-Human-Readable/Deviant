using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Numerics;
using Deviant.Formats.Models;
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
    string AuthoredGlbSha256)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public NativeRigidPlacementReceipt? Placement{get;init;}
}
public sealed record NativeRigidPlacementReceipt(int MeshRecipeVersion,uint NodeId,string NodeMemberPath,
    string OriginalNodeSha256,float DeltaX,float DeltaY,float DeltaZ)
{
    [JsonIgnore] public Vector3 Delta=>new(DeltaX,DeltaY,DeltaZ);
}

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
            // V1 is retained only for the exact legacy source and authored shape.
            if(recipeVersion==1&&(lease.Directory.Objects.Count(x=>x.WrapperFlag==1&&x.NativeType is 2130 or 2133)!=2||
                frame.RawHeader.Length!=52||BinaryPrimitives.ReadUInt32LittleEndian(frame.RawHeader.AsSpan(44))!=0||
                !new NativeMeshDataReader().TryRead(frame,out var original,out _,token)||
                original?.VertexBuffers is not [{ElementCount:24}]||original.IndexCounts is not [36]||original.StoredWord!=2139095039||original.TailFlag2!=0||
                original.Groups is not [{Parts:[{Control:393536}]}]))recipeVersion=2;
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
        return await CreateVerifiedWireAsync(snapshot,receipt,json,authoredGlb,budget,token).ConfigureAwait(false);
    }

    /// <summary>Set an absolute offset relative to the original stored local NODE translation.
    /// The exact mesh entity determines the target. Zero restores the underlying mesh-only
    /// version. Unfamiliar additive manifest fields are retained.</summary>
    public async Task<byte[]> WithPlacementAsync(ArchiveSnapshot snapshot,Vector3 delta,AssetMemoryBudget budget,CancellationToken token=default)
    {
        ObjectDisposedException.ThrowIf(held==null,this);token.ThrowIfCancellationRequested();
        var r=Receipt;Validate(r,glb);
        if(!ValidDelta(delta))throw Bad("Placement offset must be finite and within +/-10000.");
        if(snapshot.IndexContentId!=r.IndexContentId)throw Bad("Local archive identity changed.");
        int meshVersion=r.Placement?.MeshRecipeVersion??r.Version;
        NativeRigidPlacementReceipt? move=null;
        if(delta!=Vector3.Zero)
        {
            var owner=new ResourceIdentity(r.IndexContentId,r.ContainerOrdinal);
            using var lease=await NativeContainerLease.OpenAsync(snapshot,owner,budget,token).ConfigureAwait(false);
            if(lease.StoredSource.Extent.PayloadSha256!=r.OriginalContainerSha256)throw Bad("Original placement source changed.");
            var frame=lease.Directory.Objects.SingleOrDefault(f=>f.NativeType==2130&&f.NativeId==r.NativeMeshId)
                ??throw Bad("Original mesh not found.");
            if(!new NativeMeshDataReader().TryRead(frame,out var metadata,out _,token)||metadata==null)
                throw Bad("Original mesh metadata unavailable.");
            using var gpu=await NativeGpuReader.ReadAsync(lease,frame.Identity,token).ConfigureAwait(false);
            var shape=new NativeMeshGeometryDecoder().Decode(metadata,gpu.Decoded.Value!.DecodedPrefix,0,token).Primitives.Single();
            var exact=NativeRigidPlacementProjection.Inspect(lease.Directory,frame.Identity,0,shape.Bounds!,[lease.StoredSource.Extent],token);
            var node=lease.Directory.Objects.Single(f=>f.Identity==exact.Node&&f.NativeType==2002);
            move=new(meshVersion,node.NativeId,node.Identity.MemberPath!,Hash(node.RawPayload.Span),delta.X,delta.Y,delta.Z);
            lease.EnsureUnchanged();
        }
        var next=r with{Version=move==null?meshVersion:3,Placement=move};
        using var jsonDoc=JsonDocument.Parse(manifest);
        using var stream=new MemoryStream();
        using(var writer=new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach(var property in jsonDoc.RootElement.EnumerateObject())
            {
                if(property.Name=="Version")writer.WriteNumber("Version",next.Version);
                else if(property.Name!="Placement")property.WriteTo(writer);
            }
            if(move!=null)
            {
                writer.WritePropertyName("Placement");writer.WriteStartObject();
                using var known=JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(move,Json));
                var names=new HashSet<string>(StringComparer.Ordinal);
                foreach(var property in known.RootElement.EnumerateObject()){names.Add(property.Name);property.WriteTo(writer);}
                if(jsonDoc.RootElement.TryGetProperty("Placement",out var prior)&&prior.ValueKind==JsonValueKind.Object)
                    foreach(var property in prior.EnumerateObject())if(!names.Contains(property.Name))property.WriteTo(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();writer.Flush();
        }
        return await CreateVerifiedWireAsync(snapshot,next,stream.ToArray(),glb,budget,token).ConfigureAwait(false);
    }
    private static async Task<byte[]> CreateVerifiedWireAsync(ArchiveSnapshot snapshot,NativeRigidMeshReceipt receipt,byte[] json,
        ReadOnlyMemory<byte> authoredGlb,AssetMemoryBudget budget,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();Validate(receipt,authoredGlb.Span);
        if(json.Length>ManifestLimit)throw Bad("Recipe manifest too large.");
        using var stored=budget.Reserve(checked(3L*authoredGlb.Length+2L*json.Length+HeaderLength),"rigid recipe creation");
        byte[] bytes=new byte[checked(HeaderLength+json.Length+authoredGlb.Length)];
        (receipt.Version==1?"DMSHRCP1"u8:receipt.Version==2?"DMSHRCP2"u8:"DMSHRCP3"u8).CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8),json.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12),authoredGlb.Length);
        SHA256.HashData(json).CopyTo(bytes,16);SHA256.HashData(authoredGlb.Span).CopyTo(bytes,48);
        json.CopyTo(bytes,HeaderLength);authoredGlb.Span.CopyTo(bytes.AsSpan(HeaderLength+json.Length));
        using var package=Read(bytes,budget,token);
        if(package.Receipt!=receipt)throw Bad("Recipe wire receipt differs.");
        _=await package.ReplayArchiveAsync(snapshot,budget,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();return bytes;
    }

    public static NativeRigidMeshRecipe Read(ReadOnlyMemory<byte> bytes,AssetMemoryBudget budget,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var wire=bytes.Span;
        if(wire.Length<HeaderLength+29||wire.Length>HeaderLength+ManifestLimit+AuthoredStaticMeshImporter.MaximumInputBytes||
            (!wire[..8].SequenceEqual("DMSHRCP1"u8)&&!wire[..8].SequenceEqual("DMSHRCP2"u8)&&!wire[..8].SequenceEqual("DMSHRCP3"u8)))throw Bad("Invalid native mesh recipe header.");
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
        int meshVersion=r.Placement?.MeshRecipeVersion??r.Version;
        var result=meshVersion==1?DetachedRigidContainerWriter.Rewrite(lease.StoredSource.OriginalBytes.Span,containerId,lease.Revision,
            lease.StoredSource.Extent,r.AlternativeSize,r.NativeMeshId,r.OriginalMetadataSha256,r.OriginalGpuSha256,encoded,token):
            DetachedRigidContainerWriter.RewriteVariable(lease.StoredSource.OriginalBytes.Span,containerId,lease.Revision,
            lease.StoredSource.Extent,r.AlternativeSize,r.NativeMeshId,r.OriginalMetadataSha256,r.OriginalGpuSha256,encoded,token);
        if(r.Placement is {} move)
        {
            var part=result.Mesh.Geometry.Primitives.Single();
            var exact=NativeRigidPlacementProjection.Inspect(lease.Directory,result.Mesh.OriginalIdentity,0,part.Bounds!,[lease.StoredSource.Extent],token);
            var node=lease.Directory.Objects.Single(f=>f.Identity==exact.Node&&f.NativeType==2002);
            if(node.Identity.MemberPath!=move.NodeMemberPath||node.NativeId!=move.NodeId||Hash(node.RawPayload.Span)!=move.OriginalNodeSha256)
                throw Bad("Native placement NODE identity or preimage changed.");
            var extent=lease.StoredSource.Extent with{Length=result.StoredBytes.Length,PayloadSha256=result.StoredSha256};
            var translated=DetachedNodeTranslationWriter.Translate(result.StoredBytes.Span,containerId,lease.Revision,extent,
                (uint)result.AlternativeSize,node.Identity,move.OriginalNodeSha256,move.Delta,token);
            result=result with{StoredBytes=translated.StoredBytes,StoredSha256=translated.StoredSha256};
        }
        lease.EnsureUnchanged();
        if(provider.Capture(path)!=stamp)throw Bad("Local DEP source changed during replay.");
        token.ThrowIfCancellationRequested();return result;
    }

    private static void Validate(NativeRigidMeshReceipt r,ReadOnlySpan<byte> glb)
    {
        ArgumentNullException.ThrowIfNull(r);
        if(r.Version is not (1 or 2 or 3)||r.CatalogOrdinal is <0 or >500000||r.ContainerOrdinal is <0 or >500000||
            r.CatalogOrdinal==r.ContainerOrdinal||r.AlternativeSize is <1 or >1<<20||
            !new[]{r.IndexContentId,r.CatalogTableSha256,r.DependencySha256,r.OriginalContainerSha256,
                r.OriginalMetadataSha256,r.OriginalGpuSha256,r.AuthoredGlbSha256}.All(Digest)||
            glb.Length is <28 or >AuthoredStaticMeshImporter.MaximumInputBytes||
            !glb[..4].SequenceEqual("glTF"u8)||Hash(glb)!=r.AuthoredGlbSha256)
            throw Bad("Malformed or mismatched native mesh recipe receipt.");
        if(r.Version==3)
        {
            if(r.Placement is not {} move||move.MeshRecipeVersion is not (1 or 2)||
                string.IsNullOrWhiteSpace(move.NodeMemberPath)||move.NodeMemberPath.Length>256||
                !move.NodeMemberPath.StartsWith("dc-object/",StringComparison.Ordinal)||
                !move.NodeMemberPath.EndsWith("/2002/"+move.NodeId.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal)||
                !Digest(move.OriginalNodeSha256)||!ValidDelta(move.Delta)||move.Delta==Vector3.Zero)
                throw Bad("Malformed or missing native mesh placement receipt.");
        }
        else if(r.Placement!=null)throw Bad("Placement metadata requires a version 3 mesh recipe.");
    }
    private static bool ValidDelta(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z)&&
        Math.Abs(v.X)<=10000&&Math.Abs(v.Y)<=10000&&Math.Abs(v.Z)<=10000;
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
