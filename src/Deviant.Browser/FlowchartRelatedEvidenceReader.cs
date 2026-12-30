using Deviant.Assets;
using Deviant.Formats.Narrative;
using Op = Deviant.Formats.Narrative.FlowchartVariableOperation;
using Status = Deviant.Browser.FlowchartRelatedStatus;

namespace Deviant.Browser;

/// <summary>
/// Pure join over already verified reader outputs. The caller owns the source leases and
/// must revalidate them before publication. This reader performs no acquisition or discovery.
/// </summary>
public static class FlowchartRelatedEvidenceReader
{
    public const int MaximumInputs = 32, MaximumObservations = 16384, MaximumSites = 2048;
    public const int MaximumRetainedBytes = 8 << 20;
    private const uint BooleanType = 0x0773788C, IntegerType = 0x073E7C12;

    public static FlowchartRelatedEvidenceResult Read(SourceRevision revision, FlowchartVariableOwner owner,
        Guid variableId, IReadOnlyList<FlowchartVariableContainer> declarations,
        IReadOnlyList<FlowchartChapterEvidence> evidence, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(evidence);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(revision.IndexContentId) || string.IsNullOrWhiteSpace(revision.PhysicalSourceStamp) ||
            owner.ObjectId == 0 || owner.Context is null || owner.Context.Length > 4096 ||
            (owner.Context.Length > 0 && string.IsNullOrWhiteSpace(owner.Context)) ||
            owner.Context.Any(char.IsControl) || variableId == Guid.Empty)
            throw new ArgumentException("A source revision and complete variable identity are required.");
        if (declarations.Count > MaximumInputs || evidence.Count > MaximumInputs) throw Limit();

        var issues = new List<FlowchartRelatedIssue>();
        var reads = new List<FlowchartRelatedSite>();
        var writes = new List<FlowchartRelatedSite>();
        bool partial = false;
        long retained = 64 << 10;
        void Charge(long bytes)
        {
            if (bytes > MaximumRetainedBytes - retained) throw Limit();
            retained += bytes;
        }
        int remaining = MaximumObservations;
        void Count(int n)
        {
            token.ThrowIfCancellationRequested();
            if (n < 0 || n > remaining) throw Limit();
            remaining -= n;
        }
        void Issue(string reason, Lua51Site? site = null)
        {
            if (issues.Count == MaximumSites) throw Limit();
            Charge(512);
            issues.Add(new(reason, site));
        }
        FlowchartEvidenceSource? group = null;
        IReadOnlyList<FlowchartVariableCollision> unrelated = [];
        DecodedExtent? ownerExtent = null, contextExtent = null;
        FlowchartVariableBinding? binding = null;
        FlowchartRelatedEvidenceResult Finish(Status status)
        {
            token.ThrowIfCancellationRequested();
            return new(revision, owner, variableId, status, partial || issues.Count != 0, group,
                ownerExtent, contextExtent, binding,
                reads.AsReadOnly(), writes.AsReadOnly(), issues.AsReadOnly())
                { UnrelatedCollisions = unrelated, RetainedBytes = retained };
        }

