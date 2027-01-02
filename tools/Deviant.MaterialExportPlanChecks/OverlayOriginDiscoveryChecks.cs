using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Containers;
using Deviant.Formats.Textures;

internal static class OverlayOriginDiscoveryChecks
{
    private sealed class ReadCapException(string message) : Exception(message);
    // Bounded prefix discovery only; a candidate is not a proven binding or a writable texture.
    internal static async Task RunAsync(string indexPath, bool medium = false)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        if(!snapshot.IndexStamp.Reliable || !snapshot.ReliableVolumeStamps)throw new InvalidDataException("Unreliable archive stamp.");
        var budget=new AssetMemoryBudget(384L<<20);
        long charged=0;
        using var admission=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0 || Interlocked.Add(ref charged,n)>256L<<20)throw new ReadCapException("Discovery read cap: "+stage);
        });
        long min=medium?131072:0, max=medium?524288:131072;
        var rows=snapshot.Records.Where(r=>r.Type==29 && r.Validity==ResourceValidity.Valid && r.StoredSize>min && r.StoredSize<=max).ToArray();
        await using var pin=ArchiveSourceSession.Acquire(snapshot,budget.Reserve);
        int checkedRows=0,omitted=0,frames=0,raw=0,single=0,exact=0; bool capped=false;
        var layouts=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var row in rows.OrderBy(r=>r.Package).ThenBy(r=>r.Offset))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var lease=await NativeContainerLease.OpenMetadataAsync(snapshot,new(snapshot.IndexContentId,row.Ordinal),budget,token);
                foreach(var f in lease.Directory.Objects.Where(f=>f.NativeType==2137))
                {
                    frames++;
                    if(!new NativeCommonPrefixReader().TryRead(f,out var p,out _,token) || p==null ||
                        p.NextClassOffset<0 || p.NextClassOffset>f.RawPayload.Length-96)continue;
                    var b=f.RawPayload.Span[p.NextClassOffset..];
                    if(!b[..8].SequenceEqual("FILETEXT"u8) || BinaryPrimitives.ReadUInt32LittleEndian(b[8..])!=24 || b[12]!=0)continue;
                    raw++;
                    string layout=$"mips={b[19]} group={b[24]} skip={b[25]} srgb={b[26]}"; layouts[layout]=layouts.GetValueOrDefault(layout)+1;
                    int w=BinaryPrimitives.ReadUInt16LittleEndian(b[13..]), h=BinaryPrimitives.ReadUInt16LittleEndian(b[15..]);
                    if(b[19]!=1 || b[24]!=1 || b[25]!=0 || b[26]>1 || w is <1 or >2048 || h is <1 or >2048)continue;
                    single++;
                    if(b.Length<125 || b[96]!=1 || b[98]!=1 || b[106]!=0 ||
                        BinaryPrimitives.ReadUInt32LittleEndian(b[109..])!=w*h*4 ||
                        BinaryPrimitives.ReadUInt32LittleEndian(b[113..])!=2229 ||
                        BinaryPrimitives.ReadUInt32LittleEndian(b[121..])!=(w*h*4+255&~255))continue;
                    exact++;
                    if(exact<=64)Console.WriteLine($"HINT container={row.Ordinal}/{row.Id} member={f.Identity.MemberPath} {w}x{h} srgb={b[26]} payload={BinaryPrimitives.ReadUInt32LittleEndian(b[117..])}");
                }
                lease.EnsureUnchanged();
                checkedRows++;
            }
            catch(ReadCapException){capped=true;break;}
            catch(ArchiveException e) when(e.Code!="SourceChanged"){omitted++;}
            catch(InvalidDataException){omitted++;}
        }
        await pin.DisposeAsync();
        if(budget.UsedBytes!=0)throw new InvalidDataException("Discovery leaked memory.");
        foreach(var (layout,count) in layouts.OrderByDescending(x=>x.Value).Take(24))Console.WriteLine($"RAW {layout} count={count}");
        Console.WriteLine($"SCOPE {checkedRows}/{rows.Length} containers ({min}..{max}], omitted={omitted}, capped={capped}, frames={frames}, raw-format hints={raw}, single-mip hints={single}, exact prefix hints={exact}, charged={charged}, peak={budget.PeakBytes}");
    }
    internal static async Task InspectPinnedAsync(string indexPath)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token=timeout.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        if(snapshot.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4" ||
            !snapshot.IndexStamp.Reliable || !snapshot.ReliableVolumeStamps)throw new InvalidDataException("Unexpected pinned archive.");
        var budget=new AssetMemoryBudget(512L<<20);
        long charged=0;
        using var admission=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>
        {
            if(n<=0 || Interlocked.Add(ref charged,n)>128L<<20)throw new InvalidOperationException("Pinned overlay read cap: "+stage);
        });
        var catalog=new ResourceIdentity(snapshot.IndexContentId,81035);
        var container=new ResourceIdentity(snapshot.IndexContentId,81036);
        var rev=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
        {
            await using var pin=ArchiveSourceSession.Acquire(snapshot,budget.Reserve);
            await using var refs=new CatalogReferenceProvider(snapshot,budget);
            await using var catalogs=new TextureCatalogSession(snapshot,rev,referenceProvider:refs);
            using var pause=catalogs.PauseBackgroundDiscovery();
            await using var textures=new NativeTextureSession(catalogs);
            using var lease=await NativeContainerLease.OpenMetadataAsync(snapshot,container,budget,token);
            using var scratch=budget.Reserve((32L<<20)+lease.Directory.RawBody.Length*3L,"pinned overlay source inspection");
            var census=NativeMaterialBindingCensusReader.ReadDirectory(lease.Directory,lease.SourceExtents,token:token);
            foreach(var (member,ordinal,id,width,sha) in new (string,long,uint,int,string)[]{
                ("dc-object/19/2137/251059",81174,76057,256,"cdf5cb8f89798a7cad53f74c2489da0017db493af360e8950a7c691b21c5bbe8"),
                ("dc-object/57/2137/268809",81177,107946,2048,"be2bf35a71c4ee6c2cc4054f1ec546b6b823ec5f2acb44a6d6bdec823adcb3e8")})
            {
                var native=container with{MemberPath=member};
                var uses=census.PrimitiveSlots.Where(u=>u.Status==NativeStoredBindingStatus.Unique && u.TextureCandidates.SequenceEqual([native])).Take(16).ToArray();
                Console.WriteLine($"USES {member} {uses.Length} (bounded 16)");
                foreach(var use in uses)Console.WriteLine($"  {use.Mesh.MemberPath} group={use.Group} part={use.Primitive} slot={use.Slot}");
                var estimate=await textures.EstimateNativeSourceAsync(native,catalog,lease,token);
                using var held=budget.Reserve(estimate.RetainedSourceBytes,"pinned texture source");
                var read=await textures.ReadForNativeAsync(native,catalog,lease,token);
                var source=read.Source??throw new InvalidDataException(read.Reason);
                if(source.Payloads is not [var payload] || payload.Identity.Ordinal!=ordinal || payload.Id!=id || payload.Sha256!=sha ||
                    source.CatalogSha256!="e5a06e3b7f29408374992739f8a43eca7fd8caa90c2b208ae3ed2ee24731cdef")throw new InvalidDataException("Pinned texture source changed.");
                using (budget.Reserve(NativeTextureSession.MaximumResourceBytes,"pinned texture revalidation"))
                    await textures.RevalidateAsync(source,token);
                var decoder=new NativeTextureDecoder();
                using var decodeMemory=budget.Reserve(decoder.EstimateWorkingSetBytes(source),"pinned texture mip");
                var decoded=decoder.ReadDetailed(source,token);
                if(decoded.Document.Info.Format!=TextureStorageFormat.Bgra8 || decoded.TotalMipCount!=1 || decoded.OmittedMipIndices.Count!=0 ||
                    decoded.SupportedMips is not [var mip] || mip.Width!=width || mip.Height!=width)
                    throw new InvalidDataException("Expected actual complete BGRA8 single mip.");
                int padded=checked((int)source.Metadata.References.Single().FollowingUInt32);
                using var etfMemory=budget.Reserve(checked(payload.OriginalBytes.Length*3L+padded*4L+(1L<<20)),"pinned ETF segment inspection");
                var parsed=new TextureBufferPatternInspector().Parse(payload.OriginalBytes.Span,payload.Identity,rev,payload.Extent,payload.Type,
                    TextureBufferPatternProfile.ObservedEtfSeGsCandidateV1,cancellationToken:token).Value??throw new InvalidDataException("ETF format unsupported.");
                int literal=parsed.Segments.Chunks.Count(c=>(c.EncodedOffsetTag&1)==0);
                Console.WriteLine($"STOCK {member} {width}x{width} srgb={decoded.Document.Info.IsSrgb} parts={parsed.Segments.Chunks.Count} literal={literal} compressed={parsed.Segments.Chunks.Count-literal} mip={mip.DecodedSha256} filetext={source.MetadataSha256}");
                // The small actual stock BGRA8 has only compressed segments. Try a bounded tiny
                // detached edit; each successful exact fit must decode to the independently edited pixels.
                if(width==256)
                {
                    using var editBudget=budget.Reserve(24L<<20,"bounded actual compressed candidate");
                    int attempts=0,successes=0;
                    foreach(int offset in new[]{0,4*17,4*255,65536+4*17,131072+4*33,196608+4*65})
                    {
                        token.ThrowIfCancellationRequested(); attempts++;
                        var originalPixel=parsed.Segments.DecodedPrefix.AsSpan(offset,4).ToArray();
                        var changedPixel=originalPixel.ToArray();changedPixel[0]^=1;
                        string Hash(ReadOnlySpan<byte> x)=>Convert.ToHexStringLower(SHA256.HashData(x));
                        try
                        {
                            var candidate=DetachedTextureBufferWriter.RewriteExactRanges(payload.OriginalBytes.Span,payload.Identity,
                                rev,payload.Extent,payload.Type,padded,[new(offset,Hash(originalPixel),changedPixel)],token);
                            var expected=parsed.Segments.DecodedPrefix.ToArray(); changedPixel.CopyTo(expected.AsSpan(offset));
                            var next=payload with{OriginalBytes=candidate.StoredBytes,Sha256=candidate.CandidateSha256,
                                Extent=payload.Extent with{PayloadSha256=candidate.CandidateSha256}};
                            var after=decoder.ReadDetailed(source with{Payloads=[next]},token);
                            if(candidate.StoredBytes.Length!=payload.OriginalBytes.Length || candidate.ChangedCompressedSegments.Count!=1 ||
                                candidate.ChangedLiteralSegments.Count!=0 || candidate.DecodedSha256!=Hash(expected) ||
                                after.SupportedMips.Single().DecodedSha256!=Hash(expected.AsSpan(0,width*width*4)) ||
                                Hash(payload.OriginalBytes.Span)!=sha)throw new InvalidDataException("Actual detached edit did not preserve exact extent/pixels.");
                            successes++;
                            Console.WriteLine($"EXACT COMPRESSED FIT offset={offset} segment={candidate.ChangedCompressedSegments[0]} stored={candidate.StoredBytes.Length} sha={candidate.CandidateSha256} mip={after.SupportedMips.Single().DecodedSha256}");
                        }
                        catch(TextureFormatException error){Console.WriteLine($"NO EXACT FIT offset={offset}: {error.Message}");}
                    }
                    Console.WriteLine($"REAL DETACHED SMALL EDITS {successes}/{attempts}; original storage unchanged. No package/load claim.");
                    // A visibly distinct 64x64 authored patch spans two compressed segments.
                    // Its expected decoded bytes are computed independently before resizing.
                    var desired=parsed.Segments.DecodedPrefix.ToArray();
                    for(int y=40;y<104;y++)for(int x=40;x<104;x++)
                    {
                        int k=(y*width+x)*4;
                        desired[k]=(byte)((x/8+y/8)%2==0?0xe0:0x20);
                        desired[k+1]=0x60;desired[k+2]=0xf8;desired[k+3]=255;
                    }
                    string Digest(ReadOnlySpan<byte> x)=>Convert.ToHexStringLower(SHA256.HashData(x));
                    var resized=DetachedResizedTextureWriter.Rewrite(payload.OriginalBytes.Span,payload.Identity,rev,payload.Extent,
                        payload.Type,padded,[new(0,mip.DecodedSha256,desired)],token);
                    var resizedPayload=payload with{OriginalBytes=resized.StoredBytes,Sha256=resized.CandidateSha256,
                        Extent=payload.Extent with{Length=resized.StoredBytes.Length,PayloadSha256=resized.CandidateSha256}};
                    var resizedDecoded=decoder.ReadDetailed(source with{Payloads=[resizedPayload]},token);
                    if(resized.StoredBytes.Length==payload.OriginalBytes.Length || !resized.ChangedSegments.SequenceEqual([0,1]) ||
                        resizedDecoded.SupportedMips.Single().DecodedSha256!=Digest(desired) || resized.DecodedSha256!=Digest(desired) ||
                        Digest(payload.OriginalBytes.Span)!=sha)throw new InvalidDataException("Actual resized candidate failed exact desired pixel/extent proof.");
                    Console.WriteLine($"PASS ACTUAL RESIZE {payload.OriginalBytes.Length}->{resized.StoredBytes.Length} bytes, 4096 authored pixels, changed segments={string.Join(',',resized.ChangedSegments)}, ETF {resized.CandidateSha256}, mip {resized.DecodedSha256}; stock hash unchanged.");
                    // A portable delta includes only the authored 64x64 rectangle, never a stock mip/ETF.
                    byte[] rectangle=new byte[64*64*4];
                    for(int y=0;y<64;y++)desired.AsSpan(((y+40)*width+40)*4,64*4).CopyTo(rectangle.AsSpan(y*64*4));
                    byte[] packageBytes=NativeTextureDeltaPackage.CreateDetached(source,40,40,64,64,rectangle,budget,token);
                    using var deltaStream=new MemoryStream(packageBytes);
                    var delta=NativeTextureDeltaPackage.Read(deltaStream,budget,token);
                    if(packageBytes.Length>=payload.OriginalBytes.Length || !delta.Pixels.Span.SequenceEqual(rectangle) ||
                        delta.Receipt.IndexContentId!=snapshot.IndexContentId || delta.Receipt.NativeMember!=member ||
                        delta.Receipt.OriginalMipSha256!=mip.DecodedSha256 || delta.Receipt.EditedMipSha256!=Digest(desired))
                        throw new InvalidDataException("Portable delta receipt/size is wrong.");
                    var replay=await delta.ReplayArchiveAsync(textures,lease,budget,token);
                    if(!replay.FreshSourceVerified || replay.Candidate.CandidateSha256!=resized.CandidateSha256 ||
                        !replay.Candidate.StoredBytes.Span.SequenceEqual(resized.StoredBytes.Span) || replay.NativeWrite!="Unsupported")
                        throw new InvalidDataException("Portable actual replay changed the authored candidate.");
                    var corrupt=packageBytes.ToArray(); corrupt[^1]^=1;
                    try { NativeTextureDeltaPackage.Read(new MemoryStream(corrupt),budget,token);throw new Exception("Corrupt patch accepted."); }
                    catch(InvalidDataException){}
                    try { delta.ReplayDetached(source with{MetadataSha256=new string('0',64)},budget,token);throw new Exception("Stale metadata accepted."); }
                    catch(InvalidDataException){}
                    try { NativeTextureDeltaPackage.CreateDetached(source,255,255,2,2,new byte[16],budget,token);throw new Exception("Out-of-bounds patch accepted."); }
                    catch(InvalidDataException){}
                    Console.WriteLine($"PASS ACTUAL PORTABLE DELTA {packageBytes.Length} bytes, {rectangle.Length} authored bytes only, fresh catalog/member/payload verification and exact candidate replay.");
                    using var previewMemory=budget.Reserve(40L<<20,"detached real index preview");
                    var plan=await ArchiveAppendPlanner.PreviewRawTextureAsync(snapshot,ordinal,sha,resized.StoredBytes,
                        resized.CandidateSha256,2048,token);
                    byte[] recordedIndex=File.ReadAllBytes(indexPath);var beforeIndex=recordedIndex.ToArray();
                    long appendOffset=(snapshot.Volumes.Single(v=>v.Package==6).Stamp.Length+2047L)&~2047L;
                    var expectedRow=snapshot.Records[(int)ordinal] with{Offset=appendOffset,StoredSize=resized.StoredBytes.Length};
                    int rowAt=105+checked((int)ordinal)*28;
                    BinaryPrimitives.WriteUInt32BigEndian(recordedIndex.AsSpan(rowAt+12),(uint)appendOffset);
                    BinaryPrimitives.WriteUInt32BigEndian(recordedIndex.AsSpan(rowAt+16),(uint)resized.StoredBytes.Length);
                    if(plan.OriginalRow!=snapshot.Records[(int)ordinal] || plan.ProposedRow!=expectedRow ||
                        plan.OriginalVolumeLength!=snapshot.Volumes.Single(v=>v.Package==6).Stamp.Length ||
                        plan.NewVolumeLength!=appendOffset+resized.StoredBytes.Length || plan.IndexBytes.Span.SequenceEqual(beforeIndex) ||
                        !plan.IndexBytes.Span.SequenceEqual(recordedIndex) || !plan.AppendBytes.Span.SequenceEqual(resized.StoredBytes.Span) ||
                        plan.NativeWrite!="Unsupported" || plan.Sidecars.Single(x=>x.Role=="sidecar").Sha256!="c47f0fde7bd550ac88fca73ce67c97500460b788af5add98d18e756892ffee9e" ||
                        Digest(File.ReadAllBytes(indexPath))!=snapshot.IndexContentId)
                        throw new InvalidDataException("The actual detached index/append plan differs from independent field reconstruction.");
                    Console.WriteLine($"PASS ACTUAL INDEX PREVIEW row={ordinal} offset={appendOffset} stored={resized.StoredBytes.Length} gap={plan.AlignmentPadding} index={plan.ProposedIndexSha256}; actual retail index and sidecar unchanged; no full volume copy.");
                }
                if(width==2048)
                {
                    using var rejectedMemory=budget.Reserve(80L<<20,"opaque-gap refusal");
                    var input=parsed.Segments.DecodedPrefix.AsSpan(0,4).ToArray();var changed=input.ToArray();changed[0]^=1;
                    try
                    {
                        DetachedResizedTextureWriter.Rewrite(payload.OriginalBytes.Span,payload.Identity,rev,payload.Extent,payload.Type,
                            padded,[new(0,Convert.ToHexStringLower(SHA256.HashData(input)),changed)],token);
                        throw new InvalidDataException("Opaque real gap accepted.");
                    }
                    catch(TextureFormatException e) when(e.Message.Contains("oversized gaps",StringComparison.Ordinal))
                    {Console.WriteLine("PASS actual 2048x2048 opaque-gap origin refused without mutation.");}
                }
                foreach(var use in uses.Take(1))
                {
                    var key=new MaterialSlotKey(container.Ordinal,use.Mesh.MemberPath!,use.Group,use.Primitive,use.Slot);
                    var receipt=await NativeMaterialSlotReader.CaptureAsync(textures,lease,catalog,key,token);
                    if(receipt.TextureResource!=ordinal || receipt.TextureMember!=member)throw new InvalidDataException("Actual selected slot wrong.");
                    Console.WriteLine($"BOUND {receipt.Key} evidence {receipt.EvidenceSha256}");
                }
            }
            lease.EnsureUnchanged();
        }
        if(budget.UsedBytes!=0)throw new InvalidDataException("Pinned source leaked memory.");
        Console.WriteLine($"PASS both actual candidate origins, charged={charged}, peak={budget.PeakBytes}.");
    }
}