using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using static Deviant.Browser.FlowchartEvidenceReader;
using Op = Deviant.Formats.Narrative.FlowchartVariableOperation;
using Status = Deviant.Browser.FlowchartRelatedStatus;

namespace Deviant.Browser;

/// <summary>Bounded, selection-driven lookup. No search is performed when a chapter opens.</summary>
public static class FlowchartRelatedEvidenceDiscovery
{
    public const int MaximumGroups = 48, MaximumGroupSize = 1 << 20, MaximumGroupBytes = 2 << 20;
    public const int MaximumBundles = 12, MaximumBundleBytes = 8 << 20, MaximumChunks = 32;
    private const int PrefixLength = FlowchartEvidenceDiscovery.PrefixLength;
    private const int MaximumRows = FlowchartEvidenceDiscovery.MaximumGroupRows;

    /// <summary>Detached evidence and a caller-supplied source, e.g. an in-memory fixture.</summary>
    public static Task<FlowchartRelatedInspection> DiscoverAsync(FlowchartEvidenceResult existing,
        Lua51Site selectedAccess, IReadOnlyList<ResourceRecord> catalog, IFlowchartDiscoverySource source,
        long generation, AssetMemoryBudget budget, Func<long, bool> isCurrent, CancellationToken token = default) =>
        RunAsync(existing, selectedAccess, catalog, source, generation, budget, isCurrent, null, token);

