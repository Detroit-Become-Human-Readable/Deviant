using System.Numerics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

internal static partial class MovieAddressChecks
{
    private static readonly string[] Channels = ["Pos X","Pos Y","Pos Z","Rot X","Rot Y","Rot Z","Fov"];

    internal static void SyntheticCamera(MovieTimelineAction template, Action<bool,string> check)
    {
        var original = template.Shot!.Shots.Single();
        MovieShotCurve Constant(string channel,float value) => new(1,default,channel,[new(0,value,0,0,0,0)]);
        float[] values = [4,5,6,0,0,0,90];
        var curves = Channels.Select((name,i)=>Constant(name,values[i])).ToArray();
        MovieTimelineAction Frame(MovieShotCurve[] channels, ulong key=0) => template with
        {
            StoredStart=1000,StoredEnd=3000,StoredMiddleUnknown=500,
            Shot=template.Shot with { Shots=[original with
                { Primary=original.Primary with { Curves=channels }, RawKey=key }] }
        };
        var action = Frame(curves);
        var track = MovieCameraTrack.Create(action)!;
        var sample = track.Sample(track.StartSeconds)!;
        check(sample.LocalSeconds==action.PhysicalTiming.LocalOffsetSeconds && Math.Abs(sample.LocalSeconds-.5)<1e-6 &&
            sample.Position==new Vector3(4,5,6) &&
            sample.ScriptView==Matrix4x4.CreateTranslation(-4,-5,-6), "camera local clock and inverse pose");
        check(track.Sample(Math.BitDecrement(track.StartSeconds))==null && track.Sample(track.EndSeconds)==null &&
            track.Sample(double.NaN)==null, "camera half-open time window");
        check(sample.TryProjectReference(new(4,5,5),out var center) && center==Vector2.Zero &&
            sample.TryProjectReference(new(5,5,5),out var edge) && Math.Abs(edge.X-1)<1e-6 &&
            !sample.TryProjectReference(new(4,5,7),out _) && !sample.TryProjectReference(new(float.NaN,0,0),out _),
            "negative camera Z, horizontal half-angle and behind-camera refusal");
        check(Math.Abs(sample.ReferenceVerticalRadians-2*Math.Atan(9d/16))<1e-6 &&
            Math.Abs(sample.VerticalRadiansForAspect(1)-Math.PI/2)<1e-6,"reference and square aspect");
        check((sample with { HorizontalFovDegrees=.01 }).ReferenceVerticalRadians==BitConverter.UInt32BitsToSingle(0x3AE4C387) &&
            (sample with { HorizontalFovDegrees=179 }).ReferenceVerticalRadians==BitConverter.UInt32BitsToSingle(0x403DE44D),
            "reference vertical limits");
        try { sample.VerticalRadiansForAspect(double.NaN); throw new Exception("Accepted invalid aspect."); }
        catch(ArgumentOutOfRangeException){ check(true,"invalid aspect rejected"); }
        var relative=MovieCameraTrack.Create(Frame(curves,0xFEED123400000001))!.Sample(track.StartSeconds)!;
        check(relative is { RelativeTargetKey:0xFEED123400000001, ScriptView:null } &&
            !relative.TryProjectReference(new(4,5,5),out _),"relative camera needs a resolved transform");
        var spin = Frame([..curves[..3],Constant("Rot X",90),..curves[4..]]);
        var down = MovieCameraTrack.Create(spin)!.Sample(track.StartSeconds)!;
        check(Vector3.Distance(Vector3.TransformNormal(-Vector3.UnitZ,down.LocalPose),-Vector3.UnitY)<1e-5,
            "positive camera pitch looks down");
        var multi = Frame([..curves[..3],Constant("Rot X",28),Constant("Rot Y",-56),Constant("Rot Z",76),curves[6]]);
        check(Validate(multi,MovieCameraTrack.Create(multi)!.Sample(track.StartSeconds)!)<1e-6,"independent mixed-axis basis");
        check(MovieCameraTrack.Create(Frame([..curves,Constant("unknown",5)]))!=null &&
            MovieCameraTrack.Create(Frame([..curves,curves[0]]))==null,"extra channel allowed, duplicate required channel refused");
        check(MovieCameraTrack.Create(Frame(curves[..6]))==null &&
            MovieCameraTrack.Create(Frame([..curves[..6],Constant("Fov",float.NaN)]))==null,
            "missing and nonfinite channel refusal");
        check(MovieCameraTrack.Create(Frame([..curves[..6],Constant("Fov",180)]))!.Sample(track.StartSeconds)==null,
            "unsupported perspective FOV");
        check(MovieCameraTrack.Create(action with {Shot=template.Shot with {Shots=[]}})==null &&
            MovieCameraTrack.Create(action with {Shot=template.Shot with {Shots=[original,original]}})==null,
            "no guessed shot among missing or competing entries");
        check(MovieCameraTrack.Create(action with {StoredEnd=-1})==null,"unknown endpoint");
        var pre=Frame([curves[0] with {Keys=[new(1,2,0,0,0,0),new(2,3,0,0,0,0)]},..curves[1..]]);
        check(MovieCameraTrack.Create(pre)!.Sample(track.StartSeconds) is { EndpointHeld:true,Position.X:2 },
            "pre-roll endpoint held explicitly");
        var many=Enumerable.Range(0,2500).Select(i=>new MovieCurveKey(i,1,0,0,0,0)).ToArray();
        check(MovieCameraTrack.Create(Frame(curves.Select(c=>c with {Keys=many}).ToArray()))==null,"aggregate camera key bound");
        try { track.Sample(track.StartSeconds,new(true)); throw new Exception("Ignored cancellation."); }
        catch(OperationCanceledException){ check(true,"camera sample cancellation"); }
    }

