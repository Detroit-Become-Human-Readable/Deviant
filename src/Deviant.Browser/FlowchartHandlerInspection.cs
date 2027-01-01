using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using static Deviant.Browser.FlowchartEvidenceReader;

namespace Deviant.Browser;

public sealed record FlowchartHandlerReference(FlowchartHandlerCall Call, Lua51EvidenceSource Source,
    FlowchartTypedLink Declaration, ulong Key, FlowchartUpdateReference Update);
public sealed record FlowchartHandlerReport(FlowchartHandler Selected, int Pages, int Groups, int Candidates,
    int Bundles, int Scripts, int Analyzed, long BundleBytes, int Issues, bool More, bool Limited,
    IReadOnlyList<FlowchartHandlerReference> References, IReadOnlyList<FlowchartEvidenceSource> Sources);

/// <summary>One explicit method lookup, at most two bounded pages. A cursor belongs to this
/// exact chart lease, template and method. Receipts carry no script bodies.</summary>
public sealed class FlowchartHandlerInspection : IDisposable
{
    private readonly FlowchartEvidenceResult existing;
    private readonly AssetMemoryBudget.Reservation reservation;
    private FlowchartTemplate? template;
    private readonly int next;
    private FlowchartHandlerReport? report;
    private int disposed;

    private FlowchartHandlerInspection(FlowchartEvidenceResult existing, AssetMemoryBudget.Reservation reservation,
        FlowchartTemplate template, FlowchartHandlerReport? report, int next)
    {
        this.existing = existing;
        this.reservation = reservation;
        this.template = template;
        this.report = report;
        this.next = next;
    }

    public FlowchartTemplate Template { get { Current(); return template ?? throw new ObjectDisposedException(nameof(FlowchartHandlerInspection)); } }
    public FlowchartHandlerReport? Report { get { Current(); return report; } }

