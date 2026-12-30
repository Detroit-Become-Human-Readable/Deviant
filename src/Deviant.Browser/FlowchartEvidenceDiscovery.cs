using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using static Deviant.Browser.FlowchartEvidenceReader;

namespace Deviant.Browser;

/// <summary>The caller supplies a pinned source and explicit index rows. Reads always start at row offset zero.</summary>
public interface IFlowchartDiscoverySource
{
    SourceRevision Revision { get; }
    bool Reliable { get; }
    void EnsureCurrent();
    ValueTask<FlowchartEvidenceInput> ReadAsync(ResourceRecord row, int length, CancellationToken token);
}

/// <summary>Bundles may be the current snapshot's entire in-memory row table. Only requested
/// type-63 identities are collected, after the active group's typed declarations are known.</summary>
public sealed record FlowchartDiscoverySelection(SourceRevision Revision, long Generation, ResourceRecord Menu,
    string MenuSha256, int ChartIndex, string ChapterClass, string ContentSha256,
    IReadOnlyList<ResourceRecord> Groups, IReadOnlyList<ResourceRecord> Bundles);

public enum FlowchartDiscoveryStatus { Matched, NoMatchInScope, Ambiguous, Incomplete }
public sealed record FlowchartDiscoveryCoverage(int SuppliedGroups, int Prefixes, int PrefixBytes,
    int FullGroups, int GroupBytes, int Bundles, int BundleBytes, int Chunks, bool IsPartial);

/// <summary>A request qualifies only within the examined candidates. Always revalidate it with the evidence reader.</summary>
public sealed record FlowchartDiscoveryResult(FlowchartDiscoveryStatus Status, FlowchartDiscoveryCoverage Coverage,
    FlowchartEvidenceRequest? Request, string? Reason);

/// <summary>Explicit on-demand discovery. Names affect priority only. Never reads the selected menu or a saved owner by reference.</summary>
public static class FlowchartEvidenceDiscovery
{
    public const int MaximumGroupRows = 2048, PrefixLength = 160, MaximumGroupBodies = 96;
    public const int MaximumGroupBytes = 4 << 20, MaximumKeyedChunks = 32;
    private const int MaximumGroupSize = 1 << 20, MaximumBundleSize = 4 << 20;
    private static readonly UTF8Encoding Strict = new(false, true);

