using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Deviant.Assets;

namespace Deviant.Desktop;

internal enum StartupRasterPhase { Activated, ContentRendered, FirstActivatedIdle, HomeBefore, HomeAfterIdle }
internal enum StartupRasterStatus { Capture, Observed, UserInput, Deactivated, InitialHomeChanged, Closed, DispatcherUnavailable }

/// <summary>One-shot scheduler; an offscreen retained-raster probe is not screen capture or presentation proof.</summary>
internal sealed class StartupRasterSchedule(Dispatcher dispatcher,Action<StartupRasterPhase,StartupRasterStatus> receipt)
{
    private bool activated,rendered,initialDone,homeClaimed,afterDone,disposed;
    private DispatcherOperation? initialPending,afterPending;

    internal void Activate()
    {
        if(disposed||activated)return;
        activated=true;receipt(StartupRasterPhase.Activated,StartupRasterStatus.Observed);TryInitial();
    }
    internal void ContentRendered()
    {
        if(disposed||rendered)return;
        rendered=true;receipt(StartupRasterPhase.ContentRendered,StartupRasterStatus.Observed);TryInitial();
    }
    private void TryInitial()
    {
        if(!activated||!rendered||initialDone||initialPending is not null)return;
        if(dispatcher.HasShutdownStarted||dispatcher.HasShutdownFinished){FinishInitial(StartupRasterStatus.DispatcherUnavailable);return;}
        try{initialPending=dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,new Action(()=>FinishInitial(StartupRasterStatus.Capture)));}
        catch(InvalidOperationException){FinishInitial(StartupRasterStatus.DispatcherUnavailable);}
    }
    private void FinishInitial(StartupRasterStatus status)
    {
        if(initialDone)return;
        initialDone=true;
        if(status!=StartupRasterStatus.Capture)initialPending?.Abort();
        initialPending=null;receipt(StartupRasterPhase.FirstActivatedIdle,status);
    }
    private void FinishAfter(StartupRasterStatus status)
    {
        if(afterDone)return;
        afterDone=true;
        if(status!=StartupRasterStatus.Capture)afterPending?.Abort();
        afterPending=null;receipt(StartupRasterPhase.HomeAfterIdle,status);
    }
    internal void Interrupt(StartupRasterStatus status)
    {
        if(disposed)return;
        FinishInitial(status);
        if(afterPending is not null)FinishAfter(status);
    }
    internal bool BeforeHome(bool initialHome)
    {
        if(disposed||homeClaimed)return false;
        homeClaimed=true;
        FinishInitial(StartupRasterStatus.UserInput);
        receipt(StartupRasterPhase.HomeBefore,initialHome?StartupRasterStatus.Capture:StartupRasterStatus.InitialHomeChanged);
        if(!initialHome){FinishAfter(StartupRasterStatus.InitialHomeChanged);return false;}
        return true;
    }
    internal void AfterHome()
    {
        if(disposed||!homeClaimed||afterDone||afterPending is not null)return;
        if(dispatcher.HasShutdownStarted||dispatcher.HasShutdownFinished){FinishAfter(StartupRasterStatus.DispatcherUnavailable);return;}
        try{afterPending=dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,new Action(()=>FinishAfter(StartupRasterStatus.Capture)));}
        catch(InvalidOperationException){FinishAfter(StartupRasterStatus.DispatcherUnavailable);}
    }
    internal void Close()
    {
        if(disposed)return;
        disposed=true;FinishInitial(StartupRasterStatus.Closed);
        if(!homeClaimed){homeClaimed=true;receipt(StartupRasterPhase.HomeBefore,StartupRasterStatus.Closed);}
        FinishAfter(StartupRasterStatus.Closed);
    }
}

