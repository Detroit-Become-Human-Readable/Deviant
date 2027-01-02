using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One verified stored script action, authored character catalog and exact variant-specific native rig.
/// Offline isolated preview only; not observed runtime performer or scene-relative placement.</summary>
public sealed class AuthoredCinematicClipRequest
{
    private readonly FileStamp dependencyStamp;
    private AuthoredCinematicClipRequest(SourceRevision revision,FileStamp dep,CinematicActionReference action,CinematicRegistryRoleEvidence role,CinematicRigCompatibility evidence,bool previewStoredSegment)
    {Revision=revision;dependencyStamp=dep;Action=action;Role=role;Evidence=evidence;PreviewStoredSegment=previewStoredSegment;}
    public SourceRevision Revision{get;}public CinematicActionReference Action{get;}public CinematicRegistryRoleEvidence Role{get;}public CinematicRigCompatibility Evidence{get;}
    public bool PreviewStoredSegment{get;}
    public CinematicCutsceneEntry? Cutscene { get; private init; }
    public ResourceIdentity Catalog=>Evidence.Pair.Catalog;public ResourceIdentity SourceRig=>Evidence.SkeletonIdentity!;
    public ResourceIdentity Clip=>Evidence.Pair.Clip;
    public CompatibleArchiveClipSelector Selector=>new(Clip.Ordinal,Action.RawClip.Id,TopLevelInline:true);
    public string DisplayName=>$"{ExportClipName} - {Role.DeclarationLabel??"Authored object"} (authored catalog; isolated preview)";
    public string ExportClipName=>Safe(Action.StoredActionName,$"Archive clip {Action.RawClip.Id}");
    public string ExportFileLabel=>$"{Safe(Role.DeclarationLabel,$"Catalog {Role.StoredCharacterCatalog!.CatalogId}")} - {ExportClipName}";
    private static string Safe(string? value,string fallback)=>!string.IsNullOrWhiteSpace(value)&&!value.Any(char.IsControl)&&System.Text.Encoding.UTF8.GetByteCount(value)<=1024?value:fallback;
    public static bool CanAttempt(CinematicRegistryRoleEvidence? role,CinematicRigCompatibility? evidence)=>
        role is {HasStoredCharacterCatalog:true,Model.HasUniqueRigDirectoryCandidate:true}&&evidence is {Status:CinematicRigKeyStatus.PrimaryKeysMatch,TrackFlagsQualified:true,RootRelativeFlag:false,ExternalReference:null,SkeletonIdentity:not null,NodeArrayIdentity:not null};
    public static AuthoredCinematicClipRequest Create(ArchiveSnapshot source,MovieCinematicBulkIndex cinematic,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicActionReference action,bool previewStoredSegment=false,CinematicCutsceneEntry? cutscene=null)
    {
        cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
        if(!cinematic.Rows.Any(r=>ReferenceEquals(r,action))||registry.ForAction(action) is not {} role||compatibility.ForAction(action,registry) is not {} evidence||!CanAttempt(role,evidence)||
            role.Model!.Catalog!=evidence.Pair.Catalog||role.Model.Container!=evidence.Pair.Container||evidence.Pair.Clip!=action.Clip)
            throw new InvalidDataException("Select a qualified exact authored clip and model variant key match.");
        return new(cinematic.Revision,new FileRevisionProvider().Capture(Path.ChangeExtension(source.IndexPath,".dep")),action,role,evidence,previewStoredSegment){Cutscene=previewStoredSegment&&cinematic.Cutscenes.Any(e=>ReferenceEquals(e,cutscene))?cutscene:null};
    }
    internal static AuthoredCinematicClipRequest CreateMixed(ArchiveSnapshot source,MovieCinematicBulkIndex cinematic,
        CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicActionReference action,
        CinematicCutsceneEntry entry)
    {
        if(action.LocalCharacter==null)return Create(source,cinematic,registry,compatibility,action,true,entry);
        cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
        if(!cinematic.Cutscenes.Any(e=>ReferenceEquals(e,entry))||!entry.ExactIndexedAnimations.Any(a=>ReferenceEquals(a,action))||
            !cinematic.Rows.Any(r=>ReferenceEquals(r,action))||registry.ForMixedAction(action) is not {} role||
            role.LocalCharacter!=action.LocalCharacter||compatibility.ForMixedAction(action,registry) is not {} evidence||
            !CanAttempt(role,evidence)||role.Model!.Catalog!=evidence.Pair.Catalog||role.Model.Container!=evidence.Pair.Container||
            evidence.Pair.Clip!=action.Clip)
            throw new InvalidDataException("No exact local fallback character and rig match.");
        return new(cinematic.Revision,new FileRevisionProvider().Capture(Path.ChangeExtension(source.IndexPath,".dep")),
            action,role,evidence,true){Cutscene=entry};
    }

