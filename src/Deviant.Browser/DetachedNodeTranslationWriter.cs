using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Containers;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

public sealed record DetachedNodeTranslationCandidate(ResourceIdentity SelectedNode,SourceRevision Revision,
    string SourceSha256,string OriginalNodeSha256,Vector3 LocalDelta,ReadOnlyMemory<byte> StoredBytes,
    string StoredSha256,int AlternativeSize,SceneHierarchy OriginalHierarchy,SceneHierarchy RebuiltHierarchy)
{
    public string NativeWrite=>"Unsupported";
    public string NativeCompatibility=>"Unverified";
    public string StoredWorldPolicy=>"PreservedUnqualifiedCache";
}

/// <summary>Re-encodes exactly three NODE v5 serialized local translation components in
/// a detached type-29 container. The separately stored world matrix is retained unchanged:
/// actual scene assets may store identity there even for nonidentity composed world poses.
/// This proves the local format and hierarchy, not native runtime cache invalidation.</summary>
public static class DetachedNodeTranslationWriter
{
    private const int MaximumBytes=1<<20;
    public static DetachedNodeTranslationCandidate Translate(ReadOnlySpan<byte> stored,ResourceIdentity owner,
        SourceRevision revision,SourceExtent source,uint alternativeSize,ResourceIdentity selectedNode,
        string expectedNodeSha,Vector3 localDelta,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(owner.MemberPath!=null||owner.IndexContentId!=revision.IndexContentId||
            selectedNode.IndexContentId!=owner.IndexContentId||selectedNode.Ordinal!=owner.Ordinal||selectedNode.MemberPath==null||
            stored.Length is <32 or >MaximumBytes||source.Length!=stored.Length||source.PayloadSha256!=Hash(stored)||
            !Finite(localDelta)||localDelta==Vector3.Zero||Vector3.Abs(localDelta).X>10000||
            Vector3.Abs(localDelta).Y>10000||Vector3.Abs(localDelta).Z>10000)
            throw Bad("Unqualified detached translation source or delta.");
        var reader=new SegsContainerReader();var limits=new SegsDecodeLimits(MaximumBytes,MaximumBytes,16);
        var parsed=reader.Parse(stored,owner,revision,source,alternativeSize,limits,token).Value??throw Bad("Invalid original SEGS.");
        if(parsed.AlternativeSizeMatchesRawSuffix!=true||parsed.Gaps.Any(g=>g.Bytes.Any(b=>b!=0))||
            parsed.Chunks.Any(c=>(c.EncodedOffsetTag&1)==0))
            throw Bad("Unsupported detached SEGS layout.");
        int cursor=0;
        foreach(var c in parsed.Chunks)
        {
            if(c.RelativeOffset!=Align(cursor))throw Bad("Unqualified original chunk alignment.");
            cursor=checked(c.RelativeOffset+c.CompressedLength);
        }
        var before=ReadDirectory(parsed,source);
        var hierarchy=Hierarchy(before,source);
        var frame=before.Objects.SingleOrDefault(x=>x.Identity==selectedNode&&x.NativeType==NodeRecordReader.NativeType)
            ??throw Bad("Selected NODE not available.");
        var selected=hierarchy.Nodes.Single(x=>x.Identity==selectedNode);
        if(Hash(frame.RawPayload.Span)!=expectedNodeSha)throw Bad("Selected NODE source changed.");
        // Native NODE loading reads flags, pivot, raw local and world matrices.
        // Bit 0 applies a basis/pivot-only correction during world recomputation;
        // raw local xyz is the serialized field, not the corrected position.
        if(selected.Record.Flags is not (8 or 9 or 268435464 or 268435465)||
            !Finite(selected.Record.Pivot)||
            selected.Record.ParentAttachmentIndex!=-1||
            selected.LocalTransform is not {} localSource||!SceneTransformMath.TryRead(localSource,out var local)||!Affine(local)||
            !SceneTransformMath.TryRead(selected.Record.StoredLocalTransform,out var raw)||!Affine(raw))
            throw Bad("Selected NODE local transform profile is not qualified.");
        var oldPosition=raw.Translation;
        var desired=oldPosition+localDelta;
        if(!Finite(desired)||desired==oldPosition||Vector3.Abs(desired).X>10000||
            Vector3.Abs(desired).Y>10000||Vector3.Abs(desired).Z>10000)
            throw Bad("Detached translation is outside the qualified range or has no representable change.");
        raw.Translation=desired;
        var updatedRecord=selected.Record with{StoredLocalTransform=SceneTransformMath.ToSource(raw)};
        if(!SceneTransformMath.TryGetLocal(updatedRecord,out var expectedLocal)||!Affine(expectedLocal)||
            (expectedLocal.Translation-local.Translation-(desired-oldPosition)).Length()>0.001f||
            expectedLocal.Translation==local.Translation)
            throw Bad("Detached pivot-corrected translation is not representable.");
        var extent=selected.Record.FieldExtents["StoredLocalTransform"];
        if(extent.Container!=owner||extent.Length!=64||extent.Offset!=frame.PayloadExtent.Offset+32||
            extent.Offset<0||extent.Offset>parsed.DecodedPrefix.Length-64)
            throw Bad("NODE translation extent is not qualified.");
        int positionOffset=checked((int)extent.Offset+4); // reversed matrix words: M43, M42, M41
        byte[] prefix=parsed.DecodedPrefix.ToArray();
        BinaryPrimitives.WriteSingleLittleEndian(prefix.AsSpan(positionOffset),desired.Z);
        BinaryPrimitives.WriteSingleLittleEndian(prefix.AsSpan(positionOffset+4),desired.Y);
        BinaryPrimitives.WriteSingleLittleEndian(prefix.AsSpan(positionOffset+8),desired.X);

        // Use exactly the original table/profile, copying unrelated compressed chunks.
        byte[] output;
        using(var compressed=new MemoryStream())
        {
            var header=stored[..parsed.DataStartOffset].ToArray();
            foreach(var chunk in parsed.Chunks)
            {
                token.ThrowIfCancellationRequested();
                var desiredChunk=prefix.AsSpan(checked((int)chunk.DecodedExtent.Offset),chunk.DecodedLength);
                byte[] bytes;
                if(desiredChunk.SequenceEqual(chunk.DecodedBytes))
                    bytes=stored.Slice(parsed.DataStartOffset+chunk.RelativeOffset,chunk.CompressedLength).ToArray();
                else
                {
                    using var stream=new MemoryStream();
                    using(var zlib=new ZLibStream(stream,CompressionLevel.Optimal,true))zlib.Write(desiredChunk);
                    bytes=stream.ToArray();
                }
                if(bytes.Length is <1 or >ushort.MaxValue)throw Bad("Detached compressed chunk exceeds qualified extent.");
                int aligned=Align(checked((int)compressed.Length));
                while(compressed.Length<aligned)compressed.WriteByte(0);
                int table=16+chunk.Ordinal*8;
                BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(table),(ushort)bytes.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(table+4),(uint)aligned|1u);
                compressed.Write(bytes);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12),(uint)compressed.Length);
            output=new byte[checked(header.Length+(int)compressed.Length+parsed.RawSuffix.Length)];
            header.CopyTo(output,0);compressed.ToArray().CopyTo(output,header.Length);
            parsed.RawSuffix.CopyTo(output,header.Length+(int)compressed.Length);
        }
        string digest=Hash(output);
        var candidateSource=source with{Length=output.Length,PayloadSha256=digest};
        var candidate=reader.Parse(output,owner,revision,candidateSource,alternativeSize,limits,token).Value
            ??throw Bad("Detached translation SEGS did not reopen.");
        if(!candidate.DecodedPrefix.AsSpan().SequenceEqual(prefix)||!candidate.RawSuffix.AsSpan().SequenceEqual(parsed.RawSuffix))
            throw Bad("Detached translation changed an unrelated byte.");
        var reread=ReadDirectory(candidate,candidateSource);
        if(reread.Objects.Count!=before.Objects.Count||!reread.RawDirectory.AsSpan().SequenceEqual(before.RawDirectory))
            throw Bad("Detached translation changed native identities.");
        for(int i=0;i<before.Objects.Count;i++)
        {
            var a=before.Objects[i];var b=reread.Objects[i];
            if(a.Identity!=b.Identity||!a.RawHeader.AsSpan().SequenceEqual(b.RawHeader)||a.PayloadExtent!=b.PayloadExtent)
                throw Bad("Detached translation changed object layout.");
            if(a.Identity!=selectedNode)
            {
                if(!a.RawPayload.Span.SequenceEqual(b.RawPayload.Span))throw Bad("Unrelated native payload changed.");
            }
            else
            {
                int relative=checked(positionOffset-(int)a.PayloadExtent.Offset);
                for(int at=0;at<a.RawPayload.Length;at++)
                    if((at<relative||at>=relative+12)&&a.RawPayload.Span[at]!=b.RawPayload.Span[at])
                        throw Bad("Unqualified NODE bytes changed.");
            }
        }
        var after=Hierarchy(reread,candidateSource);
        var afterSelected=after.Nodes.Single(x=>x.Identity==selectedNode);
        if(!SceneTransformMath.TryRead(afterSelected.LocalTransform!,out var afterLocal)||afterLocal!=expectedLocal||
            !afterSelected.Record.StoredWorldTransform.Elements.SequenceEqual(selected.Record.StoredWorldTransform.Elements))
            throw Bad("Independently decoded NODE transform differs.");
        // All affected descendants inherit the same world-space delta through parent basis.
        var descendants=new HashSet<ResourceIdentity>{selectedNode};
        var pending=new Queue<ResourceIdentity>();pending.Enqueue(selectedNode);
        var byId=hierarchy.Nodes.ToDictionary(x=>x.Identity);
        while(pending.TryDequeue(out var child))
            foreach(var descendant in byId[child].Children)
            {if(!descendants.Add(descendant))throw Bad("Duplicate translated descendant.");pending.Enqueue(descendant);}
        Vector3 worldDelta=desired-oldPosition;
        if(selected.ParentIdentity is {} parent)
        {
            if(!SceneTransformMath.TryRead(byId[parent].WorldTransform!,out var parentWorld)||!Affine(parentWorld))
                throw Bad("Unqualified parent world basis.");
            worldDelta=Vector3.TransformNormal(worldDelta,parentWorld);
        }
        foreach(var node in after.Nodes)
        {
            token.ThrowIfCancellationRequested();
            var original=byId[node.Identity];
            if(!SceneTransformMath.TryRead(original.WorldTransform!,out var oldWorld)||
                !SceneTransformMath.TryRead(node.WorldTransform!,out var actualWorld)||
                !original.Record.StoredWorldTransform.Elements.SequenceEqual(node.Record.StoredWorldTransform.Elements)||
                original.ParentIdentity!=node.ParentIdentity||!original.Children.SequenceEqual(node.Children))
                throw Bad("Detached hierarchy or stored world matrix changed.");
            var expected=oldWorld;
            if(descendants.Contains(node.Identity))expected.Translation+=worldDelta;
            var difference=actualWorld.Translation-expected.Translation;
            actualWorld.Translation=expected.Translation;
            if(actualWorld!=expected||!Finite(difference)||difference.Length()>0.001f)
                throw Bad("Detached composed world transform differs.");
        }
        if(Hash(stored)!=source.PayloadSha256)throw Bad("Original container changed.");
        token.ThrowIfCancellationRequested();
        return new(selectedNode,revision,source.PayloadSha256!,expectedNodeSha,localDelta,output,digest,
            checked((int)alternativeSize),hierarchy,after);

        NativeObjectDirectoryDocument ReadDirectory(SegsDocument seg,SourceExtent physical)
        {
            int bodyStart=checked(32+(int)BinaryPrimitives.ReadUInt32LittleEndian(seg.DecodedPrefix.AsSpan(12)));
            if(bodyStart<32||bodyStart>seg.DecodedPrefix.Length||seg.DecodedPrefix.Length+seg.RawSuffix.Length>MaximumBytes)
                throw Bad("Native directory extent exceeds cap.");
            var body=new byte[seg.DecodedPrefix.Length-bodyStart+seg.RawSuffix.Length];
            seg.DecodedPrefix.AsSpan(bodyStart).CopyTo(body);seg.RawSuffix.CopyTo(body,seg.DecodedPrefix.Length-bodyStart);
            var doc=new NativeObjectDirectoryReader().Parse(seg.DecodedPrefix,body,owner,revision,
                new(owner,bodyStart,body.Length),[physical],token).Value??throw Bad("Invalid native directory.");
            if(doc.Objects.Count is <1 or >256||(seg.RawSuffix.Length==0?doc.RemainderExtent!=null:
                doc.RemainderExtent?.Offset!=seg.DecodedPrefix.Length)||!doc.RemainderBytes.Span.SequenceEqual(seg.RawSuffix))throw Bad("Unsupported native directory shape.");
            return doc;
        }
        SceneHierarchy Hierarchy(NativeObjectDirectoryDocument directory,SourceExtent physical)
        {
            var nodes=new List<SceneNodeRecord>();
            foreach(var item in directory.Objects.Where(x=>x.NativeType==NodeRecordReader.NativeType))
            {
                token.ThrowIfCancellationRequested();
                var record=new NodeRecordReader().Read(item,revision,[physical],token:token).Value??throw Bad("Unsupported native NODE in hierarchy.");
                nodes.Add(record);
            }
            var result=new SceneHierarchyBuilder().Build(directory,nodes,token:token);
            if(result.Nodes.Count==0||result.Diagnostics.Count!=0||result.Nodes.Any(x=>x.TransformStatus!=SceneTransformStatus.Available||
                x.WorldTransform==null||!SceneTransformMath.TryRead(x.WorldTransform,out var world)||!Affine(world)))
                throw Bad("Incomplete or nonaffine node hierarchy.");
            return result;
        }
    }
    private static bool Finite(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);
    private static bool Affine(Matrix4x4 m)=>m.M14==0&&m.M24==0&&m.M34==0&&m.M44==1&&
        float.IsFinite(m.GetDeterminant())&&Math.Abs(m.GetDeterminant())>1e-12f;
    private static int Align(int n)=>checked((n+15)&~15);
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    private static InvalidDataException Bad(string text)=>new(text);
}
