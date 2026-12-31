using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;

namespace Deviant.Browser;

public enum NativeMaterialInventoryState { Observed, Incomplete, Missing, Duplicate, InvalidSource, Stale, Malformed, Skipped, Limit }
public enum NativeMaterialPayloadUseKind { CatalogReference, FileTextReference, PrimitiveSlot }

/// <summary>Bounded supplied source evidence, not a claim that the physical archive is current.</summary>
public sealed record NativeMaterialArchiveObservation(ResourceRecord Row, SourceRevision Revision,
    LocalizationReferenceReadResult? Catalog = null, ReadOnlyMemory<byte> CatalogTable = default,
    NativeMaterialBindingCensus? Directory = null, string? SkipReason = null);
public sealed record NativeMaterialInventoryEntry(ResourceRecord Row, NativeMaterialInventoryState State,
    string? Diagnostic = null);
public sealed record NativeMaterialArchiveGap(long? Ordinal, string Code, string? Diagnostic = null);
public sealed record NativeMaterialArchiveTypeCount(uint Type, int Rows);
public sealed record NativeMaterialPayloadUse(ResourceIdentity Payload, uint Type, uint Id,
    NativeMaterialPayloadUseKind Kind, ResourceIdentity Source, int Sequence,
    bool Unique, ResourceIdentity? Texture = null, ResourceIdentity? Shader = null,
    int? Group = null, int? Primitive = null, int? Slot = null);
public sealed record NativeMaterialArchiveCensusLimits(int MaximumIndexRows = 1_000_000,
    int MaximumInventoryRows = 100_000, int MaximumEvidenceUnits = 2_000_000)
{
    internal void Validate()
    {
        if (MaximumIndexRows is < 1 or > 2_000_000 || MaximumInventoryRows is < 1 or > 200_000 ||
            MaximumEvidenceUnits is < 1 or > 4_000_000)
            throw new ArgumentOutOfRangeException(nameof(NativeMaterialArchiveCensusLimits));
    }
}
public sealed record NativeMaterialArchiveCensus(SourceRevision Revision,
    ImmutableArray<NativeMaterialInventoryEntry> Inventory,
    ImmutableArray<NativeMaterialArchiveGap> Gaps,
    ImmutableArray<NativeMaterialPayloadUse> PayloadUses,
    ImmutableArray<NativeMaterialArchiveTypeCount> OtherArchiveTypes,
    ImmutableArray<NativeMaterialOtherType> OtherDirectoryTypes,
    ImmutableArray<NativeMaterialArchiveTypeCount> OtherCatalogReferenceTypes,
    bool LimitReached, int OpaqueShaderSuffixes)
{
    public bool SuppliedStoredCoverageComplete => !LimitReached && Gaps.IsEmpty &&
        Inventory.All(row => row.State == NativeMaterialInventoryState.Observed);
    public string Scope => "SuppliedSnapshotType3And29SupportedStoredClasses";
    public string PhysicalArchiveCurrent => "Unverified";
    public string SharedUseOutsideSupportedClasses => "Unresolved";
}