    private FlowchartChapterEvidence Current()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        try { return existing.GetCurrent(); }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        template = null;
        report = null;
        reservation.Dispose();
    }

    public static Task<FlowchartHandlerInspection> OpenAsync(ArchiveSnapshot snapshot, FlowchartEvidenceResult existing,
        AssetMemoryBudget budget, CancellationToken token = default) =>
        Inspect(snapshot, existing, budget, null, null, false, token);

    public Task<FlowchartHandlerInspection> FindAsync(ArchiveSnapshot snapshot, FlowchartHandler selected,
        AssetMemoryBudget budget, bool continuation = false, CancellationToken token = default) =>
        Inspect(snapshot, existing, budget, this, selected, continuation, token);

    private static Task<FlowchartHandlerInspection> Inspect(ArchiveSnapshot snapshot, FlowchartEvidenceResult existing,
        AssetMemoryBudget budget, FlowchartHandlerInspection? prior, FlowchartHandler? selected,
        bool continuation, CancellationToken token) => Task.Run(async () =>
    {
        token.ThrowIfCancellationRequested();
        var chapter = prior?.Current() ?? existing.GetCurrent();
        if (!chapter.FromArchive || chapter.Scripts is not [{ Declarations: [var declaration] } script] ||
            chapter.Revision != new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp) ||
            snapshot.IndexStamp is not { Exists: true, Reliable: true, Error: null })
            throw new InvalidDataException("Expected one verified chart script.");
        using var lease = ArchiveSourceSession.TryAcquire(snapshot);
        if (lease == null || !existing.UsesSession(lease.Session)) throw new InvalidDataException("Chart session changed.");
        var source = new FlowchartEvidenceArchiveSource.BoundSource(snapshot, chapter.Revision, lease.Session);
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!existing.IsSelectionCurrent(chapter) || prior != null && Volatile.Read(ref prior.disposed) != 0)
                throw new OperationCanceledException("Handler selection changed.", token);
        }

        var reservation = budget.Reserve(160L << 20, "Chart handler references");
        try
        {
            FlowchartTemplate template;
            FlowchartHandlerReport? report = null;
            int next = 0;
            if (prior == null)
            {
                var row = lease.Session.FindRecord(declaration.Target.Ordinal);
                if (row.Type != 63 || row.StoredSize is < 1 or > 4 << 20)
                    throw new InvalidDataException("Unsupported chart script size.");
                var data = await source.ReadAsync(row, (int)row.StoredSize, token).ConfigureAwait(false);
                if (script.Chunk.PhysicalSources is not [var pinned] || data.Source != pinned)
                    throw new InvalidDataException("Chart bundle changed.");
                var bundle = new ScriptBundleReader().Read(data.Bytes, data.Identity, chapter.Revision,
                    new(data.Identity, 0, data.Bytes.Length), [pinned], new(MaximumRetainedBytes: 32 << 20), token).Value;
                var member = bundle?.Chunks.Single(m => m.Identity == script.Chunk.Chunk) ??
                    throw new InvalidDataException("Missing chart chunk.");
                var decoded = new Lua51ChunkReader().Read(member.BytecodeBytes.Span, member.Identity,
                    chapter.Revision, member.BytecodeSpan, [pinned], new(MaximumRetainedBytes: 32 << 20), token);
                if (decoded.Value is not { } lua || ScriptOwner(lua) != declaration.Owner)
                    throw new InvalidDataException("Invalid chart owner.");
                var operands = Lua51OperandReader.Read(decoded, new(MaximumAnalysisBytes: 32 << 20), token);
                if (operands.Source.ChunkSha256 != script.Chunk.ChunkSha256 || operands.Source.Input != script.Chunk.Input)
                    throw new InvalidDataException("Chart chunk changed.");
                template = FlowchartHandlerReader.Register(lua, operands, declaration.Owner, token);
            }
            else
            {
                template = prior.Template;
                var previous = continuation ? prior.Report : null;
                if (selected == null || !template.Methods.Contains(selected) ||
                    continuation && (previous is not { More: true, Pages: 1 } || previous.Selected != selected))
                    throw new InvalidDataException("Foreign or expired handler cursor.");
                var scan = new HandlerScan(template, selected, continuation ? prior.next : 0);
                var page = await FlowchartMessageInspection.Search(chapter, declaration.Owner, snapshot.Records,
                    source, new(_ => { }), Check, token, scan).ConfigureAwait(false);
                var groups = page.Sources.Where(s => s.Type == 19000);
                if (previous != null && !previous.Sources.Where(s => s.Type == 19000).SequenceEqual(groups))
                    throw new InvalidDataException("Handler declarations changed between pages.");
                next = scan.Next;
                report = new(selected, continuation ? 2 : 1, page.Groups, scan.Candidates,
                    page.Bundles + (previous?.Bundles ?? 0), scan.Scripts + (previous?.Scripts ?? 0),
                    scan.Analyzed + (previous?.Analyzed ?? 0),
                    page.Sources.Where(s => s.Type == 63).Sum(s => s.Extent.Length) + (previous?.BundleBytes ?? 0),
                    page.Issues + scan.Issues + (previous?.Issues ?? 0), next > 0 && !continuation,
                    scan.Limited || page.Issues > 0 || previous?.Limited == true || continuation && next > 0,
                    Array.AsReadOnly((previous?.References ?? []).Concat(scan.References).ToArray()),
                    Array.AsReadOnly((previous?.Sources ?? []).Concat(page.Sources).Distinct().ToArray()));
            }
            Check();
            existing.GetCurrent();
            reservation.ReduceTo((1L << 20) + template.Methods.Count * 2048L + (report?.References.Count ?? 0) * 8192L);
            return new FlowchartHandlerInspection(existing, reservation, template, report, next);
        }
        catch { reservation.Dispose(); throw; }
    }, token);

    internal sealed class HandlerScan(FlowchartTemplate template, FlowchartHandler selected, int start)
    {
        public int Start => start;
        public int Candidates, Next, Scripts, Analyzed, Issues;
        private readonly byte[] literal = System.Text.Encoding.UTF8.GetBytes(selected.Name + "\0");

        // Negative filter only. The supported wrapper requires this exact NUL-terminated Lua constant.
        public bool MayReference(ReadOnlySpan<byte> bytecode)
        {
            Scripts++;
            return bytecode.IndexOf(literal) >= 0;
        }

        public bool Limited;
        public readonly List<FlowchartHandlerReference> References = [];

        public void Add(Lua51OperandEvidence evidence, FlowchartTypedLink declaration, ulong key,
            FlowchartUpdateReference update, CancellationToken token)
        {
            Analyzed++;
            Issues += evidence.Issues.Count;
            foreach (var call in FlowchartHandlerReader.Find(evidence, template, selected, token))
            {
                if (References.Count == 128) { Limited = true; break; }
                References.Add(new(call, evidence.Source, declaration, key, update));
            }
        }
    }
}
