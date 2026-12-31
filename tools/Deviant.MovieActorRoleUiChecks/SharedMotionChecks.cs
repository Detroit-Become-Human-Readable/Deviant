using System.IO;
using System.Windows;
using System.Windows.Controls;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Deviant.Formats.Narrative;
using SpanReceipt=Deviant.Browser.CinematicSequenceSession.SharedMotionSpan;
using CheckedSpan=Deviant.Browser.CinematicSequenceSession.CoverageCheckedInterval;
using Slot=Deviant.Browser.CinematicSequenceSession.SlotFrame;

partial class Program
{
    // Metadata only. No playback, rig or placement inference from a timeline action.
    static async Task CheckSharedClockMetadataAsync(string path)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token=deadline.Token;
        long charged=0;
        void Admit(string stage,long bytes)
        {
            token.ThrowIfCancellationRequested();
            if(bytes<0||bytes>64L*1024*1024-charged)throw new InvalidDataException($"Read limit at {stage}.");
            charged+=bytes;
        }
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(Admit);
        path=ArchiveReader.ResolveIndex(path);
        if(new FileInfo(path).Length!=10465049)throw new InvalidDataException("Index extent changed.");
        Admit("IndexOpen",2L*10465049);
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        if(!source.IndexStamp.Reliable||source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4")
            throw new InvalidDataException("Index revision changed.");
        var resolver=new ArchiveResourceResolver(source);
        var reader=new MovieTimelineReader();
        async Task<(byte[],MovieAliasEvidence)> Read(int ordinal,uint id,string sha)
        {
            var record=source.Records[ordinal];
            if(record.Ordinal!=ordinal||record.Id!=id||record.Type!=4288||record.StoredSize is <=0 or >1048576||
                record.Validity!=Deviant.Core.ResourceValidity.Valid||source.Records.Count(r=>r.Type==4288&&r.Id==id)!=1)
                throw new InvalidDataException("Script metadata changed.");
            var identity=new ResourceIdentity(source.IndexContentId,ordinal);
            var bytes=await resolver.ReadAsync(identity,0,checked((int)record.StoredSize),token);
            if(RootHash(bytes)!=sha)throw new InvalidDataException("Script hash mismatch.");
            MovieCinematicBulkIndex.ParseOuterReferences(bytes,out int body);
            var trailer=MovieCinematicBulkIndex.FindTrailer(bytes,body,token)??throw new InvalidDataException("Missing trailer.");
            var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
            var payload=bytes.AsMemory(trailer+6,bytes.Length-trailer-9);
            var document=new QdPropertyValueReader().Read(payload,identity,revision,new(identity,trailer+6,payload.Length),
                [new(record.VolumeName,record.Offset,record.StoredSize,sha)],new(MaximumPayloadBytes:MovieTimelineReader.MaximumBulkInputBytes,
                    MaximumNodes:200_000,MaximumEdges:500_000,MaximumRetainedBytes:96L*1024*1024),token).Value
                ??throw new InvalidDataException("Script properties unavailable.");
            var aliases=MovieAliasEvidenceReader.FromProperties(document,token);
            if(!aliases.Qualified)throw new InvalidDataException(aliases.Diagnostic);
            InspectFallbacks(document,aliases,ordinal==232613?
                [(0x71C799595C6238FB,0x5D3B822D4E4592CE),(0x05C4B3C40EE300D5,0x6EAF8C26FB4CDF67),(0x75B41EF6A8DF2655,0x9C97E71285B621CE)]:
                [(0xB04C43DB9A9F426B,0xEA0DF6290D717B7E)]);
            return (bytes,aliases);
        }
        static string Alias(MovieAliasEvidence aliases,ulong key)
        {
            var result=aliases.Resolve(key);
            if(result.Status!=MovieAliasResolutionStatus.Unique)return result.Status.ToString();
            var entry=result.Candidates.Single();
            return $"{entry.StoredName} key={key:X16} nested={entry.NestedKey.Status}/{entry.NestedKey.Key:X16} context={entry.NestedKey.Context.Status}";
        }
        static void Report(MovieAliasEvidence aliases,IEnumerable<MovieTimelineAction> actions)
        {
            foreach(var g in actions.GroupBy(a=>a.StoredAliasKeys!.Value))
                Console.WriteLine($"{g.Count()} actions: {Alias(aliases,g.Key.Primary)} relative={Alias(aliases,g.Key.Secondary)} parent={Alias(aliases,g.Key.ParentEntity)} modes={string.Join(',',g.Select(a=>a.AnimationPlaybackProfile?.RawMpaaMode).Distinct())}");
        }
        var (script,aliases)=await Read(232613,16453,"75e332e1cdffdc81d5a36cc1d48dde04626603a3c5c992fc456e8bec166ec71b");
        var doc=reader.DecodePrefix(4288,script,16919,60241,token);
        if(!doc.Complete||doc.Actions.Count!=86||doc.ListSha256!="4983157d7a07eec34cedf84a10d2a209addd108df5a80c47503527d3d1a69dd6")
            throw new InvalidDataException("List changed.");
        var animation=doc.Actions.Where(a=>a.AnimationReference is not null).ToArray();
        Report(aliases,animation);
        ulong[] roles=[0xE24E912719812319UL,0x66C13C05F53E1BD0UL,0x8005BFC839F67632UL];
        var plan=CinematicIntervalSweep.Plan(animation.Select(a=>new CinematicIntervalSweep.Action(a.Index,
            a.StoredAliasKeys?.Primary??0,a.PhysicalTiming.StartSeconds,a.PhysicalTiming.EndSeconds)).ToArray(),0,
            animation.Max(a=>a.PhysicalTiming.EndSeconds)!.Value,token);
        int shared=0;
        foreach(var interval in plan.Where(i=>!i.UnknownRoleActive&&roles.All(i.UniqueActions.ContainsKey)))
        {
            // Independently intersect all raw action clocks, including duplicate active actions.
            var selected=roles.Select(role=>animation.Single(a=>a.StoredAliasKeys?.Primary==role&&
                (a.PhysicalTiming.StartSeconds is not double start||start<interval.End)&&
                (a.PhysicalTiming.EndSeconds is not double end||end>interval.Start))).ToArray();
            if(!selected.Select(a=>a.Index).SequenceEqual(roles.Select(r=>interval.UniqueActions[r]))||
                selected.Any(a=>a.PhysicalTiming.StartSeconds>interval.Start||a.PhysicalTiming.EndSeconds<interval.End))
                throw new InvalidDataException("Individual source clocks disagree with sweep.");
            var span=new SpanReceipt(interval.Start,interval.End,selected[0].Index,selected[1].Index,selected[2].Index);
            if(!span.Matches([81,83,84])||selected.Any(a=>a.StoredAliasKeys?.Secondary!=0x71C799595C6238FB||
                a.StoredAliasKeys?.ParentEntity!=0||AuthoredCinematicSegmentSpec.FromAction(a) is null))
                throw new InvalidDataException("Shared stored reference differs.");
            if(span.Wrap(span.End)!=interval.Start||span.Wrap(Math.BitDecrement(span.End))!=Math.BitDecrement(span.End))
                throw new InvalidDataException("Shared interval crossed a stored boundary.");
            Console.WriteLine($"Three unique roles {interval.Start:R}..{interval.End:R} actions {string.Join(',',selected.Select(a=>a.Index))}");
            shared++;
        }
        if(shared==0)throw new InvalidDataException("No shared clock witness.");
        var (broom,broomAliases)=await Read(129357,11631,"bf93aab8f559b4271744a1f568477ac4087daf0936945e0c2af22644c42d2ccb");
        var prop=reader.DecodeActionFromSnapshot(4288,broom,731,token);
        if(prop.EndOffset!=1098||prop.AnimationReference!=new MovieTypedReference(2033,14214)||
            prop.StoredAliasKeys!=new MovieAnimationAliasKeys(0xB04C43DB9A9F426B,0xE06FE6C0B116ECD5,0))
            throw new InvalidDataException("Prop control differs.");
        Report(broomAliases,[prop]);
        token.ThrowIfCancellationRequested();
        Console.WriteLine($"PASS {shared} common timing intervals and separate rigid reference control, {charged} bytes. No pose or placement claim.");
    }

