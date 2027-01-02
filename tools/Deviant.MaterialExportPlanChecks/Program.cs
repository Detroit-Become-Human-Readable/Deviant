using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Containers;
using Deviant.Formats.Textures;

if(args is ["--native-identity-prefix-coverage",var prefixIndex]){await NativeIdentityCoverageChecks.RunAsync(prefixIndex,prefixOnly:true);return;}
if(args is ["--native-identity-coverage-larger",var largerIdentityIndex]){await NativeIdentityCoverageChecks.RunAsync(largerIdentityIndex,true);return;}
if(args is ["--native-identity-coverage",var identityIndex]){await NativeIdentityCoverageChecks.RunAsync(identityIndex);return;}
if(args is ["--pivot-cohort",var pivotCohort]){await NativePivotTranslationChecks.DiscoverActualAsync(pivotCohort);return;}
if(args is ["--pivot-native-placement",var pivotIndex,var pivotFirst,var pivotSecond,var pivotOutput]){await NativePivotTranslationChecks.RunActualAsync(pivotIndex,pivotFirst,pivotSecond,pivotOutput);return;}
if(args is ["--placed-batch-rigid-archive",var placedBatchIndex,var placedFirst,var placedSecond,var placedBatchOutput]){await NativeRigidPlacedBatchChecks.RunAsync(placedBatchIndex,placedFirst,placedSecond,placedBatchOutput);return;}
if(args is ["--batch-rigid-archive",var batchIndex,var firstRecipe,var secondRecipe,var batchOutput]){await NativeRigidBatchChecks.RunAsync(batchIndex,firstRecipe,secondRecipe,batchOutput);return;}
if(args is ["--check-placed-recipe",var placedRecipeSource,var unplacedRecipe])
{
    await PlacedMeshRecipeChecks.RunAsync(placedRecipeSource,unplacedRecipe);return;
}
if(args is ["--detached-node-translation",var translationIndex,var translatedRecipe])
{
    await DetachedNodeTranslationChecks.RunAsync(translationIndex,translatedRecipe);return;
}
if(args is ["--detached-node-translation",var translationOnlyIndex])
{
    await DetachedNodeTranslationChecks.RunAsync(translationOnlyIndex);return;
}
if(args is ["--native-physics-pair-audit",var physicsPairIndex]){await NativeReferenceRemapChecks.AuditPhysicsPairsAsync(physicsPairIndex);return;}
if(args is ["--native-reference-audit",var auditIndex])
{
    await NativeReferenceRemapChecks.RunAsync(auditIndex);return;
}
if(args is ["--discover-rigid-sources",var discoverRigidIndex]){await VariableRigidMeshChecks.DiscoverSourcesAsync(discoverRigidIndex);return;}
if(args is ["--multiple-rigid-packages",var multiIndex,var multiFixtures,var multiCube,var multiOutput]){await VariableRigidMeshChecks.RunMultiplePackagesAsync(multiIndex,multiFixtures,multiCube,multiOutput);return;}
if(args is ["--multiple-rigid-packages",var multiIndex2,var multiFixtures2,var multiCube2]){await VariableRigidMeshChecks.RunMultiplePackagesAsync(multiIndex2,multiFixtures2,multiCube2);return;}
if(args is ["--broader-rigid",var broaderIndex,var broaderFixtures,var broaderCube,var broaderOutput]){await VariableRigidMeshChecks.RunBroaderSourcesAsync(broaderIndex,broaderFixtures,broaderCube,broaderOutput);return;}
if(args is ["--broader-rigid",var broaderIndex2,var broaderFixtures2,var broaderCube2]){await VariableRigidMeshChecks.RunBroaderSourcesAsync(broaderIndex2,broaderFixtures2,broaderCube2);return;}
if(args is ["--variable-rigid",var rigidIndex,var variableFixtures])
{
    await VariableRigidMeshChecks.RunAsync(rigidIndex,variableFixtures);return;
}
if(args is ["--check-fbx-adapter",var blenderExe,var authoredFixtures])
{
    await AuthoredFbxAdapterChecks.RunAsync(blenderExe,authoredFixtures);return;
}
if(args is ["--preview-placed-rigid-archive",var placedSource,var placedRecipe,var placedDirectory])
{
    await NativeRigidArchivePreviewChecks.CreateFileFixtureAsync(placedSource,placedRecipe,placedDirectory,true);return;
}
if(args is ["--check-placed-rigid-archive",var placedOriginal,var placedReplay,var placedIndex])
{
    await NativeRigidArchivePreviewChecks.ColdVerifyAsync(placedOriginal,placedReplay,placedIndex,true);return;
}
if(args is ["--preview-rigid-archive",var sourceArchive,var authoredRecipe,var previewDirectory])
{
    await NativeRigidArchivePreviewChecks.CreateFileFixtureAsync(sourceArchive,authoredRecipe,previewDirectory);
    return;
}
if(args is ["--check-rigid-archive",var originalArchive,var replayRecipe,var previewArchive])
{
    await NativeRigidArchivePreviewChecks.ColdVerifyAsync(originalArchive,replayRecipe,previewArchive);
    return;
}
if (args is ["--replay-rigid-recipe", var recipeIndex, var recipePath])
{
    await NativeRigidMeshRecipeChecks.ReplayFileAsync(recipeIndex,recipePath);
    return;
}
if (args is ["--pinned-rigid-replacement", var outputSourceIndex, var outputAuthoredCube, var recipeOutput])
{
    await NativeMeshLayoutEvidenceChecks.TestReplacementAsync(outputSourceIndex,outputAuthoredCube,recipeOutput);
    return;
}
if (args is ["--pinned-rigid-replacement", var rigidSourceIndex, var authoredCube])
{
    await NativeMeshLayoutEvidenceChecks.TestReplacementAsync(rigidSourceIndex,authoredCube);
    return;
}
if (args is ["--find-simple-mesh", var simpleMeshIndex])
{
    await NativeMeshLayoutEvidenceChecks.DiscoverSimpleAsync(simpleMeshIndex);
    return;
}
if (args is ["--pinned-mesh-layout", var meshLayoutIndex])
{
    await NativeMeshLayoutEvidenceChecks.RunAsync(meshLayoutIndex);
    return;
}
if (args is ["--authored-glb", var authoredGlb])
{
    AuthoredMeshImportChecks.RunActual(authoredGlb);
    return;
}
if (args is ["--pinned-overlay-origins", var pinnedOrigins])
{
    await OverlayOriginDiscoveryChecks.InspectPinnedAsync(pinnedOrigins);
    return;
}
if (args is ["--find-overlay-origins-medium", var discoveryMedium])
{
    await OverlayOriginDiscoveryChecks.RunAsync(discoveryMedium, true);
    return;
}
if (args is ["--find-overlay-origins", var discoveryIndex])
{
    await OverlayOriginDiscoveryChecks.RunAsync(discoveryIndex);
    return;
}
if (args is ["--reopen-private-fixture", var fixtureDirectory, var fingerprint])
{
    ProjectTextureStoreChecks.Reopen(fixtureDirectory, fingerprint);
    return;
}

