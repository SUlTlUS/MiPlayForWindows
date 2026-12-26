using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Dlna;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;

namespace DLNACast.Tests;

public sealed class MiPlayVirtualReceiverLoopbackTests
{
    [Fact]
    public async Task VirtualReceiverEndToEndStreamingValidatesProtocolAdtsAndLowLatency()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var receiver = new StrictVirtualMiPlayReceiver();
        var receiverTask = receiver.RunAsync(timeout.Token);

        var catalog = new SyntheticToneCatalog();
        var runner = new MiPlayLegacySystemAudioSessionRunner(catalog, receiver.ControlPort);
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);

        var endpoint = new Uri($"http://127.0.0.2:{receiver.ControlPort}/control");
        var service = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", endpoint, endpoint, endpoint);
        var renderer = new RendererDevice(
            "uuid:virtual-miplay-lx06",
            "Virtual LX06",
            "Tests",
            "LX06",
            IPAddress.Parse("127.0.0.2"),
            endpoint,
            service,
            service,
            service,
            "http-get:*:*:*");
        var request = new MiPlaySystemAudioRequest(
            renderer,
            new CaptureSelection.SystemMix("synthetic", "Synthetic 48kHz tone"),
            MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath(),
            PlaybackDelayMicroseconds: 0);

        MiPlayCastDiagnostics? latestStreamingDiagnostics = null;
        double overallMinSendGapMs = double.PositiveInfinity;
        var seenStreaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transmitter.DiagnosticsChanged += (_, d) =>
        {
            if (d.MinimumMediaSendGapMilliseconds > 0)
            {
                overallMinSendGapMs = Math.Min(overallMinSendGapMs, d.MinimumMediaSendGapMilliseconds);
            }
            if (d.State == MiPlayCastState.Streaming)
            {
                latestStreamingDiagnostics = d;
                seenStreaming.TrySetResult();
            }
        };

        try
        {
            await transmitter.StartAsync(request, timeout.Token);
            await seenStreaming.Task.WaitAsync(timeout.Token);

            // Stream ~1.6 seconds of live paced audio (approx. 75 AAC access units).
            await Task.Delay(TimeSpan.FromMilliseconds(1_600), timeout.Token);

            await transmitter.StopAsync();
        }
        finally
        {
            await receiver.StopAsync();
            try
            {
                await receiverTask.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }

        Assert.True(receiver.SetMediaInfoObserved, "Receiver must observe 0x0012 SetMediaInfo.");
        Assert.True(receiver.RtpPacketCount >= 40, $"Expected >=40 RTP packets, got {receiver.RtpPacketCount}.");
        Assert.True(receiver.ValidAdtsAccessUnits.Count >= 40,
            $"Expected >=40 valid normalized ADTS access units, got {receiver.ValidAdtsAccessUnits.Count}.");
        Assert.True(receiver.ContiguousRtpSequences, "RTP sequence numbers must be contiguous.");
        Assert.True(receiver.AllMpegTsPacketsSynced, "All MPEG-TS packets must be 188-byte aligned with 0x47 sync.");
        Assert.NotNull(latestStreamingDiagnostics);
        var timeOffsetToFirstRtpMs =
            (receiver.FirstRtpReceivedTimestamp - receiver.TimeOffsetReceivedTimestamp) *
            1_000d / Stopwatch.Frequency;
        Console.WriteLine(
            $"[VirtualLX06] accessUnits={latestStreamingDiagnostics!.AccessUnits}, " +
            $"rtpFrames={latestStreamingDiagnostics.RtpFrames}, " +
            $"validAdts={receiver.ValidAdtsAccessUnits.Count}, " +
            $"timeOffsetToFirstRtpMs={timeOffsetToFirstRtpMs:F2}ms, " +
            $"encodedAgeMin={latestStreamingDiagnostics.MinimumEncodedAccessUnitAgeMilliseconds:F2}ms, " +
            $"encodedAgeMax={latestStreamingDiagnostics.MaximumEncodedAccessUnitAgeMilliseconds:F2}ms, " +
            $"sendGapMin={latestStreamingDiagnostics.MinimumMediaSendGapMilliseconds:F2}ms, " +
            $"overallMinSendGapMs={overallMinSendGapMs:F2}ms, " +
            $"sendGapMax={latestStreamingDiagnostics.MaximumMediaSendGapMilliseconds:F2}ms, " +
            $"overruns={latestStreamingDiagnostics.Overruns}, " +
            $"underruns={latestStreamingDiagnostics.Underruns}, " +
            $"starvations={latestStreamingDiagnostics.AccessUnitBufferStarvations}");
        var isCi = string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
        var maxTimeOffsetToFirstRtpMs = isCi ? 80.0 : 25.0;
        var maxSendGapMs = isCi ? 120.0 : 40.0;

        Assert.True(
            receiver.TimeOffsetReceivedTimestamp > 0 && receiver.FirstRtpReceivedTimestamp > 0,
            "Receiver must record both TIME_OFFSET and first RTP timestamps.");
        Assert.True(
            timeOffsetToFirstRtpMs < maxTimeOffsetToFirstRtpMs,
            $"Expected TIME_OFFSET -> first RTP < {maxTimeOffsetToFirstRtpMs:F0} ms so frames arrive on time at TIME_OFFSET=0, " +
            $"got {timeOffsetToFirstRtpMs:F2} ms.");
        Assert.True(
            latestStreamingDiagnostics!.MaximumEncodedAccessUnitAgeMilliseconds < 180,
            $"Expected MaximumEncodedAccessUnitAgeMilliseconds < 180 ms, got " +
            $"{latestStreamingDiagnostics.MaximumEncodedAccessUnitAgeMilliseconds:F2} ms " +
            $"(min={latestStreamingDiagnostics.MinimumEncodedAccessUnitAgeMilliseconds:F2} ms, " +
            $"sendGapMax={latestStreamingDiagnostics.MaximumMediaSendGapMilliseconds:F2} ms, " +
            $"starvations={latestStreamingDiagnostics.AccessUnitBufferStarvations}).");
        // Confirm the warm startup runway bursts out immediately to fill the
        // receiver jitter buffer instead of starving at 21 ms cadence from AU 0.
        Assert.True(
            overallMinSendGapMs < 10,
            $"Expected initial warm burst overallMinSendGapMs < 10 ms, got " +
            $"{overallMinSendGapMs:F2} ms.");
        Assert.True(
            latestStreamingDiagnostics.MaximumMediaSendGapMilliseconds < maxSendGapMs,
            $"Expected MaximumMediaSendGapMilliseconds < {maxSendGapMs:F0} ms, got " +
            $"{latestStreamingDiagnostics.MaximumMediaSendGapMilliseconds:F2} ms.");
    }

    private sealed class SyntheticToneCatalog : IAudioSourceCatalog
    {
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => new PacedSineCaptureSource(selection);
    }

    private sealed class PacedSineCaptureSource(CaptureSelection selection) : IAudioCaptureSource
    {
        private readonly CaptureHealthTracker _health = new();
        private CancellationTokenSource? _cts;
        private Task? _loop;

        public CaptureSelection Selection { get; } = selection;
        public bool IsRunning => _loop is { IsCompleted: false };
        public CaptureHealth Health => _health.Snapshot();
        public event EventHandler<Exception>? CaptureFailed
        {
            add { }
            remove { }
        }

        public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = _cts.Token;
            var sampleRate = destination.Format.SampleRate;
            var chunkFrames = sampleRate / 100; // 10 ms packets (480 stereo frames)
            var chunkBytes = chunkFrames * destination.Format.Channels * destination.Format.BytesPerSample;
            var assembler = new PcmFrameAssembler(destination);
            var sampleIndex = 0L;

            _loop = Task.Run(async () =>
            {
                var buffer = new byte[chunkBytes];
                var nextTick = Stopwatch.GetTimestamp();
                var intervalTicks = Stopwatch.Frequency * chunkFrames / sampleRate;
                while (!token.IsCancellationRequested)
                {
                    var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(buffer.AsSpan());
                    for (var i = 0; i < chunkFrames; i++)
                    {
                        var v = (short)Math.Round(Math.Sin(2 * Math.PI * 440.0 * sampleIndex / sampleRate) * 12_000);
                        samples[i * 2] = v;
                        samples[i * 2 + 1] = v;
                        sampleIndex++;
                    }
                    _health.Record(buffer);
                    assembler.Push(buffer);

                    nextTick += intervalTicks;
                    var now = Stopwatch.GetTimestamp();
                    if (nextTick > now)
                    {
                        try
                        {
                            await HighResolutionDelay.DelayAsync(
                                TimeSpan.FromSeconds((nextTick - now) / (double)Stopwatch.Frequency),
                                token);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                    else
                    {
                        nextTick = now;
                    }
                }
            }, token);

            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            _cts?.Cancel();
            if (_loop is not null)
            {
                try { await _loop; }
                catch (OperationCanceledException) { }
                _loop = null;
            }
            _cts?.Dispose();
            _cts = null;
        }

        public async ValueTask DisposeAsync() => await StopAsync();
    }

    /// <summary>
    /// Strict-contract virtual MiPlay receiver on 127.0.0.2 that speaks the
    /// exact legacy MiPlay bootstrap, playback control, 3 reverse TCP sockets,
    /// RTSP handshake, and RTP/MPEG-TS/PES/ADTS media validation pipeline.
    /// </summary>
    private sealed class StrictVirtualMiPlayReceiver : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly MiPlayAdtsStreamParser _adtsParser = new();
        private readonly MemoryStream _pesAccumulator = new();
        private ushort? _lastRtpSequence;

        public StrictVirtualMiPlayReceiver()
        {
            _listener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
            _listener.Start(4);
            ControlPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public int ControlPort { get; }
        public bool SetMediaInfoObserved { get; private set; }
        public long TimeOffsetReceivedTimestamp { get; private set; }
        public long FirstRtpReceivedTimestamp { get; private set; }
        public int RtpPacketCount { get; private set; }
        public bool ContiguousRtpSequences { get; private set; } = true;
        public bool AllMpegTsPacketsSynced { get; private set; } = true;
        public List<byte[]> ValidAdtsAccessUnits { get; } = [];

        public Task StopAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            return Task.CompletedTask;
        }

        public async Task RunAsync(CancellationToken externalToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(externalToken, _stop.Token);
            var ct = linked.Token;

            using var controlClient = await _listener.AcceptTcpClientAsync(ct);
            controlClient.NoDelay = true;
            await using var controlStream = controlClient.GetStream();

            // 1. Send initial 0x0028 legacy challenge (16 ASCII digits).
            var challenge = "1234567890123456"u8.ToArray();
            await WriteCommandAsync(controlStream, MiPlayProtocolConstants.LegacySafetyChallengeCommand, 1, challenge, ct);

            // 2. Drive bootstrap and playback control up to Open (0x0000 seq 14).
            var openPort = 0;
            var openAddress = IPAddress.Parse("127.0.0.2");
            while (openPort == 0)
            {
                var frame = await ReadCommandAsync(controlStream, ct);
                switch (frame.Command)
                {
                    case MiPlayProtocolConstants.NativeSourceVersionCommand:
                        Assert.Equal(MiPlayLegacyAudioSourceSession.NativeVersionSequence, frame.Sequence);
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.NativeSourceVersionAcknowledgementCommand, frame.Sequence, "1.0.1\0"u8.ToArray(), ct);
                        break;
                    case MiPlayProtocolConstants.LegacySafetyAcknowledgementCommand:
                        // Accepted HMAC-SHA1 challenge response.
                        break;
                    case MiPlayProtocolConstants.GetDeviceInfoCommand:
                        var info = MiPlayLegacyDeviceInfoPayloadCodec.Encode(
                            [new KeyValuePair<string, string>("name", "Virtual LX06")]);
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.GetDeviceInfoAcknowledgementCommand, frame.Sequence, info, ct);
                        break;
                    case MiPlayProtocolConstants.SetLocalDeviceInfoCommand:
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.SetLocalDeviceInfoAcknowledgementCommand, frame.Sequence, [], ct);
                        break;
                    case MiPlayProtocolConstants.GetMirrorModeCommand:
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.GetMirrorModeAcknowledgementCommand, frame.Sequence, MiPlayLegacyStatusScalarCodec.Encode(1), ct);
                        break;
                    case MiPlayProtocolConstants.GetVolumeCommand:
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.GetVolumeAcknowledgementCommand, frame.Sequence, MiPlayLegacyStatusScalarCodec.Encode(50), ct);
                        break;
                    case MiPlayProtocolConstants.GetStateCommand:
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.GetStateAcknowledgementCommand, frame.Sequence, MiPlayLegacyStatusScalarCodec.Encode(0), ct);
                        break;
                    case MiPlayProtocolConstants.GetMediaInfoCommand:
                        // Real receivers may omit 0x0015 (mirror mode 2); do not send a late reply
                        // after the bootstrap phase has already transitioned to playback control.
                        break;
                    case MiPlayProtocolConstants.HeartbeatCommand:
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, frame.Sequence, [], ct);
                        break;
                    case MiPlayProtocolConstants.SetPlaySourceCommand:
                        // Real LX06 does not require/expect a 0x0041 reply before Open;
                        // post-Open control strictly rejects an unexpected 0x0041 seq 13.
                        break;
                    case MiPlayProtocolConstants.OpenDeviceCommand:
                        Assert.Equal(MiPlayLegacyPlaybackControlSession.OpenSequence, frame.Sequence);
                        var urlText = Encoding.UTF8.GetString(frame.Payload).TrimEnd('\0');
                        var uri = new Uri(urlText);
                        openAddress = IPAddress.Parse(uri.Host);
                        openPort = uri.Port;
                        break;
                    default:
                        throw new InvalidOperationException($"Unexpected command 0x{frame.Command:X4} seq {frame.Sequence}");
                }
            }

            // 3. Open the 3 reverse TCP connections (RTSP, auxiliary, audio media).
            using var rtspClient = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await rtspClient.ConnectAsync(openAddress, openPort, ct);
            using var auxClient = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await auxClient.ConnectAsync(openAddress, openPort, ct);
            using var audioClient = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await audioClient.ConnectAsync(openAddress, openPort, ct);

            await using var rtspStream = rtspClient.GetStream();
            await using var audioStream = audioClient.GetStream();

            var mediaReadTask = ReadMediaStreamAsync(audioStream, controlStream, ct);
            var controlLoopTask = ReadPostOpenControlAsync(controlStream, ct);
            var rtspTask = RunRtspReceiverAsync(rtspStream, ct);

            try
            {
                await Task.WhenAll(mediaReadTask, controlLoopTask, rtspTask);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (IOException) when (ct.IsCancellationRequested) { }
            catch (EndOfStreamException) { }
        }

        private async Task RunRtspReceiverAsync(NetworkStream rtspStream, CancellationToken ct)
        {
            var buf = new List<byte>();
            async Task<MiPlayRtspWireMessage> ReadRtspAsync()
            {
                var temp = new byte[4096];
                while (true)
                {
                    if (buf.Count > 0)
                    {
                        var span = buf.ToArray().AsSpan();
                        if (MiPlayRtspWireMessageCodec.TryDecode(span, out var msg, out var consumed) && msg is not null)
                        {
                            buf.RemoveRange(0, consumed);
                            return msg;
                        }
                    }
                    var read = await rtspStream.ReadAsync(temp, ct);
                    if (read == 0) throw new EndOfStreamException("RTSP closed.");
                    buf.AddRange(temp.AsSpan(0, read));
                }
            }

            static byte[] Encode(string startLine, int cseq, string? session = null, string body = "")
            {
                var bodyBytes = Encoding.ASCII.GetBytes(body);
                var headers = new List<MiPlayRtspWireHeader>
                {
                    new("Date", DateTimeOffset.UtcNow.ToString("R")),
                    new("CSeq", cseq.ToString()),
                };
                if (session is not null)
                {
                    headers.Add(new("Session", session));
                }
                if (bodyBytes.Length > 0)
                {
                    headers.Add(new("Content-Type", "text/parameters"));
                    headers.Add(new("Content-Length", bodyBytes.Length.ToString()));
                }
                return MiPlayRtspWireMessageCodec.Encode(startLine, headers, bodyBytes);
            }

            // Source sends OPTIONS CSeq 1; reply 200 OK CSeq 1 and send receiver OPTIONS CSeq 1 with required WFD headers.
            var srcOptions = await ReadRtspAsync();
            Assert.StartsWith("OPTIONS ", srcOptions.StartLine);
            await rtspStream.WriteAsync(Encode("RTSP/1.0 200 OK", 1), ct);
            await rtspStream.WriteAsync(
                MiPlayRtspWireMessageCodec.Encode(
                    "OPTIONS * RTSP/1.0",
                    [
                        new("Date", DateTimeOffset.UtcNow.ToString("R")),
                        new("CSeq", "1"),
                        new("Require", "org.wfa.wfd1.0"),
                        new("lib_version", "1.0.0"),
                    ],
                    []),
                ct);

            // Read receiver OPTIONS 200 OK and source GET_PARAMETER CSeq 2.
            var msg1 = await ReadRtspAsync();
            var msg2 = await ReadRtspAsync();
            var getParams = msg1.StartLine.StartsWith("GET_PARAMETER ") ? msg1 : msg2;
            Assert.StartsWith("GET_PARAMETER ", getParams.StartLine);

            const string capabilities =
                "wfd_video_formats: none\r\n" +
                "wfd_audio_codecs: AAC 00000001 00\r\n" +
                "wfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
            await rtspStream.WriteAsync(Encode("RTSP/1.0 200 OK", 2, body: capabilities), ct);

            // Source SET_PARAMETER CSeq 3 (selected params).
            var setParams = await ReadRtspAsync();
            Assert.StartsWith("SET_PARAMETER ", setParams.StartLine);
            await rtspStream.WriteAsync(Encode("RTSP/1.0 200 OK", 3), ct);

            // Source SET_PARAMETER CSeq 4 (wfd_trigger_method: SETUP).
            var triggerSetup = await ReadRtspAsync();
            Assert.StartsWith("SET_PARAMETER ", triggerSetup.StartLine);
            await rtspStream.WriteAsync(Encode("RTSP/1.0 200 OK", 4), ct);

            // Receiver initiates SETUP CSeq 2.
            var setupHeaders = new List<MiPlayRtspWireHeader>
            {
                new("CSeq", "2"),
                new("Transport", "RTP/AVP/TCP;interleaved=0-1;unicast;client_port=15550-15551"),
            };
            await rtspStream.WriteAsync(
                MiPlayRtspWireMessageCodec.Encode("SETUP rtsp://127.0.0.2/wfd1.0/streamid=0 RTSP/1.0", setupHeaders, []),
                ct);
            var setupResp = await ReadRtspAsync();
            Assert.StartsWith("RTSP/1.0 200 OK", setupResp.StartLine);
            var sessionHeader = setupResp.GetHeader("Session")!;
            var sessionId = sessionHeader.Split(';')[0];

            // Receiver initiates PLAY CSeq 3.
            await rtspStream.WriteAsync(Encode("PLAY rtsp://127.0.0.2/wfd1.0/streamid=0 RTSP/1.0", 3, sessionId), ct);

            // Source sends PLAY 200 OK and CSeq 5 TIME_OFFSET (in either read order).
            var playResp = await ReadRtspAsync();
            var timeOffsetReq = await ReadRtspAsync();
            if (playResp.StartLine.StartsWith("TIME_OFFSET "))
            {
                (playResp, timeOffsetReq) = (timeOffsetReq, playResp);
            }
            Assert.StartsWith("RTSP/1.0 200 OK", playResp.StartLine);
            Assert.StartsWith("TIME_OFFSET ", timeOffsetReq.StartLine);
            TimeOffsetReceivedTimestamp = Stopwatch.GetTimestamp();
            await rtspStream.WriteAsync(Encode("RTSP/1.0 200 OK", 5), ct);

            // Drain any runtime RTSP requests until stopped.
            while (!ct.IsCancellationRequested)
            {
                var runtimeMsg = await ReadRtspAsync();
                if (runtimeMsg.StartLine.StartsWith("TIME_OFFSET ") &&
                    int.TryParse(runtimeMsg.GetHeader("CSeq"), out var runtimeCSeq))
                {
                    await rtspStream.WriteAsync(Encode("RTSP/1.0 200 OK", runtimeCSeq), ct);
                }
            }
        }

        private async Task ReadPostOpenControlAsync(NetworkStream controlStream, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await ReadCommandAsync(controlStream, ct);
                switch (frame.Command)
                {
                    case MiPlayProtocolConstants.SetMediaInfoCommand:
                        SetMediaInfoObserved = true;
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.SetMediaInfoAcknowledgementCommand, frame.Sequence, [], ct);
                        break;
                    case MiPlayProtocolConstants.HeartbeatCommand:
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, frame.Sequence, [], ct);
                        break;
                    case MiPlayProtocolConstants.CloseDeviceCommand:
                        await WriteCommandAsync(controlStream, MiPlayProtocolConstants.CloseDeviceAcknowledgementCommand, frame.Sequence, [], ct);
                        return;
                }
            }
        }

        private async Task ReadMediaStreamAsync(
            NetworkStream audioStream,
            NetworkStream controlStream,
            CancellationToken ct)
        {
            var header = new byte[MiPlayWfdInterleavedFrameCodec.HeaderLength];
            var readySent = false;
            while (!ct.IsCancellationRequested)
            {
                await ReadExactAsync(audioStream, header, ct);
                if (header[0] != MiPlayProtocolConstants.CommandFrameMagic)
                {
                    throw new InvalidDataException($"Expected '$' framing byte, got 0x{header[0]:X2}.");
                }
                var payloadLength = (header[1] << 16) | (header[2] << 8) | header[3];
                var rtpPacket = new byte[payloadLength];
                await ReadExactAsync(audioStream, rtpPacket, ct);

                if (rtpPacket.Length < MiPlayProtocolConstants.RtpHeaderLength ||
                    rtpPacket.Length > MiPlayProtocolConstants.MaximumRtpPacketLength)
                {
                    throw new InvalidDataException($"RTP packet length {rtpPacket.Length} out of range.");
                }
                var payloadType = (byte)(rtpPacket[1] & 0x7f);
                Assert.Equal(MiPlayProtocolConstants.MpegTsRtpPayloadType, payloadType);
                var rtpSeq = BinaryPrimitives.ReadUInt16BigEndian(rtpPacket.AsSpan(2, 2));
                if (_lastRtpSequence is { } prev && (ushort)(prev + 1) != rtpSeq)
                {
                    ContiguousRtpSequences = false;
                }
                _lastRtpSequence = rtpSeq;
                if (FirstRtpReceivedTimestamp == 0)
                {
                    FirstRtpReceivedTimestamp = Stopwatch.GetTimestamp();
                }
                RtpPacketCount++;

                var tsSpan = rtpPacket.AsSpan(MiPlayProtocolConstants.RtpHeaderLength);
                if (tsSpan.Length % MiPlayProtocolConstants.MpegTsPacketLength != 0)
                {
                    AllMpegTsPacketsSynced = false;
                    continue;
                }

                for (var offset = 0; offset < tsSpan.Length; offset += MiPlayProtocolConstants.MpegTsPacketLength)
                {
                    var packet = tsSpan.Slice(offset, MiPlayProtocolConstants.MpegTsPacketLength);
                    if (packet[0] != 0x47)
                    {
                        AllMpegTsPacketsSynced = false;
                        continue;
                    }

                    var pid = ((packet[1] & 0x1f) << 8) | packet[2];
                    if (pid != MiPlayMpegTsAudioMuxer.AudioPid)
                    {
                        continue;
                    }

                    var pusi = (packet[1] & 0x40) != 0;
                    var afc = (packet[3] >> 4) & 0x03;
                    var payloadOffset = 4;
                    if (afc == 3)
                    {
                        payloadOffset += 1 + packet[4];
                    }
                    else if (afc != 1)
                    {
                        continue;
                    }

                    if (pusi)
                    {
                        FlushPesBuffer();
                    }

                    if (payloadOffset < packet.Length)
                    {
                        _pesAccumulator.Write(packet[payloadOffset..]);
                    }
                }

                if (!readySent && ValidAdtsAccessUnits.Count > 0)
                {
                    readySent = true;
                    // Send first-audiopcm=1 and state=2 notifications matching LX06.
                    await WriteCommandAsync(controlStream, MiPlayProtocolConstants.NotifyCommand, 0x0029, EncodeByteNotify("first-audiopcm", 1), ct);
                    await WriteCommandAsync(controlStream, MiPlayProtocolConstants.NotifyCommand, 0x002B, EncodeByteNotify("state", 2), ct);
                }
            }
        }

        private void FlushPesBuffer()
        {
            if (_pesAccumulator.Length == 0) return;
            var pes = _pesAccumulator.ToArray();
            _pesAccumulator.SetLength(0);

            if (pes.Length >= 9 && pes[0] == 0x00 && pes[1] == 0x00 && pes[2] == 0x01)
            {
                var pesHeaderDataLength = pes[8];
                var adtsStart = 9 + pesHeaderDataLength;
                if (adtsStart < pes.Length)
                {
                    var units = _adtsParser.Push(pes.AsSpan(adtsStart));
                    foreach (var unit in units)
                    {
                        ValidAdtsAccessUnits.Add(unit);
                    }
                }
            }
        }

        private static byte[] EncodeByteNotify(string label, byte value)
        {
            var labelBytes = Encoding.ASCII.GetBytes(label);
            var payload = new byte[1 + labelBytes.Length + 2];
            payload[0] = (byte)labelBytes.Length;
            labelBytes.CopyTo(payload, 1);
            payload[1 + labelBytes.Length] = MiPlayNotifyPayloadCodec.ByteValueType;
            payload[2 + labelBytes.Length] = value;
            return payload;
        }

        private static async Task<MiPlayCommandFrame> ReadCommandAsync(NetworkStream stream, CancellationToken ct)
        {
            var header = new byte[MiPlayProtocolConstants.CommandHeaderLength];
            await ReadExactAsync(stream, header, ct);
            var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5, 4));
            var full = new byte[header.Length + payloadLength];
            header.CopyTo(full, 0);
            if (payloadLength > 0)
            {
                await ReadExactAsync(stream, full.AsMemory(header.Length), ct);
            }
            Assert.True(MiPlayCommandFrameCodec.TryDecode(full, out var frame, out var consumed) &&
                        frame is not null && consumed == full.Length);
            return frame!;
        }

        private static Task WriteCommandAsync(NetworkStream stream, ushort command, ushort sequence, byte[] payload, CancellationToken ct) =>
            stream.WriteAsync(MiPlayCommandFrameCodec.Encode(command, sequence, payload), ct).AsTask();

        private static async Task ReadExactAsync(NetworkStream stream, Memory<byte> destination, CancellationToken ct)
        {
            var readTotal = 0;
            while (readTotal < destination.Length)
            {
                var read = await stream.ReadAsync(destination[readTotal..], ct);
                if (read == 0) throw new EndOfStreamException();
                readTotal += read;
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
