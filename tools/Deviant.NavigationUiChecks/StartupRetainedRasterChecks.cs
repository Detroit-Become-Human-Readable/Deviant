using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Desktop;

internal static class StartupRetainedRasterChecks
{
    internal static void Run()
    {
        void Check(bool ok,string label)
        {
            if(!ok)throw new InvalidOperationException(label);
            Console.WriteLine("PASS retained raster: "+label);
        }
        Check(!StartupRetainedRasterDiagnostic.IsRequested([]),"off by default");
        Check(!StartupRetainedRasterDiagnostic.IsRequested(["--refresh-startup-presentation","--diagnose-startup-presentation","--diagnose-startup-retained-raster=1"]),"redraw and lifecycle diagnostics do not enable raster");
        Check(StartupRetainedRasterDiagnostic.IsRequested(["--diagnose-startup-retained-raster"]),"exact opt-in switch");
        static StartupRasterFingerprint? Raster(FrameworkElement visual)
        {
            visual.Measure(new Size(320,180));visual.Arrange(new Rect(0,0,320,180));visual.UpdateLayout();
            return StartupRasterFingerprint.Capture(visual);
        }
        var flat=Raster(new Grid{Background=Brushes.White});
        Check(flat is {Nontransparent:StartupRasterFingerprint.PixelCount,Opaque:StartupRasterFingerprint.PixelCount,
            MinLuma:255,MaxLuma:255,Variance:0,ColorBuckets:1},"actual unshown flat white retained visual classified");
        var bars=new Grid{Background=Brushes.Black};
        bars.Children.Add(new Border{Background=Brushes.White,Width=160,HorizontalAlignment=HorizontalAlignment.Right});
        var nonflat=Raster(bars);
        Check(nonflat is {Nontransparent:StartupRasterFingerprint.PixelCount,Opaque:StartupRasterFingerprint.PixelCount,
            MinLuma:0,MaxLuma:255,ColorBuckets:2,MeanLuma:>120 and <135,Variance:>10000},"actual unshown black/white bars distinguished from flat");
        Check(StartupRasterFingerprint.Capture(new Grid()) is null,"unarranged visual explicitly unavailable");
        Check(nonflat!.Value.NumericSummary().StartsWith("pixels=14400;")&&nonflat.Value.NumericSummary().Length<256,"fixed-size numerical aggregate only");

        var dispatcher=Dispatcher.CurrentDispatcher;
        void Drain()
        {
            var frame=new DispatcherFrame();
            _=dispatcher.BeginInvoke(DispatcherPriority.SystemIdle,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);
        }
        var receipts=new List<(StartupRasterPhase Phase,StartupRasterStatus Status)>();
        StartupRasterSchedule New()=>new(dispatcher,(phase,status)=>receipts.Add((phase,status)));
        foreach(bool activationFirst in new[]{true,false})
        {
            receipts.Clear();var probe=New();
            if(activationFirst)probe.Activate();else probe.ContentRendered();
            Drain();
            Check(receipts.Count==1&&receipts[0].Status==StartupRasterStatus.Observed,"only one trigger cannot capture");
            if(activationFirst)probe.ContentRendered();else probe.Activate();
            probe.Activate();probe.ContentRendered();
            Check(receipts.Count==2,"both triggers queue idle capture only; duplicates ignored");
            Drain();
            Check(receipts.Count==3&&receipts[^1]==(StartupRasterPhase.FirstActivatedIdle,StartupRasterStatus.Capture),"one sample after real first activation and rendered content, either order");
            Check(probe.BeforeHome(true),"initial first routed Home claims before");
            Check(!probe.BeforeHome(true),"duplicate Home cannot claim another sample");
            probe.AfterHome();probe.AfterHome();Drain();probe.Close();
            Check(receipts.Count==5&&receipts[3]==(StartupRasterPhase.HomeBefore,StartupRasterStatus.Capture)&&receipts[4]==(StartupRasterPhase.HomeAfterIdle,StartupRasterStatus.Capture),
                "one before and one idle after same Home; close does not add samples");
        }
        receipts.Clear();
        var cancel=New();cancel.Activate();cancel.ContentRendered();
        _=dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(()=>cancel.Interrupt(StartupRasterStatus.UserInput)));
        Drain();
        Check(receipts[^1]==(StartupRasterPhase.FirstActivatedIdle,StartupRasterStatus.UserInput),"user input wins over pending initial sample");
        Check(cancel.BeforeHome(true),"initial idle cancellation does not prevent actual Home before");
        cancel.AfterHome();cancel.Interrupt(StartupRasterStatus.Deactivated);Drain();
        Check(receipts[^1]==(StartupRasterPhase.HomeAfterIdle,StartupRasterStatus.Deactivated),"deactivation cancels pending post-Home sample");
        cancel.Close();