AuthoredMeshImportChecks.Run();
NativeRigidMeshRecipeChecks.RunFixtures();
NativeRigidBatchChecks.RunFixtures();
NativeRigidArchivePreviewChecks.RunNamespaceFixtures();
NativeReferenceRemapChecks.RunFixtures();
DetachedNodeTranslationChecks.RunFixtures();
NativePivotTranslationChecks.RunFixtures();

static void Require(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

// Rebuild the pre-plan v1 receipt from the published metadata alone.
static string ReceiptDigest(MaterialExportPlan plan)
{
    var original = plan.Selection.Original;
    var revision = original.Revision;
    var key = original.Key;
    string Id(long ordinal, string? member = null) => new ResourceIdentity(revision.IndexContentId, ordinal, member).Key;
    var catalog = Id(original.Catalog);
    var texture = Id(key.Container, plan.Texture.Member);
    var payloads = plan.Payloads.Select(p => Id(p.Row.Ordinal) + ":" + p.Verified.PayloadSha256).Order(StringComparer.Ordinal);
    var version = Hash(Encoding.UTF8.GetBytes(string.Join("\n", revision.IndexContentId + ":" + revision.PhysicalSourceStamp,
        Id(original.TextureResource), texture, Id(key.Container, plan.FileTextMember) + ":" + plan.FileText.Sha256,
        catalog + ":" + plan.CatalogTable.Verified.PayloadSha256, "", string.Join("\n", payloads))));
    return SourceIdentity.HashFields("deviant-material-slot-v1",
        [catalog, Id(key.Container, plan.Mesh.Member), key.Group.ToString(CultureInfo.InvariantCulture),
         key.Primitive.ToString(CultureInfo.InvariantCulture), Id(key.Container, plan.Shader.Member),
         key.Slot.ToString(CultureInfo.InvariantCulture), texture, plan.Directory.Sha256, plan.Mesh.Payload.Sha256,
         plan.Shader.Payload.Sha256, plan.Slot.Sha256, plan.Texture.Payload.Sha256, version]);
}

static byte[] Dds(bool srgb, int width = 2)
{
    var bytes = new byte[148 + 4 * width];
    "DDS "u8.CopyTo(bytes);
    Put(4, 124); Put(8, 0x100f); Put(12, 1); Put(16, (uint)width); Put(20, (uint)width * 4);
    Put(28, 1); Put(76, 32); Put(80, 4); "DX10"u8.CopyTo(bytes.AsSpan(84)); Put(108, 0x1000);
    Put(128, srgb ? 29u : 28u); Put(132, 3); Put(140, 1);
    return bytes;
    void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
}

static async Task Synthetic()
{
    var b = new AssetMemoryBudget(4L << 20);
    var bytes = Dds(false);
    var id = new ResourceIdentity(new string('a', 64), 4);
    var mip = new NativeTextureMipSource(0, 2, 1, id, Hash(bytes), Hash(bytes.AsSpan(148)),
        new("test.dat", 16, bytes.Length, Hash(bytes)), new(id, 0, 8));
    var original = new NativeTextureDecodedDocument(new DdsTextureReader().Read(bytes), [mip], 1, []);
    MaterialReplacementProfile Check(byte[] input, NativeTextureDecodedDocument? source = null,
        AssetMemoryBudget? budget = null, CancellationToken token = default) =>
        MaterialExportPlanReader.InspectDds(source ?? original, input, budget ?? b, token);
    Require(Check(bytes).ColorSpaceMatches && !Check(Dds(true)).ColorSpaceMatches, "Color profile.");
    Require(Check(Dds(false, 2048)).Replacement.Width == 2048, "Width boundary.");
    await Reject<InvalidDataException>(() => Task.FromResult(Check(Dds(false, 2049))));
    await Reject<InvalidDataException>(() => Task.FromResult(Check(new byte[MaterialOverrideManifest.MaximumReplacementBytes + 1])));
    await Reject<InvalidDataException>(() => Task.FromResult(Check([..bytes, 0])));
    await Reject<TextureFormatException>(() => Task.FromResult(Check(bytes[..^1])));
    await Reject<TextureFormatException>(() => Task.FromResult(Check("not DDS"u8.ToArray())));
    await Reject<InvalidDataException>(() => Task.FromResult(Check(bytes, original with { OmittedMipIndices = [0] })));
    await Reject<InvalidDataException>(() => Task.FromResult(Check(bytes, original with { SupportedMips = [] })));
    await Reject<InvalidDataException>(() => Task.FromResult(Check(bytes, original with { SupportedMips = [mip, mip] })));
    await Reject<InvalidDataException>(() => Task.FromResult(Check(bytes, original with { TotalMipCount = 2 })));
    await Reject<InvalidDataException>(() => Task.FromResult(Check(bytes, original with { SupportedMips = [mip with { MipIndex = 1 }] })));
    await Reject<InvalidDataException>(() => Task.FromResult(Check(bytes, original with { SupportedMips = [mip with { MipExtent = null }] })));
    await Reject<InvalidDataException>(() => Task.FromResult(Check(bytes, original with { SupportedMips = [mip with { DecodedSha256 = "" }] })));
    await Reject<OperationCanceledException>(() => Task.FromResult(Check(bytes, token: new(true))));
    var small = new AssetMemoryBudget(1);
    await Reject<ArchiveException>(() => Task.FromResult(Check(bytes, budget: small)));
    Require(small.UsedBytes == 0 && b.UsedBytes == 0, "Image inspection leaked memory.");
    var unknown = "{\"version\":1,\"changes\":[],\"opaque\":{\"future\":42}}"u8.ToArray();
    Require(MaterialOverrideManifest.Parse(unknown).ToUtf8().SequenceEqual(unknown), "Unknown metadata changed.");
    Console.WriteLine("PASS DDS profile, malformed/truncated/extra data, mip gaps, duplicates, limits, cancellation, additive metadata.");
}

await Synthetic();
FileTextRoundtripChecks.Run();
DetachedTextureBufferChecks.Run();
DetachedResizedTextureChecks.Run();
MaterialDetachedEligibilityChecks.Run();
NativeMaterialBindingCensusChecks.Run();
if (args.Length == 0)
{
    await DetachedTextureBufferChecks.CheckArchiveRoundTripAsync();
    await DetachedResizedTextureChecks.CheckAppendReplacementAsync();
    return;
}
if (args.Length != 2 || args[0] is not ("--pinned" or "--pinned-local" or "--pinned-etf"))
    throw new ArgumentException("Supply --pinned, --pinned-local or --pinned-etf and a local PC index.");
bool etfOnly = args[0] == "--pinned-etf";
bool localOnly = args[0] == "--pinned-local" || etfOnly;
var input = args[1];
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = deadline.Token;
var path = ArchiveReader.ResolveIndex(input);
using var index = SourceIdentity.OpenPinned(path);
const long length = 10465049;
Require(RandomAccess.GetLength(index) == length, "Index size mismatch.");
long charged = 2 * length;
using var guard = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage, n) =>
{
    token.ThrowIfCancellationRequested();
    if (n <= 0 || Interlocked.Add(ref charged, n) > 256L << 20)
        throw new InvalidOperationException("Read limit at " + stage);
});
var snapshot = await new ArchiveReader().OpenAsync(path, cancellationToken: token);
Require(snapshot.IndexContentId == "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4" &&
    snapshot.IndexStamp.Reliable && snapshot.ReliableVolumeStamps, "Index pin failed.");
