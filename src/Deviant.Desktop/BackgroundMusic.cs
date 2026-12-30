using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Deviant.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Deviant.Desktop;

/// <summary>Seekable interleaved PCM16. The position is frozen once a fade to silence completes.</summary>
internal sealed class LoopingPcm : ISampleProvider, IAsyncDisposable
{
    private const int Rate = 48000;
    private const float MaximumGain = 0.15f;
    private readonly Stream pcm;
    private readonly IAsyncDisposable? lease;
    private readonly int channels;
    private readonly long first, end;
    private readonly byte[] scratch = new byte[32768];
    private readonly object gate = new();
    private float gain, target;
    private int remaining;
    private bool stopped;
    private TaskCompletionSource? fade;
    private long silentSince;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
    internal long PositionFrames { get { lock (gate) return pcm.Position / (channels * 2); } }
    internal Task Silent { get { lock (gate) return fade?.Task ?? Task.CompletedTask; } }

    internal LoopingPcm(Stream pcm, int channels, long first, long end, long start, IAsyncDisposable? lease = null)
    {
        if (!pcm.CanSeek || !pcm.CanRead || channels is not (2 or 4) || first < 0 || start < first ||
            start >= end || end > pcm.Length / (channels * 2))
            throw new InvalidDataException("Invalid background loop.");
        this.pcm = pcm;
        this.channels = channels;
        this.first = first;
        this.end = end;
        this.lease = lease;
        pcm.Position = start * channels * 2;
    }

    internal void SetLevel(float volume)
    {
        lock (gate)
        {
            float next = float.IsFinite(volume) ? Math.Clamp(volume, 0, 1) * MaximumGain : 0;
            if (stopped || next == target) return;
            target = next;
            remaining = next == gain ? 0 : next > gain ? Rate * 3 / 2 : Rate * 35 / 100;
            if (next > 0) fade ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            else if (remaining == 0) FinishFade();
        }
    }

    private void FinishFade()
    {
        if (fade is not null) silentSince = Stopwatch.GetTimestamp();
        fade?.TrySetResult();
        fade = null;
    }

    internal async Task DrainAsync()
    {
        await Silent.WaitAsync(TimeSpan.FromMilliseconds(650)).ConfigureAwait(false);
        long since;
        lock (gate) since = silentSince;
        // The last nonzero sample may still be queued even if the decoder
        // finished preparing the foreground preview just after the fade.
        if (since == 0) return;
        var remainder = TimeSpan.FromMilliseconds(100) - Stopwatch.GetElapsedTime(since);
        if (remainder > TimeSpan.Zero) await Task.Delay(remainder).ConfigureAwait(false);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        // NAudio can alias a byte[] as floats. Clear in sample units, including the silent tail.
        var output = buffer.AsSpan(offset, count);
        output.Clear();
        lock (gate)
        {
            if (stopped) return count;
            int stride = channels * 2;
            try
            {
                while (output.Length >= 2 && (target > 0 || gain > 0))
                {
                    if (pcm.Position == end * stride) pcm.Position = first * stride;
                    int n = (int)Math.Min((end * stride - pcm.Position) / stride,
                        Math.Min(output.Length / 2, scratch.Length / stride));
                    if (target == 0) n = Math.Min(n, remaining);
                    if (n <= 0) throw new InvalidDataException("Invalid background sample position.");
                    pcm.ReadExactly(scratch, 0, n * stride);
                    var input = MemoryMarshal.Cast<byte, short>(scratch.AsSpan(0, n * stride));
                    for (int i = 0, j = 0; i < n; i++, j += channels)
                    {
                        if (remaining > 0)
                        {
                            gain += (target - gain) / remaining;
                            if (--remaining == 0) gain = target;
                        }
                        // FL, FR, SL, SR. Equal pair weights keep the normalized peak bounded.
                        float left = input[j], right = input[j+1];
                        if (channels == 4)
                        {
                            left = (left + input[j+2]) * .5f;
                            right = (right + input[j+3]) * .5f;
                        }
                        output[2*i] = left * (gain / 32768f);
                        output[2*i+1] = right * (gain / 32768f);
                    }
                    output = output[(2*n)..];
                    if (gain == 0 && target == 0) FinishFade();
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidDataException)
            {
                buffer.AsSpan(offset,count).Clear();
                stopped = true;
                FinishFade();
                Trace.TraceWarning("Background music stream stopped: " + error.GetType().Name);
            }
        }
        return count;
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) { stopped = true; FinishFade(); }
        try { await pcm.DisposeAsync().ConfigureAwait(false); }
        finally { if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false); }
    }
}

