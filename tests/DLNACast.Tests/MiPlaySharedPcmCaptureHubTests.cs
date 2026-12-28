using System.Buffers.Binary;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using Xunit;

namespace DLNACast.Tests;

public sealed class MiPlaySharedPcmCaptureHubTests
{
    [Fact]
    public async Task Hub_SharesSingleCapture_RoutesChannels_AlignsJoin_AndStopsOnLastRelease()
    {
        var catalog = new FakeCaptureCatalog();
        var hub = new MiPlaySharedPcmCaptureHub(catalog);
        var srcA = new CaptureSelection.SystemMix("ep-a", "Endpoint A");
        var srcB = new CaptureSelection.SystemMix("ep-b", "Endpoint B");

        await using var leftBuffer = new PcmFrameBuffer(AudioChannelRoute.LeftAsMono, PcmFrameFormat.MiPlayAacEld);
        await using var rightBuffer = new PcmFrameBuffer(AudioChannelRoute.RightAsMono, PcmFrameFormat.MiPlayAacEld);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var leaseLeft = await hub.AcquireLeaseAsync(srcA, leftBuffer, cts.Token);

        var activeSource = Assert.Single(catalog.CreatedSources);
        Assert.Equal(1, activeSource.StartCount);
        Assert.Equal(0, activeSource.StopCount);

        // Pre-fill stale frame in leftBuffer before second speaker joins.
        var stale = new byte[leftBuffer.FrameByteCount];
        stale[0] = 0x7F;
        leftBuffer.Write(stale);
        Assert.Equal(1, leftBuffer.BufferedFrames);

        var leaseRight = await hub.AcquireLeaseAsync(srcA, rightBuffer, cts.Token);

        // Still only ONE underlying capture source, and stale backlog was trimmed.
        Assert.Single(catalog.CreatedSources);
        Assert.Equal(0, leftBuffer.BufferedFrames);
        Assert.Equal(0, rightBuffer.BufferedFrames);

        // Emit one stereo frame with Left = 1000, Right = -2000.
        var stereo = new byte[PcmFrameFormat.MiPlayAacEld.BytesPerFrame];
        for (var offset = 0; offset < stereo.Length; offset += 4)
        {
            BinaryPrimitives.WriteInt16LittleEndian(stereo.AsSpan(offset, 2), 1000);
            BinaryPrimitives.WriteInt16LittleEndian(stereo.AsSpan(offset + 2, 2), -2000);
        }
        activeSource.Emit(stereo);

        var leftFrame = await leftBuffer.ReadNextFrameOrSilenceOnStallAsync(500, cts.Token);
        var rightFrame = await rightBuffer.ReadNextFrameOrSilenceOnStallAsync(500, cts.Token);

        Assert.False(leftFrame.IsBufferUnderrunSilence);
        Assert.False(rightFrame.IsBufferUnderrunSilence);
        Assert.Equal((short)1000, BinaryPrimitives.ReadInt16LittleEndian(leftFrame.Bytes.AsSpan(0, 2)));
        Assert.Equal((short)1000, BinaryPrimitives.ReadInt16LittleEndian(leftFrame.Bytes.AsSpan(2, 2)));
        Assert.Equal((short)-2000, BinaryPrimitives.ReadInt16LittleEndian(rightFrame.Bytes.AsSpan(0, 2)));
        Assert.Equal((short)-2000, BinaryPrimitives.ReadInt16LittleEndian(rightFrame.Bytes.AsSpan(2, 2)));

        // Switching capture source switches the single shared capture cleanly.
        await leaseLeft.SwitchAsync(srcB, cts.Token);
        await leaseRight.SwitchAsync(srcB, cts.Token);
        Assert.Equal(2, catalog.CreatedSources.Count);
        Assert.Equal(1, catalog.CreatedSources[0].StopCount);
        Assert.Equal(1, catalog.CreatedSources[1].StartCount);
        Assert.Equal(0, catalog.CreatedSources[1].StopCount);

        // Disposing first lease keeps capture running; disposing last stops it.
        await leaseLeft.DisposeAsync();
        Assert.Equal(0, catalog.CreatedSources[1].StopCount);

        await leaseRight.DisposeAsync();
        Assert.Equal(1, catalog.CreatedSources[1].StopCount);
    }

    private sealed class FakeCaptureCatalog : IAudioSourceCatalog
    {
        public List<FakeCaptureSource> CreatedSources { get; } = [];

        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];

        public IAudioCaptureSource CreateCapture(CaptureSelection selection)
        {
            var src = new FakeCaptureSource(selection);
            CreatedSources.Add(src);
            return src;
        }
    }

    private sealed class FakeCaptureSource(CaptureSelection selection) : IAudioCaptureSource
    {
        private PcmFrameBuffer? _destination;

        public CaptureSelection Selection => selection;
        public bool IsRunning { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public CaptureHealth Health => new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed
        {
            add { }
            remove { }
        }

        public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
        {
            _destination = destination;
            IsRunning = true;
            StartCount++;
            return Task.CompletedTask;
        }

        public void Emit(byte[] pcm) => _destination!.Write(pcm);

        public Task StopAsync()
        {
            if (IsRunning)
            {
                IsRunning = false;
                StopCount++;
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => new(StopAsync());
    }
}
