using Deviant.Core;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Narrative;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;

internal static class MixedCorpusChecks
{
    private const long MaximumBytes=2L*1024*1024*1024;

    private static async Task VerifyMaskedAsync(ArchiveSnapshot source,CinematicMixedPreviewGroupSession group,
        CinematicMixedPreviewGroupFrame initial,CinematicMixedPreviewGroupFrame later,CinematicMixedPreviewGroupFrame reverse,
        AssetMemoryBudget budget,CancellationToken token)
    {
        static void AssertRole(bool ok,string reason){if(!ok)throw new InvalidDataException(reason);}
        var plan=group.Plan;var actor=plan.SecondActor!;var row=actor.Clock.ExactRow!;
        bool cycle=plan.Entry.Script.Ordinal==113993;
        AssertRole(plan.AbsoluteCandidate&&actor.MaskActions.Count==(cycle?2:3)&&actor.Binding.Catalog.Ordinal==84341&&
            actor.Binding.Skeleton.MemberPath=="dc-object/82/2013/571"&&actor.Binding.NodeArray.MemberPath=="dc-object/83/2138/571"&&
            row.RawClip.Id==(cycle?40747:38457)&&group.SecondActorModel?.MemoryBudget==budget&&
            initial.SecondActor!=null&&later.SecondActor!=null&&reverse.SecondActor!=null,"wrong additional actor");
        using var lease=ArchiveSourceSession.Acquire(source,budget.Reserve);
        using var sourceBody=await NativeInlineAnimationClipSession.OpenAsync(source,row.Clip!,row.RawClip.Id,budget,
            cycle?"5310cafebd93d66349dce30deed42a56d35582dff29e3950f159476c7083ac65":
                "e09c312cb739cec64beeecbb8ac04de4be36bda3b8ae03a93a1d42916cdd5895",token);
        using var sourceMask=await NativeInlineAnimationClipSession.OpenAsync(source,new(plan.Entry.Script.IndexContentId,9212),14272,budget,
            "a7a1e6cbb01862a9ed4d341c48c42bfe72935b0a38436459d925892951dfbd9e",token);
        var primary=sourceBody.Samples;var overlay=sourceMask.Samples;
        AssertRole(primary.Tracks.Count==79&&overlay.Tracks.Count==58&&
            !primary.Tracks.Select(t=>t.Key).Intersect(overlay.Tracks.Select(t=>t.Key)).Any(),"intersecting direct keys");
        var first=initial.SecondActor!;
        int changed=0,total=0;
        foreach(var (key,part) in first.Pose.Primitives)
        {
            AssertRole(part.Positions.SequenceEqual(reverse.SecondActor!.Pose.Primitives[key].Positions),"mask reverse vertex mismatch");
            foreach(var (a,b) in part.Positions.Zip(later.SecondActor!.Pose.Primitives[key].Positions))
            {
                total++;if(Vector3.DistanceSquared(a,b)>1e-10f)changed++;
            }
        }
        AssertRole(changed>0,"additional character did not move");
        var boundaries=new List<string>();
        foreach(var clock in actor.MaskActions)
        {
            var start=clock.Start!.Value;var end=clock.End!.Value;
            foreach(double time in new[]{start,(start+end)*.5,Math.BitDecrement(end),start})
            {
                using var frame=group.SampleAt(time,token);
                var receipt=frame.SecondActor!;
                var detail=receipt.Mask!;
                AssertRole(detail.Clip==sourceMask.Identity&&detail.ActionIndex==clock.ActionIndex&&
                    detail.PrimarySelectors==58&&detail.SecondarySelectors==14&&receipt.Clip==sourceBody.Identity&&
                    receipt.SourceSeconds==frame.ActorSourceSeconds&&receipt.Pose.StoredRootMotionSource==null&&
                    detail.SourceSeconds==clock.ExactRow!.MaskTiming!.Bind(overlay.Timing)!.SourceSeconds(time-start),
                    "mask source, selector or action clock changed");
                var pose=await group.GetStoredLayoutAsync(frame,token);
                var value=primary.Sample(receipt.SourceSeconds,0);
                var q=value.Rotation;
                var expected=Matrix4x4.CreateFromQuaternion(new(q.X,q.Y,q.Z,q.W))*
                    Matrix4x4.CreateTranslation(value.Translation.X,value.Translation.Y,value.Translation.Z);
                AssertRole(pose.UsesAbsoluteOwners&&pose.SecondActorFromInPlace==expected&&
                    expected!=pose.ActorFromInPlace&&expected!=pose.ItemOwners[0],"wrong actor or owner reused");
                if(time==start)AssertRole(detail.SourceSeconds==0,"mask did not restart");
            }
            boundaries.Add($"{clock.ActionIndex}:[{start:R},{end:R})");
        }
        group.EnsureCurrent();lease.Session.EnsureCurrent();
        Console.WriteLine($"PASS MASKED {plan.Entry.Script.Ordinal} {row.StoredActionName} actor={row.RawClip.Id} mask={sourceMask.NativeId} joints=79+58 scalar=14 (not rendered) changed={changed}/{total} {string.Join(" ",boundaries)}");
    }