var revision = new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp);
ResourceIdentity Id(int n) => new(snapshot.IndexContentId, n);
var cases = new (int Catalog, int Container, string Mesh, int Slot, string Shader, string Texture, int Source, string Hash)[]
{
    (229301,229402,"241/2130/220240",2,"13/2133/88606","9/2137/228805",229333,"8e667b6665060a60de55503d3e34ba41e62037b1df7ce95a2100b7a622bd081f"),
    (177407,177508,"268/2130/189021",1,"3/2133/73507","1/2137/206702",3663,"0eb04814c823e6619133bb7669ee7686e737cf2d8cdd8bf267f6145c2280fefa"),
    (229453,229454,"179/2130/202101",0,"4/2133/85064","0/2137/241655",6760,"fcf2a9e2df17643e863ecd0008b63e7c9d02e551b44217e0ee1196ef73ad598f"),
    (229093,229094,"260/2130/212596",0,"6/2133/88626","2/2137/198649",6760,"df57a83bf8e189b1785c965cb88921727d68cced115e75f82226f80da7d115a7"),
    (40895,41096,"551/2130/196986",0,"72/2133/61969","68/2137/171731",6760,"8fc42f27151e30910564e2c7b01cc52225ec0398c36b207f7241811e5c5790fa"),
    (110970,111071,"245/2130/209577",1,"2/2133/86872","1/2137/247479",40202,"878fcddfb73e51380a97e3a267cb767eae317989843de6aa997348ed596c52a5")
};