    // Independent scalar check: de Casteljau interpolation with a safeguarded
    // Newton iteration in original time, rather than the production normalized cubic.
    private static double Reference(IReadOnlyList<MovieCurveKey> keys,double time)
    {
        if(time<=keys[0].PositionTime)return keys[0].PositionValue;
        if(time>=keys[^1].PositionTime)return keys[^1].PositionValue;
        int i=1;
        while(keys[i].PositionTime<time)i++;
        var a=keys[i-1];var b=keys[i];
        if(time==b.PositionTime)return b.PositionValue;
        static double Mix(double a,double b,double t)=>a+(b-a)*t;
        static double Evaluate(double a,double b,double c,double d,double t)
        {
            double mid=Mix(b,c,t);
            return Mix(Mix(Mix(a,b,t),mid,t),Mix(mid,Mix(c,d,t),t),t);
        }
        double x0=a.PositionTime,x3=b.PositionTime,x1=x0+a.TanOutTime,x2=x3+b.TanInTime;
        double lo=0,hi=1,t=(time-x0)/(x3-x0);
        for(int step=0;step<70;step++)
        {
            double delta=Evaluate(x0,x1,x2,x3,t)-time;
            if(delta==0)break;
            if(delta>0)hi=t;else lo=t;
            double slope=3*Mix(Mix(x1-x0,x2-x1,t),Mix(x2-x1,x3-x2,t),t);
            double next=t-delta/slope;
            t=next>lo && next<hi?next:(lo+hi)/2;
        }
        return Evaluate(a.PositionValue,(double)a.PositionValue+a.TanOutValue,
            (double)b.PositionValue+b.TanInValue,b.PositionValue,t);
    }

    private static double Validate(MovieTimelineAction action, MovieCameraFrame sample)
    {
        var shot=action.Shot!.Shots.Single();
        double time=sample.TimelineSeconds-action.PhysicalTiming.StartSeconds!.Value+action.PhysicalTiming.LocalOffsetSeconds!.Value;
        var v=Channels.Select(n=>Reference(shot.Primary.Curves.Single(c=>c.Name==n).Keys,time)).ToArray();
        Require(Math.Abs(v[6]-sample.HorizontalFovDegrees)<1e-5,"independent FOV interpolation");
        double half=v[6]*Math.PI/360;
        Require(Math.Abs(2*Math.Atan2(Math.Sin(half),Math.Cos(half)*16/9)-sample.ReferenceVerticalRadians)<1e-5,
            "reference projection");
        var (sx,cx)=Math.SinCos(v[3]*Math.PI/180);
        var (sy,cy)=Math.SinCos(v[4]*Math.PI/180);
        var (sz,cz)=Math.SinCos(v[5]*Math.PI/180);
        var m=sample.LocalPose;
        double[] expected=[cz*cy-sz*sx*sy,-sz*cx,cz*sy+sz*sx*cy,
            sz*cy+cz*sx*sy,cz*cx,sz*sy-cz*sx*cy,-cx*sy,sx,cx*cy];
        double[] actual=[m.M11,m.M12,m.M13,m.M21,m.M22,m.M23,m.M31,m.M32,m.M33];
        double error=expected.Zip(actual,(a,b)=>Math.Abs(a-b)).Max();
        Require(error<1e-5 && Vector3.Distance(m.Translation,new((float)v[0],(float)v[1],(float)v[2]))<1e-4f &&
            Math.Abs(m.GetDeterminant()-1)<1e-5,"independent position and rotation");
        if(shot.RawKey==0)
        {
            Require(sample.ScriptView.HasValue,"script camera view");
            var unit=m*sample.ScriptView!.Value;
            Require(unit.Translation.Length()<.0002 && Vector3.Distance(Vector3.TransformNormal(Vector3.UnitZ,unit),
                Vector3.UnitZ)<1e-5,"inverse pose");
        }
        else Require(sample.ScriptView==null&&sample.RelativeTargetKey==shot.RawKey,"unresolved relative shot");
        return error;
    }