        var sources = new Dictionary<ResourceIdentity, FlowchartEvidenceSource>();
        var instructions = new Dictionary<DecodedExtent, Lua51Site>();
        var collisions = new HashSet<DecodedExtent>();
        var consumers = new Dictionary<(int Input, Lua51Site Read), List<FlowchartNodeDispatch>>();
        void Register(FlowchartEvidenceSource src)
        {
            if (src.Identity.IndexContentId != revision.IndexContentId || src.Identity.Ordinal < 0 ||
                src.Identity.MemberPath is not null || !ValidExtent(src.Extent))
                throw new InvalidDataException("Invalid related evidence source.");
            if (!sources.TryAdd(src.Identity, src) && sources[src.Identity] != src)
                throw new InvalidDataException("Conflicting receipts for the same archive resource.");
        }
        foreach (var container in declarations)
        {
            if (container.Revision != revision) throw Stale();
            if (container.Variables.Count > FlowchartVariableBindingReader.MaximumVariables) throw Limit();
        }
        for (int i = 0; i < evidence.Count; i++)
        {
            var input = evidence[i];
            Count(input.Accesses.Count);
            Count(input.Dispatches.Count);
            if (input.Sources.Count > FlowchartEvidenceReader.MaximumResources ||
                input.Scripts.Count > FlowchartEvidenceReader.MaximumResources) throw Limit();
            if (input.Revision != revision || input.ActiveContainer.Revision != revision ||
                input.Scripts.Any(s => s.Chunk.Revision != revision)) throw Stale();
            foreach (var src in input.Sources) Register(src);
            foreach (var fact in input.Accesses)
            {
                var site = fact.Call;
                if (!instructions.TryAdd(site.Extent, site) && instructions[site.Extent] != site)
                    collisions.Add(site.Extent);
            }
            partial |= input.IsPartial;
            foreach (var dispatch in input.Dispatches)
            {
                Count(dispatch.Guards.Count);
                foreach (var site in dispatch.Guards.Select(g => g.DirectCallResult).OfType<Lua51Site>().Distinct())
                {
                    if (!consumers.TryGetValue((i, site), out var list)) consumers.Add((i, site), list = []);
                    list.Add(dispatch);
                }
            }
        }

        var owners = declarations.Where(c => c.Owner == owner).Take(2).ToArray();
        if (owners.Length != 1)
        {
            Issue(owners.Length == 0 ? "Variable owner missing in scope." : "Multiple declarations for owner and context.");
            return Finish(owners.Length == 0 ? Status.Unresolved : Status.Ambiguous);
        }
        var declaration = owners[0];
        if (declaration.SelectedVariableId is { } selected && selected != variableId)
        {
            Issue("The supplied lookup is for a different variable ID.");
            return Finish(Status.Unresolved);
        }
        Charge(256L * declaration.UnrelatedCollisions.Count);
        unrelated = declaration.UnrelatedCollisions;
        ownerExtent = declaration.OwnerExtent;
        contextExtent = declaration.ContextExtent;
        group = new(declaration.Identity, 19000, declaration.GroupId, declaration.Source);
        Register(group);
        var variables = declaration.Variables.Where(v => v.Id == variableId).Take(2).ToArray();
        if (variables.Length != 1)
        {
            Issue(variables.Length == 0 ? "Variable ID missing from selected owner." : "Duplicate variable ID.");
            return Finish(variables.Length == 0 ? Status.Unresolved : Status.Ambiguous);
        }
        binding = variables[0];
        if (!ValidBinding(declaration, binding) || binding.ValueTypeHash is not (BooleanType or IntegerType))
        {
            Issue("Variable declaration lacks a qualified Boolean or integer descriptor.");
            return Finish(Status.Unresolved);
        }

