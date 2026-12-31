using System.Reflection;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Narrative;

internal static class StoredClockChecks
{
    internal static async Task Run()
    {
        // Same single-precision 30 Hz quantizer as production movie actions.
        double Time(int frames) => MoviePhysicalTiming.FromRaw(frames * MoviePhysicalTiming.GridMilliseconds,0,frames * MoviePhysicalTiming.GridMilliseconds).StartSeconds!.Value;
        double start=Time(1), touching=Time(3), gapStart=Time(5), gapEnd=Time(7), end=Time(12);
        double lastFirst=Math.BitDecrement(touching);
        void Check(bool ok,string label)
        {
            if(!ok)throw new InvalidOperationException(label);
            Console.WriteLine("PASS stored clock: "+label);
        }

        Check(start+(lastFirst-start)!=lastFirst,"native quantized predecessor loses identity through elapsed arithmetic");

        // Exercise the real session and coverage planner without inventing valid actors,
        // rig bindings, or archive contents. Three explicit authored interval markers
        // distinguish a touching boundary, an uncovered gap, and terminal playback.
        var budget=new AssetMemoryBudget(32L*1024*1024);
        var tracks=new CinematicTimelinePreview.Track[]
        {
            new(1,"First",start,touching,false,true),
            new(2,"Second",touching,gapStart,false,true),
            new(3,"Third",gapEnd,end,false,true)
        };
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var timelineCtor=typeof(CinematicTimelinePreview).GetConstructors(flags).Single();
        using var timeline=(CinematicTimelinePreview)timelineCtor.Invoke([
            "fixture",0,MoviePhysicalTiming.FromRaw(0,0,0),Array.AsReadOnly(tracks),budget.Reserve(4096,"test timeline"),
            null,start,end,0]);
        var type=typeof(CinematicSequenceSession);
        var spanType=type.GetNestedType("Span",BindingFlags.NonPublic)!;
        var spanCtor=spanType.GetConstructors(BindingFlags.Instance|BindingFlags.Public).Single();
        object Span(double a,double b)=>spanCtor.Invoke([a,b,null,null,null,null,null,null]);
        var spans=Array.CreateInstance(spanType,3);
        spans.SetValue(Span(start,touching),0);spans.SetValue(Span(touching,gapStart),1);spans.SetValue(Span(gapEnd,end),2);
        using var sequence=(CinematicSequenceSession)type.GetConstructors(flags).Single().Invoke([
            null,budget,"fixture",Array.Empty<CinematicSequenceSession.Actor>(),spans.GetValue(0),spans,timeline,budget.Reserve(4096,"test sequence")]);
        var sample=type.GetMethod("SampleStoredClockAtCoreAsync",flags)!;
        Task<CinematicSequenceSession.Frame> Exact(double t,CancellationToken token=default)=>
            (Task<CinematicSequenceSession.Frame>)sample.Invoke(sequence,[t,token,false,true])!;

        async Task Marker(double t,string? expected)
        {
            using var frame=await Exact(t);
            Check(frame.TimelineSeconds==t&&frame.Stored?.TimelineSeconds==t&&
                (expected is null?frame.Stored.Markers=="":frame.Stored.Markers.StartsWith(expected+" (",StringComparison.Ordinal)),
                $"exact {(expected??"no marker")} at {t:R}");
        }
        await Marker(start,"First");
        await Marker(lastFirst,"First");
        await Marker(touching,"Second");
        await Marker(Math.BitDecrement(gapStart),"Second");
        await Marker(gapStart,null);
        await Marker((gapStart+gapEnd)*.5,null);
        await Marker(gapEnd,"Third");
        await Marker(Math.BitDecrement(end),"Third");
        await Marker(end,null);

        // Existing elapsed API still explicitly snaps exact relative boundaries and
        // terminal endpoint. No claim that elapsed subtraction is an exact inverse.
        using(var f=sequence.SampleStoredClock(touching-start))
            Check(f.TimelineSeconds==touching&&f.Stored!.Markers.StartsWith("Second"),"public elapsed touching boundary unchanged");
        using(var f=sequence.SampleStoredClock(end-start))
            Check(f.TimelineSeconds==end&&f.Stored!.Markers=="","public elapsed terminal unchanged");
        // Coverage itself, not just the sampler, must complete through the formerly
        // failing predecessor. Zero actors deliberately claim no pose verification.
        using(var receipt=await sequence.CheckCoverageAsync())
            Check(receipt.Complete&&receipt.TotalIntervals==4&&receipt.CheckedIntervals==4&&receipt.Roles.Count==0&&
                receipt.Intervals.Select(i=>(i.Start,i.End)).SequenceEqual(new[]{(start,touching),(touching,gapStart),(gapStart,gapEnd),(gapEnd,end)}),
                "actual coverage visits all touching/gapped intervals without clock-change failure");
        foreach(double invalid in new[]{double.NaN,double.PositiveInfinity,Math.BitDecrement(start),Math.BitIncrement(end)})
        {
            try{using var ignored=await Exact(invalid);throw new InvalidOperationException("invalid absolute clock admitted");}
            catch(TargetInvocationException e) when(e.InnerException is ArgumentOutOfRangeException){}
        }
        Check(true,"invalid absolute bounds refused");
        try{using var ignored=await Exact(start,new CancellationToken(true));throw new InvalidOperationException("cancel ignored");}
        catch(TargetInvocationException e) when(e.InnerException is OperationCanceledException){}
        Check(true,"absolute sample cancellation honored");
    }
}