    internal static void PinnedCameras(string directory)
    {
        Pin[] pins=[Pins.Single(p=>p.Ordinal==232613),Pins.Single(p=>p.Ordinal==232195),
            new(39431,6831,3,328278016,44650,"fdd8f5996979f20eab6c3df157e5659b86898ed84ea0d2e164ab0cd1542e67ea",40252),
            new(238087,15216,16,1796970496,20736,"1e813758fdee44e3479823749208ad8d1d4e1be1351ca08c8ffc661d5953f9df",15612)];
        VisitScripts(directory,pins,10961450,CheckCameraScript);
    }

    private static void CheckCameraScript(Pin pin, ResourceRecord row, SourceRevision rev, byte[] data, CancellationToken token)
    {
        var expected=pin.Ordinal switch {232613=>10,232195=>31,39431=>6,238087=>4,_=>throw new Exception()};
        var aliases=MovieAliasEvidenceReader.ReadTrailer(data.AsMemory(pin.Trailer),new(rev.IndexContentId,pin.Ordinal),
            rev,pin.Trailer,[new(row.VolumeName,row.Offset,pin.Length,pin.Sha)],token);
        int frames=0,relative=0,empty=0,samples=0;
        double peak=0;
        ReadOnlySpan<byte> signature=[0xbc,0x0f,0,0,6,0,0,0,.. "COM_CONT"u8];
        var timeline=new MovieTimelineReader();
        for(int at=0;at<=pin.Trailer-signature.Length;at++)
        {
            if((at&4095)==0)token.ThrowIfCancellationRequested();
            if(!data.AsSpan(at,signature.Length).SequenceEqual(signature))continue;
            Require(++frames<=expected,"extra shot frame");
            var action=timeline.DecodeActionFromSnapshot(4288,data,at,token);
            Require(action.EndOffset<=pin.Trailer,"shot crosses trailer");
            var track=MovieCameraTrack.Create(action,token);
            if(action.Shot!.Shots.Count==0){Require(track==null,"empty shot selection");empty++;continue;}
            if(track==null)throw new InvalidDataException($"Unsupported shot {pin.Ordinal} at {at}.");
            if(track.RelativeTargetKey!=0)
            {
                Require(pin.Ordinal==232195 && track.RelativeTargetKey==0xAFD0481905D83366 &&
                    aliases.Resolve(track.RelativeTargetKey) is {Status:MovieAliasResolutionStatus.Unique,
                        Candidates:[{NestedKey.Key:0x08761C1CEF909E91,NestedKey.Context.StoredText:""}]},
                    "exact car target and local context");
                relative++;
            }
            for(int i=0;i<=16;i++)
            {
                double t=i==16?Math.BitDecrement(track.EndSeconds):
                    track.StartSeconds+(track.EndSeconds-track.StartSeconds)*i/16;
                var frame=track.Sample(t,token)??throw new InvalidDataException($"Missing sample {pin.Ordinal}/{at}.");
                peak=Math.Max(peak,Validate(action,frame));
                samples++;
                if(i!=0 || at is not (51540 or 44578 or 32088 or 3699 or 14239))continue;
                Console.WriteLine($"  {pin.Ordinal} +{at} target {frame.RelativeTargetKey:X16} pose {frame.LocalPose} " +
                    $"Fov {frame.HorizontalFovDegrees:F3}, reference vertical {frame.ReferenceVerticalRadians*180/Math.PI:F3}");
                if(pin.Ordinal==232613 && at==44578)
                    Require(Vector3.TransformNormal(-Vector3.UnitZ,frame.LocalPose).Y<-.6f,"overhead shot looks down");
                if(pin.Ordinal==232613 && at==51540)
                {
                    // At 11.833333 s, independent owner projections of the two walking body tracks.
                    // These are coordinates in the script frame, not a captured runtime image.
                    Require(frame.TryProjectReference(new(-20.693867f,.110924f,-172.863953f),out var luther)&&
                        frame.TryProjectReference(new(-19.346664f,.107555f,-171.638901f),out var kara)&&
                        Vector2.Distance(luther,new(.078356f,-.635718f))<.0001f &&
                        Vector2.Distance(kara,new(-.115369f,-.621484f))<.0001f,
                        "Crane NEW first-frame stored actor coordinates");
                }
            }
        }
        Require(frames==expected && relative==(pin.Ordinal==232195?22:0) && empty==(pin.Ordinal==232195?4:0),
            "all pinned frames accounted");
        Console.WriteLine($"PASS {pin.Ordinal}: {frames} frames, {empty} empty, {relative} relative, {samples} samples, peak basis error {peak:G5}");
    }
}