        // Include all claims at a selected PC in conflict detection, even ones that
        // disagree on the identity of the variable. Do not count a second inspection twice.
        var observations = evidence.SelectMany((input, i) => input.Accesses.Select(access => (i, input, access)))
            .GroupBy(x => (x.access.Call.Prototype, x.access.Call.Pc));
        bool ambiguous = false;
        foreach (var observationsAtPc in observations)
        {
            token.ThrowIfCancellationRequested();
            if (!observationsAtPc.Any(x => x.access.Owner == owner && x.access.VariableId == variableId)) continue;
            FlowchartRelatedSite? accepted = null;
            bool rejected = false;
            foreach (var (i, input, access) in observationsAtPc)
            {
                var call = access.Call;
                if (collisions.Contains(call.Extent))
                {
                    Issue("Several sites claim one instruction extent.", call);
                    ambiguous = rejected = true;
                    break;
                }
                if (access.Owner != owner || access.VariableId != variableId)
                {
                    Issue("Conflicting variable identities at one instruction.", call);
                    ambiguous = rejected = true;
                    break;
                }
                if (access.Match == FlowchartAccessMatch.AmbiguousNode)
                {
                    Issue("Ambiguous access binding.", call);
                    ambiguous = rejected = true;
                    break;
                }
                if (!Compatible(binding.ValueTypeHash, access) || !Enum.IsDefined(access.Match) ||
                    (access.Match == FlowchartAccessMatch.OtherOwner) != (access.Owner != input.ActiveContainer.Owner) ||
                    (access.Match == FlowchartAccessMatch.SelectedNode) != (access.NodeId is not null) ||
                    access.Match is FlowchartAccessMatch.IncompatibleValueType or FlowchartAccessMatch.UnknownVariable)
                {
                    Issue("Unqualified access type, value or variable.", call);
                    rejected = true;
                    break;
                }

                var scripts = input.Scripts.Where(s => InChunk(call, s.Chunk)).Take(2).ToArray();
                if (scripts.Length != 1 || scripts[0].Declarations.Count != 1)
                {
                    Issue("Missing or ambiguous script declaration.", call);
                    ambiguous |= scripts.Length > 1 || scripts is [{ Declarations.Count: > 1 }];
                    rejected = true;
                    break;
                }
                var chunk = scripts[0].Chunk;
                var link = scripts[0].Declarations[0];
                var bundle = Source(input, link.Target, 63);
                var scriptGroup = Source(input, link.Group, 19000);
                if (bundle is null || scriptGroup is null || !ValidLink(link, scriptGroup, bundle) ||
                    link.Target != chunk.Input.Container || chunk.PhysicalSources is not [var physical] ||
                    physical != bundle.Extent || !Fits(chunk.Input, bundle) || !Hash(chunk.ChunkSha256))
                {
                    Issue("Script, group or bundle source mismatch.", call);
                    rejected = true;
                    break;
                }
                Count(access.Guards.Count);
                if (!ValidGuards(call, access.Guards, chunk))
                {
                    Issue("Access guard outside its prototype or instruction range.", call);
                    rejected = true;
                    break;
                }

                var dispatches = new List<FlowchartNodeDispatch>();
                if (access.Operation is Op.ReadBool or Op.ReadInt && consumers.TryGetValue((i, call), out var uses))
                {
                    foreach (var dispatch in uses)
                    {
                        Count(dispatch.Guards.Count);
                        if (!InChunk(dispatch.Call, chunk) || !ValidGuards(dispatch.Call, dispatch.Guards, chunk))
                        {
                            Issue("Unresolved dispatch guard.", dispatch.Call);
                            continue;
                        }
                        dispatches.Add(dispatch with { Guards = Array.AsReadOnly(dispatch.Guards.ToArray()) });
                    }
                }
                if (accepted is null)
                {
                    Charge(3072L + access.Owner.Context.Length * 2L + access.Guards.Count * 512L);
                    foreach (var dispatch in dispatches)
                        Charge(512L + 2L * (dispatch.Field.Length + dispatch.Method.Length) + dispatch.Guards.Count * 512L);
                }
                var site = new FlowchartRelatedSite(access with { Guards = Array.AsReadOnly(access.Guards.ToArray()) },
                    chunk with { PhysicalSources = Array.AsReadOnly(new[] { physical }) }, bundle, scriptGroup, link,
                    Chapter(input, scriptGroup), dispatches.AsReadOnly());
                if (accepted is not null && !SameObservation(accepted, site))
                {
                    Issue("Conflicting evidence for the same instruction.", call);
                    ambiguous = rejected = true;
                    break;
                }
                accepted ??= site;
            }
            if (rejected || accepted is null) continue;
            if (reads.Count + writes.Count == MaximumSites) throw Limit();
            if (accepted.Access.Operation is Op.ReadBool or Op.ReadInt) reads.Add(accepted);
            else writes.Add(accepted);
        }

