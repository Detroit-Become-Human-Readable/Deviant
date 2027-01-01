using System.Numerics;
using Deviant.Assets;
using Deviant.Formats.Animation;
using Deviant.Formats.Models;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

public sealed record NativeAnimationTrackBinding(uint Key, int TrackOrdinal, int NodeOrdinal);
public sealed record NativeAnimationJointBinding(uint Key, int NodeOrdinal, int? ParentOrdinal);

/// <summary>Maps keyed clip tracks into the validated source node hierarchy.</summary>
public sealed class NativeAnimationRigBinding
{
    private readonly NativeSkeletonNodeArrayBindingDocument rig;
    private readonly AnimationWideSamples clip;
    private readonly IReadOnlyDictionary<int, int> tracksByNode;
    private readonly int rootTrack;
    private readonly float translationScale;
    private readonly NativeAnimationReferencePose? referencePose;

    public NativeAnimationRigBinding(NativeSkeletonNodeArrayBindingDocument rig, AnimationWideSamples clip,
        ResourceIdentity clipIdentity, SourceRevision clipRevision, NativeAnimationReferencePose referencePose)
        : this(rig, clip, clipIdentity, clipRevision,
            AnimationRetargeting.TranslationRatio(clip.SourceHeight, referencePose.Height), referencePose) { }