/// <summary>Dispatcher-owned. Serialize replacements, even when a canceled decoder returns late.</summary>
internal sealed class BackgroundMusic(
    Func<ArchiveSnapshot,CancellationToken,Task<LoopingPcm>> open,
    Func<LoopingPcm,string?,BackgroundMusic.IOutput> create) : IAsyncDisposable
{
    internal interface IOutput : IDisposable { void Start(); }

    private ArchiveSnapshot? requested, preparedFor;
    private string? device;
    private CancellationTokenSource? pending;
    private LoopingPcm? loop;
    private IOutput? output;
    private float level;
    private bool disposed;
    internal Task Ready { get; private set; } = Task.CompletedTask;

    internal void Update(ArchiveSnapshot? source, bool quiet, float volume, string? deviceId)
    {
        if (disposed) return;
        level = quiet || source is null ? 0 : volume;
        if (ReferenceEquals(requested,source) && device == deviceId)
        {
            if (Ready.IsCompleted) loop?.SetLevel(level);
            return;
        }
        requested = source;
        device = deviceId;
        pending?.Cancel();
        loop?.SetLevel(0);
        var change = pending = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        Ready = ReplaceAsync(Ready, source, deviceId, change);
    }

    private async Task ReplaceAsync(Task previous, ArchiveSnapshot? source, string? deviceId, CancellationTokenSource change)
    {
        var token = change.Token;
        try
        {
            await previous;
            if (token.IsCancellationRequested) return;
            await StopOutputAsync();
            if (!ReferenceEquals(preparedFor,source)) await ReleaseTrackAsync();
            if (source is null || token.IsCancellationRequested) return;
            if (loop is null)
            {
                loop = await open(source,token);
                preparedFor = source;
            }
            token.ThrowIfCancellationRequested();
            var track = loop;
            output = await Task.Run(() => create(track,deviceId),token);
            token.ThrowIfCancellationRequested();
            track.SetLevel(level);
            output.Start();
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                Trace.TraceWarning("Background music unavailable: " + ex.GetType().Name);
            await StopOutputAsync();
            await ReleaseTrackAsync();
        }
        finally
        {
            if (ReferenceEquals(pending,change)) pending = null;
            change.Dispose();
        }
    }

    private async Task StopOutputAsync()
    {
        var old = output;
        if (old is null) return;
        output = null;
        if (loop is not null)
        {
            loop.SetLevel(0);
            await Task.WhenAny(loop.Silent,Task.Delay(550));
        }
        try { await Task.Run(old.Dispose); }
        catch (Exception ex) { Trace.TraceWarning("Background output cleanup: " + ex.GetType().Name); }
    }

    private async Task ReleaseTrackAsync()
    {
        var old = loop;
        loop = null;
        preparedFor = null;
        if (old is null) return;
        try { await old.DisposeAsync(); }
        catch (Exception ex) { Trace.TraceWarning("Music preview cleanup: " + ex.GetType().Name); }
    }

    internal async Task WaitForSilenceAsync()
    {
        var track = loop;
        if (track is null) return;
        track.SetLevel(0);
        try
        {
            await track.DrainAsync();
        }
        catch (TimeoutException)
        {
            Update(null,true,0,null);
            await Ready;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!disposed)
        {
            Update(null,true,0,null);
            disposed = true;
        }
        await Ready;
    }
}

internal sealed class MusicOutput : BackgroundMusic.IOutput
{
    private readonly MMDevice endpoint;
    private readonly WasapiOut output;

    internal MusicOutput(LoopingPcm track,string? id)
    {
        using var enumerator = new MMDeviceEnumerator();
        endpoint = string.IsNullOrEmpty(id) ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render,Role.Multimedia)
            : enumerator.GetDevice(id);
        try
        {
            output = new WasapiOut(endpoint, AudioClientShareMode.Shared,true,50);
            try { output.Init(track.ToWaveProvider()); }
            catch { output.Dispose(); throw; }
        }
        catch { endpoint.Dispose(); throw; }
    }

    public void Start() => output.Play();
    public void Dispose()
    {
        try { output.Dispose(); }
        finally { endpoint.Dispose(); }
    }
}
