using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>On-demand related access search within an already open, verified chart inspection.</summary>
public static class FlowchartRelatedEvidenceArchiveSource
{
    public static Task<FlowchartRelatedInspection> InspectAsync(ArchiveSnapshot snapshot,
        FlowchartEvidenceResult existing, Lua51Site selectedAccess, long generation, AssetMemoryBudget budget,
        Func<long, bool> isCurrent, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(selectedAccess);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(isCurrent);
        return Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent(generation)) throw new OperationCanceledException("Stale related selection.", token);
            var chapter = existing.GetCurrent();
            if (!chapter.FromArchive || snapshot.Version != IndexLayout.SupportedVersion ||
                snapshot.IndexStamp is not { Exists: true, Reliable: true, Error: null } ||
                chapter.Revision != new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp))
                throw new InvalidDataException("The selected access requires the original archive revision.");

            var lease = ArchiveSourceSession.TryAcquire(snapshot)
                ?? throw new InvalidDataException("The chapter archive session is no longer open.");
            try
            {
                if (!existing.UsesSession(lease.Session)) throw new InvalidDataException("Foreign chapter session.");
                var source = new FlowchartEvidenceArchiveSource.BoundSource(snapshot, chapter.Revision, lease.Session);
                return await FlowchartRelatedEvidenceDiscovery.RunAsync(existing, selectedAccess, snapshot.Records,
                    source, generation, budget, isCurrent, lease, token).ConfigureAwait(false);
            }
            catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
        }, token);
    }
}
