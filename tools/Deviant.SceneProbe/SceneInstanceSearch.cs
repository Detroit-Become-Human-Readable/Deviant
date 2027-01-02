using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Containers;
using Deviant.Formats.Scenes;

internal static class SceneInstanceSearch
{
    private const long MaximumStoredTotal = 512L << 20;
    private const int MaximumMatches = 512;
    private static readonly SegsDecodeLimits Limits = new(16 << 20, 64 << 20);
    private static bool Match(string name, string catalog, IReadOnlyList<string> terms) =>
        terms.Any(t => name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
            catalog.Contains(t, StringComparison.OrdinalIgnoreCase));

    internal static async Task<int> RunAsync(string path, string[] terms, bool exactCatalogIds = false)
    {
        if (terms.Length is < 1 or > 8 || terms.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 80))
            throw new ArgumentException("Supply 1–8 nonempty instance/catalog search terms.");
        var exactIds = new HashSet<string>(StringComparer.Ordinal);
        if (exactCatalogIds)
            foreach (var term in terms)
            {
                if (!uint.TryParse(term, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out uint id) ||
                    !exactIds.Add(id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    throw new ArgumentException("Supply distinct unsigned catalog IDs.");
            }
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var snapshot = await new ArchiveReader().OpenAsync(path, cancellationToken: token);
        var provider = new FileRevisionProvider();
        var depPath = Path.ChangeExtension(snapshot.IndexPath, ".dep");
        var stamp = provider.Capture(depPath);
        if (!stamp.Exists || stamp.Length is < 28 or > 64L * 1024 * 1024)
            throw new InvalidDataException("Dependency metadata unavailable or exceeds bound.");
        var dep = await File.ReadAllBytesAsync(depPath, token);
        if (dep.LongLength != stamp.Length || provider.Capture(depPath) != stamp)
            throw new InvalidDataException("Dependency source changed.");
        var owners = new SceneDependencyReader().FindSceneOwners(dep, snapshot, token);
        var catalogsById = snapshot.Records.Where(r => r.Type == 3).GroupBy(r => r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToDictionary(g => g.Key, g => g.Select(r => r.Ordinal).Take(4).ToArray(), StringComparer.Ordinal);
        var hits = new List<object>(); var failures = new List<object>();
        int checkedRoots = 0, matchedRoots = 0, totalMatches = 0, candidates = 0;
        long bytes = 0;
        foreach (int ordinal in owners)
        {
            token.ThrowIfCancellationRequested();
            var row = snapshot.Records[ordinal];
            if (row.StoredSize is < 16 or > 16L * 1024 * 1024 ||
                bytes > MaximumStoredTotal - row.StoredSize)
            {
                failures.Add(new { Ordinal = ordinal, Reason = "Stored byte cap" }); continue;
            }
            bytes += row.StoredSize;
            try
            {
                var container = await new SegsContainerReader().ReadAsync(snapshot, row, Limits, token);
                var decoded = new NativeObjectDirectoryLoader().Read(container, token);
                if (decoded.Value is not { } directory)
                { failures.Add(new { Ordinal = ordinal, Reason = string.Join("; ", decoded.Diagnostics) }); continue; }
                var entityReader = new SceneEntityReader(); var instanceReader = new SceneCatalogInstanceReader();
                var selected = new List<SceneCatalogInstance>();
                foreach (var frame in directory.Objects.Where(f => f.NativeType == SceneCatalogInstanceReader.NativeType))
                {
                    candidates++;
                    if (!entityReader.TryRead(frame, out var entity, out _, token) ||
                        !instanceReader.TryRead(frame, entity!, out var instance, out _, token))
                    { failures.Add(new { Ordinal = ordinal, Reason = "Unqualified instance", Member = frame.Identity.MemberPath }); continue; }
                    if (exactCatalogIds ? exactIds.Contains(instance!.Catalog.Id) :
                        Match(instance!.InstanceName, instance.CatalogName, terms)) selected.Add(instance);
                }
                checkedRoots++;
                if (selected.Count == 0) continue;
                matchedRoots++; totalMatches += selected.Count;
                if (hits.Count >= MaximumMatches) continue;
                var loaded = new SceneSectionReader().Read(decoded, token).Value;
                var resolver = new NativeReferenceResolver(directory);
                foreach (var instance in selected)
                {
                    if (hits.Count >= MaximumMatches) break;
                    var node = instance.Entity.Node == null ? null : resolver.Resolve(instance.Entity.Node);
                    var identity = node is { Status: ReferenceStatus.Unique, Candidates.Count: 1 } ? node.Candidates[0] : null;
                    var placement = identity == null ? null : loaded?.Hierarchy.Nodes.FirstOrDefault(n => n.Identity == identity);
                    var catalogs = catalogsById.GetValueOrDefault(instance.Catalog.Id) ?? [];
                    hits.Add(new { SceneOrdinal = ordinal, SceneId = row.Id, instance.Identity,
                        instance.InstanceName, instance.CatalogName, CatalogReference = instance.Catalog.Id,
                        CatalogOrdinals = catalogs, Node = identity, placement?.TransformStatus,
                        StoredWorld = placement?.WorldTransform, CameraCount = directory.Objects.Count(f => f.NativeType == 2007) });
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or OverflowException)
            { failures.Add(new { Ordinal = ordinal, Reason = ex.Message }); }
        }
        if (provider.Capture(depPath) != stamp || provider.Capture(snapshot.IndexPath) != snapshot.IndexStamp ||
            snapshot.Volumes.Any(v => provider.Capture(v.FilePath) != v.Stamp))
            throw new InvalidDataException("Archive changed during instance search.");
        Console.WriteLine(JsonSerializer.Serialize(new { snapshot.IndexContentId, snapshot.PhysicalSourceStamp,
            Terms = terms, ExactCatalogIds = exactCatalogIds, CandidateRoots = owners.Count, CheckedRoots = checkedRoots, MatchedRoots = matchedRoots,
            CandidateInstances = candidates, TotalMatches = totalMatches, Displayed = hits.Count, StoredBytes = bytes,
            Failures = failures.Take(40), FailureCount = failures.Count, Hits = hits },
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
}
