using System.Numerics;
using Deviant.Assets;

namespace Deviant.Export.Models;

/// <summary>Detached candidate for the observed rigid MESHDATA41 OBB and group sphere fields.
/// The stock source proof covers center, orthonormal axes, half extents, sphere, and part sentinel.
/// It does not claim the engine's tight-fit algorithm, collision or serialized mesh metadata.</summary>
public static class AuthoredNativeMeshBounds
{
    public static NativeMeshBounds Create(IEnumerable<Vector3> points,bool group,DecodedExtent descriptorExtent,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(points);ArgumentNullException.ThrowIfNull(descriptorExtent);token.ThrowIfCancellationRequested();
        // Caller owns bounded replayable positions. Snapshot independently so both passes
        // see exactly the same authored vertices, with an explicit cap.
        var retained=new List<Vector3>();Vector3 min=new(float.PositiveInfinity),max=new(float.NegativeInfinity);
        foreach(var p in points)
        {
            if((retained.Count&4095)==0)token.ThrowIfCancellationRequested();
            if(retained.Count>=1_000_000||!Finite(p))throw Invalid("Authored bounds input invalid or exceeds cap.");
            min=Vector3.Min(min,p);max=Vector3.Max(max,p);retained.Add(p);
        }
        if(retained.Count==0)throw Invalid("No authored vertices for bounds.");
        float Mid(float a,float b)=>(float)(((double)a+b)/2);
        Vector3 center=new(Mid(min.X,max.X),Mid(min.Y,max.Y),Mid(min.Z,max.Z));
        float Outward(double d)
        {
            if(!double.IsFinite(d)||d<0||d>float.MaxValue)throw Invalid("Authored bounds exceed float range.");
            float f=(float)d;
            return f<d?MathF.BitIncrement(f):f;
        }
        Vector3 half=new(Outward(Math.Max((double)max.X-center.X,(double)center.X-min.X)),
            Outward(Math.Max((double)max.Y-center.Y,(double)center.Y-min.Y)),
            Outward(Math.Max((double)max.Z-center.Z,(double)center.Z-min.Z)));
        double radius=0;
        if(group)
        {
            for(int i=0;i<retained.Count;i++)
            {
                if((i&4095)==0)token.ThrowIfCancellationRequested();
                var p=retained[i];double x=(double)p.X-center.X,y=(double)p.Y-center.Y,z=(double)p.Z-center.Z;
                radius=Math.Max(radius,Math.Sqrt(x*x+y*y+z*z));
            }
        }
        Vector4 extra=group?new(center,Outward(radius)):new(0,0,0,-float.MaxValue);
        token.ThrowIfCancellationRequested();
        return new(Array.AsReadOnly(new float[]{center.X,center.Y,center.Z,1,0,0,0,1,0,0,0,1,half.X,half.Y,half.Z}),
            extra,descriptorExtent);
    }
    private static bool Finite(Vector3 p)=>float.IsFinite(p.X)&&float.IsFinite(p.Y)&&float.IsFinite(p.Z);
    private static InvalidDataException Invalid(string message)=>new(message);
}
