using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Models;

namespace Deviant.Export.Models;

public sealed record AuthoredGpuPrimitiveLayout(string AuthoredKey,int VertexCount,int IndexCount,
    int IndexOffset,int VertexOffset,int VertexStride,IReadOnlyList<uint> DescriptorWords,NativeMeshBounds Bounds);

/// <summary>Only the proven index/vertex stream bytes and an independently decoded view.
/// No serialized MESHDATA, mesh catalog, cluster/OBB, collision or runtime ownership is implied.</summary>
public sealed class DetachedAuthoredGpuEncoding : IDisposable
{
    private IDisposable? reservation;
    internal DetachedAuthoredGpuEncoding(byte[] bytes,IReadOnlyList<AuthoredGpuPrimitiveLayout> layouts,
        GeometryAsset reconstructed,CoordinateProfile authoredCoordinates,NativeMeshBounds groupBounds,float normalError,float uvError,IDisposable reservation)
    {
        GpuBytes=bytes;Layouts=layouts;Reconstructed=reconstructed;AuthoredCoordinates=authoredCoordinates;GroupBounds=groupBounds;MaximumNormalComponentError=normalError;
        MaximumUvComponentError=uvError;this.reservation=reservation;
        GpuSha256=Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
    public ReadOnlyMemory<byte> GpuBytes {get;}
    public string GpuSha256 {get;}
    public IReadOnlyList<AuthoredGpuPrimitiveLayout> Layouts {get;}
    public GeometryAsset Reconstructed {get;}
    public CoordinateProfile AuthoredCoordinates {get;}
    public NativeMeshBounds GroupBounds {get;}
    public float MaximumNormalComponentError {get;}
    public float MaximumUvComponentError {get;}
    public string NativeWrite=>"Unsupported";
    public void Dispose()=>Interlocked.Exchange(ref reservation,null)?.Dispose();
}

/// <summary>Encode an authored triangle mesh into the existing observed MESHDATA41 GPU layout
/// (16-byte aligned u16 index buffers and interleaved vertex streams). This intentionally
/// leaves metadata/cluster/bounds serialization, native basis and material allocation unresolved.</summary>
public static class DetachedAuthoredGpuEncoder
{
    private const int MaximumGpuBytes=32<<20,MaximumPrimitives=256;
    private sealed record Field(byte Semantic,byte Format,int Offset,int Length);
    public static DetachedAuthoredGpuEncoding Encode(GeometryAsset geometry,string sourceSha256,
        FbxExportMemoryReservation reserve,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(geometry);ArgumentNullException.ThrowIfNull(reserve);
        token.ThrowIfCancellationRequested();
        if(sourceSha256 is not {Length:64} || !sourceSha256.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            geometry.Primitives.Count is <1 or >MaximumPrimitives || !geometry.Coordinates.HasVerifiedBasis)
            throw Invalid("Unqualified authored GPU source.");
        var plans=new List<(MeshPrimitive Mesh,Field[] Fields,int Stride,int IndexOffset,int VertexOffset)>();
        long cursor=0,vertices=0,indices=0;
        var primitiveKeys=new HashSet<string>(StringComparer.Ordinal);
        foreach(var mesh in geometry.Primitives)
        {
            token.ThrowIfCancellationRequested();
            int n=mesh.Positions.Count,m=mesh.Indices.Count;
            if(string.IsNullOrWhiteSpace(mesh.Key)||!primitiveKeys.Add(mesh.Key)||mesh.Topology!=PrimitiveTopology.Triangles||mesh.Skin!=null||n is <1 or >65536||m<3||m%3!=0||
                (vertices+=n)>1_000_000||(indices+=m)>3_000_000||
                mesh.Submeshes is not [var part]||part.FirstIndex!=0||part.IndexCount!=m||part.Materials.Count>1 ||
                mesh.TextureCoordinates?.Count>4 || mesh.Normals is {} normal && normal.Count!=n ||
                mesh.Tangents is {} tangent && tangent.Count!=n || mesh.Colors is {} color && color.Count!=n ||
                mesh.TextureCoordinates is {} uvs && uvs.Any(u=>u.Count!=n))
                throw Invalid("Unsupported authored GPU topology, skin, part or attribute extent.");
            var fields=new List<Field>();int stride=0;
            void Add(byte semantic,byte format,int size){fields.Add(new(semantic,format,stride,size));stride+=size;}
            Add(0,2,12);
            if(mesh.Normals!=null)Add(1,13,4);
            if(mesh.Tangents!=null)Add(10,13,4);
            if(mesh.Colors!=null)Add(2,4,4);
            int uvCount=mesh.TextureCoordinates?.Count??0;
            if(uvCount>0)Add(4,uvCount>=2?(byte)6:(byte)5,uvCount>=2?8:4);
            if(uvCount>2)Add(5,uvCount==4?(byte)6:(byte)5,uvCount==4?8:4);
            plans.Add((mesh,fields.ToArray(),stride,checked((int)cursor),0));
            cursor=Align(cursor+m*2L);
            if(cursor>MaximumGpuBytes)throw Invalid("Authored index allocation cap.");
        }
        for(int i=0;i<plans.Count;i++)
        {
            var p=plans[i];plans[i]=(p.Mesh,p.Fields,p.Stride,p.IndexOffset,checked((int)cursor));
            cursor=Align(cursor+(long)p.Mesh.Positions.Count*p.Stride);
            if(cursor>MaximumGpuBytes)throw Invalid("Authored GPU allocation cap.");
        }
        var reservation=reserve(checked((16L<<20)+6*cursor),"detached authored GPU reconstruction");
        try
        {
            var bytes=new byte[(int)cursor];
            var identity=new ResourceIdentity(sourceSha256,0,"detached-authored-mesh");
            var syntheticExtent=new DecodedExtent(identity,0,0);
            // Stock rigid bounds are qualified independently by actual vertex containment.
            // Use conservative axis-aligned OBB/sphere values, not assumed stock tight-fit algorithms.
            var groupBounds=AuthoredNativeMeshBounds.Create(plans.SelectMany(p=>p.Mesh.Positions),true,syntheticExtent,token);
            var buffers=new List<NativeVertexBuffer>();var parts=new List<NativeMeshPart>();
            var counts=new List<uint>();var layouts=new List<AuthoredGpuPrimitiveLayout>();
            for(int i=0;i<plans.Count;i++)
            {
                token.ThrowIfCancellationRequested();var p=plans[i];var mesh=p.Mesh;
                var words=p.Fields.Select(f=>(uint)(f.Offset<<8)|(uint)(f.Format<<16)|(uint)(f.Semantic<<24)).ToArray();
                int n=mesh.Positions.Count,m=mesh.Indices.Count;
                counts.Add((uint)m);
                buffers.Add(new((uint)n,0,words.Select(w=>new NativeVertexDescriptor(w,syntheticExtent)).ToArray(),
                    [new((uint)p.Stride,null),new(0,null),new(0,null),new(0,null)]));
                var material=mesh.Submeshes[0].Materials.SingleOrDefault()??new(IdentifierNamespace.Native,"unbound-authored-material",identity);
                var partBounds=AuthoredNativeMeshBounds.Create(mesh.Positions,false,syntheticExtent,token);
                parts.Add(new(0,0,0,(uint)i,0,(uint)n,(uint)i,0,(uint)m,0,[],material,0,syntheticExtent,0,partBounds,syntheticExtent));
                for(int j=0;j<m;j++)
                {
                    if((j&4095)==0)token.ThrowIfCancellationRequested();
                    uint index=mesh.Indices[j];if(index>=n||index>ushort.MaxValue)throw Invalid("Authored index outside u16 vertex window.");
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(p.IndexOffset+j*2),(ushort)index);
                }
                for(int v=0;v<n;v++)
                {
                    if((v&1023)==0)token.ThrowIfCancellationRequested();
                    foreach(var field in p.Fields)
                    {
                        var destination=bytes.AsSpan(p.VertexOffset+v*p.Stride+field.Offset,field.Length);
                        switch(field.Semantic)
                        {
                            case 0:
                                var pos=mesh.Positions[v];if(!Finite(pos))throw Invalid("Nonfinite authored position.");
                                BinaryPrimitives.WriteSingleLittleEndian(destination,pos.X);
                                BinaryPrimitives.WriteSingleLittleEndian(destination[4..],pos.Y);
                                BinaryPrimitives.WriteSingleLittleEndian(destination[8..],pos.Z);break;
                            case 1:
                                BinaryPrimitives.WriteUInt32LittleEndian(destination,Packed(mesh.Normals![v],0));break;
                            case 10:
                                var tangent=mesh.Tangents![v];
                                if(tangent.W!=1&&tangent.W!=-1)throw Invalid("Authored tangent handedness must be +/-1.");
                                BinaryPrimitives.WriteUInt32LittleEndian(destination,Packed(new(tangent.X,tangent.Y,tangent.Z),tangent.W<0?1u:0u));break;
                            case 2:
                                var color=mesh.Colors![v];destination[0]=Color(color.X);destination[1]=Color(color.Y);
                                destination[2]=Color(color.Z);destination[3]=Color(color.W);break;
                            case 4:
                            case 5:
                                int first=field.Semantic==4?0:2;
                                var uv=mesh.TextureCoordinates![first][v];WriteHalf(destination,uv.X);WriteHalf(destination[2..],uv.Y);
                                if(field.Format==6)
                                {
                                    var second=mesh.TextureCoordinates[first+1][v];
                                    WriteHalf(destination[4..],second.X);WriteHalf(destination[6..],second.Y);
                                }
                                break;
                        }
                    }
                }
                layouts.Add(new(mesh.Key,n,m,p.IndexOffset,p.VertexOffset,p.Stride,Array.AsReadOnly(words),partBounds));
            }
            var descriptor=new NativeMeshDataDocument(identity,0,syntheticExtent,buffers.AsReadOnly(),counts.AsReadOnly(),
                [new(0,0,parts.AsReadOnly(),0,0,groupBounds)],0,[],null,0,"Detached authored descriptor only",0,null,0,0,0,syntheticExtent,0,[]);
            var actual=new NativeMeshGeometryDecoder().Decode(descriptor,bytes,0,token);
            if(actual.Primitives.Count!=plans.Count)throw Invalid("Decoded authored primitive count differs.");
            float normalError=0,uvError=0;
            for(int i=0;i<plans.Count;i++)
            {
                var want=plans[i].Mesh;var got=actual.Primitives[i];token.ThrowIfCancellationRequested();
                if(!want.Positions.SequenceEqual(got.Positions)||!want.Indices.SequenceEqual(got.Indices)||
                    want.Submeshes[0].Materials.Count>0&&!got.Submeshes[0].Materials.SequenceEqual(want.Submeshes[0].Materials))
                    throw Invalid("Decoded authored positions, indices or material reference differ.");
                if((want.Normals==null)!=(got.Normals==null)||(want.Tangents==null)!=(got.Tangents==null)||
                    (want.Colors==null)!=(got.Colors==null)||(want.TextureCoordinates?.Count??0)!=(got.TextureCoordinates?.Count??0))
                    throw Invalid("Decoded authored attribute shape differs.");
                for(int v=0;v<want.Positions.Count;v++)
                {
                    if((v&1023)==0)token.ThrowIfCancellationRequested();
                    if(want.Normals is {} a&&got.Normals is {} b)
                    {
                        var delta=Vector3.Abs(a[v]-b[v]);normalError=Math.Max(normalError,Math.Max(delta.X,Math.Max(delta.Y,delta.Z)));
                        if(delta.X>1f/511||delta.Y>1f/511||delta.Z>1f/511)throw Invalid("Packed authored normal differs.");
                    }
                    if(want.Tangents is {} ta&&got.Tangents is {} tb)
                    {
                        var delta=Vector4.Abs(ta[v]-tb[v]);
                        if(delta.X>1f/511||delta.Y>1f/511||delta.Z>1f/511||delta.W!=0)throw Invalid("Packed authored tangent differs.");
                    }
                    if(want.Colors is {} ca&&got.Colors is {} cb)
                    {
                        var delta=Vector4.Abs(ca[v]-cb[v]);
                        if(delta.X>1f/255||delta.Y>1f/255||delta.Z>1f/255||delta.W>1f/255)throw Invalid("Packed authored color differs.");
                    }
                    if(want.TextureCoordinates is {} uv&&got.TextureCoordinates is {} duv)
                    {
                        for(int c=0;c<uv.Count;c++)
                        {
                            var w=uv[c][v];var g=duv[c][v];
                            if(g.X!=(float)(Half)w.X||g.Y!=(float)(Half)w.Y)throw Invalid("Binary16 authored UV differs.");
                            uvError=Math.Max(uvError,Math.Max(Math.Abs(w.X-g.X),Math.Abs(w.Y-g.Y)));
                        }
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            return new(bytes,layouts.AsReadOnly(),actual,geometry.Coordinates,groupBounds,normalError,uvError,reservation);
        }
        catch{reservation.Dispose();throw;}
    }
    private static uint Packed(Vector3 v,uint w)=>Pack(v.X)|(Pack(v.Y)<<10)|(Pack(v.Z)<<20)|(w<<30);
    private static uint Pack(float x)
    {
        if(!float.IsFinite(x)||x < -1.000001f||x>1.000001f)throw Invalid("Authored packed vector component outside normalized range.");
        return unchecked((uint)(int)MathF.Round(Math.Clamp(x,-1f,1f)*511))&1023u;
    }
    private static byte Color(float x)
    {
        if(!float.IsFinite(x)||x<0||x>1)throw Invalid("Authored color outside UNORM range.");
        return (byte)MathF.Round(x*255);
    }
    private static void WriteHalf(Span<byte> destination,float value)
    {
        var half=(Half)value;
        if(!float.IsFinite(value)||!Half.IsFinite(half))throw Invalid("Authored UV exceeds finite binary16.");
        BinaryPrimitives.WriteUInt16LittleEndian(destination,BitConverter.HalfToUInt16Bits(half));
    }
    private static bool Finite(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);
    private static long Align(long value)=>checked((value+15)&~15L);
    private static InvalidDataException Invalid(string reason)=>new(reason);
}