        if (ambiguous) return Finish(Status.Ambiguous);
        if (reads.Count != 0 && writes.Count != 0) return Finish(Status.Matched);
        return Finish(partial || issues.Count != 0 ? Status.Unresolved : Status.NoPairInScope);
    }

    private static bool Compatible(uint type, FlowchartAccessEvidence access) => access.Operation switch
    {
        Op.ReadBool => type == BooleanType && access.IntegerValue is null && access.BooleanValue is null,
        Op.ReadInt => type == IntegerType && access.IntegerValue is null && access.BooleanValue is null,
        Op.WriteBool => type == BooleanType && access.BooleanValue.HasValue && access.IntegerValue is null,
        Op.WriteInt => type == IntegerType && access.IntegerValue.HasValue && access.BooleanValue is null,
        _ => false
    };

    private static bool SameObservation(FlowchartRelatedSite a, FlowchartRelatedSite b) =>
        a.Bundle == b.Bundle && a.Group == b.Group && a.Declaration == b.Declaration &&
        a.Chunk.Chunk == b.Chunk.Chunk && a.Chunk.Input == b.Chunk.Input && a.Chunk.ChunkSha256 == b.Chunk.ChunkSha256 &&
        a.Chapter == b.Chapter && a.Access with { Guards = b.Access.Guards } == b.Access &&
        a.Access.Guards.SequenceEqual(b.Access.Guards) && a.GuardedDispatches.Count == b.GuardedDispatches.Count &&
        a.GuardedDispatches.Zip(b.GuardedDispatches).All(pair =>
            pair.First with { Guards = pair.Second.Guards } == pair.Second &&
            pair.First.Guards.SequenceEqual(pair.Second.Guards));

    private static FlowchartEvidenceSource? Source(FlowchartChapterEvidence input, ResourceIdentity identity, uint type)
    {
        var rows = input.Sources.Where(s => s.Identity == identity).Take(2).ToArray();
        return rows is [var row] && row.Type == type &&
            input.Sources.Count(s => s.Type == type && s.Id == row.Id) == 1 ? row : null;
    }

    // Supplemental scripts can appear in the same inspection as a chapter update. The
    // selected menu cannot be attributed to them solely because they share a query.
    private static FlowchartRelatedChapter? Chapter(FlowchartChapterEvidence input, FlowchartEvidenceSource group)
    {
        var link = input.MenuLink;
        var active = input.ActiveContainer;
        if (active.Identity != group.Identity || active.GroupId != group.Id || active.Source != group.Extent ||
            input.ActiveReference.ObjectReference?.Target != active.Owner ||
            input.SavedReference.ObjectReference is not { } saved || saved.Target == active.Owner ||
            Source(input, link.Target, 18002) is not { } menu || Source(input, link.Group, 19000) is not { } gui ||
            !ValidLink(link, gui, menu) || string.IsNullOrWhiteSpace(link.Owner.Context) ||
            !Fits(input.ActiveReference.EntryExtent, gui) || !Fits(active.OwnerExtent, group) ||
            !StringComparer.OrdinalIgnoreCase.Equals(menu.Extent.PayloadSha256, input.MenuSha256)) return null;
        return new(menu, gui, link, input.ActiveReference);
    }

    private static bool ValidGuards(Lua51Site call, IReadOnlyList<FlowchartGuard> guards, Lua51EvidenceSource chunk)
    {
        static bool Before(Lua51Site a, Lua51Site b) => a.Prototype == b.Prototype && a.Pc < b.Pc &&
            b.Extent.Offset - a.Extent.Offset == (b.Pc - (long)a.Pc) * 4;
        return guards.All(g => InChunk(g.Site, chunk) && Before(g.Site, call) &&
            (g.DirectCallResult is not { } result || InChunk(result, chunk) && Before(result, g.Site)));
    }

    private static bool InChunk(Lua51Site site, Lua51EvidenceSource chunk)
    {
        var id = chunk.Chunk;
        var parent = chunk.Input.Container;
        if (parent.MemberPath is not null || parent.IndexContentId != id.IndexContentId ||
            parent.Ordinal != id.Ordinal || site.Prototype.IndexContentId != id.IndexContentId ||
            site.Prototype.Ordinal != id.Ordinal || site.Pc < 0 || site.Extent.Length != 4 ||
            !Within(site.Extent, chunk.Input) || site.Extent.Offset - chunk.Input.Offset < 4L * site.Pc ||
            id.MemberPath is not { Length: <= 128 } path || !path.StartsWith("script/chunk/", StringComparison.Ordinal) ||
            !Index(path["script/chunk/".Length..]) || site.Prototype.MemberPath is not { Length: <= 512 } proto)
            return false;
        var prefix = path + "/proto/";
        if (!proto.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var parts = proto[prefix.Length..].Split('/');
        return parts[0] == "0" && parts.All(Index);
    }

    private static bool Index(string text) => text.Length is > 0 and <= 10 &&
        (text.Length == 1 || text[0] != '0') && text.All(char.IsAsciiDigit) && int.TryParse(text, out _);

    private static bool ValidLink(FlowchartTypedLink link, FlowchartEvidenceSource group, FlowchartEvidenceSource target) =>
        link.Group == group.Identity && link.Target == target.Identity && link.Owner.ObjectId != 0 &&
        link.Owner.Context is not null && link.OwnerExtent.Length == 8 && Fits(link.OwnerExtent, group) &&
        Fits(link.TypeExtent, group) && Fits(link.IdExtent, group) && link.TypeExtent != link.IdExtent;

    private static bool ValidBinding(FlowchartVariableContainer owner, FlowchartVariableBinding field)
    {
        var group = new FlowchartEvidenceSource(owner.Identity, 19000, owner.GroupId, owner.Source);
        return owner.OwnerExtent.Length == 8 && Fits(owner.OwnerExtent, group) &&
            (owner.ContextExtent is { } context ? context.Length == System.Text.Encoding.UTF8.GetByteCount(owner.Owner.Context) &&
                Within(context, new(group.Identity, 0, group.Extent.Length)) : owner.Owner.Context.Length == 0) &&
            Fits(owner.VariablesExtent, group) && Within(field.EntryExtent, owner.VariablesExtent) &&
            field.IdExtent.Length == 36 && Within(field.IdExtent, field.EntryExtent) &&
            field.NameExtent.Length > 0 && Within(field.NameExtent, field.EntryExtent) &&
            field.ValueAttributeExtent.Length > 0 && Within(field.ValueAttributeExtent, field.EntryExtent);
    }

    private static bool Fits(DecodedExtent e, FlowchartEvidenceSource src) =>
        e.Length > 0 && Within(e, new(src.Identity, 0, src.Extent.Length));

    private static bool Within(DecodedExtent inner, DecodedExtent outer) =>
        inner.Container == outer.Container && outer.Offset >= 0 && outer.Length >= 0 &&
        outer.Offset <= long.MaxValue - outer.Length && inner.Offset >= outer.Offset && inner.Length >= 0 &&
        inner.Length <= outer.Length && inner.Offset - outer.Offset <= outer.Length - inner.Length;

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool ValidExtent(SourceExtent extent) => extent.Offset >= 0 && extent.Length > 0 &&
        extent.Offset <= long.MaxValue - extent.Length && !string.IsNullOrWhiteSpace(extent.RelativeSource) &&
        Hash(extent.PayloadSha256);

    private static InvalidDataException Stale() => new("Related evidence spans different archive revisions.");
    private static InvalidDataException Limit() => new("Related evidence exceeds the bounded join limits.");
}