    // Exact GC_ALIAS.FallBackAliasTarget declarations only. Do not substitute them for a runtime choice.
    static void InspectFallbacks(QdPropertyValueDocument doc,MovieAliasEvidence aliases,(ulong Key,ulong Target)[] expected)
    {
        var nodes=doc.Nodes.ToDictionary(n=>n.NodeId);
        var children=doc.ChildEdges.ToLookup(e=>e.ParentNodeId,e=>nodes[e.TargetNodeId]);
        var objects=doc.Nodes.Where(n=>n.Kind==QdPropertyValueKind.Object).ToArray();
        QdPropertyValueNode? Field(QdPropertyValueNode obj,uint hash)=>children[obj.NodeId].SingleOrDefault(n=>n.PropertyNameHash==hash);
        QdPropertyValueNode[] Items(QdPropertyValueNode obj,uint hash)=>Field(obj,hash) is {Kind:QdPropertyValueKind.Array} array
            ?children[array.NodeId].Where(n=>n.Kind==QdPropertyValueKind.Object).ToArray():[];
        foreach(var (key,expectedId) in expected)
        {
            var alias=aliases.Resolve(key).Candidates.Single();
            if(alias.NestedKey.Status!=MovieAliasNestedKeyStatus.Unavailable)throw new InvalidDataException("Unexpected primary alias target.");
            var owner=objects.Single(o=>Field(o,0x0004EBF4)?.ValueExtent?.Offset==alias.ValueOffset);
            var gc=Items(owner,0x076023F3).Single(o=>Field(o,0x04F8E898)?.NumericBits==0x093609D3);
            var fallback=Items(gc,0x08FD4173).SingleOrDefault(o=>Field(o,0x0069ED58)?.NumericBits==0x050DC364&&Field(o,0x04F8E898)?.NumericBits==0x0DDDAA74);
            if(fallback is null||Field(fallback,0x090BADA4) is not {RawValueBytes.Length:8,NumericBits:ulong id}||id==0||
                Field(fallback,0x0A65ACB4) is not ({Kind:QdPropertyValueKind.String,StringIsValidUtf8:true,StringDisplay:""} or
                    {Kind:QdPropertyValueKind.SignedInteger,SignedIntegerValue:0}))
                throw new InvalidDataException($"No explicit local fallback for {key:X16}");
            var target=objects.SingleOrDefault(o=>Field(o,0x0004EBF4) is {RawValueBytes.Length:8} value&&value.NumericBits==id);
            if(target is null||id!=expectedId)throw new InvalidDataException("Fallback declaration changed.");
            var component=Items(target,0x076023F3).Single();
            bool prop=key==0xB04C43DB9A9F426B;
            if(Field(component,0x04F8E898)?.NumericBits!=(prop?0x08DE9AD5UL:0x058DD3B3UL))
                throw new InvalidDataException("Fallback component type changed.");
            Console.WriteLine($"Fallback {key:X16} -> {id:X16}, component {Field(component,0x04F8E898)?.NumericBits:X8}, target offset {target.OwnExtent.Offset}");
            // Observed shape on all three references: 06CCD6A3 -> 0859AD0D/0FB1FD4D
            // -> 06A0AB2E/0AD40314 (X,Y,Z,W), 06A8ABCE/010C1DB3 (Head,Pitch,Roll),
            // 00599825/0AD40314 (no stored axes). The ids match Transform/GCP_TRANSFORM,
            // Position/GCA_VECTOR4, Rotation/GCA_EULER_ANGLES and Scale/GCA_VECTOR4 by
            // ELF field hash. This does not prove runtime fallback selection, units or composition.
            var visited=new HashSet<string>();
            void Describe(QdPropertyValueNode node,int depth)
            {
                if(depth>8||!visited.Add(node.NodeId)||visited.Count>160)return;
                var parts=children[node.NodeId].ToArray();
                if(parts.Length==0)return;
                Console.WriteLine($"  {depth} {node.PropertyNameHash:X8} ({Field(node,0x04F8E898)?.NumericBits:X8}/{Field(node,0x0069ED58)?.NumericBits:X8}) "+
                    string.Join(' ',parts.GroupBy(p=>(p.PropertyNameHash,p.Kind,p.ChildCount,p.PackedElementCount,p.PackedElementWidth))
                        .Select(g=>$"{g.Key.PropertyNameHash:X8}:{g.Key.Kind}[{g.Key.ChildCount??g.Key.PackedElementCount}]{g.Key.PackedElementWidth}x{g.Count()}")));
                foreach(var child in parts)Describe(child,depth+1);
            }
            Describe(target,0);
        }
    }

