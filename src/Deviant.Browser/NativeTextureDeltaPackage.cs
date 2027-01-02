using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>Content-addressed native texture origin and authored BGRA rectangle. No local path,
/// source mip bytes, or material-slot ownership claim is stored.</summary>
public sealed record NativeTextureDeltaReceipt(int Version, string IndexContentId, long CatalogOrdinal,
    long ContainerOrdinal, string NativeMember, long PayloadOrdinal, uint PayloadId,
    string CatalogSha256, string FileTextSha256, string OriginalEtfSha256, string OriginalMipSha256,
    string EditedMipSha256, int Width, int Height, bool IsSrgb, int X, int Y, int PatchWidth,
    int PatchHeight, string PatchSha256);

public sealed record NativeTextureDeltaReplay(DetachedResizedTextureCandidate Candidate, bool FreshSourceVerified)
{
    public string NativeWrite => "Unsupported";
    public string SharedUseOutsideSelection => "Unresolved";
}

/// <summary>A detached, portable one-rectangle edit for qualified raw BGRA8 single-mip textures.
/// The installed archive must supply the original bytes and exact independently read origin.</summary>
public sealed class NativeTextureDeltaPackage
{
    private const int HeaderLength=44;
    private const int ManifestLimit=64*1024;
    private const int PixelLimit=2048*2048*4;
    private static readonly JsonSerializerOptions Json=new(){ RespectRequiredConstructorParameters=true, MaxDepth=16 };
    public NativeTextureDeltaReceipt Receipt { get; }
    public ReadOnlyMemory<byte> Manifest { get; }
    public ReadOnlyMemory<byte> Pixels { get; }

    private NativeTextureDeltaPackage(NativeTextureDeltaReceipt receipt, byte[] manifest, byte[] pixels)
    { Receipt=receipt; Manifest=manifest; Pixels=pixels; }