    private static async Task CheckFramingAsync(CinematicMixedPreviewGroupSession group,CancellationToken token)
    {
        // Compare the visible all-mesh envelope across the throw. Never infer attachment
        // or drop a remote prop to keep either character close to the camera.
        var ranges=new List<string>();
        float rawStart=0,leadStart=0,previous=0,previousLead=0,peakStep=0,peakLeadStep=0;
        for(int i=0;i<=78;i+=i==0?50:1)
        {
            double at=i/10d;
            using var frame=group.SampleAt(at,token);
            var layout=await group.GetStoredLayoutAsync(frame,token);
            Vector3 lo=new(float.PositiveInfinity),hi=new(float.NegativeInfinity);
            void Include(MeshPrimitive mesh,Matrix4x4 matrix)
            {
                foreach(var p in mesh.Positions)
                {
                    var v=Vector3.Transform(p,matrix);
                    lo=Vector3.Min(lo,v);hi=Vector3.Max(hi,v);
                }
            }
            foreach(var part in frame.ActorPose.Primitives.Values)Include(part,layout.ActorFromInPlace);
            foreach(var part in frame.SecondActor!.Pose.Primitives.Values)Include(part,layout.SecondActorFromInPlace!.Value);
            for(int j=0;j<frame.Items.Count;j++)
                foreach(var part in group.ItemGeometries[j].Primitives)
                    Include(part,layout.FromRigidHierarchy(frame.Items[j].PrimitiveTransforms[part.Key]));
            float radius=Vector3.Distance(lo,hi)*.5f;
            if(!float.IsFinite(radius)||radius<=0)throw new InvalidDataException("Invalid all-mesh framing extent.");
            if(layout.CameraLeadBounds is {} padding)
            {
                lo=Vector3.Min(lo,padding.Minimum);hi=Vector3.Max(hi,padding.Maximum);
            }
            float lead=Vector3.Distance(lo,hi)*.5f;
            if(!float.IsFinite(lead)||lead<radius)throw new InvalidDataException("Camera padding lost current geometry.");
            if(i==0){rawStart=radius*1.08f;leadStart=lead*1.08f;}
            radius=Math.Max(rawStart,radius);lead=Math.Max(leadStart,lead);
            if(i>50)
            {
                peakStep=Math.Max(peakStep,Math.Abs(radius-previous));
                peakLeadStep=Math.Max(peakLeadStep,Math.Abs(lead-previousLead));
            }
            previous=radius;previousLead=lead;
            ranges.Add($"{at:F1}={radius:F2}/{lead:F2}");
        }
        Console.WriteLine($"FRAMING {group.Plan.Entry.Script.Ordinal} peakStep={peakStep:F4} leadStep={peakLeadStep:F4} {string.Join(" ",ranges)}");
    }


    // Independent expected origins from the pinned sparse registry and inline stream probes.
    // Match fixture identities, never picker order, role display text or a shared catalog.
    private static async Task VerifyStoredAsync(CinematicMixedPreviewGroupSession group,CinematicMixedPreviewGroupFrame first,
        CinematicMixedPreviewGroupFrame later,CinematicMixedPreviewGroupFrame predecessor,CinematicMixedPreviewGroupFrame reverse,
        CancellationToken token)
    {
        var entry=group.Plan.Entry;
        if(entry.ScriptSha256=="bf93aab8f559b4271744a1f568477ac4087daf0936945e0c2af22644c42d2ccb"&&entry.ListStart==291)
        {
            try{_=await group.GetStoredLayoutAsync(first,token);}
            catch(InvalidDataException error)when(error.Message.Contains("different or moving",StringComparison.Ordinal))
            {
                using var isolated=group.SampleAt(group.Plan.Start,token);
                if(isolated.Items.Count!=1||isolated.ActorPose.Primitives.Count==0)throw new InvalidDataException("Lost separate view.");
                Console.WriteLine("PASS moving cleaner/broom reference refused, separate view still available");return;
            }
            throw new InvalidDataException("Moving reference incorrectly placed.");
        }
        bool w01=entry.ScriptSha256=="8eb03507cbec553eebe181518beb55bfd31ebd5e7c9144f0b77ddf99f03f1e77";
        if(!w01&&entry.ScriptSha256!="a7be559cc76e889211f1fcde4c4b5db2481d74b87eaafb981415066e7801d2cd")return;
        if(entry.ListStart is not (398 or 2595))return;
        Vector3 actor=w01?new(-203.89474f,1.76893f,71.94658f):new(-207.74613f,1.83378f,65.51237f);
        Vector3 Expected(uint clip)=>clip switch
        {
            21130 or 21133=>w01?new(-204.20781f,2.49263f,72.32186f):new(-208.21773f,2.55748f,65.64059f),
            26667 or 26669=>w01?new(-204.10380f,2.49065f,72.36046f):new(-208.15460f,2.55550f,65.73182f),
            26668 or 26670=>w01?new(-204.00081f,2.49413f,72.33250f):new(-208.05417f,2.55898f,65.76791f),
            _=>throw new InvalidDataException("Unexpected fixture identity.")
        };
        try{_=await group.GetStoredLayoutAsync(first,new CancellationToken(true));throw new InvalidOperationException("Cancellation ignored.");}
        catch(OperationCanceledException){ }
        var start=await group.GetStoredLayoutAsync(first,token);
        foreach(var frame in new[]{first,later,predecessor,reverse})
        {
            var layout=await group.GetStoredLayoutAsync(frame,token);
            if(layout.AddressId!=(w01?0x6183687B2FB6C32CUL:0xA03E9737DE5DBC9AUL)||layout.Group?.Ordinal!=802||
                layout.TimelineSeconds!=frame.TimelineSeconds||layout.ItemOwners.Count!=3||
                !(Vector3.Distance(actor,layout.ActorFromInPlace.Translation)<.0001f)||
                layout.ActorFromInPlace!=start.ActorFromInPlace||!layout.ItemOwners.SequenceEqual(start.ItemOwners))
                throw new InvalidDataException("Unexpected stored actor or changing source-space owner.");
            for(int i=0;i<3;i++)
            {
                var item=frame.Items[i];
                if(!(Vector3.Distance(layout.ItemOwners[i].Translation,Expected(item.Plan.Item.ExactRow!.RawClip.Id))<.0001f))
                    throw new InvalidDataException("Independent item origin mismatch.");
                foreach(var part in group.ItemGeometries[i].Primitives)
                {
                    var m=item.PrimitiveTransforms[part.Key];var v=part.Positions[0];
                    if(!(Vector3.Distance(Vector3.Transform(v,layout.FromRigidHierarchy(m)),
                        Vector3.Transform(Vector3.Transform(v,m),layout.Address))<.0001f))
                        throw new InvalidDataException("Rigid primitive owner omitted or applied twice.");
                }
            }
        }
        Console.WriteLine($"PASS stored group {entry.Script.Ordinal}/{entry.ListStart} actor={start.ActorFromInPlace.Translation} items={string.Join(" | ",start.ItemOwners.Select(m=>m.Translation))} reverse/last/cancellation checked");
    }

