using System.Diagnostics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Animation;

namespace Deviant.Browser;
public enum CinematicRigKeyStatus { PrimaryKeysMatch,MissingOrAmbiguousRigKeys,ClipMetadataUnavailable,RigMetadataUnavailable,UnsupportedTrackKeys,NotVisited }
public sealed record CinematicRigPairIdentity(ResourceIdentity Clip,ResourceIdentity Catalog,ResourceIdentity Container,uint RigId);
public sealed record CinematicRigCompatibility(CinematicRigPairIdentity Pair,CinematicRigKeyStatus Status,int Actions,int PrimaryTracks,int NonRootKeys,int MissingKeys,int AmbiguousKeys,
    bool TrackFlagsQualified,bool? RootRelativeFlag,string Diagnostic)
{
    public bool PlaybackVerified=>false;
    public AnimationExternalReferenceMetadata? ExternalReference{get;init;}
    public string? ExternalReferenceBlockedReason(CinematicActionReference action)
    {
        if(ExternalReference is null||action.Clip!=Pair.Clip||action.Script.IndexContentId!=Pair.Clip.IndexContentId)return null;
        var alias=action.RelativeRole;
        // The bulk index retains an entry only for a unique exact full-width EOF key.
        string label=action.Keys.Secondary!=0&&alias is not null&&alias.Key==action.Keys.Secondary&&action.TrailerStart is not null&&
            !string.IsNullOrWhiteSpace(action.TrailerSha256)&&!string.IsNullOrWhiteSpace(alias.StoredName)&&alias.StoredName.Length<=512&&!alias.StoredName.Any(char.IsControl)
            ?$" ({alias.StoredName})":"";
        return $"References another object{label}. Isolated preview/export unavailable.";
    }
    public DecodedExtent? ClipKeyExtent{get;init;}public DecodedExtent? SkeletonExtent{get;init;}public DecodedExtent? NodeArrayExtent{get;init;}
    public ResourceIdentity? SkeletonIdentity{get;init;}public ResourceIdentity? NodeArrayIdentity{get;init;}
}

