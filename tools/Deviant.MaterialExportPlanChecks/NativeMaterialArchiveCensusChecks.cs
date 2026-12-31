using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

internal static class NativeMaterialArchiveCensusChecks
{
    public static void Run(NativeMaterialBindingCensus directory, NativeMaterialBindingCensus catalogless, SourceRevision revision)
    {
        var rows = Enumerable.Range(0, 34).Select(i => new ResourceRecord(i, 9999, 0, (uint)i, 0, i * 100L, 100,0,"archive.dat")).ToArray();
        rows[31] = rows[31] with { Type = 29, Id = 456 };
        rows[32] = rows[32] with { Type = 3, Id = 8, Offset = 0, VolumeName = "catalog.dat" };
        rows[33] = rows[33] with { Type = 2229, Id = 123 };
        var stamp = new FileStamp(true,"fixture",20000,0,0,true);
        var snapshot = new ArchiveSnapshot("unopened.idx", revision.IndexContentId, IndexLayout.SupportedVersion, 0, new byte[73], (uint)rows.Length, rows,
            [], stamp, revision.PhysicalSourceStamp, []);
        ResourceIdentity Identity(long ordinal) => new(revision.IndexContentId, ordinal);
        NativeMaterialArchiveObservation Catalog(ArchiveSnapshot selected, params (uint Type,uint Id)[] references)
        {
            var raw = new byte[20 + references.Length*9];
            "COM_CONT"u8.CopyTo(raw); Word(raw,8,6); Word(raw,12,(uint)(raw.Length-16)); Word(raw,16,(uint)references.Length);
            var links = new List<AssetRelationship>();
            for(int i=0;i<references.Length;i++)
            {
                var (type,id)=references[i];
                int offset=20+i*9;
                Word(raw,offset,type); Word(raw,offset+4,id); raw[offset+8]=(byte)i;
                var targets=selected.Records.Where(r=>r.Type==type&&r.Id==id).Select(r=>Identity(r.Ordinal)).ToArray();
                var status=targets.Length==0?ReferenceStatus.Missing:targets.Length==1?ReferenceStatus.Unique:ReferenceStatus.Ambiguous;
                links.Add(new(Identity(32),AssetRelationshipKind.Dependency,"fixture",
                    new(IdentifierNamespace.Archive,id.ToString(System.Globalization.CultureInfo.InvariantCulture),Identity(32),type),
                    new(status,targets),new(true,"COM_CONT v6","fixture",
                    new(rows[32].VolumeName,rows[32].Offset+offset,9,Hash(raw.AsSpan(offset,9))),SourceReferenceTrailer:(byte)i)));
            }
            return new(rows[32],revision,new(Identity(32),revision,rows[32].VolumeName,
                LocalizationReferenceReadStatus.Verified,Hash(raw),links),raw);
        }
        var catalog = Catalog(snapshot,(2229,123),(29,456));
        var dir = new NativeMaterialArchiveObservation(rows[31],revision,Directory:directory);
        NativeMaterialArchiveCensus Aggregate(params NativeMaterialArchiveObservation[] obs) =>
            NativeMaterialArchiveCensusReader.Aggregate(snapshot,obs);
        var full=Aggregate(catalog,dir);
        Require(full.SuppliedStoredCoverageComplete && full.Inventory.Length==2 &&
            full.Inventory.All(x=>x.State==NativeMaterialInventoryState.Observed) &&
            full.PayloadUses.Count(x=>x.Kind==NativeMaterialPayloadUseKind.CatalogReference)==1 &&
            full.PayloadUses.Count(x=>x.Kind==NativeMaterialPayloadUseKind.FileTextReference)==2 &&
            full.PayloadUses.Count(x=>x.Kind==NativeMaterialPayloadUseKind.PrimitiveSlot)==8 &&
            full.PayloadUses.All(x=>x.Unique && x.Payload==Identity(33) && x.Type==2229) &&
            full.OtherArchiveTypes.Single(t=>t.Type==9999).Rows==31 && full.OtherDirectoryTypes.Single(t=>t.Type==9999).Frames==1 &&
            full.OpaqueShaderSuffixes==1 && full.PhysicalArchiveCurrent=="Unverified" && full.SharedUseOutsideSupportedClasses=="Unresolved",
            "Expected scoped complete inventory, duplicate uses and unknown consumers retained.");
        Require(JsonSerializer.SerializeToUtf8Bytes(full).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(Aggregate(dir,catalog))),
            "Aggregate input order changed result.");
        Require(Aggregate(dir).Inventory.Any(x=>x.Row.Ordinal==32&&x.State==NativeMaterialInventoryState.Missing),"Missing row invisible.");
        Require(Aggregate(dir,dir,catalog).Inventory.Any(x=>x.Row.Ordinal==31&&x.State==NativeMaterialInventoryState.Duplicate),"Duplicate directory accepted.");
        Require(Aggregate(dir,catalog,catalog).Inventory.Any(x=>x.Row.Ordinal==32&&x.State==NativeMaterialInventoryState.Duplicate),"Duplicate catalog accepted.");
        Require(Aggregate(catalog,dir with {Revision=revision with {PhysicalSourceStamp="stale"}}).Inventory.Any(x=>x.State==NativeMaterialInventoryState.Stale),"Stale source accepted.");
        Require(Aggregate(catalog,dir with {Row=rows[31] with {Offset=rows[31].Offset+1}}).Inventory.Any(x=>x.State==NativeMaterialInventoryState.Stale),"Wrong row accepted.");
        Require(Aggregate(catalog,dir with {SkipReason="metadata unavailable",Directory=null}).Inventory.Any(x=>x.State==NativeMaterialInventoryState.Skipped),"Skipped row invisible.");
        var omitted=Aggregate(catalog with {Catalog=catalog.Catalog! with {Relationships=catalog.Catalog.Relationships.Take(1).ToArray()}},dir);
        Require(omitted.Inventory.Any(x=>x.Row.Type==3&&x.State==NativeMaterialInventoryState.Malformed),"Omitted raw catalog relationship accepted.");
        var forged=Aggregate(catalog with {Catalog=catalog.Catalog! with {Relationships=catalog.Catalog.Relationships.Select(r=>r with {
            Resolution=new(ReferenceStatus.Unique,[Identity(0)])}).ToArray()}},dir);
        Require(forged.Inventory.Any(x=>x.Row.Type==3&&x.State==NativeMaterialInventoryState.Malformed),"Forged typed candidates accepted.");
        Require(!Aggregate(catalog,dir with {Directory=catalogless}).SuppliedStoredCoverageComplete,"Catalogless directory accepted.");
        var unknownCatalog=Aggregate(Catalog(snapshot,(2229,123),(29,456),(9999,0)),dir);
        Require(unknownCatalog.SuppliedStoredCoverageComplete && unknownCatalog.OtherCatalogReferenceTypes.Single().Type==9999 &&
            unknownCatalog.SharedUseOutsideSupportedClasses=="Unresolved","Unrelated additional native catalog type lost or certified.");
        var altered=directory with {Primitives=directory.Primitives.SetItem(0,directory.Primitives[0] with {
            ShaderCandidates=[directory.Primitives[0].Mesh]})};
        Require(Aggregate(catalog,dir with {Directory=altered}).Inventory.Any(x=>x.Row.Type==29&&x.State==NativeMaterialInventoryState.Malformed),
            "Wrong native typed candidate accepted.");
        Require(Aggregate(catalog,dir with {Directory=directory with {PrimitiveSlots=directory.PrimitiveSlots.RemoveAt(0)}}).
            Inventory.Any(x=>x.Row.Type==29&&x.State==NativeMaterialInventoryState.Malformed),"Omitted primitive-slot evidence accepted.");
        var duplicateReference=Aggregate(Catalog(snapshot,(2229,123),(2229,123),(29,456)),dir);
        Require(!duplicateReference.SuppliedStoredCoverageComplete && duplicateReference.PayloadUses.Count(x=>x.Kind==NativeMaterialPayloadUseKind.CatalogReference)==2 &&
            duplicateReference.PayloadUses.Where(x=>x.Kind!=NativeMaterialPayloadUseKind.CatalogReference).All(x=>!x.Unique),
            "Duplicate references were deduplicated or reported exclusive.");
        var typedRows=rows.ToArray(); typedRows[0]=typedRows[0] with {Type=2230,Id=123};
        typedRows[1]=typedRows[1] with {Type=2229,Id=123};
        var typedSnapshot=snapshot with {Records=typedRows};
        var ambiguous=NativeMaterialArchiveCensusReader.Aggregate(typedSnapshot,[Catalog(typedSnapshot,(2229,123),(29,456)),dir]);
        Require(!ambiguous.SuppliedStoredCoverageComplete && ambiguous.PayloadUses.All(x=>x.Payload.Ordinal is 1 or 33 && !x.Unique) &&
            ambiguous.PayloadUses.Any(x=>x.Payload.Ordinal==1),"Typed ambiguity or cross-type isolation lost.");
        var invalidRows=rows.ToArray(); invalidRows[33]=invalidRows[33] with {Validity=ResourceValidity.MissingVolume};
        var invalidSnapshot=snapshot with {Records=invalidRows};
        Require(!NativeMaterialArchiveCensusReader.Aggregate(invalidSnapshot,[catalog,dir]).SuppliedStoredCoverageComplete,"Invalid payload accepted.");
        invalidRows[31]=invalidRows[31] with {Validity=ResourceValidity.InvalidRange};
        Require(NativeMaterialArchiveCensusReader.Aggregate(invalidSnapshot,[catalog,dir]).Inventory.Any(x=>x.State==NativeMaterialInventoryState.InvalidSource),"Invalid expected directory omitted.");
        Require(!NativeMaterialArchiveCensusReader.Aggregate(snapshot with {DeclaredCount=35},[catalog,dir]).SuppliedStoredCoverageComplete,"Malformed snapshot complete.");
        foreach (var malformed in new[] { snapshot with { Version = IndexLayout.SupportedVersion + 1 },
            snapshot with { IndexContentId = "not-a-hash" }, snapshot with { PhysicalSourceStamp = "" } })
        {
            var rejected = NativeMaterialArchiveCensusReader.Aggregate(malformed,[catalog,dir]);
            Require(!rejected.SuppliedStoredCoverageComplete && rejected.Inventory.IsEmpty && rejected.PayloadUses.IsEmpty &&
                rejected.Gaps.Single().Code == (malformed.Version != IndexLayout.SupportedVersion ?
                    "SnapshotVersionUnsupported" : "SnapshotRevisionMalformed"),
                "Unsupported version or malformed index/source identity supplied false coverage.");
        }
        var limited=NativeMaterialArchiveCensusReader.Aggregate(snapshot,[catalog,dir],new(MaximumEvidenceUnits:1));
        Require(limited.LimitReached && !limited.SuppliedStoredCoverageComplete && limited.Inventory.Length==2 &&
            limited.Inventory.Any(x=>x.State==NativeMaterialInventoryState.Limit),"Evidence limit silently truncated inventory.");
        using var cancel=new CancellationTokenSource(); cancel.Cancel();
        try { NativeMaterialArchiveCensusReader.Aggregate(snapshot,[catalog,dir],token:cancel.Token); throw new InvalidOperationException("Cancellation ignored."); }
        catch(OperationCanceledException) {}
        Console.WriteLine("PASS native archive material census: complete exact type3/29 ledger, independent raw COM_CONT table/typed resolution, 11 use observations, unknown consumer scope, missing/duplicate/stale/malformed/invalid/cap/cancel.");
    }
    private static void Word(byte[] bytes,int offset,uint word)=>BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset,4),word);
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Require(bool value,string message){if(!value)throw new InvalidOperationException(message);}
}