        receipts.Clear();cancel=New();cancel.ContentRendered();cancel.Activate();cancel.Close();Drain();
        Check(receipts.Count==5&&receipts.Count(x=>x.Status==StartupRasterStatus.Capture)==0&&
            receipts.Count(x=>x.Status==StartupRasterStatus.Closed)==3,"closure cancels pending initial and records unavailable before/after");
        receipts.Clear();cancel=New();cancel.Activate();cancel.ContentRendered();Drain();
        Check(!cancel.BeforeHome(false)&&receipts[^2]==(StartupRasterPhase.HomeBefore,StartupRasterStatus.InitialHomeChanged)&&
            receipts[^1]==(StartupRasterPhase.HomeAfterIdle,StartupRasterStatus.InitialHomeChanged),"noninitial Home refuses both samples");
        cancel.AfterHome();Drain();cancel.Close();
        Check(receipts.Count==5,"no later sample after noninitial Home refusal");

        string scratch=Path.Combine(Path.GetTempPath(),"deviant-raster-check-"+Guid.NewGuid().ToString("N"));
        try
        {
            var log=new LocalDiagnosticLog(scratch,"synthetic-raster-test",maximumFileBytes:16384);
            try
            {
                using(var probe=new StartupRetainedRasterDiagnostic(log,dispatcher,phase=>
                    phase==StartupRasterPhase.HomeBefore?throw new InvalidDataException("PRIVATE_SENTINEL"): "status=RetainedRaster;sampled=1;"+nonflat.Value.NumericSummary()))
                {
                    probe.Schedule.Activate();probe.Schedule.ContentRendered();Drain();
                    probe.Schedule.BeforeHome(true);probe.Schedule.AfterHome();Drain();
                }
                log.FlushAsync().GetAwaiter().GetResult();
                Check(log.DroppedRecords==0&&log.LastWriteError is null,"aggregate-only local diagnostic flushed");
            }
            finally{log.DisposeAsync().AsTask().GetAwaiter().GetResult();}
            string path=Path.Combine(scratch,"diagnostics-0.jsonl");
            var lines=File.ReadAllLines(path);
            var records=lines.Select(x=>JsonSerializer.Deserialize<WorkflowDiagnosticEvent>(x)!).ToArray();
            Check(records.Length==7&&records.Select(r=>r.OperationId).Distinct().Count()==1&&
                records.Count(r=>r.State=="Progress"&&r.Unit?.Contains("sampled=1")==true)==2&&
                records.Any(r=>r.State=="Progress"&&r.Unit=="status=RasterUnavailable;sampled=0"),"bounded timestamped operation and explicit unavailable status");
            Check(!lines.Any(x=>x.Contains("PRIVATE_SENTINEL"))&&records.All(r=>r.AssetKey is null&&r.MaterialKey is null&&r.Exception is null),
                "raw pixels, private exception strings and asset keys not recorded");
            File.Delete(path);
        }
        finally{if(Directory.Exists(scratch)&&!Directory.EnumerateFileSystemEntries(scratch).Any())Directory.Delete(scratch);}
    }
}