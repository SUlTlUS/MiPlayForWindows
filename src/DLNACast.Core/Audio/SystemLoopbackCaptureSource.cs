using System.Runtime.InteropServices;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DLNACast.Core.Audio;

public sealed class SystemLoopbackCaptureSource(CaptureSelection.SystemMix selection) : IAudioCaptureSource
{
    // A 100 ms WASAPI shared-mode ring buffer prevents silent frame drops when
    // OS scheduling jitters, while polling every 2 ms with a high-resolution
    // waitable timer keeps capture latency low (~1-2 ms average).
    internal const int RingBufferMilliseconds = 100;
    internal const int PollIntervalMilliseconds = 2;

    private readonly CaptureSelection.SystemMix _selection = selection;
    private MMDevice? _device;
    private AudioClient? _audioClient;
    private AudioCaptureClient? _captureClient;
    private CancellationTokenSource? _lifetime;
    private Task? _captureLoop;
    private int _stopping;
    private readonly CaptureHealthTracker _health = new();

    public CaptureSelection Selection => _selection;
    public bool IsRunning => _captureLoop is { IsCompleted: false };
    public CaptureHealth Health => _health.Snapshot();
    public event EventHandler<Exception>? CaptureFailed;

    public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
    {
        if (_captureLoop is not null)
        {
            throw new InvalidOperationException("捕获已经启动。");
        }

        using var enumerator = new MMDeviceEnumerator();
        _health.Reset();
        var device = enumerator.GetDevice(_selection.EndpointId);
        AudioClient? audioClient = null;
        AudioCaptureClient? captureClient = null;
        CancellationTokenSource? lifetime = null;

        try
        {
            var waveFormat = new WaveFormat(
                destination.Format.SampleRate,
                destination.Format.BitsPerSample,
                destination.Format.Channels);
            audioClient = device.AudioClient;
            audioClient.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback |
                AudioClientStreamFlags.AutoConvertPcm |
                AudioClientStreamFlags.SrcDefaultQuality,
                RingBufferMilliseconds * 10_000L,
                0,
                waveFormat,
                Guid.Empty);
            captureClient = audioClient.AudioCaptureClient;
            audioClient.Start();

            lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var assembler = new PcmFrameAssembler(destination);
            var blockAlign = waveFormat.BlockAlign;
            var loopToken = lifetime.Token;

            _device = device;
            _audioClient = audioClient;
            _captureClient = captureClient;
            _lifetime = lifetime;
            _captureLoop = Task.Run(
                () => CaptureLoopAsync(captureClient, blockAlign, assembler, loopToken),
                loopToken);
        }
        catch
        {
            try { audioClient?.Stop(); } catch { }
            captureClient?.Dispose();
            audioClient?.Dispose();
            lifetime?.Dispose();
            device.Dispose();
            _device = null;
            _audioClient = null;
            _captureClient = null;
            _lifetime = null;
            _captureLoop = null;
            throw;
        }

        return Task.CompletedTask;
    }

    private async Task CaptureLoopAsync(
        AudioCaptureClient captureClient,
        int blockAlign,
        PcmFrameAssembler assembler,
        CancellationToken cancellationToken)
    {
        using var _ = AudioThreadPriorityScope.TryEnterProAudio();
        var scratch = Array.Empty<byte>();
        var pollInterval = TimeSpan.FromMilliseconds(PollIntervalMilliseconds);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                while (captureClient.GetNextPacketSize() > 0)
                {
                    var dataPtr = captureClient.GetBuffer(out var framesAvailable, out var flags);
                    try
                    {
                        if (framesAvailable > 0)
                        {
                            var byteCount = framesAvailable * blockAlign;
                            if (scratch.Length < byteCount)
                            {
                                scratch = new byte[byteCount];
                            }
                            if (flags.HasFlag(AudioClientBufferFlags.Silent) || dataPtr == IntPtr.Zero)
                            {
                                Array.Clear(scratch, 0, byteCount);
                            }
                            else
                            {
                                Marshal.Copy(dataPtr, scratch, 0, byteCount);
                            }
                            var pcm = scratch.AsSpan(0, byteCount);
                            _health.Record(pcm);
                            assembler.Push(pcm);
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(framesAvailable);
                    }
                }

                await HighResolutionDelay.DelayAsync(pollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Volatile.Read(ref _stopping) == 0)
        {
            CaptureFailed?.Invoke(this, ex);
        }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0)
        {
            return;
        }

        try
        {
            var lifetime = Interlocked.Exchange(ref _lifetime, null);
            var captureLoop = Interlocked.Exchange(ref _captureLoop, null);
            var audioClient = Interlocked.Exchange(ref _audioClient, null);
            var captureClient = Interlocked.Exchange(ref _captureClient, null);
            var device = Interlocked.Exchange(ref _device, null);

            if (lifetime is not null)
            {
                try { lifetime.Cancel(); } catch { }
            }
            if (captureLoop is not null)
            {
                try { await captureLoop.ConfigureAwait(false); } catch { }
            }
            if (audioClient is not null)
            {
                try { audioClient.Stop(); } catch { }
            }

            captureClient?.Dispose();
            audioClient?.Dispose();
            device?.Dispose();
            lifetime?.Dispose();
        }
        finally
        {
            Interlocked.Exchange(ref _stopping, 0);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
