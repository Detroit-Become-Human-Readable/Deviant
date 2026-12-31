using System.IO;
using System.Numerics;
using System.Reflection;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Narrative;
using Input=Deviant.Browser.CinematicRigLayout.Input;
using Slot=Deviant.Browser.CinematicSequenceSession.SlotFrame;

partial class Program
{
    // Reuse the exact LOD0 bindings already loaded by --actor-materials, under its read and time caps.
    static async Task CheckAbsolutePlacementAsync(ArchiveSnapshot source,ArchiveSourceSession pin,
        Dictionary<uint,(CharacterModelBindingResult Binding,CutscenePreviewActor Actor)> bound,
        AssetMemoryBudget budget,CancellationToken token)
    {
        await Check(304451,36965,"b524d188cd93440da1259464831cf9a896afdff93fd00cb8ef8416aa41335cf1",
            [(688,304461,"15bd5d92fba5e9965ef7e9731e007803e3628f55cce2ddff0b5c337edc1f8075"),
             (356,304463,"e821bce4d6cc599ff5987933962d282073450051ef01ce33b611502b360d919e")]);
        await Check(304527,15968,"54c765e70e9ed74f900f99a3b9558b1b01852486ccdbdd79894f0fee191a27c4",
            [(688,304566,"8d31ec7ca4f6d01aa025b875f078c0058ee4f3b455d2e019fbedf8a52f7579dd"),
             (356,304564,"0cae5030d87a8f556c0cd66d6d54bb89265b3fbf5f953682a08dd2f1b535ef52")]);
        await Check(304451,16728,"954dadc531359b9c58e68871d549ef77c0652ab2619c5deeecd29574c9cdc394",
            [(688,304493,"709977056a33ddf6f9c98ce7379584d45945a184b1dde7eeb75ddc87aea7f9fd"),
             (356,304495,"8ecd63ecdb5ca3d0db8c27454790e666c79227fd3860d0ca627752257565615e"),
             (502,304491,"1a226445aa82542cde6610858d2898b4fea9d3cbe3cc415f56343d8805212926")]);

        async Task Check(int script,int start,string digest,(uint Rig,int Clip,string Hash)[] targets)
        {
            using var owned=new MaterialFixture();
            ResourceIdentity Id(int ordinal)=>new(source.IndexContentId,ordinal);
            var row=source.Records[script];
            if(row is not {Type:4288,StoredSize:>0 and <4194304})throw new InvalidDataException("Absolute script extent.");
            using var retained=budget.Reserve((4L<<20)+row.StoredSize*4,"absolute list and address receipts");
            MovieTimelineDocument doc;
            MovieAddressEvidence proof;
            using(budget.Reserve(96L<<20,"absolute owner script parse"))
            {
                var data=await pin.ReadAsync(Id(script),0,(int)row.StoredSize,token);
                doc=new MovieTimelineReader().DecodePrefix(4288,data,start,token);
                if(!doc.Complete||doc.ListSha256!=digest)throw new InvalidDataException("Absolute list changed.");
                proof=MovieAddressEvidenceReader.Read(data,row,Id(script),new(source.IndexContentId,source.PhysicalSourceStamp),
                    new(row.VolumeName,row.Offset,row.StoredSize,RootHash(data)),
                    doc.Actions.Where(a=>a.AnimationReference!=null).Select(a=>a.StartOffset).ToArray(),token);
            }
            var actions=doc.Actions.Where(a=>a.AnimationReference!=null).ToArray();
            var inputs=new List<Input>();
            var tracks=new List<NativeInlineAnimationClipSession>();
            var skin=new List<Func<float,CancellationToken,bool,ModelAnimationFrame>>();
            foreach(var (rig,clip,hash) in targets)
            {
                var (binding,actor)=bound[rig];
                var action=actions[inputs.Count];
                var receipt=proof.Actions.Single(x=>x.StartOffset==action.StartOffset);
                var motion=owned.Own(await CompatibleArchiveClipSession.OpenAsync(source,binding,actor.Model.Meshes.Values.Single(),
                    new(clip,receipt.Clip.Id,TopLevelInline:true,InlineSha256:hash),budget,token));
                tracks.Add(owned.Own(await NativeInlineAnimationClipSession.OpenAsync(source,Id(clip),receipt.Clip.Id,budget,hash,token)));
                owned.Actors.Add(actor);
                skin.Add(typeof(CompatibleArchiveClipSession).GetMethod("CreateIsolatedFrame",BindingFlags.Instance|BindingFlags.NonPublic)!
                    .CreateDelegate<Func<float,CancellationToken,bool,ModelAnimationFrame>>(motion));
                inputs.Add(new(receipt,action.AnimationPlaybackProfile!,AuthoredCinematicSegmentSpec.FromAction(action)!,
                    motion.Binding,0,action.Index));
            }
            var end=inputs.Min(x=>x.Segment.Clock.EndSeconds!.Value);
            var cameras=doc.Actions.Select(a=>MovieCameraTrack.Create(a,token)).OfType<MovieCameraTrack>().ToArray();
            var first=inputs[0];var other=inputs[1];var relative=other.Action.RelativeTo;
            void Refuse(Input replacement)
            {
                try{CinematicRigLayout.Project([first,replacement],0,token);throw new Exception("Unqualified placement accepted.");}
                catch(InvalidDataException){}
            }
            foreach(var profile in new[]{other.Profile with{Absolute=0},other.Profile with{UseAnimOffset=1},
                other.Profile with{AttachAtStart=1},other.Profile with{DetachAtEnd=1},other.Profile with{Mirror=1},
                other.Profile with{StartBlendEnabled=1},other.Profile with{AnimMask=2},other.Profile with{UnknownScalarBits=0}})
                Refuse(other with{Profile=profile});
            foreach(var invalid in new[]{relative with{Kind=MovieRelativeTargetKind.DirectObject},
                relative with{Address=null},relative with{SelectedSlot=MovieAddressSlot.Primary},
                relative with{Fallback=relative.Fallback! with{Context=relative.Fallback.Context with{Identifier=1}}},
                relative with{Address=relative.Address! with{LiteralTransformOnly=false}},
                relative with{Address=relative.Address! with{Position=relative.Address.Position with{W=null}}},
                relative with{Address=relative.Address! with{Position=relative.Address.Position with{Y=null}}}})
                Refuse(other with{Action=other.Action with{RelativeTo=invalid}});
            Refuse(other with{Action=other.Action with{Keys=other.Action.Keys with{ParentEntity=1}}});
            Input[] At(double time)=>inputs.Select(x=>x with{Seconds=x.Segment.Bind(x.Binding.Timing)!.SourceSeconds(time)}).ToArray();
            try{CinematicRigLayout.Project(At(end),end,token);throw new Exception("Exclusive end admitted.");}
            catch(InvalidDataException){}
            long vertices=0,joints=0;float maxError=0;
            CinematicRigLayout? initial=null;
            foreach(double time in new[]{0,end*.5,Math.BitDecrement(end),0})
            {
                var active=At(time);
                var layout=CinematicRigLayout.Project(active,time,token);
                if(!layout.UsesAbsoluteOwners||layout.AddressId!=0||!layout.Address.IsIdentity||
                    layout.Poses.Select(p=>p.AbsoluteFallback?.ObjectGuid).Distinct().Count()!=targets.Length)
                    throw new Exception("False common address.");
                if(initial!=null&&time==0&&!layout.Poses.Zip(initial.Poses).All(p=>p.First.Joints.SequenceEqual(p.Second.Joints)))
                    throw new Exception("Non-deterministic reverse seek.");
                initial??=layout;
                var shot=cameras.Select(c=>c.Sample(time,token)).Single(c=>c!=null)!;
                using var frame=new MaterialFixture();
                var slots=new List<Slot>();
                for(int i=0;i<active.Length;i++)
                {
                    var input=active[i];var pose=layout.Poses[i];float seconds=input.Seconds;
                    var sample=tracks[i].Samples.Sample(seconds,0);
                    var r=sample.Rotation;var t=sample.Translation;
                    var owner=Matrix4x4.CreateFromQuaternion(new(r.X,r.Y,r.Z,r.W))*Matrix4x4.CreateTranslation(t.X,t.Y,t.Z);
                    if(pose.Owner!=owner||pose.Placement?.FromOwnerSpace!=Matrix4x4.Identity||
                        pose.AbsoluteFallback!=input.Action.RelativeTo.Address||!shot.TryProjectReference(owner.Translation,out _))
                        throw new Exception("Owner was transformed again or detached from the shot.");
                    var direct=input.Binding.GlobalPose(seconds,false,token);
                    for(int j=0;j<direct.Length;j++)
                    {
                        if(!(Vector3.Distance(pose.Joints[j],direct[j].Translation)<.0002f))throw new Exception("Incorrect joint.");
                        joints++;
                    }
                    using var plain=skin[i](seconds,token,true);
                    var posed=frame.Own(skin[i](seconds,token,false));
                    slots.Add(new(input.ActionIndex,seconds,posed,input.Binding.ClipIdentity));
                    int visible=0;
                    float highest=float.NegativeInfinity;
                    foreach(var (key,primitive) in plain.Primitives)
                    {
                        var actual=posed.Primitives[key].Positions;
                        for(int j=0;j<actual.Count;j++)
                        {
                            if((j&1023)==0)token.ThrowIfCancellationRequested();
                            highest=Math.Max(highest,primitive.Positions[j].Y);
                            if(shot.TryProjectReference(actual[j],out var screen)&&Math.Abs(screen.X)<=1&&Math.Abs(screen.Y)<=1)
                                visible++;
                            var error=Vector3.Distance(actual[j],Vector3.Transform(primitive.Positions[j],owner));
                            if(!(error<.00025f))throw new Exception($"Incorrect owner-space skin: {error:R}");
                            maxError=Math.Max(maxError,error);vertices++;
                        }
                    }
                    if(time==0&&visible==0)throw new Exception("No actor vertices inside the opening camera.");
                    Console.WriteLine($"{doc.StoredMovieName} {owned.Actors[i].Label} t={time:R}: {visible} vertices in reference frustum, isolated top {highest:R}, bind top {owned.Actors[i].Model.Region.Maximum.Y:R}.");
                }
                using var scene=CinematicMaterialScene.Create(owned.Actors,layout,slots,token);
                if(scene.Snapshot.Region.Maximum.X>=0||scene.Snapshot.Region.Minimum.Z<=0)
                    throw new Exception("An artificial origin expanded the absolute scene bounds.");
                scene.Pose(layout,slots,1,token);
                var bad=layout.Poses.ToArray();
                bad[0]=bad[0] with{Placement=bad[0].Placement! with{FromOwnerSpace=Matrix4x4.CreateTranslation(1,0,0)}};
                try{scene.Pose(layout with{Poses=bad},slots,2,token);throw new Exception("Extra owner offset accepted.");}
                catch(InvalidDataException){}
            }
            pin.EnsureCurrent();
            Console.WriteLine($"PASS {doc.StoredMovieName} absolute owners, {vertices} vertices, {joints} joints, max error {maxError:R}, reverse and refusal checks.");
        }
    }
}
