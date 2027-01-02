using System.Globalization;
using System.Numerics;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Models;

internal static class NativeMeshLayoutEvidenceChecks
{
    internal static async Task RunAsync(string indexPath)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        if(snapshot.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||
            !snapshot.IndexStamp.Reliable||!snapshot.ReliableVolumeStamps)throw new InvalidDataException("Unexpected native layout archive.");
        var budget=new AssetMemoryBudget(256L<<20);
        int documents=0,groups=0,parts=0;
        foreach(long ordinal in new long[]{33237,129545})
        {
            using var lease=await NativeContainerLease.OpenMetadataAsync(snapshot,new(snapshot.IndexContentId,ordinal),budget,token);
            foreach(var frame in lease.Directory.Objects.Where(f=>f.NativeType==2130))
            {
                token.ThrowIfCancellationRequested();
                if(!new NativeMeshDataReader().TryRead(frame,out var meta,out var error,token)||meta==null)
                    throw new InvalidDataException(error);
                using var gpu=await NativeGpuReader.ReadAsync(lease,frame.Identity,token);
                var raw=gpu.Decoded.Value??throw new InvalidDataException("Missing native GPU stream.");
                if(raw.ActualDecodedLength>8<<20||meta.Groups.Count>16)
                    throw new InvalidDataException("Pinned native layout cap exceeded.");
                using var scratch=budget.Reserve(checked(8L*raw.ActualDecodedLength+(1L<<20)),"stock mesh layout evidence");
                Console.WriteLine($"MESH {ordinal}/{frame.Identity.MemberPath} bytes={frame.RawPayload.Length} GPU={raw.ActualDecodedLength} groupCount={meta.Groups.Count} clusterFlag={meta.ClusterFlag} clusterCount={meta.ClusterMetadata?.EntryCount} blend={string.Join(',',meta.BlendShapeMetadata!.Groups.Select(x=>x.EntryCount))} header={meta.ReferenceControl}/{meta.StoredWord} tail={meta.TailWord}/{meta.TailFlag1}/{meta.TailFlag2}/{meta.TailWord2}");
                foreach(var buffer in meta.VertexBuffers)
                    Console.WriteLine($" VB {buffer.ElementCount} streams={string.Join(',',buffer.Streams.Select(s=>s.Stride))} desc={string.Join(',',buffer.Descriptors.Select(d=>d.Word.ToString("X8")))}");
                documents++;
                for(int g=0;g<meta.Groups.Count;g++)
                {
                    var group=meta.Groups[g];var decoded=new NativeMeshGeometryDecoder().Decode(meta,raw.DecodedPrefix,g,token,new(frame.Identity,0,raw.ActualDecodedLength));
                    groups++;
                    ValidateBounds(group.Bounds,decoded.Primitives.SelectMany(p=>p.Positions),true);
                    Console.WriteLine($" GROUP {g} {group.HeaderWord1}/{group.HeaderWord2} flags={group.Flag1}/{group.Flag2} rawBounds={Values(group.Bounds.Obb)} extra={group.Bounds.Extra}");
                    for(int p=0;p<group.Parts.Count;p++)
                    {
                        var part=group.Parts[p];var primitive=decoded.Primitives[p];parts++;
                        ValidateBounds(part.Bounds,primitive.Positions,false);
                        var vecOffset=checked((int)(part.VectorExtent.Offset-frame.PayloadExtent.Offset));
                        var wire=frame.RawPayload.Span.Slice(vecOffset,checked((int)part.VectorExtent.Length));
                        for(int v=0;v<Math.Min(2,(int)part.VectorCount);v++)
                        {
                            var vector=wire.Slice(v*48,48);
                            var floats=new float[12];
                            for(int j=0;j<floats.Length;j++)floats[j]=System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(vector[(j*4)..]);
                            Console.WriteLine($"   VECTOR {v} words={Convert.ToHexString(vector)} floats={Values(floats)}");
                        }
                        Console.WriteLine($"  PART {p} n={part.VertexCount} i={part.IndexCount} prefix={part.LeadingWord}/{part.StoredByte}/{part.Flags} vectors={part.VectorCount} control={part.Control}, nativeBounds={Values(part.Bounds.Obb)} extra={part.Bounds.Extra}, decoded={primitive.Bounds!.Minimum}..{primitive.Bounds.Maximum}");
                    }
                }
            }
            lease.EnsureUnchanged();
        }
        if(documents==0||parts==0||budget.UsedBytes!=0)throw new InvalidDataException("No native layout evidence or memory leak.");
        Console.WriteLine($"PASS {documents} stock rigid native mesh documents, {groups} groups, {parts} parts; all OBB containment and group sphere checks pass; raw clusters retained.");
        static void ValidateBounds(NativeMeshBounds native,IEnumerable<Vector3> points,bool group)
        {
            var f=native.Obb;
            Vector3 center=new(f[0],f[1],f[2]),axis0=new(f[3],f[4],f[5]),
                axis1=new(f[6],f[7],f[8]),axis2=new(f[9],f[10],f[11]);
            Vector3 half=new(f[12],f[13],f[14]);
            Vector3[] axes=[axis0,axis1,axis2];
            if(axes.Any(a=>Math.Abs(a.LengthSquared()-1)>2e-5f)||
                Math.Abs(Vector3.Dot(axis0,axis1))>2e-5f||Math.Abs(Vector3.Dot(axis0,axis2))>2e-5f||
                Math.Abs(Vector3.Dot(axis1,axis2))>2e-5f||half.X<0||half.Y<0||half.Z<0)
                throw new InvalidDataException("Stored OBB candidate axes are not orthonormal.");
            Vector3 min=new(float.PositiveInfinity),max=new(float.NegativeInfinity);
            float sphere=0;int count=0;
            var sphereCenter=new Vector3(native.Extra.X,native.Extra.Y,native.Extra.Z);
            foreach(var point in points)
            {
                var d=point-center;var projected=new Vector3(Vector3.Dot(d,axis0),Vector3.Dot(d,axis1),Vector3.Dot(d,axis2));
                min=Vector3.Min(min,projected);max=Vector3.Max(max,projected);
                if(group)sphere=Math.Max(sphere,Vector3.Distance(point,sphereCenter));
                count++;
            }
            var excess=Vector3.Max(max-half,-min-half);
            float maxExcess=Math.Max(excess.X,Math.Max(excess.Y,excess.Z));
            if(count==0||maxExcess>0.0002f||group&&(native.Extra.W<=0||sphere>native.Extra.W+0.0002f)||
                !group&&native.Extra!= new Vector4(0,0,0,-float.MaxValue))
                throw new InvalidDataException("Stored candidate bounds do not contain decoded geometry.");
            Console.WriteLine($"  BOUNDS CHECK vertices={count} OBB excess={maxExcess:g9} sphere-farthest={(group?sphere:0):g9} radius={(group?native.Extra.W:0):g9}");
        }
        static string Values(IReadOnlyList<float> data)=>string.Join(',',data.Select(x=>x.ToString("G9",CultureInfo.InvariantCulture)));
    }
}