    // Separate experimental admission, never returned by the strict Create path.
    internal static AuthoredCinematicClipRequest? TryCreateExperimental(ArchiveSnapshot source, MovieCinematicBulkIndex cinematic,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicActionReference action,CinematicCutsceneEntry entry)
    {
        cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
        if(!cinematic.Rows.Any(r=>ReferenceEquals(r,action))||MatchExperimental(action,registry,compatibility) is not {} match)return null;
        return new(cinematic.Revision,new FileRevisionProvider().Capture(Path.ChangeExtension(source.IndexPath,".dep")),action,match.Role,match.Evidence,true){Cutscene=entry,Experimental=true};
    }

    // A metadata join cannot open a clip. Request creation above still requires current source stamps
    // and index membership, followed by independent action, catalog, rig and payload revalidation.
    internal readonly record struct ExperimentalMatch(CinematicActionReference Action,CinematicRegistryRoleEvidence Role,CinematicRigCompatibility Evidence)
    {
        public ResourceIdentity Catalog=>Evidence.Pair.Catalog;
        public ResourceIdentity SourceRig=>Evidence.SkeletonIdentity!;
        public ResourceIdentity Clip=>Evidence.Pair.Clip;
    }
    internal static ExperimentalMatch? MatchExperimental(CinematicActionReference action,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility)
    {
        if(registry.ForAction(action) is not {HasStoredCharacterCatalog:true,Model.HasUniqueRigDirectoryCandidate:true} role||
            compatibility.ForAction(action,registry) is not {TrackFlagsQualified:true,RootRelativeFlag:false,ExternalReference:null,SkeletonIdentity:not null,NodeArrayIdentity:not null,AmbiguousKeys:0} evidence||
            evidence.Status is not (CinematicRigKeyStatus.PrimaryKeysMatch or CinematicRigKeyStatus.MissingOrAmbiguousRigKeys)||
            role.Model!.Catalog!=evidence.Pair.Catalog||role.Model.Container!=evidence.Pair.Container||evidence.Pair.Clip!=action.Clip||action.AuxiliaryGraph is not null)return null;
        return new(action,role,evidence);
    }
    internal bool Experimental {get;private init;}
    public async Task<AuthoredCinematicSegmentSpec?> RevalidateAsync(ArchiveSnapshot source,AssetMemoryBudget budget,CancellationToken token=default)
    {
        if(Experimental)throw new InvalidOperationException("Experimental action must not use strict admission.");
        return (await RevalidateCoreAsync(source,budget,token).ConfigureAwait(false)).Segment;
    }
    internal Task<(AuthoredCinematicSegmentSpec? Segment,MovieTimelineAction? Decoded)> RevalidateExperimentalAsync(ArchiveSnapshot source,AssetMemoryBudget budget,CancellationToken token)
    {
        if(!Experimental)throw new InvalidOperationException("Expected separate experimental admission.");
        return RevalidateCoreAsync(source,budget,token);
    }
    private async Task<(AuthoredCinematicSegmentSpec? Segment,MovieTimelineAction? Decoded)> RevalidateCoreAsync(ArchiveSnapshot source,AssetMemoryBudget budget,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();EnsureCurrent(source);
        using var pinned=ArchiveSourceSession.Acquire(source,(size,category)=>budget.Reserve(size,category));var resolver=new ArchiveResourceResolver(source);
        var script=Record(Action.Script,4288);if(script.StoredSize>8*1024*1024)throw new InvalidDataException("Script scope unavailable.");
        AuthoredCinematicSegmentSpec? segment=null;MovieTimelineAction? actionProof=null;
        using(var scratch=budget.Reserve(checked(script.StoredSize*2+65536+(Role.LocalCharacter!=null?MovieAddressEvidenceReader.MaximumPropertyBytes:0)),"authored cinematic action proof"))
        {
            var bytes=await resolver.ReadAsync(Action.Script,0,(int)script.StoredSize,token).ConfigureAwait(false);
            if(Hash(bytes)!=Action.ScriptSha256)throw new ArchiveException("SourceChanged","Selected cinematic script digest changed.");
            if(Role.LocalCharacter is {} expected)
            {
                var key=(Action.Keys.Primary,Action.Keys.Secondary);
                var local=MovieAddressEvidenceReader.ReadLocalCharacters(bytes,script,Action.Script,Revision,
                    new(script.VolumeName,script.Offset,script.StoredSize,Action.ScriptSha256),[key],[],token);
                if(!local.TryGetValue(key,out var actor)||actor!=expected||actor!=Action.LocalCharacter||
                    Role.StoredCharacterCatalog!=actor.Catalog||Role.ObjectGuid!=actor.ObjectGuid||Role.GuidExtent!=actor.GuidExtent||
                    Role.Group!=null||Role.Collection!=null)
                    throw new ArchiveException("SourceChanged","Script-local character declaration changed.");
            }
            var decoded=new MovieTimelineReader().DecodeActionFromSnapshot(script.Type,bytes,Action.ActionStart,token);
            if(decoded.EndOffset!=Action.ActionEnd||Hash(decoded.EncodedAction.Span)!=Action.ActionSha256||decoded.AnimationReference!=Action.RawClip||decoded.StoredAliasKeys!=Action.Keys)
                throw new InvalidDataException("Exact cinematic action proof changed.");
            if(PreviewStoredSegment&&Action.AuxiliaryGraph is null&&(Experimental||CanAttempt(Role,Evidence)))segment=AuthoredCinematicSegmentSpec.FromAction(decoded);
            if(Experimental){if(decoded.EncodedAction.Length>65536)throw new InvalidDataException("Experimental action metadata cap.");actionProof=decoded with{EncodedAction=decoded.EncodedAction.ToArray()};}
        }
        var clip=Record(Clip,2033);if(clip.Id!=Action.RawClip.Id||source.Records.Count(r=>r.Type==2033&&r.Id==clip.Id)!=1)throw new InvalidDataException("Exact cinematic clip identity ambiguous.");
        if(Role.StoredCharacterCatalog is not {} expectedCatalog)throw new InvalidDataException("Missing character catalog.");
        if(Role.LocalCharacter==null)
        {
            if(Role.Group is not {} group||Role.Collection is not {} collection||Role.ObjectGuid is not {} guid)throw new InvalidDataException("Authored registry declaration unavailable.");
            var gr=Record(group,19000);var col=Record(collection,19001);
            if(gr.StoredSize>GameObjectRegistryReader.MaximumGroupBytes||col.StoredSize>1024*1024)throw new InvalidDataException("Registry source bound exceeded.");
            using(var scratch=budget.Reserve(checked(gr.StoredSize*2+GameObjectRegistryReader.MaximumGroupDecodeBytes),"authored registry declaration proof"))
            {
                var bytes=await resolver.ReadAsync(group,0,(int)gr.StoredSize,token).ConfigureAwait(false);
                var parsed=GameObjectRegistryReader.ReadGroup(bytes,group,Revision,gr.Id,new(gr.VolumeName,gr.Offset,gr.StoredSize,Hash(bytes)),token);
                var declarations=parsed.Objects.Where(o=>o.Guid==guid).Take(2).ToArray();
                if(declarations.Length!=1||declarations[0].GuidExtent!=Role.GuidExtent||declarations[0].CharacterCatalog!=expectedCatalog)
                    throw new ArchiveException("SourceChanged","Authored character declaration changed.");
                var cb=await resolver.ReadAsync(collection,0,(int)col.StoredSize,token).ConfigureAwait(false);
                var cp=GameObjectRegistryReader.ReadCollection(cb,collection,Revision,col.Id,new(col.VolumeName,col.Offset,col.StoredSize,Hash(cb)),token);
                if(cp.Members.Count(m=>m.Type==19000&&m.Id==gr.Id)!=1)throw new InvalidDataException("Exact registry membership unavailable.");
            }
        }
        var cat=Record(Catalog,3);var model=Record(Evidence.Pair.Container,29);var pair=Role.Model!.CatalogPairExtent;
        if(cat.Id!=expectedCatalog.CatalogId||pair is null||pair.Container!=Catalog||pair.Length!=9||pair.Offset<0||pair.Offset>cat.StoredSize-9||
            source.Records.Count(r=>r.Type==3&&r.Id==cat.Id)!=1||source.Records.Count(r=>r.Type==29&&r.Id==model.Id)!=1)
            throw new InvalidDataException("Authored catalog/model source ambiguous.");
        var stored=await resolver.ReadAsync(Catalog,pair.Offset,9,token).ConfigureAwait(false);
        if(BinaryPrimitives.ReadUInt32LittleEndian(stored)!=29||BinaryPrimitives.ReadUInt32LittleEndian(stored.AsSpan(4))!=model.Id)
            throw new ArchiveException("SourceChanged","Authored catalog model pair changed.");
        token.ThrowIfCancellationRequested();EnsureCurrent(source);
        return (segment,actionProof);
        ResourceRecord Record(ResourceIdentity id,uint type)
        {if(id.IndexContentId!=Revision.IndexContentId||id.MemberPath is not null||id.Ordinal<0||id.Ordinal>=source.Records.Count||source.Records[(int)id.Ordinal] is not {Validity:ResourceValidity.Valid} row||row.Type!=type)throw new InvalidDataException("Exact authored source identity unavailable.");return row;}
    }
    private static readonly ParallelOptions VolumeChecks = new()
    {
        MaxDegreeOfParallelism = 4,
        TaskScheduler = TaskScheduler.Default
    };

    internal void EnsureCurrent(ArchiveSnapshot source, bool parallelVolumes = false)
    {
        var p=new FileRevisionProvider();
        if(Revision!=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp)||p.Capture(source.IndexPath)!=source.IndexStamp||p.Capture(Path.ChangeExtension(source.IndexPath,".dep"))!=dependencyStamp||
            VolumesChanged(source.Volumes, p, parallelVolumes))throw new ArchiveException("SourceChanged","Authored cinematic source revision changed.");
    }
    private static bool VolumesChanged(IReadOnlyList<VolumeSource> volumes, FileRevisionProvider provider, bool parallel)
    {
        // Each actor and each barrier still observes every current path. Never cache
        // a stamp across calls or share an observation across expected revisions.
        if (!parallel || Environment.ProcessorCount < 4 || volumes is not VolumeSource[] { Length: >= 16 } batch)
            return volumes.Any(v => provider.Capture(v.FilePath) != v.Stamp);

        var checks = Parallel.For(0, batch.Length, VolumeChecks, (i, state) =>
        {
            var volume = batch[i];
            if (provider.Capture(volume.FilePath) != volume.Stamp) state.Stop();
        });
        return !checks.IsCompleted;
    }

    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