    sealed class TimedActors(int count,RenderAssetSnapshot snapshot,Func<int,double,bool,CancellationToken,Slot> prepare):ICutscenePreviewSource,ICinematicRigLayoutSource
    {
        public string Name=>"Shared interval";
        public IReadOnlyList<CutscenePreviewActor> PreviewActors {get;}=Enumerable.Range(1,count).Select(i=>new CutscenePreviewActor($"Actor {i}",snapshot)).ToArray();
        public double KnownStart=>4;
        public double KnownEnd=>5;
        public double Start=>4.25;
        public double End=>4.5;
        public bool HasStoredClock=>true;
        public bool HasExperimentalOverlapCandidate=>false;
        public int UnspecifiedEnds=>0;
        public int OmittedStoredRoles=>0;
        public SpanReceipt InitialSharedMotion=>new(Start,End,1,2,count==3?3:null);
        public bool WrongAction,WrongPlacement,InvalidTransform;
        public int RigReads,RigReleases;
        public Func<CancellationToken,Task>? DelayRig;
        public void ReleaseRigLayout()=>RigReleases++;
        public async Task<CinematicRigLayout> GetRigLayoutAsync(ICutscenePreviewFrame frame,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();RigReads++;
            if(Interlocked.Exchange(ref DelayRig,null) is {} delay)await delay(token);
            if(frame.Slots.Any(x=>x?.Pose.StoredRootMotionSource==null))throw new InvalidDataException("No common pose.");
            var rigs=frame.Slots.Select((x,i)=>new CinematicRigPose(System.Numerics.Matrix4x4.Identity,
                [new(i,0,0),new(i,x!.SourceSeconds,0)],[new(1,0,null),new(2,1,0)])
                {Placement=new(x.Pose.Revision,x.Clip,x.ActionIndex,WrongPlacement&&i==0?0:x.SourceSeconds,
                    InvalidTransform?System.Numerics.Matrix4x4.Identity with{M41=float.NaN}:System.Numerics.Matrix4x4.Identity)}).ToArray();
            return new CinematicRigLayout(1,System.Numerics.Matrix4x4.Identity,rigs);
        }
        public Task<ICutscenePreviewFrame> SamplePreviewAsync(double elapsed,bool experimental,bool inPlace,CancellationToken token)
        {
            var slots=new Slot?[count];
            try
            {
                if(elapsed>=.25&&elapsed<.5)
                    for(int i=0;i<count;i++)slots[i]=prepare(i+1+(WrongAction?4:0),elapsed+i*.125,inPlace,token);
                return Task.FromResult<ICutscenePreviewFrame>(new DirectedFrame(KnownStart+elapsed,slots));
            }
            catch{foreach(var slot in slots)slot?.Pose.Dispose();throw;}
        }
    }

