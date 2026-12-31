using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Containers;

namespace Deviant.Formats.Scenes;

// Immutable proof data. The DEP candidate relation is not a live instance binding.
public sealed record SceneDependencyExactOwner(uint Type, uint Id, int Count, long? SingleOwnerOrdinal);
public sealed record SceneDependencyExactOwnerEvidence(string Sha256, int Bytes, ImmutableArray<SceneDependencyExactOwner> Matches);
public enum NodeTranslationScope { SourceNodeAllUses }
public readonly record struct NodeTranslationWords(uint X, uint Y, uint Z);
public sealed record NodeTranslationAncestorPin(ResourceIdentity Identity, uint NativeId, string PayloadSha256);
public sealed record NodeTranslationChunkPin(int DataStart, int OriginalCompressedBytes, int AllocatedBytes,
    uint DecodedBytes, uint CompressedSpan, int SegmentCount, string ChunkSha256, string DecodedChunkSha256, string SuffixSha256);
/// <summary>A source-local translation recipe, not an executable patch or saved scene.</summary>
public sealed record NodeTranslationRecipe(string Schema, NodeTranslationScope Scope, SourceRevision Revision,
    ResourceRecord SourceRow, ResourceRecord OwnerRow, ResourceIdentity Node, uint NativeId,
    SourceExtent ResourceExtent, SourceExtent OwnerTableExtent, string DependencySha256, int DependencyBytes,
    DecodedExtent NodeExtent, DecodedExtent LocalMatrixExtent, string NodeSha256, string StoredWorldSha256,
    ImmutableArray<NodeTranslationAncestorPin> ParentChain, Vector3 LocalDelta, NodeTranslationWords Before,
    NodeTranslationWords After, string ChangedNodeSha256, NodeTranslationChunkPin Chunk);
public sealed record NodeTranslationValidationReceipt(string RecipeSchema, string OriginalResourceSha256,
    string DetachedResourceSha256, string ChangedNodeSha256, int ResourceBytes, int OriginalCompressedBytes,
    int DetachedCompressedBytes, int AllocatedChunkBytes, string CompressionMode);
public sealed record NodeTranslationValidationResult(NodeTranslationRecipe? Recipe, NodeTranslationValidationReceipt? Receipt, string? Diagnostic)
{
    public bool IsValid => Recipe is not null && Receipt is not null && Diagnostic is null;
}

/// <summary>
/// Bounded parser-only recipe validation for the first proven simple, root-catalog
/// NODE v5 profile. Supplied memory must originate from a trusted, pinned archive
/// read. No path, file write, output bytes, game save/load or live ownership claim.
/// </summary>
public sealed partial class NodeTranslationRecipeValidator
{
    public const string Schema = "deviant.node-local-translation.v1";
    public const int MaximumStoredBytes = 2 * 1024 * 1024;
    private static readonly SegsDecodeLimits Limits = new(MaximumStoredBytes, 16 * 1024 * 1024, 256);
    private const int PayloadBytes = 196, LocalMatrixOffset = 32, StoredWorldOffset = 96;
    private static readonly int[] Words = [44,40,36];

