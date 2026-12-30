using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Archives;
using Deviant.Audio;
using Deviant.Browser;
using Deviant.Catalog;
using Deviant.Desktop;
using NAudio.Wave.SampleProviders;

internal static class MenuMusicChecks
{
    static void Check(bool ok,string label)
    {
        if(!ok)throw new InvalidOperationException(label);
        Console.WriteLine("PASS "+label);
    }

    static LoopingPcm Tone(int start=7)
    {
        var samples=new short[48000*4];
        for(int i=0;i<48000;i++)
        {
            samples[i*4]=(short)(12000*Math.Sin(i*Math.PI/48));
            samples[i*4+1]=(short)(-samples[i*4]);
        }
        return new LoopingPcm(new MemoryStream(MemoryMarshal.AsBytes(samples.AsSpan()).ToArray()),4,7,47990,start);
    }

    sealed class Sink(Action disposed):BackgroundMusic.IOutput
    {
        public int Starts;
        public void Start()=>Starts++;
        public void Dispose()=>disposed();
    }

    sealed class NoDevices : IAudioOutputDeviceProvider
    {
        public Task<IReadOnlyList<AudioOutputDevice>> EnumerateAsync(CancellationToken token=default) =>
            Task.FromResult<IReadOnlyList<AudioOutputDevice>>([]);
    }

    public static int RunWindow()
    {
        var root=Directory.CreateTempSubdirectory("MenuMusicWindow-");
        try { return RunWindow(root); }
        finally { root.Delete(true); }
    }

