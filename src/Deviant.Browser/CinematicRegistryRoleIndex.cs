using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Containers;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;
public sealed record CinematicCharacterCatalogMetadata(uint CatalogId,ResourceIdentity? Catalog,ResourceIdentity? Container,
    DecodedExtent? CatalogPairExtent,DecodedExtent? DirectoryExtent,string? DirectorySha256,
    IReadOnlyList<uint> SkeletonIds,IReadOnlyList<uint> NodeArrayIds,int NodeCount,int MeshCount,int SceneEnvironmentCount,string Diagnostic)
{
    public bool DirectoryQualified=>DirectoryExtent is not null;
    public bool HasUniqueRigDirectoryCandidate=>DirectoryQualified&&SkeletonIds.Count==1&&NodeArrayIds.Count==1&&SkeletonIds[0]==NodeArrayIds[0]&&SceneEnvironmentCount==0;
}
public sealed record CinematicRegistryRoleEvidence(MovieScriptRoleIdentity Role,string ScriptHash,string TrailerHash,int Actions,GameObjectRegistryStatus Status,
    string? DeclarationLabel,ulong? ObjectGuid,ResourceIdentity? Group,ResourceIdentity? Collection,DecodedExtent? GuidExtent,
    GameObjectRegistryCatalog? StoredCharacterCatalog,string? ChildPath,bool UsedNegativeMarkerCoverage,CinematicCharacterCatalogMetadata? Model)
{
    public CinematicAuthoredPathResult AuthoredPath {get;init;}=new(CinematicAuthoredPathStatus.Absent);
    internal MovieLocalCharacter? LocalCharacter {get;init;}
    internal CinematicCharacterCatalogMetadata? LocalModel {get;init;}
    public bool HasStoredCharacterCatalog=>(Status==GameObjectRegistryStatus.Unique||LocalCharacter!=null)&&StoredCharacterCatalog is not null;
    public bool CharacterModelIdentityVerified=>false; // authored catalog, not actual runtime performer or deformation.
}