    public NodeTranslationValidationResult Create(ArchiveSnapshot archive, ResourceIdentity node, long ownerOrdinal,
        ReadOnlyMemory<byte> resource, SourceExtent resourceExtent, ReadOnlyMemory<byte> ownerTable, SourceExtent ownerExtent,
        ReadOnlyMemory<byte> dependencies, Vector3 localDelta, CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if(archive is null||archive.Records is null||node is null||resourceExtent is null||ownerExtent is null)return Refuse("Missing source or exact member evidence.");
            var revision = new SourceRevision(archive.IndexContentId, archive.PhysicalSourceStamp);
            if (archive.Version != 18 || archive.DeclaredCount != archive.Records.Count || !IsSha(revision.IndexContentId) || !IsSha(revision.PhysicalSourceStamp) ||
                node.IndexContentId != revision.IndexContentId || node.MemberPath is not { Length: > 0 and <= 4096 } ||
                node.Ordinal < 0 || node.Ordinal >= archive.Records.Count || ownerOrdinal < 0 || ownerOrdinal >= archive.Records.Count)
                return Refuse("Source revision or exact member identity is unsupported.");
            if (!Finite(localDelta) || MathF.Abs(localDelta.X)>10000 || MathF.Abs(localDelta.Y)>10000 || MathF.Abs(localDelta.Z)>10000)
                return Refuse("Local translation must be finite and within +/-10000 source units.");
            var row=archive.Records[checked((int)node.Ordinal)];var owner=archive.Records[checked((int)ownerOrdinal)];
            if (row.Ordinal!=node.Ordinal || row.Type!=29 || row.Flags!=1 || row.Validity!=ResourceValidity.Valid || row.StoredSize is <16 or >MaximumStoredBytes ||
                owner.Ordinal!=ownerOrdinal || owner.Type!=3 || owner.Validity!=ResourceValidity.Valid || ownerTable.Length is <20 or >20+4096*9 ||
                resource.Length!=row.StoredSize || !ExtentMatches(resourceExtent,row,resource.Span) || !ExtentMatches(ownerExtent,owner,ownerTable.Span,false))
                return Refuse("Indexed source or owner-table extent/preimage mismatch.");
            // Full table membership is checked without allocating a second archive table.
            int resourceMatches=0,ownerMatches=0;bool overlaps=false;
            foreach(var candidate in archive.Records)
            {
                if((candidate.Ordinal&1023)==0)token.ThrowIfCancellationRequested();
                if(candidate.Type==row.Type&&candidate.Id==row.Id)resourceMatches++;
                if(candidate.Type==owner.Type&&candidate.Id==owner.Id)ownerMatches++;
                if(candidate.Ordinal!=row.Ordinal&&candidate.Package==row.Package)
                {
                    if(candidate.Offset<0||candidate.StoredSize<0||candidate.Offset>long.MaxValue-candidate.StoredSize)return Refuse("Malformed indexed range in the source package.");
                    if(candidate.StoredSize>0&&candidate.Offset<row.Offset+row.StoredSize&&row.Offset<candidate.Offset+candidate.StoredSize)overlaps=true;
                }
            }
            if(resourceMatches!=1||ownerMatches!=1||overlaps||!ExactOwnerTable(row,owner,ownerTable.Span))
                return Refuse("Ambiguous indexed resource, overlapping extent or unsupported exact catalog owner.");
            var identity=new ResourceIdentity(revision.IndexContentId,row.Ordinal);
            var parsed=new SegsContainerReader().Parse(resource.Span,identity,revision,resourceExtent,row.AlternativeSize,Limits,token);
            if(parsed.Value is not { } document||parsed.Diagnostics.Count!=0||!TryReadChunkPin(document,resource.Span,out var chunk))
                return Refuse("Unsupported SEGS v1 first-chunk allocation or nonzero/unknown slack.");
            // Check the fixed DC_INFO v3 count before the generic directory loader
            // allocates its much larger, independently supported object table.
            var decodedHeader=document.DecodedPrefix.AsSpan();
            if(decodedHeader.Length<24||!decodedHeader[..8].SequenceEqual("DC_INFO "u8)||Word(decodedHeader,8)!=3)
                return Refuse("Complete native directory header unavailable.");
            if(Word(decodedHeader,20)>4096)return Refuse("Native directory object count exceeds 4096 before allocation.");
            // Build from the actual detached source, not a caller-supplied graph.
            var directory=new NativeObjectDirectoryLoader().Read(parsed,token).Value;
            if(directory is null||directory.Revision!=revision||directory.IsMetadataOnly||directory.Objects.Count>4096)return Refuse("Complete native directory unavailable.");
            var frames=directory.Objects.Where(f=>f.Identity==node).Take(2).ToArray();
            if(frames is not [var frame]||frame.NativeType!=NodeRecordReader.NativeType||frame.RawPayload.Length!=PayloadBytes||
                frame.PayloadExtent.Length!=PayloadBytes||frame.PayloadExtent.Offset<0||frame.PayloadExtent.Offset>65536-PayloadBytes||
                directory.FindNative(frame.NativeType,frame.NativeId) is not [var same]||same.Identity!=node||
                !document.DecodedPrefix.AsSpan(checked((int)frame.PayloadExtent.Offset),PayloadBytes).SequenceEqual(frame.RawPayload.Span))
                return Refuse("Selected member is not one exact complete NODE v5 in the first decoded chunk.");
            if(!ExactMember(frame)||directory.Objects.Any(f=>f.NativeType!=NodeRecordReader.NativeType&&f.RawPayload.Length>=16&&f.RawPayload.Span.Slice(4,8).SequenceEqual("NODE    "u8)))
                return Refuse("Unsupported derived NODE class or inconsistent member identity.");
            var graph=ReadGraph(directory,parsed.Extents,token);
            if(!TryLeaf(directory,graph,node,out var leaf,out var parentChain,token))return Refuse("Only an unambiguous simple leaf and exact parent chain are supported.");
            var record=leaf!.Record;
            if(record.FieldExtents["StoredLocalTransform"]!=new DecodedExtent(frame.PayloadExtent.Container,frame.PayloadExtent.Offset+LocalMatrixOffset,64)||
                record.FieldExtents["StoredWorldTransform"]!=new DecodedExtent(frame.PayloadExtent.Container,frame.PayloadExtent.Offset+StoredWorldOffset,64)||
                !Encode(record.StoredLocalTransform).AsSpan().SequenceEqual(frame.RawPayload.Span.Slice(LocalMatrixOffset,64))||
                !Encode(record.StoredWorldTransform).AsSpan().SequenceEqual(frame.RawPayload.Span.Slice(StoredWorldOffset,64)))
                return Refuse("Original native matrix words do not reproduce their exact preimage.");
            var deps=new SceneDependencyReader().FindExactOwners(dependencies.Span,archive,[(29u,row.Id),(2002u,frame.NativeId),(3u,owner.Id)],token);
            if(deps.Matches is not [var ownerRef,var localRef,var rootRef]||ownerRef.Count!=1||ownerRef.SingleOwnerOrdinal!=owner.Ordinal||
                localRef.Count!=1||localRef.SingleOwnerOrdinal!=row.Ordinal||rootRef.Count!=0)
                return Refuse("Missing, ambiguous or non-root stored dependency owner evidence.");
            var raw=frame.RawPayload.Span;
            var before=new NodeTranslationWords(Word(raw,Words[0]),Word(raw,Words[1]),Word(raw,Words[2]));
            if(!TryTranslate(before.X,localDelta.X,out uint x)||!TryTranslate(before.Y,localDelta.Y,out uint y)||!TryTranslate(before.Z,localDelta.Z,out uint z))
                return Refuse("Nonfinite translated local matrix.");
            var after=new NodeTranslationWords(x,y,z);
            if(before==after)return Refuse("No exact local translation word would change.");
            var edited=frame.RawPayload.ToArray();Write(edited,Words[0],x);Write(edited,Words[1],y);Write(edited,Words[2],z);
            var recipe=new NodeTranslationRecipe(Schema,NodeTranslationScope.SourceNodeAllUses,revision,row,owner,node,record.NativeId,
                resourceExtent,ownerExtent,deps.Sha256,deps.Bytes,frame.PayloadExtent,record.FieldExtents["StoredLocalTransform"],
                Hash(raw),Hash(raw.Slice(StoredWorldOffset,64)),parentChain,localDelta,before,after,Hash(edited),chunk!);
            var receipt=FitAndVerify(recipe,resource,document,directory,graph,frame,edited,token);
            if(!ExtentMatches(ownerExtent,owner,ownerTable.Span,false)||Hash(dependencies.Span)!=deps.Sha256)return Refuse("Source owner or dependency bytes changed during validation.");
            return receipt is null?Refuse("Compressed translation cannot be verified within its original allocation."):new(recipe,receipt,null);
        }
        catch(OperationCanceledException){throw;}
        catch(Exception error) when(error is ArgumentException or InvalidDataException or IOException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {return Refuse(error.Message);}
    }

