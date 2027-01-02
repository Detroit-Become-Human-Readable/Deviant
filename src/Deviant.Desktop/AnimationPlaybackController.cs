using System.Diagnostics;
using System.Windows.Threading;

namespace Deviant.Desktop;

/// <summary>Owns one preview clock and one asynchronous pose update at a time.</summary>
internal sealed class AnimationPlaybackController : IAsyncDisposable
{
    private readonly DispatcherTimer timer;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Func<double, bool, CancellationToken, Task> update;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim updateGate = new(1, 1);
    private long seekGeneration;
    private bool resumeAfterSeek;
    private bool missedTick;
    private DispatcherOperation? pendingTick;
    private Task? frameTask;
    private CancellationTokenSource? frameCancellation;
    public double PublishedPosition { get; private set; }
    public bool FramePending {get;private set;}
    private double baseSeconds, startedSeconds;
    private bool disposed;
    private readonly TaskCompletionSource disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public AnimationPlaybackController(Dispatcher dispatcher, double duration,
        Func<double, bool, CancellationToken, Task> update)
    {
        if (!double.IsFinite(duration) || duration <= 0) throw new ArgumentOutOfRangeException(nameof(duration));
        Duration = duration; this.update = update;
        timer = new DispatcherTimer(DispatcherPriority.Render, dispatcher) { Interval = TimeSpan.FromSeconds(1.0 / 30) };
        timer.Tick += Tick;
    }
    public double Duration { get; }
    public double Position => IsPlaying ? CurrentTime() : baseSeconds;
    public double Speed { get; private set; } = 1;
    public bool IsPlaying { get; private set; }
    public bool Loop { get; set; } = true;
    // Optional window within the existing elapsed clock. Explicit seeks stay on the full timeline.
    public Func<double,double>? LoopPosition { private get; set; }
    public Task ChangePlaybackRangeAsync(Func<double,double>? wrap,double? start)
    {
        // Freeze the old clock before replacing its mapping. Resume only after the latest seek publishes.
        resumeAfterSeek|=IsPlaying;
        PauseClock();
        LoopPosition=wrap;
        return SeekAsync(start??baseSeconds);
    }
    public bool InPlace { get; set; } = true;
    public event EventHandler? Changed;
    public event EventHandler<Exception>? Failed;

    public void Play()
    { ObjectDisposedException.ThrowIf(disposed, this); if (IsPlaying) return; if (!Loop && baseSeconds >= Duration) baseSeconds = 0; startedSeconds = clock.Elapsed.TotalSeconds; IsPlaying = true; timer.Start(); Changed?.Invoke(this, EventArgs.Empty); }
    public void Pause()
    { resumeAfterSeek = false; PauseClock(); }
    private void PauseClock()
    { if (!IsPlaying) return; baseSeconds = CurrentTime(); IsPlaying = false; timer.Stop(); ClearPendingTick(); Changed?.Invoke(this, EventArgs.Empty); }
    public void SetSpeed(double speed)
    { if (!double.IsFinite(speed) || speed is < .1 or > 4) throw new ArgumentOutOfRangeException(nameof(speed)); bool playing = IsPlaying; PauseClock(); Speed = speed; if (playing) Play(); }
    public async Task SeekAsync(double seconds)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        resumeAfterSeek |= IsPlaying; PauseClock(); baseSeconds = Math.Clamp(seconds, 0, Duration);
        long requested = ++seekGeneration; frameCancellation?.Cancel(); FramePending=true;Changed?.Invoke(this,EventArgs.Empty);
        await updateGate.WaitAsync(lifetime.Token);
        try { if (requested == seekGeneration&&!disposed) await RunFrameAsync(baseSeconds,requested); }
        catch { if(requested==seekGeneration&&!disposed){FramePending=false;Changed?.Invoke(this,EventArgs.Empty);} throw; }
        finally { updateGate.Release(); }
        if (requested != seekGeneration || disposed) return;
        FramePending=false;
        bool resume = resumeAfterSeek; resumeAfterSeek = false;
        if (resume) Play(); Changed?.Invoke(this, EventArgs.Empty);
    }
    private double CurrentTime()
    {
        double value = baseSeconds + (clock.Elapsed.TotalSeconds - startedSeconds) * Speed;
        return LoopPosition?.Invoke(value) ?? (Loop ? value % Duration : Math.Min(Duration, value));
    }
    private void ClearPendingTick()
    {
        missedTick = false;
        pendingTick?.Abort();
        pendingTick = null;
    }

    private async void Tick(object? sender, EventArgs args)
    {
        if (disposed || !IsPlaying || pendingTick != null) return;
        if (frameTask is { IsCompleted: false } || !updateGate.Wait(0))
        {
            // Keep one request, never a stale timestamp or a queue of poses.
            missedTick = true;
            return;
        }
        missedTick = false;
        double time = CurrentTime();
        long requested=seekGeneration;
        try { await RunFrameAsync(time,requested); if(requested==seekGeneration&&!disposed){FramePending=false;if (!Loop && time >= Duration) Pause(); Changed?.Invoke(this, EventArgs.Empty);} }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested||requested!=seekGeneration) { }
        catch (Exception error) { if(requested==seekGeneration){FramePending=false;Pause(); Failed?.Invoke(this, error);} }
        finally
        {
            updateGate.Release();
            if (missedTick && !disposed && IsPlaying && requested == seekGeneration)
            {
                missedTick = false;
                // Let input win. Rebase the timer on the new sample so the next
                // periodic tick cannot immediately follow the catch-up frame.
                timer.Stop();
                pendingTick = timer.Dispatcher.InvokeAsync(() =>
                {
                    pendingTick = null;
                    if (disposed || !IsPlaying || requested != seekGeneration) return;
                    timer.Start();
                    Tick(null, EventArgs.Empty);
                }, DispatcherPriority.Background);
            }
        }
    }
    private async Task RunFrameAsync(double time,long requested)
    {
        using var own=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);frameCancellation=own;
        Task? task=null;
        try {task=update(time,InPlace,own.Token);frameTask=task; await task;own.Token.ThrowIfCancellationRequested();if(requested==seekGeneration&&!disposed)PublishedPosition=time; }
        catch(OperationCanceledException) when(!lifetime.IsCancellationRequested&&requested!=seekGeneration){}
        finally {if(ReferenceEquals(frameTask,task))frameTask=null;if(ReferenceEquals(frameCancellation,own))frameCancellation=null;}
    }
    public ValueTask DisposeAsync()
    {
        // Concurrent close callers must wait for the same owner drain, not return early.
        if(!disposed){disposed=true;_=DisposeCoreAsync();}
        return new(disposal.Task);
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            resumeAfterSeek=false;IsPlaying=false;timer.Stop(); ClearPendingTick(); timer.Tick-=Tick;
            try { lifetime.Cancel(); }
            finally
            {
                // SeekAsync/Tick owns the provider task and reports its exact error. Await
                // their serial gate instead of observing the raw fault a second time here.
                await updateGate.WaitAsync();
                try { FramePending=false; }
                finally { updateGate.Release(); lifetime.Dispose(); }
            }
            disposal.TrySetResult();
        }
        catch(Exception error) { disposal.TrySetException(error); }
    }
}