    internal static async Task<FlowchartRelatedInspection> RunAsync(FlowchartEvidenceResult existing,
        Lua51Site selectedAccess, IReadOnlyList<ResourceRecord> catalog, IFlowchartDiscoverySource source,
        long generation, AssetMemoryBudget budget, Func<long, bool> isCurrent,
        ArchiveSourceSession.Lease? lease, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(selectedAccess);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(isCurrent);
        token.ThrowIfCancellationRequested();
        var chapter = existing.GetCurrent();
        if (chapter.FromArchive != (lease is not null)) throw Invalid("Use the original acquisition source.");
        void Current()
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent(generation) || !existing.IsSelectionCurrent(chapter))
                throw new OperationCanceledException("Stale related selection.", token);
            if (!source.Reliable || source.Revision != chapter.Revision) throw Invalid("Unreliable or foreign revision.");
            source.EnsureCurrent();
            token.ThrowIfCancellationRequested();
        }
        Current();
        var sites = chapter.Accesses.Where(a => a.Call == selectedAccess).Take(2).ToArray();
        if (sites is not [var seed] || seed.VariableId == Guid.Empty || seed.Owner.ObjectId == 0 ||
            seed.Match is FlowchartAccessMatch.AmbiguousNode or FlowchartAccessMatch.IncompatibleValueType
                or FlowchartAccessMatch.UnknownVariable) throw Invalid("Missing or ambiguous selected access.");
        uint type = seed.Operation switch
        {
            Op.ReadBool or Op.WriteBool => 0x0773788C,
            Op.ReadInt or Op.WriteInt => 0x073E7C12,
            _ => throw Invalid("Unsupported selected operation.")
        };

        // Allow up to 16 MiB for the caller's chapter, and up to 16 MiB for shared I/O.
        var reservation = budget.Reserve(160L << 20, "Related flowchart acquisition");
        try
        {
            var search = new Search(chapter, seed, type, catalog, source, Current, token);
            var result = await search.FindAsync().ConfigureAwait(false);
            Current();
            if (!ReferenceEquals(existing.GetCurrent(), chapter)) throw Invalid("Chapter changed.");
            reservation.ReduceTo(result.RetainedBytes);
            Current();
            return new(result, existing, lease, reservation, generation, isCurrent, source);
        }
        catch { reservation.Dispose(); throw; }
    }

    private static InvalidDataException Invalid(string message) => new("Related evidence: " + message);

    private sealed class Search(FlowchartChapterEvidence chapter, FlowchartAccessEvidence seed, uint type,
        IReadOnlyList<ResourceRecord> catalog, IFlowchartDiscoverySource source, Action current, CancellationToken token)
    {
        private readonly List<FlowchartEvidenceSource> receipts = [];
        private readonly List<FlowchartRelatedChunkProof> proofs = [];
        private readonly List<FlowchartAccessEvidence> accesses = [];
        private readonly List<FlowchartNodeDispatch> dispatches = [];
        private readonly List<FlowchartRelatedIssue> issues = [];
        private readonly List<ResourceRecord> groups = [];
        private readonly List<(Input Group, string Hint)> bodies = [];
        private readonly Dictionary<long, FlowchartEvidenceSource> reused =
            chapter.Sources.ToDictionary(s => s.Identity.Ordinal);
        private FlowchartVariableContainer? declaration;
        private int candidates, prefixes, prefixBytes, groupBytes, bundles, bundleBytes, chunks, unsupported, skippedBundles, oversized;
        private long projected;
        private bool partial;

        public async Task<FlowchartRelatedEvidenceResult> FindAsync()
        {
            var original = new List<ResourceRecord>();
            int visited = 0;
            foreach (var row in catalog)
            {
                if ((visited++ & 2047) == 0) current();
                if (reused.TryGetValue(row.Ordinal, out var prior))
                {
                    if (!FlowchartEvidenceDiscovery.IsValid(row) || prior.Type != row.Type || prior.Id != row.Id ||
                        prior.Extent.RelativeSource != row.VolumeName || prior.Extent.Offset != row.Offset ||
                        prior.Extent.Length != row.StoredSize || original.Count >= reused.Count)
                        throw Invalid("Changed chapter resource.");
                    original.Add(row);
                }
                else if (row.Type == 19000)
                {
                    if (++candidates <= MaximumRows) groups.Add(row);
                }
            }
            if (original.Count != reused.Count || original.DistinctBy(r => r.Ordinal).Count() != reused.Count)
                throw Invalid("Incomplete chapter receipts.");
            if (seed.Owner == chapter.ActiveContainer.Owner) declaration = chapter.ActiveContainer;
            if (candidates > MaximumRows)
                return Finish("Group descriptor limit exceeded. No subset was selected.");
            if (groups.Any(g => !FlowchartEvidenceDiscovery.IsValid(g))) throw Invalid("Invalid candidate group.");
            if (!FlowchartEvidenceDiscovery.DistinctRows([.. original, .. groups]))
                return Finish("Duplicate or overlapping source rows.", ambiguous: true);

            var pending = new List<(Input Prefix, string Hint)>();
            foreach (var row in groups.OrderBy(r => r.Ordinal))
            {
                if (row.StoredSize > MaximumGroupSize) { partial = true; oversized++; continue; }
                if (row.StoredSize < 27) { partial = true; continue; }
                int length = (int)Math.Min(PrefixLength, row.StoredSize);
                var header = await ReadAsync(row, length).ConfigureAwait(false);
                prefixes++;
                prefixBytes += length;
                pending.Add((header, FlowchartEvidenceDiscovery.GroupNameHint(header.Bytes.Span)));
            }

            // First seek a declaration. Once found, prioritize possible chapter groups
            // from the qualified variable label. A name never establishes a match.
            string[] terms = [];
            void Order() => pending = pending.OrderBy(p => Score(p.Hint, terms))
                .ThenByDescending(p => p.Prefix.Row.Ordinal).ToList();
            if (declaration is not null) terms = Hints(declaration);
            Order();
            while (pending.Count != 0 && bodies.Count < MaximumGroups)
            {
                current();
                var (prefix, hint) = pending[^1];
                pending.RemoveAt(pending.Count - 1);
                var row = prefix.Row;
                if (row.StoredSize > MaximumGroupBytes - groupBytes) { partial = true; continue; }
                var input = row.StoredSize == prefix.Bytes.Length ? prefix :
                    await ReadAsync(row, (int)row.StoredSize).ConfigureAwait(false);
                if (!input.Bytes.Span.StartsWith(prefix.Bytes.Span)) throw Invalid("Group changed after prefix.");
                bodies.Add((input, hint));
                receipts.Add(input.Source);
                groupBytes += input.Bytes.Length;
                var owners = new Dictionary<FlowchartVariableOwner, Input>();
                ReadLinks(input, chapter.Revision, false, owners, [], token);
                if (!owners.ContainsKey(seed.Owner)) continue;
                if (declaration is not null) return Finish("Multiple matching owner declarations.", ambiguous: true);
                declaration = FlowchartVariableBindingReader.ReadById(input.Bytes, row, input.Source.Identity,
                    chapter.Revision, input.Source.Extent, seed.Owner, seed.VariableId, type, token);
                terms = Hints(declaration);
                Order();
            }
            if (bodies.Count != candidates) partial = true;
            if (declaration is null) return Finish("The exact variable owner was not found in the checked groups.");

            var links = new List<GroupReference>();
            foreach (var (input, hint) in bodies.OrderByDescending(b => Score(b.Hint, terms)).ThenBy(b => b.Group.Row.Ordinal))
            {
                current();
                var local = new List<GroupReference>();
                ReadLinks(input, chapter.Revision, true, new(), local, token, reportEmptySlot: Unsupported);
                foreach (var link in local.Where(l => l.Type == 63))
                {
                    if (links.Count == 4096) return Finish("Script reference limit reached.");
                    links.Add(link);
                }
            }
            if (links.DistinctBy(l => (l.Id, l.ChunkKey)).Count() != links.Count)
                return Finish("Duplicate script declarations.", ambiguous: true);
            var requested = links.Select(l => l.Id).ToHashSet();
            var bundlesById = new Dictionary<uint, ResourceRecord>();
            visited = 0;
            foreach (var row in catalog)
            {
                if ((visited++ & 2047) == 0) current();
                if (row.Type == 63 && requested.Contains(row.Id) && !bundlesById.TryAdd(row.Id, row))
                    return Finish("Ambiguous script bundle identity.", ambiguous: true);
            }
            var fresh = bundlesById.Values.Where(r => !reused.ContainsKey(r.Ordinal)).ToArray();
            if (fresh.Any(r => !FlowchartEvidenceDiscovery.IsValid(r))) throw Invalid("Invalid linked bundle.");
            if (!FlowchartEvidenceDiscovery.DistinctRows([.. original, .. groups, .. fresh]))
                return Finish("Conflicting script locators.", ambiguous: true);

            foreach (var batch in links.GroupBy(l => l.Id))
            {
                current();
                if (!bundlesById.TryGetValue(batch.Key, out var row) || reused.ContainsKey(row.Ordinal) ||
                    row.StoredSize > MaximumBundleBytes - bundleBytes || bundles == MaximumBundles ||
                    chunks >= MaximumChunks)
                { partial = true; skippedBundles++; continue; }
                var input = await ReadAsync(row, (int)row.StoredSize).ConfigureAwait(false);
                receipts.Add(input.Source);
                bundles++;
                bundleBytes += input.Bytes.Length;
                if (!AnalyzeBundle(input, batch)) return Finish("Ambiguous script chunk key.", ambiguous: true);
            }
            return Finish();
        }

        private async ValueTask<Input> ReadAsync(ResourceRecord row, int length)
        {
            current();
            if (reused.ContainsKey(row.Ordinal)) throw Invalid("Existing evidence must not be reread.");
            var input = await source.ReadAsync(row, length, token).ConfigureAwait(false);
            current();
            if (input.Identity != new ResourceIdentity(chapter.Revision.IndexContentId, row.Ordinal) ||
                input.Revision != chapter.Revision || input.Source.RelativeSource != row.VolumeName ||
                input.Source.Offset != row.Offset || input.Source.Length != length || input.Bytes.Length != length)
                throw Invalid("Foreign source extent.");
            var raw = input.Bytes.ToArray();
            var digest = Convert.ToHexStringLower(SHA256.HashData(raw));
            if (!StringComparer.OrdinalIgnoreCase.Equals(input.Source.PayloadSha256, digest)) throw Invalid("Payload digest mismatch.");
            return new(row, new(input.Identity, row.Type, row.Id, input.Source with { PayloadSha256 = digest }), raw);
        }

        private string[] Hints(FlowchartVariableContainer container)
        {
            var name = container.Variables.Single(v => v.Id == seed.VariableId).Name;
            return Regex.Matches(name, "[0-9]{4}[A-Za-z]|[A-Z]?[a-z]{3,}|[A-Z]{4,}", RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100)).Select(m => m.Value).Take(8).ToArray();
        }

        private static int Score(string label, string[] terms)
        {
            int score = label.Contains("Variable", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
            if (label.Contains("CrossScene", StringComparison.OrdinalIgnoreCase)) score += 4;
            foreach (var term in terms)
                if (label.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 8;
            return score;
        }

        private bool AnalyzeBundle(Input input, IEnumerable<GroupReference> batch)
        {
            var framed = new ScriptBundleReader().Read(input.Bytes, input.Source.Identity, chapter.Revision,
                new(input.Source.Identity, 0, input.Bytes.Length), [input.Source.Extent],
                new(MaximumRetainedBytes: 32 << 20), token);
            if (framed.Value is not { } bundle) { Unsupported("Bundle framing unavailable."); return true; }
            foreach (var link in batch)
            {
                current();
                if (chunks >= MaximumChunks || proofs.Count + chapter.Scripts.Count >= MaximumResources)
                { partial = true; break; }
                var matches = bundle.Chunks.Where(c => c.OpaqueKey == link.ChunkKey).Take(2).ToArray();
                if (matches.Length > 1) return false;
                if (matches is not [var member]) { Unsupported("Declared chunk key missing."); continue; }
                chunks++;
                var decoded = new Lua51ChunkReader().Read(member.BytecodeBytes.Span, member.Identity,
                    chapter.Revision, member.BytecodeSpan, [input.Source.Extent], new(MaximumRetainedBytes: 32 << 20), token);
                if (decoded.Value is not { } lua || ScriptOwner(lua) != link.Owner)
                { Unsupported("Chunk or root owner did not qualify."); continue; }
                var operand = Lua51OperandReader.Read(decoded, new(MaximumAnalysisBytes: 32 << 20), token);
                var report = FlowchartScriptEvidenceReader.Read(operand, token);
                if (report.Issues.Count > 0)
                {
                    partial = true;
                    unsupported += report.Issues.Count;
                }
                var selected = report.Accesses.Where(a => a.Owner == seed.Owner && a.VariableId == seed.VariableId).ToArray();
                if (selected.Length == 0) continue;
                proofs.Add(new(link.Bind(input.Row), report.Source, member.OpaqueKey, link.ChunkKeyExtent!, member.KeyExtent));
                var readSites = new HashSet<Lua51Site>();
                foreach (var a in selected)
                {
                    token.ThrowIfCancellationRequested();
                    Charge(1024L + 2L * a.Owner.Context.Length);
                    bool read = a.Operation is Op.ReadBool or Op.ReadInt;
                    if (read) readSites.Add(a.Call.Site);
                    var match = seed.Match;
                    if (match is FlowchartAccessMatch.ScriptOnly or FlowchartAccessMatch.UnmatchedRead)
                        match = read ? FlowchartAccessMatch.UnmatchedRead : FlowchartAccessMatch.ScriptOnly;
                    accesses.Add(new(a.Call.Site, a.Operation, a.Owner, a.VariableId, a.IntegerValue, a.BooleanValue,
                        Guards(a.Call, Charge), match, seed.NodeId));
                }
                if (readSites.Count == 0) continue;
                foreach (var call in operand.Calls)
                {
                    token.ThrowIfCancellationRequested();
                    if (call.Conditions.Any(g => g.Left.Kind == Lua51ValueKind.CallResult && readSites.Contains(g.Left.Site)) &&
                        Dispatch(call, Charge) is { } dispatch) dispatches.Add(dispatch);
                }
            }
            return true;
        }

        private void Charge(long amount)
        {
            if (amount > FlowchartRelatedEvidenceReader.MaximumRetainedBytes - projected)
                throw Invalid("Supplemental observation budget exceeded.");
            projected += amount;
        }

        private void Unsupported(string reason)
        {
            partial = true;
            unsupported++;
            if (issues.Count < 16) issues.Add(new(reason));
        }

        private FlowchartRelatedEvidenceResult Finish(string? reason = null, bool ambiguous = false)
        {
            current();
            if (reason is not null)
            {
                partial = true;
                issues.Add(new(reason));
            }
            // Never return the first apparently matching declaration when another
            // candidate contradicts it. Keep coverage and receipts for diagnosis.
            if (ambiguous)
            {
                declaration = null;
                proofs.Clear();
                accesses.Clear();
                dispatches.Clear();
            }
            // Supply only independently bound scripts. The pure reader attributes a menu
            // exclusively to declarations in its active group, never to supplemental groups.
            var necessary = proofs.SelectMany(p => new[] { p.Declaration.Group, p.Declaration.Target }).ToHashSet();
            var sources = chapter.Sources.Concat(receipts.Where(s => necessary.Contains(s.Identity))).ToArray();
            if (sources.Length > MaximumResources) throw Invalid("Combined provenance limit exceeded.");
            var extended = chapter with
            {
                Sources = sources,
                Scripts = [.. chapter.Scripts, .. proofs.Select(p => new FlowchartScriptSource(p.Chunk, [p.Declaration]))],
                Accesses = [.. chapter.Accesses, .. accesses],
                Dispatches = [.. chapter.Dispatches, .. dispatches]
            };
            var joined = FlowchartRelatedEvidenceReader.Read(chapter.Revision, seed.Owner, seed.VariableId,
                declaration is null ? [] : [declaration], [extended], token);
            if (declaration is not null && joined.Status == Status.Matched &&
                !joined.Reads.Concat(joined.Writes).Any(s => s.Access.Call == seed.Call))
                throw Invalid("Selected instruction did not qualify in the joined observations.");
            var status = ambiguous ? Status.Ambiguous :
                partial && joined.Status == Status.NoPairInScope ? Status.Unresolved : joined.Status;
            var coverage = new FlowchartRelatedCoverage(reused.Count, candidates, prefixes, prefixBytes,
                bodies.Count, groupBytes, bundles, bundleBytes, chunks, unsupported, partial || joined.IsPartial);
            if (bodies.Count < candidates)
                issues.Add(new($"Examined {bodies.Count} of {candidates} additional groups. Other accesses may exist."));
            if (oversized > 0)
                issues.Add(new($"Skipped {oversized} groups above the 1 MiB individual limit before reading their prefixes."));
            if (skippedBundles > 0)
                issues.Add(new($"Skipped {skippedBundles} unavailable, already inspected or over-budget bundles."));
            if (unsupported > 0) issues.Add(new($"Unresolved supplemental operations or sources: {unsupported}."));
            long retained = checked(joined.RetainedBytes + 16384L + (receipts.Count + reused.Count) * 1024L +
                proofs.Count * 2048L + issues.Count * 512L);
            if (retained > FlowchartRelatedEvidenceReader.MaximumRetainedBytes)
                throw Invalid("Related result retention limit exceeded.");
            return joined with
            {
                SelectedAccess = seed.Call, Status = status, IsPartial = coverage.IsPartial, Coverage = coverage,
                Sources = Array.AsReadOnly<FlowchartEvidenceSource>([.. chapter.Sources, .. receipts]),
                Issues = Array.AsReadOnly<FlowchartRelatedIssue>([.. joined.Issues, .. issues]),
                SupplementalChunks = proofs.AsReadOnly(), RetainedBytes = retained
            };
        }
    }
}
