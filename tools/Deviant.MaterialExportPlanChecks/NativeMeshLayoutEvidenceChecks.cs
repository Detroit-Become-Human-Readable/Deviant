using System.Globalization;
using System.Numerics;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Export.Models;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;
using System.Security.Cryptography;

internal static class NativeMeshLayoutEvidenceChecks
{
    internal static async Task TestReplacementAsync(string indexPath,string authoredPath,string? recipeOutput=null)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        if(snapshot.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||
            !snapshot.IndexStamp.Reliable||!snapshot.ReliableVolumeStamps)throw new InvalidDataException("Unexpected pinned native archive.");
        string depPath=Path.ChangeExtension(snapshot.IndexPath,".dep");
        var provider=new FileRevisionProvider();var depStamp=provider.Capture(depPath);
        if(!depStamp.Exists||!depStamp.Reliable||depStamp.Length is <28 or >64L<<20)
            throw new InvalidDataException("Dependency proof unavailable or exceeds bound.");
        byte[] dep=await File.ReadAllBytesAsync(depPath,token);
        if(dep.LongLength!=depStamp.Length||provider.Capture(depPath)!=depStamp)
            throw new InvalidDataException("Dependency source changed.");
        var depReader=new SceneDependencyReader();
        using var catalogReader=new LocalizationReferenceReader();
        NativeRigidMeshReceipt? menuRecipe=null,alternateRecipe=null;string? menuCandidate=null;
        var budget=new AssetMemoryBudget(384L<<20);
        if(new FileInfo(authoredPath).Length>16<<20)throw new InvalidDataException("Authored input cap.");
        byte[] originalAuthored=File.ReadAllBytes(authoredPath);
        using(var imported=AuthoredStaticMeshImporter.ReadGlb(originalAuthored,budget.Reserve,token))
        using(var encoded=DetachedAuthoredGpuEncoder.Encode(imported.Geometry,imported.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit,token))
        {
            if(imported.SourceSha256!="4681b4ad0a7d10ff83defa1c573d21c9ab72270a8110394f479d7de194cbd5bd")
                throw new InvalidDataException("Expected exact original authored cube.");
            foreach(var (ordinal,nativeId,metaHash,gpuHash) in new (long,uint,string,string)[]
            {
                (1619,194150,"e32991f44bf6f7db38c4aceed274b7052759269026e552ae7e503e7289fa5efe","893034a737417dc945676b70cbc93b84ee4b13cbb56e34ac89d63345b7c40571"),
                (137158,194079,"12f3eea69c91cc967dd12cac6790fd50bcc4d75b019779db065c0182f68b6c20","a02d61c1419bb0400018193732bfe2813a288d2389aa01cd940829c38bca1313"),
                (39059,194069,"2a1d0fe2f1df8918e2d3ce3b4829a2f33fe5abae611bd8291d19531b92c90006","631fc6309b1842cfb526b3e88611fb8416065b4280fbb3518a66c6f28c7e49a9")
            })
            {
                var id=new ResourceIdentity(snapshot.IndexContentId,ordinal);
                using var lease=await NativeContainerLease.OpenMetadataAsync(snapshot,id,budget,token);
                using(var full=await NativeContainerLease.OpenAsync(snapshot,id,budget,token))
                {
                    var rowForContainer=snapshot.RequireRecord(ordinal);
                    long catalogOrdinal=ordinal switch{1619=>1618,137158=>137157,39059=>39058,_=>throw new InvalidDataException("Unpinned catalog owner.")};
                    var catalogId=new ResourceIdentity(snapshot.IndexContentId,catalogOrdinal);
                    var catalogRow=snapshot.RequireRecord(catalogOrdinal);
                    var catalog=await catalogReader.ReadAsync(snapshot,catalogId,token);
                    var catalogDep=depReader.Inspect(dep,snapshot,catalogId,Path.GetFileName(depPath),token:token).Value
                        ??throw new InvalidDataException("Catalog DEP invalid.");
                    if(catalog.Status!=LocalizationReferenceReadStatus.Verified||catalogRow.Type!=3||
                        catalog.Revision!=full.Revision||catalogDep.OwnerId!=catalogRow.Id)
                        throw new InvalidDataException("Exact catalog owner proof missing.");
                    var links=catalog.Relationships.Where(r=>r.Reference.ResourceType==29).ToArray();
                    if(links is not [var link]||link.Reference.Id!=rowForContainer.Id.ToString(CultureInfo.InvariantCulture)||
                        !link.Evidence.Verified||link.Resolution.Status!=ReferenceStatus.Unique||
                        link.Resolution.Candidates is not [var linked]||linked!=id)
                        throw new InvalidDataException("Unique typed COM_CONT container reference missing.");
                    var catalogDepLinks=catalogDep.References.Where(r=>r.Words.Word0==29&&r.Words.Word1==rowForContainer.Id).ToArray();
                    if(catalogDepLinks is not [var depLink]||depLink.TopLevelMatch.Status!=ReferenceStatus.Unique||
                        depLink.TopLevelMatch.Candidates is not [var depTarget]||depTarget!=id)
                        throw new InvalidDataException("Unique typed DEP catalog reference missing.");
                    var nativeDep=depReader.Inspect(dep,snapshot,id,Path.GetFileName(depPath),token:token);
                    var dcDir=new DcInfoDirectoryReader().Inspect(full.Segments!.Value!.DecodedPrefix,id,full.Revision,
                        [full.StoredSource.Extent],token:token);
                    var pairProof=new DependencyDirectoryCorrelator().Compare(nativeDep,dcDir,token).Value;
                    if(pairProof is not {SamePairMultiset:true}||pairProof.Matches.Count!=full.Directory.Objects.Count||
                        pairProof.Matches.Any(m=>m.Cardinality!=ReferenceStatus.Unique))
                        throw new InvalidDataException("Native directory and DEP pair inventory differ.");
                    Console.WriteLine($"PASS ACTUAL CATALOG {catalogOrdinal}/{catalogRow.Id} -> {ordinal}/{rowForContainer.Id}, COM_CONT and DEP unique; native pairs={pairProof.Matches.Count}, same order={pairProof.SamePairOrder}.");
                    var storedSource=full.StoredSource;
                    var candidate=DetachedRigidContainerWriter.Rewrite(storedSource.OriginalBytes.Span,id,full.Revision,
                        storedSource.Extent,snapshot.RequireRecord(ordinal).AlternativeSize,nativeId,metaHash,gpuHash,encoded,token);
                    if(ordinal==137158)
                        alternateRecipe=new(1,snapshot.IndexContentId,catalogOrdinal,catalogRow.Id,ordinal,rowForContainer.Id,nativeId,
                            rowForContainer.AlternativeSize,catalog.ReferenceTableSha256!,Convert.ToHexStringLower(SHA256.HashData(dep)),
                            storedSource.Extent.PayloadSha256!,metaHash,gpuHash,imported.SourceSha256);
                    if(ordinal==39059)
                    {
                        menuRecipe=new(1,snapshot.IndexContentId,catalogOrdinal,catalogRow.Id,ordinal,rowForContainer.Id,nativeId,
                            rowForContainer.AlternativeSize,catalog.ReferenceTableSha256!,Convert.ToHexStringLower(SHA256.HashData(dep)),
                            storedSource.Extent.PayloadSha256!,metaHash,gpuHash,imported.SourceSha256);
                        menuCandidate=candidate.StoredSha256;
                    }
                    var actualRow=snapshot.RequireRecord(ordinal);
                    if(candidate.NativeWrite!="Unsupported"||candidate.AlternativeSize!=actualRow.AlternativeSize||
                        Convert.ToHexStringLower(SHA256.HashData(candidate.StoredBytes.Span))!=candidate.StoredSha256)
                        throw new InvalidDataException("Detached container receipt differs.");
                    var raw=storedSource.OriginalBytes.ToArray();var extent=storedSource.Extent;
                    void Reject(byte[] bytes,SourceExtent sourceExtent,uint alt,string mh,string gh)
                    {
                        try{DetachedRigidContainerWriter.Rewrite(bytes,id,full.Revision,sourceExtent,alt,nativeId,mh,gh,encoded,token);
                            throw new Exception("Unqualified detached container accepted.");}
                        catch(InvalidDataException){}
                    }
                    Reject(raw,extent,actualRow.AlternativeSize+1,metaHash,gpuHash);
                    Reject(raw,extent,actualRow.AlternativeSize,new string('0',64),gpuHash);
                    Reject(raw,extent,actualRow.AlternativeSize,metaHash,new string('0',64));
                    int gap=checked((int)(full.Segments!.Value!.RawSuffixExtent!.Offset-extent.Offset))+checked((int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(full.Directory.Objects.Single(x=>x.NativeType==2130&&x.NativeId==nativeId).RawHeader.AsSpan(36)));
                    raw[gap]=1;
                    Reject(raw,extent,actualRow.AlternativeSize,metaHash,gpuHash);
                    Reject(raw,extent with{PayloadSha256=Convert.ToHexStringLower(SHA256.HashData(raw))},
                        actualRow.AlternativeSize,metaHash,gpuHash);
                    var plan=await ArchiveAppendPlanner.PreviewNativeContainerAsync(snapshot,ordinal,extent.PayloadSha256!,
                        candidate.StoredBytes,candidate.StoredSha256,16,token);
                    if(plan.OriginalRow!=actualRow||plan.ProposedRow!=actualRow with{Offset=plan.ProposedRow.Offset,StoredSize=candidate.StoredBytes.Length}||
                        plan.PayloadProfile!="SEGS_TYPE29"||plan.NativeWrite!="Unsupported"||plan.NativeCompatibility!="Unverified"||
                        plan.SidecarSemantics!="Unresolved"||!plan.AppendBytes.Span.SequenceEqual(candidate.StoredBytes.Span)||
                        plan.Sidecars.Count(x=>x.RelativeName==Path.GetFileName(depPath)&&x.Sha256==Convert.ToHexStringLower(SHA256.HashData(dep)))!=1)
                        throw new InvalidDataException("Detached append receipt differs.");
                    byte[] originalIndex=await File.ReadAllBytesAsync(snapshot.IndexPath,token);
                    int at=IndexLayout.HeaderLength+checked((int)ordinal)*IndexLayout.RecordLength;
                    var expectedIndex=originalIndex.ToArray();
                    IndexLayout.WriteRecord(expectedIndex.AsSpan(at,IndexLayout.RecordLength),plan.ProposedRow,ordinal);
                    if(!expectedIndex.AsSpan().SequenceEqual(plan.IndexBytes.Span)||
                        IndexLayout.ReadRecord(plan.IndexBytes.Span.Slice(at,IndexLayout.RecordLength),ordinal,
                            Path.GetFileNameWithoutExtension(snapshot.IndexPath))!=plan.ProposedRow||
                        Convert.ToHexStringLower(SHA256.HashData(originalIndex))!=snapshot.IndexContentId)
                        throw new InvalidDataException("Detached append index differs outside selected encoded row.");
                    async Task RefusePlan(Func<Task> action)
                    {
                        try{await action();}catch(ArchiveException){return;}
                        throw new InvalidOperationException("Unqualified append preview accepted.");
                    }
                    await RefusePlan(()=>ArchiveAppendPlanner.PreviewRawTextureAsync(snapshot,ordinal,extent.PayloadSha256!,candidate.StoredBytes,candidate.StoredSha256,16,token));
                    await RefusePlan(()=>ArchiveAppendPlanner.PreviewNativeContainerAsync(snapshot,ordinal,new string('0',64),candidate.StoredBytes,candidate.StoredSha256,16,token));
                    var altered=candidate.StoredBytes.ToArray();altered[12]^=1;
                    await RefusePlan(()=>ArchiveAppendPlanner.PreviewNativeContainerAsync(snapshot,ordinal,extent.PayloadSha256!,altered,Convert.ToHexStringLower(SHA256.HashData(altered)),16,token));
                    Console.WriteLine($"PASS ACTUAL TYPE29 INDEX PREVIEW {ordinal}, offset {actualRow.Offset}->{plan.ProposedRow.Offset}, alternate={plan.ProposedRow.AlternativeSize}, index={plan.ProposedIndexSha256}, dependency sidecar exact, crossSigned32={plan.CrossesSigned32BitBoundary}, file writes=0.");
                    full.EnsureUnchanged();
                    Console.WriteLine($"PASS ACTUAL DETACHED TYPE29 {ordinal}: {storedSource.OriginalBytes.Length}->{candidate.StoredBytes.Length} bytes, alt={candidate.AlternativeSize}, sha={candidate.StoredSha256}, no runtime write.");
                }
                var frame=lease.Directory.Objects.Single(f=>f.NativeId==nativeId&&f.NativeType==2130);
                using var gpu=await NativeGpuReader.ReadAsync(lease,frame.Identity,token);
                if(gpu.PhysicalExtent.PayloadSha256!=gpuHash)throw new InvalidDataException("Pinned GPU package digest changed.");
                var row=snapshot.RequireRecord(ordinal);
                byte[] stored=await new ArchiveResourceResolver(snapshot).ReadAsync(id,gpu.PhysicalExtent.Offset-row.Offset,
                    checked((int)gpu.PhysicalExtent.Length),token);
                if(!new NativeMeshDataReader().TryRead(frame,out var source,out var error,token)||source==null)
                    throw new InvalidDataException(error);
                var material=source.Groups.Single().Parts.Single().Material;
                if(material.ResourceType!=2133||!uint.TryParse(material.Id,out uint matId)||
                    lease.Directory.Objects.Count(f=>f.NativeType==2133&&f.NativeId==matId)!=1)
                    throw new InvalidDataException("Actual material isn't unique.");
                var result=DetachedSimpleRigidMeshWriter.Rewrite(frame,stored,gpu.PhysicalExtent,lease.Revision,metaHash,encoded,token);
                var bounds=imported.Geometry.Primitives.Single().Bounds!;
                if(result.NativeWrite!="Unsupported"||result.MetadataBytes.Length!=frame.RawPayload.Length||
                    result.OriginalMaterial!=material||result.Geometry.Primitives.Single().Bounds!=bounds||
                    !result.Geometry.Primitives.Single().Positions.SequenceEqual(imported.Geometry.Primitives.Single().Positions)||
                    !result.Geometry.Primitives.Single().Indices.SequenceEqual(imported.Geometry.Primitives.Single().Indices)||
                    Convert.ToHexStringLower(SHA256.HashData(frame.RawPayload.Span))!=metaHash||
                    Convert.ToHexStringLower(SHA256.HashData(stored))!=gpuHash)
                    throw new InvalidDataException("Detached actual replacement did not preserve exact geometry/stock source.");
                var patched=frame with{RawPayload=result.MetadataBytes,RawHeader=result.ProposedFrameHeader.ToArray()};
                if(!new NativeMeshDataReader().TryRead(patched,out var rebuilt,out _,token)||rebuilt==null)
                    throw new InvalidDataException("Rebuilt metadata did not reopen.");
                var bytes=frame.RawPayload.ToArray();
                foreach(var extent in new[]{source.Groups.Single().Bounds.Extent,source.Groups.Single().Parts.Single().Bounds.Extent})
                {
                    int at=checked((int)(extent.Offset-frame.PayloadExtent.Offset));
                    result.MetadataBytes.Span.Slice(at,(int)extent.Length).CopyTo(bytes.AsSpan(at));
                }
                if(!bytes.AsSpan().SequenceEqual(result.MetadataBytes.Span)||
                    rebuilt.Groups.Single().Parts.Single().Material!=material)
                    throw new InvalidDataException("Unknown source metadata changed.");
                try{DetachedSimpleRigidMeshWriter.Rewrite(frame,stored,gpu.PhysicalExtent,lease.Revision,new string('0',64),encoded,token);throw new Exception("Stale metadata accepted.");}
                catch(InvalidDataException){}
                try{DetachedSimpleRigidMeshWriter.Rewrite(frame,stored,gpu.PhysicalExtent with{PayloadSha256=new string('0',64)},lease.Revision,metaHash,encoded,token);throw new Exception("Stale GPU accepted.");}
                catch(InvalidDataException){}
                lease.EnsureUnchanged();
                Console.WriteLine($"PASS ACTUAL RIGID REPLACEMENT {ordinal}/{nativeId}, complete metadata {result.MetadataBytes.Length} bytes, GPU {stored.Length}->{result.GpuPackageBytes.Length}, local material {material.Id}, meta={result.MetadataSha256}, gpu={result.GpuPackageSha256}; no native archive write.");
            }
        }
        if(menuRecipe==null||menuCandidate==null)throw new InvalidDataException("Menu-linked native recipe receipt missing.");
        var recipeBytes=await NativeRigidMeshRecipeChecks.CheckActualAsync(snapshot,menuRecipe,originalAuthored,menuCandidate,budget,token);
        if(alternateRecipe==null)throw new InvalidDataException("Missing alternate catalog receipt.");
        var alternateWire=await NativeRigidMeshRecipe.CreateVerifiedAsync(snapshot,alternateRecipe,originalAuthored,budget,token);
        using(var alternate=NativeRigidMeshRecipe.Read(alternateWire,budget,token))
        {
            try{await NativeRigidArchivePreview.CreateAsync(snapshot,alternate,budget,token);throw new Exception("External catalog closure accepted.");}
            catch(InvalidDataException){}
        }
        Console.WriteLine("PASS local standalone archive refuses actual multi-resource catalog closure.");
        if(provider.Capture(depPath)!=depStamp)throw new InvalidDataException("Dependency source changed.");
        if(budget.UsedBytes!=0)throw new InvalidDataException("Detached rigid replacement leaked memory.");
        if(recipeOutput!=null)
        {
            var outputPath=Path.GetFullPath(recipeOutput);
            var sourceFolder=Path.GetDirectoryName(Path.GetFullPath(snapshot.IndexPath))!;
            var relative=Path.GetRelativePath(sourceFolder,outputPath);
            if(!Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidDataException("Recipe output must remain outside the game directory.");
            using var file=new FileStream(outputPath,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            file.Write(recipeBytes);file.Flush(true);
        }
    }
    private sealed class ReadCapException:Exception{}
    internal static async Task DiscoverSimpleAsync(string indexPath)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        if(snapshot.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||
            !snapshot.IndexStamp.Reliable||!snapshot.ReliableVolumeStamps)throw new InvalidDataException("Unexpected native layout archive.");
        var budget=new AssetMemoryBudget(256L<<20);long charged=0;
        using var admission=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0 || Interlocked.Add(ref charged,n)>192L<<20)throw new ReadCapException();
        });
        var rows=snapshot.Records.Where(r=>r.Type==29&&r.Validity==ResourceValidity.Valid&&r.StoredSize is >0 and <=512*1024)
            .OrderBy(r=>r.StoredSize).ThenBy(r=>r.Ordinal).ToArray();
        int checkedRows=0,omitted=0,meshes=0,candidates=0,qualified=0;
        bool capped=false;
        var vectors=new Dictionary<uint,int>();
        await using var pin=ArchiveSourceSession.Acquire(snapshot,budget.Reserve);
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if(checkedRows+omitted>=768||qualified>=12){capped=true;break;}
            try
            {
                using var lease=await NativeContainerLease.OpenMetadataAsync(snapshot,new(snapshot.IndexContentId,row.Ordinal),budget,token);
                foreach(var frame in lease.Directory.Objects.Where(f=>f.NativeType==2130))
                {
                    token.ThrowIfCancellationRequested();
                    if(!new NativeMeshDataReader().TryRead(frame,out var meta,out _,token)||meta==null)continue;
                    meshes++;
                    foreach(var part in meta.Groups.SelectMany(g=>g.Parts))
                        vectors[part.VectorCount]=vectors.GetValueOrDefault(part.VectorCount)+1;
                    if(meta.ClusterFlag!=0||meta.BlendShapeMetadata?.Groups.Any(g=>g.EntryCount!=0)!=false||
                        meta.Groups is not [var group]||group.Parts.Count is <1 or >4||
                        group.Parts.Any(p=>p.VectorCount!=0||p.TopologySelector!=0||p.Palette.Count!=0||p.VertexCount==0||p.IndexCount==0)||
                        meta.VertexBuffers.Any(v=>v.Flag!=0))continue;
                    candidates++;
                    if(candidates<=24)Console.WriteLine($"HINT {row.Ordinal}/{frame.Identity.MemberPath}, size={row.StoredSize}, parts={group.Parts.Count}, mat={string.Join(',',group.Parts.Select(x=>x.Material.ResourceType+"/"+x.Material.Id))}, desc={string.Join(';',meta.VertexBuffers.Select(b=>string.Join(',',b.Descriptors.Select(d=>d.Word.ToString("X8")))))}");
                    try
                    {
                        using var gpu=await NativeGpuReader.ReadAsync(lease,frame.Identity,token);
                        var data=gpu.Decoded.Value??throw new InvalidDataException("Missing GPU");
                        if(data.ActualDecodedLength>4<<20)continue;
                        using var scratch=budget.Reserve(checked(data.ActualDecodedLength*8L+(1L<<20)),"simple rigid geometry proof");
                        var decoded=new NativeMeshGeometryDecoder().Decode(meta,data.DecodedPrefix,0,token,new(frame.Identity,0,data.ActualDecodedLength));
                        qualified++;
                        Console.WriteLine($"QUALIFIED {row.Ordinal}/{row.Id} {frame.Identity.MemberPath}, verts={decoded.Primitives.Sum(p=>p.Positions.Count)}, tris={decoded.Primitives.Sum(p=>p.Indices.Count)/3}, material refs={string.Join(',',group.Parts.Select(x=>x.Material.ResourceType+"/"+x.Material.Id))}, gpu={data.ActualDecodedLength}, metadata={frame.RawPayload.Length}, storedWord={meta.StoredWord}, tail={meta.TailWord}/{meta.TailFlag1}/{meta.TailFlag2}/{meta.TailWord2}");
                    }
                    catch(InvalidDataException e){Console.WriteLine("UNQUALIFIED "+e.Message);}
                    catch(Deviant.Core.ArchiveException e) when(e.Code!="SourceChanged"){Console.WriteLine("UNQUALIFIED "+e.Code);}
                }
                lease.EnsureUnchanged();checkedRows++;
            }
            catch(ReadCapException){capped=true;break;}
            catch(Deviant.Core.ArchiveException e) when(e.Code!="SourceChanged"){omitted++;}
            catch(InvalidDataException){omitted++;}
        }
        await pin.DisposeAsync();
        if(budget.UsedBytes!=0)throw new InvalidDataException("Discovery leaked memory.");
        Console.WriteLine($"SCOPE checked={checkedRows}/{rows.Length} omitted={omitted} capped={capped} meshes={meshes} candidates={candidates} verified={qualified} charged={charged} peak={budget.PeakBytes}");
        foreach(var v in vectors.OrderBy(x=>x.Key).Take(30))Console.WriteLine($"VECTOR COUNT {v.Key} parts={v.Value}");
    }
    internal static async Task RunAsync(string indexPath)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        if(snapshot.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||
            !snapshot.IndexStamp.Reliable||!snapshot.ReliableVolumeStamps)throw new InvalidDataException("Unexpected native layout archive.");
        var budget=new AssetMemoryBudget(256L<<20);
        int documents=0,groups=0,parts=0;
        foreach(long ordinal in new long[]{1619,137158,28215,39059,33237,129545})
        {
            using var lease=await NativeContainerLease.OpenMetadataAsync(snapshot,new(snapshot.IndexContentId,ordinal),budget,token);
            foreach(var frame in lease.Directory.Objects.Where(f=>f.NativeType==2130))
            {
                token.ThrowIfCancellationRequested();
                if(ordinal==1619&&frame.NativeId!=194150||ordinal==137158&&frame.NativeId!=194079||ordinal==28215&&frame.NativeId!=194092||ordinal==39059&&frame.NativeId!=194069)continue;
                if(!new NativeMeshDataReader().TryRead(frame,out var meta,out var error,token)||meta==null)
                    throw new InvalidDataException(error);
                using var gpu=await NativeGpuReader.ReadAsync(lease,frame.Identity,token);
                var raw=gpu.Decoded.Value??throw new InvalidDataException("Missing native GPU stream.");
                if(raw.ActualDecodedLength>8<<20||meta.Groups.Count>16)
                    throw new InvalidDataException("Pinned native layout cap exceeded.");
                using var scratch=budget.Reserve(checked(8L*raw.ActualDecodedLength+(1L<<20)),"stock mesh layout evidence");
                Console.WriteLine($"MESH {ordinal}/{frame.Identity.MemberPath} bytes={frame.RawPayload.Length} GPU={raw.ActualDecodedLength} groupCount={meta.Groups.Count} clusterFlag={meta.ClusterFlag} clusterCount={meta.ClusterMetadata?.EntryCount} blend={string.Join(',',meta.BlendShapeMetadata!.Groups.Select(x=>x.EntryCount))} header={meta.ReferenceControl}/{meta.StoredWord} tail={meta.TailWord}/{meta.TailFlag1}/{meta.TailFlag2}/{meta.TailWord2}");
                if(ordinal is 1619 or 137158 or 28215 or 39059)
                {
                    if(ordinal==39059)
                    {
                        using var full=await NativeContainerLease.OpenAsync(snapshot,new(snapshot.IndexContentId,ordinal),budget,token);
                        var seg=full.Segments!.Value!;
                        Console.WriteLine($"MENU TEMPLATE CONTAINER storedSHA={full.StoredSource.Extent.PayloadSha256} alt={snapshot.RequireRecord(ordinal).AlternativeSize} prefix={seg.DecodedPrefix.Length} suffix={seg.RawSuffix.Length}");
                        foreach(var item in full.Directory.Objects.Where(x=>x.WrapperFlag==1))
                            Console.WriteLine($"MENU TEMPLATE WRAP {item.NativeType}/{item.NativeId} len={item.RawHeader.Length} hdr={Convert.ToHexString(item.RawHeader)}");
                    }
                    Console.WriteLine($" SIMPLE sourceSHA={Convert.ToHexStringLower(SHA256.HashData(frame.RawPayload.Span))} gpuSHA={Convert.ToHexStringLower(SHA256.HashData(raw.DecodedPrefix))} name='{meta.Name}' tailref={meta.TailReference?.Id} refCount={meta.References.Count} indexCounts={string.Join(',',meta.IndexCounts)} rawHeader={frame.RawHeader.Length} material={string.Join(',',meta.Groups.SelectMany(g=>g.Parts).Select(p=>p.Material.Id))}");
                    Console.WriteLine($" SIMPLE GPU extent={gpu.PhysicalExtent.Offset}/{gpu.PhysicalExtent.Length} sha={gpu.PhysicalExtent.PayloadSha256}, table={raw.TableEndOffset}/{raw.DataStartOffset} suffix={raw.RawSuffix.Length} segs={string.Join(',',raw.Chunks.Select(c=>$"{c.CompressedLength}/{c.DecodedLengthWord}/{c.EncodedOffsetTag}"))}");
                    foreach(var material in meta.Groups.SelectMany(g=>g.Parts).Select(p=>p.Material))
                    {
                        if(!uint.TryParse(material.Id,out var native)||lease.Directory.Objects.Count(f=>f.NativeId==native&&f.NativeType==2133)!=1)
                            throw new InvalidDataException("Pinned simple mesh material isn't uniquely local.");
                    }
                }
                foreach(var buffer in meta.VertexBuffers)
                    Console.WriteLine($" VB {buffer.ElementCount} streams={string.Join(',',buffer.Streams.Select(s=>s.Stride))} desc={string.Join(',',buffer.Descriptors.Select(d=>d.Word.ToString("X8")))}");
                documents++;
                for(int g=0;g<meta.Groups.Count;g++)
                {
                    var group=meta.Groups[g];var decoded=new NativeMeshGeometryDecoder().Decode(meta,raw.DecodedPrefix,g,token,new(frame.Identity,0,raw.ActualDecodedLength));
                    groups++;
                    ValidateBounds(group.Bounds,decoded.Primitives.SelectMany(p=>p.Positions),true);
                    Console.WriteLine($" GROUP {g} {group.HeaderWord1}/{group.HeaderWord2} flags={group.Flag1}/{group.Flag2} rawBounds={Values(group.Bounds.Obb)} extra={group.Bounds.Extra}");
                    for(int p=0;p<group.Parts.Count;p++)
                    {
                        var part=group.Parts[p];var primitive=decoded.Primitives[p];parts++;
                        ValidateBounds(part.Bounds,primitive.Positions,false);
                        var vecOffset=checked((int)(part.VectorExtent.Offset-frame.PayloadExtent.Offset));
                        var wire=frame.RawPayload.Span.Slice(vecOffset,checked((int)part.VectorExtent.Length));
                        for(int v=0;v<Math.Min(2,(int)part.VectorCount);v++)
                        {
                            var vector=wire.Slice(v*48,48);
                            var floats=new float[12];
                            for(int j=0;j<floats.Length;j++)floats[j]=System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(vector[(j*4)..]);
                            Console.WriteLine($"   VECTOR {v} words={Convert.ToHexString(vector)} floats={Values(floats)}");
                        }
                        Console.WriteLine($"  PART {p} n={part.VertexCount} i={part.IndexCount} prefix={part.LeadingWord}/{part.StoredByte}/{part.Flags} vectors={part.VectorCount} control={part.Control}, nativeBounds={Values(part.Bounds.Obb)} extra={part.Bounds.Extra}, decoded={primitive.Bounds!.Minimum}..{primitive.Bounds.Maximum}");
                    }
                }
            }
            lease.EnsureUnchanged();
        }
        if(documents==0||parts==0||budget.UsedBytes!=0)throw new InvalidDataException("No native layout evidence or memory leak.");
        Console.WriteLine($"PASS {documents} stock rigid native mesh documents, {groups} groups, {parts} parts; all OBB containment and group sphere checks pass; raw clusters retained.");
        static void ValidateBounds(NativeMeshBounds native,IEnumerable<Vector3> points,bool group)
        {
            var f=native.Obb;
            Vector3 center=new(f[0],f[1],f[2]),axis0=new(f[3],f[4],f[5]),
                axis1=new(f[6],f[7],f[8]),axis2=new(f[9],f[10],f[11]);
            Vector3 half=new(f[12],f[13],f[14]);
            Vector3[] axes=[axis0,axis1,axis2];
            if(axes.Any(a=>Math.Abs(a.LengthSquared()-1)>2e-5f)||
                Math.Abs(Vector3.Dot(axis0,axis1))>2e-5f||Math.Abs(Vector3.Dot(axis0,axis2))>2e-5f||
                Math.Abs(Vector3.Dot(axis1,axis2))>2e-5f||half.X<0||half.Y<0||half.Z<0)
                throw new InvalidDataException("Stored OBB candidate axes are not orthonormal.");
            Vector3 min=new(float.PositiveInfinity),max=new(float.NegativeInfinity);
            float sphere=0;int count=0;
            var sphereCenter=new Vector3(native.Extra.X,native.Extra.Y,native.Extra.Z);
            foreach(var point in points)
            {
                var d=point-center;var projected=new Vector3(Vector3.Dot(d,axis0),Vector3.Dot(d,axis1),Vector3.Dot(d,axis2));
                min=Vector3.Min(min,projected);max=Vector3.Max(max,projected);
                if(group)sphere=Math.Max(sphere,Vector3.Distance(point,sphereCenter));
                count++;
            }
            var excess=Vector3.Max(max-half,-min-half);
            float maxExcess=Math.Max(excess.X,Math.Max(excess.Y,excess.Z));
            if(count==0||maxExcess>0.0002f||group&&(native.Extra.W<=0||sphere>native.Extra.W+0.0002f)||
                !group&&native.Extra!= new Vector4(0,0,0,-float.MaxValue))
                throw new InvalidDataException("Stored candidate bounds do not contain decoded geometry.");
            Console.WriteLine($"  BOUNDS CHECK vertices={count} OBB excess={maxExcess:g9} sphere-farthest={(group?sphere:0):g9} radius={(group?native.Extra.W:0):g9}");
        }
        static string Values(IReadOnlyList<float> data)=>string.Join(',',data.Select(x=>x.ToString("G9",CultureInfo.InvariantCulture)));
    }
}
