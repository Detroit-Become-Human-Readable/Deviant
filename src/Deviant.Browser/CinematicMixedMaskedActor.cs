using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Timed=Deviant.Browser.NativeAnimationRigBinding.ExperimentalTimedSource;

namespace Deviant.Browser;

/// <summary>Provenance for the additional skeletal layer. Scalar values are checked
/// in their own namespace and never treated as joints or rendered morphs.</summary>
public sealed record CinematicMixedMaskFrame(int ActionIndex,ResourceIdentity Clip,float SourceSeconds,
    int PrimarySelectors,int SecondarySelectors);

internal sealed record CinematicMixedMaskSource(MovieTimelineAction Body,IReadOnlyList<MovieTimelineAction> Masks)
{
    // Called after the normal pair's full-list digest and action membership check.
    // Never resolve overlap by action index, display order or last-writer wins.
    internal static CinematicMixedMaskSource Read(CinematicMixedPreviewGroupPlan plan,byte[] script,CancellationToken token)
    {
        var second=plan.SecondActor!;
        var entry=plan.Entry;
        var doc=new MovieTimelineReader().DecodePrefix(4288,script,entry.ListStart,entry.ListEnd,token);
        if(!doc.Complete||doc.ListEnd!=entry.ListEnd||doc.ListSha256!=entry.ListSha256||
            second.MaskActions.Count is <1 or >8||!plan.AbsoluteCandidate)
            throw new InvalidDataException("Incomplete masked character source.");
        MovieTimelineAction Checked(CinematicCutsceneActionClock clock)
        {
            token.ThrowIfCancellationRequested();
            var row=clock.ExactRow!;var action=doc.Actions[clock.ActionIndex];
            if(!entry.ExactIndexedAnimations.Any(r=>ReferenceEquals(r,row))||row.Script!=entry.Script||
                row.ScriptSha256!=entry.ScriptSha256||row.Keys!=action.StoredAliasKeys||
                row.Keys.Primary!=second.Clock.RoleKey||row.PrimaryRole!=second.Clock.ExactRow!.PrimaryRole||
                action.AnimationReference!=row.RawClip||action.StartOffset!=row.ActionStart||action.EndOffset!=row.ActionEnd||
                action.EncodedAction.Length>65536||Convert.ToHexStringLower(SHA256.HashData(action.EncodedAction.Span))!=row.ActionSha256||
                action.PhysicalTiming.StartSeconds!=clock.Start||action.PhysicalTiming.EndSeconds!=clock.End)
                throw new InvalidDataException("The masked action no longer matches its exact script occurrence.");
            return action with{EncodedAction=action.EncodedAction.ToArray()};
        }
        var primary=Checked(second.Clock);
        var timing=CinematicOwnerTiming.From(primary);
        if(timing is not {Absolute:true}||timing!=plan.Actor.ExactRow!.OwnerTiming||timing!=second.Clock.ExactRow!.OwnerTiming||
            timing.Segment.Clock.StartSeconds!=plan.Start||timing.Segment.Clock.EndSeconds!=plan.End)
            throw new InvalidDataException("Masked character body clock changed.");
        var masks=new List<MovieTimelineAction>();double cursor=plan.Start;
        foreach(var clock in second.MaskActions)
        {
            var mask=Checked(clock);
            if(CinematicOwnerTiming.MaskTiming(mask) is not {} spec||spec!=clock.ExactRow!.MaskTiming||
                clock.Start!=cursor||clock.End is not double end||end<=cursor||end>plan.End||
                clock.ExactRow.Clip!=second.MaskActions[0].ExactRow!.Clip||
                clock.ExactRow.RawClip!=second.MaskActions[0].ExactRow!.RawClip)
                throw new InvalidDataException("Masked action partition changed.");
            masks.Add(mask);cursor=end;
        }
        var active=doc.Actions.Where(a=>a.StoredAliasKeys?.Primary==second.Clock.RoleKey&&
            a.PhysicalTiming.StartSeconds<plan.End&&a.PhysicalTiming.EndSeconds>plan.Start);
        if(cursor!=plan.End||!active.Select(a=>a.Index).Order().SequenceEqual(masks.Select(a=>a.Index).Append(primary.Index).Order()))
            throw new InvalidDataException("Incomplete or competing masked actions.");
        return new(primary,masks.AsReadOnly());
    }
}

public sealed partial class CompatibleArchiveClipSession
{
    internal Func<double,float,CancellationToken,CinematicMixedActorFrame> PrepareMaskedActor(
        CinematicMixedActorPlan plan,CinematicMixedMaskSource proof,NativeInlineAnimationClipSession layer,CancellationToken token)
    {
        EnsureUnchanged();layer.EnsureUnchanged();
        var primary=ExactInlineSource??throw new InvalidDataException("Missing body source.");
        var rig=rigLease.Binding??throw new InvalidDataException("Missing character rig.");
        var body=rigLease.NodeArray??throw new InvalidDataException("Missing character reference.");
        if(!Binding.HasAbsoluteOwner||primary.Identity!=plan.Clock.ExactRow!.Clip||
            layer.Identity!=plan.MaskActions[0].ExactRow!.Clip||rig.SkeletonIdentity!=plan.Binding.Skeleton||
            body.Identity!=plan.Binding.NodeArray||Skin.Skeleton.Skins.Count!=Skin.Geometry.Value!.Primitives.Count)
            throw new InvalidDataException("The character needs a complete skin and exact absolute body owner.");
        var revision=Binding.Revision;
        var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,revision,token)
            ??throw new InvalidDataException("Masked character selectors unavailable.");
        Timed Prepare(NativeInlineAnimationClipSession source,MovieTimelineAction action)
        {
            var projection=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,source,action.AnimationPlaybackProfile,revision,token);
            if(projection==null||projection.EligibleTracks!=source.Samples.Tracks.Count||
                AuthoredCinematicSegmentSpec.FromAction(action)?.Bind(source.Samples.Timing)==null)
                throw new InvalidDataException("Incomplete source selectors or trim on the additional character.");
            return new(projection,source,action);
        }
        var main=Prepare(primary,proof.Body);
        var masks=proof.Masks.Select(action=>Prepare(layer,action)).ToDictionary(m=>m.Action.Index);
        return (timeline,seconds,ct)=>
        {
            ct.ThrowIfCancellationRequested();EnsureUnchanged();layer.EnsureUnchanged();
            var clock=plan.ActiveMask(timeline)??throw new InvalidDataException("No unique active mask.");
            var mask=masks[clock.ActionIndex];
            using var scratch=budget.Reserve(checked((1L<<20)+body.Nodes.Count*4096L),"masked character projection");
            var pose=NativeAnimationRigBinding.ReconstructAbsoluteMask(rig,body,reference,main,mask,timeline,revision,ct);
            if(pose==null||pose.RoleKey!=plan.Clock.RoleKey||pose.OwnerLocal!=Binding.RootLocalAt(seconds)||
                pose.Sources.Single(s=>s.ClipIdentity==primary.Identity).SourceSeconds!=seconds)
                throw new InvalidDataException("The mask conflicts with body channels or the exact owner sample.");
            var receipt=pose.Sources.Single(s=>s.ClipIdentity==layer.Identity);
            var details=new CinematicMixedMaskFrame(receipt.ActionIndex,receipt.ClipIdentity,receipt.SourceSeconds,
                mask.Projection.EligibleTracks,pose.ReplacedScalarOrdinals.Count);
            var frame=CreateExperimentalFrame(pose,ct,inPlace:true);
            return new(plan,seconds,frame){Mask=details};
        };
    }
}
