using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using static Deviant.Browser.FlowchartEvidenceReader;

namespace Deviant.Browser;

internal sealed record FlowchartSceneHint(ResourceRecord Row, string PrefixSha256);
public sealed record FlowchartUpdateReference(FlowchartVariableOwner Target, DecodedExtent ObjectId,
    DecodedExtent ContextField, string? SourceLabel);

public enum FlowchartMessageKind { Listener, Instance, Service }

/// <summary>Compact static call evidence. Instance operands do not identify a runtime recipient.</summary>
public sealed record FlowchartMessageEntry(string Name, FlowchartMessageKind Kind, Lua51Site Call,
    DecodedExtent Literal, Lua51EvidenceSource Source, FlowchartTypedLink Declaration, ulong ChunkKey,
    FlowchartUpdateReference? Update, ResourceIdentity? Handler = null, FlowchartVariableOwner? Container = null,
    Guid? InstanceId = null, Lua51Site? Getter = null, FlowchartVariableOwner? ObjectOperand = null, Lua51Site? GetCI = null);

public sealed record FlowchartMessageReport(IReadOnlyList<FlowchartMessageEntry> Entries, int Scripts,
    int Issues, int Groups, int Bundles)
{
    public IReadOnlyList<FlowchartEvidenceSource> Sources { get; internal init; } = [];
    public int UnresolvedMessages { get; internal init; }
}

internal sealed class FlowchartMessageCollector(Action<long> charge)
{
    private readonly List<FlowchartMessageEntry> entries = [];
    private int scripts;
    private int issues;
    private int unresolved;
    private long bytes;

    internal static bool Safe(string text) => !string.IsNullOrWhiteSpace(text) &&
        !text.Any(c => char.IsControl(c) || c is '<' or '>' ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    internal void Add(Lua51OperandEvidence operands, FlowchartTypedLink declaration, ulong key,
        FlowchartUpdateReference? update, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((long)operands.Calls.Count + operands.ClosureFields.Count + operands.Issues.Count > 16384)
        { issues++; return; }
        var report = FlowchartEvidenceMessages.Read(operands, token);
        scripts++;
        issues += report.Issues.Count;
        unresolved += report.Issues.Count - operands.Issues.Count;
        foreach (var site in report.Sites)
        {
            token.ThrowIfCancellationRequested();
            if (site.Name.Length > 256 || !Safe(site.Name) || bytes >= 4 << 20 ||
                site is FlowchartInstanceDispatch d && (!Valid(d.Container) || !Valid(d.ObjectOperand)))
            { issues++; unresolved++; continue; }
            // Never retain a full operand graph or any input byte buffers.
            charge(8192);
            bytes += 8192;
            var call = site.Call.Site;
            entries.Add(site switch
            {
                FlowchartListenerSetup listener => new(site.Name, FlowchartMessageKind.Listener, call,
                    site.Literal, operands.Source, declaration, key, update, listener.OnMessage.Closure.Closure),
                FlowchartInstanceDispatch instance => new(site.Name, FlowchartMessageKind.Instance, call,
                    site.Literal, operands.Source, declaration, key, update, null, instance.Container, instance.InstanceId,
                    instance.Getter, instance.ObjectOperand, instance.GetCI),
                FlowchartServiceDispatch => new(site.Name, FlowchartMessageKind.Service, call,
                    site.Literal, operands.Source, declaration, key, update),
                _ => throw new InvalidDataException("Unknown message site.")
            });
        }
        static bool Valid(FlowchartVariableOwner owner) =>
            owner.Context.Length == 0 || (owner.Context.Length <= 256 && Safe(owner.Context));
    }

    internal void Skip() => issues++;
    internal FlowchartMessageReport Report(int groups = 0, int bundles = 0) =>
        new(entries.AsReadOnly(), scripts, issues, groups, bundles) { UnresolvedMessages = unresolved };
}

/// <summary>Optional scene scripts referencing the selected update object within a bounded candidate set.
/// The original chart owns the pinned session. This supplemental result cannot outlive that selection.</summary>
public sealed class FlowchartMessageInspection : IDisposable
{
    internal const int GroupLimit = 24, GroupBytes = 2 << 20, BundleLimit = 8, BundleBytes = 4 << 20, ChunkLimit = 96;
    private readonly FlowchartEvidenceResult existing;
    private readonly AssetMemoryBudget.Reservation reservation;
    private FlowchartMessageReport? report;

