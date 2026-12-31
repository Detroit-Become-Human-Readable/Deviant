using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Manifest = Deviant.Browser.MaterialOverrideManifest;

internal static class MaterialOverrideChecks
{
    private static readonly byte[] First = "synthetic project input"u8.ToArray();
    private static readonly byte[] Second = "second project input"u8.ToArray();

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Reject(Action call)
    {
        try { call(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Unexpected override admission.");
    }

    public static void Synthetic()
    {
        var revision = new SourceRevision(new string('a',64), new string('b',64));
        var key = new MaterialSlotKey(111, "dc-object/2/2130/8", 0, 2, 1);
        var slot = new MaterialSlotReceipt(revision, key, 110, "dc-object/3/2133/9",
            "dc-object/4/2137/10", 112, new string('c',64));
        var first = Manifest.Empty.Set(slot, First);
        var content = first.ToUtf8();
        Require(!Encoding.UTF8.GetString(content).Contains("synthetic project"), "Project bytes were embedded.");
        var loaded = Manifest.Parse(content);
        loaded.Validate(slot, First);
        Require(loaded.ToUtf8().SequenceEqual(content) && loaded.Set(slot, First)==loaded, "Round trip or no-op.");
        content[0]=0;
        Require(loaded.ToUtf8()[0]=='{', "Shared mutable backing bytes.");
        var chain = Manifest.Parse(loaded.Set(slot, Second).Clear(slot).ToUtf8());
        Require(chain.ChangeCount==3 && !chain.Active().Any(), "Clear failed.");
        chain.Undo().Validate(slot, Second);
        chain.Undo().Undo().Validate(slot, First);
        Require(chain.Undo().Undo().Undo().ChangeCount==0 && first.ChangeCount==1, "Undo mutated another revision.");
        Console.WriteLine("PASS byte round trip, no embedded payload, immutable history, replace, clear and durable undo.");

        foreach (var changed in new[]
        {
            slot with { Catalog=113 }, slot with { TextureResource=114 },
            slot with { MaterialMember="dc-object/4/2133/9" },
            slot with { TextureMember="dc-object/4/2137/11" },
            slot with { EvidenceSha256=new string('d',64) },
            slot with { Revision=revision with { PhysicalSourceStamp=new string('e',64) } },
            slot with { Revision=revision with { IndexContentId=new string('f',64) } }
        })
        {
            Reject(()=>loaded.Validate(changed, First));
            Reject(()=>loaded.Set(changed, Second));
            Reject(()=>chain.Set(changed, First));
        }
        Reject(()=>loaded.Validate(slot, Second));
        Reject(()=>loaded.Set(slot, []));
        var independent=loaded;
        foreach (var changed in new[]
        {
            key with { Primitive=1 }, key with { Group=1 }, key with { Slot=2 },
            key with { MeshMember="dc-object/2/2130/18" }, key with { Container=115 }
        })
        {
            var other=slot with { Key=changed };
            Reject(()=>loaded.Validate(other, First));
            independent=independent.Set(other, Second);
            independent.Validate(other, Second);
        }
        Require(independent.Active().Count()==6, "Different primitive uses collapsed.");
        Console.WriteLine("PASS stale revision and original, identity collisions, replacement digest and independent slot uses.");

        foreach (var invalid in new[] { "", "null", "[]", "{}", "{\"version\":1,\"changes\":{}}",
            "{\"version\":1,\"Version\":2,\"changes\":[]}", "{\"version\":1,\"changes\":[null]}" })
            Reject(()=>Manifest.Parse(Encoding.UTF8.GetBytes(invalid)));
        Reject(()=>Manifest.Parse(new byte[Manifest.MaximumBytes+1]));
        Reject(()=>first.Set(slot with { Key=key with { Slot=-1 } }, Second));
        Reject(()=>first.Set(slot with { Key=key with { MeshMember="../dc-object/2/2130/8" } }, Second));
        Reject(()=>first.Set(slot with { Key=key with { MeshMember="dc-object/02/2130/8" } }, Second));
        Reject(()=>first.Set(slot with { Key=key with { MeshMember="dc-object/2/2133/8" } }, Second));
        var doc=JsonNode.Parse(first.ToUtf8())!;
        var history=doc["changes"]!.AsArray();
        history.Add(history[0]!.DeepClone());
        Reject(()=>Manifest.Parse(JsonSerializer.SerializeToUtf8Bytes(doc)));
        history.RemoveAt(1);
        doc["future"] = new JsonArray(3,4,5);
        history[0]!["source"]!["annotation"]="keep";
        var edited=Manifest.Parse(JsonSerializer.SerializeToUtf8Bytes(doc)).Set(slot, Second);
        Require(JsonNode.DeepEquals(doc,JsonNode.Parse(edited.Undo().ToUtf8())), "Lost future fields.");
        doc["version"]=2;
        var future=JsonSerializer.SerializeToUtf8Bytes(doc);
        var opaque=Manifest.Parse(future);
        Require(opaque.IsReadOnly && opaque.ToUtf8().SequenceEqual(future), "Future version was rewritten.");
        try { opaque.Set(slot, Second); throw new InvalidOperationException("Future version accepted edits."); }
        catch (NotSupportedException) {}
        Console.WriteLine("PASS malformed, duplicate and oversized inputs rejected, additive fields retained, later versions read-only.");
    }

    public static async Task RunAsync(string input, string? projectDirectory=null)
    {
        Synthetic();
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token=deadline.Token;
        string path=ArchiveReader.ResolveIndex(input);
        using var index=SourceIdentity.OpenPinned(path);
        if(RandomAccess.GetLength(index)!=10465049) throw new InvalidDataException("Unexpected index size.");
        long charged=2*10465049;
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0 || Interlocked.Add(ref charged,n)>384L<<20)
                throw new InvalidOperationException("Override proof request bound at "+stage);
        });
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        Require(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4" &&
            source.IndexStamp.Reliable, "Source mismatch.");
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        var budget=new AssetMemoryBudget(768L<<20);
        ResourceIdentity Id(int n)=>new(source.IndexContentId,n);
        try
        {
            await using var pin=ArchiveSourceSession.Acquire(source,budget.Reserve);
            await using var refs=new CatalogReferenceProvider(source,budget);
            await using var catalogs=new TextureCatalogSession(source,revision,referenceProvider:refs);
            using var pause=catalogs.PauseBackgroundDiscovery();
            await using var textures=new NativeTextureSession(catalogs);
            var loader=new NativeModelSession(textures,budget);
            var project=Manifest.Empty;
            var store=projectDirectory==null ? null : MaterialOverrideProject.Create(projectDirectory);
            foreach(var (catalog,container,rig,digest) in new (int,int,uint,string)[]
            {
                (229301,229402,779,"8e667b6665060a60de55503d3e34ba41e62037b1df7ce95a2100b7a622bd081f"),
                (177407,177508,356,"0eb04814c823e6619133bb7669ee7686e737cf2d8cdd8bf267f6145c2280fefa"),
                (229453,229454,502,"fcf2a9e2df17643e863ecd0008b63e7c9d02e551b44217e0ee1196ef73ad598f"),
                (229093,229094,688,"df57a83bf8e189b1785c965cb88921727d68cced115e75f82226f80da7d115a7"),
                (40895,41096,429,"8fc42f27151e30910564e2c7b01cc52225ec0398c36b207f7241811e5c5790fa"),
                (110970,111071,642,"878fcddfb73e51380a97e3a267cb767eae317989843de6aa997348ed596c52a5")
            })
            {
                long before=charged;
                using var lease=await NativeContainerLease.OpenMetadataAsync(source,Id(container),budget,token);
                Require(Convert.ToHexStringLower(SHA256.HashData(lease.Directory.RawDirectory))==digest, "Directory mismatch.");
                var skeleton=lease.Directory.FindNative(2013,rig).Single();
                using var catalogRows=await refs.ReadAsync(Id(catalog),token);
                var descriptor=new AssetDescriptor(skeleton.Identity,revision,"Characters","Control",null,
                    AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],lease.SourceExtents);
                var binding=new CharacterModelBindingReader().Read(lease,descriptor,Id(catalog),catalogRows.Result,
                    new(IncludeAnimationLinks:false),token);
                var lod=binding.Lods.Single(l=>l.LodOrdinal==0);
                Require(binding.Diagnostic==null && lod.Diagnostic==null && lod.Selection!=null &&
                    lod.MeshDataResolution.Status==ReferenceStatus.Unique &&
                    lod.MeshDataResolution.Candidates.Single()==lod.Selection.MeshIdentity, "Ambiguous LOD.");
                using var skeletonSession=await NativeSkeletonBindingSession.FromContainerAsync(lease,binding,revision,token);
                using var retained=skeletonSession.AcquireLease();
                // Cross-check against the existing model preparation path, without starting a renderer.
                using var model=await loader.LoadSnapshotAsync(lease,Id(catalog),[lod.Selection!],
                    token:token,maximumPreviewDimension:128,bindRig:retained);
                var mesh=model.Meshes.Values.Single();
                var selected=(from part in mesh.Geometry.Primitives.Select((p,i)=>(p,i))
                              let material=model.Materials[mesh.MaterialsByPrimitive![part.p.Key]]
                              where material.PreparationComplete
                              from pair in material.TexturesBySlot.OrderBy(p=>p.Key)
                              select (part,material,pair)).First();
                var key=new MaterialSlotKey(container,mesh.Identity.MemberPath!,mesh.GroupIndex,selected.part.i,selected.pair.Key);
                var proof=await NativeMaterialSlotReader.CaptureAsync(textures,lease,Id(catalog),key,token);
                Require(selected.part.p.Key==$"{mesh.Key}/part/{key.Primitive}" &&
                    proof.MaterialMember==selected.material.Asset.Identity.MemberPath &&
                    proof.TextureMember==selected.pair.Value.NativeIdentity.MemberPath &&
                    proof.TextureResource==selected.pair.Value.SourceIdentity?.Ordinal, "Native and prepared binding mismatch.");
                project=Manifest.Parse(project.Set(proof,First).ToUtf8());
                if(store!=null)
                {
                    store=store.Set(proof,First,token);
                    store=MaterialOverrideProject.Open(projectDirectory!,token);
                    Require(store.Journal.ToUtf8().SequenceEqual(project.ToUtf8()),"Disk journal changed.");
                }
                await NativeMaterialSlotReader.ValidateAsync(store?.Journal??project,textures,lease,Id(catalog),key,
                    store?.Read(proof,token)??First,token);
                var prior=charged;
                try
                {
                    await NativeMaterialSlotReader.CaptureAsync(textures,lease,Id(catalog),key,new CancellationToken(true));
                    throw new InvalidOperationException("Ignored cancellation.");
                }
                catch(OperationCanceledException) {}
                Require(prior==charged, "Cancelled proof read assets.");
                lease.EnsureUnchanged();
                Console.WriteLine($"PASS catalog {catalog} mesh {key.MeshMember} group {key.Group} part {key.Primitive} shader {proof.MaterialMember} slot {key.Slot} texture {proof.TextureMember} source {proof.TextureResource}, {charged-before} charged.");
            }
            Require(project.Active().Count()==6 && project.Undo().Active().Count()==5,"Project target count.");
            var shared=project.Active().Select(e=>e.Source).Where(s=>s.TextureResource==6760).ToArray();
            Require(shared.Length==3 && shared.Select(s=>s.Key.Container).Distinct().Count()==3 &&
                shared.Select(s=>s.EvidenceSha256).Distinct().Count()==3,"Shared payload collapsed distinct native uses.");
            var edited=Manifest.Parse(project.Set(shared[0],Second).ToUtf8());
            edited.Validate(shared[0],Second);
            foreach(var original in shared.Skip(1)) edited.Validate(original,First);
            edited.Undo().Validate(shared[0],First);
            if(store!=null)
            {
                store=store.Set(shared[0],Second,token);
                store=MaterialOverrideProject.Open(projectDirectory!,token);
                Require(store.Read(shared[0],token).SequenceEqual(Second) &&
                    shared.Skip(1).All(s=>store.Read(s,token).SequenceEqual(First)),"Shared replacement escaped its slot.");
                store=store.Undo(token);
                var restored=MaterialOverrideProject.Open(projectDirectory!,token);
                Require(restored.Revision==8 && restored.Journal.ToUtf8().SequenceEqual(project.ToUtf8()) &&
                    restored.Read(shared[0],token).SequenceEqual(First) &&
                    Directory.EnumerateFiles(projectDirectory!,"*.blob").Count()==2,"Disk undo or content reuse failed.");
                Console.WriteLine($"PASS persisted six native bindings, two synthetic assets, eight commits, {restored.BytesUsed} bytes.");
            }
            Console.WriteLine("PASS one shared texture resource, three independent slot uses, one reversible change.");
            Console.WriteLine($"PASS six original bindings and project undo, {project.ToUtf8().Length} metadata bytes.");
        }
        finally
        {
            Console.WriteLine($"Total charged {charged}, peak {budget.PeakBytes}, final {budget.UsedBytes}.");
            Require(budget.UsedBytes==0,"Leaked source reservation.");
        }
    }
}
