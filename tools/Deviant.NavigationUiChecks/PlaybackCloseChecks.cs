using System.IO;
using System.Windows.Threading;
using Deviant.Desktop;

internal static class PlaybackCloseChecks
{
    private static void Check(bool condition,string label)
    {
        if(!condition)throw new InvalidOperationException(label);
        Console.WriteLine("PASS playback close: "+label);
    }

    internal static void Run()
    {
        var dispatcher=Dispatcher.CurrentDispatcher;
        var frame=new DispatcherFrame();
        var previous=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var work=RunAsync(dispatcher);
            _=work.ContinueWith(_=>dispatcher.BeginInvoke(new Action(()=>frame.Continue=false)),TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            work.GetAwaiter().GetResult();
        }
        finally{SynchronizationContext.SetSynchronizationContext(previous);}
    }

    private static async Task RunAsync(Dispatcher dispatcher)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token=deadline.Token;
        static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
        static async Task ExactFault(Task task,Exception expected)
        {
            try{await task;throw new InvalidOperationException("frame fault was suppressed");}
            catch(Exception error)when(ReferenceEquals(error,expected)){}
        }
        static async Task Cancelled(Task task)
        {
            try{await task;throw new InvalidOperationException("cancelled frame published");}
            catch(OperationCanceledException){}
        }

        // Fault after closing begins; raw task fault belongs to SeekAsync, not disposal.
        var entered=Signal();var release=Signal();
        var fault=new InvalidDataException("synthetic delayed frame fault");
        int changed=0;int calls=0;
        var controller=new AnimationPlaybackController(dispatcher,1,async(_,_,_)=>{
            calls++;entered.TrySetResult();await release.Task;throw fault;
        });
        controller.Changed+=(_,_)=>changed++;
        var seek=controller.SeekAsync(.25);
        await entered.Task.WaitAsync(token);
        int before=changed;
        var close=controller.DisposeAsync().AsTask();
        var duplicate=controller.DisposeAsync().AsTask();
        Check(!close.IsCompleted&&ReferenceEquals(close,duplicate),"concurrent close shares pending drain");
        release.TrySetResult();
        await ExactFault(seek,fault);
        await close.WaitAsync(token);
        Check(controller.PublishedPosition==0&&!controller.FramePending&&!controller.IsPlaying&&changed==before&&calls==1,
            "faulting seek remains visible to its owner; close drains without late publication");
        await controller.DisposeAsync();

        // Genuine ordinary playback failure remains visible, and a later seek recovers.
        var failed=new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        calls=0;
        controller=new(dispatcher,1,(_,_,_)=>{
            calls++;return calls==1?Task.FromException(fault):Task.CompletedTask;
        });
        controller.Failed+=(_,error)=>failed.TrySetResult(error);
        controller.Play();
        Check(ReferenceEquals(await failed.Task.WaitAsync(token),fault)&&!controller.IsPlaying,
            "ordinary playback reports original fault and pauses");
        await controller.SeekAsync(.5).WaitAsync(token);
        Check(controller.PublishedPosition==.5&&!controller.FramePending,"ordinary playback can recover by seeking");
        await controller.DisposeAsync();

        // Timer-owned fault may race with close. It still reaches the owner before gate drain.
        entered=Signal();release=Signal();failed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        changed=0;
        controller=new(dispatcher,1,async(_,_,_)=>{entered.TrySetResult();await release.Task;throw fault;});
        controller.Changed+=(_,_)=>changed++;
        controller.Failed+=(_,error)=>failed.TrySetResult(error);
        controller.Play();
        await entered.Task.WaitAsync(token);
        before=changed;
        close=controller.DisposeAsync().AsTask();
        Check(!close.IsCompleted,"timer-owned frame keeps close pending");
        release.TrySetResult();
        await close.WaitAsync(token);
        Check(failed.Task.IsCompletedSuccessfully&&ReferenceEquals(await failed.Task,fault)&&changed==before&&controller.PublishedPosition==0,
            "timer fault reaches owner before close completes; no late pose/publication event");

        // Even a provider that disregards cancellation cannot publish its completed pose.
        entered=Signal();release=Signal();
        changed=0;calls=0;
        controller=new(dispatcher,1,async(_,_,_)=>{calls++;entered.TrySetResult();await release.Task;});
        controller.Changed+=(_,_)=>changed++;
        seek=controller.SeekAsync(.3);
        await entered.Task.WaitAsync(token);
        var superseding=controller.SeekAsync(.6);
        before=changed;
        close=controller.DisposeAsync().AsTask();
        Check(!close.IsCompleted,"close waits for a provider that disregards cancellation");
        release.TrySetResult();
        await Cancelled(seek);
        await Cancelled(superseding);
        await close.WaitAsync(token);
        Check(calls==1&&controller.PublishedPosition==0&&changed==before&&!controller.FramePending,
            "queued seek cancelled without second provider or late publication");
        try{await controller.SeekAsync(.7);throw new InvalidOperationException("disposed controller accepted seek");}
        catch(ObjectDisposedException){}
        Check(true,"disposed controller refuses further seek");