/// <summary>Opt-in exact script-role to registry declaration and authored GC_CHARACTER catalog metadata.
/// No guessed character name, no geometry, no implicit runtime performer binding.</summary>
public sealed class CinematicRegistryRoleIndex:IDisposable
{
    public const int MaximumCatalogs=4096,MaximumRoles=100_000;
    public const long MaximumModelMetadataBytes=128L*1024*1024;
    private readonly ArchiveSnapshot source;private readonly AssetMemoryBudget.Reservation retained;private readonly CinematicAuthoredPathLedger authored;
    private readonly Dictionary<MovieScriptRoleIdentity,CinematicRegistryRoleEvidence> byRole;
    private readonly HashSet<uint> packages;private readonly FileStamp dependencyStamp;private bool disposed;
    public SourceRevision Revision{get;}public IReadOnlyCollection<CinematicRegistryRoleEvidence> Roles=>byRole.Values;
    public long RegistryBytes{get;}public long ModelMetadataBytes{get;}
    public int AuthoredPathsRetained=>authored.Count;public long AuthoredPathBytes=>authored.RetainedBytes;public bool AuthoredPathsPartial=>authored.Partial;
    private CinematicRegistryRoleIndex(ArchiveSnapshot source,FileStamp dep,HashSet<uint> packages,Dictionary<MovieScriptRoleIdentity,CinematicRegistryRoleEvidence> roles,long registryBytes,long modelBytes,AssetMemoryBudget.Reservation retained,CinematicAuthoredPathLedger authored)
    {this.source=source;dependencyStamp=dep;this.packages=packages;byRole=roles;RegistryBytes=registryBytes;ModelMetadataBytes=modelBytes;this.retained=retained;this.authored=authored;Revision=new(source.IndexContentId,source.PhysicalSourceStamp);}
    public CinematicRegistryRoleEvidence? ForAction(CinematicActionReference row)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(row.Script.IndexContentId!=Revision.IndexContentId||row.PrimaryRoleStatus!=MovieAliasResolutionStatus.Unique||row.PrimaryRole?.Key!=row.Keys.Primary||
            !row.ClipFrame.Qualified||row.Clip is null||row.TrailerSha256 is null)return null;
        return byRole.TryGetValue(new(row.Script,row.Keys.Primary),out var value)&&value.ScriptHash==row.ScriptSha256&&value.TrailerHash==row.TrailerSha256?value:null;
    }
    // Opt-in mixed views only. ForAction and the registry role census stay registry-only.
    internal CinematicRegistryRoleEvidence? ForMixedAction(CinematicActionReference row)
    {
        var role=ForAction(row);
        if(row.LocalCharacter is not {} local)return role;
        if(role is not {Group:null,Collection:null,StoredCharacterCatalog:null,Model:null,LocalModel:{} model}||
            local.AliasKey!=row.Keys.Primary||local.AddressAlias!=row.Keys.Secondary||local.GuidExtent.Container!=row.Script||
            local.Catalog.CatalogId!=model.CatalogId)return null;
        return role with{DeclarationLabel=local.Label,ObjectGuid=local.ObjectGuid,GuidExtent=local.GuidExtent,
            LocalCharacter=local,StoredCharacterCatalog=local.Catalog,Model=model};
    }

    // Retain only exact declaration locators for mixed items, never the whole registry.
    internal sealed record AddressPin(ulong Guid,DecodedExtent Declaration,ResourceIdentity? Collection,SourceExtent Source);
    private readonly Dictionary<ulong,AddressPin> mixedAddresses=new();
    private AssetMemoryBudget.Reservation? addressMemory;
    private readonly Dictionary<ulong,CinematicAuthoredDeclaration> sceneAddresses=new();
    private AssetMemoryBudget.Reservation? sceneAddressMemory;
    internal CinematicAuthoredDeclaration? SceneAddress(ulong guid)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        return sceneAddresses.GetValueOrDefault(guid);
    }

    // Only the full, current registry graph can establish a unique external scene address.
    // Retain compact locators after item admission. Never search archive groups on a frame.
    private void RetainSceneAddresses(MovieCinematicBulkIndex cinematic,SceneGameObjectRegistryIndex registry,
        AssetMemoryBudget budget,CancellationToken token)
    {
        const int maximum=512;
        foreach(var row in cinematic.Rows)
        {
            token.ThrowIfCancellationRequested();
            if(sceneAddresses.Count>=maximum)return;
            if(row.RelativeRole is not {NestedKey:{Status:MovieAliasNestedKeyStatus.Unique,Key:>0}} alias||
                alias.Key!=row.Keys.Secondary||sceneAddresses.ContainsKey(alias.NestedKey.Key.Value)||
                !EnvironmentRolePreview.CanInspect(row,this))continue;
            var result=registry.ResolveStoredAlias(alias,Revision);
            if(result is not {Status:GameObjectRegistryStatus.Unique,Group:{Complete:true} group,Collection:{} collection,
                    Membership:{} membership,Declaration:{Catalog:null,CharacterCatalog:null,ChildPath:null,
                    AuthoredPathStatus:GameObjectAuthoredPathStatus.Absent} target}||
                target.Guid!=alias.NestedKey.Key||target.GroupIdentity!=group.Identity||target.GuidExtent.Container!=group.Identity||
                group.Revision!=Revision||collection.Revision!=Revision||membership.Extent.Container!=collection.Identity||
                membership.Type!=19000||membership.Id!=group.NativeId)continue;
            if(sceneAddressMemory==null)
            {
                try{sceneAddressMemory=budget.Reserve(4096L+maximum*1024L,"optional scene address locators");}
                catch(ArchiveException error)when(error.Code=="AssetMemoryLimit"){return;}
            }
            sceneAddresses.Add(target.Guid,new(target.Guid,group.Identity,group.NativeId,group.Source,target.GuidExtent,
                collection.Identity,collection.NativeId,collection.Source,membership.Extent,result.UsedNegativeMarkerCoverage));
        }
    }
    internal AddressPin? FindMixedAddress(ulong guid)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        return mixedAddresses.GetValueOrDefault(guid);
    }

    private void RetainMixedAddresses(MovieCinematicBulkIndex cinematic,SceneGameObjectRegistryIndex registry,
        AssetMemoryBudget budget,CancellationToken token)
    {
        const int cap=4096;
        foreach(var row in cinematic.Rows)
        {
            token.ThrowIfCancellationRequested();
            if(mixedAddresses.Count>=cap)return;
            if(row.StoredItems.Count==0||row.RelativeRole is not {NestedKey:{Status:MovieAliasNestedKeyStatus.Unique,Key:>0}} alias||
                alias.Key!=row.Keys.Secondary||mixedAddresses.ContainsKey(alias.NestedKey.Key.Value))continue;
            if(registry.ResolveStoredAlias(alias,Revision) is not {Status:GameObjectRegistryStatus.Unique,
                Group:{Complete:true} group,Collection:{} collection,Membership:not null,Declaration:{} target}||
                target.Catalog!=null||target.CharacterCatalog!=null||target.ChildPath!=null||
                target.AuthoredPathStatus!=GameObjectAuthoredPathStatus.Absent||target.Guid!=alias.NestedKey.Key||
                target.GroupIdentity!=group.Identity||target.GuidExtent.Container!=group.Identity)continue;
            if(addressMemory==null)
            {
                int maximum=Math.Min(cap,cinematic.Rows.Count(r=>r.StoredItems.Count!=0));
                try{addressMemory=budget.Reserve(4096L+maximum*512L,"optional mixed address locators");}
                catch(ArchiveException error)when(error.Code=="AssetMemoryLimit"){return;}
            }
            mixedAddresses.Add(target.Guid,new(target.Guid,target.GuidExtent,collection.Identity,group.Source));
        }
    }

    public static async Task<CinematicRegistryRoleIndex> ReadAsync(ArchiveSnapshot source,MovieCinematicBulkIndex cinematic,AssetMemoryBudget budget,CancellationToken token=default,IProgress<SceneGameObjectRegistryProgress>? progress=null)
    {
        token.ThrowIfCancellationRequested();cinematic.EnsureCurrent(source);
        var groups=cinematic.Rows.Where(r=>r.PrimaryRoleStatus==MovieAliasResolutionStatus.Unique&&r.PrimaryRole?.Key==r.Keys.Primary&&r.ClipFrame.Qualified&&r.Clip is not null&&r.TrailerSha256 is not null)
            .GroupBy(r=>new MovieScriptRoleIdentity(r.Script,r.Keys.Primary)).ToArray();
        if(groups.Length>MaximumRoles)throw new InvalidDataException("Cinematic registry role bound exceeded.");
        using var scratch=budget.Reserve(checked(8L*1024*1024+cinematic.Rows.Count*32L),"cinematic registry role join scratch");
        using var registry=await SceneGameObjectRegistryIndex.ReadAsync(source,budget,token,progress).ConfigureAwait(false);
        var provider=new FileRevisionProvider();var dep=provider.Capture(Path.ChangeExtension(source.IndexPath,".dep"));
        using var pinned=ArchiveSourceSession.Acquire(source,(size,category)=>budget.Reserve(size,category));
        var lookup=source.Records.Where(r=>r.Type is 3 or 29).GroupBy(r=>(r.Type,r.Id)).ToDictionary(g=>g.Key,g=>g.Take(2).ToArray());
        var resolver=new ArchiveResourceResolver(source);var packages=new HashSet<uint>();
        // Registry uniqueness depends on group/collection corpus, including negative marker coverage.
        foreach(var r in source.Records.Where(r=>r.Type is 19000 or 19001))packages.Add(r.Package);
        foreach(var r in cinematic.Rows){packages.Add(source.Records[(int)r.Script.Ordinal].Package);if(r.Clip is {} clip)packages.Add(source.Records[(int)clip.Ordinal].Package);}
        var models=new Dictionary<uint,CinematicCharacterCatalogMetadata>();var results=new Dictionary<MovieScriptRoleIdentity,CinematicRegistryRoleEvidence>();long physical=0;
        var retained=budget.Reserve(checked(4096L+groups.Length*1024L+MaximumCatalogs*4096L),"cinematic registry role metadata");
        var authored=new CinematicAuthoredPathLedger(budget);
        try
        {
            int visited=0;
            foreach(var group in groups)
            {
                token.ThrowIfCancellationRequested();if(visited++%64==0)progress?.Report(new("Joining exact cinematic roles",visited,groups.Length));
                var first=group.First();if(group.Any(r=>r.PrimaryRole!=first.PrimaryRole||r.ScriptSha256!=first.ScriptSha256||r.TrailerSha256!=first.TrailerSha256))continue;
                var resolution=registry.ResolveStoredAlias(first.PrimaryRole!,cinematic.Revision);var decl=resolution.Declaration;
                CinematicCharacterCatalogMetadata? model=null;
                if(resolution.Status==GameObjectRegistryStatus.Unique&&decl?.CharacterCatalog is {} cc)
                {
                    if(!models.TryGetValue(cc.CatalogId,out model))
                    {
                        if(models.Count>=MaximumCatalogs)throw new InvalidDataException("Cinematic character catalog bound exceeded.");
                        model=await ReadModelAsync(cc.CatalogId).ConfigureAwait(false);models.Add(cc.CatalogId,model);
                    }
                }
                results.Add(group.Key,new(group.Key,first.ScriptSha256,first.TrailerSha256!,group.Count(),resolution.Status,decl?.StoredLabel,decl?.Guid,
                    resolution.Group?.Identity,resolution.Collection?.Identity,decl?.GuidExtent,decl?.CharacterCatalog,decl?.ChildPath?.StoredPath,resolution.UsedNegativeMarkerCoverage,model));
            }
            // Reuse the same type 3 -> type 29 -> exact directory proof. This optional
            // pass cannot replace a registered role, displace required catalogs or expand the cap.
            foreach(var group in groups)
            {
                token.ThrowIfCancellationRequested();
                var actor=group.Select(a=>a.LocalCharacter).FirstOrDefault(a=>a!=null);
                if(actor==null||!results.TryGetValue(group.Key,out var existing)||existing.Group!=null||
                    group.Any(a=>a.LocalCharacter is {} other&&(other.Catalog!=actor.Catalog||other.ObjectGuid!=actor.ObjectGuid)))continue;
                uint catalogId=actor.Catalog.CatalogId;
                if(!models.TryGetValue(catalogId,out var model))
                {
                    if(models.Count>=MaximumCatalogs)continue;
                    try{model=await ReadModelAsync(catalogId).ConfigureAwait(false);}
                    catch(ArchiveException error)when(error.Code=="AssetMemoryLimit"){break;}
                    catch(InvalidDataException error)when(error.Message.Contains("census",StringComparison.OrdinalIgnoreCase)){break;}
                    models.Add(catalogId,model);
                }
                results[group.Key]=existing with{LocalModel=model};
            }
            // Required model metadata is fully admitted first. Optional typed path retention
            // cannot consume the budget needed by a later required model read. This is only
            // a second walk of the already retained groups and registry graph, never an I/O pass.
            token.ThrowIfCancellationRequested();registry.EnsureCurrent(source);
            visited=0;
            foreach(var group in groups)
            {
                token.ThrowIfCancellationRequested();
                if(visited++%64==0)progress?.Report(new("Retaining typed authored scene paths",visited,groups.Length));
                if(!results.TryGetValue(group.Key,out var existing))continue;
                var first=group.First();
                var resolution=registry.ResolveStoredAlias(first.PrimaryRole!,cinematic.Revision);
                var authoredPath=authored.Retain(registry.ResolveCinematicAuthoredPath(first.PrimaryRole!,resolution,cinematic.Revision));
                if(authoredPath.Evidence?.Root?.Scene is {} exactScene)
                {
                    packages.Add(source.RequireRecord(exactScene.Catalog.Ordinal).Package);
                    packages.Add(source.RequireRecord(exactScene.Scene.Ordinal).Package);
                }
                results[group.Key]=existing with{AuthoredPath=authoredPath};
            }
            token.ThrowIfCancellationRequested();registry.EnsureCurrent(source);cinematic.EnsureCurrent(source);
            var index=new CinematicRegistryRoleIndex(source,dep,packages,results,registry.SourceBytesRead,physical,retained,authored);
            try
            {
                index.RetainMixedAddresses(cinematic,registry,budget,token);
                index.RetainSceneAddresses(cinematic,registry,budget,token);
                index.EnsureCurrent(source);return index;
            }
            catch{index.sceneAddressMemory?.Dispose();index.addressMemory?.Dispose();throw;}
        }
        catch{authored.Dispose();retained.Dispose();throw;}
        async Task<CinematicCharacterCatalogMetadata> ReadModelAsync(uint id)
        {
            ResourceIdentity? catalog=null,container=null;DecodedExtent? pair=null;
            CinematicCharacterCatalogMetadata Unknown(string reason)=>new(id,catalog,container,pair,null,null,[],[],0,0,0,reason);
            try
            {
                if(!lookup.TryGetValue((3u,id),out var catalogs)||catalogs.Length!=1||catalogs[0].Validity!=ResourceValidity.Valid)return Unknown("Typed character catalog absent or ambiguous.");
                var row=catalogs[0];catalog=new(source.IndexContentId,row.Ordinal);packages.Add(row.Package);
                if(row.StoredSize is <36 or >40_000)return Unknown("Catalog extent outside bounded COM_CONT profile.");
                var bytes=await Read(catalog,0,(int)row.StoredSize,token).ConfigureAwait(false);
                if(!bytes.AsSpan(0,8).SequenceEqual("COM_CONT"u8)||Word(bytes,8)!=6)return Unknown("Catalog COM_CONT v6 unavailable.");
                uint n=Word(bytes,16),extent=Word(bytes,12);
                if(n>4096||extent!=4+9L*n||20L+9L*n+16!=bytes.Length)return Unknown("Catalog table extent unsupported.");
                int load=checked(20+(int)n*9);if(!bytes.AsSpan(load,8).SequenceEqual("LOADCONT"u8)||Word(bytes,load+8)!=2||Word(bytes,load+12)!=0)return Unknown("Catalog LOADCONT v2 unavailable.");
                var matches=Enumerable.Range(0,(int)n).Where(i=>Word(bytes,20+i*9)==29).ToArray();if(matches.Length!=1)return Unknown("Typed catalog model container absent or ambiguous.");
                int at=20+matches[0]*9;uint containerId=Word(bytes,at+4);pair=new(catalog,at,9);
                if(!lookup.TryGetValue((29u,containerId),out var models)||models.Length!=1||models[0].Validity!=ResourceValidity.Valid)return Unknown("Typed model container index identity absent or ambiguous.");
                var m=models[0];container=new(source.IndexContentId,m.Ordinal);packages.Add(m.Package);
                var logical=await SceneNativeSchemaIndex.LogicalSource.OpenAsync(m.StoredSize,(o,l,t)=>Read(container,o,l,t),token).ConfigureAwait(false);
                var header=await logical.ReadAsync(0,24,token).ConfigureAwait(false);if(!header.AsSpan(0,8).SequenceEqual("DC_INFO "u8)||Word(header,8)!=3)return Unknown("Model DC_INFO v3 unavailable.");
                uint count=Word(header,20),body=Word(header,12);if(count>NativeObjectDirectoryReader.MaximumObjects||body!=8L+8L*count||body>2*1024*1024-16)return Unknown("Model directory bound or extent unsupported.");
                var directory=await logical.ReadAsync(0,checked((int)(16+body)),token).ConfigureAwait(false);
                var inspected=new DcInfoDirectoryReader().Inspect(directory,container,registry.Revision,[],token:token).Value;if(inspected is null)return Unknown("Model directory qualification failed.");
                var skeletons=inspected.Entries.Where(e=>e.Word0==2013).Select(e=>e.Word1).ToArray();var nodeArrays=inspected.Entries.Where(e=>e.Word0==2138).Select(e=>e.Word1).ToArray();
                if(skeletons.Length>256||nodeArrays.Length>256)return Unknown("Rig metadata count exceeds bound.");
                // These are exact directory-native IDs, not skeleton record decoding or actual clip compatibility.
                return new(id,catalog,container,pair,inspected.Extent,Convert.ToHexString(SHA256.HashData(directory)).ToLowerInvariant(),
                    Array.AsReadOnly(skeletons),Array.AsReadOnly(nodeArrays),inspected.Entries.Count(e=>e.Word0==2002),inspected.Entries.Count(e=>e.Word0==2009),inspected.Entries.Count(e=>e.Word0==2202),
                    "Authored character catalog and exact model directory; native rig record IDs only, runtime performer and clip/rig compatibility not verified.");
            }
            catch(ArchiveException e)when(e.Code!="SourceChanged"&&e.Code!="AssetMemoryLimit"){return Unknown(e.Message);}
            catch(InvalidDataException e)when(!e.Message.Contains("census",StringComparison.OrdinalIgnoreCase)){return Unknown(e.Message);}
        }
        async Task<byte[]> Read(ResourceIdentity id,long at,int length,CancellationToken ct)
        {
            if(length<0||physical>MaximumModelMetadataBytes-length)throw new InvalidDataException("Character model metadata census I/O cap reached.");
            physical+=length;using var lease=budget.Reserve(length+65536,"character catalog/rig directory prefix");
            return await resolver.ReadAsync(id,at,length,ct).ConfigureAwait(false);
        }
    }
    public void EnsureCurrent(ArchiveSnapshot expected)
    {
        ObjectDisposedException.ThrowIf(disposed,this);var p=new FileRevisionProvider();
        if(expected.IndexContentId!=Revision.IndexContentId||expected.PhysicalSourceStamp!=Revision.PhysicalSourceStamp||
            p.Capture(source.IndexPath)!=source.IndexStamp||p.Capture(Path.ChangeExtension(source.IndexPath,".dep"))!=dependencyStamp||
            source.Volumes.Where(v=>packages.Contains(v.Package)).Any(v=>p.Capture(v.FilePath)!=v.Stamp))throw new ArchiveException("SourceChanged","Cinematic registry role source changed.");
    }
    public void Dispose(){if(disposed)return;disposed=true;sceneAddressMemory?.Dispose();sceneAddresses.Clear();addressMemory?.Dispose();mixedAddresses.Clear();authored.Dispose();retained.Dispose();byRole.Clear();}
    private static uint Word(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}
