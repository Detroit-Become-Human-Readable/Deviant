using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One optional investigation for the currently displayed chart. Dispose when the selection changes.</summary>
public sealed class FlowchartArchiveInspection : IDisposable
{
    internal FlowchartArchiveInspection(FlowchartDiscoveryResult discovery, FlowchartEvidenceResult? evidence)
    {
        Discovery = discovery;
        Evidence = evidence;
    }

    public FlowchartDiscoveryResult Discovery { get; }
    public FlowchartEvidenceResult? Evidence { get; }
    public void Dispose() => Evidence?.Dispose();
}

/// <summary>
/// On-demand archive adapter. No descriptor lookup during ordinary chart browsing.
/// Discovery and final acquisition share one session, but have separate working reservations.
/// </summary>
public static class FlowchartEvidenceArchiveSource
{
    /// <summary>
    /// Supply the selected menu's revision, bytes and chart. isCurrent must be safe on a worker thread.
    /// A scoped result can carry partial coverage. Never interpret a missing request as proof of absence.
    /// </summary>
    public static Task<FlowchartArchiveInspection> InspectAsync(ArchiveSnapshot snapshot,
        SourceRevision revision, ResourceRecord menu, ReadOnlyMemory<byte> menuBytes, FlowchartMenuDocument chart,
        long generation, AssetMemoryBudget budget, Func<long, bool> isCurrent, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(isCurrent);
        return Task.Run(async () =>
        {
            void Current()
            {
                token.ThrowIfCancellationRequested();
                if (!isCurrent(generation)) throw new OperationCanceledException("Chart selection changed.", token);
                token.ThrowIfCancellationRequested();
            }

            Current();
            if (revision != new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp) ||
                snapshot.IndexStamp is not { Reliable: true, Exists: true, Error: null } ||
                snapshot.Version != IndexLayout.SupportedVersion)
                throw new InvalidDataException("Unreliable or foreign flowchart revision.");
            if (menu.Type != 18002 || menu.StoredSize != menuBytes.Length || menuBytes.Length is < 1 or > 8388608 ||
                chart.ChartIndex < 0 || chart.ChartIndex >= chart.ChartCount ||
                !StringComparer.Ordinal.Equals(chart.InputSha256, Convert.ToHexStringLower(SHA256.HashData(menuBytes.Span))))
                throw new InvalidDataException("Selected chart and menu bytes do not agree.");

            var groups = new List<ResourceRecord>();
            int supplied = 0, matches = 0, visited = 0;
            foreach (var row in snapshot.Records)
            {
                if ((visited++ & 2047) == 0) Current();
                if (row.Ordinal == menu.Ordinal || (row.Type == menu.Type && row.Id == menu.Id))
                {
                    if (row != menu || ++matches != 1)
                        throw new InvalidDataException("Ambiguous or foreign selected menu.");
                }
                if (row.Type != 19000) continue;
                if (++supplied <= FlowchartEvidenceDiscovery.MaximumGroupRows) groups.Add(row);
            }
            Current();
            if (matches != 1) throw new InvalidDataException("Selected menu is absent from this revision.");
            ValidateVolume(snapshot, menu);
            if (supplied > FlowchartEvidenceDiscovery.MaximumGroupRows)
                return new FlowchartArchiveInspection(new(FlowchartDiscoveryStatus.Incomplete,
                    new(supplied, 0, 0, 0, 0, 0, 0, 0, true), null,
                    "The group count exceeds the inspection limit. No group was read."), null);
            // Reject conflicting ordinals even when the second record has a different type.
            var ids = groups.Select(r => r.Ordinal).ToHashSet();
            int count = 0;
            foreach (var row in snapshot.Records)
            {
                if ((visited++ & 2047) == 0) Current();
                if (ids.Contains(row.Ordinal)) count++;
            }
            if (ids.Count != groups.Count || count != groups.Count) throw new InvalidDataException("Duplicate group ordinal.");
            foreach (var group in groups) ValidateVolume(snapshot, group);

            var selection = new FlowchartDiscoverySelection(revision, generation, menu, chart.InputSha256,
                chart.ChartIndex, chart.ChapterClass, chart.ContentSha256, groups, snapshot.Records);
            await using var lease = ArchiveSourceSession.Acquire(snapshot, (bytes, category) => budget.Reserve(bytes, category));
            var source = new BoundSource(snapshot, revision, lease.Session);
            var discovery = await FlowchartEvidenceDiscovery.DiscoverAsync(selection, source, budget, isCurrent, token)
                .ConfigureAwait(false);
            lease.Session.EnsureCurrent();
            Current();
            if (discovery.Request is not { } request) return new FlowchartArchiveInspection(discovery, null);

            // ReadAsync revalidates the chart, all selected discovery digests and the exact full-width chunk key.
            // Its independently owned lease survives disposal of this temporary discovery lease.
            var result = await FlowchartEvidenceReader.ReadAsync(snapshot, request, budget, isCurrent, token)
                .ConfigureAwait(false);
            try
            {
                Current();
                result.GetCurrent();
                return new FlowchartArchiveInspection(discovery, result);
            }
            catch { result.Dispose(); throw; }
        }, token);
    }

    internal static void ValidateVolume(ArchiveSnapshot snapshot, ResourceRecord row)
    {
        var volumes = snapshot.Volumes.Where(v => v.Package == row.Package).Take(2).ToArray();
        if (row.Ordinal < 0 || row.Validity != ResourceValidity.Valid ||
            volumes is not [{ Stamp: { Exists: true, Reliable: true, Error: null } } volume] ||
            volume.RelativeName != row.VolumeName ||
            !IndexLayout.InBounds(row.Offset, row.StoredSize, volume.Stamp.Length))
            throw new InvalidDataException("Missing, unreliable or out-of-range flowchart source.");
    }

    internal sealed class BoundSource(ArchiveSnapshot snapshot, SourceRevision revision, ArchiveSourceSession session)
        : IFlowchartDiscoverySource
    {
        public SourceRevision Revision => revision;
        public bool Reliable => snapshot.IndexStamp.Reliable;

        // The session checks its held handle and named source before and after each individual
        // read. Recheck all pins at publication, not all workspace volumes on every prefix.
        public void EnsureCurrent()
        {
            if (snapshot.IndexContentId != revision.IndexContentId ||
                snapshot.PhysicalSourceStamp != revision.PhysicalSourceStamp)
                throw new ArchiveException("SourceChanged", "Source revision changed during discovery.");
        }

        public async ValueTask<FlowchartEvidenceInput> ReadAsync(ResourceRecord row, int length, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (row.Type is not (19000 or 63) || length <= 0 || length > row.StoredSize ||
                (length != row.StoredSize && (row.Type != 19000 || length != FlowchartEvidenceDiscovery.PrefixLength)) ||
                session.FindRecord(row.Ordinal) != row)
                throw new InvalidDataException("Foreign discovery row or invalid range.");
            ValidateVolume(snapshot, row);
            var identity = new ResourceIdentity(revision.IndexContentId, row.Ordinal);
            var bytes = await session.ReadAsync(identity, 0, length, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(identity, revision, new(row.VolumeName, row.Offset, length,
                Convert.ToHexStringLower(SHA256.HashData(bytes))), bytes);
        }
    }
}