    static async Task CheckSharedMotionAsync(RenderAssetSnapshot snapshot,Func<int,double,bool,CancellationToken,Slot> prepare)
    {
        static CheckedSpan Row(int start,params int?[] actions)=>new(start,start+1,actions.Select(a=>a.HasValue).ToArray(),new string?[actions.Length]){Actions=actions};
        var ranges=CinematicSequenceSession.SharedMotion([Row(1,1,2),Row(2,1,2),Row(3,null,2),Row(4,1,2),Row(5,3,2)],2);
        if(!ranges.SequenceEqual([new SpanReceipt(1,3,1,2,null),new(4,5,1,2,null),new(5,6,3,2,null)])||
            ranges[0].Wrap(7.125)!=1.125||ranges[0].Wrap(3)!=1||ranges[0].Wrap(Math.BitDecrement(3))!=Math.BitDecrement(3)||
            CinematicSequenceSession.SharedMotion([Row(1,1,2,null),Row(2,1,2,2)],3).Count!=0||
            CinematicSequenceSession.SharedMotion([Row(2,1,2),Row(1,2,3)],2).Count!=0)
            throw new Exception("Shared action range, partial role, duplicate, wrap or gap error.");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        foreach(int count in new[]{2,3})
        {
            var source=new TimedActors(count,snapshot,prepare);
            var uploads=new List<(int Tile,ulong Serial)>();
            await using var window=new CutsceneSequencePreviewWindow(source,null,deadline.Token,(_,_,_)=>Task.CompletedTask,
                (i,p,ct)=>{ct.ThrowIfCancellationRequested();uploads.Add((i,p.Sequence));return Task.FromResult(true);});
            await window.InitializeAsync();
            var picker=window.SharedMotionPicker;
            if(window.IsVisible||picker.SelectedIndex!=0||picker.Items.Count!=2||picker.Visibility!=Visibility.Visible)throw new Exception("Shared picker default.");
            await window.SeekAsync(.75);
            if(!window.ActorTilesBlank)throw new Exception("Pose retained outside shared motion.");
            picker.SelectedIndex=1;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            if(window.PublishedTimelineSeconds!=4.25||!source.InitialSharedMotion.Matches(window.PublishedActorActions)||
                !window.PublishedSourceSeconds.SequenceEqual(Enumerable.Range(0,count).Select(i=>.25f+i*.125f)))
                throw new Exception("Shared seek lost independent source clocks.");
            await window.SetStoredRootMotionAsync(true);
            if(window.PublishedRootMotionSources.Any(x=>x?.Ordinal!=3))throw new Exception("Owner identity changed.");
            await window.SetStoredRootMotionAsync(false);
            if(window.PublishedRootMotionSources.Any(x=>x!=null)||picker.SelectedIndex!=1)throw new Exception("Loop reset or owner survived.");
            if(source.RigReads!=0||window.SharedRigCheckBox.IsChecked==true)throw new Exception("Shared rig was not opt-in.");
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool cancelled=false;
            source.DelayRig=async ct=>{
                entered.SetResult();
                try{await Task.Delay(TimeSpan.FromSeconds(3),ct);}
                catch(OperationCanceledException)when(ct.IsCancellationRequested){cancelled=true;}
            };
            window.SharedRigCheckBox.IsChecked=true;
            await entered.Task.WaitAsync(deadline.Token);
            window.SharedRigCheckBox.IsChecked=false;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            if(!cancelled||window.PublishedRigLayout!=null||source.RigReleases!=1||window.ActorTilesBlank)
                throw new Exception("Cancelled first layout leaked a stale frame or session.");
            var startUploads=uploads.Count;
            window.SharedRigCheckBox.IsChecked=true;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            if(window.PublishedRigLayout?.Poses.Count!=count||window.StoredRootMotionCheckBox.IsEnabled||
                window.ExperimentalOverlapCheckBox.IsEnabled||uploads.Count!=startUploads)throw new Exception("Shared rig was mixed with isolated pose uploads.");
            if(window.PublishedMeshVertices!=0||window.SolidActorsCheckBox.IsChecked==true)throw new Exception("Mesh layer not opt-in.");
            window.SolidActorsCheckBox.IsChecked=true;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            if(window.PublishedMeshVertices!=3*count)throw new Exception("Missing shared mesh frame.");
            if(window.NativeMaterialsCheckBox.Visibility!=Visibility.Visible||window.NativeMaterialsCheckBox.IsChecked==true)
                throw new Exception("Native materials were not opt-in.");
            window.NativeMaterialsCheckBox.IsChecked=true;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            if(window.PublishedMeshVertices!=3*count||!window.MaterialStatus.Contains("Using actor colors"))
                throw new Exception("Missing material service did not disclose actor color fallback.");
            var message=(TextBlock)typeof(CutsceneSequencePreviewWindow).GetField("materialStatus",
                System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
            foreach(bool light in new[]{true,false})
            {
                var foreground=light?System.Windows.Media.Brushes.Black:System.Windows.Media.Brushes.White;
                window.Resources["WindowForeground"]=foreground;
                window.Resources["WindowBackground"]=light?System.Windows.Media.Brushes.White:System.Windows.Media.Brushes.Black;
                if(!ReferenceEquals(message.Foreground,foreground)||!ReferenceEquals(window.NativeMaterialsCheckBox.Foreground,foreground)||
                    message.TextWrapping!=TextWrapping.Wrap||message.Visibility!=Visibility.Visible)
                    throw new Exception("Material controls failed to follow the window palette.");
            }
            window.NativeMaterialsCheckBox.IsChecked=false;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            if(window.MaterialStatus!=""||window.PublishedMeshVertices!=3*count)throw new Exception("Stale material status.");
            var budget=snapshot.MemoryBudget;
            using(budget.Reserve(budget.MaximumBytes-budget.UsedBytes-50000,"shared mesh pressure"))
            {
                await window.SeekAsync(.3);
                if(window.PublishedMeshVertices!=0||window.PublishedRigLayout==null||budget.CategoryUsage.ContainsKey("shared actor meshes"))
                    throw new Exception("Mesh pressure did not fall back to current rigs.");
            }
            source.WrongPlacement=true;
            await window.SeekAsync(.35);
            if(window.PublishedMeshVertices!=0||window.PublishedRigLayout==null)throw new Exception("Accepted wrong source time.");
            source.WrongPlacement=false;
            source.InvalidTransform=true;
            await window.SeekAsync(.3);
            if(window.PublishedMeshVertices!=0||window.PublishedRigLayout==null)throw new Exception("Accepted invalid actor transform.");
            source.InvalidTransform=false;
            entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancelled=false;
            source.DelayRig=async ct=>{
                entered.SetResult();
                try{await Task.Delay(TimeSpan.FromSeconds(3),ct);}
                catch(OperationCanceledException)when(ct.IsCancellationRequested){cancelled=true;}
            };
            var pendingMesh=window.SeekAsync(.4);
            await entered.Task.WaitAsync(deadline.Token);
            await window.SeekAsync(.25);
            await pendingMesh;
            if(!cancelled||window.PublishedRigLayout?.Poses[0].Joints[1].Y!=.25f||window.PublishedMeshVertices!=3*count)throw new Exception("Stale layout after backwards seek.");
            var published=window.PublishedSequence;
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while(window.PublishedSequence<published+4||window.PublicationPending)
            {
                if(window.LastFailure is {} failed)throw new Exception(failed);
                await Task.Delay(5,deadline.Token);
            }
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(window.PublishedMeshVertices!=3*count||!source.InitialSharedMotion.Matches(window.PublishedActorActions))
                throw new Exception("Mesh playback lost a synchronized actor.");
            window.SolidActorsCheckBox.IsChecked=false;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            if(window.PublishedMeshVertices!=0||window.PublishedRigLayout==null||budget.CategoryUsage.ContainsKey("shared actor meshes"))
                throw new Exception("Mesh switch-off retained a frame.");
            window.SolidActorsCheckBox.IsChecked=true;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            await window.SeekAsync(.55);
            if(window.PublishedRigLayout!=null||!window.ActorTilesBlank||window.PublishedMeshVertices!=0||
                snapshot.MemoryBudget.CategoryUsage.ContainsKey("shared actor meshes"))throw new Exception("Shared rig or mesh leaked into gap.");
            window.SharedRigCheckBox.IsChecked=false;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            if(window.PublishedRigLayout!=null||source.RigReleases!=2||!window.StoredRootMotionCheckBox.IsEnabled)
                throw new Exception("Shared rig toggle retained its inputs.");
            picker.SelectedIndex=1;
            while(window.PublicationPending)await Task.Delay(5,deadline.Token);
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            double previous=4.25;int wraps=0;
            while(wraps<2)
            {
                await Task.Delay(10,deadline.Token);
                if(window.LastFailure is {} error)throw new Exception(error);
                if(window.PublicationPending||window.PublishedTimelineSeconds is not double t)continue;
                if(t<4.25||t>=4.5||!source.InitialSharedMotion.Matches(window.PublishedActorActions)||
                    !window.PublishedSourceSeconds.SequenceEqual(Enumerable.Range(0,count).Select(i=>(float)(t-4+i*.125)))||
                    uploads.Count(u=>u.Serial==window.PublishedSequence)!=count)throw new Exception("Actor clocks drifted while looping.");
                if(t<previous)wraps++;
                previous=t;
            }
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.SeekAsync(.5);
            if(!window.ActorTilesBlank||picker.SelectedIndex!=0)throw new Exception("Loop did not release at exclusive end.");
            source.WrongAction=true;
            int before=uploads.Count;
            picker.SelectedIndex=1;
            while(window.LastFailure is null)await Task.Delay(5,deadline.Token);
            if(!window.ActorTilesBlank||picker.SelectedIndex!=0||uploads.Count!=before)throw new Exception("Wrong action published.");
        }
        Console.WriteLine("PASS unshown 2/3 actor loop selection, independent clocks, owner reset, half-open gaps and action mismatch.");
        CheckRigTransform();
        Console.WriteLine("PASS shared rig opt-in, backward seek, release, unavailable gap, address convention and noncommuting placement controls.");
        Console.WriteLine("PASS shared actor meshes for two and three actors, memory refusal, time mismatch, pending seek cancellation, switch-off and release.");
        Console.WriteLine("PASS native material option defaults off, follows light/dark palette, reports missing service and restores actor colors.");
    }
}
