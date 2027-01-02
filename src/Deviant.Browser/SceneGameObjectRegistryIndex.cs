using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

public sealed record GameObjectSceneRoot(uint CatalogId,ResourceIdentity Catalog,ResourceIdentity Scene,
    SourceExtent CatalogTableExtent,SourceExtent DependencyPairExtent,string DependencySha256);
public sealed record SceneScriptGameObjectLink(ResourceIdentity Script,SourceRevision Revision,string ScriptSha256,
    int TrailerStart,string TrailerSha256,MovieAliasEntry Alias,GameObjectRegistryStatus RegistryStatus,
    GameObjectRegistryObject? Declaration,GameObjectRegistryGroup? Group,GameObjectRegistryCollection? Collection,
    GameObjectRegistryObject? RootDeclaration,GameObjectSceneRoot? Root)
{
    // A script object's QdTransform path is not a qualified native NODE/ENTITY identity.
    public ResourceIdentity? NodeIdentity=>null;
    public bool UsedNegativeMarkerCoverage{get;init;}
    // Existing independently resolved declarations/memberships; no additional source read.
    public GameObjectRegistryResolution? TargetRegistryResolution {get;init;}
    public GameObjectRegistryResolution? MeshRegistryResolution {get;init;}
    public bool IsChildPath=>Declaration is {} child&&(child.ChildPath is not null||child.AuthoredPath is not null)&&RootDeclaration?.Guid!=child.Guid;
}
public sealed record GameObjectRegistryUnqualifiedGroup(ResourceIdentity Identity,SourceExtent Source,int PotentialGuidMarkers,string Diagnostic);
public sealed record SceneGameObjectRegistryProgress(string Stage,int Completed,int Total);
public sealed record SceneScriptLinkCensus(int ScriptCount,int VisitedScripts,int QualifiedScripts,
    IReadOnlyList<SceneScriptGameObjectLink> Links);

/// <summary>
/// Opt-in cross-source stored evidence: full explicit alias ObjectId/Context, typed GameObject
/// registry declaration and collection, typed GC_MESH catalog, exact source COM_CONT/DEP scene owner.
/// Scene owners remain candidates until matched against an independently decoded section.
/// Never claims runtime activation or script-to-native-node registration.
/// </summary>
public sealed class SceneGameObjectRegistryIndex:IDisposable
{
    public const int MaximumGroups=2048,MaximumCollections=1024,MaximumObjects=200_000,MaximumScripts=8192,MaximumLinks=200_000;
    public const long MaximumRegistryInput=128L*1024*1024,MaximumScriptInput=512L*1024*1024,
        MaximumRetainedBytes=128L*1024*1024;
    private const int MaximumDependencyBytes=64*1024*1024;
    private readonly ArchiveSnapshot snapshot;
    private readonly AssetMemoryBudget budget;
    private readonly HashSet<uint> packages=[];
    private readonly List<IDisposable> held=[];
    private readonly List<string> diagnostics=[];
    private readonly List<GameObjectRegistryUnqualifiedGroup> unqualifiedGroups=[];
    private readonly Dictionary<uint,GameObjectSceneRoot> sceneRoots=[];
    private GameObjectRegistryGraph? graph;
    private FileStamp? dependencyStamp;
    private string? dependencySha;
    private SceneScriptLinkCensus? census;
    private Dictionary<ResourceIdentity,SceneScriptGameObjectLink[]>? linksByScene;
    private bool disposed;
    private SceneGameObjectRegistryIndex(ArchiveSnapshot snapshot,AssetMemoryBudget budget)
    {this.snapshot=snapshot;this.budget=budget;Revision=new(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);}
    public SourceRevision Revision{get;}
    public int GroupCount{get;private set;}
    public int QualifiedGroups{get;private set;}
    public int CollectionCount{get;private set;}
    public int ObjectCount{get;private set;}
    public int SceneRootCount=>sceneRoots.Count;
    public long SourceBytesRead{get;private set;}
    public long RetainedBytes{get;private set;}
    public IReadOnlyList<string> Diagnostics=>diagnostics.AsReadOnly();
    public IReadOnlyList<GameObjectRegistryUnqualifiedGroup> UnqualifiedGroups=>unqualifiedGroups.AsReadOnly();