/// <summary>Deduplicated authored clip/catalog associations, primary-key compatibility only; no geometry/pose decoding.</summary>
public sealed class CinematicRigCompatibilityIndex:IDisposable
{
    public const int MaximumPairs=200_000;
    public const long MaximumRigReadBytes=192L*1024*1024,MaximumClipReadBytes=192L*1024*1024;
    private readonly Dictionary<CinematicRigPairIdentity,CinematicRigCompatibility> results;
    private readonly AssetMemoryBudget.Reservation retained;private readonly IReadOnlyList<AssetMemoryBudget.Reservation> externalRetained;private bool disposed;
    public SourceRevision Revision{get;}public int Candidates{get;}public int Visited=>results.Count;
    public IReadOnlyCollection<CinematicRigCompatibility> Results=>results.Values;
    public long RigReadBytes{get;}public long ClipReadBytes{get;}public int UniqueRigs{get;}public int UniqueClips{get;}public int QualifiedRigs{get;}public int QualifiedClips{get;}public string? LimitDiagnostic{get;}
    public bool Complete=>Candidates==Visited&&LimitDiagnostic is null;
    private CinematicRigCompatibilityIndex(SourceRevision revision,int candidates,Dictionary<CinematicRigPairIdentity,CinematicRigCompatibility> results,long rigBytes,long clipBytes,int rigs,int clips,int qualifiedRigs,int qualifiedClips,string? limit,AssetMemoryBudget.Reservation retained,IReadOnlyList<AssetMemoryBudget.Reservation> externalRetained)
    {Revision=revision;Candidates=candidates;this.results=results;RigReadBytes=rigBytes;ClipReadBytes=clipBytes;UniqueRigs=rigs;UniqueClips=clips;QualifiedRigs=qualifiedRigs;QualifiedClips=qualifiedClips;LimitDiagnostic=limit;this.retained=retained;this.externalRetained=externalRetained;}
    public CinematicRigCompatibility? ForAction(CinematicActionReference action,CinematicRegistryRoleIndex registry)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(registry.Revision!=Revision||action.Clip is not {} clip||registry.ForAction(action)?.Model is not {HasUniqueRigDirectoryCandidate:true,Catalog:{} catalog,Container:{} container} model)return null;
        return results.GetValueOrDefault(new(clip,catalog,container,model.SkeletonIds[0]));
    }
    internal CinematicRigCompatibility? ForMixedAction(CinematicActionReference action,CinematicRegistryRoleIndex registry)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(registry.Revision!=Revision||action.Clip is not {} clip||registry.ForMixedAction(action)?.Model is not
            {HasUniqueRigDirectoryCandidate:true,Catalog:{} catalog,Container:{} container} model)return null;
        return results.GetValueOrDefault(new(clip,catalog,container,model.SkeletonIds[0]));
    }
    public static CinematicRigCompatibility Compare(CinematicRigPairIdentity pair,int actions,AnimationPrimaryTrackKeys clip,CinematicRigKeyMetadata rig)
    {
        if(clip.Identity!=pair.Clip||clip.Identity.MemberPath is not null||pair.Container.MemberPath is not null||pair.Catalog.MemberPath is not null||pair.Catalog.IndexContentId!=clip.Revision.IndexContentId||pair.Container.IndexContentId!=clip.Revision.IndexContentId||!NativeMember(rig.Skeleton,pair.Container,2013,pair.RigId)||!NativeMember(rig.NodeArray,pair.Container,2138,pair.RigId)||clip.Revision!=rig.Revision||clip.PrimaryTableExtent.Container!=pair.Clip||clip.PrimaryTableExtent.Length!=clip.Keys.Count*8L||rig.SkeletonExtent.Container!=pair.Container||rig.NodeArrayExtent.Container!=pair.Container)
            throw new InvalidDataException("Foreign rig/clip key metadata.");
        if(clip.ExternalReference is {} external&&(external.ReferenceExtent.Container!=pair.Clip||external.ConstantExtent.Container!=pair.Clip||
            external.ConstantExtent.Length!=48||external.ConstantVectors.Length!=48||clip.Keys.Count==0||clip.Keys[^1]!=uint.MaxValue||clip.HasQualifiedTrackFlags))
            throw new InvalidDataException("Foreign external reference metadata.");
        var nonroot=clip.Keys.Where(k=>k!=0).ToArray();bool? rootRelative=null;
        if(clip.HasQualifiedTrackFlags){int root=clip.Keys.ToList().IndexOf(0);rootRelative=root>=0&&(clip.PrimaryTrackFlags.Span[root]&0x40)!=0;}
        if(nonroot.Length==0||clip.Keys.Distinct().Count()!=clip.Keys.Count||!clip.Keys.SequenceEqual(clip.Keys.Order()))
            return new(pair,CinematicRigKeyStatus.UnsupportedTrackKeys,actions,clip.Keys.Count,nonroot.Length,0,0,clip.HasQualifiedTrackFlags,rootRelative,"Primary keys absent, duplicate or not in supported native order."){ClipKeyExtent=clip.PrimaryTableExtent,SkeletonExtent=rig.SkeletonExtent,NodeArrayExtent=rig.NodeArrayExtent,SkeletonIdentity=rig.Skeleton,NodeArrayIdentity=rig.NodeArray,ExternalReference=clip.ExternalReference};
        var byKey=rig.Keys.GroupBy(k=>k).ToDictionary(g=>g.Key,g=>g.Count());int missing=nonroot.Count(k=>!byKey.ContainsKey(k)),ambiguous=nonroot.Count(k=>byKey.GetValueOrDefault(k)>1);
        return new(pair,missing==0&&ambiguous==0?CinematicRigKeyStatus.PrimaryKeysMatch:CinematicRigKeyStatus.MissingOrAmbiguousRigKeys,actions,clip.Keys.Count,nonroot.Length,missing,ambiguous,clip.HasQualifiedTrackFlags,rootRelative,
            "Primary nonroot key correspondence only; secondary channels, root policy, samples and playback are not validated."){ClipKeyExtent=clip.PrimaryTableExtent,SkeletonExtent=rig.SkeletonExtent,NodeArrayExtent=rig.NodeArrayExtent,SkeletonIdentity=rig.Skeleton,NodeArrayIdentity=rig.NodeArray,ExternalReference=clip.ExternalReference};
    }
    private static bool NativeMember(ResourceIdentity member,ResourceIdentity container,uint type,uint id)
    {if(member.IndexContentId!=container.IndexContentId||member.Ordinal!=container.Ordinal||member.MemberPath?.Split('/') is not {Length:4} p||p[0]!="dc-object")return false;return int.TryParse(p[1],out int n)&&n>=0&&p[1]==n.ToString(System.Globalization.CultureInfo.InvariantCulture)&&p[2]==type.ToString(System.Globalization.CultureInfo.InvariantCulture)&&p[3]==id.ToString(System.Globalization.CultureInfo.InvariantCulture);}
    public static async Task<CinematicRigCompatibilityIndex> ReadAsync(ArchiveSnapshot source,MovieCinematicBulkIndex cinematic,CinematicRegistryRoleIndex registry,AssetMemoryBudget budget,CancellationToken token=default,
        IProgress<SceneGameObjectRegistryProgress>? progress=null,int maximumPairs=MaximumPairs)
    {
        token.ThrowIfCancellationRequested();cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
        if(registry.Revision!=cinematic.Revision||maximumPairs is <1 or >MaximumPairs)throw new InvalidDataException("Invalid compatibility scope.");
        using var scratch=budget.Reserve(checked(16L*1024*1024+cinematic.Rows.Count*64L),"cinematic compatibility pair scope");
        var pairs=new Dictionary<CinematicRigPairIdentity,(CinematicCharacterCatalogMetadata Model,int Uses,bool LocalOnly)>();
        foreach(var action in cinematic.Rows)
        {
            token.ThrowIfCancellationRequested();if(action.Clip is not {} clip||registry.ForMixedAction(action)?.Model is not {HasUniqueRigDirectoryCandidate:true,Catalog:{} catalog,Container:{} container} model)continue;
            var key=new CinematicRigPairIdentity(clip,catalog,container,model.SkeletonIds[0]);
            if(pairs.TryGetValue(key,out var old))pairs[key]=(old.Model,old.Uses+1,old.LocalOnly&&action.LocalCharacter!=null);
            else pairs.Add(key,(model,1,action.LocalCharacter!=null));
            if(pairs.Count>MaximumPairs)throw new InvalidDataException("Cinematic compatibility pair bound.");
        }
        using var pinned=ArchiveSourceSession.Acquire(source,(size,category)=>budget.Reserve(size,category));var resolver=new ArchiveResourceResolver(source);
        var results=new Dictionary<CinematicRigPairIdentity,CinematicRigCompatibility>();var rigs=new Dictionary<ResourceIdentity,(CinematicRigKeyMetadata? Value,string? Error)>();
        var clips=new Dictionary<ResourceIdentity,(AnimationPrimaryTrackKeys? Value,string? Error)>();
        var watch=Stopwatch.StartNew();long rigBytes=0,clipBytes=0;string? limit=null;
        // Upper bound independent of pair product; compact key caches retain at most a fixed global count.
        const int maximumRetainedKeys=8_000_000;int retainedKeys=0;
        using var keyMemory=budget.Reserve(checked(maximumRetainedKeys*6L+32L*1024*1024),"bounded distinct clip and rig key caches");
        var retained=budget.Reserve(checked(4096L+pairs.Count*512L),"cinematic compatibility compact pair results");
        var externalRetained=new List<AssetMemoryBudget.Reservation>();
        try
        {
            foreach(var (pair,info) in pairs.OrderBy(x=>x.Value.LocalOnly).ThenBy(x=>x.Key.Container.Ordinal).ThenBy(x=>x.Key.Clip.Ordinal))
            {
                token.ThrowIfCancellationRequested();if(results.Count>=maximumPairs){limit="Explicit pair sample cap reached.";break;}
                if(watch.Elapsed>TimeSpan.FromMinutes(5)){limit="Cinematic compatibility time cap reached.";break;}
                if(results.Count%128==0)progress?.Report(new("Checking authored clip/rig metadata",results.Count,pairs.Count));
                try
                {
                    if(!rigs.TryGetValue(pair.Container,out var rig))
                    {
                        try
                        {
                            var row=source.Records[(int)pair.Container.Ordinal];
                            var value=await CinematicRigKeyReader.ReadAsync(info.Model,registry.Revision,row.StoredSize,(o,l,t)=>Read(pair.Container,o,l,true,t),budget,token).ConfigureAwait(false);
                            AddKeys(value.Keys.Count);rig=(value,null);
                        }
                        catch(InvalidDataException e)when(!e.Message.Contains("census cap",StringComparison.Ordinal)){rig=(null,e.Message);}
                        catch(ArchiveException e)when(e.Code!="SourceChanged"&&e.Code!="AssetMemoryLimit"){rig=(null,e.Message);}
                        rigs.Add(pair.Container,rig);
                    }
                    if(rig.Value is null){results.Add(pair,Unknown(CinematicRigKeyStatus.RigMetadataUnavailable,rig.Error!));continue;}
                    if(!clips.TryGetValue(pair.Clip,out var clip))
                    {
                        try
                        {
                            var row=source.Records[(int)pair.Clip.Ordinal];if(row.Type!=AnimationDataReader.ResourceType||row.Validity!=ResourceValidity.Valid)throw new InvalidDataException("Exact clip unavailable.");
                            var prefix=await Read(pair.Clip,0,(int)Math.Min(row.StoredSize,1024),false,token).ConfigureAwait(false);
                            var value=await AnimationPrimaryTrackKeyReader.ReadAsync(pair.Clip,registry.Revision,row.Type,row.StoredSize,(o,l,t)=>o<=prefix.Length-l?Task.FromResult(prefix.AsSpan((int)o,l).ToArray()):Read(pair.Clip,o,l,false,t),token).ConfigureAwait(false);
                            AddKeys(value.Keys.Count);
                            if(value.ExternalReference is not null)
                            {
                                // Optional evidence must never consume essential index memory.
                                // Unique clip leases account for retained references beyond the key-cache lifetime.
                                if(externalRetained.Count>=2048||budget.MaximumBytes-budget.UsedBytes<2048)value=value with{ExternalReference=null};
                                else try{externalRetained.Add(budget.Reserve(2048,"optional external animation reference"));}
                                catch(ArchiveException e)when(e.Code=="AssetMemoryLimit"){value=value with{ExternalReference=null};}
                            }
                            clip=(value,null);
                        }
                        catch(InvalidDataException e)when(!e.Message.Contains("census cap",StringComparison.Ordinal)){clip=(null,e.Message);}
                        catch(ArchiveException e)when(e.Code!="SourceChanged"&&e.Code!="AssetMemoryLimit"){clip=(null,e.Message);}
                        clips.Add(pair.Clip,clip);
                    }
                    results.Add(pair,clip.Value is null?Unknown(CinematicRigKeyStatus.ClipMetadataUnavailable,clip.Error!):Compare(pair,info.Uses,clip.Value,rig.Value));
                }
                catch(InvalidDataException e)when(e.Message.Contains("census cap",StringComparison.Ordinal)){limit=e.Message;break;}
                CinematicRigCompatibility Unknown(CinematicRigKeyStatus status,string diagnostic)=>new(pair,status,info.Uses,0,0,0,0,false,null,diagnostic);
            }
            token.ThrowIfCancellationRequested();cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
            return new(registry.Revision,pairs.Count,results,rigBytes,clipBytes,rigs.Count,clips.Count,rigs.Values.Count(r=>r.Value is not null),clips.Values.Count(c=>c.Value is not null),limit,retained,externalRetained);
        }
        catch{retained.Dispose();foreach(var lease in externalRetained)lease.Dispose();throw;}
        void AddKeys(int count){if(count>maximumRetainedKeys-retainedKeys)throw new InvalidDataException("Cinematic compatibility key memory census cap reached.");retainedKeys+=count;}
        async Task<byte[]> Read(ResourceIdentity id,long at,int length,bool rig,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();if(length<0||(rig?rigBytes:clipBytes)>(rig?MaximumRigReadBytes:MaximumClipReadBytes)-length)throw new InvalidDataException("Cinematic compatibility physical census cap reached.");
            if(rig)rigBytes+=length;else clipBytes+=length;
            return await resolver.ReadAsync(id,at,length,ct).ConfigureAwait(false);
        }
    }
    public void Dispose(){if(disposed)return;disposed=true;results.Clear();retained.Dispose();foreach(var lease in externalRetained)lease.Dispose();}
}