    public NodeTranslationValidationResult Validate(NodeTranslationRecipe recipe, ArchiveSnapshot archive, ReadOnlyMemory<byte> resource,
        SourceExtent resourceExtent, ReadOnlyMemory<byte> ownerTable, SourceExtent ownerExtent,ReadOnlyMemory<byte> dependencies,
        CancellationToken token=default)
    {
        if(recipe is null||archive is null||recipe.Node is null||recipe.OwnerRow is null||recipe.SourceRow is null||resourceExtent is null||ownerExtent is null)return Refuse("Missing recipe or exact source evidence.");
        if(recipe.Schema!=Schema||recipe.Scope!=NodeTranslationScope.SourceNodeAllUses||recipe.Revision!=new SourceRevision(archive.IndexContentId,archive.PhysicalSourceStamp)||
            recipe.ResourceExtent!=resourceExtent||recipe.OwnerTableExtent!=ownerExtent||recipe.ParentChain.IsDefault||recipe.ParentChain.Length>4096)
            return Refuse("Recipe revision, schema, scope or source preimage is stale.");
        var verified=Create(archive,recipe.Node,recipe.OwnerRow.Ordinal,resource,resourceExtent,ownerTable,ownerExtent,dependencies,recipe.LocalDelta,token);
        if(!verified.IsValid||verified.Recipe is not { } actual)return verified;
        return actual.ParentChain.SequenceEqual(recipe.ParentChain)&&(actual with {ParentChain=recipe.ParentChain})==recipe?verified:
            Refuse("Recipe identity, preimage, parent chain or replacement words do not match the independently revalidated source.");
    }