    public static async Task RunAsync(string input)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token=timeout.Token;
        var watch=Stopwatch.StartNew();
        long admitted=0;object gate=new();
        void Admit(string stage,long bytes){lock(gate){if(bytes<0||bytes>MaximumBytes-admitted)throw new InvalidDataException("Mixed corpus read admission cap.");admitted+=bytes;}}
        using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(Admit);
        string path=ArchiveReader.ResolveIndex(input);
        using var pin=SourceIdentity.OpenPinned(path);using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        long idxBytes=RandomAccess.GetLength(pin),depBytes=RandomAccess.GetLength(dep);
        if(idxBytes<=0||depBytes<=0||depBytes>64L*1024*1024)throw new InvalidDataException("Unqualified archive extents.");
        Admit("IndexOpen",checked(2*idxBytes));Admit("DependencyUpperBound",128L*1024*1024);
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        var budget=new AssetMemoryBudget(1024L*1024*1024);
        var counts=new Dictionary<string,int>(StringComparer.Ordinal);
        void Count(string key)=>counts[key]=counts.GetValueOrDefault(key)+1;
        using(var cinema=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token))
        using(var registry=await CinematicRegistryRoleIndex.ReadAsync(source,cinema,budget,token))
        using(var compatibility=await CinematicRigCompatibilityIndex.ReadAsync(source,cinema,registry,budget,token))
        {
            Console.WriteLine($"CORPUS lists={cinema.Cutscenes.Count}, rows={cinema.Rows.Count}, scripts={cinema.VisitedScripts}/{cinema.Scope.Candidates.Count}, complete={cinema.CompleteCandidateScope}, optional={cinema.CutsceneCoverageDiagnostic??"none"}, bytes={admitted}");
            var rows=cinema.Cutscenes;
            int listed=0,groupsInspected=0;var openedGroups=new HashSet<long>();var groupPositives=new List<CinematicCutsceneEntry>();
            foreach(var entry in rows)
            {
                token.ThrowIfCancellationRequested();
                Count("Lists");
                var items=entry.ExactIndexedAnimations.Where(r=>r.StoredItems.Any(NativeRigidItemAnimationSession.CanAttempt)).ToArray();
                if(items.Length==0)continue;
                Count("ListsWithRigidItem");
                foreach(var r in items)foreach(var i in r.StoredItems.Where(NativeRigidItemAnimationSession.CanAttempt))
                {
                    Count("ItemRows");
                    Count($"ItemTarget:{i.Target.Kind}/{i.Target.Context.Status}/{i.Target.Context.Identifier}/{(i.Target.Context.StoredText is null?"null":i.Target.Context.StoredText.Length==0?"empty":"text")}");
                }
                if(!entry.Complete){Count("Incomplete");continue;}
                if(entry.ExactIndexedAnimations.Count!=entry.QualifiedAnimationActions){Count("Unmatched");continue;}
                if(entry.Activity is not {} activity){Count("NoMultiActivity");continue;}
                Count("CompleteMultiActivityItemLists");
                var strictActors=activity.Actions.Where(a=>a.ExactRow is {} r && CinematicOverlapCensus.FromRetained(r,registry,compatibility) is {StrictAnchor:true}).ToArray();
                var itemClocks=activity.Actions.Where(a=>a.ExactRow is {} r&&items.Any(i=>ReferenceEquals(r,i))).ToArray();
                foreach(var clock in itemClocks)
                {
                    var r=clock.ExactRow!;
                    Count($"RigidClock:{clock.DirectSegmentCandidate}/{clock.OverlapProfile}/parent{(r.Keys.ParentEntity==0?"0":"nonzero")}/graph{(r.AuxiliaryGraph is null?"0":"nonzero")}");
                }
                if(strictActors.Length==0){Count("NoStrictActor");continue;}
                Count("StrictActorAndItem");
                bool overlap=strictActors.Any(a=>itemClocks.Any(i=>a.RoleKey!=i.RoleKey&&a.Start is double sa&&a.End is double ea&&i.Start is double si&&i.End is double ei&&Math.Max(sa,si)<Math.Min(ea,ei)));
                if(overlap)Count("RawDistinctOverlap");

                // Inspect only bounded multi-role positive raw overlaps. Do not relabel
                // these independent source candidates as a qualified group yet.
                if(overlap&&itemClocks.Select(c=>c.RoleKey).Distinct().Count()>1&&groupsInspected++<12)
                {
                    var script=source.FindRecord(entry.Script.Ordinal)!;
                    using(var scratch=budget.Reserve(checked(script.StoredSize*4L+16L*1024*1024),"multi-item profile diagnostic"))
                    {
                        var raw=await new ArchiveResourceResolver(source).ReadAsync(entry.Script,0,checked((int)script.StoredSize),token);
                        if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(raw)).ToLowerInvariant()!=entry.ScriptSha256)throw new InvalidDataException("Group script changed.");
                        var doc=new MovieTimelineReader().DecodePrefix(4288,raw,entry.ListStart,entry.ListEnd,token);
                        if(!doc.Complete||doc.ListEnd!=entry.ListEnd||doc.ListSha256!=entry.ListSha256)throw new InvalidDataException("Group list changed.");
                        Console.WriteLine("GROUP RAW "+JsonSerializer.Serialize(new{entry.DisplayName,Script=entry.Script.Ordinal,entry.ListStart,
                            Actors=strictActors.Select(c=>new{c.RoleKey,c.ActionIndex,Binding=CinematicOverlapCensus.FromRetained(c.ExactRow!,registry,compatibility),Profile=doc.Actions.Single(a=>a.Index==c.ActionIndex).AnimationPlaybackProfile}),
                            Items=itemClocks.Select(c=>new{c.RoleKey,c.ActionIndex,Role=c.ExactRow!.RoleName,
                                Links=c.ExactRow.StoredItems.Select(i=>new{i.Target.ObjectGuid,i.Target.CatalogId,Catalog=i.Model.Catalog.Ordinal,Container=i.Model.Container?.Ordinal,NodeCount=i.Model.Nodes.Count,i.Target.Kind,i.Tracks.TrackCount}),
                                Profile=doc.Actions.Single(a=>a.Index==c.ActionIndex).AnimationPlaybackProfile})}));
                    }
                    // Two separate scripts, not a single cherry-picked prop.
                    if(openedGroups.Contains(entry.Script.Ordinal)||openedGroups.Count<2&&openedGroups.Add(entry.Script.Ordinal))
                    {
                        foreach(var clock in itemClocks)
                        {
                            var exact=clock.ExactRow!;
                            if(exact.StoredItems.Count!=1||clock.Start is not double start||clock.End is not double end||end<=start)continue;
                            long beforeItem=budget.UsedBytes;
                            try
                            {
                                using var item=await NativeRigidItemAnimationSession.OpenAsync(source,cinema,exact,exact.StoredItems[0],budget,token,previewStoredSegment:true);
                                if(item.PreviewSegment is not {} segment||segment.TimelineStart!=start||segment.TimelineEnd!=end)throw new InvalidDataException("Group item exact clock unavailable.");
                                var first=item.WorldPose(segment.SourceSeconds(0),token);
                                var middle=item.WorldPose(segment.SourceSeconds((end-start)*.5),token);
                                var last=item.WorldPose(segment.SourceSeconds(Math.BitDecrement(end)-start),token);
                                var back=item.WorldPose(segment.SourceSeconds(0),token);
                                int changed=first.Zip(middle).Count(p=>p.First!=p.Second),changedLast=first.Zip(last).Count(p=>p.First!=p.Second);
                                if(!first.SequenceEqual(back)||last.Length!=first.Length)throw new InvalidDataException("Group item reverse/endpoint source failed.");
                                Console.WriteLine($"GROUP ITEM VERIFIED {entry.Script.Ordinal}/{entry.ListStart} {exact.RoleName} {item.StoredLabel} GUID={exact.StoredItems[0].Target.ObjectGuid} geometry={item.Geometry.Primitives.Count} nodes changed mid={changed}/{first.Length} last={changedLast}/{first.Length}");
                            }
                            catch(Exception e)when(e is InvalidDataException or IOException or ArchiveException){Console.WriteLine($"GROUP ITEM NOT QUALIFIED {entry.Script.Ordinal}/{entry.ListStart} {exact.RoleName}: {e.Message}");}
                            finally{if(budget.UsedBytes!=beforeItem)throw new InvalidDataException("Group diagnostic item leaked.");}
                        }
                    }
                }
                var groupPlan=CinematicMixedPreviewPlanner.TryPlanGroup(entry,registry,compatibility,token);
                if(groupPlan is not null)
                {
                    Count("ExactGroupPlan");
                    groupPositives.Add(entry);
                    if(groupPlan.Items.Count>1)
                    {
                        Count("ExactMultiItemGroupPlan");
                        if(groupPlan.Items.Count!=itemClocks.Select(c=>c.RoleKey).Distinct().Count()||
                            groupPlan.Items.Any(i=>!itemClocks.Any(c=>c==i.Item&&ReferenceEquals(c.ExactRow,i.Item.ExactRow)))||
                            !groupPlan.Contains(groupPlan.Start)||!groupPlan.Contains(Math.BitDecrement(groupPlan.End))||groupPlan.Contains(groupPlan.End))
                            throw new InvalidDataException("Group plan omitted or altered an exact item occurrence.");
                        Console.WriteLine($"GROUP PLAN {entry.Script.Ordinal}/{entry.ListStart} {groupPlan.Items.Count} item roles [{groupPlan.Start},{groupPlan.End}) GUIDs={string.Join(",",groupPlan.Items.Select(i=>i.ItemLink.Target.ObjectGuid))}");
                    }
                }
                var plan=CinematicMixedPreviewPlanner.TryPlan(entry,registry,compatibility,token);
                if(plan is not null)Count("ExactPositivePlan");
                if((overlap||plan is not null)&&listed++<24)
                    Console.WriteLine(JsonSerializer.Serialize(new {entry.DisplayName,Script=entry.Script.Ordinal,entry.ListStart,ActorRoles=strictActors.Select(a=>a.ExactRow!.RoleName).Distinct(),ItemRoles=itemClocks.Select(a=>a.ExactRow!.RoleName).Distinct(),Actors=strictActors.Select(a=>new {a.ActionIndex,a.Start,a.End,a.DirectSegmentCandidate,a.OverlapProfile}),Items=itemClocks.Select(a=>new {a.ActionIndex,a.Start,a.End,a.DirectSegmentCandidate,a.OverlapProfile,Parent=a.ExactRow!.Keys.ParentEntity,Graph=a.ExactRow.AuxiliaryGraph is not null}),Exact=plan is not null}));
            }
            int visited=0,hits=0;var positives=new List<CinematicCutsceneEntry>();
            foreach(var batch in rows.Chunk(CinematicMixedPreviewCensus.MaximumLists))
            {
                var result=CinematicMixedPreviewCensus.Scan(batch,registry,compatibility,budget,token);
                if(!result.Complete)throw new InvalidDataException($"Bounded census missed {result.Matches-result.Visited} rows.");
                visited+=result.Visited;hits+=result.Candidates.Count;positives.AddRange(result.Candidates);
            }
            Console.WriteLine($"Exact production census {hits} positives / {visited} lists; independent plan count {counts.GetValueOrDefault("ExactPositivePlan")}");
            if(visited!=rows.Count||hits!=counts.GetValueOrDefault("ExactPositivePlan"))throw new InvalidDataException("Mixed census and planner disagree.");
            int opened=0;
            foreach(var entry in positives.Take(3))
            {
                long before=budget.UsedBytes;
                using var bound=CancellationTokenSource.CreateLinkedTokenSource(token);bound.CancelAfter(TimeSpan.FromSeconds(45));
                var ct=bound.Token;
                try
                {
                    var script=source.FindRecord(entry.Script.Ordinal)!;
                    if(script.StoredSize<=0||script.StoredSize>MovieTimelineReader.MaximumBulkInputBytes)throw new InvalidDataException("Mixed script extent.");
                    using(var scratch=budget.Reserve(checked(script.StoredSize*4L+16L*1024*1024),"mixed profile diagnostic"))
                    {
                        var raw=await new ArchiveResourceResolver(source).ReadAsync(entry.Script,0,(int)script.StoredSize,ct);
                        if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(raw)).ToLowerInvariant()!=entry.ScriptSha256)throw new InvalidDataException("Mixed script changed.");
                        var doc=new MovieTimelineReader().DecodePrefix(4288,raw,entry.ListStart,entry.ListEnd,ct);
                        var storedPlan=CinematicMixedPreviewPlanner.TryPlan(entry,registry,compatibility,ct)!;
                        var actorAction=doc.Actions.Single(a=>a.Index==storedPlan.Actor.ActionIndex);var itemAction=doc.Actions.Single(a=>a.Index==storedPlan.Item.ActionIndex);
                        Console.WriteLine(JsonSerializer.Serialize(new{entry.DisplayName,Actor=actorAction.AnimationPlaybackProfile,Item=itemAction.AnimationPlaybackProfile}));
                    }
                    await using var refs=new CatalogReferenceProvider(source,budget);
                    await using var catalog=new TextureCatalogSession(source,entry.Revision,referenceProvider:refs);
                    using var pause=catalog.PauseBackgroundDiscovery();await using var texture=new NativeTextureSession(catalog);
                    var models=new NativeModelSession(texture,budget);
                    using var mixed=await CinematicMixedPreviewSession.OpenAsync(source,cinema,registry,compatibility,entry,refs,models,budget,ct);
                    var plan=mixed.Plan;
                    using var first=mixed.SampleAt(plan.Start,ct);
                    using var latter=mixed.SampleAt(plan.Start+(plan.End-plan.Start)*.65,ct);
                    if(first.TimelineSeconds!=plan.Start||first.ActorClip!=plan.Actor.ExactRow!.Clip||first.ItemClip!=plan.Item.ExactRow!.Clip||
                        first.ActorPose.Revision!=entry.Revision||latter.ActorPose.Revision!=entry.Revision||
                        first.ItemPrimitiveTransforms.Count!=mixed.ItemGeometry.Primitives.Count||latter.ItemPrimitiveTransforms.Count!=first.ItemPrimitiveTransforms.Count||
                        first.ActorPose.Primitives.Count==0||latter.ActorPose.Primitives.Count!=first.ActorPose.Primitives.Count)
                        throw new InvalidDataException("Mixed pose receipt source or extent changed.");
                    int changed=0,total=0,itemChanged=0;
                    foreach(var (key,part) in first.ActorPose.Primitives)
                    {
                        ct.ThrowIfCancellationRequested();
                        var next=latter.ActorPose.Primitives[key];if(part.Positions.Count!=next.Positions.Count)throw new InvalidDataException("Actor primitive extent changed.");
                        foreach(var pair in part.Positions.Zip(next.Positions))
                        {
                            if(!float.IsFinite(pair.First.X)||!float.IsFinite(pair.First.Y)||!float.IsFinite(pair.First.Z)||!float.IsFinite(pair.Second.X)||!float.IsFinite(pair.Second.Y)||!float.IsFinite(pair.Second.Z))
                                throw new InvalidDataException("Mixed actor nonfinite vertex.");
                            total++;if(System.Numerics.Vector3.DistanceSquared(pair.First,pair.Second)>1e-10)changed++;
                        }
                    }
                    foreach(var (key,matrix) in first.ItemPrimitiveTransforms)if(matrix!=latter.ItemPrimitiveTransforms[key])itemChanged++;
                    using var reverse=mixed.SampleAt(plan.Start,ct);
                    if(reverse.ActorSourceSeconds!=first.ActorSourceSeconds||reverse.ItemSourceSeconds!=first.ItemSourceSeconds||
                        reverse.ItemPrimitiveTransforms.Any(p=>p.Value!=first.ItemPrimitiveTransforms[p.Key])||
                        reverse.ActorPose.Primitives.Any(p=>!p.Value.Positions.SequenceEqual(first.ActorPose.Primitives[p.Key].Positions)))
                        throw new InvalidDataException("Reverse exact seek differs.");
                    using var predecessor=mixed.SampleAt(Math.BitDecrement(plan.End),ct);
                    bool refused=false;try{using var end=mixed.SampleAt(plan.End,ct);}catch(ArgumentOutOfRangeException){refused=true;}
                    if(!refused||predecessor.TimelineSeconds!=Math.BitDecrement(plan.End))throw new InvalidDataException("Mixed exclusive end gate failed.");
                    Console.WriteLine($"ACTUAL MIXED {entry.DisplayName} script={entry.Script.Ordinal} list={entry.ListStart} actor={plan.Actor.ExactRow.RoleName} item={plan.ItemLink.Target.StoredObjectLabel} kind={plan.ItemLink.Target.Kind} interval=[{plan.Start},{plan.End}) actorVerticesChanged={changed}/{total} itemTransformsChanged={itemChanged}/{first.ItemPrimitiveTransforms.Count} reverseExact=True endRefused=True");
                    opened++;
                }
                catch(Exception e) when(e is InvalidDataException or IOException or InvalidOperationException or OperationCanceledException)
                {Console.WriteLine($"MIXED OPEN NOT QUALIFIED {entry.Script.Ordinal}/{entry.ListStart}: {e.GetType().Name}: {e.Message}");}
                finally{if(budget.UsedBytes!=before)throw new InvalidDataException("Mixed actual session ledger leaked.");}
            }
            Console.WriteLine($"ACTUAL MIXED opened={opened}/{Math.Min(3,positives.Count)}");
            if(opened==0)throw new InvalidDataException("No real mixed actor/item source pair qualified.");

            int groupOpened=0;
            var localEntries=rows.Where(e=>e.Script.Ordinal==262345&&e.ListStart==411||e.Script.Ordinal==262412&&e.ListStart==438).ToArray();
            if(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4")
            {
                foreach(var e in localEntries)
                {
                    var selection=CinematicMixedPreviewPlanner.TryPlanGroup(e,registry,compatibility,token);
                    Console.WriteLine($"LOCAL PLAN {e.Script.Ordinal} complete={e.Complete} actors={e.ExactIndexedAnimations.Count(a=>a.LocalCharacter!=null)} items={selection?.Items.Count} omissions={string.Join(", ",selection?.OmittedRoles??[])}");
                    foreach(var a in e.ExactIndexedAnimations)
                    {
                        var pair=compatibility.Results.FirstOrDefault(v=>v.Pair.Clip==a.Clip);
                        Console.WriteLine($"LOCAL ROW {a.RawClip.Id} declared={a.LocalCharacter?.Catalog.CatalogId} strict={a.PlainStoredOffset} key={pair?.Status} missing={pair?.MissingKeys} item={a.StoredItems.Count(NativeRigidItemAnimationSession.CanAttempt)}");
                    }
                }
                var census=CinematicMixedPreviewCensus.Scan(localEntries,registry,compatibility,budget,token,includeGroups:true);
                if(localEntries.Length!=2||census.GroupPlans.Count!=2||
                    census.GroupPlans.Any(p=>p.Items.Count!=2||p.SecondActor==null||p.OmittedRoles.Count!=1||!p.OmittedRoles.Any(s=>s.Contains("6E638B19"))))
                    throw new InvalidDataException("Missing bounded local fallback groups or omitted roles.");
                foreach(var e in rows.Where(e=>e.Script.Ordinal==262966||e.Script.Ordinal==240469&&e.ListStart==9768))
                    if(CinematicMixedPreviewPlanner.TryPlanGroup(e,registry,compatibility,token)!=null)
                        throw new InvalidDataException("Zero-W address or absolute laptop must remain refused.");
            }
            var ownerEntries=rows.Where(e=>e.ExactIndexedAnimations.Any(a=>a.StoredItems.Any(i=>i.Tracks.OwnerOnly))).ToArray();
            var timed=CinematicMixedPreviewCensus.Scan(ownerEntries,registry,compatibility,budget,token,includeGroups:true);
            if(!timed.Complete||timed.GroupPlans.Any(p=>p.TimingOnly==p.AbsoluteCandidate||p.Items.Count!=1))
                throw new InvalidDataException("Incomplete owner-only candidate scope.");
            if(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4")
            {
                var expected=new HashSet<(long Script,int Start,uint Actor,uint Item)>
                {
                    (113993,326,40746,40748),(114000,341,38458,38456),(240296,2644,42961,42962),
                    (240296,6334,18431,18430),(240469,435,18913,18914),(240534,310,18876,18877),(241774,295,18431,18430)
                };
                if(timed.GroupPlans.Count!=expected.Count||timed.GroupPlans.Count(p=>p.AbsoluteCandidate)!=4||timed.GroupPlans.Count(p=>p.SecondActor!=null)!=2||!expected.SetEquals(timed.GroupPlans.Select(p=>
                    (p.Entry.Script.Ordinal,p.Entry.ListStart,p.Actor.ExactRow!.RawClip.Id,p.Items[0].Item.ExactRow!.RawClip.Id))))
                    throw new InvalidDataException("Stored owner timing controls changed.");
            }
            foreach(var e in ownerEntries)
            {
                var pair=timed.GroupPlans.SingleOrDefault(p=>ReferenceEquals(p.Entry,e));
                Console.WriteLine($"OWNER PLAN {e.Script.Ordinal}/{e.ListStart} {e.DisplayName} actor={pair?.Actor.ExactRow?.RoleName??"none"} item={pair?.Items[0].ItemLink.Target.StoredObjectLabel} omitted={string.Join(",",pair?.OmittedRoles??[])}");
                foreach(var row in e.ExactIndexedAnimations)Console.WriteLine($"CLOCK {row.RawClip.Id} {row.RoleName} strict={CinematicOverlapCensus.FromRetained(row,registry,compatibility)?.StrictAnchor} eligible={row.OwnerTiming!=null} absolute={row.OwnerTiming?.Absolute}");
            }
            var selectedGroups=groupPositives.Where(e=>CinematicMixedPreviewPlanner.TryPlanGroup(e,registry,compatibility,token) is {Items.Count:>1}).Take(4)
                .Concat(groupPositives.Where(e=>CinematicMixedPreviewPlanner.TryPlanGroup(e,registry,compatibility,token) is {Items.Count:1,TimingOnly:false,AbsoluteCandidate:false}).Take(1)).Concat(localEntries).Concat(timed.Candidates).ToArray();
            foreach(var entry in selectedGroups)
            {
                long before=budget.UsedBytes;
                using var bound=CancellationTokenSource.CreateLinkedTokenSource(token);bound.CancelAfter(TimeSpan.FromSeconds(45));var ct=bound.Token;
                try
                {
                    await using var refs=new CatalogReferenceProvider(source,budget);
                    await using var catalog=new TextureCatalogSession(source,entry.Revision,referenceProvider:refs);
                    using var pause=catalog.PauseBackgroundDiscovery();await using var texture=new NativeTextureSession(catalog);
                    var models=new NativeModelSession(texture,budget);
                    using var group=await CinematicMixedPreviewGroupSession.OpenAsync(source,cinema,registry,compatibility,entry,refs,models,budget,ct);
                    var plan=group.Plan;
                    using var first=group.SampleAt(plan.Start,ct);
                    using var later=group.SampleAt(plan.Start+(plan.End-plan.Start)*.65,ct);
                    using var predecessor=group.SampleAt(Math.BitDecrement(plan.End),ct);
                    using var reverse=group.SampleAt(plan.Start,ct);
                    await VerifyStoredAsync(group,first,later,predecessor,reverse,ct);
                    if(plan.TimingOnly||plan.AbsoluteCandidate)
                    {
                        await MixedOwnerSpatialChecks.VerifyAsync(source,group,[first,later,predecessor,reverse],budget,ct);
                        if(plan.SecondActor!=null)await VerifyMaskedAsync(source,group,first,later,reverse,budget,ct);
                        foreach(var sample in new[]{first,later,predecessor,reverse})
                        {
                            if(sample.ActorPose.StoredRootMotionSource!=null||sample.ActorSourceSeconds!=sample.Items[0].SourceSeconds)
                                throw new InvalidDataException("Detached role clocks diverged or actor was placed.");
                            if(plan.AbsoluteCandidate)continue;
                            try{_=await group.GetStoredLayoutAsync(sample,ct);throw new InvalidOperationException("Timing-only item placed.");}
                            catch(InvalidDataException ex)when(ex.Message.Contains("timing only",StringComparison.Ordinal)){}
                        }
                        Console.WriteLine($"OWNER CLOCK {entry.Script.Ordinal}/{entry.ListStart} [{plan.Start},{plan.End}) source={first.ActorSourceSeconds}/{later.ActorSourceSeconds}/{predecessor.ActorSourceSeconds} actor={plan.Actor.ExactRow!.StoredActionName} item={plan.Items[0].Item.ExactRow!.StoredActionName} shared={plan.AbsoluteCandidate}");
                    }
                    if(plan.Actor.ExactRow!.LocalCharacter is {} local)
                    {
                        bool one=entry.Script.Ordinal==262345;
                        await CheckFramingAsync(group,ct);
                        if(local.Catalog.CatalogId!=150||plan.ActorBinding.Skeleton.MemberPath?.EndsWith("/2013/32")!=true||
                            plan.ActorBinding.NodeArray.MemberPath?.EndsWith("/2138/32")!=true||
                            !plan.Items.Select(i=>i.Item.ExactRow!.RawClip.Id).SequenceEqual(new uint[]{22516,23217}))
                            throw new InvalidDataException("Local cast changed.");
                        if(plan.SecondActor is not {} companion||companion.Clock.ExactRow!.LocalCharacter?.Catalog.CatalogId!=473||
                            companion.Binding.Skeleton.MemberPath?.EndsWith("/2013/193")!=true||
                            companion.Binding.NodeArray.MemberPath?.EndsWith("/2138/193")!=true||
                            first.SecondActor is not {} priorActor||later.SecondActor is not {} secondMid||reverse.SecondActor is not {} reverseSecond||
                            priorActor.Clip!=companion.Clock.ExactRow.Clip||priorActor.SourceSeconds!=reverseSecond.SourceSeconds||
                            priorActor.Pose.Revision!=entry.Revision||!ReferenceEquals(priorActor.Plan,companion)||
                            group.SecondActorModel?.MemoryBudget!=budget||group.ActorModel.MemoryBudget!=budget)
                            throw new InvalidDataException("Second exact character proof is absent.");
                        int moving=0,total=0;
                        foreach(var (key,part) in priorActor.Pose.Primitives)
                        {
                            if(!part.Positions.SequenceEqual(reverseSecond.Pose.Primitives[key].Positions)||
                                part.Positions.Count!=secondMid.Pose.Primitives[key].Positions.Count)
                                throw new InvalidDataException("Second actor failed reverse seek.");
                            foreach(var (a,b) in part.Positions.Zip(secondMid.Pose.Primitives[key].Positions))
                            {
                                ct.ThrowIfCancellationRequested();
                                if(!float.IsFinite(a.LengthSquared())||!float.IsFinite(b.LengthSquared()))throw new InvalidDataException("Nonfinite second actor.");
                                total++;if(Vector3.DistanceSquared(a,b)>1e-10f)moving++;
                            }
                        }
                        if(moving==0)throw new InvalidDataException("Second character did not move.");
                        var startPose=await group.GetStoredLayoutAsync(first,ct);
                        var mid=await group.GetStoredLayoutAsync(later,ct);
                        var last=await group.GetStoredLayoutAsync(predecessor,ct);
                        var back=await group.GetStoredLayoutAsync(reverse,ct);
                        var secondOrigin=one?new Vector3(-9.251123f,.115596f,25.543406f):new Vector3(-25.123365f,.111239f,21.237455f);
                        if(startPose.SecondActorFromInPlace is not {} matrix||
                            !(Vector3.Distance(matrix.Translation,secondOrigin)<.0001f)||matrix!=back.SecondActorFromInPlace||startPose.CameraLeadBounds!=back.CameraLeadBounds||
                            mid.SecondActorFromInPlace==null||mid.SecondActorFromInPlace==matrix||last.SecondActorFromInPlace==null||
                            startPose.ActorFromInPlace==matrix||plan.CoverageLabel!="Partial roles · 4 of 5")
                            throw new InvalidDataException("Second origin/clock or reverse pose is unqualified.");
                        Console.WriteLine($"PASS SECOND {entry.Script.Ordinal}/{entry.ListStart} start={matrix.Translation} later={mid.SecondActorFromInPlace.Value.Translation} vertices={moving}/{total} {plan.CoverageLabel}");
                        Vector3[] expected=one?[new(-13.24834f,.115577f,24.89691f),new(-13.23466f,.954332f,25.18820f),new(-13.24835f,.988390f,24.89691f)]:
                            [new(-26.25595f,.111257f,17.34992f),new(-26.51308f,.950035f,17.48734f),new(-26.25588f,.984069f,17.34990f)];
                        var origins=startPose.ItemOwners.Prepend(startPose.ActorFromInPlace).Select(m=>m.Translation).ToArray();
                        if(origins.Length!=3||origins.Zip(expected).Any(p=>!(Vector3.Distance(p.First,p.Second)<.0001f))||
                            startPose.AddressId!=(one?0x4AE46D34BE7AFD4DUL:0x8B1A1975F0F40653UL)||startPose.AddressSource!=entry.Script||
                            startPose.Group!=null||startPose.Collection!=null||mid.ActorFromInPlace==startPose.ActorFromInPlace||
                            startPose.ActorFromInPlace!=back.ActorFromInPlace||!startPose.ItemOwners.SequenceEqual(back.ItemOwners)||
                            startPose.ItemOwners.Zip(mid.ItemOwners).Any(p=>p.First==p.Second)||last.TimelineSeconds!=predecessor.TimelineSeconds)
                            throw new InvalidDataException("Local stored owner, provenance or reverse seek failed.");
                        for(int i=0;i<2;i++)
                        {
                            var frame=first.Items[i];var other=later.Items[i];
                            if(frame.PrimitiveTransforms.All(p=>p.Value==other.PrimitiveTransforms[p.Key]))
                                throw new InvalidDataException("Expected independently moving prop transforms.");
                            foreach(var part in group.ItemGeometries[i].Primitives)
                            {
                                var v=part.Positions[0];var m=frame.PrimitiveTransforms[part.Key];
                                if(!(Vector3.Distance(Vector3.Transform(v,startPose.FromRigidHierarchy(m)),Vector3.Transform(Vector3.Transform(v,m),startPose.Address))<.0001f))
                                    throw new InvalidDataException("Local owner applied twice.");
                            }
                        }
                        Console.WriteLine($"PASS LOCAL {entry.Script.Ordinal}/{entry.ListStart} origins={string.Join(" | ",origins)} actor={mid.ActorFromInPlace.Translation} items={string.Join(" | ",mid.ItemOwners.Select(m=>m.Translation))} reverse and predecessor verified");
                    }
                    if(!ReferenceEquals(first.Plan,plan)||first.TimelineSeconds!=plan.Start||predecessor.TimelineSeconds!=Math.BitDecrement(plan.End)||
                        first.ActorClip!=plan.Actor.ExactRow!.Clip||first.ActorPose.Revision!=entry.Revision||
                        first.Items.Count!=plan.Items.Count||later.Items.Count!=first.Items.Count||reverse.Items.Count!=first.Items.Count||
                        group.ItemGeometries.Count!=first.Items.Count||first.ActorPose.Primitives.Count==0||
                        first.ActorSourceSeconds!=reverse.ActorSourceSeconds)
                        throw new InvalidDataException("Group frame source/clock receipt differs.");
                    int vertices=0,changed=0;var propChanges=new List<string>();
                    foreach(var (key,primitive) in first.ActorPose.Primitives)
                    {
                        var next=later.ActorPose.Primitives[key];var back=reverse.ActorPose.Primitives[key];
                        if(!primitive.Positions.SequenceEqual(back.Positions)||primitive.Positions.Count!=next.Positions.Count)
                            throw new InvalidDataException("Group reverse actor pose or extent changed.");
                        foreach(var pair in primitive.Positions.Zip(next.Positions))
                        {
                            ct.ThrowIfCancellationRequested();
                            if(!float.IsFinite(pair.First.X)||!float.IsFinite(pair.First.Y)||!float.IsFinite(pair.First.Z)||
                                !float.IsFinite(pair.Second.X)||!float.IsFinite(pair.Second.Y)||!float.IsFinite(pair.Second.Z))
                                throw new InvalidDataException("Nonfinite group actor vertex.");
                            vertices++;if(System.Numerics.Vector3.DistanceSquared(pair.First,pair.Second)>1e-10)changed++;
                        }
                    }
                    for(int i=0;i<first.Items.Count;i++)
                    {
                        var a=first.Items[i];var b=later.Items[i];var c=reverse.Items[i];var last=predecessor.Items[i];
                        var expected=plan.Items[i];
                        if(a.Plan!=expected||b.Plan!=expected||c.Plan!=expected||last.Plan!=expected||
                            a.Clip!=expected.Item.ExactRow!.Clip||!float.IsFinite(a.SourceSeconds)||!float.IsFinite(b.SourceSeconds)||!float.IsFinite(last.SourceSeconds)||
                            a.SourceSeconds!=c.SourceSeconds||a.PrimitiveTransforms.Count!=group.ItemGeometries[i].Primitives.Count||
                            a.PrimitiveTransforms.Count!=b.PrimitiveTransforms.Count||
                            a.PrimitiveTransforms.Any(p=>p.Value!=c.PrimitiveTransforms[p.Key]))
                            throw new InvalidDataException("Group item identity, extent or reverse pose changed.");
                        int moved=a.PrimitiveTransforms.Count(p=>p.Value!=b.PrimitiveTransforms[p.Key]);
                        propChanges.Add($"{expected.ItemLink.Target.StoredObjectLabel}:{moved}/{a.PrimitiveTransforms.Count}");
                    }
                    bool refused=false;try{using var invalid=group.SampleAt(plan.End,ct);}catch(ArgumentOutOfRangeException){refused=true;}
                    if(!refused)throw new InvalidDataException("Group exclusive endpoint not refused.");
                    Console.WriteLine($"ACTUAL GROUP {entry.Script.Ordinal}/{entry.ListStart} {entry.DisplayName} actor={plan.Actor.ExactRow.RoleName} items={plan.Items.Count} interval=[{plan.Start},{plan.End}) verticesChanged={changed}/{vertices} itemTransformsChanged={string.Join(",",propChanges)} reverseExact=True endRefused=True");
                    groupOpened++;
                }
                catch(Exception e)when(e is InvalidDataException or IOException or InvalidOperationException or OperationCanceledException or ArchiveException)
                {Console.WriteLine($"GROUP NOT QUALIFIED {entry.Script.Ordinal}/{entry.ListStart}: {e.GetType().Name}: {e.Message}");}
                finally{if(budget.UsedBytes!=before)throw new InvalidDataException("Actual group session ledger leaked.");}
            }
            Console.WriteLine($"ACTUAL GROUP opened={groupOpened}/{selectedGroups.Length}");
            if(selectedGroups.Length==0||groupOpened!=selectedGroups.Length)throw new InvalidDataException("Exact selected real group proof failed.");

        }
        foreach(var item in counts.OrderBy(x=>x.Key))Console.WriteLine($"{item.Key} = {item.Value}");
        Console.WriteLine($"Budget final {budget.UsedBytes}; peak {budget.PeakBytes}; admitted {admitted}; elapsed {watch.Elapsed.TotalSeconds:F2}s");
        if(budget.UsedBytes!=0)throw new InvalidDataException("Mixed corpus memory ledger leaked.");
    }
}