    private static int RunWindow(DirectoryInfo root)
    {
        int exit=1,live=0;
        var archive=root.CreateSubdirectory("data");
        var index=Path.Combine(archive.FullName,"synthetic.idx");
        Program.WriteArchive(index);
        using var cache=new CacheManager(Path.Combine(root.FullName,"settings"),
            new CacheSettings(Path.Combine(root.FullName,"cache")) { AssetMemoryMiB=512,AnimatedBackground=false });
        var aliases=new AliasStore(Path.Combine(root.FullName,"library"));
        LoopingPcm? current=null;
        var music=new BackgroundMusic((_,_)=>Task.FromResult(Tone()),(stream,_)=>
        {
            live++;
            current=stream;
            return new Sink(()=>live--);
        });
        var app=new App();
        app.InitializeComponent();
        bool activated=false;
        app.AudioWindowFactory=()=>
        {
            var window=new AudioWindow(cache,aliases,outputDeviceProvider:new NoDevices())
            {
                ShowActivated=false,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=0,Top=SystemParameters.VirtualScreenTop+SystemParameters.VirtualScreenHeight+1024
            };
            window.Activated+=(_,_)=>activated=true;
            window.InitializeBackgroundMusic(music);
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(async ()=>
            {
                try
                {
                    using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var ct=limit.Token;
                    Check(!activated && window.IsLoaded && live==0,"cold app entry remains silent");
                    await window.OpenArchiveAsync(index,ct);
                    await music.Ready.WaitAsync(ct);
                    Check(window.IsWorkspaceValidated && live==1,"workspace admission starts exactly one fake output");
                    var playing=current!;
                    float[] block=new float[4800];
                    playing.Read(block,0,block.Length);
                    await window.OpenHomeViewAsync("audio",ct);
                    for(int i=0;i<10;i++)playing.Read(block,0,block.Length);
                    Check(playing.Silent.IsCompleted && block.All(x=>x==0),"Audio route mutes the actual window controller");
                    long hold=playing.PositionFrames;
                    await window.OpenHomeViewAsync("home",ct);
                    await music.Ready.WaitAsync(ct);
                    playing.Read(block,0,block.Length);
                    Check(current==playing && live==1 && playing.PositionFrames!=hold && block.Any(x=>x!=0),"Home resumes the existing voice");
                    var settings=new AudioCacheWindow(cache,null,_=>Task.CompletedTask,_=>Task.CompletedTask,musicChanged:window.RefreshMusic);
                    var toggle=((StackPanel)settings.Content).Children.OfType<CheckBox>().Single(x=>Equals(x.Content,"Background music"));
                    toggle.IsChecked=false;
                    toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    while(!toggle.IsEnabled)await Task.Delay(10,ct);
                    await music.Ready.WaitAsync(ct);
                    Check(!cache.BackgroundMusicEnabled && live==0,"settings switch saves and releases playback");
                    settings.Close();
                    Check(!activated && !window.IsActive,"fixture stayed nonactivating");
                    exit=0;
                }
                catch(Exception e){Console.Error.WriteLine(e);}
                finally {window.Close();}
            }));
            return window;
        };
        app.Run();
        Check(live==0 && !activated,"test-owned outputs and window closed");
        return exit;
    }

    public static async Task RunAsync(string[] args)
    {
        if(args.Length==3)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var snapshot=await new ArchiveReader().OpenAsync(Path.GetFullPath(args[1]),cancellationToken:timeout.Token);
            var tools=AudioToolPaths.Discover(configuredDirectory:Path.GetFullPath(args[2]));
            var budget=new AssetMemoryBudget(96*1024*1024);
            await using(var track=await MenuMusicSource.OpenAsync(snapshot,tools,budget,timeout.Token))
            {
                Check(track.PositionFrames is >=192961 and <34032722,"verified menu event, media and random start");
                track.SetLevel(.75f);
                var sink=new SampleToWaveProvider(track);
                var block=new byte[3840];
                double peak=0;
                for(int i=0;i<250;i++)
                {
                    sink.Read(block,0,block.Length);
                    for(int j=0;j<block.Length;j+=4)peak=Math.Max(peak,Math.Abs(BitConverter.ToSingle(block,j)));
                }
                Check(peak is >0 and <.16,"finite bounded silent decode and mix, no output device");
            }
            Check(budget.UsedBytes==0,"source budget released");
            return;
        }
        await using(var loop=Tone(47989))
        {
            var reused=new byte[3840];
            var provider=new SampleToWaveProvider(loop);
            loop.SetLevel(1);
            provider.Read(reused,0,reused.Length);
            Check(loop.PositionFrames==486,"wrap at exclusive loop end, preserving overshoot");
            float Level()=>Math.Abs(BitConverter.ToSingle(reused,0));
            float initial=Level();
            for(int i=0;i<180;i++)provider.Read(reused,0,reused.Length);
            Check(initial<.0001 && Level()>.001 && Level()<.16,"conservative startup ramp");
            Check(BitConverter.ToSingle(reused,0)==-BitConverter.ToSingle(reused,4),"left/right interleave and signed PCM16");
            loop.SetLevel(0);
            Check(!loop.Silent.IsCompleted,"fade before silence");
            for(int i=0;i<80;i++)provider.Read(reused,0,reused.Length);
            var paused=loop.PositionFrames;
            Array.Fill(reused,(byte)0x55);
            provider.Read(reused,0,reused.Length);
            Check(loop.Silent.IsCompleted && reused.All(x=>x==0) && paused==loop.PositionFrames,"silent output holds position and clears all bytes");
            loop.SetLevel(.5f);
            provider.Read(reused,0,reused.Length);
            Check(loop.PositionFrames==7+(paused-7+480)%47983 && Level()<.0001,"resume in place with fade-in");
        }
        using(var invalid=new MemoryStream(new byte[64]))
        {
            try { await using var bad=new LoopingPcm(invalid,4,0,9,0);throw new Exception("invalid loop accepted"); }
            catch(InvalidDataException){Check(true,"out-of-bounds loop rejected");}
        }
        var root=Directory.CreateTempSubdirectory("Deviant-Music-");
        try
        {
            string settings=Path.Combine(root.FullName,"cache.json");
            File.WriteAllText(settings,JsonSerializer.Serialize(new {Location=Path.Combine(root.FullName,"cache"),AssetMemoryMiB=512,ExtraKey=19}));
            using(var cache=new CacheManager(root.FullName))
            {
                Check(cache.BackgroundMusicEnabled,"default enabled for existing settings");
                await cache.SetBackgroundMusicEnabledAsync(false);
            }
            using var reload=new CacheManager(root.FullName);
            using var json=JsonDocument.Parse(File.ReadAllText(settings));
            Check(!reload.BackgroundMusicEnabled && json.RootElement.GetProperty("ExtraKey").GetInt32()==19,"persisted switch preserves unrelated settings");
            string index=Path.Combine(root.FullName,"fixture.idx");
            Program.WriteArchive(index);
            var source=await new ArchiveReader().OpenAsync(index);
            var replacement=await new ArchiveReader().OpenAsync(index);
            await using(var missing=new BackgroundMusic((_,_)=>throw new InvalidDataException(),
                (_,_)=>throw new Exception("No output expected")))
            {
                missing.Update(source,false,1,null);
                await missing.Ready;
                Check(missing.Ready.IsCompletedSuccessfully,"unsupported source stays silent");
            }
            int opened=0,live=0,peak=0;
            Sink? last=null;
            LoopingPcm? pcm=null;
            var pending=new TaskCompletionSource<LoopingPcm>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var music=new BackgroundMusic((_,_)=>++opened==1?pending.Task:Task.FromResult(Tone()),
                (input,_)=>{pcm=input;peak=Math.Max(peak,++live);return last=new Sink(()=>live--);});
            music.Update(source,false,1,null);
            music.Update(null,false,1,null);
            pending.SetResult(Tone());
            await music.Ready;
            Check(live==0 && last is null,"disable cancels delayed preparation");
            music.Update(source,false,1,null);await music.Ready;
            Check(last?.Starts==1 && live==1,"one output after activation");
            var first=pcm!;
            var b=new float[4800];
            first.Read(b,0,b.Length);
            music.Update(source,true,1,null);
            var drain=music.WaitForSilenceAsync();
            Check(!drain.IsCompleted,"preview waits until music is silent");
            for(int i=0;i<20;i++)first.Read(b,0,b.Length);
            await drain;
            var resume=first.PositionFrames;
            music.Update(source,false,1,null);await music.Ready;
            Check(first==pcm && opened==2 && first.PositionFrames==resume,"Audio tab returns to same voice");
            music.Update(source,false,1,"alternate");await music.Ready;
            Check(first==pcm && opened==2 && peak==1 && live==1,"device change keeps the seek position and only one output");
            music.Update(replacement,false,1,null);await music.Ready;
            Check(peak==1 && live==1 && first!=pcm,"index swap serializes old and new voice");
            await music.DisposeAsync();
            Check(live==0,"shutdown releases the voice");
        }
        finally { root.Delete(true); }
    }
}
