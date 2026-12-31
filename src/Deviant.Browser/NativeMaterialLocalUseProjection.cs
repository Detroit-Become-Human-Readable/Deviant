using System.Collections.Immutable;
using System.Globalization;
using Deviant.Assets;
using Deviant.Core;

namespace Deviant.Browser;

public sealed record NativeMaterialLocalUseRow(long PayloadOrdinal, uint PayloadType, uint PayloadId,
    NativeMaterialPayloadUseKind Kind, string Source, int Sequence, bool Unique, bool SelectedPrimitive,
    int? Group = null, int? Primitive = null, int? Slot = null, string? Shader = null, string? Texture = null);

public sealed record NativeMaterialLocalUseReport(long Container, long Catalog, bool MeshCoverageComplete,
    bool PayloadCoverageComplete, bool LimitReached, int KnownCatalogRows, int KnownFileTextReferences,
    int KnownPrimitiveSlots, int OtherKnownPrimitiveSlots, int PossibleMatches, int UnresolvedGaps,
    int UnknownFrameCount, int OpaqueShaderSuffixes, int OmittedDisplayRows,
    ImmutableArray<NativeMaterialLocalUseRow> Rows, ImmutableArray<string> GapCodes)
{
    public string Scope => "SelectedContainerAndSelectedCatalogOnly";
    public string OtherConsumers => "Unresolved";
}

/// <summary>Pure bounded presentation projection of exact selected typed payload use observations.
/// A unique row is a resolved local reference, never a guarantee of exclusive ownership.</summary>
public static class NativeMaterialLocalUseProjection
{
    public const int MaximumDisplayRows = 80;
    public const int MaximumUseObservations = 50_000;
    public static NativeMaterialLocalUseReport Project(NativeMaterialBindingCensus census,
        NativeMaterialCensusCatalog catalog, MaterialSlotKey selected, IReadOnlyList<ResourceRecord> payloads,
        int displayLimit = MaximumDisplayRows, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(census);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(payloads);
        token.ThrowIfCancellationRequested();
        if (displayLimit < 0 || displayLimit > MaximumDisplayRows || payloads.Count is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(displayLimit));
        var membership = catalog.Membership;
        if (selected.Container != census.Container.Ordinal || membership.Revision != census.Revision ||
            membership.CatalogIdentity.IndexContentId != census.Revision.IndexContentId ||
            catalog.Companion.NavigationTarget != census.Container ||
            payloads.Any(p => p.Ordinal < 0 || p.Type is not (2229 or 2230) || p.Validity != ResourceValidity.Valid) ||
            payloads.Select(p => p.Ordinal).Distinct().Count() != payloads.Count)
            throw new InvalidDataException("Selected payload and local census belong to different sources.");
        var ordered = payloads.OrderBy(p => p.Ordinal).ToArray();
        var rows = ImmutableArray.CreateBuilder<NativeMaterialLocalUseRow>();
        var useLookup = census.PrimitiveSlots.OrderBy(s => s.Mesh.Key,StringComparer.Ordinal)
            .ThenBy(s => s.Group).ThenBy(s => s.Primitive).ThenBy(s => s.Slot)
            .SelectMany(s => s.TextureCandidates.Select(t => (t,s))).ToLookup(x => x.t,x => x.s);
        var orderedTextures = census.Textures.OrderBy(t => t.Texture.Key,StringComparer.Ordinal).ToArray();
        int catalogRows = 0, fileText = 0, primitive = 0, other = 0, possible = 0, count = 0;
        bool projectionLimit = false;
        try
        {
            foreach (var payload in ordered)
            {
                token.ThrowIfCancellationRequested();
                var identity = new ResourceIdentity(census.Revision.IndexContentId, payload.Ordinal);
                string id = payload.Id.ToString(CultureInfo.InvariantCulture);
                foreach (var row in membership.TextureReferences.Where(r => r.Reference.ResourceType == payload.Type &&
                    r.Reference.Id == id && (r.Candidates.Count == 0 || r.Candidates.Contains(identity))).OrderBy(r => r.ReferenceIndex))
                {
                    var unique = row.ResolutionStatus == ReferenceStatus.Unique && row.Candidates.Count == 1 && row.Candidates[0] == identity && !row.IsDuplicate;
                    Add(new(payload.Ordinal,payload.Type,payload.Id,NativeMaterialPayloadUseKind.CatalogReference,
                        membership.CatalogIdentity.Key,row.ReferenceIndex,unique,false));
                }
                foreach (var texture in orderedTextures)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var reference in texture.PayloadReferences.Where(r => r.Type == payload.Type &&
                        r.Id == id && (r.Candidates.IsEmpty || r.Candidates.Contains(identity))).OrderBy(r => r.Sequence))
                    {
                        bool unique = texture.Catalog == membership.CatalogIdentity && reference.Status == ReferenceStatus.Unique &&
                            reference.Candidates.Length == 1 && reference.Candidates[0] == identity && reference.CatalogReferenceIndices.Length == 1 && texture.FileTextSha256 != null;
                        Add(new(payload.Ordinal,payload.Type,payload.Id,NativeMaterialPayloadUseKind.FileTextReference,
                            texture.Texture.Key,reference.Sequence,unique,false,Texture:texture.Texture.MemberPath));
                        foreach (var use in useLookup[texture.Texture])
                        {
                            bool isSelected = use.Mesh.Ordinal == selected.Container && use.Mesh.MemberPath == selected.MeshMember &&
                                use.Group == selected.Group && use.Primitive == selected.Primitive && use.Slot == selected.Slot;
                            Add(new(payload.Ordinal,payload.Type,payload.Id,NativeMaterialPayloadUseKind.PrimitiveSlot,
                                use.Mesh.Key,reference.Sequence,unique && use.Status == NativeStoredBindingStatus.Unique,
                                isSelected,use.Group,use.Primitive,use.Slot,use.Shader.MemberPath,texture.Texture.MemberPath));
                        }
                    }
                }
            }
        }
        catch (ProjectionLimitException) { projectionLimit = true; }
        token.ThrowIfCancellationRequested();
        return new(census.Container.Ordinal,membership.CatalogIdentity.Ordinal,census.StoredMeshSlotCoverageComplete && !projectionLimit,
            census.CatalogPayloadCoverageComplete && !projectionLimit,census.LimitReached || projectionLimit,catalogRows,fileText,primitive,other,possible,
            census.Gaps.Length,census.OtherTypes.Sum(t => t.Frames),census.FrameOutcomes.Count(f => f.UnparsedSuffixExtent?.Length > 0),
            count-rows.Count,rows.ToImmutable(),census.Gaps.Select(g => g.Code).Distinct().Order(StringComparer.Ordinal).ToImmutableArray());

        void Add(NativeMaterialLocalUseRow row)
        {
            token.ThrowIfCancellationRequested();
            if (count >= MaximumUseObservations) throw new ProjectionLimitException();
            count = checked(count+1);
            if (!row.Unique) possible = checked(possible+1);
            else switch (row.Kind)
            {
                case NativeMaterialPayloadUseKind.CatalogReference: catalogRows++; break;
                case NativeMaterialPayloadUseKind.FileTextReference: fileText++; break;
                case NativeMaterialPayloadUseKind.PrimitiveSlot: primitive++; if (!row.SelectedPrimitive) other++; break;
            }
            if (rows.Count < displayLimit) rows.Add(row);
        }
    }
    private sealed class ProjectionLimitException : Exception;
}
