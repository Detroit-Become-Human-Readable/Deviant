using System.Numerics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One independently timed occurrence. The owning scene batch retains the mesh and source leases.</summary>
public sealed class CinematicSceneObjectAction
{
    internal EnvironmentRolePreview Preview {get;}
    public CinematicActionReference Row {get;}
    public GeometryAsset Geometry=>Preview.Geometry;
    public SceneAuthoredPathReceipt Occurrence=>Preview.Occurrence;
    public AuthoredCinematicSegment Clock=>Preview.PreviewSegment;
    public SceneObjectAnchor Anchor {get;}
    public float MaximumMatrixError {get;}
    public CinematicSceneReference? SceneReference {get;}
    public string? ReferenceRefusal=>SceneReference==null?Preview.ReferenceRefusal:null;
    private readonly Matrix4x4 owner,correction;

    internal CinematicSceneObjectAction(EnvironmentRolePreview preview,CinematicActionReference row,SceneObjectAnchor kind,
        Matrix4x4 root,Matrix4x4 adjustment,float error)
    {
        Preview=preview;Row=row;Anchor=kind;owner=root;correction=adjustment;MaximumMatrixError=error;
        SceneReference=preview.ReferenceFor(root*adjustment);
    }

    internal CinematicSceneObjectPose Sample(double timeline,CancellationToken token)
    {
        var seconds=Clock.SourceSeconds(timeline-Clock.TimelineStart);
        var world=Preview.WorldPose(seconds,token);
        if(world[0]!=owner)throw new InvalidDataException("The scene object root changed.");
        var matrices=new Dictionary<string,Matrix4x4>(StringComparer.Ordinal);
        foreach(var part in Geometry.Primitives)
        {
            token.ThrowIfCancellationRequested();
            var isolated=Preview.PrimitiveWorld(part.Key,world);
            var placed=Anchor==SceneObjectAnchor.FixedClipRoot?isolated:isolated*correction;
            if(!MixedPreviewFrameSampler.ValidItemMatrix(placed)||!matrices.TryAdd(part.Key,placed))
                throw new InvalidDataException("Invalid scene object primitive.");
        }
        return new(this,seconds,matrices.AsReadOnly());
    }
}

public sealed record CinematicSceneObjectPose(CinematicSceneObjectAction Action,float SourceSeconds,
    IReadOnlyDictionary<string,Matrix4x4> Matrices);

/// <summary>Optional overlay for one verified absolute-owner session. Never changes its base plan or frames.</summary>
public sealed class CinematicMixedSceneObjects:IDisposable
{
    private readonly CinematicMixedPreviewGroupPlan plan;
    private readonly Action ensureCurrent;
    private readonly List<IDisposable> held;
    private bool disposed;
    public IReadOnlyList<CinematicSceneObjectAction> Actions {get;}
    public IReadOnlyList<string> Omitted {get;}
    public int RoleCount {get;}

    public Task<CinematicMaterialBindings> OpenObjectMaterialsAsync(NativeModelSession models,
        CinematicSceneObjectAction action,CancellationToken token=default)
    {
        if(!Actions.Any(a=>ReferenceEquals(a,action)))throw new InvalidDataException("Foreign scene action.");
        return CinematicMaterialBindings.OpenObjectAsync(models,action.Preview,EnsureCurrent,token);
    }

    internal CinematicMixedSceneObjects(CinematicMixedPreviewGroupPlan plan,List<CinematicSceneObjectAction> actions,
        List<string> omitted,List<IDisposable> held,Action ensureCurrent)
    {
        this.plan=plan;this.ensureCurrent=ensureCurrent;this.held=held;
        Actions=actions.AsReadOnly();Omitted=omitted.AsReadOnly();
        RoleCount=actions.Select(a=>a.Row.Keys.Primary).Distinct().Count();
    }

