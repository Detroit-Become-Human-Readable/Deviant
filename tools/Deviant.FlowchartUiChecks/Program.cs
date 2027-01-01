using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deviant.Desktop;
using Deviant.Catalog;
using Deviant.Formats.Audio;
using Deviant.Formats.Audio.Model;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

internal static class Program
{
    private const string Origin = "https://deviant-flowchart.invalid";
    private const string Session = "synthetic-chapter";
    private const string First = "event-a";
    private const string Second = "event-b";
    private static readonly HashSet<string> Ids = [First, Second];
    private static readonly Dictionary<string, string> Resources = new()
    {
        ["/"] = "text/html; charset=utf-8", ["/index.html"] = "text/html; charset=utf-8",
        ["/flowchart.js"] = "text/javascript; charset=utf-8", ["/flowchart.css"] = "text/css; charset=utf-8"
    };

    [STAThread]
    private static int Main(string[] args)
    {
        if(args is ["--pinned-handlers",var handlerApp,var handlerDirectory])
            return PinnedEvidenceInspectorChecks.RunHandlers(handlerApp,handlerDirectory);
        if(args is ["--evidence-inspector",var desktop])return EvidenceInspectorChecks.Run(desktop);
        if(args is ["--pinned-evidence-inspector",var appPath,var directory])
            return PinnedEvidenceInspectorChecks.Run(appPath,directory);
        if(args is ["--pinned-related-inspector",var relatedApp,var relatedDirectory])
            return PinnedEvidenceInspectorChecks.Run(relatedApp,relatedDirectory,related:true);
        if(args is ["--pinned-message-inspector",var messageApp,var messageDirectory])
            return PinnedEvidenceInspectorChecks.Run(messageApp,messageDirectory,messages:true);
        if(args is ["--actual-sound",var index,var tools])
        {
            CheckActualSoundAsync(index,tools).GetAwaiter().GetResult();
            return 0;
        }
        if(args is ["--sound"]) { CheckSoundAsync().GetAwaiter().GetResult();return 0; }
        if(args.Length==2&&args[0]=="--actual-layout")return ProductionProjectionChecks.RunActualLayoutChecksAsync(args[1]).GetAwaiter().GetResult();
        if(args.Length==1&&args[0]=="--layout")return ProductionProjectionChecks.RunNativeLayoutChecks();
        if(args.Length==1&&args[0]=="--labels")return ProductionProjectionChecks.RunLabelPolicyChecks();
        if(args.Length==1&&args[0]=="--selected-preview")return ProductionProjectionChecks.RunSelectedPreviewChecksAsync().GetAwaiter().GetResult();
        if(args.Length==2&&args[0]=="--actual-projection")return ProductionProjectionChecks.RunAsync(args[1]).GetAwaiter().GetResult();
        bool actualVisual=args.Length==4&&args[0]=="--actual-visual";
        bool nested=args is ["--nested",_] or ["--pinned-nested",_,_];
        if(!actualVisual&&!nested&&(args.Length != 1 || !Path.IsPathFullyQualified(args[0])))return 2;
        string profile=nested?args[^1]:actualVisual?args[2]:args[0];if(!Path.IsPathFullyQualified(profile))return 2;
        ActualVisualFixture? actual=actualVisual?ProductionProjectionChecks.LoadActualVisualAsync(args[1],args[3]).GetAwaiter().GetResult():null;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            int result;
            try { await RunAsync(Path.GetFullPath(profile),actual,nested,nested&&args.Length==3?args[1]:null); result = 0; }
            catch (Exception error) { Console.Error.WriteLine(error); result = 1; }
            app.Shutdown(result);
        };
        return app.Run();
    }

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private sealed class SilentOutput : FlowchartAudio.IOutput
    {
        public int Starts, Disposals;
        public void Start()=>Starts++;
        public void Dispose()=>Disposals++;
    }

    // Match ChartOutput's actual SampleToWaveProvider boundary, without a device.
    private sealed class SampleSource(FlowchartAudio.Mix mix) : NAudio.Wave.ISampleProvider
    {
        public NAudio.Wave.WaveFormat WaveFormat {get;}=NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(32000,2);
        public int Read(float[] buffer,int offset,int count)=>mix.Read(buffer,offset,count);
    }

    private static void CheckOutputBuffers()
    {
        const int frames=320, blocks=100, bytes=frames*8;
        using var mix=new FlowchartAudio.Mix();
        var provider=new NAudio.Wave.SampleProviders.SampleToWaveProvider(new SampleSource(mix));
        var tone=new float[frames*2*blocks];
        for(int i=0;i<tone.Length/2;i++)
        {
            tone[2*i]=(float)(.025*Math.Sin(2*Math.PI*500*i/32000));
            tone[2*i+1]=(float)(.02*Math.Sin(2*Math.PI*800*i/32000));
        }
        mix.Add(FlowchartAudio.Cue.Scroll,tone);
        mix.SetVolume(1);
        mix.Pan(FlowchartAudio.Cue.Scroll);
        var reused=new byte[bytes+16];
        double peak=0,error=0;
        for(int i=0;i<blocks;i++)
        {
            if(provider.Read(reused,0,bytes)!=bytes)throw new InvalidDataException();
            for(int j=0;j<frames*2;j++)
            {
                float v=BitConverter.ToSingle(reused,j*4);
                peak=Math.Max(peak,Math.Abs(v));
                error=Math.Max(error,Math.Abs(v-tone[i*frames*2+j]));
            }
        }
        Check(error==0 && peak<.026,$"NAudio reused stereo tone buffer peak={peak:F6}, max sample error={error:F6}");
        provider.Read(reused,0,bytes);
        Check(reused.All(x=>x==0),"natural end clears the reused device buffer");
        Array.Fill(reused,(byte)0x55);
        mix.Silence();
        provider.Read(reused,8,bytes);
        Check(reused.Take(8).Concat(reused.TakeLast(8)).All(x=>x==0x55) &&
            reused.Skip(8).Take(bytes).All(x=>x==0),"nonzero-offset silence clears exactly the requested bytes");
        foreach(float invalid in new[]{float.NaN,float.PositiveInfinity,-1.01f})
        {
            using var bad=new FlowchartAudio.Mix();
            bad.Add(FlowchartAudio.Cue.Scroll,[.01f,invalid,.02f,.03f]);
            bad.SetVolume(1);
            bad.Pan(FlowchartAudio.Cue.Scroll);
            var sink=new NAudio.Wave.SampleProviders.SampleToWaveProvider(new SampleSource(bad));
            sink.Read(reused,0,bytes);
            Check(reused.Take(bytes).All(x=>x==0),"invalid samples silence the block: "+invalid);
        }
    }

    // Explicit opt-in only. One pinned index pass, one package, five selected
    // embedded occurrences. No application, audio endpoint, or export path.
    private static async Task CheckActualSoundAsync(string index,string tools)
    {
        const string expected="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
        if(!Path.IsPathFullyQualified(index)||!Path.IsPathFullyQualified(tools)||
           !Path.GetFileName(index).Equals("BigFile_PC.idx",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Supply the absolute retail index and local tools directory.");
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var token=limit.Token;
        var paths=Deviant.Audio.AudioToolPaths.Discover(configuredDirectory:tools);
        Check(paths.VgmstreamCli!=null && Path.GetFullPath(paths.VgmstreamCli).StartsWith(
            Path.TrimEndingDirectorySeparator(tools)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local decoder available");
        var revisions=new Deviant.Core.FileRevisionProvider();
        using var pinned=Deviant.Core.SourceIdentity.OpenPinned(index);
        var stamp=revisions.Capture(pinned,index);
        Check(stamp is {Reliable:true,Length:10465049},"reliable index stamp and expected extent");
        var bytes=new byte[stamp.Length];
        await Deviant.Archives.ArchiveReader.ReadExactlyAsync(pinned,bytes,0,token);
        Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(expected,StringComparison.OrdinalIgnoreCase),
            "single-pass pinned retail index");
        var records=new Deviant.Core.ResourceRecord[373748];
        for(int i=0;i<records.Length;i++)
            records[i]=Deviant.Core.IndexLayout.ReadRecord(bytes.AsSpan(105+28*i,28),i,"BigFile_PC");
        string path=Path.ChangeExtension(index,".dat");
        using var held=Deviant.Core.SourceIdentity.OpenPinned(path);
        var dat=revisions.Capture(held,path);
        Check(dat.Reliable && records[1321].Offset+records[1321].StoredSize<=dat.Length,"reliable pinned menu volume");
        Deviant.Core.VolumeSource[] volumes=[new(0,"BigFile_PC.dat",path,dat)];
        var source=new Deviant.Core.ArchiveSnapshot(index,expected,18,
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(24)),bytes[28..101],
            (uint)records.Length,records,volumes,stamp,Deviant.Core.SourceIdentity.PhysicalStamp(volumes),[]);
        var budget=new Deviant.Browser.AssetMemoryBudget(64L*1024*1024);
        using(var mix=await FlowchartAudioSource.PrepareAsync(source,budget,paths,true,token))
        {
            Check(mix.Clips.Count==5 && mix.Clips.Select(x=>x.Cue).Distinct().Count()==5,
                "prepared five verified cues: "+string.Join(", ",mix.Clips.Select(x=>$"{x.Cue}={x.Media}")));
            Check(budget.UsedBytes is >0 and <=5171200,$"retained PCM {budget.UsedBytes} B, peak reservations {budget.PeakBytes} B");
            mix.SetVolume(.75f);
            var provider=new NAudio.Wave.SampleProviders.SampleToWaveProvider(new SampleSource(mix));
            const int samples=1280*2; // 40 ms stereo, as requested by ChartOutput
            var reused=new byte[samples*sizeof(float)];
            void Inspect(string cue,Action begin,int blocks)
            {
                // Compare a clean float destination against the actual reused
                // NAudio byte buffer, including the natural tail of each cue.
                var reference=new float[blocks*samples];
                mix.Silence();begin();
                for(int i=0;i<blocks;i++)mix.Read(reference,i*samples,samples);
                mix.Silence();begin();
                double peak=0,squares=0,error=0;
                Array.Fill(reused,(byte)0x55);
                for(int i=0;i<blocks;i++)
                {
                    if(provider.Read(reused,0,reused.Length)!=reused.Length)throw new InvalidDataException();
                    for(int j=0;j<samples;j++)
                    {
                        double sample=BitConverter.ToSingle(reused,j*sizeof(float));
                        if(!double.IsFinite(sample))throw new InvalidDataException("Invalid PCM sample");
                        peak=Math.Max(peak,Math.Abs(sample));
                        error=Math.Max(error,Math.Abs(sample-reference[i*samples+j]));
                        squares+=sample*sample;
                    }
                }
                Check(error==0 && peak>0 && peak<1 && reused.All(b=>b==0),
                    $"{cue} PCM peak={peak:F8} RMS={Math.Sqrt(squares/reference.Length):F8} max error={error:F8}, silent tail");
            }
            Inspect("opening",mix.Open,176);
            Inspect("scroll",()=>mix.Pan(FlowchartAudio.Cue.Scroll),276);
            Inspect("release",()=>mix.Pan(FlowchartAudio.Cue.Release),51);
            mix.Open();mix.Pan(FlowchartAudio.Cue.Scroll);
            provider.Read(reused,0,reused.Length);
            mix.Silence();provider.Read(reused,0,reused.Length);
            Check(reused.All(x=>x==0),"silence clears all voices in a previously active NAudio buffer");
        }
        Check(budget.UsedBytes==0,"retirement returned all reserved bytes");
        Deviant.Core.SourceIdentity.EnsureUnchanged(revisions,pinned,index,stamp);
        Deviant.Core.SourceIdentity.EnsureUnchanged(revisions,held,path,dat);
    }

    private static async Task CheckSoundAsync()
    {
        CheckOutputBuffers();
        var dir=Directory.CreateTempSubdirectory("Deviant-SoundFixture-");
        var cachePath=Path.Combine(dir.FullName,"cache");
        try
        {
            using(var settings=new CacheManager(dir.FullName,new CacheSettings(cachePath){AssetMemoryMiB=512}))
            {
                Check(settings.FlowchartSounds,"chart sounds default to enabled");
                await settings.SetFlowchartSoundsAsync(false);
            }
            using var reopened=new CacheManager(dir.FullName);
            Check(!reopened.FlowchartSounds,"mute survives a settings reload");
        }
        finally
        {
            File.Delete(Path.Combine(dir.FullName,"cache.json"));
            if(Directory.Exists(cachePath))Directory.Delete(cachePath);
            dir.Delete();
        }
        var scroll=FlowchartAudioSource.Select(false,0).First();
        var bank=new BankInfo{Id=1071384758,Name="BNK_MENU",Version=120,MetadataReadCoverageComplete=true,
            Slice=new("fixture",91365490,3179983),
            MetadataReadDigests=[
                new(new("fixture",94539716,5757),"be22e47dfe0916753941b777235992755d5f69566642dd567dcbc96b7a40bcf8","HIRC"),
                new(new("fixture",91365538,504),"8df5b79e1ab7e1038972862ba38a087ebefd40bfed56105e8817c99a2f0375a6","DIDX")]};
        bank.Objects.Add(scroll.Sound,new BankObject{Type=2,Id=scroll.Sound,Sources=[new(scroll.Media,0,214548,0,0x40001)]});
        var media=new MediaEntry{Id=scroll.Media,Slice=new("fixture",92975586,214548),Channels=2,SampleRate=32000,
            State=Deviant.Formats.Audio.Model.MediaState.CompleteEmbedded,Completeness=MediaCompleteness.Complete,ContainerValidity=ContainerValidity.Valid,
            Availability=SourceAvailability.Available};
        var selected=new SelectedAudioMediaResult(media,bank,SelectedAudioClassificationScope.EmbeddedBank);
        FlowchartAudioSource.Validate(selected,scroll);
        bool Rejected()
        {
            try { FlowchartAudioSource.Validate(selected,scroll);return false; }
            catch(InvalidDataException){return true;}
        }
        media.Category="Music";
        Check(Rejected(),"reject music");
        media.Category="Sound";
        bank.MetadataReadDigests[1]=bank.MetadataReadDigests[1] with {Sha256="stale"};
        Check(Rejected(),"reject mismatched bank metadata before decoding");
        static float Sample(FlowchartAudio.Mix mix)
        {
            float[] samples=new float[2];
            mix.Read(samples,0,2);
            return samples[0];
        }
        static FlowchartAudio.Mix MakeMix()
        {
            var mix=new FlowchartAudio.Mix();
            foreach(var cue in Enum.GetValues<FlowchartAudio.Cue>())
                mix.Add(cue,Enumerable.Repeat((1<<(int)cue)/32f,FlowchartAudio.Mix.LoadingSamples+8).ToArray());
            return mix;
        }
        var variants=Enumerable.Range(0,3).Select(i=>FlowchartAudioSource.Select(true,i).ToArray()).ToArray();
        Check(variants.All(v=>v.Length==5 && v[0].Media==770749751 && v[1].Media==79636203 &&
            v[3].Media==560968513 && v[4].Media==909416868) &&
            variants.Select(v=>v[2].Media).SequenceEqual(new uint[]{531882782,283176780,672452171}),
            "opening direct + load + exactly one playlist child, separate drag and release");
        Check(FlowchartAudioSource.Select(false,0).Count()==2,"unmute omits the opening");
        var output=new SilentOutput();
        var mix=MakeMix();
        using var audio=new FlowchartAudio("A",.5f,true,(_,_)=>Task.FromResult(mix),_=>output,e=>throw e);
        await audio.Preparation;
        Check(output.Starts==1 && Sample(mix)==3.5f/32,"opening voices share a start and respect volume");
        int tail=FlowchartAudio.Mix.LoadingSamples-2;
        mix.Read(new float[tail],0,tail);
        Check(Sample(mix)==.5f/32,"loading stop preserves the direct voice");
        mix.Read(new float[8],0,8);
        audio.Signal("old","panStart");audio.Signal("A","panEnd");
        Check(Sample(mix)==0,"stale start and unmatched release stay silent");
        audio.Signal("A","panStart");audio.Signal("A","panStart");
        Check(Sample(mix)==4f/32,"scroll starts without release");
        audio.Signal("A","panEnd");
        Check(Sample(mix)==8f/32,"release replaces scroll");
        audio.Signal("A","panStart");audio.Signal("A","panCancel");audio.Signal("A","panEnd");
        Check(Sample(mix)==0,"canceled drag has no tail");
        audio.Signal("A","panStart");audio.SetVolume(0);
        Check(Sample(mix)==0,"zero volume silences the active voice");
        audio.SetVolume(1);audio.Dispose();audio.Signal("A","panStart");
        Check(Sample(mix)==0 && output.Disposals==1,"retirement silences and releases the output once");
        var pending=new TaskCompletionSource<FlowchartAudio.Mix>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale=new SilentOutput();
        var late=new FlowchartAudio("B",1,true,(_,_)=>pending.Task,_=>stale,e=>throw e);
        var budget=new Deviant.Browser.AssetMemoryBudget();
        var lateMix=new FlowchartAudio.Mix();
        lateMix.Allocate(FlowchartAudio.Cue.Scroll,2048,budget);
        Check(budget.UsedBytes==8192,"retained PCM is charged before allocation");
        late.Dispose();pending.SetResult(lateMix);await late.Preparation;
        Check(stale.Starts==0 && budget.UsedBytes==0,"late preparation cannot resurrect a retired or muted chart or retain PCM");
        var creating=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume=new ManualResetEventSlim();
        var swapping=new FlowchartAudio.Mix();
        swapping.Allocate(FlowchartAudio.Cue.Open,500,budget);
        var replaced=new FlowchartAudio("replaced",1,true,(_,_)=>Task.FromResult(swapping),
            _=>{creating.SetResult();if(!resume.Wait(5000))throw new TimeoutException();return stale;},e=>throw e);
        await creating.Task.WaitAsync(TimeSpan.FromSeconds(5));
        replaced.Dispose();resume.Set();await replaced.Preparation;
        Check(stale.Starts==0 && stale.Disposals==1 && budget.UsedBytes==0,
            "replacement during output initialization disposes the stale device and PCM before playback");
        var loading=new TaskCompletionSource<FlowchartAudio.Mix>(TaskCreationOptions.RunContinuationsAsynchronously);
        var quick=MakeMix();
        using var rapid=new FlowchartAudio("C",1,true,(_,_)=>loading.Task,_=>new SilentOutput(),e=>throw e);
        rapid.Signal("C","panStart");rapid.Signal("C","panEnd");loading.SetResult(quick);await rapid.Preparation;
        Check(Sample(quick)==0,"release before preparation drops all stale cues");
        bool failed=false;
        using var missing=new FlowchartAudio("D",1,true,(_,_)=>Task.FromException<FlowchartAudio.Mix>(new InvalidDataException()),
            _=>stale,_=>failed=true);
        await missing.Preparation;
        Check(failed && stale.Starts==0,"missing media has no substitute");
    }

    [StructLayout(LayoutKind.Sequential)] private struct HostRect {public int Left,Top,Right,Bottom;}
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd,out HostRect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref HostRect rect,uint flags);
    [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] private static extern IntPtr GetHostStyle(IntPtr hwnd,int index);
    [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW")] private static extern IntPtr SetHostStyle(IntPtr hwnd,int index,IntPtr style);
    internal static IntPtr PrepareHidden(Window window)
    {
        var handle=new WindowInteropHelper(window).EnsureHandle();
        SetHostStyle(handle,-20,new IntPtr(GetHostStyle(handle,-20).ToInt64()|0x08000080));
        RequireHidden(handle);
        return handle;
    }
    internal static void RequireHidden(IntPtr handle)
    {
        if(handle==IntPtr.Zero||GetForegroundWindow()==handle||!GetWindowRect(handle,out var rect)||
           MonitorFromRect(ref rect,0)!=IntPtr.Zero||(GetHostStyle(handle,-20).ToInt64()&0x08000000)==0)
            throw new Exception("Offscreen nonactivating test host unavailable.");
    }
    private static async Task RunAsync(string profile,ActualVisualFixture? actual=null,bool nested=false,string? menuDirectory=null)
    {
        var window = new Window { ShowActivated = false, ShowInTaskbar = false, Left = -16000, Top = -16000,
            WindowStyle = WindowStyle.ToolWindow, ResizeMode = ResizeMode.NoResize, Width = actual is null?1000:1780, Height = actual is null?640:900 };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(actual is null?245:260) });
        var canvas = new Grid();
        var surface = new WelcomeMotionSurface { ThemeBrush = Brushes.Black };
        var view = new WebView2CompositionControl { DefaultBackgroundColor = System.Drawing.Color.Transparent };
        var inspector = new TextBlock { Margin = new Thickness(12), Text = "Select an event", TextWrapping = TextWrapping.Wrap };
        canvas.Children.Add(surface); canvas.Children.Add(view);
        grid.Children.Add(canvas); Grid.SetColumn(inspector, 1); grid.Children.Add(inspector);
        window.Content = grid;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hover = new TaskCompletionSource<Rect>(TaskCreationOptions.RunContinuationsAsynchronously);
        int localRequests = 0, deniedRequests = 0, deniedFavicons = 0, rejectedMessages = 0;
        var chartSignals=new List<string>();
        string activeSession=Session;
        var allowed=Ids;
        string? selectedId = null;
        string? hoveredId = null;
        Rect hoverRect = Rect.Empty;
        var clock = new WelcomeMotionClock();
        var dark = WelcomeIndexBlend.For(WelcomeIndexPhase.Ready);
        try
        {
            IntPtr handle=IntPtr.Zero;bool activated=false;
            if(nested)
            {
                window.Activated+=(_,_)=>activated=true;
                handle=PrepareHidden(window);
            }
            window.Show();
            if(nested)RequireHidden(handle);
            await Task.Delay(100);
            surface.Render(clock, canvas.RenderSize, new Point(), Rect.Empty, 0, false, dark, 1);
            var environment = await CoreWebView2Environment.CreateAsync(null, profile,
                new CoreWebView2EnvironmentOptions("--disable-background-networking"));
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await view.EnsureCoreWebView2Async(environment, options);
            var core = view.CoreWebView2;
            var settings = core.Settings;
            settings.AreHostObjectsAllowed = false;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Origin + "/";
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, e) =>
            {
                var uri = new Uri(e.Request.Uri);
                if (uri.GetLeftPart(UriPartial.Authority) != Origin || uri.Query.Length != 0 ||
                    e.Request.Method != "GET" || !Resources.TryGetValue(uri.AbsolutePath, out string? mime))
                {
                    deniedRequests++;
                    if(e.Request.Uri==Origin+"/favicon.ico"&&e.Request.Method=="GET")deniedFavicons++;
                    e.Response = environment.CreateWebResourceResponse(Stream.Null, 403, "Denied", "Content-Type: text/plain");
                    return;
                }
                string key = uri.AbsolutePath == "/" ? "index.html" : uri.AbsolutePath[1..];
                var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("Flowchart." + key);
                if (input is null) throw new InvalidOperationException("Missing embedded " + key);
                localRequests++;
                e.Response = environment.CreateWebResourceResponse(input, 200, "OK",
                    "Content-Type: " + mime + "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
            };
            core.WebMessageReceived += (_, e) =>
            {
                if (e.Source != Origin + "/") { rejectedMessages++; return; }
                try
                {
                    if (e.WebMessageAsJson.Length > 8192) { rejectedMessages++; return; }
                    using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                    var j = doc.RootElement;
                    if (j.ValueKind != JsonValueKind.Object || !j.TryGetProperty("version", out var v) || v.GetInt32() != 1)
                    { rejectedMessages++; return; }
                    string? type = j.GetProperty("type").GetString();
                    if (type == "ready") { ready.TrySetResult(); return; }
                    if (j.GetProperty("session").GetString() != activeSession) { rejectedMessages++; return; }
                    string? id = j.GetProperty("id").GetString();
                    if (id is not null && !allowed.Contains(id)) { rejectedMessages++; return; }
                    if (type is "chartReady" or "panStart" or "panEnd" or "panCancel")
                    {
                        if(id is null)chartSignals.Add(type);else rejectedMessages++;
                    }
                    else if (type == "selection")
                    {
                        selectedId = id;
                        inspector.Text = id switch { First => "Opening event\n\nCondition: Has arrived\nVariable: Arrived = true\nLink: Next event",
                            Second => "Next event\n\nTranslation unavailable\nImage unavailable", _ => "Select an event" };
                        if (id is not null) selected.TrySetResult(id);
                    }
                    else if (type is "hover" or "selectedBounds")
                    {
                        var r = j.GetProperty("rect");
                        Rect bounds = Rect.Empty;
                        if (id is not null)
                        {
                            double x = r.GetProperty("x").GetDouble(), y = r.GetProperty("y").GetDouble(),
                                w = r.GetProperty("width").GetDouble(), h = r.GetProperty("height").GetDouble();
                            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(w) || !double.IsFinite(h) || w < 0 || h < 0 || w > 10000 || h > 10000)
                            { rejectedMessages++; return; }
                            bounds = new Rect(x, y, w, h); // CSS px == WPF DIP at default browser zoom; production checks DPI.
                            bounds.Intersect(new Rect(canvas.RenderSize));
                        }
                        if (type == "hover") { hoveredId = id; hoverRect = bounds; }
                        if (type == "hover" && !bounds.IsEmpty) hover.TrySetResult(bounds);
                        surface.Render(clock, canvas.RenderSize, new Point(), hoverRect, .05, false, dark, 1);
                    }
                    else { rejectedMessages++; Console.WriteLine("Rejected message type " + type); }
                }
                catch (Exception error) { rejectedMessages++; Console.WriteLine("Rejected message " + error.Message); }
            };
            core.Navigate(Origin + "/");
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Check(localRequests >= 3, "embedded-only page, script and stylesheet loaded");
            if(nested)
            {
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(59));
                var token=limit.Token;
                // Finish the one bounded source pass before any browser interaction.
                var choices=ProductionProjectionChecks.ChoiceFixtures(menuDirectory)
                    .Select(doc=>{token.ThrowIfCancellationRequested();return ProductionProjectionChecks.ChoiceViews(doc);}).ToArray();
                foreach(var (off,on) in choices)
                {
                    token.ThrowIfCancellationRequested();RequireHidden(handle);
                    activeSession=off.Session;allowed=off.NodeIds.ToHashSet();chartSignals.Clear();selectedId=null;
                    core.PostWebMessageAsJson(off.Json);
                    await Task.Delay(550);
                    Check(chartSignals.SequenceEqual(["chartReady"]) &&
                        await core.ExecuteScriptAsync("document.querySelectorAll('.choice-options').length")=="0","starts collapsed");
                    await CheckChoicePathsAsync(core,off,false,token);
                    allowed=on.NodeIds.ToHashSet();core.PostWebMessageAsJson(on.Json);
                    await Task.Delay(350);
                    var optionCount=on.NestedChoices.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Check(await core.ExecuteScriptAsync("document.querySelectorAll('.choice-options button').length")==optionCount,
                        $"inline option count {optionCount}");
                    await CheckChoicePathsAsync(core,on,false,token);
                    if(menuDirectory==null)
                        Check(await core.ExecuteScriptAsync("document.querySelectorAll('.choice-port[data-option-id=\"option-7\"][data-clipped=below]').length")=="2",
                            "incoming and outgoing handles are pinned for the clipped last row");
                    var child=on.NestedChoices.Last();
                    var id=JsonSerializer.Serialize(child.Id);
                    Check(await core.ExecuteScriptAsync($$"""
                        (()=>{
                          const jump=document.querySelector('[data-flow-jump]');
                          jump.value={{id}};
                          if(jump.value!=={{id}})return false;
                          jump.dispatchEvent(new Event('change',{bubbles:true}));
                          return true;
                        })()
                        """)=="true","jump includes child");
                    await Task.Delay(300);
                    Check(selectedId==child.Id&&await core.ExecuteScriptAsync("""
                        (()=>{
                          const row=document.querySelector('.choice-options button[aria-pressed=true]');
                          if(!row)return false;
                          const list=row.parentElement;
                          return row.offsetTop>=list.scrollTop && row.offsetTop+row.offsetHeight<=list.scrollTop+list.clientHeight+1;
                        })()
                        """)=="true","selected child scrolls into view and emits child ID");
                    await CheckChoicePathsAsync(core,on,false,token);
                    if(menuDirectory==null)
                        Check(await core.ExecuteScriptAsync("document.querySelectorAll('.choice-port[data-option-id=\"option-7\"][data-clipped=visible]').length===2 && document.querySelectorAll('.related-edge').length===2 && !!document.querySelector('.choice-port[data-option-id=\"option-0\"][data-clipped=above]')")=="true",
                            "selection refreshes both handles and highlights only the option's links");
                    await core.ExecuteScriptAsync("document.querySelector('.view-toggle button:last-child').click()");
                    await Task.Delay(450);
                    await CheckChoicePathsAsync(core,on,true,token);
                    Check(await core.ExecuteScriptAsync("""
                        (()=>{
                          const rects=[...document.querySelectorAll('.story-card')].map(n=>n.getBoundingClientRect());
                          return rects.length>1 && rects.every((r,i)=>rects.slice(i+1).every(s=>
                            r.right<=s.left||r.left>=s.right||r.bottom<=s.top||r.top>=s.bottom));
                        })()
                        """)=="true","compact expanded cards do not intersect");
                    var clicked=await core.ExecuteScriptAsync("""
                        (()=>{
                          const option=document.querySelector('.choice-options button');
                          option.click();return option.dataset.storyId;
                        })()
                        """);
                    await Task.Delay(120);
                    Check(selectedId==JsonSerializer.Deserialize<string>(clicked),"inline selection reaches host");
                    await core.ExecuteScriptAsync("document.querySelector('.view-toggle button:first-child').click()");
                    await Task.Delay(250);
                    allowed=off.NodeIds.ToHashSet();core.PostWebMessageAsJson(off.Json);
                    await Task.Delay(300);
                    Check(chartSignals.SequenceEqual(["chartReady"]) &&
                        await core.ExecuteScriptAsync("document.querySelectorAll('.choice-options').length")=="0",
                        "toggling and layout changes do not reopen the chart or signal panning");
                    await CheckChoicePathsAsync(core,off,false,token);
                    RequireHidden(handle);Check(!activated,"test host stayed nonactivated");
                }
                token.ThrowIfCancellationRequested();
                if(menuDirectory!=null)Console.WriteLine("Pinned input: 10,465,049 index + 2,686,249 menu bytes = 13,151,298. No localization, images or sound.");
                Check(rejectedMessages==0&&deniedRequests==deniedFavicons,
                    $"local nested view bridge, rejected messages {rejectedMessages}, denied requests {deniedRequests}, local favicons {deniedFavicons}");
                return;
            }
            if(actual is not null){await CheckActualVisualAsync(core,grid,canvas,surface,inspector,clock,actual,profile);return;}
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new { version = 1, type = "graph", session = Session,
                nodes = new object[] {
                    new { id = First, x = 20, y = 40, label = "Opening event", localized = true, kind = "Event", imageExpected = false },
                    new { id = Second, x = 290, y = 240, label = "Unresolved title", localized = false, kind = "Outcome", variant = "checkpoint", imageExpected = true }
                }, edges = new[] { new { id = "link-a", source = First, target = Second, sourceSide = "right", targetSide = "left" } } }));
            core.PostWebMessageAsJson("{\"version\":1,\"type\":\"appearance\",\"theme\":\"dark\",\"reducedMotion\":false,\"palette\":{}}");
            await Task.Delay(1000);
            var count = await core.ExecuteScriptAsync("document.querySelectorAll('.story-card').length");
            Check(count == "2", "React Flow rendered two synthetic nodes");
            Check(await core.ExecuteScriptAsync("document.querySelectorAll('.react-flow__edge').length") == "1", "authored link rendered");
            Check(chartSignals.SequenceEqual(["chartReady"]),"one chart-ready signal for rendered graph");
            Check(await core.ExecuteScriptAsync("document.querySelector('.unresolved')?.getAttribute('aria-label')") == "\"Event identifier; translation not loaded\"", "unresolved localization is explicit");
            Check(await core.ExecuteScriptAsync("document.querySelector('.missing')?.getAttribute('aria-label')") == "\"Image unavailable\"", "unresolved image is explicit");
            Check(await core.ExecuteScriptAsync("getComputedStyle(document.body).backgroundColor") == "\"rgba(0, 0, 0, 0)\"", "transparent browser CSS");
            // The toolbar is localized by the app's fixed UI labels, so prove every
            // rendered label occupies its own control in wide and wrapping viewports.
            async Task CheckToolbarAsync(string theme,bool disabled)
            {
                core.PostWebMessageAsJson(JsonSerializer.Serialize(new{version=1,type="appearance",theme,reducedMotion=true,palette=new{}}));
                foreach(double width in new[]{1000d,620d,510d})
                {
                    window.Width=width;
                    await Task.Delay(240);
                    string result=await core.ExecuteScriptAsync("""
                        (()=>{
                          const bar=document.querySelector('.graph-nav'), br=bar.getBoundingClientRect(),root=document.querySelector('.flowchart').getBoundingClientRect();
                          const buttons=[...bar.querySelectorAll('button')];
                          const fits=b=>{
                            const text=document.createRange();text.selectNodeContents(b);
                            const r=text.getBoundingClientRect(),q=b.getBoundingClientRect(),c=getComputedStyle(b);
                            return r.left>=q.left+parseFloat(c.borderLeftWidth)-.6&&r.right<=q.right-parseFloat(c.borderRightWidth)+.6&&r.top>=q.top-.5&&r.bottom<=q.bottom+.5;
                          };
                          const controls=[...bar.querySelectorAll('input,select,button')];
                          const within=controls.every(b=>{const r=b.getBoundingClientRect();return r.left>=br.left-.6&&r.right<=br.right+.6&&r.top>=br.top-.6&&r.bottom<=br.bottom+.6;});
                          let overlaps=0;
                          for(let i=0;i<controls.length;i++)for(let j=i+1;j<controls.length;j++){
                            const a=controls[i].getBoundingClientRect(),b=controls[j].getBoundingClientRect();
                            if(a.left<b.right-.6&&b.left<a.right-.6&&a.top<b.bottom-.6&&b.top<a.bottom-.6)overlaps++;
                          }
                          return {theme:document.querySelector('.flowchart').classList.contains('dark')?'dark':'light',width:root.width,inside:br.left>=root.left-.6&&br.right<=root.right+.6,within,overlaps,
                            failed:buttons.filter(b=>!fits(b)).map(b=>b.textContent),disabled:buttons.find(b=>b.textContent==='Fit selection').disabled,
                            fitWidth:buttons.find(b=>b.textContent==='Fit selection').getBoundingClientRect().width};
                        })()
                        """);
                    Console.WriteLine("TOOLBAR "+result);
                    using var data=JsonDocument.Parse(result);var r=data.RootElement;
                    Check(r.GetProperty("theme").GetString()==theme&&r.GetProperty("disabled").GetBoolean()==disabled&&r.GetProperty("inside").GetBoolean()&&
                        r.GetProperty("within").GetBoolean()&&r.GetProperty("overlaps").GetInt32()==0&&r.GetProperty("failed").GetArrayLength()==0,
                        $"{theme} toolbar wraps at requested {width:0}px, Fit selection {(disabled?"disabled":"enabled")}, every label fits");
                    if((width==1000&&theme=="dark"&&disabled)||(width==510&&theme=="light"&&!disabled))
                    {
                        var dpi=VisualTreeHelper.GetDpi(canvas);var bitmap=new RenderTargetBitmap((int)Math.Ceiling(canvas.ActualWidth*dpi.DpiScaleX),(int)Math.Ceiling(canvas.ActualHeight*dpi.DpiScaleY),dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);
                        bitmap.Render(canvas);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var output=File.Create(Path.Combine(Path.GetDirectoryName(profile)!,$"toolbar-{theme}-{width:0}px.png"));encoder.Save(output);
                    }
                }
                window.Width=1000;await Task.Delay(200);
            }
            await CheckToolbarAsync("dark",true);
            await CheckToolbarAsync("light",true);
            // Test-only synthetic DOM input; no foreground or global keyboard/mouse.
            await core.ExecuteScriptAsync("document.querySelector('[data-story-id=event-a]').click()");
            await Task.Delay(150); Console.WriteLine("SELECT diagnostic: "+selectedId+" rejected="+rejectedMessages+" selectedDOM="+await core.ExecuteScriptAsync("document.querySelectorAll(\".story-card.selected\").length"));
            Check(await selected.Task.WaitAsync(TimeSpan.FromSeconds(5)) == First && inspector.Text.Contains("Condition: Has arrived"), "selection changes native friendly inspector");
            await CheckToolbarAsync("dark",false);
            await CheckToolbarAsync("light",false);
            await core.ExecuteScriptAsync("document.querySelector('.react-flow__node').dispatchEvent(new MouseEvent('mouseover',{bubbles:true}))");
            var bounds = await hover.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(hoveredId == First && bounds.Width > 0 && selectedId == First, "hover maps to native motion surface coordinates");
            await core.ExecuteScriptAsync("document.querySelector('[data-story-id=event-b]').dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true}))");
            await Task.Delay(150);
            Check(selectedId == Second && inspector.Text.Contains("Image unavailable"), "keyboard selection reaches native inspector");
            await core.ExecuteScriptAsync("document.querySelector('[data-story-id=event-a]').click()");
            await Task.Delay(100);
            core.PostWebMessageAsJson("{\"version\":1,\"type\":\"appearance\",\"theme\":\"light\",\"reducedMotion\":true,\"palette\":{}}");
            await Task.Delay(300);
            Check(await core.ExecuteScriptAsync("document.querySelector('.flowchart.light')?.dataset.reduced") == "\"true\"", "light and reduced motion propagation");
            Check(await core.ExecuteScriptAsync("getComputedStyle(document.querySelector('.story-card')).transitionDuration") == "\"0s\"", "reduced motion disables node transition");
            await core.ExecuteScriptAsync("chrome.webview.postMessage({version:1,type:'write',id:'event-a',session:'synthetic-chapter'});chrome.webview.postMessage({version:1,type:'selection',id:'foreign',session:'synthetic-chapter'});chrome.webview.postMessage({version:1,type:'selection',id:'event-a',session:'stale'});");
            await Task.Delay(150);
            Check(rejectedMessages >= 3 && selectedId == First, "write, foreign and stale messages ignored");
            await core.ExecuteScriptAsync("window.__networkBlocked=null;fetch('https://external.invalid/never').then(()=>window.__networkBlocked=false,()=>window.__networkBlocked=true)");
            await Task.Delay(250);
            var blocked=await core.ExecuteScriptAsync("window.__networkBlocked");
            Check(blocked == "true", "external fetch blocked by policy");
            // This synthetic WebView has no native audio subscriber. Exercise actual
            // Chromium pointer events here without moving the system mouse.
            await core.ExecuteScriptAsync("document.querySelector('.graph-nav-buttons button:nth-child(2)').click()");
            await Task.Delay(300);
            await core.ExecuteScriptAsync("document.querySelector('.react-flow__controls-zoomin').click()");
            await Task.Delay(300);
            await core.ExecuteScriptAsync("document.querySelector('.view-toggle button:last-child').click()");
            await Task.Delay(500);
            Check(chartSignals.SequenceEqual(["chartReady"]),"Fit, zoom and Compact do not signal a drag or reopen");
            async Task Mouse(string type,int x,int y,bool held)
            {
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",JsonSerializer.Serialize(new{
                    type,x,y,button="left",buttons=held?1:0,clickCount=type=="mouseMoved"?0:1
                }));
                await Task.Delay(70);
            }
            Check(await core.ExecuteScriptAsync("document.elementFromPoint(55,170)?.classList.contains('react-flow__pane')")=="true",
                "drag fixture starts on empty pane");
            await Mouse("mousePressed",55,170,true);
            await Mouse("mouseReleased",55,170,false);
            Check(chartSignals.Count==1,"ordinary click stays silent");
            var minimap=await core.ExecuteScriptAsync("""
                (()=>{const r=document.querySelector('.react-flow__minimap svg').getBoundingClientRect();
                      return [Math.round(r.left+r.width/2),Math.round(r.top+r.height/2)];})()
                """);
            var point=JsonSerializer.Deserialize<int[]>(minimap)!;
            await Mouse("mousePressed",point[0],point[1],true);
            await Mouse("mouseMoved",point[0]+20,point[1]+10,true);
            await Mouse("mouseReleased",point[0]+20,point[1]+10,false);
            Check(chartSignals.Count==1,"minimap drag stays silent");
            await core.ExecuteScriptAsync("document.querySelector('.graph-nav-buttons button:nth-child(2)').click()");
            await Task.Delay(300);
            await Mouse("mousePressed",55,170,true);
            await Mouse("mouseMoved",95,190,true);
            await Mouse("mouseMoved",160,220,true);
            await Mouse("mouseReleased",160,220,false);
            await Task.Delay(200);
            Check(chartSignals.SequenceEqual(["chartReady","panStart","panEnd"]),
                "one translated pane drag emits one start and release ("+string.Join(",",chartSignals)+")");
            // Transparent CSS is not enough: require actual WPF composite to reveal the unchanged
            // background in a sufficiently large empty area. Offscreen capture can be unsupported.
            await Task.Delay(200);
            try
            {
                var dpi = VisualTreeHelper.GetDpi(canvas);
                int width = (int)Math.Ceiling(canvas.ActualWidth * dpi.DpiScaleX), height = (int)Math.Ceiling(canvas.ActualHeight * dpi.DpiScaleY);
                var back = new RenderTargetBitmap(width,height,dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);
                var composite = new RenderTargetBitmap(width,height,dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);
                back.Render(surface); composite.Render(canvas);
                byte[] a=new byte[width*height*4], b=new byte[a.Length];
                back.CopyPixels(a,width*4,0); composite.CopyPixels(b,width*4,0);
                int same=0, different=0;
                for(int y=20;y<height-20;y+=5)for(int x=20;x<width-20;x+=5)
                {
                    int i=(y*width+x)*4;
                    if(a[i]==b[i] && a[i+1]==b[i+1] && a[i+2]==b[i+2] && a[i+3]==b[i+3])same++;else different++;
                }
                Console.WriteLine($"PIXEL same={same} different={different} (offscreen WPF render)");
                if (same>100 && different>100) Console.WriteLine("PASS composite contains both native backdrop and web pixels");
                else Console.WriteLine("UNQUALIFIED transparent composition pixels: offscreen surface did not prove both layers.");
            }
            catch (Exception e) { Console.WriteLine("UNQUALIFIED pixel capture: "+e.Message); }
            Console.WriteLine($"Local resources {localRequests}; denied requests {deniedRequests}; rejected messages {rejectedMessages}");
        }
        finally { try { view.Dispose(); } catch (Exception e) { Console.Error.WriteLine("Dispose: "+e.Message); } window.Close(); }
    }

    private static async Task CheckChoicePathsAsync(CoreWebView2 core,FlowchartRenderProjection graph,bool compact,CancellationToken token)
    {
        using var projection=JsonDocument.Parse(graph.Json);
        var edges=projection.RootElement.GetProperty("edges").EnumerateArray().Select(e=>new[]{
            e.GetProperty("id").GetString(),e.GetProperty("source").GetString(),e.GetProperty("target").GetString()}).ToArray();
        var expected=JsonSerializer.Serialize(edges);
        var children=JsonSerializer.Serialize(graph.NestedChoices.ToDictionary(n=>n.Id,n=>n.Parent));
        // Compare SVG coordinates to measured handles rather than accepting a path count alone.
        var script=$$"""
            (()=>{
              const edges={{expected}},children=new Map(Object.entries({{children}}));
              const svg=new Map([...document.querySelectorAll('.react-flow__edge')].map(el=>[el.dataset.id,el]));
              if(svg.size!==edges.length)return 'path count '+svg.size+'/'+edges.length;
              const ports=new Map([...document.querySelectorAll('.choice-port')].map(el=>[el.dataset.handleid,el]));
              let count=0;
              const rows=new Map([...document.querySelectorAll('.choice-options button')].map(el=>[el.dataset.storyId,el]));
              if(rows.size!==children.size)return 'missing rows';
              for(const [id,parent] of children){
                const row=rows.get(id),linked=edges.some(e=>e[1]===id||e[2]===id);
                if(!row||row.closest('.choice-card').dataset.storyId!==parent||
                   !row.classList.contains(linked?'linked-option':'member-option')||
                   !row.title.includes(linked?'Authored story link':'No authored story link'))return 'membership '+id;
              }
              for(const [i,[id,from,to]] of edges.entries()){
                const g=svg.get(id),path=g?.querySelector('.react-flow__edge-path');
                if(!path||!path.getScreenCTM()||!(path.getTotalLength()>0)||getComputedStyle(path).stroke==='none')
                  return 'missing path '+id;
                for(const [type,option] of [['source',from],['target',to]]){
                  if(!children.has(option))continue;
                  count++;
                  if(g.dataset.storySource!==from||g.dataset.storyTarget!==to)return 'wrong story IDs '+id;
                  const port=ports.get('option-'+type+'-'+i);
                  if(!port||port.dataset.optionId!==option||port.dataset.nodeid!==children.get(option))return 'wrong port '+id;
                  const rect=port.getBoundingClientRect(),card=port.parentElement.getBoundingClientRect();
                  const cx=rect.left+rect.width/2,cy=rect.top+rect.height/2;
                  const pos=port.dataset.handlepos;
                  const x=pos==='right'?rect.right:pos==='left'?rect.left:cx;
                  const y=pos==='bottom'?rect.bottom:pos==='top'?rect.top:cy;
                  const p=path.getPointAtLength(type==='source'?0:path.getTotalLength()).matrixTransform(path.getScreenCTM());
                  const error=Math.hypot(x-p.x,y-p.y);
                  if(!Number.isFinite(error)||error>1.25)return 'detached '+id+' '+type+' error='+error;
                  if(x<card.left-1||x>card.right+1||y<card.top-1||y>card.bottom+1)return 'port outside card '+id;
                  const row=rows.get(option),list=row.parentElement.getBoundingClientRect(),r=row.getBoundingClientRect();
                  if((pos==='left'||pos==='right')&&(cy<list.top-1||cy>list.bottom+1||
                     (port.dataset.clipped==='visible'&&(cy<r.top-1||cy>r.bottom+1))))return 'not on visible row '+id;
                }
              }
              if(count!==ports.size)return 'unexpected choice ports '+ports.size;
              return 'ok';
            })()
            """;
        string? status=null;
        for(int attempt=0;attempt<20;attempt++)
        {
            token.ThrowIfCancellationRequested();
            status=await core.ExecuteScriptAsync(script).WaitAsync(token);
            if(status=="\"ok\"")break;
            await Task.Delay(50,token);
        }
        Check(status=="\"ok\"",$"{(compact?"compact":"authored")} SVG paths={edges.Length}, options={graph.NestedChoices.Count} and measured endpoints: {status}");
    }

    private static async Task CheckActualVisualAsync(CoreWebView2 core,Grid grid,Grid canvas,WelcomeMotionSurface surface,TextBlock inspector,
        WelcomeMotionClock clock,ActualVisualFixture fixture,string profile)
    {

        var actual=fixture.Projection;
        string chapter=fixture.Chart.MenuName.Contains("01C",StringComparison.Ordinal)?"01C":"07M";
        int expectedCards=actual.Placements.Values.Count(p=>!p.IsGroup),expectedGroups=actual.Placements.Values.Count(p=>p.IsGroup);
        string? session=null,selection=null;
        core.WebMessageReceived+=(_,e)=>
        {
            if(e.Source!=Origin+"/"||e.WebMessageAsJson.Length>8192)return;
            try{
                using var message=JsonDocument.Parse(e.WebMessageAsJson);
                var j=message.RootElement;
                if(j.GetProperty("version").GetInt32()!=1||j.GetProperty("type").GetString()!="selection"||j.GetProperty("session").GetString()!=session)return;
                string? id=j.GetProperty("id").GetString();if(id is null||!actual.Placements.ContainsKey(id))return;
                var node=fixture.Chart.Nodes.Single(n=>n.Id==id);selection=id;
                string label=FlowchartProjection.Label(node,fixture.Labels);
                var local=fixture.Chart.StateDependencies.Where(d=>d.SourceNodeId==id||d.TargetNodeId==id).ToArray();
                var conditions=fixture.Chart.Links.Where(l=>l.Origin==id||l.Target==id).SelectMany(l=>l.Conditions).ToArray();
                inspector.Text="Selected event\n\n"+label+"\n\nType: "+node.Type+"\nVariable: "+(node.Variable??"—")+
                    "\n\nExact local state dependencies: "+local.Length+"\nLocal condition operands: "+conditions.Length+
                    "\n\nNative center: "+actual.Placements[id].CenterX+", "+actual.Placements[id].CenterY+
                    "\n\nRead-only selected source.";
            }catch(Exception){ }
        };
        foreach(string theme in new[]{"dark","light"})
        {
            session=Guid.NewGuid().ToString("N");selection=null;core.PostWebMessageAsJson(actual.Json.Replace(actual.Session,session,StringComparison.Ordinal));
            var brush=theme=="dark"?new SolidColorBrush(Color.FromRgb(32,32,32)):new SolidColorBrush(Color.FromRgb(248,248,248));
            grid.Background=canvas.Background=brush;inspector.Foreground=theme=="dark"?Brushes.White:Brushes.Black;surface.ThemeBrush=brush;surface.Opacity=.22;
            surface.Render(clock,canvas.RenderSize,new Point(),Rect.Empty,0,false,WelcomeIndexBlend.For(WelcomeIndexPhase.Indexing),1);
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new{version=1,type="appearance",theme,reducedMotion=false,palette=new{}}));
            await Task.Delay(650);
            await core.ExecuteScriptAsync("document.querySelector('.view-toggle button:first-child').click()");await Task.Delay(250);
            string result=await core.ExecuteScriptAsync("""
                (()=>{
                  const cards=[...document.querySelectorAll('.story-card')], root=document.querySelector('.flowchart').getBoundingClientRect();
                  const rects=cards.map(n=>n.getBoundingClientRect()),visible=rects.filter(r=>r.left>=root.left&&r.right<=root.right&&r.top>=root.top&&r.bottom<=root.bottom);
                  let overlaps=0;
                  for(let i=0;i<rects.length;i++)for(let j=i+1;j<rects.length;j++){
                    const a=rects[i],b=rects[j];if(a.left<b.right-.2&&b.left<a.right-.2&&a.top<b.bottom-.2&&b.top<a.bottom-.2)overlaps++;
                  }
                  const rgb = c=>c.match(/[\d.]+/g).slice(0,3).map(Number);
                  const lum = c=>rgb(c).map(v=>v/255).map(v=>v<=.04045?v/12.92:Math.pow((v+.055)/1.055,2.4)).reduce((sum,v,i)=>sum+v*[.2126,.7152,.0722][i],0);
                  const contrast=(a,b)=>(Math.max(lum(a),lum(b))+.05)/(Math.min(lum(a),lum(b))+.05);
                  const footprints=cards.map(n=>n.classList.contains('checkpoint')?[...n.querySelectorAll('.node-image,.card-label')].map(el=>el.getBoundingClientRect()):[n.getBoundingClientRect()]);
                    let glyphOverlaps=0;for(let i=0;i<footprints.length;i++)for(let j=i+1;j<footprints.length;j++)if(footprints[i].some(a=>footprints[j].some(b=>a.left<b.right-.2&&b.left<a.right-.2&&a.top<b.bottom-.2&&b.top<a.bottom-.2)))glyphOverlaps++;
                    const card=cards.find(n=>!n.classList.contains('checkpoint')&&!n.classList.contains('native-icon')), title=card.querySelector('.node-title'), path=document.querySelector('.react-flow__edge-path');
                  const cardContrast=contrast(getComputedStyle(title).color,getComputedStyle(card).backgroundColor);
                  const edgeContrast=contrast(getComputedStyle(path).stroke,document.querySelector('.flowchart').classList.contains('dark')?'rgb(42,42,42)':'rgb(246,246,246)');
                  return {cards:cards.length,groups:document.querySelectorAll('.sandbox-zone').length,visible:visible.length,overlaps,glyphOverlaps,
                    minVisibleHeight:Math.min(...visible.map(r=>r.height)),minVisibleWidth:Math.min(...visible.map(r=>r.width)),
                    cardContrast,edgeContrast,edges:document.querySelectorAll('.react-flow__edge-path').length,
                    pathQualified:[...document.querySelectorAll('.react-flow__edge-path')].every(p=>p.getAttribute('d')?.length>10),
                    noFallback:cards.every(n=>!n.textContent.includes('Unresolved title')),
                    minimap:!!document.querySelector('.react-flow__minimap')};
                })()
                """);
            using var json=JsonDocument.Parse(result);var j=json.RootElement;
            Console.WriteLine(theme+" ACTUAL VISUAL "+result);
            Check(j.GetProperty("cards").GetInt32()==expectedCards&&j.GetProperty("groups").GetInt32()==expectedGroups,theme+" exact authored cards and sandbox count");
            Check(j.GetProperty("overlaps").GetInt32()==FlowchartNativeLayout.CountForegroundOverlaps(actual.Placements.Values),theme+" authored DOM matches source-native overlap diagnostics");
            Check(j.GetProperty("glyphOverlaps").GetInt32()==0&&FlowchartNativeLayout.CountForegroundOverlaps(actual.Placements.Values,true)==0,theme+" zero visible glyph intersections, excluding transparent checkpoint overhang");
            Check(j.GetProperty("visible").GetInt32()>=3&&j.GetProperty("minVisibleHeight").GetDouble()>10&&j.GetProperty("minVisibleWidth").GetDouble()>10,theme+" readable initial viewport (no fit-all shrink)");
            Check(j.GetProperty("cardContrast").GetDouble()>=4.5&&j.GetProperty("edgeContrast").GetDouble()>=3,theme+" card/edge contrast");
            Check(j.GetProperty("pathQualified").GetBoolean()&&j.GetProperty("edges").GetInt32()>0&&j.GetProperty("noFallback").GetBoolean()&&j.GetProperty("minimap").GetBoolean(),theme+" edge paths, localized labels and minimap rendered");
            SaveVisual("actual-"+chapter+"-authored-polished-"+theme+".png",canvas);
            await core.ExecuteScriptAsync("(()=>{const b=[...document.querySelectorAll('button')].find(x=>x.textContent==='Fit all');b.click();})()");
            await Task.Delay(300);
            string zoomJson=await core.ExecuteScriptAsync("new DOMMatrix(getComputedStyle(document.querySelector('.react-flow__viewport')).transform).a");
            Check(JsonSerializer.Deserialize<double>(zoomJson)<.35,theme+" Fit all can overview the full authored graph; Find event restores readable zoom");
            // Jump using the visible production navigation control, not a private camera hook.
            string groupId=actual.Placements.Values.First(p=>p.IsGroup).Id;
            await core.ExecuteScriptAsync("(()=>{const s=document.querySelector('[data-flow-jump]');s.value="+JsonSerializer.Serialize(groupId)+";s.dispatchEvent(new Event('change',{bubbles:true}));})()");
            await Task.Delay(450);
            string groupResult=await core.ExecuteScriptAsync("""
                (()=>{
                  const root=document.querySelector('.flowchart').getBoundingClientRect(), g=document.querySelector('.sandbox-label').getBoundingClientRect();
                  const visible=r=>r.right>root.left&&r.left<root.right&&r.bottom>root.top&&r.top<root.bottom;
                  return {groupHeader:visible(g),cards:[...document.querySelectorAll('.story-card')].filter(n=>visible(n.getBoundingClientRect())).length};
                })()
                """);
            Console.WriteLine(theme+" GROUP VISUAL "+groupResult);
            using var groupJson=JsonDocument.Parse(groupResult);
            Check(groupJson.RootElement.GetProperty("groupHeader").GetBoolean(),theme+" sandbox header visible using Find event jump");
            Check(groupJson.RootElement.GetProperty("cards").GetInt32()>0,theme+" sandbox frame shown with foreground events");
            Check(selection==groupId&&inspector.Text.Contains("Selected event"),theme+" exact node selection reaches native test inspector");
            SaveVisual("actual-"+chapter+"-authored-polished-"+theme+"-sandbox.png",grid);
            await core.ExecuteScriptAsync("document.querySelector('.view-toggle button:last-child').click()");await Task.Delay(450);
            string compactSelected=await core.ExecuteScriptAsync("document.querySelector('.story-card.selected')?.dataset.storyId");
            Check(compactSelected==JsonSerializer.Serialize(groupId),theme+" same exact selected section after compact toggle");
            await core.ExecuteScriptAsync("document.querySelector('.react-flow__pane').dispatchEvent(new MouseEvent('click',{bubbles:true}))");await Task.Delay(350);
            string compactResult=await core.ExecuteScriptAsync("""
                (()=>{
                  const root=document.querySelector('.flowchart').getBoundingClientRect(),cards=[...document.querySelectorAll('.story-card')],rects=cards.map(n=>n.getBoundingClientRect());
                  const visible=rects.filter(r=>r.left>=root.left&&r.right<=root.right&&r.top>=root.top+45&&r.bottom<=root.bottom);
                  let overlaps=0;for(let i=0;i<rects.length;i++)for(let j=i+1;j<rects.length;j++){const a=rects[i],b=rects[j];if(a.left<b.right-.2&&b.left<a.right-.2&&a.top<b.bottom-.2&&b.top<a.bottom-.2)overlaps++;}
                  return {mode:document.querySelector('.view-toggle button:last-child').getAttribute('aria-pressed'),cards:cards.length,visible:visible.length,overlaps,edges:document.querySelectorAll('.react-flow__edge-path').length,ids:cards.map(n=>n.dataset.storyId),minVisibleWidth:Math.min(...visible.map(r=>r.width)),minVisibleHeight:Math.min(...visible.map(r=>r.height))};
                })()
                """);
            Console.WriteLine(chapter+" "+theme+" COMPACT VISUAL "+compactResult);
            using var compactJson=JsonDocument.Parse(compactResult);var c=compactJson.RootElement;
            Check(c.GetProperty("mode").GetString()=="true"&&c.GetProperty("cards").GetInt32()==actual.Placements.Count&&
                c.GetProperty("ids").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal).SetEquals(actual.Placements.Keys),theme+" compact retains every positioned node identity");
            Check(c.GetProperty("overlaps").GetInt32()==0&&c.GetProperty("edges").GetInt32()==j.GetProperty("edges").GetInt32(),theme+" compact zero card overlap and exact original story edge count");
            Check(c.GetProperty("visible").GetInt32()>=3&&c.GetProperty("minVisibleWidth").GetDouble()>100&&c.GetProperty("minVisibleHeight").GetDouble()>45,theme+" compact remains readable");
            SaveVisual("actual-"+chapter+"-compact-"+theme+".png",canvas);
            void SaveVisual(string file,FrameworkElement target)
            {
                var dpi=VisualTreeHelper.GetDpi(target);int width=(int)Math.Ceiling(target.ActualWidth*dpi.DpiScaleX),height=(int)Math.Ceiling(target.ActualHeight*dpi.DpiScaleY);
                var composite=new RenderTargetBitmap(width,height,dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);
                composite.Render(target);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(composite));
                using var output=File.Create(Path.Combine(Path.GetDirectoryName(profile)!,file));encoder.Save(output);
            }
        }
    }
}
