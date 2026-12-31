using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One selected script and its condition references. The caller owns the existing
/// registry, if supplied. No catalog discovery, expression evaluation or scene loading.</summary>
public sealed class MovieConditionInspection : IDisposable
{
    private readonly ArchiveSourceSession.Lease lease;
    private readonly AssetMemoryBudget.Reservation reservation;
    private MovieConditionGraph? graph;

    private MovieConditionInspection(ArchiveSourceSession.Lease lease, AssetMemoryBudget.Reservation reservation,
        MovieConditionGraph graph)
    {
        this.lease = lease;
        this.reservation = reservation;
        this.graph = graph;
    }

    public static Task<MovieConditionInspection> ReadAsync(ArchiveSnapshot snapshot, SourceRevision revision,
        ResourceIdentity script, string expectedSha256, IReadOnlyList<int> offsets, AssetMemoryBudget budget,
        GameObjectRegistryGraph? registry = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (offsets.Count is < 1 or > MovieConditionReader.MaximumActions || expectedSha256 is not { Length:64 } ||
            !expectedSha256.All(Uri.IsHexDigit) || script.IndexContentId != snapshot.IndexContentId ||
            script.MemberPath != null || revision != new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp) ||
            snapshot.Version != IndexLayout.SupportedVersion ||
            snapshot.IndexStamp is not { Exists:true, Reliable:true, Error:null, Length: > 0 and <= 67108864 })
            throw new InvalidDataException("Invalid condition selection or source revision.");
        var selection = offsets.ToArray();
        return Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            var row = snapshot.RequireRecord(script.Ordinal);
            if (row.Type != MovieTimelineReader.ScriptResourceType ||
                row.StoredSize is < 29 or > MovieTimelineReader.MaximumBulkInputBytes)
                throw new InvalidDataException("Invalid selected movie script.");
            ValidateVolume(snapshot,row);

            // A single QD tree at a time, plus lookups, script bytes and the compact result.
            // The shared archive session charges its own in-flight read separately.
            var held = budget.Reserve(registry == null ? 96L << 20 : 208L << 20, "Selected movie conditions");
            ArchiveSourceSession.Lease? pin = null;
            try
            {
                pin = ArchiveSourceSession.Acquire(snapshot,budget.Reserve);
                var bytes = await pin.Session.ReadAsync(script,0,(int)row.StoredSize,token).ConfigureAwait(false);
                var result = MovieConditionReader.Read(bytes,row,script,revision,
                    new(row.VolumeName,row.Offset,row.StoredSize,expectedSha256),selection,token);
                if (registry != null)
                    result = await MovieConditionReader.ResolveExternalAsync(result,registry,ReadGroup,token)
                        .ConfigureAwait(false);
                pin.Session.EnsureCurrent();
                token.ThrowIfCancellationRequested();
                long retained = 8192 + result.References.Sum(e => 8192L +
                    2L*((e.Alias.Primary?.Context.StoredText?.Length??0)+(e.Alias.Fallback?.Context.StoredText?.Length??0)));
                if (retained > 8L << 20) throw new InvalidDataException("Condition result exceeds retention bound.");
                held.ReduceTo(retained);
                return new MovieConditionInspection(pin,held,result);

                async ValueTask<byte[]> ReadGroup(GameObjectRegistryGroup group, CancellationToken ct)
                {
                    ct.ThrowIfCancellationRequested();
                    var owner = snapshot.RequireRecord(group.Identity.Ordinal);
                    if (owner.Type != GameObjectRegistryReader.GroupType || owner.Id != group.NativeId ||
                        owner.Offset != group.Source.Offset || owner.StoredSize != group.Source.Length ||
                        owner.VolumeName != group.Source.RelativeSource || group.Revision != revision)
                        throw new InvalidDataException("Foreign condition group locator.");
                    ValidateVolume(snapshot,owner);
                    return await pin.Session.ReadAsync(group.Identity,0,(int)owner.StoredSize,ct).ConfigureAwait(false);
                }
            }
            catch
            {
                try { if (pin != null) await pin.DisposeAsync().ConfigureAwait(false); }
                finally { held.Dispose(); }
                throw;
            }
        },token);
    }

    private static void ValidateVolume(ArchiveSnapshot snapshot, ResourceRecord row)
    {
        if (row.Validity != ResourceValidity.Valid ||
            snapshot.Volumes.Where(v=>v.Package==row.Package).Take(2).ToArray() is not
                [{Stamp:{Exists:true,Reliable:true,Error:null}} volume] || volume.RelativeName != row.VolumeName ||
            !IndexLayout.InBounds(row.Offset,row.StoredSize,volume.Stamp.Length))
            throw new InvalidDataException("Unqualified movie condition volume.");
    }

    public MovieConditionGraph GetCurrent()
    {
        var value = graph ?? throw new ObjectDisposedException(nameof(MovieConditionInspection));
        try { lease.Session.EnsureCurrent(); return value; }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref graph,null) == null) return;
        try { lease.Dispose(); }
        finally { reservation.Dispose(); }
    }
}