    public static Task<SceneGameObjectRegistryIndex> ReadAsync(ArchiveSnapshot snapshot,AssetMemoryBudget budget,
        CancellationToken token=default,IProgress<SceneGameObjectRegistryProgress>? progress=null) =>
        OpenAsync(snapshot,budget,token,progress,true);

    /// <summary>Explicit group and collection indexing only. No dependency, scene-root or script scan.</summary>
    public static Task<SceneGameObjectRegistryIndex> ReadDeclarationsOnlyAsync(ArchiveSnapshot snapshot,AssetMemoryBudget budget,
        CancellationToken token=default,IProgress<SceneGameObjectRegistryProgress>? progress=null) =>
        OpenAsync(snapshot,budget,token,progress,false);

    private static async Task<SceneGameObjectRegistryIndex> OpenAsync(ArchiveSnapshot snapshot,AssetMemoryBudget budget,
        CancellationToken token,IProgress<SceneGameObjectRegistryProgress>? progress,bool includeSceneRoots)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(budget);token.ThrowIfCancellationRequested();
        var index=new SceneGameObjectRegistryIndex(snapshot,budget);
        try{await index.BuildAsync(token,progress,includeSceneRoots).ConfigureAwait(false);return index;}
        catch{index.Dispose();throw;}
    }

    private async Task BuildAsync(CancellationToken token,IProgress<SceneGameObjectRegistryProgress>? progress,bool includeSceneRoots)
    {
        var groupRows=snapshot.Records.Where(r=>r.Type==GameObjectRegistryReader.GroupType).ToArray();
        var collectionRows=snapshot.Records.Where(r=>r.Type==GameObjectRegistryReader.CollectionType).ToArray();
        GroupCount=groupRows.Length;
        if(groupRows.Length>MaximumGroups||collectionRows.Length>MaximumCollections||
            groupRows.Sum(r=>r.StoredSize)+collectionRows.Sum(r=>r.StoredSize)>MaximumRegistryInput)
            throw new InvalidDataException("GameObject registry archive scope exceeds bounded input.");
        var groups=new List<GameObjectRegistryGroup>();var collections=new List<GameObjectRegistryCollection>();
        bool groupsComplete=true,collectionsComplete=true,negativeCoverageComplete=true;
        var unqualifiedGuidCandidates=new HashSet<ulong>();
        var duplicateGroups=groupRows.GroupBy(r=>r.Id).Where(g=>g.Count()!=1).Select(g=>g.Key).ToHashSet();
        var duplicateCollections=collectionRows.GroupBy(r=>r.Id).Where(g=>g.Count()!=1).Select(g=>g.Key).ToHashSet();
        var resolver=new ArchiveResourceResolver(snapshot);
        using var session=ArchiveSourceSession.Acquire(snapshot,(size,category)=>budget.Reserve(size,category));
        int visited=0,total=groupRows.Length+collectionRows.Length;
        foreach(var row in groupRows.Concat(collectionRows).OrderBy(r=>r.Package).ThenBy(r=>r.Offset))
        {
            token.ThrowIfCancellationRequested();packages.Add(row.Package);
            if(visited++%32==0)progress?.Report(new("Indexing GameObjects",visited-1,total));
            if(row.Validity!=ResourceValidity.Valid||row.StoredSize<25||row.StoredSize>GameObjectRegistryReader.MaximumGroupBytes)
                        {
                if(row.Type==GameObjectRegistryReader.GroupType){groupsComplete=false;negativeCoverageComplete=false;}
                else collectionsComplete=false;
                Note($"Registry member {row.Ordinal} outside qualified source bounds.");continue;
            }
            using var scratch=budget.Reserve(row.StoredSize*2+(row.Type==GameObjectRegistryReader.GroupType
                ?GameObjectRegistryReader.MaximumGroupDecodeBytes:0),"game object registry decode");
            var identity=new ResourceIdentity(snapshot.IndexContentId,row.Ordinal);
            byte[]? raw=null;SourceExtent? physical=null;
            try
            {
                raw=await resolver.ReadAsync(identity,0,checked((int)row.StoredSize),token).ConfigureAwait(false);
                SourceBytesRead=checked(SourceBytesRead+raw.Length);
                physical=new SourceExtent(row.VolumeName,row.Offset,row.StoredSize,Hash(raw));
                if(row.Type==GameObjectRegistryReader.GroupType)
                {
                    var group=GameObjectRegistryReader.ReadGroup(raw,identity,Revision,row.Id,physical,token);
                    if(ObjectCount+group.Objects.Count>MaximumObjects)throw new InvalidDataException("GameObject declaration cap exceeded.");
                    Hold(checked(1024L+group.Objects.Sum(o=>768L+Text(o.StoredLabel)+Text(o.ChildPath?.StoredPath)+(o.AuthoredPath is {} path?512L+path.Entries.Count*512L:0L))));
                    groups.Add(group);QualifiedGroups++;ObjectCount+=group.Objects.Count;
                    if(!group.Complete)
                        MarkUnqualified(raw,identity,physical,group.Objects,$"{group.Diagnostics.Count} unqualified Objects member(s).");
                }
                else
                {
                    var collection=GameObjectRegistryReader.ReadCollection(raw,identity,Revision,row.Id,physical,token);
                    Hold(512L+collection.Members.Count*256L);collections.Add(collection);CollectionCount++;
                }
            }
            catch(InvalidDataException e)
            {
                if(row.Type==GameObjectRegistryReader.GroupType)
                    MarkUnqualified(raw,identity,physical,[],e.Message);
                else {collectionsComplete=false;Note($"Registry collection {row.Ordinal}: {e.Message}");}
            }
        }
        graph=new(Revision,groups,collections,groupsComplete,
            negativeCoverageComplete?unqualifiedGuidCandidates:null,collectionsComplete,duplicateGroups,duplicateCollections);
        if(includeSceneRoots)
        {
            var catalogIds=groups.SelectMany(g=>g.Objects).Select(o=>o.Catalog?.CatalogId).OfType<uint>().ToHashSet();
            progress?.Report(new("Linking scene roots",0,0));
            await BindSceneRootsAsync(catalogIds,resolver,token).ConfigureAwait(false);
        }
        EnsureCurrent(snapshot);token.ThrowIfCancellationRequested();

        void MarkUnqualified(byte[]? raw,ResourceIdentity identity,SourceExtent? source,
            IReadOnlyList<GameObjectRegistryObject> qualified,string reason)
        {
            groupsComplete=false;Note($"Registry member {identity.Ordinal}: {reason}");
            if(raw is null||source is null){negativeCoverageComplete=false;return;}
            try
            {
                var known=qualified.Select(o=>(o.Guid,o.GuidExtent.Offset)).ToHashSet();
                var markers=GameObjectRegistryReader.FindPotentialFullGuidMarkers(raw,identity,Revision,source,token);
                int newKeys=0,potential=0;
                foreach(var marker in markers)
                {
                    if(known.Contains((marker.Guid,marker.ValueOffset)))continue;
                    potential++;
                    if(unqualifiedGuidCandidates.Add(marker.Guid))newKeys++;
                }
                Hold(checked(512L+newKeys*48L));
                unqualifiedGroups.Add(new(identity,source,potential,reason));
            }
            catch(InvalidDataException error)
            {
                negativeCoverageComplete=false;Note($"Registry {identity.Ordinal} has no bounded negative Guid coverage: {error.Message}");
            }
        }
    }

    private async Task BindSceneRootsAsync(HashSet<uint> catalogIds,ArchiveResourceResolver resolver,CancellationToken token)
    {
        var provider=new FileRevisionProvider();var path=Path.ChangeExtension(snapshot.IndexPath,".dep");
        var stamp=provider.Capture(path);
        if(!stamp.Exists||stamp.Length<28||stamp.Length>MaximumDependencyBytes)
        {Note("Scene dependency sidecar unavailable or outside bound.");return;}
        using var depLease=budget.Reserve(stamp.Length+12*1024*1024,"registry scene dependency scope");
        var dep=new byte[checked((int)stamp.Length)];
        await using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true))
        {if(file.Length!=stamp.Length)throw new ArchiveException("SourceChanged","Registry dependency extent changed.");await file.ReadExactlyAsync(dep,token).ConfigureAwait(false);}
        SourceBytesRead=checked(SourceBytesRead+dep.Length);
        if(provider.Capture(path)!=stamp)throw new ArchiveException("SourceChanged","Registry dependency source changed.");
        if(!dep.AsSpan(0,20).SequenceEqual("QUANTICDREAMTABINDEX"u8)||BE(dep,20)!=18||BE(dep,24)!=(uint)snapshot.Records.Count)
            throw new InvalidDataException("Unqualified scene dependency header/count.");
        var sceneBodies=new HashSet<long>();
        var catalogBodies=new Dictionary<long,(uint BodyId,int Offset)>();
        int at=28;
        foreach(var row in snapshot.Records)
        {
            token.ThrowIfCancellationRequested();
            if(at>dep.Length-16||BE(dep,at)!=row.Type||BE(dep,at+4)!=row.Flags||BE(dep,at+8)!=row.Id)
                throw new InvalidDataException($"Dependency row {row.Ordinal} does not match index.");
            uint count=BE(dep,at+12);at+=16;
            if(count>(dep.Length-at)/20)throw new InvalidDataException("Truncated scene dependency records.");
            if(row.Type==29)
            {
                for(int j=0;j<count;j++)if(BE(dep,at+j*20)==SceneEnvironmentReader.NativeType){sceneBodies.Add(row.Ordinal);break;}
            }
            else if(row.Type==3&&catalogIds.Contains(row.Id))
            {
                int found=-1,matches=0;
                for(int j=0;j<count;j++)if(BE(dep,at+j*20)==29){found=at+j*20;matches++;}
                if(matches==1)catalogBodies.Add(row.Ordinal,(BE(dep,found+4),found));
            }
            at=checked(at+(int)count*20);
        }
        if(at!=dep.Length)throw new InvalidDataException("Scene dependency sidecar not fully consumed.");
        dependencyStamp=stamp;dependencySha=Hash(dep);
        var lookup=snapshot.Records.Where(r=>r.Type is 3 or 29).GroupBy(r=>(r.Type,r.Id))
            .ToDictionary(g=>g.Key,g=>g.Take(2).ToArray());
        foreach(var pair in catalogBodies)
        {
            token.ThrowIfCancellationRequested();var row=snapshot.Records[checked((int)pair.Key)];
            if(!lookup.TryGetValue((3,row.Id),out var catalogMatches)||catalogMatches.Length!=1||
                !lookup.TryGetValue((29,pair.Value.BodyId),out var bodyMatches)||bodyMatches.Length!=1||
                !sceneBodies.Contains(bodyMatches[0].Ordinal)||row.Validity!=ResourceValidity.Valid||
                bodyMatches[0].Validity!=ResourceValidity.Valid||row.StoredSize<20)continue;
            var body=bodyMatches[0];packages.Add(row.Package);packages.Add(body.Package);
            var identity=new ResourceIdentity(snapshot.IndexContentId,row.Ordinal);
            try
            {
                var header=await resolver.ReadAsync(identity,0,20,token).ConfigureAwait(false);
                SourceBytesRead+=header.Length;
                if(!header.AsSpan(0,8).SequenceEqual("COM_CONT"u8)||Word(header,8)!=6)continue;
                uint length=Word(header,12),count=Word(header,16);
                if(count>4096||length<4+count*9||length>row.StoredSize-16)continue;
                int tableSize=checked(20+(int)count*9);
                var table=await resolver.ReadAsync(identity,0,tableSize,token).ConfigureAwait(false);
                SourceBytesRead+=table.Length;
                if(!table.AsSpan(0,20).SequenceEqual(header))throw new ArchiveException("SourceChanged","Catalog reference table changed.");
                int exact=0;uint target=0;
                for(int j=0;j<count;j++)if(Word(table,20+9*j)==29){exact++;target=Word(table,24+9*j);}
                if(exact!=1||target!=body.Id)continue;
                Hold(1024);
                sceneRoots.Add(row.Id,new(row.Id,identity,new(snapshot.IndexContentId,body.Ordinal),
                    new(row.VolumeName,row.Offset,table.Length,Hash(table)),
                    new(Path.GetFileName(path),pair.Value.Offset,20,Hash(dep.AsSpan(pair.Value.Offset,20))),dependencySha!));
            }
            catch(InvalidDataException e){Note($"Catalog {row.Ordinal}: {e.Message}");}
        }
    }

    /// <summary>Reuse this registry for a bounded selection. No new registry search.</summary>
    public async Task<MovieConditionInspection> ReadConditionsAsync(ResourceIdentity script,string scriptSha256,
        IReadOnlyList<int> actionOffsets,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        EnsureCurrent(snapshot);
        var result=await MovieConditionInspection.ReadAsync(snapshot,Revision,script,scriptSha256,actionOffsets,
            budget,graph!,token).ConfigureAwait(false);
        try { token.ThrowIfCancellationRequested();EnsureCurrent(snapshot);return result; }
        catch { result.Dispose();throw; }
    }

    /// <summary>Resolve a qualified caller's stored alias target only within this exact revision, never by name.</summary>
    public GameObjectRegistryResolution ResolveStoredAlias(MovieAliasEntry alias,SourceRevision revision)
    {
        ObjectDisposedException.ThrowIf(disposed,this);ArgumentNullException.ThrowIfNull(alias);ArgumentNullException.ThrowIfNull(revision);
        if(revision!=Revision)return new(GameObjectRegistryStatus.Foreign,null,null,null,null);
        return alias.NestedKey is {Status:MovieAliasNestedKeyStatus.Unique,Key:{} key}
            ?graph!.Resolve(key,alias.NestedKey.Context,revision)
            :new(GameObjectRegistryStatus.ContextUnavailable,null,null,null,null);
    }
    internal CinematicAuthoredPathResult ResolveCinematicAuthoredPath(MovieAliasEntry alias,GameObjectRegistryResolution resolution,SourceRevision revision)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(revision!=Revision)return new(CinematicAuthoredPathStatus.RegistryUnqualified);
        return CinematicAuthoredPathEvidenceReader.Resolve(alias,resolution,revision,
            (guid,context,current)=>graph!.Resolve(guid,context,current),
            id=>sceneRoots.GetValueOrDefault(id));
    }
    public GameObjectDeclarationPage SearchDeclarations(string term,int limit=128,bool includeGroupName=false,CancellationToken token=default)
    {
        EnsureCurrent(snapshot);token.ThrowIfCancellationRequested();
        var result=graph!.Search(term,limit,includeGroupName,token);
        EnsureCurrent(snapshot);return result;
    }
    public GameObjectDeclarationPage SearchCatalogDeclarations(uint catalogId,int limit=128,bool includeCharacter=false,CancellationToken token=default)
    {
        EnsureCurrent(snapshot);token.ThrowIfCancellationRequested();
        var result=graph!.SearchCatalog(catalogId,limit,includeCharacter,token);
        EnsureCurrent(snapshot);return result;
    }
    public GameObjectSceneRoot? GetQualifiedSceneCatalog(uint id)
    {
        EnsureCurrent(snapshot);
        return sceneRoots.GetValueOrDefault(id);
    }    public bool IsQualifiedSceneCatalog(uint id)=>sceneRoots.ContainsKey(id);
    public async Task<IReadOnlyList<SceneScriptGameObjectLink>> ReadScriptAsync(long ordinal,CancellationToken token=default)
    {
        EnsureCurrent(snapshot);token.ThrowIfCancellationRequested();
        if(ordinal<0||ordinal>=snapshot.Records.Count||snapshot.Records[(int)ordinal].Type!=MovieTimelineReader.ScriptResourceType)
            throw new ArgumentException("Select an exact type4288 script ordinal.",nameof(ordinal));
        using var session=ArchiveSourceSession.Acquire(snapshot,(size,category)=>budget.Reserve(size,category));
        var (links,_)=await ReadScriptCoreAsync(snapshot.Records[(int)ordinal],new ArchiveResourceResolver(snapshot),token).ConfigureAwait(false);
        EnsureCurrent(snapshot);return links;
    }

    private async Task<(IReadOnlyList<SceneScriptGameObjectLink> Links,bool Qualified)> ReadScriptCoreAsync(
        ResourceRecord row,ArchiveResourceResolver resolver,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();packages.Add(row.Package);
        if(row.Validity!=ResourceValidity.Valid||row.StoredSize<20||row.StoredSize>MovieTimelineReader.MaximumBulkInputBytes)return([],false);
        using var scratch=budget.Reserve(row.StoredSize*2+96L*1024*1024,"registry script alias decode");
        var id=new ResourceIdentity(snapshot.IndexContentId,row.Ordinal);
        var raw=await resolver.ReadAsync(id,0,checked((int)row.StoredSize),token).ConfigureAwait(false);
        SourceBytesRead=checked(SourceBytesRead+raw.Length);
        try
        {
            _=MovieCinematicBulkIndex.ParseOuterReferences(raw,out int bodyStart);
            var trailer=MovieCinematicBulkIndex.FindTrailer(raw,bodyStart,token);if(trailer is not {} start)return([],false);
            var scriptHash=Hash(raw);var source=new SourceExtent(row.VolumeName,row.Offset,row.StoredSize,scriptHash);
            var evidence=MovieAliasEvidenceReader.ReadTrailer(raw.AsMemory(start),id,Revision,start,[source],token,
                MovieTimelineReader.MaximumBulkInputBytes,new(MaximumPayloadBytes:MovieTimelineReader.MaximumBulkInputBytes,
                    MaximumNodes:200_000,MaximumEdges:500_000,MaximumRetainedBytes:96L*1024*1024));
            if(!evidence.Qualified)return([],false);
            var trailerHash=Hash(raw.AsSpan(start));var links=new List<SceneScriptGameObjectLink>();
            foreach(var alias in evidence.Entries)
            {
                token.ThrowIfCancellationRequested();
                var resolution=alias.NestedKey is {Status:MovieAliasNestedKeyStatus.Unique,Key:{} key}&&
                    evidence.Resolve(alias.Key).Status==MovieAliasResolutionStatus.Unique
                    ?graph!.Resolve(key,alias.NestedKey.Context,Revision)
                    :new GameObjectRegistryResolution(GameObjectRegistryStatus.ContextUnavailable,null,null,null,null);
                GameObjectRegistryObject? rootDeclaration=null;GameObjectSceneRoot? root=null;
                GameObjectRegistryResolution? meshResolution=null;
                bool negativeCoverage=resolution.UsedNegativeMarkerCoverage;
                if(resolution is {Status:GameObjectRegistryStatus.Unique,Declaration:{} declaration})
                {
                    if(declaration.Catalog is {} catalog&&sceneRoots.TryGetValue(catalog.CatalogId,out root)){rootDeclaration=declaration;meshResolution=resolution;}
                    else if(declaration.AuthoredPath is {} authored&&declaration.AuthoredPathStatus==GameObjectAuthoredPathStatus.Qualified)
                    {
                        var mesh=graph!.Resolve(authored.MeshGuid,authored.Context,Revision);
                        if(mesh is {Status:GameObjectRegistryStatus.Unique,Declaration:{Catalog:{} parentCatalog} parent}&&
                            sceneRoots.TryGetValue(parentCatalog.CatalogId,out root)){rootDeclaration=parent;meshResolution=mesh;negativeCoverage|=mesh.UsedNegativeMarkerCoverage;}
                    }
                    else if(declaration.ChildPath is {} child)
                    {
                        var mesh=graph!.Resolve(child.MeshGuid,child.Context,Revision);
                        if(mesh is {Status:GameObjectRegistryStatus.Unique,Declaration:{Catalog:{} parentCatalog} parent}&&
                            sceneRoots.TryGetValue(parentCatalog.CatalogId,out root)){rootDeclaration=parent;meshResolution=mesh;negativeCoverage|=mesh.UsedNegativeMarkerCoverage;}
                    }
                }
                links.Add(new(id,Revision,scriptHash,start,trailerHash,alias,resolution.Status,resolution.Declaration,resolution.Group,
                    resolution.Collection,rootDeclaration,root){UsedNegativeMarkerCoverage=negativeCoverage,
                    TargetRegistryResolution=resolution,MeshRegistryResolution=meshResolution});
            }
            return(links.AsReadOnly(),true);
        }
        catch(InvalidDataException){return([],false);}
    }

    public bool MatchesDecodedScene(SceneScriptGameObjectLink link,SceneSectionDocument section)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        return link.RegistryStatus==GameObjectRegistryStatus.Unique&&link.Revision==Revision&&section.Revision==Revision&&link.Root is {} root&&root.Scene==section.SourceContainer&&
            sceneRoots.TryGetValue(root.CatalogId,out var expected)&&expected==root&&
            section.Identity==section.SourceContainer with{MemberPath=SceneSectionReader.MemberPath}&&
            section.Hierarchy.Container==section.SourceContainer&&section.Hierarchy.Revision==Revision&&
            section.Environment.Identity.IndexContentId==Revision.IndexContentId&&section.Environment.Identity.Ordinal==section.SourceContainer.Ordinal;
    }

    public IReadOnlyList<SceneScriptGameObjectLink> LinksForDecodedScene(SceneSectionDocument section)
    {
        EnsureCurrent(snapshot);
        if(linksByScene is null||!linksByScene.TryGetValue(section.SourceContainer,out var links))return [];
        return links.Where(link=>MatchesDecodedScene(link,section)).ToArray();
    }

    public async Task<SceneScriptLinkCensus> ReadAllLinkedScriptsAsync(CancellationToken token=default,IProgress<SceneGameObjectRegistryProgress>? progress=null)
    {
        EnsureCurrent(snapshot);token.ThrowIfCancellationRequested();if(census is not null)return census;
        var rows=snapshot.Records.Where(r=>r.Type==MovieTimelineReader.ScriptResourceType).ToArray();
        if(rows.Length>MaximumScripts||rows.Sum(r=>r.StoredSize)>MaximumScriptInput)
            throw new InvalidDataException("Registry script candidate scope exceeds input bounds.");
        int visited=0,qualified=0;var links=new List<SceneScriptGameObjectLink>();var watch=Stopwatch.StartNew();
        var localHeld=new List<IDisposable>();long localBytes=0;
        try
        {
            using var session=ArchiveSourceSession.Acquire(snapshot,(size,category)=>budget.Reserve(size,category));
            var resolver=new ArchiveResourceResolver(snapshot);
            foreach(var row in rows.OrderBy(r=>r.Package).ThenBy(r=>r.Offset))
            {
                token.ThrowIfCancellationRequested();
                if(watch.Elapsed>TimeSpan.FromMinutes(5))throw new InvalidDataException("Registry script census time limit reached.");
                if(visited%64==0)progress?.Report(new("Indexing linked scripts",visited,rows.Length));
                var (found,ok)=await ReadScriptCoreAsync(row,resolver,token).ConfigureAwait(false);visited++;if(ok)qualified++;
                foreach(var link in found.Where(l=>l.Root is not null))
                {
                    if(links.Count>=MaximumLinks)throw new InvalidDataException("Registry script scene link cap reached.");
                    long bytes=checked(1024L+Text(link.Alias.StoredName)+Text(link.Alias.NestedKey.Context.StoredText));
                    if(RetainedBytes+localBytes>MaximumRetainedBytes-bytes)throw new InvalidDataException("Registry retained link cap reached.");
                    localHeld.Add(budget.Reserve(bytes,"game object scene script links"));localBytes+=bytes;links.Add(link);
                }
            }
            token.ThrowIfCancellationRequested();EnsureCurrent(snapshot);
            linksByScene=links.GroupBy(l=>l.Root!.Scene).ToDictionary(g=>g.Key,g=>g.ToArray());
            census=new(rows.Length,visited,qualified,links.AsReadOnly());
            held.AddRange(localHeld);localHeld.Clear();RetainedBytes+=localBytes;return census;
        }
        finally{foreach(var lease in localHeld)lease.Dispose();}
    }

    public void EnsureCurrent(ArchiveSnapshot expected)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(expected.IndexContentId!=Revision.IndexContentId||expected.PhysicalSourceStamp!=Revision.PhysicalSourceStamp)
            throw new ArchiveException("SourceChanged","GameObject registry belongs to another archive revision.");
        var provider=new FileRevisionProvider();
        if(provider.Capture(snapshot.IndexPath)!=snapshot.IndexStamp||
            dependencyStamp is {} stamp&&provider.Capture(Path.ChangeExtension(snapshot.IndexPath,".dep"))!=stamp)
            throw new ArchiveException("SourceChanged","GameObject registry index/dependency changed.");
        foreach(var volume in snapshot.Volumes.Where(v=>packages.Contains(v.Package)))if(provider.Capture(volume.FilePath)!=volume.Stamp)
            throw new ArchiveException("SourceChanged","GameObject registry source volume changed.");
    }
    private void Hold(long bytes)
    {
        if(bytes<0||RetainedBytes>MaximumRetainedBytes-bytes)throw new InvalidDataException("Registry retained object cap reached.");
        held.Add(budget.Reserve(bytes,"game object registry retained metadata"));RetainedBytes+=bytes;
    }
    private void Note(string text){if(diagnostics.Count<4096)diagnostics.Add(text);}
    public void Dispose(){if(disposed)return;disposed=true;foreach(var lease in held)lease.Dispose();held.Clear();graph=null;sceneRoots.Clear();linksByScene=null;census=null;diagnostics.Clear();unqualifiedGroups.Clear();RetainedBytes=0;}
    private static long Text(string? value)=>2L*(value?.Length??0);
    private static uint Word(byte[] b,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at,4));
    private static uint BE(byte[] b,int at)=>BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at,4));
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
}
