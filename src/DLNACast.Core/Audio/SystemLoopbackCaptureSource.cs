using DLNACast.Core.Abstractions;
using DLNACast.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DLNACast.Core.Audio;

public sealed class SystemLoopbackCaptureSource(CaptureSelection.SystemMix selection) : IAudioCaptureSource
{
    // NAudio's default WasapiLoopbackCapture uses a 100 ms buffer (waking every
    // ~50 ms). Using a 10 ms loopback buffer cuts capture polling latency down
    // to ~5 ms without requiring event-driven loopback support.
    internal const int LowLatencyBufferMilliseconds = 10;

    private readonly CaptureSelection.SystemMix _selection = selection;
    private WasapiCapture? _capture;
    private MMDevice? _device;
    private CancellationTokenRegistration _cancellationRegistration;
    private int _stopping;
    private readonly CaptureHealthTracker _health = new();

    public CaptureSelection Selection => _selection;
    public bool IsRunning => _capture?.CaptureState == CaptureState.Capturing;
    public CaptureHealth Health => _health.Snapshot();
    public event EventHandler<Exception>? CaptureFailed;

    public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
    {
        if (_capture is not null)
        {
            throw new InvalidOperationException("捕获已经启动。");
        }

        using var enumerator = new MMDeviceEnumerator();
        _health.Reset();
        var device = enumerator.GetDevice(_selection.EndpointId);
        var assembler = new PcmFrameAssembler(destination);
        WasapiCapture capture;
        try
        {
            capture = new LowLatencyWasapiLoopbackCapture(device, LowLatencyBufferMilliseconds)
            {
                WaveFormat = new WaveFormat(
                    destination.Format.SampleRate,
                    destination.Format.BitsPerSample,
                    destination.Format.Channels)
            };
        }
        catch
        {
            device.Dispose();
            throw;
        }

        capture.DataAvailable += (_, args) =>
        {
            var pcm = args.Buffer.AsSpan(0, args.BytesRecorded);
            _health.Record(pcm);
            assembler.Push(pcm);
        };
        capture.RecordingStopped += (_, args) =>
        {
            if (args.Exception is not null && Volatile.Read(ref _stopping) == 0)
            {
                CaptureFailed?.Invoke(this, args.Exception);
            }
        };

        _device = device;
        _capture = capture;
        _cancellationRegistration = cancellationToken.Register(() => _ = StopAsync());
        try
        {
            capture.StartRecording();
        }
        catch
        {
            _cancellationRegistration.Dispose();
            _capture = null;
            capture.Dispose();
            _device = null;
            device.Dispose();
            throw;
        }
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0)
        {
            return Task.CompletedTask;
        }

        try
        {
            _cancellationRegistration.Dispose();
            _capture?.StopRecording();
            _capture?.Dispose();
            _capture = null;
            _device?.Dispose();
            _device = null;
        }
        finally
        {
            Interlocked.Exchange(ref _stopping, 0);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private sealed class LowLatencyWasapiLoopbackCapture(
        MMDevice captureDevice,
        int audioBufferMillisecondsLength)
        : WasapiCapture(captureDevice, useEventSync: false, audioBufferMillisecondsLength)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
            AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
    }
}