    public NativeAnimationRigBinding(NativeSkeletonNodeArrayBindingDocument rig, AnimationWideSamples clip,
        ResourceIdentity clipIdentity, SourceRevision clipRevision, float translationScale,
        NativeAnimationReferencePose? referencePose = null)
    {
        ArgumentNullException.ThrowIfNull(rig); ArgumentNullException.ThrowIfNull(clip);
        if (rig.Revision != clipRevision || clipIdentity.IndexContentId != rig.Revision.IndexContentId ||
            rig.Entries.Count is < 1 or > 8192 || rig.MatrixCount != rig.Entries.Count)
            throw new InvalidDataException("AnimationRigSourceMismatch");
        this.rig = rig; this.clip = clip; ClipIdentity = clipIdentity;
        if (!float.IsFinite(translationScale) || translationScale <= 0)
            throw new InvalidDataException("AnimationTranslationRatioUnavailable");
        this.translationScale = translationScale;
        if (referencePose is not null && (referencePose.Identity != rig.NodeArrayIdentity || referencePose.Revision != rig.Revision ||
            referencePose.References.Count != rig.MatrixCount || referencePose.Parents.Count != rig.MatrixCount))
            throw new InvalidDataException("AnimationReferenceSourceMismatch");
        this.referencePose = referencePose;
        var keyed = rig.Entries.GroupBy(x => x.Descriptor.Key).ToDictionary(g => g.Key, g => g.ToArray());
        var resolved = new List<NativeAnimationTrackBinding>(); var missing = new List<uint>(); rootTrack = -1;
        for (int i = 0; i < clip.Tracks.Count; i++)
        {
            var key = clip.Tracks[i].Key;
            if (key == 0)
            {
                if ((clip.Tracks[i].Flags & 0x40) != 0) throw new InvalidDataException("AnimationRelativeOwnerUnsupported");
                rootTrack = i; continue;
            }
            if (!keyed.TryGetValue(key, out var matches) || matches.Length != 1) { missing.Add(key); continue; }
            resolved.Add(new(key, i, matches[0].Ordinal));
        }
        Tracks = resolved.AsReadOnly(); MissingKeys = missing.AsReadOnly();
        if (missing.Count != 0 || resolved.Count == 0) throw new InvalidDataException("AnimationRigKeysUnavailable");
        tracksByNode = resolved.ToDictionary(x => x.NodeOrdinal, x => x.TrackOrdinal);
        for (int ordinal = 0; ordinal < rig.Entries.Count; ordinal++)
        {
            var entry = rig.Entries[ordinal];
            if (entry.Ordinal != ordinal || entry.Ordinal != entry.Node.Ordinal ||
                entry.Node.StoredParent != uint.MaxValue && entry.Node.StoredParent >= rig.Entries.Count ||
                referencePose is not null && referencePose.Parents[ordinal] !=
                    (entry.Node.StoredParent == uint.MaxValue ? (uint)rig.MatrixCount : entry.Node.StoredParent))
                throw new InvalidDataException("AnimationRigHierarchyInvalid");
        }
        Joints = Array.AsReadOnly(rig.Entries.Select(entry => new NativeAnimationJointBinding(entry.Descriptor.Key,
            entry.Ordinal, entry.Node.StoredParent == uint.MaxValue ? null : checked((int)entry.Node.StoredParent))).ToArray());
    }
    public ResourceIdentity ClipIdentity { get; }
    public ResourceIdentity SkeletonIdentity => rig.SkeletonIdentity;
    public SourceRevision Revision => rig.Revision;
    public IReadOnlyList<NativeAnimationJointBinding> Joints { get; }
    public IReadOnlyList<NativeAnimationTrackBinding> Tracks { get; }
    public IReadOnlyList<uint> MissingKeys { get; }
    // A wide v14 track stores all three TRS channels. Flags identify changing
    // encoding lanes, not the absence of the constant authored channel values.
    [Flags] public enum StoredChannel : byte { None=0,Translation=1,Rotation=2,Scale=8,All=11 }
    public sealed record CoveredTrack(int Selector,uint Key,StoredChannel EncodedDynamic,StoredChannel MeasuredChanging);
    public sealed record StoredChannelCoverage(ResourceIdentity ClipIdentity,ResourceIdentity SkeletonIdentity,SourceRevision Revision,
        uint? Mask,int AvailableTrackCount,IReadOnlyList<CoveredTrack> CoveredTracks);
    public sealed record StoredChannelOverlap(int SharedTracks,int SharedAuthoredChannels,int SharedEncodedDynamicChannels,int SharedMeasuredChangingChannels,bool BothMasksApplied);
    /// <summary>Only current exact key-bound, fully decoded track data. Mask selection changes eligibility,
    /// not decoded channel presence. Measured variation compares source samples over the entire clip
    /// (quaternion sign equivalent); it does not imply activity during a specific authored trim,
    /// runtime layer weight, blend, or resulting pose. Optional unsupported profiles return unknown.</summary>
    public StoredChannelCoverage? ProjectStoredChannelCoverage(MovieAnimationPlaybackProfile? profile,
        SourceRevision current,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(current!=Revision)return null;
        var mask=CinematicIntervalSweep.ProjectStoredMask(profile,Joints.Select(j=>new CinematicIntervalSweep.MaskRigJoint(j.Key,
            j.ParentOrdinal is int p?(uint)p:uint.MaxValue)).ToArray(),token);
        return mask is null?null:ProjectCoverage(profile!.AnimMask,mask,current,token);
    }
    /// <summary>Raw stored channels independently of authored action masks/retargeting.
    /// Null Mask means no eligibility or action-binding claim. The exact source track/rig
    /// key correspondence remains qualified by this binding, not by inferred names.</summary>
    public StoredChannelCoverage? ProjectUnmaskedAuthoredCoverage(SourceRevision current,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(current!=Revision)return null;
        return ProjectCoverage(null,new(Array.AsReadOnly(Enumerable.Range(0,rig.MatrixCount).ToArray()),true),current,token);
    }
    private StoredChannelCoverage? ProjectCoverage(uint? maskIndex,CinematicIntervalSweep.MaskEligibility mask,
        SourceRevision current,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(current!=Revision||clip.Tracks.Count is <1 or >8193||(long)clip.Timing.Count*clip.Tracks.Count>AnimationWideSamples.MaximumSamples)return null;
        var rows=new List<CoveredTrack>(Math.Min(mask.RigOrdinals.Count+1,clip.Tracks.Count));
        var eligible=new bool[rig.MatrixCount];
        foreach(var ordinal in mask.RigOrdinals)eligible[ordinal]=true;
        foreach(var binding in Tracks)
        {
            token.ThrowIfCancellationRequested();
            if(eligible[binding.NodeOrdinal])rows.Add(Project(binding.NodeOrdinal+1,binding.Key,binding.TrackOrdinal));
        }
        if(rootTrack>=0&&mask.SelectorZeroEligible)rows.Add(Project(0,0,rootTrack));
        token.ThrowIfCancellationRequested();
        return new(ClipIdentity,SkeletonIdentity,Revision,maskIndex,clip.Tracks.Count,
            Array.AsReadOnly(rows.OrderBy(r=>r.Selector).ToArray()));

        CoveredTrack Project(int selector,uint key,int track)
        {
            var encoded=(StoredChannel)(clip.Tracks[track].Flags&(byte)StoredChannel.All);
            return new(selector,key,encoded,MeasureRawChanging(clip,track,token));
        }
    }
    /// <summary>Intersect authored TRS channels on the exact same current rig only. Never
    /// equates eligibility or measured variation with native blend precedence.</summary>
    public static StoredChannelOverlap? CompareStoredChannelCoverage(StoredChannelCoverage? a,StoredChannelCoverage? b,
        SourceRevision current,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(a is null||b is null||current is null||a.SkeletonIdentity is null||b.SkeletonIdentity is null||a.ClipIdentity is null||b.ClipIdentity is null||a.Revision!=current||b.Revision!=current||a.SkeletonIdentity!=b.SkeletonIdentity||
            a.SkeletonIdentity.IndexContentId!=current.IndexContentId||a.ClipIdentity.IndexContentId!=current.IndexContentId||
            b.ClipIdentity.IndexContentId!=current.IndexContentId||!Valid(a)||!Valid(b))return null;
        var right=b.CoveredTracks.ToDictionary(r=>r.Selector);int shared=0,dynamic=0,changing=0;
        foreach(var left in a.CoveredTracks)
        {
            token.ThrowIfCancellationRequested();
            if(!right.TryGetValue(left.Selector,out var match))continue;
            if(left.Key!=match.Key)return null;
            shared++;
            dynamic+=BitOperations.PopCount((uint)(left.EncodedDynamic&match.EncodedDynamic));
            changing+=BitOperations.PopCount((uint)(left.MeasuredChanging&match.MeasuredChanging));
        }
        return new(shared,shared*3,dynamic,changing,a.Mask is not null&&b.Mask is not null);

        bool Valid(StoredChannelCoverage value)
        {
            if(value.Mask is not (null or 0 or 2 or 8)||value.CoveredTracks is null||value.AvailableTrackCount is <1 or >8193||
                value.CoveredTracks.Count>value.AvailableTrackCount||value.Mask is null&&value.CoveredTracks.Count!=value.AvailableTrackCount)return false;
            int previous=-1;var keys=new HashSet<uint>();
            foreach(var row in value.CoveredTracks)
            {
                token.ThrowIfCancellationRequested();
                if(row is null||row.Selector<=previous||row.Selector>8192||!keys.Add(row.Key)||
                    (row.Selector==0)!=(row.Key==0)||row.Selector==0&&value.Mask is not (null or 0)||
                    (row.EncodedDynamic&~StoredChannel.All)!=0||(row.MeasuredChanging&~row.EncodedDynamic)!=0)return false;
                previous=row.Selector;
            }
            return true;
        }
    }
    // NODEAR v14 native loader 3BD430 partitions exact stored compact rows.
    // The ordinary nonmirrored v14 wide sampler 3F2330 merge-compares source primary
    // keys against the normal prefix of rig+118. A match selects Index16A (0=owner,
    // i+1=rig ordinal); absent/special keys are not upgraded into bindings.
    public sealed record CompactSelectorRow(uint Key,ushort Selector,ushort RawMirrorSelector);
    public sealed record CompactSelectorAudit(int RigJointCount,IReadOnlyList<CompactSelectorRow> Normal,
        IReadOnlyList<CompactSelectorRow> Special);
    public sealed record BoundCompactSelectorAudit(ResourceIdentity SkeletonIdentity,ResourceIdentity NodeArrayIdentity,
        SourceRevision Revision,CompactSelectorAudit Table,int? StoredSelectorLimit);
    public enum CompactPrimaryKeyStatus { NormalTableCandidate,SpecialTableOnly,Absent }
    public sealed record CompactPrimaryKeyDiagnostic(uint Key,CompactPrimaryKeyStatus Status,ushort? NonmirroredSelector);
    /// <summary>Exact current rig/body provenance, without rendering or changing clip bind rules.</summary>
    public static BoundCompactSelectorAudit? AuditBoundCompactSelectors(NativeSkeletonNodeArrayBindingDocument rig,
        NativeNodeArrayBodyDocument body,SourceRevision current,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(rig is null||body is null||current is null||rig.Revision!=current||body.Revision!=current||
            rig.NodeArrayIdentity!=body.Identity||rig.NodeArrayExtent!=body.Extent||body.BodyVersion!=14||
            rig.Entries.Count!=body.Descriptors.Count||rig.Entries.Count!=body.Nodes.Count||rig.Entries.Count is <1 or >8192||
            body.CompactRecords.Count is <1 or >8193||body.CompactRecords.Count>rig.Entries.Count+1)return null;
        var flags=new ushort[rig.Entries.Count];var rows=new CompactSelectorRow[body.CompactRecords.Count];
        for(int i=0;i<flags.Length;i++)
        {
            token.ThrowIfCancellationRequested();var e=rig.Entries[i];
            if(e is null||e.Ordinal!=i||e.Descriptor!=body.Descriptors[i]||e.Node!=body.Nodes[i])return null;
            flags[i]=e.Descriptor.Word16A;
        }
        long previousEnd=-1;
        for(int i=0;i<rows.Length;i++)
        {
            token.ThrowIfCancellationRequested();var r=body.CompactRecords[i];if(r is null)return null;var e=r.Extent;
            if(e is null||body.Extent.Offset<0||body.Extent.Length<8||body.Extent.Offset>long.MaxValue-body.Extent.Length||e.Container!=body.Extent.Container||e.Length!=8||e.Offset<body.Extent.Offset||
                e.Offset>body.Extent.Offset+body.Extent.Length-8||i!=0&&e.Offset!=previousEnd)return null;
            previousEnd=e.Offset+8;rows[i]=new(r.Key,r.Index16A,r.Index16B);
        }
        var table=AuditCompactSelectors(flags,rows,token);
        return table is null?null:new(rig.SkeletonIdentity,rig.NodeArrayIdentity,current,table,
            body.Scalar340<=rig.Entries.Count?checked((int)body.Scalar340+1):null);
    }
    /// <summary>Pure bounded native normal/special partition. The stored nonmirror selector
    /// is checked exactly; mirror selector is retained raw and not independently qualified.
    /// Reject duplicate keys/selectors and noncanonical/unsorted ordinary prefixes.</summary>
    public static CompactSelectorAudit? AuditCompactSelectors(IReadOnlyList<ushort> descriptorFlags,
        IReadOnlyList<CompactSelectorRow> rows,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(descriptorFlags is null||rows is null||descriptorFlags.Count is <1 or >8192||rows.Count is <1 or >8193||rows.Count>descriptorFlags.Count+1)return null;
        var normal=new List<CompactSelectorRow>(rows.Count);var special=new List<CompactSelectorRow>();
        var keys=new HashSet<uint>();var selectors=new HashSet<ushort>();
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if(row is null||row.Selector>descriptorFlags.Count||!keys.Add(row.Key)||!selectors.Add(row.Selector)||
                (row.Key==0)!=(row.Selector==0))return null;
            // Native reader stores flags !=0 with high bits into the separate tail, from end to start.
            // Only the normal prefix's count is used by the primary merge; tail order is not asserted.
            if(row.Selector!=0&&(descriptorFlags[row.Selector-1]&0xfff0)!=0)special.Add(row);
            else normal.Add(row);
        }
        // Native forces first normal key to zero. Qualify only the canonical exact owner row
        // rather than synthesizing/replacing a malformed stored first key.
        if(normal.Count==0||normal[0].Key!=0||normal[0].Selector!=0)return null;
        for(int i=1;i<normal.Count;i++)if(normal[i-1].Key>=normal[i].Key)return null;
        return new(descriptorFlags.Count,normal.AsReadOnly(),special.AsReadOnly());
    }
    /// <summary>Pure exact ordinary source-key merge candidates; a missing target is a
    /// diagnostic, never permission to omit a track in Deviant's existing strict binder.</summary>
    public static IReadOnlyList<CompactPrimaryKeyDiagnostic>? DiagnoseCompactPrimaryKeys(CompactSelectorAudit table,
        IReadOnlyList<uint> sourceKeys,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(table is null||table.Normal is null||table.Special is null||sourceKeys is null||table.RigJointCount is <1 or >8192||table.Normal.Count<1||
            table.Normal.Count+table.Special.Count>table.RigJointCount+1||
            sourceKeys.Count is <1 or >8193||table.Normal[0] is null||table.Normal[0].Key!=0||table.Normal[0].Selector!=0)return null;
        var known=new HashSet<uint>();var selectors=new HashSet<ushort>();var specials=new HashSet<uint>();
        foreach(var row in table.Normal.Concat(table.Special))
        {
            token.ThrowIfCancellationRequested();
            if(row is null||row.Selector>table.RigJointCount||(row.Key==0)!=(row.Selector==0)||
                !known.Add(row.Key)||!selectors.Add(row.Selector))return null;
        }
        for(int i=1;i<table.Normal.Count;i++)if(table.Normal[i-1].Key>=table.Normal[i].Key)return null;
        foreach(var row in table.Special)specials.Add(row.Key);
        var result=new CompactPrimaryKeyDiagnostic[sourceKeys.Count];int target=0;
        for(int i=0;i<sourceKeys.Count;i++)
        {
            token.ThrowIfCancellationRequested();uint source=sourceKeys[i];
            if(i!=0&&sourceKeys[i-1]>=source)return null;
            while(target<table.Normal.Count&&table.Normal[target].Key<source){token.ThrowIfCancellationRequested();target++;}
            if(target<table.Normal.Count&&table.Normal[target].Key==source)
                result[i]=new(source,CompactPrimaryKeyStatus.NormalTableCandidate,table.Normal[target].Selector);
            else result[i]=new(source,specials.Contains(source)?CompactPrimaryKeyStatus.SpecialTableOnly:CompactPrimaryKeyStatus.Absent,null);
        }
        return Array.AsReadOnly(result);
    }
    public enum SparseCompactTrackStatus { Eligible, SpecialTableOnly, Absent, OutsideStoredSelectorBound, MaskExcluded }
    public sealed record SparseCompactEligibilityRow(int SourceTrack,uint Key,ushort? TargetSelector,SparseCompactTrackStatus Status);
    public static IReadOnlyList<SparseCompactEligibilityRow>? DiagnoseSparseCompactEligibility(CompactSelectorAudit table,
        IReadOnlyList<uint> keys,CinematicIntervalSweep.MaskEligibility mask,int storedSelectorLimit,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(table is null||mask is null||mask.RigOrdinals is null||storedSelectorLimit<1||storedSelectorLimit>table.RigJointCount+1)return null;
        var candidates=DiagnoseCompactPrimaryKeys(table,keys,token);if(candidates is null)return null;
        var eligible=new bool[table.RigJointCount+1];eligible[0]=mask.SelectorZeroEligible;
        if(mask.RigOrdinals.Count>table.RigJointCount)return null;
        foreach(int ordinal in mask.RigOrdinals)
        {
            token.ThrowIfCancellationRequested();
            if(ordinal<0||ordinal>=table.RigJointCount||eligible[ordinal+1])return null;
            eligible[ordinal+1]=true;
        }
        var result=new SparseCompactEligibilityRow[candidates.Count];
        for(int i=0;i<result.Length;i++)
        {
            token.ThrowIfCancellationRequested();var c=candidates[i];
            var status=c.Status switch
            {
                CompactPrimaryKeyStatus.Absent=>SparseCompactTrackStatus.Absent,
                CompactPrimaryKeyStatus.SpecialTableOnly=>SparseCompactTrackStatus.SpecialTableOnly,
                _=>c.NonmirroredSelector!.Value>=storedSelectorLimit?SparseCompactTrackStatus.OutsideStoredSelectorBound:
                    !eligible[c.NonmirroredSelector.Value]?SparseCompactTrackStatus.MaskExcluded:SparseCompactTrackStatus.Eligible
            };
            result[i]=new(i,c.Key,c.NonmirroredSelector,status);
        }
        return Array.AsReadOnly(result);
    }
    public sealed record SparseCompactTrack(int SourceTrack,uint Key,ushort? TargetSelector,SparseCompactTrackStatus Status,
        StoredChannel EncodedDynamic,StoredChannel? MeasuredChanging);
    public sealed record SparseCompactSourceProjection(ResourceIdentity ClipIdentity,string ClipSha256,ResourceIdentity SkeletonIdentity,
        ResourceIdentity NodeArrayIdentity,SourceRevision Revision,uint Mask,bool BodyRetargetEnabled,int StoredSelectorLimit,
        IReadOnlyList<SparseCompactTrack> Tracks)
    {
        // Eligibility is the proven stored upper bound; native runtime requests may be narrower.
        public int EligibleTracks=>Tracks.Count(r=>r.Status==SparseCompactTrackStatus.Eligible);
        public int MinimumRuntimeSelectorCountForAllEligible=>Tracks.Where(r=>r.Status==SparseCompactTrackStatus.Eligible)
            .Select(r=>1+(int)r.TargetSelector!.Value).DefaultIfEmpty(0).Max();
    }
    public sealed record SparseSourceSample(int Track,uint Key,ushort TargetSelector,AnimationTransformSample SourceValue);
    /// <summary>Explicit nonmirrored ordinary compact source projection. It never substitutes
    /// an exact missing or special track, never invokes the full binder/renderer, and never
    /// applies body retarget, layer weight or a target-local pose. Native runtime can request a
    /// smaller selector count than the stored upper bound.</summary>
    public static SparseCompactSourceProjection? ProjectSparseCompactSource(BoundCompactSelectorAudit audit,
        NativeSkeletonNodeArrayBindingDocument rig,NativeInlineAnimationClipSession source,
        MovieAnimationPlaybackProfile? profile,SourceRevision current,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(audit is null||rig is null||source is null||current is null||audit.Revision!=current||rig.Revision!=current||
            source.Revision!=current||source.Extent.PayloadSha256 is not {Length:64} digest||audit.SkeletonIdentity!=rig.SkeletonIdentity||audit.NodeArrayIdentity!=rig.NodeArrayIdentity||
            audit.Table.RigJointCount!=rig.Entries.Count||audit.StoredSelectorLimit is not int limit||limit<1||limit>rig.Entries.Count+1)return null;
        var mask=CinematicIntervalSweep.ProjectCompactMaskEligibility(profile,rig.Entries.Select(e=>
            new CinematicIntervalSweep.MaskRigJoint(e.Descriptor.Key,e.Node.StoredParent)).ToArray(),token);
        if(mask is null)return null;
        source.EnsureUnchanged();
        var samples=source.Samples;
        if(samples.Tracks.Count is <1 or >8193||(long)samples.Timing.Count*samples.Tracks.Count>AnimationWideSamples.MaximumSamples)return null;
        var keys=samples.Tracks.Select(t=>t.Key).ToArray();
        var candidates=DiagnoseSparseCompactEligibility(audit.Table,keys,mask,limit,token);
        if(candidates is null)return null;
        var rows=new SparseCompactTrack[keys.Length];
        for(int i=0;i<rows.Length;i++)
        {
            token.ThrowIfCancellationRequested();var c=candidates[i];
            var encoded=(StoredChannel)(samples.Tracks[i].Flags&(byte)StoredChannel.All);
            rows[i]=new(i,c.Key,c.TargetSelector,c.Status,encoded,
                c.Status==SparseCompactTrackStatus.Eligible?MeasureRawChanging(samples,i,token):null);
        }
        source.EnsureUnchanged();
        return new(source.Identity,digest,rig.SkeletonIdentity,rig.NodeArrayIdentity,current,
            profile!.AnimMask,profile.BodyRetarget==1,limit,Array.AsReadOnly(rows));
    }
    /// <summary>Sample only exact eligible source tracks at a stored frame, not a target
    /// pose or composed timeline frame. Current exact clip identity/hash is required.</summary>
    public static IReadOnlyList<SparseSourceSample>? SampleSparseCompactSourceFrame(SparseCompactSourceProjection projection,
        NativeInlineAnimationClipSession source,BoundCompactSelectorAudit audit,NativeSkeletonNodeArrayBindingDocument rig,
        MovieAnimationPlaybackProfile? profile,int frame,SourceRevision current,CancellationToken token=default)=>
        SampleSparseCompactSource(projection,source,audit,rig,profile,frame,null,current,token);
    private static IReadOnlyList<SparseSourceSample>? SampleSparseCompactSource(SparseCompactSourceProjection projection,
        NativeInlineAnimationClipSession source,BoundCompactSelectorAudit audit,NativeSkeletonNodeArrayBindingDocument rig,
        MovieAnimationPlaybackProfile? profile,int? frame,float? elapsed,SourceRevision current,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(projection is null||source is null||audit is null||rig is null||current is null||profile is null||
            projection.Tracks is null||projection.Revision!=current||source.Revision!=current||audit.Revision!=current||rig.Revision!=current||
            projection.ClipIdentity!=source.Identity||projection.ClipSha256!=source.Extent.PayloadSha256||
            projection.SkeletonIdentity!=rig.SkeletonIdentity||projection.NodeArrayIdentity!=rig.NodeArrayIdentity||
            audit.SkeletonIdentity!=rig.SkeletonIdentity||audit.NodeArrayIdentity!=rig.NodeArrayIdentity||
            audit.Table.RigJointCount!=rig.Entries.Count||audit.StoredSelectorLimit!=projection.StoredSelectorLimit||
            projection.Mask!=profile.AnimMask||projection.BodyRetargetEnabled!=(profile.BodyRetarget==1))return null;
        source.EnsureUnchanged();var samples=source.Samples;
        if((frame is null)==(elapsed is null)||frame is int f&&(f<0||f>=samples.Timing.Count)||
            elapsed is float t&&(!float.IsFinite(t)||t<0||t>samples.Timing.Duration)||projection.Tracks.Count!=samples.Tracks.Count||
            projection.Tracks.Count is <1 or >8193||projection.StoredSelectorLimit is <1 or >8193)return null;
        var mask=CinematicIntervalSweep.ProjectCompactMaskEligibility(profile,rig.Entries.Select(e=>
            new CinematicIntervalSweep.MaskRigJoint(e.Descriptor.Key,e.Node.StoredParent)).ToArray(),token);
        if(mask is null)return null;
        var exact=DiagnoseSparseCompactEligibility(audit.Table,samples.Tracks.Select(t=>t.Key).ToArray(),mask,
            projection.StoredSelectorLimit,token);
        if(exact is null)return null;
        var result=new List<SparseSourceSample>();var selectors=new HashSet<ushort>();
        for(int i=0;i<projection.Tracks.Count;i++)
        {
            token.ThrowIfCancellationRequested();var row=projection.Tracks[i];var expected=exact[i];
            if(row is null||row.SourceTrack!=i||row.Key!=expected.Key||row.TargetSelector!=expected.TargetSelector||
                row.Status!=expected.Status||row.EncodedDynamic!=(StoredChannel)(samples.Tracks[i].Flags&(byte)StoredChannel.All))return null;
            if(row.Status!=SparseCompactTrackStatus.Eligible)
            { if(row.MeasuredChanging is not null)return null;continue; }
            if(row.TargetSelector is not ushort selector||selector>=projection.StoredSelectorLimit||!selectors.Add(selector)||
                row.MeasuredChanging is null||(row.MeasuredChanging.Value&~row.EncodedDynamic)!=0)return null;
            result.Add(new(i,row.Key,selector,frame is int rawFrame?samples.RawSample(rawFrame,i):samples.Sample(elapsed!.Value,i)));
        }
        source.EnsureUnchanged();return result.AsReadOnly();
    }
    // Experimental reference overlay, not native task/layer composition, not scene placement.
    public sealed record SparseReferenceSource(SparseCompactSourceProjection Projection,NativeInlineAnimationClipSession Source,
        MovieAnimationPlaybackProfile Profile,float SourceSeconds);
    public sealed record SparseReferenceOverlay(ResourceIdentity SkeletonIdentity,ResourceIdentity NodeArrayIdentity,
        SourceRevision Revision,IReadOnlyList<Matrix4x4> ReferenceLocalMatrices,Matrix4x4 OwnerLocal,
        IReadOnlyList<int> ReplacedOrdinals,IReadOnlyList<float> TranslationRatios,int OmittedAbsentTracks);
    /// <summary>Reconstruct ordinary nonmirrored primary TRS on the exact source-qualified
    /// reference basis for one independently qualified source. Relative track flag0x40 selects the
    /// proven reference concatenation; BodyRetarget enables its target/source height ratio.
    /// Owner selector0 never indexes a skeletal row. Any secondary/graph/additive/transition
    /// or unresolved primary/secondary/special-table contribution remains unavailable. This does not apply authored
    /// action offsets, native layer weights, or claim runtime selector count/world placement.</summary>
    /// <remarks>Caller retains the exact rig/reference/source leases and reserves bounded
    /// working/output metadata (at most 2MiB for 8192 primary nodes) before invocation.</remarks>
    public static SparseReferenceOverlay? ReconstructSparseReferenceOverlay(BoundCompactSelectorAudit audit,
        NativeSkeletonNodeArrayBindingDocument rig,NativeAnimationReferencePose reference,
        IReadOnlyList<SparseReferenceSource> sources,SourceRevision current,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(audit is null||rig is null||reference is null||sources is null||current is null||sources.Count is <1 or >2||
            audit.Revision!=current||rig.Revision!=current||reference.Revision!=current||
            audit.SkeletonIdentity!=rig.SkeletonIdentity||audit.NodeArrayIdentity!=rig.NodeArrayIdentity||
            reference.Identity!=rig.NodeArrayIdentity||rig.Entries.Count is <1 or >8192||
            reference.References.Count!=rig.Entries.Count||reference.Parents.Count!=rig.Entries.Count)return null;

        // Refuse unsupported sources before allocating/publishing any combined pose.
        foreach(var input in sources)
        {
            token.ThrowIfCancellationRequested();
            if(input is null||input.Source is null||input.Projection is null||input.Profile is not {MetadataQualified:true} profile||
                input.Source.SecondaryTrackCount!=0||input.Projection.Tracks is null||profile.HasStoredTransition||profile.HasAdditiveReference||
                profile.HasGraphReference||profile.EnableBlendMask!=0||profile.BlendToMotionGraph!=0||profile.Absolute!=0||
                input.Projection.Tracks.Any(r=>r is null||r.Status is SparseCompactTrackStatus.SpecialTableOnly or SparseCompactTrackStatus.Absent or SparseCompactTrackStatus.OutsideStoredSelectorBound))return null;
        }
        // Do not publish even a mathematically disjoint paired overlay yet. All current
        // unqualified secondary channels and native multi-layer initialization stay unavailable.
        if(sources.Count!=1)return null;
        int count=rig.Entries.Count;var matrices=new Matrix4x4[count];var replaced=new bool[count];
        var occupied=new HashSet<ushort>();var ratios=new List<float>(1);var owner=Matrix4x4.Identity;
        int absent=0;
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();var entry=rig.Entries[i];
            uint parent=entry.Node.StoredParent==uint.MaxValue?(uint)count:entry.Node.StoredParent;
            if(entry.Ordinal!=i||reference.Parents[i]!=parent)return null;
            matrices[i]=TransformMatrix(reference.References[i]);if(!Finite(matrices[i]))return null;
        }
        try
        {
            foreach(var input in sources)
            {
                token.ThrowIfCancellationRequested();var clip=input.Source.Samples;
                if(input.Profile.BodyRetarget==1&&clip.SourceHeight>0&&!reference.HasHeight)return null;
                float ratio=input.Profile.BodyRetarget==1?AnimationRetargeting.TranslationRatio(clip.SourceHeight,reference.Height):1f;
                ratios.Add(ratio);
                var sampled=SampleSparseCompactSource(input.Projection,input.Source,audit,rig,input.Profile,null,input.SourceSeconds,current,token);
                if(sampled is null||sampled.Count==0)return null;
                absent=checked(absent+input.Projection.Tracks.Count(r=>r.Status==SparseCompactTrackStatus.Absent));
                foreach(var item in sampled)
                {
                    token.ThrowIfCancellationRequested();ushort selector=item.TargetSelector;
                    if(selector>count||!occupied.Add(selector))return null; // no guessed precedence
                    bool relative=(clip.Tracks[item.Track].Flags&0x40)!=0;var value=item.SourceValue;
                    if(selector==0)
                    {
                        if(relative)return null;
                        owner=TransformMatrix(value);if(!Finite(owner))return null;continue;
                    }
                    int ordinal=selector-1;
                    if(relative)value=AnimationPoseComposition.Relative(value,reference.References[ordinal],ratio);
                    matrices[ordinal]=TransformMatrix(value);if(!Finite(matrices[ordinal]))return null;
                    replaced[ordinal]=true;
                }
            }
        }
        catch(InvalidDataException){return null;}
        token.ThrowIfCancellationRequested();
        return new(rig.SkeletonIdentity,rig.NodeArrayIdentity,current,Array.AsReadOnly(matrices),owner,
            Array.AsReadOnly(Enumerable.Range(0,count).Where(i=>replaced[i]).ToArray()),ratios.AsReadOnly(),absent);
    }
    // Explicit offline reference-overlay approximation. No native layer weights,
    // task precedence, world placement, or rendered destination are reproduced.
    public sealed record ExperimentalTimedSource(SparseCompactSourceProjection Projection,NativeInlineAnimationClipSession Source,
        MovieTimelineAction Action);
    public sealed record ExperimentalSourceReceipt(int ActionIndex,ResourceIdentity ClipIdentity,float SourceSeconds,float TranslationRatio);
    public sealed record ExperimentalAbsentTrack(int ActionIndex,ResourceIdentity ClipIdentity,uint Key);
    public sealed record ExperimentalReferenceOverlay(ResourceIdentity SkeletonIdentity,ResourceIdentity NodeArrayIdentity,
        SourceRevision Revision,ulong RoleKey,double TimelineSeconds,IReadOnlyList<Matrix4x4> LocalMatrices,Matrix4x4 OwnerLocal,
        ResourceIdentity? OwnerSource,IReadOnlyList<float> IndependentSecondaryValues,IReadOnlyList<int> ReplacedPrimaryOrdinals,
        IReadOnlyList<ushort> ReplacedScalarOrdinals,IReadOnlyList<ExperimentalSourceReceipt> Sources,IReadOnlyList<ExperimentalAbsentTrack> AbsentPrimaryTracks);
    private sealed record ExperimentalAdmission(ExperimentalTimedSource Input,float Seconds,float Ratio,
        IReadOnlyList<SparseSourceSample> Primary,NativeSecondaryAnimationProjection.Projection? Secondary,IReadOnlyList<float>? ScalarValues);
    /// <summary>Disjointness includes owner selector zero and the separate zero-based scalar
    /// namespace. No last-writer or priority fallback on a collision.</summary>
    public static bool AreExperimentalSelectorsDisjoint(IReadOnlyList<IReadOnlyList<ushort>> primary,
        IReadOnlyList<IReadOnlyList<ushort>> secondary,int primaryCount,int scalarCount,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(primary is null||secondary is null||primary.Count is <1 or >2||secondary.Count!=primary.Count||
            primaryCount is <1 or >8192||scalarCount is <0 or >8192)return false;
        return Check(primary,primaryCount+1)&&Check(secondary,scalarCount);
        bool Check(IReadOnlyList<IReadOnlyList<ushort>> lists,int bound)
        {
            var seen=new HashSet<ushort>();
            foreach(var list in lists)
            {
                token.ThrowIfCancellationRequested();
                if(list is null||list.Count>bound)return false;
                foreach(ushort selector in list)
                {token.ThrowIfCancellationRequested();if(selector>=bound||!seen.Add(selector))return false;}
            }
            return true;
        }
    }
    /// <summary>Opt-in offline reference-local pose and independent scalar target buffer at
    /// one exact stored timeline instant. Callers supply revalidated actions from one current
    /// list and retain exact rig/body/reference/source leases. NativeId, source revision/hash,
    /// timing, profile, compact selectors, source scalar decode and target table are checked.
    /// Exact absent primary keys are skipped only here, as the proven native sorted merge does;
    /// strict clip binding elsewhere remains unchanged. The closed terminal is a source sample
    /// proof, not a claim that the action remains active at the next runtime interval.
    /// This approximation uses the stored selector upper bounds and reference defaults,
    /// not runtime layer precedence, authored action offsets, world position or rendering.</summary>
    public static ExperimentalReferenceOverlay? ReconstructExperimentalReferenceOverlay(NativeSkeletonNodeArrayBindingDocument rig,
        NativeNodeArrayBodyDocument body,NativeAnimationReferencePose reference,IReadOnlyList<ExperimentalTimedSource> sources,
        double timelineSeconds,SourceRevision current,CancellationToken token=default)=>
        ReconstructCore(rig,body,reference,sources,timelineSeconds,current,false,token);

    // A distinct exact profile for an absolute body and one disjoint head mask.
    // Absolute changes the owner branch, not selector eligibility. Do not broaden
    // the experimental overlap API or admit any absent/special/skipped channels.
    internal static ExperimentalReferenceOverlay? ReconstructAbsoluteMask(NativeSkeletonNodeArrayBindingDocument rig,
        NativeNodeArrayBodyDocument body,NativeAnimationReferencePose reference,ExperimentalTimedSource primary,
        ExperimentalTimedSource mask,double timelineSeconds,SourceRevision current,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(CinematicOwnerTiming.From(primary.Action) is not {Absolute:true}||
            CinematicOwnerTiming.MaskTiming(mask.Action)==null||primary.Source.Identity==mask.Source.Identity||
            primary.Source.SecondaryTrackCount!=0||primary.Projection.Tracks.Count(t=>t.TargetSelector==0)!=1||
            mask.Projection.Tracks.Any(t=>t.TargetSelector==0)||
            primary.Projection.Tracks.Concat(mask.Projection.Tracks).Any(t=>t.Status!=SparseCompactTrackStatus.Eligible)||
            primary.Action.PhysicalTiming.EndSeconds<=timelineSeconds||mask.Action.PhysicalTiming.EndSeconds<=timelineSeconds)return null;
        var result=ReconstructCore(rig,body,reference,[primary,mask],timelineSeconds,current,true,token);
        return result!=null&&result.OwnerSource==primary.Source.Identity&&result.AbsentPrimaryTracks.Count==0&&
            result.ReplacedScalarOrdinals.Count==mask.Source.SecondaryTrackCount&&
            result.ReplacedPrimaryOrdinals.Count+1==primary.Projection.Tracks.Count+mask.Projection.Tracks.Count?result:null;
    }

    private static ExperimentalReferenceOverlay? ReconstructCore(NativeSkeletonNodeArrayBindingDocument rig,
        NativeNodeArrayBodyDocument body,NativeAnimationReferencePose reference,IReadOnlyList<ExperimentalTimedSource> sources,
        double timelineSeconds,SourceRevision current,bool absoluteBody,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(rig is null||body is null||reference is null||sources is null||current is null||sources.Count is <1 or >2||
            !double.IsFinite(timelineSeconds)||rig.Revision!=current||body.Revision!=current||reference.Revision!=current||
            body.Identity!=rig.NodeArrayIdentity||reference.Identity!=rig.NodeArrayIdentity||rig.Entries.Count is <1 or >8192||
            reference.References.Count!=rig.Entries.Count||reference.Parents.Count!=rig.Entries.Count)return null;
        var audit=AuditBoundCompactSelectors(rig,body,current,token);
        var scalarTarget=NativeSecondaryAnimationProjection.AuditBoundTarget(rig,body,current,token);
        if(audit is null||scalarTarget is null)return null;
        ulong role=0;var actionIndices=new HashSet<int>();var admitted=new List<ExperimentalAdmission>(sources.Count);
        var omitted=new List<ExperimentalAbsentTrack>();
        try
        {
            foreach(var input in sources)
            {
                token.ThrowIfCancellationRequested();
                if(input is null||input.Source is null||input.Projection is null||input.Action is not {} action||
                    action.StoredAliasKeys?.Primary is not ulong key||key==0||role!=0&&role!=key||!actionIndices.Add(action.Index)||
                    action.AnimationReference is not {Type:2033} clipRef||clipRef.Id!=input.Source.NativeId||
                    action.AnimationPlaybackProfile is not {MetadataQualified:true} profile||
                    (profile.Absolute!=0&&(!absoluteBody||!ReferenceEquals(input,sources[0])))||profile.HasStoredTransition||profile.HasAdditiveReference||profile.HasGraphReference||
                    profile.EnableBlendMask!=0||profile.BlendToMotionGraph!=0||profile.Mirror!=0||profile.DisableEyes!=0||
                    profile.ResetToStartAtEnd!=0||profile.AttachAtStart!=0||profile.DetachAtStart!=0||profile.AttachAtEnd!=0||profile.DetachAtEnd!=0||
                    input.Projection.Tracks is null||input.Projection.Tracks.Any(r=>r is null||r.Status is SparseCompactTrackStatus.SpecialTableOnly or SparseCompactTrackStatus.OutsideStoredSelectorBound))
                    return null;
                role=key;
                var samples=input.Source.Samples;var segment=AuthoredCinematicSegmentSpec.FromAction(action)?.Bind(samples.Timing);
                if(segment is null||timelineSeconds<segment.TimelineStart||timelineSeconds>segment.TimelineEnd)return null;
                float seconds=segment.SourceSeconds(timelineSeconds-segment.TimelineStart);
                if(profile.BodyRetarget==1&&samples.SourceHeight>0&&!reference.HasHeight)return null;
                float ratio=profile.BodyRetarget==1?AnimationRetargeting.TranslationRatio(samples.SourceHeight,reference.Height):1;
                var primary=SampleSparseCompactSource(input.Projection,input.Source,audit,rig,profile,null,seconds,current,token);
                if(primary is null||primary.Count==0)return null;
                foreach(var row in input.Projection.Tracks)
                    if(row.Status==SparseCompactTrackStatus.Absent)omitted.Add(new(action.Index,input.Source.Identity,row.Key));
                NativeSecondaryAnimationProjection.Projection? scalar=null;IReadOnlyList<float>? scalarValues=null;
                if(input.Source.SecondaryTrackCount!=0)
                {
                    var mask=CinematicIntervalSweep.ProjectCompactMaskEligibility(profile,rig.Entries.Select(e=>
                        new CinematicIntervalSweep.MaskRigJoint(e.Descriptor.Key,e.Node.StoredParent)).ToArray(),token);
                    if(mask is null)return null;
                    scalar=NativeSecondaryAnimationProjection.Project(scalarTarget,rig,input.Source,mask,current,token);
                    if(scalar is null||scalar.Tracks.Any(t=>t.Status==NativeSecondaryAnimationProjection.TrackStatus.Absent))return null;
                    scalarValues=NativeSecondaryAnimationProjection.Sample(scalar,scalarTarget,rig,input.Source,mask,seconds,current,token);
                    if(scalarValues is null)return null;
                }
                admitted.Add(new(input,seconds,ratio,primary,scalar,scalarValues));
            }
            if(!AreExperimentalSelectorsDisjoint(admitted.Select(a=>(IReadOnlyList<ushort>)a.Primary.Select(t=>t.TargetSelector).ToArray()).ToArray(),
                admitted.Select(a=>(IReadOnlyList<ushort>)(a.Secondary?.Tracks.Where(t=>t.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible)
                    .Select(t=>t.ScalarOrdinal!.Value).ToArray()??[])).ToArray(),rig.Entries.Count,scalarTarget.StoredScalarCount,token))return null;
            int count=rig.Entries.Count;var matrices=new Matrix4x4[count];var replaced=new bool[count];
            var scalarState=new float[scalarTarget.StoredScalarCount];var scalarReplaced=new bool[scalarState.Length];
            foreach(var row in scalarTarget.Rows)scalarState[row.ScalarOrdinal]=row.StoredDefault;
            for(int i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();var entry=rig.Entries[i];uint parent=entry.Node.StoredParent==uint.MaxValue?(uint)count:entry.Node.StoredParent;
                if(entry.Ordinal!=i||reference.Parents[i]!=parent)return null;
                matrices[i]=TransformMatrix(reference.References[i]);if(!Finite(matrices[i]))return null;
            }
            Matrix4x4 owner=Matrix4x4.Identity;ResourceIdentity? ownerSource=null;
            foreach(var input in admitted)
            {
                token.ThrowIfCancellationRequested();var samples=input.Input.Source.Samples;
                foreach(var item in input.Primary)
                {
                    token.ThrowIfCancellationRequested();ushort selector=item.TargetSelector;bool relative=(samples.Tracks[item.Track].Flags&0x40)!=0;
                    var value=item.SourceValue;
                    if(selector==0)
                    {
                        if(relative)return null;owner=TransformMatrix(value);if(!Finite(owner))return null;ownerSource=input.Input.Source.Identity;continue;
                    }
                    int ordinal=selector-1;
                    if(relative)value=AnimationPoseComposition.Relative(value,reference.References[ordinal],input.Ratio);
                    matrices[ordinal]=TransformMatrix(value);if(!Finite(matrices[ordinal]))return null;replaced[ordinal]=true;
                }
                if(input.Secondary is not null)
                    foreach(var track in input.Secondary.Tracks)
                    {
                        token.ThrowIfCancellationRequested();if(track.Status!=NativeSecondaryAnimationProjection.TrackStatus.Eligible)continue;
                        ushort ordinal=track.ScalarOrdinal!.Value;float value=input.ScalarValues![ordinal];
                        if(!float.IsFinite(value))return null;scalarState[ordinal]=value;scalarReplaced[ordinal]=true;
                    }
            }
            token.ThrowIfCancellationRequested();
            return new(rig.SkeletonIdentity,rig.NodeArrayIdentity,current,role,timelineSeconds,Array.AsReadOnly(matrices),owner,ownerSource,
                Array.AsReadOnly(scalarState),Array.AsReadOnly(Enumerable.Range(0,count).Where(i=>replaced[i]).ToArray()),
                Array.AsReadOnly(Enumerable.Range(0,scalarState.Length).Where(i=>scalarReplaced[i]).Select(i=>(ushort)i).ToArray()),
                Array.AsReadOnly(admitted.OrderBy(a=>a.Input.Action.Index).Select(a=>new ExperimentalSourceReceipt(a.Input.Action.Index,a.Input.Source.Identity,a.Seconds,a.Ratio)).ToArray()),
                Array.AsReadOnly(omitted.OrderBy(a=>a.ActionIndex).ThenBy(a=>a.Key).ToArray()));
        }
        catch(InvalidDataException){return null;}
    }
    private static Matrix4x4 TransformMatrix(AnimationTransformSample value)=>
        Matrix4x4.CreateScale(value.Scale.X,value.Scale.Y,value.Scale.Z)*
        Matrix4x4.CreateFromQuaternion(new(value.Rotation.X,value.Rotation.Y,value.Rotation.Z,value.Rotation.W))*
        Matrix4x4.CreateTranslation(value.Translation.X,value.Translation.Y,value.Translation.Z);
    private static StoredChannel MeasureRawChanging(AnimationWideSamples samples,int track,CancellationToken token)
    {
        var initial=samples.RawSample(0,track);StoredChannel changing=StoredChannel.None;
        for(int frame=1;frame<samples.Timing.Count;frame++)
        {
            if((frame&255)==0)token.ThrowIfCancellationRequested();
            var next=samples.RawSample(frame,track);
            if(next.Rotation!=initial.Rotation&&next.Rotation!=-initial.Rotation)changing|=StoredChannel.Rotation;
            if(next.Translation.X!=initial.Translation.X||next.Translation.Y!=initial.Translation.Y||next.Translation.Z!=initial.Translation.Z)changing|=StoredChannel.Translation;
            if(next.Scale.X!=initial.Scale.X||next.Scale.Y!=initial.Scale.Y||next.Scale.Z!=initial.Scale.Z)changing|=StoredChannel.Scale;
            if(changing==StoredChannel.All)break;
        }
        return changing;
    }
    public AnimationVersion14Timing Timing => clip.Timing;
    public float TranslationScale => translationScale;
    // The mixed absolute profile uses the typed selector zero only. Retail
    // PC ecf52321, 0x1403F386B..3894: source-height retargeting is conditional
    // on 0x40. It still applies normally to relative child tracks.
    internal bool HasAbsoluteOwner=>rootTrack==0&&clip.Tracks[0] is
        {Key:0,StoredIndex:0,ConstantIndex:1,Flags:0x10 or 0x13};

    internal bool HasRigidOwnerSample(float seconds)
    {
        if(rootTrack!=0||referencePose is not {HasHeight:true,Height:>0}||clip.SourceHeight<=0)return false;
        var owner=clip.Sample(seconds,rootTrack);
        return owner.Scale is {X:1,Y:1,Z:1} && MathF.Abs(owner.Rotation.LengthSquared()-1)<.00001f;
    }

    /// <summary>
    /// Proves an owner-only clip from its complete, already decoded native samples.
    /// The result is the exact source-time witness of nonconstant owner motion;
    /// any varying bound local track (even tiny quantization differences) rejects
    /// the automatic preference. No actor names, rig sizes or sparse pose guesses.
    /// </summary>
    public float? FindOwnerOnlyMotionWitness(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (rootTrack < 0 || (clip.Tracks[rootTrack].Flags & 0x0B) == 0) return null;
        var timing=clip.Timing;
        if (timing.Count < 2 || (long)timing.Count*clip.Tracks.Count > AnimationWideSamples.MaximumSamples)
            return null;
        // Disprove a stationary owner cheaply before considering local tracks.
        var rootStart=clip.RawSample(0,rootTrack);Matrix4x4 firstRoot;
        try{firstRoot=RootLocalAt(0);}catch(InvalidDataException){return null;}
        float? witness=null;
        for(int frame=1;frame<timing.Count;frame++)
        {
            if((frame&255)==0)token.ThrowIfCancellationRequested();
            if(SamePoseSample(rootStart,clip.RawSample(frame,rootTrack)))continue;
            float seconds=Math.Min(timing.Duration,(float)(frame*(double)timing.Period));
            if(seconds>0)
            {
                try{if(OwnerMatrixChanged(firstRoot,RootLocalAt(seconds))){witness=seconds;break;}}
                catch(InvalidDataException){return null;}
            }
        }
        if(witness is null)return null;
        // Constant raw local TRS and a fixed reference/relative composition imply
        // constant local source transforms. q and -q are the same orientation;
        // unused fourth translation/scale components do not enter the pose matrix.
        foreach (var binding in Tracks)
        {
            token.ThrowIfCancellationRequested();
            var first=clip.RawSample(0,binding.TrackOrdinal);
            for(int frame=1;frame<timing.Count;frame++)
            {
                if((frame&255)==0)token.ThrowIfCancellationRequested();
                if(!SamePoseSample(first,clip.RawSample(frame,binding.TrackOrdinal)))return null;
            }
        }
        token.ThrowIfCancellationRequested();
        return witness;
    }
    private static bool SamePoseSample(AnimationTransformSample a,AnimationTransformSample b)=>
        (a.Rotation==b.Rotation||a.Rotation==-b.Rotation)&&
        a.Translation.X==b.Translation.X&&a.Translation.Y==b.Translation.Y&&a.Translation.Z==b.Translation.Z&&
        a.Scale.X==b.Scale.X&&a.Scale.Y==b.Scale.Y&&a.Scale.Z==b.Scale.Z;

    // A conservative minimum excludes mere float reconstruction roundoff; any
    // uncertain profile keeps the ordinary in-place default.
    private static bool OwnerMatrixChanged(Matrix4x4 a,Matrix4x4 b)=>
        Different(a.M11,b.M11)||Different(a.M12,b.M12)||Different(a.M13,b.M13)||
        Different(a.M21,b.M21)||Different(a.M22,b.M22)||Different(a.M23,b.M23)||
        Different(a.M31,b.M31)||Different(a.M32,b.M32)||Different(a.M33,b.M33)||
        Different(a.M41,b.M41)||Different(a.M42,b.M42)||Different(a.M43,b.M43);
    private static bool Different(float a,float b)=>MathF.Abs(a-b)>0.000001f;
    public Matrix4x4 RootLocalAt(float seconds)
    {
        if (rootTrack < 0) return Matrix4x4.Identity;
        var value = clip.Sample(seconds, rootTrack);
        var root = Matrix4x4.CreateScale(value.Scale.X, value.Scale.Y, value.Scale.Z) *
            Matrix4x4.CreateFromQuaternion(new(value.Rotation.X, value.Rotation.Y, value.Rotation.Z, value.Rotation.W)) *
            Matrix4x4.CreateTranslation(value.Translation.X, value.Translation.Y, value.Translation.Z);
        if (!Finite(root)) throw new InvalidDataException("AnimationRootPoseNonfinite");
        return root;
    }

    public Matrix4x4[] LocalPose(float seconds)
    {
        var locals = new Matrix4x4[rig.MatrixCount];
        foreach (var entry in rig.Entries)
        {
            var q = entry.Node.Components.QuaternionXyzw();
            var t = entry.Node.Components.Translation(); var scale = entry.Node.Components.BasisScale();
            var reference = referencePose?.References[entry.Ordinal] ??
                new AnimationTransformSample(new(q.X, q.Y, q.Z, q.W), new(t, 0), new(scale, 1));
            q = new(reference.Rotation.X, reference.Rotation.Y, reference.Rotation.Z, reference.Rotation.W);
            t = new(reference.Translation.X, reference.Translation.Y, reference.Translation.Z);
            scale = new(reference.Scale.X, reference.Scale.Y, reference.Scale.Z);
            if (tracksByNode.TryGetValue(entry.Ordinal, out var track))
            {
                var value = clip.Sample(seconds, track);
                if ((clip.Tracks[track].Flags & 0x40) != 0)
                    value = AnimationPoseComposition.Relative(value, reference, translationScale);
                q = new(value.Rotation.X, value.Rotation.Y, value.Rotation.Z, value.Rotation.W);
                t = new(value.Translation.X, value.Translation.Y, value.Translation.Z);
                scale = new(value.Scale.X, value.Scale.Y, value.Scale.Z);
            }
            var local = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(t);
            if (!Finite(local)) throw new InvalidDataException("AnimationPoseNonfinite");
            locals[entry.Ordinal] = local;
        }
        return locals;
    }

    public Matrix4x4[] GlobalPose(float seconds, bool inPlace, CancellationToken token = default)
    {
        var locals = LocalPose(seconds); var globals = new Matrix4x4[locals.Length]; var done = new bool[locals.Length];
        var root = inPlace ? Matrix4x4.Identity : RootLocalAt(seconds);
        var path = new Stack<int>();
        for (int ordinal = 0; ordinal < globals.Length; ordinal++)
        {
            token.ThrowIfCancellationRequested(); int current = ordinal; var visited = new HashSet<int>();
            while (current >= 0 && !done[current])
            {
                if (!visited.Add(current)) throw new InvalidDataException("AnimationRigHierarchyCycle");
                path.Push(current); var parent = rig.Entries[current].Node.StoredParent;
                current = parent == uint.MaxValue ? -1 : checked((int)parent);
            }
            while (path.TryPop(out current))
            {
                var parent = rig.Entries[current].Node.StoredParent;
                globals[current] = locals[current] * (parent == uint.MaxValue ? root : globals[(int)parent]); done[current] = true;
            }
        }
        return globals;
    }
    private static bool Finite(Matrix4x4 m) => float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
}