        // A cooperative cancellation is normal close, not a spurious Failed event.
        entered=Signal();int failures=0;
        controller=new(dispatcher,1,async(_,_,ct)=>{entered.TrySetResult();await Task.Delay(Timeout.Infinite,ct);});
        controller.Failed+=(_,_)=>failures++;
        controller.Play();
        await entered.Task.WaitAsync(token);
        await controller.DisposeAsync().AsTask().WaitAsync(token);
        Check(failures==0&&controller.PublishedPosition==0&&!controller.IsPlaying,"cooperative timer cancellation drains without failure");

        // Do not turn unrelated cleanup failures into success. A failing cancellation
        // callback still leaves the gate drained, and the actual disposal fault survives.
        entered=Signal();release=Signal();
        controller=new(dispatcher,1,async(_,_,ct)=>{
            using var registration=ct.Register(()=>throw fault);
            entered.TrySetResult();await release.Task;
        });
        seek=controller.SeekAsync(.4);
        await entered.Task.WaitAsync(token);
        close=controller.DisposeAsync().AsTask();
        Check(!close.IsCompleted,"unrelated cancellation callback failure still awaits gate");
        release.TrySetResult();
        await Cancelled(seek);
        try{await close.WaitAsync(token);throw new InvalidOperationException("cleanup failure was suppressed");}
        catch(AggregateException error)when(error.Flatten().InnerExceptions.Any(e=>ReferenceEquals(e,fault))){}
        Check(!controller.FramePending&&controller.PublishedPosition==0,"unrelated cleanup fault remains observable after owner drain");
        await CheckMissedTicksAsync(dispatcher, token);
    }

    // Bound the test with a real dispatcher but drive the controller's tick directly:
    // the test must distinguish a coalesced update from another periodic timer tick.
    private static async Task CheckMissedTicksAsync(Dispatcher dispatcher, CancellationToken token)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        foreach (var action in new[] { "run", "pause", "seek", "close", "fail", "supersede", "range", "speed", "wrap", "end" })
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var samples = new List<double>();
            var failure = new InvalidOperationException("frame failed");
            Exception? observed = null;
            int active = 0, peak = 0;
            bool cancelled = false, firstPublished = false;
            double now = 1;
            await using var player = new AnimationPlaybackController(dispatcher, 10, async (time, _, ct) =>
            {
                peak = Math.Max(peak, ++active);
                try
                {
                    samples.Add(time);
                    if (samples.Count != 1) return;
                    await release.Task;
                    cancelled = ct.IsCancellationRequested;
                    if (action == "fail") throw failure;
                }
                finally { active--; }
            }) { LoopPosition = _ => now, Loop = action != "end" };
            var timer = (DispatcherTimer)typeof(AnimationPlaybackController).GetField("timer", flags)!.GetValue(player)!;
            timer.Interval = TimeSpan.FromHours(1);
            var tick = typeof(AnimationPlaybackController).GetMethod("Tick", flags)!.CreateDelegate<EventHandler>(player);
            player.Failed += (_, e) => observed = e;
            player.Changed += (_, _) => firstPublished |= player.PublishedPosition == 1;
            player.Play();
            tick(null, EventArgs.Empty);
            for (int i = 0; i < 32; i++) { now = 2 + i * .1; tick(null, EventArgs.Empty); }
            Check(samples.Count == 1 && !firstPublished, action + " busy ticks do not overlap");
            if (action == "supersede")
            {
                var older = player.SeekAsync(8);
                var latest = player.SeekAsync(.25);
                player.Pause();
                release.SetResult();
                await Task.WhenAll(older, latest).WaitAsync(token);
            }
            else
            {
                release.SetResult();
                // The first completion runs at Normal priority. Input must beat deferred playback.
                await dispatcher.InvokeAsync(() => now = action switch { "wrap" => .125, "end" => 10, _ => 7 }, DispatcherPriority.Input, token);
                Check(firstPublished == (action != "fail"), action + " initial frame result");
                switch (action)
                {
                    case "pause": player.Pause(); player.Play(); break;
                    case "seek": await player.SeekAsync(.25); break;
                    case "range": await player.ChangePlaybackRangeAsync(t => 2 + t % 3, 2); break;
                    case "speed": player.SetSpeed(2); break;
                    case "close": await player.DisposeAsync(); break;
                }
            }
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.SystemIdle, token);
            double[] expected = action switch
            {
                "run" => [1, 7],
                "wrap" => [1, .125],
                "end" => [1, 10],
                "seek" or "supersede" => [1, .25],
                "range" => [1, 2],
                _ => [1]
            };
            Check(samples.SequenceEqual(expected) && peak == 1 && active == 0 && !player.FramePending &&
                cancelled == (action == "supersede") &&
                player.PublishedPosition == (action == "fail" ? 0 : expected[^1]) &&
                ReferenceEquals(observed, action == "fail" ? failure : null) &&
                player.IsPlaying == (action is not ("fail" or "supersede" or "close" or "end")) &&
                timer.IsEnabled == player.IsPlaying, action + " one latest sample or invalidated request");
        }
    }
}
