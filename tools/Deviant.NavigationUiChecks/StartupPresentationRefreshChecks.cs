using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Desktop;

internal static class StartupPresentationRefreshChecks
{
    internal static void Run()
    {
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine("PASS startup refresh: " + label);
        }
        var dispatcher=Dispatcher.CurrentDispatcher;
        void Drain()
        {
            var frame=new DispatcherFrame();
            _=dispatcher.BeginInvoke(DispatcherPriority.SystemIdle,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);
        }

        Check(!StartupPresentationRefresh.IsRequested([]),"off by default");
        Check(!StartupPresentationRefresh.IsRequested(["--diagnose-startup-presentation","--refresh-startup-presentation=1","--Refresh-Startup-Presentation"]),"diagnostic mode and nonexact flags do not enable redraw");
        Check(StartupPresentationRefresh.IsRequested(["other","--refresh-startup-presentation"]),"explicit opt-in");

        bool stillHome=true;
        int redraws=0;
        var results=new List<StartupPresentationPhase>();
        StartupPresentationRefresh New(Func<bool>? request=null) =>
            new(dispatcher,()=>stillHome,request??(()=>{redraws++;return true;}),results.Add);
        var probe=New();
        probe.AfterFirstContentRendered();
        probe.AfterFirstContentRendered();
        Check(redraws==0&&results.Count==0,"render callback only schedules, does not repaint synchronously");
        Drain();
        probe.AfterFirstContentRendered();probe.Cancel();Drain();
        Check(redraws==1&&results.SequenceEqual(new[]{StartupPresentationPhase.RefreshRequested}),"one request and one receipt despite duplicate lifecycle events");

        results.Clear();
        probe=New();
        probe.Cancel();probe.AfterFirstContentRendered();Drain();
        Check(redraws==1&&results.SequenceEqual(new[]{StartupPresentationPhase.RefreshSkipped}),"closing or input before first content skips permanently");
        results.Clear();
        probe=New();
        probe.AfterFirstContentRendered();
        _=dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(probe.Cancel));
        Drain();
        Check(redraws==1&&results.SequenceEqual(new[]{StartupPresentationPhase.RefreshSkipped}),"queued user input wins over context idle redraw");

        results.Clear();
        probe=New();probe.AfterFirstContentRendered();stillHome=false;Drain();
        Check(redraws==1&&results.SequenceEqual(new[]{StartupPresentationPhase.RefreshSkipped}),"navigation or invalid initial Home at idle skips");
        stillHome=true; results.Clear();
        probe=New(()=>false);probe.AfterFirstContentRendered();Drain();
        Check(results.SequenceEqual(new[]{StartupPresentationPhase.RefreshUnavailable}),"native refusal is not a successful request");
        results.Clear();
        probe=New(()=>throw new InvalidOperationException("synthetic unavailable"));probe.AfterFirstContentRendered();Drain();
        Check(results.SequenceEqual(new[]{StartupPresentationPhase.RefreshUnavailable}),"redraw error is contained and reported unavailable");

        var home=new Grid();
        var unshown=new Window {Content=home};
        Check(!StartupPresentationRefresh.TryRequestWindowRedraw(unshown,home)&&!unshown.IsVisible,"unshown window refused without creating or activating an HWND");
    }
}