    public static byte[] CreateDetached(NativeTextureSource source, int x, int y, int width, int height,
        ReadOnlyMemory<byte> pixels, AssetMemoryBudget budget, CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested();
        var (payload,w,h,length,padded)=Qualify(source);
        CheckPatch(w,h,x,y,width,height,pixels.Length);
        using var scratch=Reserve(budget,payload,padded,pixels.Length);
        var (original,originalHash)=Decode(source,payload,length,padded,token);
        var authored=pixels.ToArray();
        var (desired,edits)=ApplyRectangle(original,w,x,y,width,height,authored,token);
        string editedHash=Hash(desired.AsSpan(0,length));
        if(editedHash==originalHash)throw Invalid("The patch contains no changed pixels.");
        // Refuse unsupported source storage before publishing any package.
        var candidate=Resize(source,payload,padded,edits,desired,editedHash,token);
        if(candidate.ChangedSegments.Count==0)throw Invalid("No resized segment changed.");
        var r=new NativeTextureDeltaReceipt(1,source.Revision.IndexContentId,source.CatalogIdentity.Ordinal,
            source.Container.Identity.Ordinal,source.NativeTextureIdentity!.MemberPath!,payload.Identity.Ordinal,payload.Id,
            source.CatalogSha256,source.MetadataSha256,payload.Sha256,originalHash,editedHash,w,h,
            NativeTextureDecoder.IsSrgb(source),x,y,width,height,Hash(authored));
        ValidateReceipt(r,authored);
        byte[] manifest=JsonSerializer.SerializeToUtf8Bytes(r,Json);
        if(manifest.Length>ManifestLimit)throw Invalid("Delta manifest size limit.");
        byte[] bytes=new byte[checked(HeaderLength+manifest.Length+authored.Length)];
        "DTXDLT01"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8),manifest.Length);
        SHA256.HashData(manifest).CopyTo(bytes,12); manifest.CopyTo(bytes,HeaderLength);
        authored.CopyTo(bytes,HeaderLength+manifest.Length);
        token.ThrowIfCancellationRequested(); return bytes;
    }

    public static NativeTextureDeltaPackage Read(Stream stream, AssetMemoryBudget budget, CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(stream); ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested();
        if(!stream.CanRead||!stream.CanSeek)throw new ArgumentException("A seekable delta stream is required.",nameof(stream));
        long remaining=stream.Length-stream.Position;
        if(remaining<HeaderLength+5 || remaining>HeaderLength+ManifestLimit+PixelLimit)throw Invalid("Delta package size limit.");
        Span<byte> header=stackalloc byte[HeaderLength]; stream.ReadExactly(header);
        int manifestSize=BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        long pixelSize=remaining-HeaderLength-manifestSize;
        if(!header[..8].SequenceEqual("DTXDLT01"u8) || manifestSize is <1 or >ManifestLimit || pixelSize is <4 or >PixelLimit)
            throw Invalid("Invalid delta header.");
        using var scratch=budget.Reserve(checked(2*pixelSize+2L*manifestSize+(1L<<20)),"native texture delta read");
        byte[] manifest=new byte[manifestSize]; stream.ReadExactly(manifest);
        if(!SHA256.HashData(manifest).AsSpan().SequenceEqual(header[12..]))throw Invalid("Delta manifest hash mismatch.");
        NativeTextureDeltaReceipt r;
        try
        {
            using var doc=JsonDocument.Parse(manifest,new JsonDocumentOptions{MaxDepth=16});
            CheckNames(doc.RootElement);
            r=doc.RootElement.Deserialize<NativeTextureDeltaReceipt>(Json)??throw Invalid("Missing delta receipt.");
        }
        catch(JsonException e){throw new InvalidDataException("Malformed delta receipt.",e);}
        byte[] pixels=new byte[checked((int)pixelSize)]; stream.ReadExactly(pixels);
        ValidateReceipt(r,pixels); token.ThrowIfCancellationRequested();
        return new(r,manifest,pixels);
    }

    /// <summary>Reopen the exact catalog/native member from a reliable current local archive.
    /// The same index fingerprint and source hashes can qualify on another installation;
    /// no stale physical stamp or absolute path is carried in the package.</summary>
    public async Task<NativeTextureDeltaReplay> ReplayArchiveAsync(NativeTextureSession textures,
        NativeContainerLease container, AssetMemoryBudget budget, CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(textures); ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested();
        var r=Receipt;
        if(!ReferenceEquals(budget,container.MemoryBudget) || !ReferenceEquals(budget,textures.MemoryBudget) ||
            !container.Snapshot.IndexStamp.Reliable || !container.Snapshot.ReliableVolumeStamps ||
            container.Identity!=new ResourceIdentity(r.IndexContentId,r.ContainerOrdinal) ||
            textures.Revision!=container.Revision || textures.Snapshot.IndexContentId!=r.IndexContentId)
            throw Invalid("The delta is not for this reliable native archive/container.");
        var catalog=new ResourceIdentity(r.IndexContentId,r.CatalogOrdinal);
        var member=container.Identity with{MemberPath=r.NativeMember};
        var estimate=await textures.EstimateNativeSourceAsync(member,catalog,container,token).ConfigureAwait(false);
        if(estimate.Width!=r.Width || estimate.Height!=r.Height || estimate.MipCount!=1 || estimate.RequiredPayloadCount!=1)
            throw Invalid("The current native texture shape changed.");
        using var held=budget.Reserve(estimate.RetainedSourceBytes,"native texture delta source");
        var read=await textures.ReadForNativeAsync(member,catalog,container,token).ConfigureAwait(false);
        var source=read.Source??throw Invalid(read.Reason??"Native delta source unavailable.");
        using var pins=textures.PinSource(source);
        var result=ReplayDetached(source,budget,token);
        using(budget.Reserve(NativeTextureSession.MaximumResourceBytes,"native texture delta source revalidation"))
            await textures.RevalidateAsync(source,token).ConfigureAwait(false);
        container.EnsureUnchanged(); token.ThrowIfCancellationRequested();
        return result with{FreshSourceVerified=true};
    }

    /// <summary>Rebuild from supplied source evidence; not a certification of a physical archive.</summary>
    public NativeTextureDeltaReplay ReplayDetached(NativeTextureSource source, AssetMemoryBudget budget, CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested(); var r=Receipt; ValidateReceipt(r,Pixels.Span);
        var (payload,w,h,length,padded)=Qualify(source);
        if(source.Revision.IndexContentId!=r.IndexContentId || source.CatalogIdentity.Ordinal!=r.CatalogOrdinal ||
            source.Container.Identity.Ordinal!=r.ContainerOrdinal || source.NativeTextureIdentity!.MemberPath!=r.NativeMember ||
            payload.Identity.Ordinal!=r.PayloadOrdinal || payload.Id!=r.PayloadId || source.CatalogSha256!=r.CatalogSha256 ||
            source.MetadataSha256!=r.FileTextSha256 || payload.Sha256!=r.OriginalEtfSha256 ||
            w!=r.Width || h!=r.Height || NativeTextureDecoder.IsSrgb(source)!=r.IsSrgb)
            throw Invalid("The delta source identity or exact stored evidence changed.");
        using var scratch=Reserve(budget,payload,padded,Pixels.Length);
        var (original,originalHash)=Decode(source,payload,length,padded,token);
        if(originalHash!=r.OriginalMipSha256)throw Invalid("The original mip digest changed.");
        var (desired,edits)=ApplyRectangle(original,w,r.X,r.Y,r.PatchWidth,r.PatchHeight,Pixels.Span,token);
        if(Hash(desired.AsSpan(0,length))!=r.EditedMipSha256)throw Invalid("The authored result digest changed.");
        var candidate=Resize(source,payload,padded,edits,desired,r.EditedMipSha256,token);
        return new(candidate,false);
    }

    private static (NativeTexturePayload Payload,int Width,int Height,int Length,int Padded) Qualify(NativeTextureSource source)
    {
        var index=source.Revision.IndexContentId; var m=source.Metadata;
        if(!Digest(index) || source.PreviewDimension!=null || source.CatalogBindingCount!=1 ||
            source.CatalogIdentity.IndexContentId!=index || source.CatalogIdentity.MemberPath!=null || source.CatalogIdentity.Ordinal<0 ||
            source.Container.Type!=29 || source.Container.Identity.IndexContentId!=index || source.Container.Identity.MemberPath!=null ||
            source.Container.Identity.Ordinal<0 || source.NativeTextureIdentity is not { } native ||
            native.IndexContentId!=index || native.Ordinal!=source.Container.Identity.Ordinal || !ValidMember(native.MemberPath) ||
            !Digest(source.CatalogSha256) || !Digest(source.MetadataSha256) || source.MetadataBytes.Length is <112 or >1024 ||
            Hash(source.MetadataBytes.Span)!=source.MetadataSha256 ||
            m.FirstByte!=0 || m.SizeGroupSelector!=1 || m.MipSizeCount!=1 || m.DescriptorCount!=1 ||
            m.PostSelectorBoolean || m.RawPostSelectorBoolean!=0 || m.SkipLodSizeTables ||
            m.RawFixedPrefix84 is not {Length:84} prefix || prefix[13]!=0 || prefix[14]>1 ||
            m.LodDescriptors is not [_] || m.MipByteLengthGroups is not [[var size]] ||
            source.Payloads is not [{Type:2229} payload] || m.References is not [{Sequence:0} link] ||
            link.CatalogOwner!=source.CatalogIdentity || link.CatalogReferenceIndices is not [>=0] ||
            link.Reference.ResourceType!=2229 || link.Reference.Namespace!=IdentifierNamespace.Archive ||
            !uint.TryParse(link.Reference.Id,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out uint referencedId) || referencedId!=payload.Id ||
            link.Resolution.Status!=ReferenceStatus.Unique || link.Resolution.Candidates is not [var target] ||
            target!=payload.Identity || payload.Identity!=source.SelectedIdentity ||
            payload.Identity.IndexContentId!=index || payload.Identity.MemberPath!=null || payload.Identity.Ordinal<0 ||
            m.Mip0Width is 0 or >2048 || m.Mip0Height is 0 or >2048)
            throw Invalid("Unsupported native delta origin: expected a unique raw BGRA8 texture member.");
        int length=checked(m.Mip0Width*m.Mip0Height*4),padded=(length+255)&~255;
        if(size!=length || link.FollowingUInt32!=padded ||
            payload.OriginalBytes.Length is <64 or >TextureBufferPatternInspector.MaximumStoredBytes ||
            payload.Extent.Length!=payload.OriginalBytes.Length || !Digest(payload.Sha256) ||
            payload.Extent.PayloadSha256!=payload.Sha256 || Hash(payload.OriginalBytes.Span)!=payload.Sha256)
            throw Invalid("Native delta payload extent or digest mismatch.");
        return (payload,m.Mip0Width,m.Mip0Height,length,padded);
    }

    private static IDisposable Reserve(AssetMemoryBudget budget, NativeTexturePayload payload, int padded, int patchLength)
        => budget.Reserve(checked((8L<<20)+10L*payload.OriginalBytes.Length+12L*padded+3L*patchLength),"native texture delta replay");

    private static (byte[] Bytes,string Hash) Decode(NativeTextureSource source, NativeTexturePayload payload,
        int length,int padded,CancellationToken token)
    {
        TextureFileTextV24Writer.VerifyOriginal(source.Metadata,source.MetadataBytes.Span,token);
        var parsed=new TextureBufferPatternInspector().Parse(payload.OriginalBytes.Span,payload.Identity,source.Revision,
            payload.Extent,payload.Type,TextureBufferPatternProfile.ObservedEtfSeGsCandidateV1,cancellationToken:token).Value
            ??throw Invalid("Cannot decode the original delta source.");
        var bytes=parsed.Segments.DecodedPrefix;
        if(bytes.Length!=padded)throw Invalid("Native delta decoded allocation changed.");
        var digest=Hash(bytes.AsSpan(0,length));
        CheckDecoded(source,payload,digest,length,token);
        return (bytes,digest);
    }

    private static void CheckDecoded(NativeTextureSource source,NativeTexturePayload payload,string digest,int length,CancellationToken token)
    {
        var decoded=new NativeTextureDecoder().ReadDetailed(source,token);
        if(decoded.Conversion!=null || decoded.Document.Info.Format!=TextureStorageFormat.Bgra8 ||
            decoded.Document.Info.IsSrgb!=NativeTextureDecoder.IsSrgb(source) || decoded.TotalMipCount!=1 ||
            decoded.OmittedMipIndices.Count!=0 || decoded.SupportedMips is not [var mip] || mip.Face!=null ||
            mip.MipIndex!=0 || mip.Width!=source.Metadata.Mip0Width || mip.Height!=source.Metadata.Mip0Height ||
            mip.Identity!=payload.Identity || mip.OriginalSha256!=payload.Sha256 || mip.DecodedSha256!=digest ||
            mip.MipExtent!=new DecodedExtent(payload.Identity,0,length))
            throw Invalid("Native delta does not independently decode to the expected complete mip.");
    }

    private static (byte[] Desired, List<TextureDecodedRangeEdit> Edits) ApplyRectangle(byte[] original,int imageWidth,
        int x,int y,int width,int height,ReadOnlySpan<byte> pixels,CancellationToken token)
    {
        var desired=original.ToArray(); var edits=new List<TextureDecodedRangeEdit>(height);
        for(int row=0;row<height;row++)
        {
            token.ThrowIfCancellationRequested();
            int offset=checked(((y+row)*imageWidth+x)*4),count=checked(width*4);
            var replacement=pixels.Slice(row*count,count);
            if(replacement.SequenceEqual(original.AsSpan(offset,count)))continue;
            edits.Add(new(offset,Hash(original.AsSpan(offset,count)),replacement.ToArray()));
            replacement.CopyTo(desired.AsSpan(offset,count));
        }
        if(edits.Count==0)throw Invalid("The delta contains no changed pixels.");
        return (desired,edits);
    }

    private static DetachedResizedTextureCandidate Resize(NativeTextureSource source,NativeTexturePayload payload,
        int padded,List<TextureDecodedRangeEdit> edits,byte[] desired,string digest,CancellationToken token)
    {
        var candidate=DetachedResizedTextureWriter.Rewrite(payload.OriginalBytes.Span,payload.Identity,
            source.Revision,payload.Extent,payload.Type,padded,edits,token);
        if(candidate.DecodedSha256!=Hash(desired) || candidate.ChangedSegments.Count==0 ||
            Hash(payload.OriginalBytes.Span)!=payload.Sha256)throw Invalid("Delta reconstruction differs from the exact desired allocation.");
        var next=payload with{OriginalBytes=candidate.StoredBytes,Sha256=candidate.CandidateSha256,
            Extent=payload.Extent with{Length=candidate.StoredBytes.Length,PayloadSha256=candidate.CandidateSha256}};
        CheckDecoded(source with{Payloads=[next]},next,digest,source.Metadata.Mip0Width*source.Metadata.Mip0Height*4,token);
        return candidate;
    }

    private static bool ValidMember(string? value)
    {
        if(value is null || value.Length>96)return false;
        var parts=value.Split('/');
        return parts.Length==4 && parts[0]=="dc-object" && parts[2]=="2137" &&
            uint.TryParse(parts[1],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out _) &&
            uint.TryParse(parts[3],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out _);
    }
    private static void ValidateReceipt(NativeTextureDeltaReceipt r,ReadOnlySpan<byte> pixels)
    {
        if(r.Version!=1 || r.CatalogOrdinal<0 || r.ContainerOrdinal<0 || r.PayloadOrdinal<0 ||
            !ValidMember(r.NativeMember) || !new[]{r.IndexContentId,r.CatalogSha256,r.FileTextSha256,r.OriginalEtfSha256,
                r.OriginalMipSha256,r.EditedMipSha256,r.PatchSha256}.All(Digest) ||
            r.OriginalMipSha256==r.EditedMipSha256 || Hash(pixels)!=r.PatchSha256)throw Invalid("Invalid native delta receipt or patch digest.");
        CheckPatch(r.Width,r.Height,r.X,r.Y,r.PatchWidth,r.PatchHeight,pixels.Length);
    }
    private static void CheckPatch(int w,int h,int x,int y,int width,int height,int length)
    {
        if(w is <1 or >2048 || h is <1 or >2048 || x<0 || y<0 || width<1 || height<1 ||
            width>w || height>h || x>w-width || y>h-height || length!=checked(width*height*4))
            throw Invalid("The authored BGRA rectangle is outside its native mip or has an invalid byte count.");
    }
    private static void CheckNames(JsonElement node)
    {
        if(node.ValueKind==JsonValueKind.Object)
        {
            HashSet<string> names=new(StringComparer.Ordinal);
            foreach(var property in node.EnumerateObject())
            { if(!names.Add(property.Name))throw Invalid("Duplicate native delta property."); CheckNames(property.Value); }
        }
        else if(node.ValueKind==JsonValueKind.Array)foreach(var child in node.EnumerateArray())CheckNames(child);
    }
    private static bool Digest(string? value)=>value is {Length:64} && value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static InvalidDataException Invalid(string reason)=>new(reason);
}