/// <summary>Pure aggregation. It never opens archive paths or certifies exclusivity.</summary>
public static class NativeMaterialArchiveCensusReader
{
    public static NativeMaterialArchiveCensus Aggregate(ArchiveSnapshot snapshot,
        IReadOnlyList<NativeMaterialArchiveObservation> supplied,
        NativeMaterialArchiveCensusLimits? limits = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(supplied);
        limits ??= new();
        limits.Validate();
        token.ThrowIfCancellationRequested();
        var revision = new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp);
        var ledger = new List<NativeMaterialInventoryEntry>();
        var gaps = new List<NativeMaterialArchiveGap>();
        var uses = new List<NativeMaterialPayloadUse>();
        ImmutableArray<NativeMaterialArchiveTypeCount> other = [];
        var otherFrames = new Dictionary<uint, int>();
        var otherCatalog = new Dictionary<uint,int>();
        bool capped = false;
        long budget = 0; int opaqueSuffixes = 0;
        if (snapshot.Version != IndexLayout.SupportedVersion)
        {
            gaps.Add(new(null, "SnapshotVersionUnsupported"));
            return Result();
        }
        if (!IsHash(snapshot.IndexContentId) || !IsHash(snapshot.PhysicalSourceStamp))
        {
            gaps.Add(new(null, "SnapshotRevisionMalformed"));
            return Result();
        }
        if (snapshot.Records.Count > limits.MaximumIndexRows ||
            supplied.Count > limits.MaximumInventoryRows)
        {
            capped = true;
            gaps.Add(new(null, "InventoryLimit"));
            return Result();
        }
        var rows = snapshot.Records.ToArray();
        if (rows.Length != snapshot.DeclaredCount || rows.Any(row => row.Ordinal < 0 || row.Ordinal >= rows.Length) ||
            rows.Select(row => row.Ordinal).Distinct().Count() != rows.Length)
        {
            gaps.Add(new(null, "SnapshotInventoryMalformed", "Declared count or ordinal universe differs."));
            return Result();
        }
        var expected = rows.Where(row => row.Type is 3 or 29).OrderBy(row => row.Ordinal).ToArray();
        if (expected.Length > limits.MaximumInventoryRows)
        {
            capped = true;
            gaps.Add(new(null, "InventoryLimit"));
            return Result();
        }
        var byOrdinal = rows.ToDictionary(row => row.Ordinal);
        var byTypedId = rows.GroupBy(row => (row.Type, row.Id)).ToDictionary(g => g.Key,
            g => g.OrderBy(row => row.Ordinal).ToArray());
        other = rows.Where(row => row.Type is not (3 or 29 or 2229 or 2230))
            .GroupBy(row => row.Type).OrderBy(g => g.Key).Select(g => new NativeMaterialArchiveTypeCount(g.Key, g.Count())).ToImmutableArray();
        var observations = supplied.GroupBy(item => item.Row.Ordinal).ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var ordinal in observations.Keys.Order())
            if (!byOrdinal.TryGetValue(ordinal, out var row) || row.Type is not (3 or 29))
                gaps.Add(new(ordinal, "UnexpectedObservation"));
        var catalogs = new Dictionary<long, (NativeMaterialArchiveObservation Evidence, AssetRelationship[] Rows)>();
        var dirs = new Dictionary<long, NativeMaterialBindingCensus>();
        var states = new Dictionary<long, NativeMaterialInventoryEntry>();
        foreach (var row in expected)
        {
            token.ThrowIfCancellationRequested();
            if (row.Validity != ResourceValidity.Valid || row.Offset < 0 || row.StoredSize <= 0 || row.Offset > long.MaxValue - row.StoredSize)
                State(row, NativeMaterialInventoryState.InvalidSource, "InvalidSource");
            else if (!observations.TryGetValue(row.Ordinal, out var entries))
                State(row, NativeMaterialInventoryState.Missing, "MissingObservation");
            else if (entries.Length != 1)
                State(row, NativeMaterialInventoryState.Duplicate, "DuplicateObservation");
            else if (entries[0].Row != row || entries[0].Revision != revision)
                State(row, NativeMaterialInventoryState.Stale, "StaleObservation");
            else if (entries[0].SkipReason != null)
                State(row, NativeMaterialInventoryState.Skipped, "SkippedObservation", entries[0].SkipReason);
            else if (capped)
                State(row, NativeMaterialInventoryState.Limit, "EvidenceLimit");
            else
            {
                var entry = entries[0];
                int firstUse = uses.Count;
                try
                {
                    if (row.Type == 3)
                    {
                        var parsed = ValidateCatalog(row, entry);
                        if (parsed == null) { State(row, NativeMaterialInventoryState.Malformed, "CatalogEvidenceMalformed"); continue; }
                        catalogs.Add(row.Ordinal, (entry, parsed));
                        foreach (var relationship in parsed.Where(r => r.Reference.ResourceType is 2229 or 2230))
                        {
                            uint type = relationship.Reference.ResourceType!.Value;
                            uint id = uint.Parse(relationship.Reference.Id, CultureInfo.InvariantCulture);
                            int sequence = checked((int)((relationship.Evidence.PhysicalExtent!.Offset - row.Offset - 20) / 9));
                            var candidates = Candidates(type, id);
                            foreach (var candidate in candidates)
                                AddUse(candidate, NativeMaterialPayloadUseKind.CatalogReference, Identity(row.Ordinal), sequence,
                                    candidates.Length == 1);
                        }
                    }
                    else
                    {
                        var directory = entry.Directory;
                        if (entry.Catalog != null || !entry.CatalogTable.IsEmpty || directory == null ||
                            directory.Container != Identity(row.Ordinal) || directory.Revision != revision ||
                            !ValidDirectory(directory))
                        { State(row, NativeMaterialInventoryState.Malformed, "DirectoryEvidenceMalformed"); continue; }
                        dirs.Add(row.Ordinal, directory);
                    }
                    State(row, NativeMaterialInventoryState.Observed);
                }
                catch (EvidenceLimitException)
                {
                    catalogs.Remove(row.Ordinal); dirs.Remove(row.Ordinal);
                    uses.RemoveRange(firstUse, uses.Count - firstUse);
                    capped = true;
                    State(row, NativeMaterialInventoryState.Limit, "EvidenceLimit");
                }
            }
        }

        // Every supplied catalog companion is independently qualified from its exact typed rows.
        var companions = new Dictionary<long, List<long>>();
        var catalogPayloadRows = new Dictionary<long, Dictionary<(uint Type, string Id), int[]>>();
        foreach (var (ordinal, catalog) in catalogs.OrderBy(x => x.Key))
        {
            token.ThrowIfCancellationRequested();
            foreach (var link in catalog.Rows)
                if (link.Reference.ResourceType is { } type && type is not (29 or 2229 or 2230))
                    otherCatalog[type] = checked(otherCatalog.GetValueOrDefault(type) + 1);
            var payloads = catalog.Rows.Select((link, index) => (link,index))
                .Where(x => x.link.Reference.ResourceType is 2229 or 2230)
                .GroupBy(x => (x.link.Reference.ResourceType!.Value, x.link.Reference.Id))
                .ToDictionary(g => g.Key,g => g.Select(x => x.index).ToArray());
            catalogPayloadRows[ordinal] = payloads;
            foreach (var (key, indices) in payloads)
            {
                var candidates = Candidates(key.Item1,uint.Parse(key.Item2,CultureInfo.InvariantCulture));
                if (indices.Length != 1 || candidates.Length != 1 || candidates[0].Validity != ResourceValidity.Valid)
                    State(byOrdinal[ordinal], NativeMaterialInventoryState.Incomplete, "CatalogPayloadUnresolved", $"{key.Item1}/{key.Item2}");
            }
            var links = catalog.Rows.Where(r => r.Reference.ResourceType == 29).ToArray();
            if (links.Length != 1 || links[0].NavigationTarget is not { } target ||
                !byOrdinal.TryGetValue(target.Ordinal, out var targetRow) || targetRow.Validity != ResourceValidity.Valid)
                State(byOrdinal[ordinal], NativeMaterialInventoryState.Incomplete, "CatalogCompanionUnresolved");
            // Even ambiguous/multiple catalog links count as possible associations.
            foreach (var candidate in links.SelectMany(link => link.Resolution.Candidates).Select(c => c.Ordinal).Distinct())
            {
                if (!companions.TryGetValue(candidate, out var list)) companions.Add(candidate, list = []);
                list.Add(ordinal);
            }
        }

        foreach (var (ordinal, directory) in dirs.OrderBy(x => x.Key))
        {
            token.ThrowIfCancellationRequested();
            if (capped) { State(byOrdinal[ordinal], NativeMaterialInventoryState.Limit, "EvidenceLimit"); continue; }
            var row = byOrdinal[ordinal];
            if (!directory.StoredMeshSlotCoverageComplete || !directory.CatalogPayloadCoverageComplete ||
                directory.FrameOutcomes.Any(f => !f.Parsed) ||
                directory.Primitives.Any(p => p.Status is not (NativeStoredBindingStatus.Unique or NativeStoredBindingStatus.Unbound)) ||
                directory.ShaderSlots.Any(s => s.Status is not (NativeStoredBindingStatus.Unique or NativeStoredBindingStatus.Unbound)))
                State(row, NativeMaterialInventoryState.Incomplete, "DirectoryCoverageIncomplete");
            foreach (var gap in directory.Gaps)
                gaps.Add(new(ordinal, "Directory/" + gap.Code, gap.Member?.Key ?? gap.Diagnostic));
            opaqueSuffixes += directory.FrameOutcomes.Count(f => f.UnparsedSuffixExtent?.Length > 0);
            foreach (var frameType in directory.OtherTypes)
                otherFrames[frameType.Type] = checked(otherFrames.GetValueOrDefault(frameType.Type) + frameType.Frames);
            try
            {
                var slotsByTexture = directory.PrimitiveSlots.SelectMany(slot => slot.TextureCandidates.Select(tex => (tex,slot)))
                    .ToLookup(x => x.tex,x => x.slot);
                foreach (var t in directory.Textures)
                {
                    token.ThrowIfCancellationRequested();
                    long owner = -1;
                    bool catalogQualified = companions.TryGetValue(ordinal, out var ids) && ids.Count == 1 &&
                        t.Catalog == Identity(ids[0]) && states[ids[0]].State == NativeMaterialInventoryState.Observed;
                    if (catalogQualified) owner = ids![0];
                    if (!catalogQualified)
                        State(row, NativeMaterialInventoryState.Incomplete, "DirectoryCatalogAssociationUnresolved", t.Texture.Key);
                    foreach (var reference in t.PayloadReferences)
                    {
                        if (reference.Type is not (2229 or 2230) ||
                            !uint.TryParse(reference.Id, NumberStyles.None, CultureInfo.InvariantCulture, out uint id))
                        { State(row, NativeMaterialInventoryState.Incomplete, "UnsupportedPayloadType", t.Texture.Key); continue; }
                        var candidates = Candidates(reference.Type, id);
                        bool unique = false;
                        if (catalogQualified)
                        {
                            var matching = catalogPayloadRows[owner].GetValueOrDefault((reference.Type,reference.Id)) ?? [];
                            var verifiedCandidates = matching.Length == 0 ? [] : candidates.Select(c => Identity(c.Ordinal)).ToArray();
                            var expectedStatus = matching.Length == 0 ? ReferenceStatus.Missing :
                                matching.Length > 1 || candidates.Length > 1 ? ReferenceStatus.Ambiguous :
                                candidates.Length == 0 ? ReferenceStatus.Missing : ReferenceStatus.Unique;
                            if (!reference.CatalogReferenceIndices.SequenceEqual(matching) ||
                                !EqualIdentities(reference.Candidates, verifiedCandidates) || reference.Status != expectedStatus)
                                State(row, NativeMaterialInventoryState.Incomplete, "FileTextCatalogMismatch", t.Texture.Key);
                            else unique = expectedStatus == ReferenceStatus.Unique && candidates.Length == 1 && candidates[0].Validity == ResourceValidity.Valid;
                        }
                        if (!unique)
                            State(row, NativeMaterialInventoryState.Incomplete, "PayloadResolutionUnresolved", t.Texture.Key);
                        foreach (var candidate in candidates)
                        {
                            AddUse(candidate, NativeMaterialPayloadUseKind.FileTextReference, t.Texture, reference.Sequence, unique);
                            foreach (var slot in slotsByTexture[t.Texture])
                                AddUse(candidate, NativeMaterialPayloadUseKind.PrimitiveSlot, slot.Mesh, reference.Sequence,
                                    unique && slot.Status == NativeStoredBindingStatus.Unique, t.Texture, slot.Shader, slot.Group, slot.Primitive, slot.Slot);
                        }
                    }
                }
            }
            catch (EvidenceLimitException)
            {
                capped = true;
                State(row, NativeMaterialInventoryState.Limit, "EvidenceLimit");
            }
        }
        ledger.AddRange(expected.Select(row => states[row.Ordinal]));
        return Result();

        ResourceIdentity Identity(long ordinal) => new(snapshot.IndexContentId, ordinal);
        ResourceRecord[] Candidates(uint type, uint id) => byTypedId.GetValueOrDefault((type, id)) ?? [];
        void Charge(long count)
        {
            if (count < 0 || count > limits.MaximumEvidenceUnits - budget) throw new EvidenceLimitException();
            budget += count;
        }
        void State(ResourceRecord row, NativeMaterialInventoryState state, string? code = null, string? detail = null)
        {
            if (!states.TryGetValue(row.Ordinal, out var prior) || prior.State == NativeMaterialInventoryState.Observed ||
                state == NativeMaterialInventoryState.Limit)
                states[row.Ordinal] = new(row, state, code);
            if (code != null) gaps.Add(new(row.Ordinal, code, detail));
        }
        void AddUse(ResourceRecord payload, NativeMaterialPayloadUseKind kind, ResourceIdentity source, int sequence,
            bool unique, ResourceIdentity? texture = null, ResourceIdentity? shader = null, int? group = null, int? primitive = null, int? slot = null)
        {
            Charge(1);
            uses.Add(new(Identity(payload.Ordinal), payload.Type, payload.Id, kind, source, sequence,
                unique && payload.Validity == ResourceValidity.Valid, texture, shader, group, primitive, slot));
        }
        AssetRelationship[]? ValidateCatalog(ResourceRecord row, NativeMaterialArchiveObservation input)
        {
            var result = input.Catalog;
            if (result == null || input.Directory != null || result.Source != Identity(row.Ordinal) ||
                result.Revision != revision || result.RelativeSource != row.VolumeName ||
                result.Status != LocalizationReferenceReadStatus.Verified ||
                input.CatalogTable.Length < 20 || input.CatalogTable.Length > 20 + 9 * LocalizationReferenceReader.MaximumReferenceCount ||
                input.CatalogTable.Length > row.StoredSize || result.Relationships.Count > LocalizationReferenceReader.MaximumReferenceCount)
                return null;
            var raw = input.CatalogTable.ToArray();
            if (!raw.AsSpan(0,8).SequenceEqual("COM_CONT"u8) || Word(raw,8) != 6) return null;
            uint length = Word(raw,12), count = Word(raw,16);
            if (count > LocalizationReferenceReader.MaximumReferenceCount || raw.Length != 20 + count * 9 ||
                count != result.Relationships.Count || length < 4 + count * 9 || length > row.StoredSize - 16 ||
                !string.Equals(Hash(raw), result.ReferenceTableSha256, StringComparison.OrdinalIgnoreCase))
                return null;
            Charge(count);
            var relationships = result.Relationships.ToArray();
            for (int i = 0; i < relationships.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var link = relationships[i];
                int offset = 20 + i * 9;
                uint type = Word(raw,offset), id = Word(raw,offset + 4);
                var candidates = Candidates(type,id);
                Charge((long)candidates.Length + link.Resolution.Candidates.Count);
                var status = candidates.Length == 0 ? ReferenceStatus.Missing : candidates.Length == 1 ?
                    ReferenceStatus.Unique : ReferenceStatus.Ambiguous;
                if (link.Source != result.Source || link.Reference.Owner != result.Source ||
                    link.Reference.Namespace != IdentifierNamespace.Archive || link.Reference.ResourceType != type ||
                    link.Reference.Id != id.ToString(CultureInfo.InvariantCulture) ||
                    link.Evidence is not { Verified: true, Source: "COM_CONT v6", PhysicalExtent: { } extent } ||
                    link.Evidence.SourceReferenceTrailer != raw[offset + 8] || extent.RelativeSource != row.VolumeName ||
                    extent.Offset != row.Offset + offset || extent.Length != 9 ||
                    !string.Equals(extent.PayloadSha256, Hash(raw.AsSpan(offset,9)), StringComparison.OrdinalIgnoreCase) ||
                    link.Resolution.Status != status ||
                    !EqualIdentities(link.Resolution.Candidates, candidates.Select(c => Identity(c.Ordinal))))
                    return null;
            }
            return relationships;
        }
        bool ValidDirectory(NativeMaterialBindingCensus d)
        {
            Charge((long)d.FrameOutcomes.Length + d.Primitives.Length + d.ShaderSlots.Length + d.PrimitiveSlots.Length + d.Textures.Length + d.OtherTypes.Length + d.Gaps.Length);
            if (!IsHash(d.DirectorySha256) || !IsHash(d.FramesSha256) || d.DeclaredFrames < 0 || d.ObservedFrames < 0 ||
                d.ObservedFrames > d.DeclaredFrames || d.OtherTypes.Any(o => o.Frames <= 0 || o.Type is 2130 or 2133 or 2137) ||
                d.OtherTypes.Select(o => o.Type).Distinct().Count() != d.OtherTypes.Length ||
                (long)d.FrameOutcomes.Length + d.OtherTypes.Sum(o => (long)o.Frames) > d.ObservedFrames ||
                !d.LimitReached && (long)d.FrameOutcomes.Length + d.OtherTypes.Sum(o => (long)o.Frames) != d.ObservedFrames)
                return false;
            bool Member(ResourceIdentity id) => id.IndexContentId == revision.IndexContentId &&
                id.Ordinal == d.Container.Ordinal && !string.IsNullOrEmpty(id.MemberPath);
            if (d.FrameOutcomes.Any(f => !Member(f.Member) || !IsHash(f.Sha256) || f.Type is not (2130 or 2133 or 2137)) ||
                d.FrameOutcomes.Select(f => f.Member).Distinct().Count() != d.FrameOutcomes.Length ||
                d.Primitives.Select(p => (p.Mesh,p.Group,p.Primitive)).Distinct().Count() != d.Primitives.Length ||
                d.ShaderSlots.Select(s => (s.Shader,s.Slot)).Distinct().Count() != d.ShaderSlots.Length ||
                d.PrimitiveSlots.Select(s => (s.Mesh,s.Group,s.Primitive,s.Shader,s.Slot)).Distinct().Count() != d.PrimitiveSlots.Length ||
                d.Textures.Select(t => t.Texture).Distinct().Count() != d.Textures.Length)
                return false;
            var frameRows = new Dictionary<ResourceIdentity, (int Index, uint Type, uint Id)>();
            var frameIndices = new HashSet<int>();
            foreach (var f in d.FrameOutcomes)
            {
                string[] parts = f.Member.MemberPath!.Split('/');
                if (parts.Length != 4 || parts[0] != "dc-object" ||
                    !int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out int index) ||
                    index < 0 || index >= d.ObservedFrames || !frameIndices.Add(index) ||
                    !uint.TryParse(parts[2],NumberStyles.None,CultureInfo.InvariantCulture,out uint type) || type != f.Type ||
                    !uint.TryParse(parts[3],NumberStyles.None,CultureInfo.InvariantCulture,out uint id))
                    return false;
                frameRows.Add(f.Member,(index,type,id));
            }
            var native = frameRows.GroupBy(x => (x.Value.Type,x.Value.Id))
                .ToDictionary(g => g.Key,g => g.Select(x => x.Key).ToArray());
            bool Binding(uint type,uint id,uint expected,NativeStoredBindingStatus status,ImmutableArray<ResourceIdentity> candidates)
            {
                bool unbound = expected == 2137 ? type is 0 or uint.MaxValue || id is 0 or uint.MaxValue : type == 0 && id == 0;
                if (unbound) return status == NativeStoredBindingStatus.Unbound && candidates.IsEmpty;
                if (type != expected) return status == NativeStoredBindingStatus.Unsupported && candidates.IsEmpty;
                // Limit-truncated frame outcomes cannot prove a complete candidate set.
                if (d.LimitReached) return candidates.All(c => Member(c));
                var actual = native.GetValueOrDefault((type,id)) ?? [];
                var expectedStatus = actual.Length == 0 ? NativeStoredBindingStatus.Missing :
                    actual.Length == 1 ? NativeStoredBindingStatus.Unique : NativeStoredBindingStatus.Ambiguous;
                return expectedStatus == status && EqualIdentities(actual,candidates);
            }
            var frames = d.FrameOutcomes.ToDictionary(f => f.Member);
            bool Frame(ResourceIdentity id,uint type) => frames.TryGetValue(id,out var frame) && frame.Type == type;
            var primitives = d.Primitives.ToDictionary(p => (p.Mesh,p.Group,p.Primitive));
            var slots = d.ShaderSlots.ToDictionary(s => (s.Shader,s.Slot));
            foreach (var p in d.Primitives)
            {
                Charge(p.ShaderCandidates.Length);
                if (!Frame(p.Mesh,2130) || p.Group < 0 || p.Primitive < 0 || !IsHash(p.PartSha256) ||
                    p.PartExtent.Container != d.Container || p.PartExtent.Offset < 0 || p.PartExtent.Length <= 0 ||
                    p.Material.ResourceType is not { } type ||
                    !uint.TryParse(p.Material.Id,NumberStyles.None,CultureInfo.InvariantCulture,out uint id) ||
                    !Binding(type,id,2133,p.Status,p.ShaderCandidates)) return false;
            }
            foreach (var s in d.ShaderSlots)
            {
                Charge(s.TextureCandidates.Length);
                if (!Frame(s.Shader,2133) || s.Slot < 0 || !IsHash(s.Sha256) || s.Extent.Container != d.Container ||
                    s.Extent.Offset < 0 || s.Extent.Length <= 0 ||
                    !Binding(s.Type,s.Id,2137,s.Status,s.TextureCandidates)) return false;
            }
            foreach (var s in d.PrimitiveSlots)
            {
                Charge(s.TextureCandidates.Length);
                if (!primitives.TryGetValue((s.Mesh,s.Group,s.Primitive), out var p) || p.Status != NativeStoredBindingStatus.Unique ||
                    !p.ShaderCandidates.SequenceEqual(new[] { s.Shader }) || !slots.TryGetValue((s.Shader,s.Slot),out var original) ||
                    original.Status != s.Status || original.Sha256 != s.SlotSha256 || original.Extent != s.SlotExtent ||
                    !original.TextureCandidates.SequenceEqual(s.TextureCandidates)) return false;
            }
            foreach (var t in d.Textures)
            {
                Charge(t.PayloadReferences.Length);
                if (!Frame(t.Texture,2137) || frames[t.Texture].Sha256 != t.FrameSha256 ||
                    t.PayloadReferences.Select(r => r.Sequence).Order().Where((value,index) => value != index).Any() ||
                    frames[t.Texture].Parsed && (!IsHash(t.FileTextSha256) || t.FileTextExtent is not { } fileText ||
                        fileText.Container != d.Container || fileText.Offset < 0 || fileText.Length <= 0)) return false;
                foreach (var r in t.PayloadReferences) Charge((long)r.Candidates.Length + r.CatalogReferenceIndices.Length);
            }
            if (!d.LimitReached)
            {
                var primitiveCounts = d.Primitives.GroupBy(p => p.Mesh).ToDictionary(g => g.Key,g => g.Count());
                var slotCounts = d.ShaderSlots.GroupBy(s => s.Shader).ToDictionary(g => g.Key,g => g.Count());
                var textureCounts = d.Textures.ToDictionary(t => t.Texture,t => t.PayloadReferences.Length);
                foreach (var f in d.FrameOutcomes.Where(f => f.Parsed))
                {
                    int actual = f.Type switch { 2130 => primitiveCounts.GetValueOrDefault(f.Member),
                        2133 => slotCounts.GetValueOrDefault(f.Member),
                        _ => textureCounts.GetValueOrDefault(f.Member,-1) };
                    if (f.StoredChildCount != actual) return false;
                }
                var counts = slotCounts;
                long expectedUses = d.Primitives.Where(p => p.Status == NativeStoredBindingStatus.Unique && p.ShaderCandidates.Length == 1)
                    .Sum(p => (long)counts.GetValueOrDefault(p.ShaderCandidates[0]));
                if (expectedUses != d.PrimitiveSlots.Length || d.Textures.Length != d.FrameOutcomes.Count(f => f.Type == 2137)) return false;
            }
            return true;
        }
        NativeMaterialArchiveCensus Result() => new(revision, ledger.ToImmutableArray(), gaps.ToImmutableArray(),
            uses.OrderBy(u => u.Payload.Ordinal).ThenBy(u => u.Kind).ThenBy(u => u.Source.Key,StringComparer.Ordinal)
                .ThenBy(u => u.Group).ThenBy(u => u.Primitive).ThenBy(u => u.Slot).ThenBy(u => u.Sequence).ToImmutableArray(),
            other, otherFrames.OrderBy(x => x.Key).Select(x => new NativeMaterialOtherType(x.Key,x.Value)).ToImmutableArray(),
            otherCatalog.OrderBy(x => x.Key).Select(x => new NativeMaterialArchiveTypeCount(x.Key,x.Value)).ToImmutableArray(), capped, opaqueSuffixes);
    }

    private static uint Word(byte[] bytes,int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset,4));
    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool EqualIdentities(IEnumerable<ResourceIdentity> left,IEnumerable<ResourceIdentity> right) =>
        left.OrderBy(i => i.Key,StringComparer.Ordinal).SequenceEqual(right.OrderBy(i => i.Key,StringComparer.Ordinal));
    private sealed class EvidenceLimitException : Exception;
}