    private FlowchartMessageInspection(FlowchartEvidenceResult existing, AssetMemoryBudget.Reservation reservation,
        FlowchartMessageReport report)
    {
        this.existing = existing;
        this.reservation = reservation;
        this.report = report;
    }

    public FlowchartMessageReport GetCurrent()
    {
        var value = report ?? throw new ObjectDisposedException(nameof(FlowchartMessageInspection));
        try { existing.GetCurrent(); return value; }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref report, null) is not null) reservation.Dispose();
    }

    // Recognize _NNnnC_ only as a search hint for a FlowchartNNC selection.
    internal static bool IsCandidate(string code, string name) =>
        code.Length == 3 && char.IsAsciiDigit(code[0]) && char.IsAsciiDigit(code[1]) && char.IsAsciiLetter(code[2]) &&
        name.Length > 7 && name[0] == '_' && name.AsSpan(1, 2).SequenceEqual(code.AsSpan(0, 2)) &&
        char.IsAsciiDigit(name[3]) && char.IsAsciiDigit(name[4]) && name[5] == code[2] && name[6] == '_';

    public static Task<FlowchartMessageInspection> InspectAsync(ArchiveSnapshot snapshot,
        FlowchartEvidenceResult existing, AssetMemoryBudget budget, CancellationToken token = default) =>
        Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            var chapter = existing.GetCurrent();
            if (!chapter.FromArchive || chapter.Scripts is not [{ Declarations: [var declaration] }] ||
                chapter.Revision != new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp) ||
                snapshot.IndexStamp is not { Exists: true, Reliable: true, Error: null } ||
                snapshot.Version != IndexLayout.SupportedVersion)
                throw new InvalidDataException("A verified update script and archive revision are required.");
            using var lease = ArchiveSourceSession.TryAcquire(snapshot);
            if (lease is null || !existing.UsesSession(lease.Session))
                throw new InvalidDataException("The chart session changed.");
            var source = new FlowchartEvidenceArchiveSource.BoundSource(snapshot, chapter.Revision, lease.Session);
            var reservation = budget.Reserve(160L << 20, "Linked chart messages");
            try
            {
                long retained = 65536;
                var collector = new FlowchartMessageCollector(n => retained += n);
                void Current()
                {
                    token.ThrowIfCancellationRequested();
                    if (!existing.IsSelectionCurrent(chapter)) throw new OperationCanceledException("Stale chapter.", token);
                }
                var value = await Search(chapter, declaration.Owner, snapshot.Records, source, collector, Current, token)
                    .ConfigureAwait(false);
                existing.GetCurrent();
                Current();
                reservation.ReduceTo(retained);
                return new FlowchartMessageInspection(existing, reservation, value);
            }
            catch { reservation.Dispose(); throw; }
        }, token);

    internal static async Task<FlowchartMessageReport> Search(FlowchartChapterEvidence chapter,
        FlowchartVariableOwner update, IReadOnlyList<ResourceRecord> catalog, IFlowchartDiscoverySource source,
        FlowchartMessageCollector collector, Action current, CancellationToken token,
        FlowchartHandlerInspection.HandlerScan? handlers = null)
    {
        var receipts = new List<FlowchartEvidenceSource>();
        var links = new List<GroupReference>();
        var owners = new Dictionary<FlowchartVariableOwner, Input>();
        int groups = 0, bundles = 0, groupBytes = 0, bundleBytes = 0, chunks = 0;
        async ValueTask<Input> Read(ResourceRecord row)
        {
            current();
            var value = await source.ReadAsync(row, checked((int)row.StoredSize), token).ConfigureAwait(false);
            current();
            var receipt = new FlowchartEvidenceSource(value.Identity, row.Type, row.Id, value.Source);
            receipts.Add(receipt);
            return new(row, receipt, value.Bytes);
        }

        foreach (var hint in chapter.SceneHints)
        {
            current();
            if (groups >= GroupLimit || hint.Row.StoredSize > GroupBytes - groupBytes) { collector.Skip(); continue; }
            var input = await Read(hint.Row);
            groupBytes += input.Bytes.Length;
            groups++;
            int length = Math.Min(FlowchartEvidenceDiscovery.PrefixLength, input.Bytes.Length);
            if (Convert.ToHexStringLower(SHA256.HashData(input.Bytes.Span[..length])) != hint.PrefixSha256)
                throw new InvalidDataException("Scene descriptor changed.");
            ReadLinks(input, chapter.Revision, true, owners, links, token, _ => collector.Skip(), update);
            if (owners.ContainsKey(update)) throw new InvalidDataException("Ambiguous update object.");
        }

        var targets = links.Where(l => l.Update is not null).GroupBy(l => l.Id).OrderBy(g => g.Key).ToArray();
        var wanted = targets.Select(g => g.Key).ToHashSet();
        var rows = new Dictionary<uint, ResourceRecord>();
        int visited = 0;
        foreach (var row in catalog)
        {
            if ((visited++ & 1023) == 0) current();
            if (row.Type == 63 && wanted.Contains(row.Id) && !rows.TryAdd(row.Id, row))
                throw new InvalidDataException("Ambiguous linked bundle.");
        }
        if (!FlowchartEvidenceDiscovery.DistinctRows([.. chapter.SceneHints.Select(h => h.Row), .. rows.Values]))
            throw new InvalidDataException("Overlapping scene resources.");
        if (handlers != null) handlers.Candidates = targets.Length;
        for (int index = handlers?.Start ?? 0; index < targets.Length; index++)
        {
            current();
            var group = targets[index];
            // Handler lookups have one explicit continuation. Stop at a whole bundle
            // boundary so a later page never replays a previously admitted bundle.
            if (handlers != null && rows.TryGetValue(group.Key, out var candidate) &&
                candidate.StoredSize is > 0 and <= BundleBytes &&
                (bundles >= BundleLimit || candidate.StoredSize > BundleBytes - bundleBytes ||
                 chunks >= ChunkLimit || chunks > 0 && group.Count() > ChunkLimit - chunks))
            {
                handlers.Next = index;
                break;
            }
            if (!rows.TryGetValue(group.Key, out var row) || !FlowchartEvidenceDiscovery.IsValid(row) ||
                chapter.Sources.Any(s => s.Identity.Ordinal == row.Ordinal) ||
                bundles >= BundleLimit || row.StoredSize > BundleBytes - bundleBytes || chunks >= ChunkLimit)
            { collector.Skip(); continue; }
            var input = await Read(row);
            bundles++;
            bundleBytes += input.Bytes.Length;
            var bundle = new ScriptBundleReader().Read(input.Bytes, input.Source.Identity, chapter.Revision,
                new(input.Source.Identity, 0, input.Bytes.Length), [input.Source.Extent],
                new(MaximumRetainedBytes: 32 << 20), token).Value;
            if (bundle is null) { collector.Skip(); continue; }
            var members = bundle.Chunks.ToLookup(m => m.OpaqueKey);
            foreach (var references in group.GroupBy(r => r.ChunkKey))
            {
                current();
                if (chunks >= ChunkLimit || references.Key is not ulong key ||
                    references.Take(2).ToArray() is not [var link] ||
                    members[key].Take(2).ToArray() is not [var member])
                { collector.Skip(); continue; }
                chunks++;
                var decoded = new Lua51ChunkReader().Read(member.BytecodeBytes.Span, member.Identity,
                    chapter.Revision, member.BytecodeSpan, [input.Source.Extent], new(MaximumRetainedBytes: 32 << 20), token);
                if (decoded.Value is not { } lua || ScriptOwner(lua) != link.Owner) { collector.Skip(); continue; }
                if (handlers != null && !handlers.MayReference(member.BytecodeBytes.Span)) continue;
                var operands = Lua51OperandReader.Read(decoded, new(MaximumAnalysisBytes: 32 << 20), token);
                if (handlers != null) handlers.Add(operands, link.Bind(row), key, link.Update!, token);
                else collector.Add(operands, link.Bind(row), key, link.Update, token);
            }
        }
        return collector.Report(groups, bundles) with { Sources = receipts.AsReadOnly() };
    }
}
