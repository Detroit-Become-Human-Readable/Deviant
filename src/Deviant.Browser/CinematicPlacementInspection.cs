using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One action receipt from the existing index. No name or clip-based action selection.</summary>
public sealed record CinematicPlacementRequest(SourceRevision Revision, ResourceIdentity Script, string ScriptSha256,
    int TrailerStart, string TrailerSha256, int Start, int End, string ActionSha256,
    MovieAnimationAliasKeys Keys, MovieTypedReference Clip)
{
    public static CinematicPlacementRequest? From(SourceRevision revision, CinematicActionReference action) =>
        action is { TrailerStart: { } start, TrailerSha256: { } hash }
            ? new(revision, action.Script, action.ScriptSha256, start, hash, action.ActionStart, action.ActionEnd,
                action.ActionSha256, action.Keys, action.RawClip)
            : null;
}

/// <summary>Explicit one-script acquisition. The UI owns the result until collapse or selection change.</summary>
public sealed class CinematicPlacementInspection : IDisposable
{
    private readonly ArchiveSourceSession.Lease lease;
    private readonly AssetMemoryBudget.Reservation retained;
    private MovieAddressEvidence? evidence;

    private CinematicPlacementInspection(ArchiveSourceSession.Lease lease,
        AssetMemoryBudget.Reservation retained, MovieAddressEvidence evidence)
    {
        this.lease = lease;
        this.retained = retained;
        this.evidence = evidence;
    }

    public static Task<CinematicPlacementInspection> ReadAsync(ArchiveSnapshot source, CinematicPlacementRequest request,
        AssetMemoryBudget budget, CancellationToken token = default) => Task.Run(async () =>
    {
        token.ThrowIfCancellationRequested();
        if (request.Revision != new SourceRevision(source.IndexContentId, source.PhysicalSourceStamp) ||
            request.Script.IndexContentId != source.IndexContentId || request.Script.MemberPath != null ||
            source.Version != IndexLayout.SupportedVersion ||
            source.IndexStamp is not { Exists: true, Reliable: true, Error: null, Length: > 0 and <= 67108864 })
            throw new InvalidDataException("Foreign or unreliable cinematic source.");
        var row = source.RequireRecord(request.Script.Ordinal);
        if (row.Type != MovieTimelineReader.ScriptResourceType || row.Validity != ResourceValidity.Valid ||
            row.StoredSize is < 29 or > MovieTimelineReader.MaximumBulkInputBytes ||
            request.Start < 20 || request.Start >= request.End || request.End > request.TrailerStart ||
            request.TrailerStart > row.StoredSize - 9 || row.StoredSize - request.TrailerStart > MovieAddressEvidenceReader.MaximumTrailerBytes ||
            request.Clip is not { Type: 2033, Id: > 0 } || !Digest(request.ScriptSha256) ||
            !Digest(request.TrailerSha256) || !Digest(request.ActionSha256) ||
            source.Volumes.Where(v => v.Package == row.Package).Take(2).ToArray() is not
                [{ Stamp: { Reliable: true, Exists: true, Error: null } } volume] ||
            volume.RelativeName != row.VolumeName || !IndexLayout.InBounds(row.Offset, row.StoredSize, volume.Stamp.Length))
            throw new InvalidDataException("Incomplete cinematic action receipt.");

        // Includes the owned script snapshot, bounded QD tree and lookup scratch.
        // The shared session reserves its own in-flight I/O separately.
        var reservation = budget.Reserve((80L << 20) + row.StoredSize, "Selected cinematic placement");
        ArchiveSourceSession.Lease? lease = null;
        try
        {
            lease = ArchiveSourceSession.Acquire(source, budget.Reserve);
            var bytes = await lease.Session.ReadAsync(request.Script, 0, (int)row.StoredSize, token).ConfigureAwait(false);
            var report = MovieAddressEvidenceReader.Read(bytes, row, request.Script, request.Revision,
                new(row.VolumeName, row.Offset, row.StoredSize, request.ScriptSha256), [request.Start], token);
            var action = report.Actions.Single();
            if (report.TrailerOffset != request.TrailerStart || report.TrailerSha256 != request.TrailerSha256 ||
                action.StartOffset != request.Start || action.EndOffset != request.End ||
                action.ActionSha256 != request.ActionSha256 || action.Keys != request.Keys || action.Clip != request.Clip)
                throw new InvalidDataException("Selected animation action no longer matches this script.");
            lease.Session.EnsureCurrent();
            token.ThrowIfCancellationRequested();
            reservation.ReduceTo(320 << 10); // Two bounded context strings plus the compact report and display.
            return new CinematicPlacementInspection(lease, reservation, report);
        }
        catch
        {
            try { if (lease != null) await lease.DisposeAsync().ConfigureAwait(false); }
            finally { reservation.Dispose(); }
            throw;
        }
        static bool Digest(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    }, token);

    public MovieAddressEvidence GetCurrent()
    {
        var value = evidence ?? throw new ObjectDisposedException(nameof(CinematicPlacementInspection));
        try { lease.Session.EnsureCurrent(); return value; }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref evidence, null) is null) return;
        try { lease.Dispose(); }
        finally { retained.Dispose(); }
    }
}
