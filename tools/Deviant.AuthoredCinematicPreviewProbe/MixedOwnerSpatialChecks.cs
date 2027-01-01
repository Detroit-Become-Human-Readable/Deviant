using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Animation;
using Deviant.Formats.Scenes;

// Compare the bound root and all rendered vertices with independently re-opened
// primary owner channels. Distances are diagnostic only; they cannot establish
// an attachment or substitute for a typed action and profile check.
internal static class MixedOwnerSpatialChecks
{
    private static void Require(bool ok,string reason){if(!ok)throw new InvalidDataException(reason);}
    public static async Task VerifyAsync(ArchiveSnapshot source,CinematicMixedPreviewGroupSession group,
        IReadOnlyList<CinematicMixedPreviewGroupFrame> frames,AssetMemoryBudget budget,CancellationToken token)
    {
        var plan=group.Plan;var actorRow=plan.Actor.ExactRow!;var propRow=plan.Items.Single().Item.ExactRow!;
        var receipt=typeof(CinematicMixedPreviewGroupSession).GetField("placement",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(group)!;
        var character=(CinematicSequenceSession.Actor)receipt.GetType().GetProperty("Actor")!.GetValue(receipt)!;
        var item=((NativeRigidItemAnimationSession[])receipt.GetType().GetProperty("Items")!.GetValue(receipt)!).Single();
        var binding=character.Clip.Binding;
        using var lease=ArchiveSourceSession.Acquire(source,budget.Reserve);
        using var rawActor=await NativeInlineAnimationClipSession.OpenAsync(source,actorRow.Clip!,actorRow.RawClip.Id,budget,
            character.Clip.Selector.InlineSha256,token);
        using var rawItem=await NativeInlineAnimationClipSession.OpenAsync(source,propRow.Clip!,propRow.RawClip.Id,budget,
            plan.Items[0].ItemLink.Tracks.ClipSha256,token);
        var actor=rawActor.Samples;var prop=rawItem.Samples;
        Require(rawActor.Revision==plan.Entry.Revision&&rawItem.Revision==plan.Entry.Revision&&
            actor.Tracks[0].Key==0&&prop.Tracks is [{Key:0}]&&item.OwnerOnly&&character.Request.SourceRig==plan.ActorBinding.Skeleton,
            "foreign owner source or rig");
        using var scratch=budget.Reserve(4L<<20,"independent source-root proof");
        var results=new List<object>();float peak=0,propPeak=0;long vertices=0;
        int count=0;
        int sampled=0;
        if(plan.AbsoluteCandidate)
        {
            Require(actor.Tracks[0] is {StoredIndex:0,ConstantIndex:1,Flags:0x10 or 0x13}&&
                prop.Tracks[0] is {StoredIndex:0,ConstantIndex:1,Flags:0x14 or 0x17}&&prop.SourceHeight==0&&
                actor.SourceHeight>0&&actor.Timing==prop.Timing,"different absolute profiles or native clocks");
            for(int i=0;i<actor.Timing.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                float at=i*actor.Timing.Period;
                var va=actor.Sample(at,0);var vi=prop.Sample(at,0);
                Require(va.Scale is {X:1,Y:1,Z:1}&&vi.Scale is {X:1,Y:1,Z:1}&&
                    MathF.Abs(va.Rotation.LengthSquared()-1)<.00001f&&MathF.Abs(vi.Rotation.LengthSquared()-1)<.00001f&&
                    binding.RootLocalAt(at).Translation==new Vector3(va.Translation.X,va.Translation.Y,va.Translation.Z)&&
                    item.WorldPose(at,token)[0].Translation==new Vector3(vi.Translation.X,vi.Translation.Y,vi.Translation.Z),
                    "unexpected height adjustment or non-rigid root");
                sampled++;
            }
        }
        CinematicMixedStoredLayout? start=null;
        Require(plan.AbsoluteCandidate==actorRow.OwnerTiming!.Absolute,"owner profile disagreement");
        if(plan.AbsoluteCandidate)
        {
            try{_=await group.GetStoredLayoutAsync(frames[0],new CancellationToken(true));throw new Exception("cancel ignored");}
            catch(OperationCanceledException){}
        }
        var additional=(CinematicSequenceSession.Actor?)receipt.GetType().GetProperty("Second")!.GetValue(receipt);
        int affected=0;float maxDisplacement=0;
        foreach(var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            var seconds=frame.ActorSourceSeconds;
            var rawA=actor.Sample(seconds,0);var rawP=prop.Sample(frame.Items[0].SourceSeconds,0);
            static Quaternion Q(AnimationTransformSample v)=>new(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W);
            static Vector3 T(AnimationTransformSample v)=>new(v.Translation.X,v.Translation.Y,v.Translation.Z);
            static Vector3 S(AnimationTransformSample v)=>new(v.Scale.X,v.Scale.Y,v.Scale.Z);
            static Vector3 Apply(Vector3 p,AnimationTransformSample v)=>Vector3.Transform(p*S(v),Q(v))+T(v);
            var a=binding.RootLocalAt(seconds);var p=item.WorldPose(seconds,token)[0];
            var layout=plan.AbsoluteCandidate?await group.GetStoredLayoutAsync(frame,token):null;
            if(layout!=null)
            {
                Require(layout.UsesAbsoluteOwners&&layout.AddressId==0&&layout.Address.IsIdentity&&layout.Collection==null&&
                    layout.Group==null&&layout.AddressSource==plan.Entry.Script&&(layout.SecondActorFromInPlace==null)==(additional==null)&&
                    layout.ActorFromInPlace==a&&layout.ItemOwners.Single()==p&&layout.TimelineSeconds==frame.TimelineSeconds,
                    "extra transform or foreign source on absolute roots");
                if(start!=null&&frame.TimelineSeconds==plan.Start)
                    Require(start.ActorFromInPlace==layout.ActorFromInPlace&&start.ItemOwners.SequenceEqual(layout.ItemOwners),
                        "absolute roots disagree on reverse seek");
                if(additional!=null)
                {
                    var extra=frame.SecondActor!;
                    Require(layout.SecondActorFromInPlace==additional.Clip.Binding.RootLocalAt(extra.SourceSeconds)&&
                        extra.Mask!=null,"additional actor lost its own root or mask");
                    using var unmasked=additional.Clip.CreateFrame(extra.SourceSeconds,true,token);
                    foreach(var (key,part) in extra.Pose.Primitives)
                        foreach(var (x,y) in part.Positions.Zip(unmasked.Primitives[key].Positions))
                        {
                            var displacement=Vector3.Distance(x,y);
                            if(displacement>.00001f)affected++;
                            maxDisplacement=Math.Max(maxDisplacement,displacement);
                        }
                }
                start??=layout;
            }
            Require(a.Translation==T(rawA)&&p.Translation==T(rawP)&&S(rawA)==Vector3.One&&S(rawP)==Vector3.One,
                "root position or scale mismatch");
            foreach(var v in new[]{Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ})
                Require(Vector3.Distance(Vector3.Transform(v,a),Apply(v,rawA))<.0001f&&
                    Vector3.Distance(Vector3.Transform(v,p),Apply(v,rawP))<.0001f,"owner rotation differs");
            using var world=character.Clip.CreateFrame(seconds,false,token);
            float closest=float.PositiveInfinity;
            foreach(var (key,part) in frame.ActorPose.Primitives)
            {
                var expected=world.Primitives[key];
                Require(part.Positions.Count==expected.Positions.Count,"actor vertex count changed");
                for(int i=0;i<part.Positions.Count;i++)
                {
                    if((i&1023)==0)token.ThrowIfCancellationRequested();
                    var v=Apply(part.Positions[i],rawA);
                    closest=Math.Min(closest,Vector3.Distance(v,p.Translation));
                    peak=Math.Max(peak,Vector3.Distance(v,expected.Positions[i]));
                    vertices++;
                }
            }
            var geometry=item.Geometry;
            var rest=new Dictionary<string,Matrix4x4>();
            foreach(var node in geometry.Nodes)
            {
                var local=Matrix4x4.Identity;
                if(node.ParentKey is {} parent)
                {
                    Require(SceneTransformMath.TryRead(node.Transform!,out local),"no static child pose");
                    local*=rest[parent];
                }
                rest.Add(node.Key,local);
                foreach(var key in node.PrimitiveKeys)
                {
                    var mesh=geometry.Primitives.Single(part=>part.Key==key);
                    var actual=frame.Items[0].PrimitiveTransforms[key];
                    if(layout!=null)Require(layout.FromRigidHierarchy(actual)==actual,"doubled item transform");
                    foreach(var v in mesh.Positions)
                        propPeak=Math.Max(propPeak,Vector3.Distance(Vector3.Transform(v,actual),Apply(Vector3.Transform(v,local),rawP)));
                }
            }
            count++;
            results.Add(new{seconds,Actor=T(rawA).ToString(),Item=T(rawP).ToString(),RootDistance=Vector3.Distance(a.Translation,p.Translation),
                ClosestActorVertex=closest,ActorDet=a.GetDeterminant(),ItemDet=p.GetDeterminant()});
        }
        Require(additional==null||affected>0&&float.IsFinite(maxDisplacement),"masked actor produced no independently changing geometry");
        Require(vertices>0&&peak<.0002f&&propPeak<.0002f,"independent pose disagreement");
        lease.Session.EnsureCurrent();group.EnsureCurrent();token.ThrowIfCancellationRequested();
        Console.WriteLine("SPATIAL "+JsonSerializer.Serialize(new{Script=plan.Entry.Script.Ordinal,plan.Entry.ListStart,
            Actor=actorRow.RawClip.Id,Item=propRow.RawClip.Id,Absolute=actorRow.OwnerTiming?.Absolute,
            SourceHeight=actor.SourceHeight,binding.TranslationScale,SkinCount=character.Clip.Skin.Skeleton.Skins.Count,
            Rendered=frames[0].ActorPose.Primitives.Count,ItemHeight=prop.SourceHeight,ActorHash=rawActor.Extent.PayloadSha256,
            ItemHash=rawItem.Extent.PayloadSha256,sampled,count,vertices,peak,propPeak,affected,maxDisplacement,results}));
    }
}