    private static SceneHierarchy ReadGraph(NativeObjectDirectoryDocument directory,IReadOnlyList<SourceExtent> extents,CancellationToken token)
    {
        var reader=new NodeRecordReader();
        var records=directory.Objects.Where(f=>f.NativeType==NodeRecordReader.NativeType).Select(f=>reader.Read(f,directory.Revision,extents,token:token).Value??
            throw new InvalidDataException("Unsupported NODE record in source directory.")).ToArray();
        return new SceneHierarchyBuilder().Build(directory,records,token:token);
    }
    private static bool TryLeaf(NativeObjectDirectoryDocument directory,SceneHierarchy graph,ResourceIdentity identity,
        out SceneHierarchyNode? leaf,out ImmutableArray<NodeTranslationAncestorPin> parentChain,CancellationToken token)
    {
        leaf=null;parentChain=default;
        if(graph.Revision!=directory.Revision||graph.Container!=directory.Identity||graph.Diagnostics.Count!=0||identity.Ordinal!=directory.Identity.Ordinal||identity.IndexContentId!=directory.Identity.IndexContentId)return false;
        var lookup=graph.Nodes.ToDictionary(n=>n.Identity);
        if(!lookup.TryGetValue(identity,out var first)||first.Children.Count!=0||first.Record.FirstChild is not null)return false;
        var seen=new HashSet<ResourceIdentity>();var current=first;var pins=ImmutableArray.CreateBuilder<NodeTranslationAncestorPin>();
        while(true)
        {
            token.ThrowIfCancellationRequested();
            var node=current.Record;
            if(seen.Count>=4096||!seen.Add(node.Identity)||node.Revision!=directory.Revision||node.Flags!=8||node.Pivot!=Vector3.Zero||node.ParentAttachmentIndex!=-1||
                directory.FindNative(NodeRecordReader.NativeType,node.NativeId) is not [var frame]||frame.Identity!=node.Identity||!ExactMember(frame)||
                current.TransformStatus!=SceneTransformStatus.Available||!Affine(current.LocalTransform)||!Affine(current.WorldTransform))return false;
            if(current!=first)pins.Add(new(node.Identity,node.NativeId,Hash(node.RawPayload.Span)));
            if(node.Parent is null)
            {
                if(current.ParentIdentity is not null)return false;
                leaf=first;parentChain=pins.ToImmutable();return true;
            }
            if(node.Parent.Namespace!=IdentifierNamespace.Native||node.Parent.ResourceType!=NodeRecordReader.NativeType||node.Parent.Owner!=node.Identity||
                current.ParentResolution is not {Status:ReferenceStatus.Unique,Candidates:[var parent]}||parent!=current.ParentIdentity||!lookup.TryGetValue(parent,out current!))return false;
        }
    }
    private static bool ExactMember(NativeObjectFrame frame)=>frame.DirectoryIndex>=0&&frame.Identity.MemberPath==
        $"dc-object/{frame.DirectoryIndex.ToString(CultureInfo.InvariantCulture)}/{frame.NativeType.ToString(CultureInfo.InvariantCulture)}/{frame.NativeId.ToString(CultureInfo.InvariantCulture)}";
    private static bool ExactOwnerTable(ResourceRecord row,ResourceRecord owner,ReadOnlySpan<byte> bytes)
    {
        if(!bytes[..8].SequenceEqual("COM_CONT"u8)||Word(bytes,8)!=6)return false;
        uint body=Word(bytes,12),count=Word(bytes,16);
        if(count>4096||20+9L*count!=bytes.Length||body<4+9L*count||body>owner.StoredSize-16)return false;
        int companions=0;
        for(int i=0;i<count;i++)if(Word(bytes,20+9*i)==29)
        {if(Word(bytes,24+9*i)!=row.Id||bytes[28+9*i]!=1)return false;companions++;}
        return companions==1;
    }
    private static bool ExtentMatches(SourceExtent extent,ResourceRecord row,ReadOnlySpan<byte> bytes,bool complete=true)=>
        row.Offset>=0&&row.StoredSize>=bytes.Length&&row.Offset<=long.MaxValue-row.StoredSize&&(!complete||bytes.Length==row.StoredSize)&&
        extent.RelativeSource==row.VolumeName&&extent.Offset==row.Offset&&extent.Length==bytes.Length&&IsSha(extent.PayloadSha256)&&Hash(bytes)==extent.PayloadSha256!.ToLowerInvariant();
    private static bool TryTranslate(uint original,float delta,out uint result)
    {
        var value=BitConverter.UInt32BitsToSingle(original);result=original;
        if(!float.IsFinite(value))return false;if(delta==0)return true;
        var changed=value+delta;if(!float.IsFinite(changed))return false;
        result=BitConverter.SingleToUInt32Bits(changed);return true;
    }
    private static bool Affine(SourceTransform? source)=>source is not null&&SceneTransformMath.TryRead(source,out var m)&&m.M14==0&&m.M24==0&&m.M34==0&&m.M44==1&&float.IsFinite(m.GetDeterminant())&&m.GetDeterminant()!=0;
    private static bool Finite(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);
    private static byte[] Encode(SourceTransform source)
    {
        if(source.Elements.Count!=16||source.Layout!=MatrixLayout.RowMajor||source.VectorSide!=VectorMultiplicationSide.Row)throw new InvalidDataException("Unexpected matrix profile.");
        var bytes=new byte[64];for(int i=0;i<16;i++)Write(bytes,4*i,BitConverter.SingleToUInt32Bits(source.Elements[15-i]));return bytes;
    }
    private static bool IsSha(string? value)=>value is {Length:64}&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');
    private static uint Word(ReadOnlySpan<byte> bytes,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static void Write(Span<byte> bytes,int offset,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(bytes[offset..],value);
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static NodeTranslationValidationResult Refuse(string diagnostic)=>new(null,null,diagnostic);
}