if (localOnly) cases = cases.Where(c => c.Catalog == 229453).ToArray();
var budget = new AssetMemoryBudget(512L << 20);
var temp = Directory.CreateTempSubdirectory("deviant-material-plan-");
var location = Path.Combine(temp.FullName, "synthetic");
string[] Inventory() => Directory.EnumerateFiles(location).Order().Select(p =>
    Path.GetFileName(p) + "/" + Hash(File.ReadAllBytes(p)) + "/" + File.GetLastWriteTimeUtc(p).Ticks).ToArray();
try
{
    await using var pin = ArchiveSourceSession.Acquire(snapshot, budget.Reserve);
    await using var refs = new CatalogReferenceProvider(snapshot, budget);
    await using var catalogs = new TextureCatalogSession(snapshot, revision, referenceProvider: refs);
    using var pause = catalogs.PauseBackgroundDiscovery();
    await using var textures = new NativeTextureSession(catalogs);
    var project = MaterialOverrideProject.Create(location);
    foreach (var c in cases)
    {
        using var lease = await NativeContainerLease.OpenMetadataAsync(snapshot, Id(c.Container), budget, token);
        Require(Hash(lease.Directory.RawDirectory) == c.Hash, "Directory mismatch.");
        var key = new MaterialSlotKey(c.Container, "dc-object/" + c.Mesh, 0, 0, c.Slot);
        var receipt = await NativeMaterialSlotReader.CaptureAsync(textures, lease, Id(c.Catalog), key, token);
        Require(receipt.TextureMember == "dc-object/" + c.Texture && receipt.MaterialMember == "dc-object/" + c.Shader &&
            receipt.TextureResource == c.Source && receipt.Revision == revision, "Wrong original binding.");
        var frame = lease.Directory.Objects.Single(f => f.Identity.MemberPath == receipt.TextureMember);
        Require(new NativeCommonPrefixReader().TryRead(frame, out var prefix, out _, token), "Missing FILETEXT.");
        int start = prefix!.NextClassOffset + 12;
        bool srgb = frame.RawPayload.Span[start] is not (2 or 18 or 19 or 25) && frame.RawPayload.Span[start + 14] == 1;
        project = project.Set(receipt, Dds(srgb), token);
    }

    var before = Inventory();
    var shared = new HashSet<string>();
    foreach (var c in cases)
    {
        using var lease = await NativeContainerLease.OpenMetadataAsync(snapshot, Id(c.Container), budget, token);
        var key = new MaterialSlotKey(c.Container, "dc-object/" + c.Mesh, 0, 0, c.Slot);
        var selection = MaterialExportSelection.FromProject(project, key);
        Task<MaterialExportPlan> Read(MaterialExportSelection selected, CancellationToken ct) =>
            MaterialExportPlanReader.InspectAsync(location, selected, textures, lease, Id(c.Catalog), key, ct);
        long previous = charged;
        await Reject<OperationCanceledException>(() => Read(selection, new(true)));
        var old = selection.Original with { Revision = revision with { PhysicalSourceStamp = new string('0', 64) } };
        await Reject<InvalidDataException>(() => Read(selection with { Original = old }, token));
        Require(charged == previous, "Read on cancellation or stale source.");
        var plan = await Read(selection, token);
        Require(ReceiptDigest(plan) == selection.Original.EvidenceSha256, "Original slot digest changed.");
        if (localOnly && c.Catalog == 229453)
        {
            // This actual stock BC4 mip chain must not be treated as an editable BGRA8 overlay.
            // Create a valid portable envelope with the real selected slot/source hashes but a
            // deliberately incompatible authored RGBA image. It must fail during fresh proof.
            byte[] replacement = Dds(false);
            var firstPayload = plan.Payloads.First(p => p.Row.Ordinal == selection.Original.TextureResource);
            var firstMip = plan.Mips.First(m => m.MipIndex == 0);
            var receipt = new TextureOverlayReceipt(1,selection.Original,1,plan.CatalogTable.Verified.PayloadSha256!,
                plan.FileText.Sha256,firstPayload.Row.Id,firstPayload.Verified.PayloadSha256!,new string('f',64),
                firstMip.DecodedSha256,Hash(replacement.AsSpan(148)),2,1,false,Hash(replacement),replacement.Length);
            TextureOverlayPackage Package(TextureOverlayReceipt value)
            {
                byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(value);
                byte[] envelope = new byte[44 + manifest.Length + replacement.Length];
                "DTXOVL01"u8.CopyTo(envelope);
                BinaryPrimitives.WriteInt32LittleEndian(envelope.AsSpan(8),manifest.Length);
                SHA256.HashData(manifest).CopyTo(envelope,12);
                manifest.CopyTo(envelope,44);replacement.CopyTo(envelope,44+manifest.Length);
                return TextureOverlayPackage.Read(new MemoryStream(envelope),budget,token);
            }
            var exactPackage=Package(receipt);
            try
            {
                await TextureOverlayPreflight.InspectArchiveAsync(exactPackage,textures,lease,Id(c.Catalog),key,token);
                throw new InvalidOperationException("Unsupported stock BC4 overlay accepted.");
            }
            catch(InvalidDataException error)
            {
                Require(error.Message.StartsWith("Unsupported overlay origin",StringComparison.Ordinal),
                    "Actual source did not reach the expected exact layout decision: "+error.Message);
            }
            var stalePackage=Package(receipt with {Owner=old});
            long admissionBefore=charged;
            await Reject<InvalidDataException>(()=>TextureOverlayPreflight.InspectArchiveAsync(stalePackage,textures,lease,Id(c.Catalog),key,token));
            Require(charged==admissionBefore,"Stale archive receipt caused source reads.");
            Console.WriteLine("PASS real retail selected BC4 slot/source verified then unsupported overlay refused; stale stamp refused before reads.");
        }
        var texture = lease.Directory.Objects.Single(f => f.Identity.MemberPath == "dc-object/" + c.Texture);
        int fileTextStart = checked((int)(plan.FileText.Extent.Offset - texture.PayloadExtent.Offset));
        int fileTextLength = checked((int)plan.FileText.Extent.Length);
        Require(plan.FileText.Extent.Container == lease.Identity &&
            fileTextStart >= 0 && fileTextLength >= 112 &&
            fileTextStart <= texture.RawPayload.Length - fileTextLength &&
            texture.RawPayload.Span.Slice(fileTextStart, 8).SequenceEqual("FILETEXT"u8) &&
            plan.FileTextRoundTripSha256 == plan.FileText.Sha256 &&
            plan.FileTextRoundTripSha256 == Hash(texture.RawPayload.Span.Slice(fileTextStart, fileTextLength)),
            "Encoded FILETEXT proof differs from the independently retained member bytes.");
        var shader = lease.Directory.Objects.Single(f => f.Identity.MemberPath == "dc-object/" + c.Shader);
        int offset = 83 + 13 * c.Slot;
        Require(plan.Selection == selection && plan.Directory.Sha256 == c.Hash &&
            plan.ContainerMetadata.Row == snapshot.Records[c.Container] && plan.CatalogTable.Row == snapshot.Records[c.Catalog] &&
            plan.Slot.Extent == new DecodedExtent(lease.Identity, shader.PayloadExtent.Offset + offset, 13) &&
            plan.SlotReference.Extent == new DecodedExtent(lease.Identity, shader.PayloadExtent.Offset + offset + 4, 8) &&
            plan.Slot.Sha256 == Hash(shader.RawPayload.Span.Slice(offset, 13)) &&
            plan.SlotReference.Sha256 == Hash(shader.RawPayload.Span.Slice(offset + 4, 8)), "Decoded slot mismatch.");
        Require(plan.Payloads.First().Row == snapshot.Records[c.Source] &&
            plan.Payloads.All(p => p.Verified.Offset == p.Row.Offset && p.Verified.Length == p.Row.StoredSize &&
                p.Verified.PayloadSha256?.Length == 64 && p.Verified.RelativeSource == p.Row.VolumeName) &&
            plan.References.Select(r => r.ResourceOrdinal).Distinct().SequenceEqual(plan.Payloads.Select(p => p.Row.Ordinal)) &&
            plan.Mips.Length == plan.Dds.Original.Mips && plan.Mips.All(m => m.MipExtent?.Container == m.Identity &&
                m.OriginalSha256 == plan.Payloads.Single(p => p.Row.Ordinal == m.Identity.Ordinal).Verified.PayloadSha256),
            "Incomplete physical or decoded mip evidence.");
        Require(plan.OtherActiveEditsOnPrimitive == 0 && plan.OtherActiveEditsWithSameBaseResource == (!localOnly && c.Source == 6760 ? 2 : 0) &&
            plan.SharedUseOutsideProject == "Unresolved" && plan.ShaderRole == "Unresolved" &&
            plan.TransitiveDependencies == "Unresolved" && plan.NativeWrite == "Unsupported", "Scope widened.");
        if (c.Source == 6760) shared.Add(selection.Original.EvidenceSha256);
        byte[] json = plan.ToUtf8();
        using var parsed = JsonDocument.Parse(json);
        Require(parsed.RootElement.GetProperty("version").GetInt32() == 1 &&
            parsed.RootElement.GetProperty("fileTextRoundTripSha256").GetString() == plan.FileTextRoundTripSha256 &&
            json.Length < 128 * 1024 &&
            !Encoding.UTF8.GetString(json).Contains("originalBytes", StringComparison.OrdinalIgnoreCase) &&
            !Encoding.UTF8.GetString(json).Contains("synthetic", StringComparison.OrdinalIgnoreCase), "Unexpected plan content.");
        if (localOnly)
        {
            long prior = charged;
            var local = await MaterialExportPlanReader.InspectAsync(location,selection,textures,lease,Id(c.Catalog),key,token,includeLocalUses:true);
            Console.WriteLine($"Local scan diagnostic: {local.LocalUseDiagnostic ?? "(none)"}; extra complete inspection charge {charged-prior} B");
            Require(local.LocalUses != null && local.LocalUseDiagnostic == null,"Opt-in local scan unavailable.");
            var report = local.LocalUses!;
            Require(plan.LocalUses == null && plan.LocalUseDiagnostic == null &&
                (local with { LocalUses=null, LocalUseDiagnostic=null }).ToUtf8().SequenceEqual(json),
                "Optional scan changed verified selected material plan.");
            Require(report.Container == c.Container && report.Catalog == c.Catalog && report.OtherConsumers == "Unresolved" &&
                local.SharedUseOutsideProject == "Unresolved" && local.NativeWrite == "Unsupported",
                "Scan widened scope.");
            Require(report.KnownCatalogRows >= 1 && report.KnownFileTextReferences >= 1 && report.KnownPrimitiveSlots >= 1 &&
                report.KnownPrimitiveSlots > report.OtherKnownPrimitiveSlots &&
                report.Rows.All(r => local.Payloads.Any(p => r.PayloadOrdinal == p.Row.Ordinal && r.PayloadType == p.Row.Type && r.PayloadId == p.Row.Id)),
                "Selected typed payload use was not rediscovered.");
            Console.WriteLine($"LOCAL container={report.Container}, catalog={report.Catalog}, frames={lease.Directory.Objects.Count}, metadata={lease.Directory.RawDirectory.Length+lease.Directory.RawBody.Length} B, physical={lease.SourceExtents.Sum(e=>e.Length)} B, table={local.CatalogTable.Verified.Length} B, payloads={local.Payloads.Length}");
            Console.WriteLine($"LOCAL confirmed catalog={report.KnownCatalogRows}, FILETEXT={report.KnownFileTextReferences}, primitive-slot links={report.KnownPrimitiveSlots}, other links={report.OtherKnownPrimitiveSlots}, possible={report.PossibleMatches}, gaps={report.UnresolvedGaps}, unknown frames={report.UnknownFrameCount}, opaque suffixes={report.OpaqueShaderSuffixes}, mesh complete={report.MeshCoverageComplete}, payload complete={report.PayloadCoverageComplete}, limit={report.LimitReached}, omitted display={report.OmittedDisplayRows}");
            Console.WriteLine("LOCAL gaps="+string.Join(",",report.GapCodes));
            foreach (var row in report.Rows)
                Console.WriteLine($"LOCAL row {row.PayloadOrdinal}/{row.PayloadType}/{row.PayloadId} {row.Kind} {row.Source.Split(':',3).Last()} seq={row.Sequence} group={row.Group} primitive={row.Primitive} slot={row.Slot} unique={row.Unique} selected={row.SelectedPrimitive}");
            Require(before.SequenceEqual(Inventory()),"Opt-in inspection changed project inventory.");
            if (etfOnly)
            {
                var layout=local.NativeLayout;
                var eligibility=local.DetachedCandidate;
                Console.WriteLine($"ETF native format={layout.Format}, converted={layout.Converted}, group={layout.SizeGroupSelector}, descriptors={layout.DescriptorCount}, {layout.Width}x{layout.Height}, mips={layout.MipCount}, srgb={layout.IsSrgb}; original DDS={local.Dds.Original.Format}, layout qualified={eligibility.ByteLayoutQualified}, candidate={eligibility.CanConstructCandidate}");
                Console.WriteLine("ETF layout blockers="+string.Join(",",eligibility.LayoutIssues.Select(i=>i.Code))+
                    "; remaining="+string.Join(",",eligibility.RemainingProofs.Select(i=>i.Code)));
                foreach(var payload in local.Payloads)
                {
                    var row=payload.Row;
                    var identity=new ResourceIdentity(snapshot.IndexContentId,row.Ordinal);
                    var reference=local.References.Single(r=>r.ResourceOrdinal==row.Ordinal);
                    var expected=(long)reference.FollowingUInt32;
                    Require(row.StoredSize is > TextureBufferPatternInspector.HeaderLength and <= TextureBufferPatternInspector.MaximumStoredBytes &&
                        expected is > 0 and <= TextureBufferPatternInspector.MaximumDecodedBytes,"ETF bound exceeded.");
                    using var scratch=budget.Reserve(checked(row.StoredSize*3+expected*4+(1L<<20)),"pinned ETF segment verification");
                    var bytes=await new ArchiveResourceResolver(snapshot).ReadAsync(identity,0,(int)row.StoredSize,token);
                    Require(Hash(bytes)==payload.Verified.PayloadSha256,"ETF stored digest changed.");
                    var parsedEtf=new TextureBufferPatternInspector().Parse(bytes,identity,revision,payload.Verified,row.Type,
                        TextureBufferPatternProfile.ObservedEtfSeGsCandidateV1,cancellationToken:token);
                    Require(parsedEtf.Value!=null,"ETF parser refused: "+string.Join("; ",parsedEtf.Diagnostics));
                    var pattern=parsedEtf.Value!;
                    var segs=pattern.Segments;
                    Require(pattern.StoredExtent==payload.Verified &&
                        (row.Type==2229 ? pattern.Kind==TextureBufferPatternKind.Raw : pattern.Kind==TextureBufferPatternKind.RawLod) &&
                        segs.DeclaredDecodedLength==expected && segs.ActualDecodedLength==expected &&
                        segs.DecodedPrefix.Length==expected && segs.RawSuffix.Length==0,"ETF envelope or FILETEXT padded size mismatch.");
                    int literal=0, compressed=0;
                    long literalDecoded=0, compressedDecoded=0;
                    foreach(var chunk in segs.Chunks)
                    {
                        token.ThrowIfCancellationRequested();
                        Require(chunk.DecodedExtent.Container==identity && chunk.DecodedExtent.Length==chunk.DecodedLength &&
                            chunk.DecodedExtent.Offset>=0 && chunk.DecodedExtent.Offset<=expected-chunk.DecodedLength &&
                            chunk.PhysicalExtent.RelativeSource==row.VolumeName &&
                            chunk.PhysicalExtent.Offset>=payload.Verified.Offset &&
                            chunk.PhysicalExtent.Offset-payload.Verified.Offset<=bytes.Length-chunk.PhysicalExtent.Length &&
                            Hash(bytes.AsSpan(checked((int)(chunk.PhysicalExtent.Offset-payload.Verified.Offset)),checked((int)chunk.PhysicalExtent.Length)))==chunk.PhysicalExtent.PayloadSha256,
                            "ETF segment physical/decoded extent mismatch.");
                        if((chunk.EncodedOffsetTag&1)==0)
                        {
                            literal++; literalDecoded+=chunk.DecodedLength;
                            Require(chunk.PhysicalExtent.Length==chunk.DecodedLength &&
                                bytes.AsSpan(checked((int)(chunk.PhysicalExtent.Offset-payload.Verified.Offset)),chunk.DecodedLength).SequenceEqual(chunk.DecodedBytes),
                                "Literal chunk did not equal pinned physical bytes.");
                        }
                        else {compressed++; compressedDecoded+=chunk.DecodedLength;}
                    }
                    Require(literalDecoded+compressedDecoded==expected,"ETF decoded segment coverage incomplete.");
                    Console.WriteLine($"ETF row {row.Ordinal}/{row.Type}/{row.Id}, stored={bytes.Length} B, decoded={expected} B, chunks={segs.Chunks.Count}, literal={literal}/{literalDecoded} B, compressed={compressed}/{compressedDecoded} B, gaps={segs.Gaps.Count}/{segs.Gaps.Sum(g=>g.Bytes.Length)} B, suffix={segs.RawSuffix.Length} B; stored SHA={payload.Verified.PayloadSha256}, decoded SHA={Hash(segs.DecodedPrefix)}");
                    foreach(var mip in local.Mips.Where(m=>m.Identity==identity))
                    {
                        Require(mip.MipExtent is { } && mip.MipExtent.Container==identity &&
                            mip.MipExtent.Offset>=0 && mip.MipExtent.Length>0 && mip.MipExtent.Offset<=expected-mip.MipExtent.Length &&
                            mip.OriginalSha256==payload.Verified.PayloadSha256 && mip.PayloadExtent==pattern.PayloadExtent,
                            "Mip evidence does not bind to pinned ETF extent.");
                        var range=mip.MipExtent!;
                        Require(Hash(segs.DecodedPrefix.AsSpan(checked((int)range.Offset),checked((int)range.Length)))==mip.DecodedSha256,
                            "Independent ETF decoded mip digest differs.");
                        long literalBytes=0, compressedBytes=0;
                        foreach(var chunk in segs.Chunks)
                        {
                            long overlap=Math.Max(0,Math.Min(range.Offset+range.Length,chunk.DecodedExtent.Offset+chunk.DecodedExtent.Length)-
                                Math.Max(range.Offset,chunk.DecodedExtent.Offset));
                            if((chunk.EncodedOffsetTag&1)==0)literalBytes+=overlap; else compressedBytes+=overlap;
                        }
                        Require(literalBytes+compressedBytes==range.Length,"Mip segment coverage incomplete.");
                        Console.WriteLine($"ETF mip {mip.MipIndex} {mip.Width}x{mip.Height}, range={range.Offset}+{range.Length} B; literal={literalBytes}, compressed={compressedBytes}, SHA={mip.DecodedSha256}");
                    }
                    using var fence=await new SourceExtentVerifier().AcquireAsync(snapshot,[payload.Verified],token,
                        maximumBytes:TextureBufferPatternInspector.MaximumStoredBytes);
                    fence.EnsureUnchanged();
                }
                Require(!eligibility.CanConstructCandidate && report.OtherKnownPrimitiveSlots>0 &&
                    before.SequenceEqual(Inventory()),"No detached candidate should be produced for a known shared texture.");
                Console.WriteLine("PASS pinned ETF envelopes, segment extents, independent mip hashes; no candidate generated.");
            }
        }
        if (!localOnly && c.Catalog == 229453)
        {
            var repeated = await Read(selection, token);
            Require(json.SequenceEqual(repeated.ToUtf8()), "Unstable repeat inspection.");
            await Reject<InvalidDataException>(() => Read(selection with { ProjectRevision = 0 }, token));
            await Reject<InvalidDataException>(() => Read(selection with { Original = selection.Original with
                { EvidenceSha256 = new string('1', 64) } }, token));
        }
        Console.WriteLine($"PASS catalog {c.Catalog}, source {c.Source}, {plan.Payloads.Length} payloads, {plan.Mips.Length} mips, {json.Length} B, {Hash(json)}; FILETEXT {fileTextLength} B {plan.FileTextRoundTripSha256}");
    }
    Require(shared.Count == (localOnly ? 1 : 3) && before.SequenceEqual(Inventory()), "Shared uses collapsed or history changed.");
    Console.WriteLine(etfOnly ? "PASS one pinned shared ETF material inspection; unchanged project inventory." : localOnly ? "PASS one pinned local material usage inspection; unchanged project inventory." : "PASS six pinned uses, three independent shared-source receipts, unchanged project inventory.");
}
finally
{
    Console.WriteLine($"Charged {charged}, budget peak {budget.PeakBytes}, final {budget.UsedBytes}.");
    temp.Delete(recursive: true);
    Require(budget.UsedBytes == 0, "Source reservation leaked.");
}