/// <summary>Fixed-size numeric aggregate of the application's retained visual. Raw raster never leaves this call.</summary>
internal readonly record struct StartupRasterFingerprint(int Nontransparent,int Opaque,int MinLuma,int MaxLuma,double MeanLuma,double Variance,int ColorBuckets)
{
    internal const int Width=160,Height=90,PixelCount=Width*Height;
    internal static StartupRasterFingerprint? Capture(FrameworkElement visual)
    {
        if(!visual.IsMeasureValid||!visual.IsArrangeValid||!double.IsFinite(visual.ActualWidth)||!double.IsFinite(visual.ActualHeight)||
            visual.ActualWidth<=0||visual.ActualHeight<=0)return null;
        var bounds=new Rect(0,0,Width,Height);
        var drawing=new DrawingVisual();
        using(var dc=drawing.RenderOpen())
        {
            var brush=new VisualBrush(visual){AutoLayoutContent=false,ViewboxUnits=BrushMappingMode.Absolute,
                Viewbox=new Rect(0,0,visual.ActualWidth,visual.ActualHeight),Stretch=Stretch.Fill};
            dc.DrawRectangle(brush,null,bounds);
        }
        var bitmap=new RenderTargetBitmap(Width,Height,96,96,PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        byte[] raster=new byte[PixelCount*4];
        try
        {
            bitmap.CopyPixels(raster,Width*4,0);
            int count=0,opaque=0,min=255,max=0;long sum=0,squares=0;ulong buckets=0;
            for(int i=0;i<raster.Length;i+=4)
            {
                int a=raster[i+3];if(a==0)continue;count++;if(a==255)opaque++;
                int b=raster[i],g=raster[i+1],r=raster[i+2],luma=(54*r+183*g+19*b)>>8;
                min=Math.Min(min,luma);max=Math.Max(max,luma);sum+=luma;squares+=(long)luma*luma;
                buckets|=1UL<<(((r>>6)*16)+((g>>6)*4)+(b>>6));
            }
            double mean=count==0?0:(double)sum/count;
            return new(count,opaque,count==0?0:min,max,mean,count==0?0:Math.Max(0,(double)squares/count-mean*mean),BitOperations.PopCount(buckets));
        }
        finally{Array.Clear(raster);}
    }
    internal string NumericSummary()=>FormattableString.Invariant($"pixels={PixelCount};nontransparent={Nontransparent};opaque={Opaque};minLuma={MinLuma};maxLuma={MaxLuma};meanLuma={MeanLuma:0.###};variance={Variance:0.###};colorBuckets={ColorBuckets}");
}

internal sealed class StartupRetainedRasterDiagnostic : IDisposable
{
    private readonly WorkflowDiagnosticOperation operation;
    internal StartupRasterSchedule Schedule {get;}
    internal static bool IsRequested(IEnumerable<string> args)=>args.Contains("--diagnose-startup-retained-raster",StringComparer.Ordinal);
    internal StartupRetainedRasterDiagnostic(LocalDiagnosticLog log,Dispatcher dispatcher,Func<StartupRasterPhase,string> capture)
    {
        operation=log.Begin("Application.StartupRetainedRaster");
        Schedule=new(dispatcher,(phase,status)=>
        {
            string data;
            try{data=status==StartupRasterStatus.Capture?capture(phase):$"status={status};sampled=0";}
            catch(Exception){data="status=RasterUnavailable;sampled=0";}
            operation.Progress(phase.ToString(),unit:data);
        });
    }
    public void Dispose(){Schedule.Close();operation.Complete();operation.Dispose();}
}

public partial class AudioWindow
{
    private StartupRetainedRasterDiagnostic? startupRaster;
    private long rasterInitialGeneration,rasterAfterGeneration;
    internal void ArmStartupRetainedRaster(LocalDiagnosticLog log)
    {
        if(startupRaster is not null)return;
        rasterInitialGeneration=navigationGeneration;
        startupRaster=new(log,Dispatcher,CaptureStartupRaster);
        Activated+=RasterActivated;ContentRendered+=RasterContentRendered;Deactivated+=RasterDeactivated;
        Closing+=RasterClosing;Closed+=RasterClosed;Unloaded+=RasterUnloaded;
        PreviewMouseDown+=RasterMouse;PreviewKeyDown+=RasterKey;PreviewTouchDown+=RasterTouch;PreviewStylusDown+=RasterStylus;
    }
    private bool RasterHome(long generation)=>navigationGeneration==generation&&currentView=="home"&&!closingInProgress&&session is null&&!indexOpeningActive&&workspaceTransitionDepth==0&&
        ReferenceEquals(WorkspaceTabs.SelectedItem,LibraryTab)&&ReferenceEquals(WorkspaceTabs.SelectedContent,LibraryTab.Content)&&
        HomeHost.IsVisible&&HomeHost.IsLoaded&&IsVisible&&IsLoaded&&WindowState!=WindowState.Minimized;
    private string CaptureStartupRaster(StartupRasterPhase phase)
    {
        long generation=phase==StartupRasterPhase.HomeAfterIdle?rasterAfterGeneration:rasterInitialGeneration;
        if(!RasterHome(generation)||!IsActive||Content is not FrameworkElement root||
            PresentationSource.FromVisual(root) is not HwndSource source||
            !ReferenceEquals(PresentationSource.FromVisual(HomeHost),source)||source.Handle==IntPtr.Zero||
            source.Handle!=new WindowInteropHelper(this).Handle)return "status=InitialHomeChangedOrDisconnected;sampled=0";
        var raster=StartupRasterFingerprint.Capture(root);
        if(raster is null)return "status=RasterUnavailable;sampled=0";
        return $"status=RetainedRaster;sampled=1;active={(IsActive?1:0)};foreground={(GetForegroundWindow()==source.Handle?1:0)};tier={RenderCapability.Tier>>16};"+raster.Value.NumericSummary();
    }
    // Only the actual routed Home button handler can claim this sample, never internal Home navigation.
    private bool RecordStartupRasterHomeBefore(object sender,RoutedEventArgs e)=>startupRaster is {} probe&&
        sender is Button&&e.RoutedEvent==Button.ClickEvent&&probe.Schedule.BeforeHome(RasterHome(rasterInitialGeneration));
    private void RecordStartupRasterHomeAfter()
    {rasterAfterGeneration=navigationGeneration;startupRaster?.Schedule.AfterHome();}
    private void RasterActivated(object? sender,EventArgs e)=>startupRaster?.Schedule.Activate();
    private void RasterContentRendered(object? sender,EventArgs e)=>startupRaster?.Schedule.ContentRendered();
    private void RasterDeactivated(object? sender,EventArgs e)=>startupRaster?.Schedule.Interrupt(StartupRasterStatus.Deactivated);
    private void RasterMouse(object sender,MouseButtonEventArgs e)=>startupRaster?.Schedule.Interrupt(StartupRasterStatus.UserInput);
    private void RasterKey(object sender,KeyEventArgs e)=>startupRaster?.Schedule.Interrupt(StartupRasterStatus.UserInput);
    private void RasterTouch(object? sender,TouchEventArgs e)=>startupRaster?.Schedule.Interrupt(StartupRasterStatus.UserInput);
    private void RasterStylus(object sender,StylusDownEventArgs e)=>startupRaster?.Schedule.Interrupt(StartupRasterStatus.UserInput);
    private void RasterClosing(object? sender,CancelEventArgs e)=>StopStartupRaster();
    private void RasterClosed(object? sender,EventArgs e)=>StopStartupRaster();
    private void RasterUnloaded(object sender,RoutedEventArgs e)=>StopStartupRaster();
    private void StopStartupRaster()
    {
        Activated-=RasterActivated;ContentRendered-=RasterContentRendered;Deactivated-=RasterDeactivated;
        Closing-=RasterClosing;Closed-=RasterClosed;Unloaded-=RasterUnloaded;
        PreviewMouseDown-=RasterMouse;PreviewKeyDown-=RasterKey;PreviewTouchDown-=RasterTouch;PreviewStylusDown-=RasterStylus;
        startupRaster?.Dispose();startupRaster=null;
    }
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}