    public void EnsureCurrent()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        ensureCurrent();
        foreach(var a in Actions)a.Preview.CheckSceneClip();
    }

    public IReadOnlyList<CinematicSceneObjectPose> Sample(CinematicMixedPreviewGroupFrame frame,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!ReferenceEquals(frame.Plan,plan)||!plan.Contains(frame.TimelineSeconds)||frame.ActorPose.Revision!=plan.Entry.Revision)
            throw new InvalidDataException("Foreign scene object frame.");
        EnsureCurrent();
        var result=new List<CinematicSceneObjectPose>(RoleCount);
        foreach(var action in Actions)
            if(action.Clock.TimelineStart<=frame.TimelineSeconds&&frame.TimelineSeconds<action.Clock.TimelineEnd)
                result.Add(action.Sample(frame.TimelineSeconds,token));
        token.ThrowIfCancellationRequested();
        return result.AsReadOnly();
    }

    public void Dispose()
    {
        if(disposed)return;disposed=true;
        for(int i=held.Count-1;i>=0;i--)held[i].Dispose();
        held.Clear();
    }
}

public sealed partial class CinematicMixedPreviewGroupSession
{
    public async Task<CinematicMaterialBindings> OpenItemMaterialsAsync(NativeModelSession models,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();EnsureCurrent();
        if(!Plan.AbsoluteCandidate||placement.Items is not [{OwnerOnly:true} item]||
            item.Geometry!=ItemGeometries[0]||item.Catalog!=Plan.Items[0].ItemLink.Model.Catalog)
            throw new InvalidDataException("The material preview requires one verified absolute item.");
        var resources=new List<IDisposable>();
        try
        {
            // Keep shader verification leases scoped to this toggle, not the long-lived item container.
            var original=item.MaterialContainer;
            if(original.Revision!=models.Revision||original.MemoryBudget!=models.MemoryBudget)
                throw new InvalidDataException("Foreign item material source.");
            using var container=await NativeContainerLease.OpenMetadataAsync(models.Snapshot,original.Identity,
                models.MemoryBudget,token).ConfigureAwait(false);
            if(!container.PhysicalExtents.All(original.PhysicalExtents.Contains))
                throw new ArchiveException("SourceChanged","The item directory changed.");
            container.ReleaseCompressionBuffers();
            var result=await models.PrepareRigidMaterialsAsync(container,item.Catalog,item.Geometry,
                item.MeshBindings,null,EnsureCurrent,resources,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();result.EnsureCurrent();return result;
        }
        catch{for(int i=resources.Count-1;i>=0;i--)resources[i].Dispose();throw;}
    }

    public CinematicMaterialBindings BorrowActorMaterials(int actorIndex,CancellationToken token=default)
        =>CinematicMaterialBindings.BorrowActor(actorIndex switch
        {
            0=>ActorModel,
            1 when SecondActorModel!=null=>SecondActorModel,
            _=>throw new ArgumentOutOfRangeException(nameof(actorIndex))
        },EnsureCurrent,token);

    private IEnumerable<IGrouping<ulong,CinematicCutsceneActionClock>> SceneRoles()
    {
        if(!Plan.AbsoluteCandidate||Plan.Entry.Activity is not {} activity)yield break;
        foreach(var group in activity.Actions.Where(c=>c.Start<Plan.End&&c.End>Plan.Start&&
            c.RoleKey!=Plan.Actor.RoleKey&&c.RoleKey!=Plan.SecondActor?.Clock.RoleKey&&c.RoleKey!=Plan.Items[0].Item.RoleKey)
            .GroupBy(c=>c.RoleKey))
            if(group.Any(c=>c.ExactRow is {} row&&EnvironmentRolePreview.CanInspect(row,registry)))yield return group;
    }

    public bool HasSceneObjectCandidates=>SceneRoles().Any();

    public async Task<CinematicMixedSceneObjects> OpenSceneObjectsAsync(CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureCurrent();
        var entry=Plan.Entry;
        var source=placement.Source;
        var budget=placement.Budget;
        if(!Plan.AbsoluteCandidate||admittedAddress is not {IsIdentity:true}||entry.Revision!=registry.Revision||
            !index.Cutscenes.Any(e=>ReferenceEquals(entry,e)))
            throw new InvalidDataException("Enable a verified shared absolute view first.");
        index.EnsureCurrent(source);registry.EnsureCurrent(source);
        var roles=SceneRoles().ToArray();
        if(roles.Length is <1 or >3||roles.Sum(r=>r.Count())>8)
            throw new InvalidDataException("No bounded scene object selection.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token=timeout.Token;
        long requested=0;
        using var limit=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,size)=>
        {
            token.ThrowIfCancellationRequested();
            if(size<=0||Interlocked.Add(ref requested,size)>(192L<<20))
                throw new ArchiveException("SceneObjectLimit","Scene object reads exceeded their budget.");
        });
        await using var pin=ArchiveSourceSession.Acquire(source,budget.Reserve);
        var owned=new List<IDisposable>();
        var actions=new List<CinematicSceneObjectAction>();
        var omitted=new List<string>();
        try
        {
            owned.Add(budget.Reserve(1L<<20,"mixed scene actions and pose maps"));
            var script=source.RequireRecord(entry.Script.Ordinal);
            if(script.Type!=4288||script.StoredSize is <=0 or >MovieTimelineReader.MaximumBulkInputBytes)
                throw new InvalidDataException("Unexpected scene script.");
            using var scriptMemory=budget.Reserve(script.StoredSize*4+65536,"selected scene script");
            var raw=await pin.Session.ReadAsync(entry.Script,0,(int)script.StoredSize,token).ConfigureAwait(false);
            using(budget.Reserve(16L<<20,"scene list clock validation"))
            {
                var item=Plan.Items.Single();
                CinematicMixedPreviewSession.RevalidateStoredList(new(entry,Plan.Actor,Plan.ActorBinding,
                    item.Item,item.ItemLink,Plan.Start,Plan.End),raw,token);
            }
            var extent=new SourceExtent(script.VolumeName,script.Offset,script.StoredSize,entry.ScriptSha256);
            foreach(var role in roles)
            {
                var clocks=role.OrderBy(c=>c.Start).ToArray();
                var accepted=new List<CinematicSceneObjectAction>();
                int checkpoint=owned.Count;
                try
                {
                    double previous=Plan.Start;
                    foreach(var clock in clocks)
                    {
                        token.ThrowIfCancellationRequested();
                        if(clock.ExactRow is not {PrimaryRole:{} alias} row||!clock.DirectSegmentCandidate||
                            row.Script!=entry.Script||row.ScriptSha256!=entry.ScriptSha256||row.TrailerSha256!=entry.TrailerSha256||
                            row.TrailerStart!=entry.TrailerStart||row.Keys.Primary!=role.Key||
                            clock.Start is not double start||clock.End is not double end||
                            !double.IsFinite(start)||!double.IsFinite(end)||start<previous||end<=start||end>Plan.End||
                            !EnvironmentRolePreview.CanInspect(row,registry))
                            throw new InvalidDataException("Conflicting or unsupported scene action.");
                        previous=end;
                        var action=NativeRigidItemAnimationSession.ReadVerifiedAction(row,raw,token);
                        MovieActionAddress address;
                        using(budget.Reserve(MovieAddressEvidenceReader.MaximumPropertyBytes+1048576,"scene object aliases"))
                        {
                            var report=MovieAddressEvidenceReader.Read(raw,script,entry.Script,entry.Revision,extent,[row.ActionStart],token);
                            if(report.TrailerSha256!=entry.TrailerSha256||report.TrailerOffset!=entry.TrailerStart)
                                throw new ArchiveException("SourceChanged","The scene object trailer changed.");
                            address=report.Actions.Single();
                            // No script-local definition may shadow a registry target or its external reference.
                            MovieAliasEntry[] external=address.RelativeTo.Kind==MovieRelativeTargetKind.DirectObject&&row.RelativeRole is {} relative
                                ?[alias,relative]:[alias];
                            MovieAddressEvidenceReader.VerifyExternalReferences(raw,script,entry.Script,entry.Revision,extent,
                                external,[Plan.Items[0].ItemLink.Target],token);
                        }
                        var preview=await EnvironmentRolePreview.OpenAsync(source,index,registry,row,budget,token).ConfigureAwait(false);
                        owned.Add(preview);
                        var placed=await preview.PlaceAsync(source,registry,row,action,address,token).ConfigureAwait(false);
                        if(placed.Clock.TimelineStart!=start||placed.Clock.TimelineEnd!=end||
                            placed.Occurrence.ChildGuid==Plan.ActorBinding.ObjectGuid||
                            placed.Occurrence.ChildGuid==Plan.SecondActor?.Binding.ObjectGuid||
                            placed.Occurrence.ChildGuid==Plan.Items[0].ItemLink.Target.ObjectGuid||
                            accepted.Any(a=>a.Occurrence.ChildGuid!=placed.Occurrence.ChildGuid||
                                a.Occurrence.StoredWorld!=placed.Occurrence.StoredWorld||!SameOccurrence(a,placed)))
                            throw new InvalidDataException("Scene role identity changed.");
                        accepted.Add(placed);
                    }
                }
                catch(InvalidDataException e)
                {
                    for(int i=owned.Count-1;i>=checkpoint;i--){owned[i].Dispose();owned.RemoveAt(i);}
                    var label=clocks[0].ExactRow?.RoleName;
                    omitted.Add((label is {Length:>0 and <=64}&&!label.Any(char.IsControl)?label:"Object")+" · "+
                        (e.Message.Length<=160&&!e.Message.Any(char.IsControl)?e.Message:"Unverified scene object."));
                    continue;
                }
                // Do not pick a winner when two roles alias the same instance or disagree on the scene.
                if(actions.Any(a=>a.Occurrence.Root!=accepted[0].Occurrence.Root||a.Occurrence.MeshGuid!=accepted[0].Occurrence.MeshGuid||
                    a.Occurrence.ChildGuid==accepted[0].Occurrence.ChildGuid||SameOccurrence(a,accepted[0])))
                    throw new InvalidDataException("Ambiguous scene occurrence.");
                actions.AddRange(accepted);
            }
            if(actions.Count==0)throw new InvalidDataException(omitted.FirstOrDefault()??"No verified scene object.");
            var packages=actions.SelectMany(a=>a.Occurrence.CatalogOccurrences)
                .SelectMany(c=>new[]{source.RequireRecord(c.Companion.Ordinal).Package,source.RequireRecord(c.Catalog.Ordinal).Package})
                .ToHashSet();
            var volumes=source.Volumes.Where(v=>packages.Contains(v.Package)).ToArray();
            var revisions=new FileRevisionProvider();
            void Current()
            {
                EnsureCurrent();
                foreach(var v in volumes)if(revisions.Capture(v.FilePath)!=v.Stamp)
                    throw new ArchiveException("SourceChanged","A scene object source changed.");
            }
            var result=new CinematicMixedSceneObjects(Plan,actions,omitted,owned,Current);
            pin.Session.EnsureCurrent();index.EnsureCurrent(source);registry.EnsureCurrent(source);
            result.EnsureCurrent();token.ThrowIfCancellationRequested();
            return result;
        }
        catch{for(int i=owned.Count-1;i>=0;i--)owned[i].Dispose();throw;}
    }

    private static bool SameOccurrence(CinematicSceneObjectAction a,CinematicSceneObjectAction b)=>
        a.Occurrence.Terminal==b.Occurrence.Terminal&&a.Occurrence.InstancePath.SequenceEqual(b.Occurrence.InstancePath);
}