    public static async Task<FlowchartDiscoveryResult> DiscoverAsync(FlowchartDiscoverySelection selection,
        IFlowchartDiscoverySource source, AssetMemoryBudget budget, Func<long, bool> isCurrent,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(isCurrent);
        var revision = selection.Revision;
        int supplied = selection.Groups.Count;
        int prefixes = 0, prefixBytes = 0, groups = 0, groupBytes = 0, bundles = 0, bundleBytes = 0, chunks = 0;
        bool partial = false;
        void Current()
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent(selection.Generation)) throw new OperationCanceledException("Stale flowchart discovery.", token);
            if (!source.Reliable || source.Revision != revision) throw new InvalidDataException("Unreliable or foreign discovery revision.");
            source.EnsureCurrent();
            token.ThrowIfCancellationRequested();
        }
        FlowchartDiscoveryResult Finish(FlowchartDiscoveryStatus status, string? detail, FlowchartEvidenceRequest? request = null)
        {
            Current();
            var coverage = new FlowchartDiscoveryCoverage(supplied, prefixes, prefixBytes, groups, groupBytes,
                bundles, bundleBytes, chunks, partial || status == FlowchartDiscoveryStatus.Incomplete);
            if (partial && status != FlowchartDiscoveryStatus.Ambiguous)
            {
                status = FlowchartDiscoveryStatus.Incomplete;
                detail ??= groups < supplied
                    ? $"Checked {groups} of {supplied} groups. Additional matches may exist outside the inspection limit."
                    : "Some linked scripts could not be fully analyzed. Additional writers may exist.";
            }
            return new(status, coverage, request is null ? null : request with { Discovery = coverage }, detail);
        }

        Current();
        if (supplied > MaximumGroupRows)
            return Finish(FlowchartDiscoveryStatus.Incomplete, "Too many candidate groups. No group subset was selected.");
        if (selection.Menu.Type != 18002 || selection.Menu.StoredSize is < 1 or > 8388608 ||
            selection.ChartIndex < 0 || string.IsNullOrWhiteSpace(selection.ChapterClass) ||
            !Digest(selection.MenuSha256) || !Digest(selection.ContentSha256) ||
            string.IsNullOrWhiteSpace(revision.IndexContentId) || string.IsNullOrWhiteSpace(revision.PhysicalSourceStamp))
            throw new InvalidDataException("Invalid flowchart selection.");

        // Only one full decode at a time. Leave room for the source's in-flight read.
        using var held = budget.Reserve(MaximumWorkingBytes - MaximumInputBytes, "Flowchart candidate discovery");
        var groupRows = selection.Groups.OrderBy(row => row.Ordinal).ToArray();
        ResourceRecord[] all = [selection.Menu, .. groupRows];
        if (groupRows.Any(r => r.Type != 19000) || all.Any(r => !IsValid(r)))
            throw new InvalidDataException("Invalid typed discovery candidate.");
        if (!DistinctRows(all))
            return Finish(FlowchartDiscoveryStatus.Ambiguous, "Duplicate or overlapping resource candidates.");

        async ValueTask<Input> Read(ResourceRecord row, int length)
        {
            Current();
            var value = await source.ReadAsync(row, length, token).ConfigureAwait(false);
            Current();
            if (value.Identity != new ResourceIdentity(revision.IndexContentId, row.Ordinal) || value.Revision != revision ||
                value.Bytes.Length != length || value.Source.Offset != row.Offset || value.Source.Length != length ||
                row.VolumeName != value.Source.RelativeSource) throw new InvalidDataException("Foreign discovery input.");
            var bytes = value.Bytes.ToArray();
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!StringComparer.OrdinalIgnoreCase.Equals(value.Source.PayloadSha256, hash))
                throw new InvalidDataException("Discovery digest mismatch.");
            return new(row, new(value.Identity, row.Type, row.Id, value.Source with { PayloadSha256 = hash }), bytes);
        }

        var priority = new List<(Input Prefix, Hint Hint)>();
        foreach (var row in groupRows)
        {
            if (row.StoredSize is < 27 or > MaximumGroupSize) { partial = true; continue; }
            int length = (int)Math.Min(row.StoredSize, PrefixLength);
            var prefix = await Read(row, length);
            prefixes++;
            prefixBytes += length;
            priority.Add((prefix, GroupHint(prefix.Bytes.Span)));
        }

        var owners = new Dictionary<FlowchartVariableOwner, Input>();
        var guiLinks = new List<GroupReference>();
        var menu = selection.Menu;
        string? guiSuffix = null;
        var code = selection.ChapterClass.Split(':')[^1];
        if (code.StartsWith("Flowchart", StringComparison.Ordinal)) code = code[9..];
        int Rank(Hint hint)
        {
            if (hint.Kind == GroupKind.Update && !string.IsNullOrEmpty(guiSuffix) &&
                string.Equals(hint.Suffix, guiSuffix, StringComparison.OrdinalIgnoreCase)) return 0;
            if (hint.Kind == GroupKind.Gui)
                return string.Equals(hint.Suffix, code, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
            return hint.Kind == GroupKind.Update ? 3 : 4;
        }
        // Once the typed menu points to a GUI, promote its likely companion ahead of
        // other GUI rows. Re-sort only on that transition, keeping ordinal tie breaks.
        var remaining = priority.OrderByDescending(x => Rank(x.Hint)).ThenByDescending(x => x.Prefix.Row.Ordinal).ToList();
        while (remaining.Count != 0)
        {
            Current();
            var (prefix, hint) = remaining[^1];
            remaining.RemoveAt(remaining.Count - 1);
            var row = prefix.Row;
            if (groups == MaximumGroupBodies) { partial = true; break; }
            if (row.StoredSize > MaximumGroupBytes - groupBytes)
            { partial = true; continue; }
            var body = prefix.Bytes.Length == row.StoredSize ? prefix : await Read(row, (int)row.StoredSize);
            if (!body.Bytes.Span.StartsWith(prefix.Bytes.Span)) throw new InvalidDataException("Group changed after discovery prefix.");
            groups++;
            groupBytes += body.Bytes.Length;
            int first = guiLinks.Count;
            ReadLinks(body, revision, false, owners, guiLinks, token);
            if (guiSuffix is null && hint.Kind == GroupKind.Gui && hint.Suffix.Length != 0 &&
                guiLinks.Skip(first).Any(l => l.Type == menu.Type && l.Id == menu.Id))
            {
                guiSuffix = hint.Suffix;
                remaining = remaining.OrderByDescending(x => Rank(x.Hint)).ThenByDescending(x => x.Prefix.Row.Ordinal).ToList();
            }
        }
        var matches = guiLinks.Where(l => l.Type == menu.Type && l.Id == menu.Id).ToArray();
        if (matches.Length == 0) return Finish(FlowchartDiscoveryStatus.NoMatchInScope, "No matching GUI in the examined groups.");
        if (matches.Length != 1) return Finish(FlowchartDiscoveryStatus.Ambiguous, "Multiple GUI references to this menu.");
        var guiOwner = matches[0].Owner;
        if (string.IsNullOrWhiteSpace(guiOwner.Context)) return Finish(FlowchartDiscoveryStatus.Incomplete, "GUI context missing.");
        var guiGroup = owners[guiOwner];
        var (active, _) = GuiReferences(Container(guiGroup, revision, guiOwner, token));
        var target = active.ObjectReference!.Target;
        if (!owners.TryGetValue(target, out var activeGroup))
            return Finish(FlowchartDiscoveryStatus.Incomplete, "Active owner not found in this scope.");
        var variables = Container(activeGroup, revision, target, token);
        var bindings = variables.Variables.ToDictionary(v => v.Id);
        var scriptLinks = new List<GroupReference>();
        ReadLinks(activeGroup, revision, true, new(), scriptLinks, token);
        var references = scriptLinks.Where(l => l.Type == 63).ToArray();
        if (references.Length == 0) return Finish(FlowchartDiscoveryStatus.Incomplete, "No qualified script references.");
        if (references.DistinctBy(l => (l.Id, l.ChunkKey)).Count() != references.Length)
            return Finish(FlowchartDiscoveryStatus.Ambiguous, "Duplicate script declaration.");
        var selectedGroups = new[] { guiGroup, activeGroup }.DistinctBy(g => g.Row.Ordinal).ToArray();
        var linked = references.GroupBy(l => l.Id).OrderBy(l => l.Key).ToArray();
        if (references.Length > MaximumKeyedChunks || linked.Length + selectedGroups.Length + 1 > MaximumResources)
            return Finish(FlowchartDiscoveryStatus.Incomplete, "Linked candidate limit.");
        // No full catalog lookup allocation, no ordinal cutoff and no uniqueness
        // assumption based on seeing the first matching type/id pair.
        var wanted = linked.Select(g => g.Key).ToHashSet();
        var byId = new Dictionary<uint, ResourceRecord>();
        int visited = 0;
        foreach (var row in selection.Bundles)
        {
            if ((visited++ & 1023) == 0) token.ThrowIfCancellationRequested();
            if (row.Type == 63 && wanted.Contains(row.Id) && !byId.TryAdd(row.Id, row))
                return Finish(FlowchartDiscoveryStatus.Ambiguous, "Multiple resources share a referenced script ID.");
        }
        if (linked.Any(g => !byId.TryGetValue(g.Key, out var row) || !IsValid(row) || row.StoredSize > MaximumBundleSize))
            return Finish(FlowchartDiscoveryStatus.Incomplete, "Referenced bundle unavailable or exceeds limit.");
        if (!DistinctRows([.. all, .. byId.Values]))
            return Finish(FlowchartDiscoveryStatus.Ambiguous, "Script locator overlaps another resource.");
        long planned = linked.Sum(g => byId[g.Key].StoredSize);
        if (planned + prefixBytes + groupBytes > MaximumInputBytes ||
            planned + menu.StoredSize + selectedGroups.Sum(g => g.Row.StoredSize) > MaximumInputBytes)
            return Finish(FlowchartDiscoveryStatus.Incomplete, "Linked input budget.");

        FlowchartScriptCandidate? candidate = null;
        FlowchartEvidenceSource? bundlePin = null;
        foreach (var group in linked)
        {
            var row = byId[group.Key];
            var input = await Read(row, (int)row.StoredSize);
            bundles++;
            bundleBytes += input.Bytes.Length;
            var framed = new ScriptBundleReader().Read(input.Bytes, input.Source.Identity, revision,
                new(input.Source.Identity, 0, input.Bytes.Length), [input.Source.Extent],
                new(MaximumRetainedBytes: 32 << 20), token);
            if (framed.Value is not { } bundle)
                return Finish(FlowchartDiscoveryStatus.Incomplete, "Unsupported bundle framing.");
            foreach (var reference in group.OrderBy(r => r.ChunkKey))
            {
                Current();
                int index = -1;
                for (int i = 0; i < bundle.Chunks.Count; i++)
                {
                    if (bundle.Chunks[i].OpaqueKey != reference.ChunkKey) continue;
                    if (index >= 0) return Finish(FlowchartDiscoveryStatus.Ambiguous, "Duplicate bundle key.");
                    index = i;
                }
                if (index < 0) return Finish(FlowchartDiscoveryStatus.Incomplete, "Referenced chunk missing.");
                chunks++;
                var member = bundle.Chunks[index];
                var decoded = new Lua51ChunkReader().Read(member.BytecodeBytes.Span, member.Identity, revision,
                    member.BytecodeSpan, [input.Source.Extent], new(MaximumRetainedBytes: 32 << 20), token);
                if (decoded.Value is not { } lua || ScriptOwner(lua) != reference.Owner)
                    return Finish(FlowchartDiscoveryStatus.Incomplete, "Chunk or declaring object mismatch.");
                var operands = Lua51OperandReader.Read(decoded, new(MaximumAnalysisBytes: 32 << 20), token);
                var evidence = FlowchartScriptEvidenceReader.Read(operands, token);
                if (!evidence.Accesses.Any(a => a.Owner == target && bindings.TryGetValue(a.VariableId, out var v) &&
                    ((a.Operation == FlowchartVariableOperation.WriteInt && v.ValueTypeHash == 0x073E7C12) ||
                     (a.Operation == FlowchartVariableOperation.WriteBool && v.ValueTypeHash == 0x0773788C))))
                {
                    if (evidence.Issues.Count != 0) partial = true;
                    continue;
                }
                if (candidate is not null)
                    return Finish(FlowchartDiscoveryStatus.Ambiguous, "Multiple scripts write the active container.");
                candidate = new(activeGroup.Row, row, index) { ExpectedChunkKey = member.OpaqueKey };
                bundlePin = input.Source;
            }
        }
        if (candidate is null)
            return Finish(FlowchartDiscoveryStatus.Incomplete, "No direct typed writer qualified.");
        var request = new FlowchartEvidenceRequest(revision, selection.Generation, menu, selection.MenuSha256,
            selection.ChartIndex, selection.ChapterClass, selection.ContentSha256, guiOwner,
            selectedGroups.Select(g => g.Row).ToArray(), [candidate])
        {
            DiscoveryPins = Array.AsReadOnly<FlowchartEvidenceSource>([.. selectedGroups.Select(g => g.Source), bundlePin!]),
            // Reuse the existing prefix pass. The scene code narrows the optional search only.
            SceneHints = Array.AsReadOnly(priority.Select(p => p.Prefix)
                .Where(p => !selectedGroups.Any(g => g.Row == p.Row) &&
                    FlowchartMessageInspection.IsCandidate(code, GroupNameHint(p.Bytes.Span)))
                .Select(p => new FlowchartSceneHint(p.Row, p.Source.Extent.PayloadSha256!)).ToArray())
        };
        var validated = Validate(request, isCurrent, token, out _);
        return Finish(FlowchartDiscoveryStatus.Matched, null, validated);
    }

    private static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static bool IsValid(ResourceRecord row) =>
        row.Ordinal >= 0 && row.Validity == ResourceValidity.Valid && row.Offset >= 0 && row.StoredSize > 0 &&
        row.Offset <= long.MaxValue - row.StoredSize && !string.IsNullOrWhiteSpace(row.VolumeName) &&
        row.VolumeName.Length <= 256 && row.VolumeName.IndexOfAny(['/', '\\', ':']) < 0;

    internal static bool DistinctRows(ResourceRecord[] rows)
    {
        if (rows.DistinctBy(r => (r.Type, r.Id)).Count() != rows.Length ||
            rows.DistinctBy(r => r.Ordinal).Count() != rows.Length) return false;
        foreach (var volume in rows.GroupBy(r => r.Package))
        {
            long end = 0;
            var name = volume.First().VolumeName;
            foreach (var row in volume.OrderBy(r => r.Offset))
            {
                if (row.Offset < end || row.VolumeName != name) return false;
                end = row.Offset + row.StoredSize;
            }
        }
        return true;
    }

    private enum GroupKind { Other, Gui, Update }
    private readonly record struct Hint(GroupKind Kind, string Suffix);

    // The first QD root child may be the stored group name. This is a priority hint only.
    // Truncated, rearranged, unknown and nonmatching prefixes still enter the candidate list.
    private static Hint GroupHint(ReadOnlySpan<byte> prefix)
    {
        var other = new Hint(GroupKind.Other, "");
        var name = GroupNameHint(prefix);
        foreach (var family in new[] { "Flow Charts GUI", "Flow Charts Update", "FC Update" })
            if (name.StartsWith(family, StringComparison.OrdinalIgnoreCase))
                return new(family == "Flow Charts GUI" ? GroupKind.Gui : GroupKind.Update,
                    name[family.Length..].Trim(' ', '-', '_'));
        return other;
    }

    internal static string GroupNameHint(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < 37 || !prefix[..13].SequenceEqual("QZIP\0NOCHK___"u8) ||
            prefix[27] != 0x88 || BinaryPrimitives.ReadUInt16LittleEndian(prefix[32..]) == 0) return "";
        int at = 27 + (prefix[34] << 16 | prefix[35] << 8 | prefix[36]);
        if (at > prefix.Length - 9 || prefix[at] != 0x83 ||
            BinaryPrimitives.ReadUInt32LittleEndian(prefix[(at + 1)..]) != 0x54835) return "";
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(prefix[(at + 5)..]);
        if (length > prefix.Length - at - 9) return "";
        try { return Strict.GetString(prefix.Slice(at + 9, (int)length)); }
        catch (DecoderFallbackException) { return ""; }
    }
}
