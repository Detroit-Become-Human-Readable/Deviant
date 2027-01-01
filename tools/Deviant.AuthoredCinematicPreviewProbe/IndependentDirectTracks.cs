#nullable enable
namespace Deviant.Browser.ActorSceneProof
{
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Collections.Generic;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Animation;

// Separate address calculation over the v14 descriptor, not AnimationWideSamples.RawSample.
// Limited to ordinary, unmirrored direct constant TRS and compressed rotation + constant T/S.
// PC ecf52321: 3F3430..346B exact key/selector; 3F348B..3518 rotation;
// 3F351E/3680..369C writes even constant translation; 3F37F4 scale;
// test [flags],40h at 3F386B falls through to reference multiplication only when set.
// 3F0F15 calls 5F9640 with shortest-arc mode; threshold 0.999 at 5F96A5.
internal sealed class IndependentDirectTracks
{
    private readonly Dictionary<uint,(Vector4 Q,Vector3 T,bool Animated)> tracks=new();
    private readonly Vector4[] rotations;
    private readonly float period;
    public int FrameCount=>rotations.Length;
    public int Linear, Spherical;
    public IndependentDirectTracks(byte[] raw,NativeInlineAnimationClipSession source,CancellationToken ct)
    {
        if(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw))!=source.Extent.PayloadSha256)
            throw new InvalidDataException("Clip digest mismatch.");
        var doc=new AnimationDataReader().Decode(raw,source.Identity,source.Revision,source.Extent,
            AnimationReadProfile.Version14Blocks,ct).Value??throw new InvalidDataException("Clip frame.");
        var layout=doc.Version14Layout!;
        var flags=AnimationVersion14Streams.ReadDescriptor(doc,ct);
        var rows=layout.Tables.Single(x=>x.Kind=="0x40").Rows;
        if(rows.Count is <2 or >128||flags.SecondaryFlags.Length!=0||layout.Timing!.Count>4096)
            throw new InvalidDataException("Unsupported track count.");
        int dynamicCount=0;
        for(int i=0;i<rows.Count;i++)
        {
            uint key=rows[i].Fields[0].Bits;
            int constant=checked((int)rows[i].Fields[2].Bits);
            byte field=flags.PrimaryFlags.Span[i];
            if(field is not (0x14 or 0x16)||i==0&&(key!=0||field!=0x14))
                throw new InvalidDataException("Unsupported track flags.");
            var q=field==0x14?Read(constant++):default;
            var t=Read(constant++);
            if(Read(constant) is not {X:1,Y:1,Z:1}||!tracks.TryAdd(key,(q,new(t.X,t.Y,t.Z),field==0x16)))
                throw new InvalidDataException("Duplicate, scale or constant index mismatch.");
            if(field==0x16)dynamicCount++;
        }
        if(dynamicCount>1)throw new InvalidDataException("This independent decoder requires at most one rotation stream.");
        period=layout.Timing.Period;
        rotations=new Vector4[layout.Timing.Count];
        int window=checked((int)flags.Sizing.PostWordK);
        if(window<=0||layout.PostTableRemainderResourceOffset is not long offset||
            offset+(long)flags.Sizing.AlignedSourceByteLength!=raw.Length)
            throw new InvalidDataException("Bad stream sizing.");
        if(dynamicCount==0)return;
        int header=window==1?0:checked((int)flags.Sizing.SizeC);
        int stride=checked(header+8+(window-1)*4);
        float unpack=BitConverter.Int32BitsToSingle(0x38000100);
        for(int i=0;i<rotations.Length;i++)
        {
            int start=checked((int)offset+i/window*stride);
            int q=start+header;
            float Axis(int axis)
            {
                var anchor=BitConverter.ToUInt16(raw,q+2*axis)*unpack-1f;
                if(i%window==0)return anchor;
                int coefficient=raw[start]*4;
                float low=BitConverter.ToSingle(flags.CoefficientLow.Span[coefficient..]);
                float high=BitConverter.ToSingle(flags.CoefficientHigh.Span[coefficient..]);
                float weight=raw[q+8+4*((i%window)-1)+axis]*(1f/255f);
                return anchor+(low+weight*(high-low));
            }
            rotations[i]=new(Axis(0),Axis(1),Axis(2),Axis(3));
            if(!(Math.Abs(rotations[i].LengthSquared()-1)<.005f))throw new InvalidDataException("Malformed rotation.");
        }
        var logical=checked((long)((rotations.Length-1)/window)*stride+header+8+((rotations.Length-1)%window)*4);
        if(logical!=(long)flags.Sizing.LogicalByteLength)throw new InvalidDataException("Stream tail.");
        Vector4 Read(int index)
        {
            var span=flags.ConstantVectors.Span.Slice(index*16,16);
            return new(BitConverter.ToSingle(span),BitConverter.ToSingle(span[4..]),BitConverter.ToSingle(span[8..]),BitConverter.ToSingle(span[12..]));
        }
    }

    public (Quaternion Rotation,Vector3 Translation) Read(uint key,float seconds)
    {
        var track=tracks[key];
        var v=track.Q;
        if(track.Animated)
        {
            float at=Math.Clamp(seconds/period,0f,rotations.Length-1);
            int first=Math.Min((int)at,rotations.Length-2);
            var a=rotations[first];var b=rotations[first+1];
            float fraction=at-first;
            float dot=(a.X*b.X+a.Y*b.Y)+(a.Z*b.Z+a.W*b.W);
            if(dot<0){dot=-dot;b=-b;}
            float x=1-fraction,y=fraction;
            if(dot<.999f)
            {
                Spherical++;
                float theta=MathF.Acos(dot);
                float sin=MathF.Sin(theta);
                x=MathF.Sin(x*theta)/sin;y=MathF.Sin(y*theta)/sin;
            }
            else Linear++;
            v=x*a+y*b;
            float norm=(v.X*v.X+v.Y*v.Y)+(v.Z*v.Z+v.W*v.W);
            float inverse=Sse.IsSupported?Sse.ReciprocalSqrt(Vector128.Create(norm)).GetElement(0):1/MathF.Sqrt(norm);
            v*=inverse+(.5f*inverse)*(1-(norm*inverse)*inverse);
        }
        return(new(v.X,v.Y,v.Z,v.W),track.T);
    }
}
}
