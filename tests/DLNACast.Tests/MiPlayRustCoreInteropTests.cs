using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Streaming;

namespace DLNACast.Tests;

public sealed class MiPlayRustCoreInteropTests
{
    [Fact]
    public void RustCore_LoadsAndReportsAbiVersion()
    {
        Assert.True(MiPlayRustCore.IsAvailable);
        Assert.Equal(0x0002_0000u, MiPlayRustCore.GetAbiVersion());
    }

    [Fact]
    public void RustCore_NegotiatesLegacyLx06AndHyperOsV2Lpcm()
    {
        var lx06 = MiPlayRustCore.NegotiateAudioFormat(
            "wfd_audio_codecs: AAC 00000001 00\r\nwfd_video_formats: none\r\n",
            MiPlayAudioCodecPreference.AutoPreferLowLatency);
        Assert.Equal(MiPlayAudioEncodeType.Aac, lx06.EncodeType);
        Assert.Equal(48_000, lx06.SampleRate);
        Assert.False(lx06.UseV2Header);
        Assert.Equal("AAC 00000001 00", lx06.LegacyToken);

        var v2 = MiPlayRustCore.NegotiateAudioFormat(
            "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\n",
            MiPlayAudioCodecPreference.AutoPreferLowLatency);
        Assert.Equal(MiPlayAudioEncodeType.Lpcm, v2.EncodeType);
        Assert.Equal(48_000, v2.SampleRate);
        Assert.True(v2.UseV2Header);
        Assert.Equal("wfd_audio_codecs_v2: 0 1", v2.ToHeaderLine());
    }

    [Fact]
    public void RustCore_MuxesAacAndLpcmMpegTsMatchingHyperOs2()
    {
        var adts = new byte[16];
        adts[0] = 0xFF;
        adts[1] = 0xF1;
        var aacTs = MiPlayRustCore.MuxAdtsToTs(adts, 9_000, 9_000);
        Assert.Equal(4 * 188, aacTs.Length);
        Assert.Equal(MiPlayMpegTsAudioMuxer.AacStreamType, aacTs[188 + 5 + 12]);

        var pcm = new byte[16];
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(0, 2), 0x1234);
        var lpcmTs = MiPlayRustCore.MuxLpcmToTs(pcm, 48_000, 9_000, 9_000);
        Assert.Equal(4 * 188, lpcmTs.Length);
        Assert.Equal(MiPlayMpegTsAudioMuxer.LpcmStreamType, lpcmTs[188 + 5 + 12]);
        Assert.Equal(new byte[] { 0x83, 0x02, 0x46, 0x2F }, lpcmTs.AsSpan(188 + 5 + 17, 4).ToArray());

        var audioPkt = lpcmTs.AsSpan(3 * 188, 188);
        var pesStart = 5 + audioPkt[4];
        Assert.Equal(MiPlayMpegTsAudioMuxer.PrivateStream1Id, audioPkt[pesStart + 3]);
        Assert.Equal(0xA0, audioPkt[pesStart + 16]);
        Assert.Equal(0x12, audioPkt[pesStart + 20]);
        Assert.Equal(0x34, audioPkt[pesStart + 21]);
    }

    [Fact]
    public void RustCore_ClockSyncTracksDriftOverFfi()
    {
        using var sync = new MiPlayRustClockSync(16, 2);
        for (var sec = 0L; sec < 6; sec++)
        {
            var t1 = sec * 1_000_000L;
            var offset = 4_000L + (sec * 100L);
            sync.AddSample(t1, t1 + offset + 5_000, t1 + offset + 5_100, t1 + 10_200);
            sync.AddSample(t1, t1 + offset + 100, t1 + offset + 150, t1 + 250);
        }

        Assert.InRange(sync.DriftPpm, 95.0, 105.0);
        var projected = sync.CalculateSyncedTimeUs(10_000_000);
        Assert.InRange(projected, 10_000_000 + 5_000 - 20, 10_000_000 + 5_000 + 20);
    }

    [Fact]
    [Trait("Category", "LocalOnly")]
    public async Task RustCore_LiveStreamEngine_NegotiatesV2LpcmAndSendsRtpOverTcp()
    {
        using var engine = new MiPlayRustStreamEngine(
            IPAddress.Loopback,
            advertiseV2: true,
            preference: MiPlayAudioCodecPreference.AutoPreferLowLatency,
            initialTimeOffsetUs: 0);
        engine.Start();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, engine.ControlPort);
        await using var stream = client.GetStream();
        stream.ReadTimeout = 5000;
        var rxBuf = new List<byte>();

        string ReadNextRtspText()
        {
            var tmp = new byte[2048];
            while (true)
            {
                var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rxBuf);
                var headerEnd = span.IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    var head = Encoding.ASCII.GetString(span[..headerEnd]);
                    var contentLength = 0;
                    foreach (var line in head.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            contentLength = int.Parse(line[(line.IndexOf(':') + 1)..].Trim());
                        }
                    }
                    var total = headerEnd + 4 + contentLength;
                    if (rxBuf.Count >= total)
                    {
                        var text = Encoding.ASCII.GetString(span[..total]);
                        rxBuf.RemoveRange(0, total);
                        return text;
                    }
                }
                var n = stream.Read(tmp, 0, tmp.Length);
                Assert.True(n > 0);
                for (var i = 0; i < n; i++) rxBuf.Add(tmp[i]);
            }
        }

        // Complete M1..M7 handshake against Rust engine
        Assert.StartsWith("OPTIONS * RTSP/1.0", ReadNextRtspText());
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"u8.ToArray());
        await stream.WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n"u8.ToArray());
        _ = ReadNextRtspText();
        var m3Req = ReadNextRtspText();
        Assert.Contains("wfd_audio_codecs_v2", m3Req, StringComparison.Ordinal);

        const string m3Body =
            "wfd_audio_codecs_v2: 3 3 0\r\n" +
            "wfd_video_formats: none\r\n" +
            "wfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {m3Body.Length}\r\n\r\n{m3Body}"));

        var m4 = ReadNextRtspText();
        Assert.Contains("wfd_audio_codecs_v2: 0 1", m4, StringComparison.Ordinal);
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n"u8.ToArray());
        _ = ReadNextRtspText();
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n"u8.ToArray());
        await stream.WriteAsync("SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n"u8.ToArray());
        var setupOk = ReadNextRtspText();
        var session = setupOk.Split("\r\n").First(l => l.StartsWith("Session:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Split(';')[0].Trim();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {session}\r\n\r\n"));
        _ = ReadNextRtspText();
        _ = ReadNextRtspText(); // TIME_OFFSET
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n"u8.ToArray());

        // Wait for Rust engine to report Streaming
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && engine.GetStats().State != (uint)MiPlayRustEngineState.Streaming)
        {
            await Task.Delay(10);
        }

        var stats = engine.GetStats();
        Assert.Equal((uint)MiPlayRustEngineState.Streaming, stats.State);
        Assert.Equal((uint)MiPlayAudioEncodeType.Lpcm, stats.NegotiatedEncodeType);
        Assert.Equal(1u, stats.NegotiatedUseV2);

        var pcm = new byte[16];
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(0, 2), 0x1234);
        engine.PushPcm16(pcm, 48_000, 0);

        // Read interleaved RTP frame back from Rust engine
        var tmpBuf = new byte[4096];
        while (rxBuf.Count < 4)
        {
            var n = await stream.ReadAsync(tmpBuf);
            for (var i = 0; i < n; i++) rxBuf.Add(tmpBuf[i]);
        }
        Assert.Equal(0x24, rxBuf[0]);
        var rtpLen = (rxBuf[2] << 8) | rxBuf[3];
        while (rxBuf.Count < 4 + rtpLen)
        {
            var n = await stream.ReadAsync(tmpBuf);
            for (var i = 0; i < n; i++) rxBuf.Add(tmpBuf[i]);
        }
        Assert.Equal(MiPlayMpegTsAudioMuxer.LpcmStreamType, rxBuf[4 + 12 + 188 + 5 + 12]);
        Assert.Equal(1UL, engine.GetStats().AccessUnits);
        engine.Stop();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "LocalOnly")]
    public async Task RustSessionRunner_EndToEnd_ControlAndV2LpcmStreamingWithPauseResumeVolume(bool useHub)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ctrlListener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        ctrlListener.Start();
        var ctrlPort = ((IPEndPoint)ctrlListener.LocalEndpoint).Port;

        var controlCommands = new List<ushort>();
        byte[]? firstRtp = null;

        var receiverTask = Task.Run(async () =>
        {
            using var ctrlClient = await ctrlListener.AcceptTcpClientAsync(timeout.Token);
            await using var ctrlStream = ctrlClient.GetStream();
            var cbuf = new List<byte>();
            var tmp = new byte[1024];
            var rtspPort = 0;

            while (controlCommands.Count < 4)
            {
                var n = await ctrlStream.ReadAsync(tmp, timeout.Token);
                Assert.True(n > 0);
                for (var i = 0; i < n; i++) cbuf.Add(tmp[i]);
                while (MiPlayCommandFrameCodec.TryDecode(cbuf.ToArray(), out var frame, out var consumed) && frame is not null)
                {
                    cbuf.RemoveRange(0, consumed);
                    controlCommands.Add(frame.Command);
                    if (frame.Command == MiPlayProtocolConstants.OpenDeviceCommand)
                    {
                        var text = Encoding.UTF8.GetString(frame.Payload).TrimEnd('\0');
                        rtspPort = int.Parse(text.Split(':')[2].Split('?')[0]);
                    }
                    var ack = MiPlayRustCore.EncodeCommandFrame((ushort)(frame.Command + 1), frame.Sequence);
                    await ctrlStream.WriteAsync(ack, timeout.Token);
                }
            }

            using var rtspClient = new TcpClient();
            await rtspClient.ConnectAsync(IPAddress.Loopback, rtspPort, timeout.Token);
            await using var rtspStream = rtspClient.GetStream();
            rtspStream.ReadTimeout = 5000;
            var rbuf = new List<byte>();
            string ReadRtsp()
            {
                var b = new byte[2048];
                while (true)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rbuf);
                    var end = span.IndexOf("\r\n\r\n"u8);
                    if (end >= 0)
                    {
                        var head = Encoding.ASCII.GetString(span[..end]);
                        var len = 0;
                        foreach (var l in head.Split("\r\n"))
                        {
                            if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                len = int.Parse(l[(l.IndexOf(':') + 1)..].Trim());
                        }
                        if (rbuf.Count >= end + 4 + len)
                        {
                            var s = Encoding.ASCII.GetString(span[..(end + 4 + len)]);
                            rbuf.RemoveRange(0, end + 4 + len);
                            return s;
                        }
                    }
                    var r = rtspStream.Read(b, 0, b.Length);
                    Assert.True(r > 0);
                    for (var i = 0; i < r; i++) rbuf.Add(b[i]);
                }
            }

            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"u8.ToArray(), timeout.Token);
            await rtspStream.WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n"u8.ToArray(), timeout.Token);
            _ = ReadRtsp();
            _ = ReadRtsp();
            const string m3Body = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
            await rtspStream.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {m3Body.Length}\r\n\r\n{m3Body}"), timeout.Token);
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n"u8.ToArray(), timeout.Token);
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n"u8.ToArray(), timeout.Token);
            await rtspStream.WriteAsync("SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n"u8.ToArray(), timeout.Token);
            var setupOk = ReadRtsp();
            var session = setupOk.Split("\r\n").First(l => l.StartsWith("Session:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Split(';')[0].Trim();
            await rtspStream.WriteAsync(Encoding.ASCII.GetBytes($"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {session}\r\n\r\n"), timeout.Token);
            _ = ReadRtsp();
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n"u8.ToArray(), timeout.Token);

            // Read first live interleaved RTP packet (LPCM MPEG-TS)
            while (rbuf.Count < 4)
            {
                var r = await rtspStream.ReadAsync(tmp, timeout.Token);
                for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
            }
            var rtpLen = (rbuf[2] << 8) | rbuf[3];
            while (rbuf.Count < 4 + rtpLen)
            {
                var r = await rtspStream.ReadAsync(tmp, timeout.Token);
                for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
            }
            firstRtp = rbuf.Skip(4).Take(rtpLen).ToArray();

            // Drain Pause, double Resume, SetVolume, CloseDevice
            while (controlCommands.Count < 9)
            {
                var n = await ctrlStream.ReadAsync(tmp, timeout.Token);
                if (n == 0) break;
                for (var i = 0; i < n; i++) cbuf.Add(tmp[i]);
                while (MiPlayCommandFrameCodec.TryDecode(cbuf.ToArray(), out var frame, out var consumed) && frame is not null)
                {
                    cbuf.RemoveRange(0, consumed);
                    controlCommands.Add(frame.Command);
                }
            }
        }, timeout.Token);

        var runner = new MiPlayRustSessionRunner(
            new SyntheticToneCatalog(),
            controlPort: ctrlPort,
            advertiseV2: true,
            preference: MiPlayAudioCodecPreference.AutoPreferLowLatency,
            bindAddressOverride: IPAddress.Loopback,
            enableSmtcSync: false,
            sharedCaptureHub: useHub ? new MiPlaySharedPcmCaptureHub(new SyntheticToneCatalog()) : null);
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);

        var uri = new Uri($"http://127.0.0.2:{ctrlPort}/control");
        var ep = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", uri, uri, uri);
        var device = new RendererDevice("uuid:rust-v2", "Virtual Sound Pro", "Tests", "SoundPro", IPAddress.Parse("127.0.0.2"), uri, ep, ep, ep, "http-get:*:*:*");
        var req = new MiPlaySystemAudioRequest(
            device,
            new CaptureSelection.SystemMix("synthetic", "Synthetic"),
            MiPlayMediaFoundationAacEncoder.InProcessEncoderSentinel,
            PlaybackDelayMicroseconds: 0);

        await transmitter.StartAsync(req, timeout.Token);
        await Task.Delay(200, timeout.Token);
        await transmitter.PauseReceiverAsync(timeout.Token);
        await transmitter.ResumeReceiverAsync(timeout.Token);
        await transmitter.SetReceiverVolumeAsync(55, timeout.Token);
        await transmitter.StopAsync();
        await receiverTask;

        Assert.NotNull(firstRtp);
        Assert.Equal(MiPlayMpegTsAudioMuxer.LpcmStreamType, firstRtp![12 + 188 + 5 + 12]);
        Assert.Equal(
            new[]
            {
                MiPlayProtocolConstants.NativeSourceVersionCommand,
                MiPlayProtocolConstants.SetPlaySourceCommand,
                MiPlayProtocolConstants.SetMediaInfoCommand,
                MiPlayProtocolConstants.OpenDeviceCommand,
                MiPlayProtocolConstants.PauseCommand,
                MiPlayProtocolConstants.ResumeCommand,
                MiPlayProtocolConstants.ResumeCommand,
                MiPlayProtocolConstants.SetVolumeCommand,
                MiPlayProtocolConstants.CloseDeviceCommand,
            },
            controlCommands);
    }

    [Fact]
    public async Task RustSessionRunner_ReconnectingControlVolume_DoesNotBlockReceiverStateReaders()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ctrlListener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        ctrlListener.Start();
        var ctrlPort = ((IPEndPoint)ctrlListener.LocalEndpoint).Port;

        var firstRtpReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controlClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var receiverTask = Task.Run(async () =>
        {
            using var ctrlClient = await ctrlListener.AcceptTcpClientAsync(timeout.Token);
            ctrlClient.LingerState = new LingerOption(enable: true, seconds: 0);
            var ctrlStream = ctrlClient.GetStream();
            var cbuf = new List<byte>();
            var tmp = new byte[1024];
            var rtspPort = 0;
            var handshakeCount = 0;

            while (handshakeCount < 4)
            {
                var n = await ctrlStream.ReadAsync(tmp, timeout.Token);
                Assert.True(n > 0);
                for (var i = 0; i < n; i++) cbuf.Add(tmp[i]);
                while (MiPlayCommandFrameCodec.TryDecode(cbuf.ToArray(), out var frame, out var consumed) && frame is not null)
                {
                    cbuf.RemoveRange(0, consumed);
                    handshakeCount++;
                    if (frame.Command == MiPlayProtocolConstants.OpenDeviceCommand)
                    {
                        var text = Encoding.UTF8.GetString(frame.Payload).TrimEnd('\0');
                        rtspPort = int.Parse(text.Split(':')[2].Split('?')[0]);
                    }
                    var ack = MiPlayRustCore.EncodeCommandFrame((ushort)(frame.Command + 1), frame.Sequence);
                    await ctrlStream.WriteAsync(ack, timeout.Token);
                }
            }

            using var rtspClient = new TcpClient();
            await rtspClient.ConnectAsync(IPAddress.Loopback, rtspPort, timeout.Token);
            await using var rtspStream = rtspClient.GetStream();
            rtspStream.ReadTimeout = 5000;
            var rbuf = new List<byte>();
            string ReadRtsp()
            {
                var b = new byte[2048];
                while (true)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rbuf);
                    var end = span.IndexOf("\r\n\r\n"u8);
                    if (end >= 0)
                    {
                        var head = Encoding.ASCII.GetString(span[..end]);
                        var len = 0;
                        foreach (var l in head.Split("\r\n"))
                        {
                            if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                len = int.Parse(l[(l.IndexOf(':') + 1)..].Trim());
                        }
                        if (rbuf.Count >= end + 4 + len)
                        {
                            var s = Encoding.ASCII.GetString(span[..(end + 4 + len)]);
                            rbuf.RemoveRange(0, end + 4 + len);
                            return s;
                        }
                    }
                    var r = rtspStream.Read(b, 0, b.Length);
                    Assert.True(r > 0);
                    for (var i = 0; i < r; i++) rbuf.Add(b[i]);
                }
            }

            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"u8.ToArray(), timeout.Token);
            await rtspStream.WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n"u8.ToArray(), timeout.Token);
            _ = ReadRtsp();
            _ = ReadRtsp();
            const string m3Body = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
            await rtspStream.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {m3Body.Length}\r\n\r\n{m3Body}"), timeout.Token);
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n"u8.ToArray(), timeout.Token);
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n"u8.ToArray(), timeout.Token);
            await rtspStream.WriteAsync("SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n"u8.ToArray(), timeout.Token);
            var setupOk = ReadRtsp();
            var session = setupOk.Split("\r\n").First(l => l.StartsWith("Session:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Split(';')[0].Trim();
            await rtspStream.WriteAsync(Encoding.ASCII.GetBytes($"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {session}\r\n\r\n"), timeout.Token);
            _ = ReadRtsp();
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n"u8.ToArray(), timeout.Token);

            while (rbuf.Count < 4)
            {
                var r = await rtspStream.ReadAsync(tmp, timeout.Token);
                Assert.True(r > 0, "RTSP stream hit EOF before first interleaved RTP header.");
                for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
            }
            Assert.Equal((byte)0x24, rbuf[0]);
            var rtpLen = (rbuf[2] << 8) | rbuf[3];
            Assert.True(rtpLen > 0, "Expected non-empty interleaved RTP payload.");
            while (rbuf.Count < 4 + rtpLen)
            {
                var r = await rtspStream.ReadAsync(tmp, timeout.Token);
                Assert.True(r > 0, "RTSP stream hit EOF before completing first interleaved RTP frame.");
                for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
            }
            firstRtpReceived.TrySetResult();

            // Simulate the receiver dropping the TCP control socket with an immediate RST
            // (e.g. speaker rejecting a control frame or Wi-Fi drop), forcing Rust
            // send_command -> reconnect_stream() to block for ~1-2 s inside native SetVolume.
            ctrlStream.Dispose();
            ctrlClient.Close();
            ctrlListener.Stop();
            controlClosed.TrySetResult();

            // Keep RTSP open briefly so the streaming session stays alive during the probe.
            try { await Task.Delay(TimeSpan.FromSeconds(5), timeout.Token); } catch (OperationCanceledException) { }
        }, timeout.Token);

        var runner = new MiPlayRustSessionRunner(
            new SyntheticToneCatalog(),
            controlPort: ctrlPort,
            advertiseV2: true,
            preference: MiPlayAudioCodecPreference.AutoPreferLowLatency,
            bindAddressOverride: IPAddress.Loopback,
            enableSmtcSync: false);
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);

        var uri = new Uri($"http://127.0.0.2:{ctrlPort}/control");
        var ep = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", uri, uri, uri);
        var device = new RendererDevice("uuid:rust-v2-stall", "Virtual Sound Pro", "Tests", "SoundPro", IPAddress.Parse("127.0.0.2"), uri, ep, ep, ep, "http-get:*:*:*");
        var req = new MiPlaySystemAudioRequest(
            device,
            new CaptureSelection.SystemMix("synthetic", "Synthetic"),
            MiPlayMediaFoundationAacEncoder.InProcessEncoderSentinel,
            PlaybackDelayMicroseconds: 0);

        await transmitter.StartAsync(req, timeout.Token);
        await firstRtpReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await controlClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Give the Rust control reader loop a moment to observe the RST on port 5000.
        await Task.Delay(80, timeout.Token);

        long stalledApplyMs = 0;
        long observedUiReadMs = -1;
        var verifiedInsideStallWindow = false;

        // Pre-warm a dedicated UI reader thread so ThreadPool queue latency is excluded from UI read timing.
        using var uiThreadReady = new ManualResetEventSlim(false);
        using var startUiRead = new ManualResetEventSlim(false);
        using var uiReadDone = new ManualResetEventSlim(false);
        var uiStop = 0;
        long lastUiReadMs = -1;
        Exception? uiReadException = null;
        var uiReaderThread = new Thread(() =>
        {
            uiThreadReady.Set();
            while (true)
            {
                startUiRead.Wait();
                startUiRead.Reset();
                if (Volatile.Read(ref uiStop) != 0)
                {
                    break;
                }
                try
                {
                    var sw = Stopwatch.StartNew();
                    _ = transmitter.ReceiverPaused;
                    _ = transmitter.ReceiverVolume;
                    sw.Stop();
                    Volatile.Write(ref lastUiReadMs, sw.ElapsedMilliseconds);
                }
                catch (Exception ex)
                {
                    uiReadException = ex;
                }
                finally
                {
                    uiReadDone.Set();
                }
            }
        })
        { IsBackground = true };
        uiReaderThread.Start();
        Assert.True(uiThreadReady.Wait(TimeSpan.FromSeconds(2)));

        try
        {
            // A first tiny write may succeed into the local TCP send buffer before the OS
            // delivers ECONNRESET; issuing up to 2 writes guarantees entering reconnect_stream().
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var exited = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                Stopwatch? nativeSw = null;

                runner.OnNativeVolumeApplyEntered = _ =>
                {
                    nativeSw = Stopwatch.StartNew();
                    entered.TrySetResult();
                };
                runner.OnNativeVolumeApplyExited = _ =>
                {
                    var elapsed = nativeSw?.ElapsedMilliseconds ?? 0;
                    exited.TrySetResult(elapsed);
                };

                var volumeTask = transmitter.SetReceiverVolumeAsync(55 - attempt, timeout.Token);
                var first = await Task.WhenAny(entered.Task, volumeTask).WaitAsync(TimeSpan.FromSeconds(5));
                if (first == volumeTask && !entered.Task.IsCompleted)
                {
                    await volumeTask;
                }
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Confirm this attempt stays blocked inside native reconnect_stream() (a fast
                // first write into the local TCP buffer exits in <1 ms and falls through to attempt 2).
                await Task.WhenAny(exited.Task, Task.Delay(50, timeout.Token));

                var stillInNativeBefore = !exited.Task.IsCompleted;
                var stillInNativeAfter = false;
                long uiMsThisAttempt = -1;
                if (stillInNativeBefore)
                {
                    uiReadDone.Reset();
                    startUiRead.Set();
                    Assert.True(
                        uiReadDone.Wait(TimeSpan.FromMilliseconds(200)),
                        "UI state read (ReceiverPaused/ReceiverVolume) was blocked > 200 ms during native SetVolume.");
                    Assert.Null(uiReadException);
                    uiMsThisAttempt = Volatile.Read(ref lastUiReadMs);
                    stillInNativeAfter = !exited.Task.IsCompleted;
                }

                var failedInThisAttempt = false;
                try
                {
                    await volumeTask.WaitAsync(TimeSpan.FromSeconds(6));
                }
                catch (InvalidOperationException)
                {
                    failedInThisAttempt = true;
                }

                var applyMs = await exited.Task.WaitAsync(TimeSpan.FromSeconds(1));
                if (stillInNativeBefore && stillInNativeAfter && failedInThisAttempt && applyMs >= 400)
                {
                    verifiedInsideStallWindow = true;
                    stalledApplyMs = applyMs;
                    observedUiReadMs = uiMsThisAttempt;
                    break;
                }
            }
        }
        finally
        {
            runner.OnNativeVolumeApplyEntered = null;
            runner.OnNativeVolumeApplyExited = null;
            Volatile.Write(ref uiStop, 1);
            startUiRead.Set();
            uiReaderThread.Join(TimeSpan.FromSeconds(2));
        }

        timeout.Cancel();
        await transmitter.StopAsync();
        try { await receiverTask; } catch (OperationCanceledException) { }

        Assert.True(
            verifiedInsideStallWindow,
            $"UI state read did not occur strictly within a single >= 400 ms failing native SetVolume reconnect stall (stalledApplyMs={stalledApplyMs}, observedUiReadMs={observedUiReadMs}).");
        Assert.True(
            stalledApplyMs >= 400,
            $"Expected native control reconnect stall >= 400 ms, observed {stalledApplyMs} ms.");
        Assert.True(
            observedUiReadMs >= 0 && observedUiReadMs < 100,
            $"UI state read (ReceiverPaused/ReceiverVolume) was blocked for {observedUiReadMs} ms while SetReceiverVolumeAsync stalled for {stalledApplyMs} ms.");
    }

    [Fact]
    public async Task RustSessionRunner_NativeVolumeApplyCallSite_NeverHoldsEngineGateAgainstUiReaders()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ctrlListener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        ctrlListener.Start();
        var ctrlPort = ((IPEndPoint)ctrlListener.LocalEndpoint).Port;

        var firstRtpReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var receiverTask = Task.Run(async () =>
        {
            using var ctrlClient = await ctrlListener.AcceptTcpClientAsync(timeout.Token);
            using var ctrlStream = ctrlClient.GetStream();
            var cbuf = new List<byte>();
            var tmp = new byte[1024];
            var rtspPort = 0;
            var handshakeCount = 0;

            while (handshakeCount < 4)
            {
                var n = await ctrlStream.ReadAsync(tmp, timeout.Token);
                Assert.True(n > 0);
                for (var i = 0; i < n; i++) cbuf.Add(tmp[i]);
                while (MiPlayCommandFrameCodec.TryDecode(cbuf.ToArray(), out var frame, out var consumed) && frame is not null)
                {
                    cbuf.RemoveRange(0, consumed);
                    handshakeCount++;
                    if (frame.Command == MiPlayProtocolConstants.OpenDeviceCommand)
                    {
                        var text = Encoding.UTF8.GetString(frame.Payload).TrimEnd('\0');
                        rtspPort = int.Parse(text.Split(':')[2].Split('?')[0]);
                    }
                    var ack = MiPlayRustCore.EncodeCommandFrame((ushort)(frame.Command + 1), frame.Sequence);
                    await ctrlStream.WriteAsync(ack, timeout.Token);
                }
            }

            using var rtspClient = new TcpClient();
            await rtspClient.ConnectAsync(IPAddress.Loopback, rtspPort, timeout.Token);
            await using var rtspStream = rtspClient.GetStream();
            rtspStream.ReadTimeout = 5000;
            var rbuf = new List<byte>();
            string ReadRtsp()
            {
                var b = new byte[2048];
                while (true)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rbuf);
                    var end = span.IndexOf("\r\n\r\n"u8);
                    if (end >= 0)
                    {
                        var head = Encoding.ASCII.GetString(span[..end]);
                        var len = 0;
                        foreach (var l in head.Split("\r\n"))
                        {
                            if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                len = int.Parse(l[(l.IndexOf(':') + 1)..].Trim());
                        }
                        if (rbuf.Count >= end + 4 + len)
                        {
                            var s = Encoding.ASCII.GetString(span[..(end + 4 + len)]);
                            rbuf.RemoveRange(0, end + 4 + len);
                            return s;
                        }
                    }
                    var r = rtspStream.Read(b, 0, b.Length);
                    Assert.True(r > 0);
                    for (var i = 0; i < r; i++) rbuf.Add(b[i]);
                }
            }

            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"u8.ToArray(), timeout.Token);
            await rtspStream.WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n"u8.ToArray(), timeout.Token);
            _ = ReadRtsp();
            _ = ReadRtsp();
            const string m3Body = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
            await rtspStream.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {m3Body.Length}\r\n\r\n{m3Body}"), timeout.Token);
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n"u8.ToArray(), timeout.Token);
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n"u8.ToArray(), timeout.Token);
            await rtspStream.WriteAsync("SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n"u8.ToArray(), timeout.Token);
            var setupOk = ReadRtsp();
            var session = setupOk.Split("\r\n").First(l => l.StartsWith("Session:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Split(';')[0].Trim();
            await rtspStream.WriteAsync(Encoding.ASCII.GetBytes($"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {session}\r\n\r\n"), timeout.Token);
            _ = ReadRtsp();
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n"u8.ToArray(), timeout.Token);

            while (rbuf.Count < 4)
            {
                var r = await rtspStream.ReadAsync(tmp, timeout.Token);
                Assert.True(r > 0, "RTSP stream hit EOF before first interleaved RTP header.");
                for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
            }
            Assert.Equal((byte)0x24, rbuf[0]);
            var rtpLen = (rbuf[2] << 8) | rbuf[3];
            Assert.True(rtpLen > 0, "Expected non-empty interleaved RTP payload.");
            while (rbuf.Count < 4 + rtpLen)
            {
                var r = await rtspStream.ReadAsync(tmp, timeout.Token);
                Assert.True(r > 0, "RTSP stream hit EOF before completing first interleaved RTP frame.");
                for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
            }
            firstRtpReceived.TrySetResult();

            try { await Task.Delay(TimeSpan.FromSeconds(5), timeout.Token); } catch (OperationCanceledException) { }
        }, timeout.Token);

        var runner = new MiPlayRustSessionRunner(
            new SyntheticToneCatalog(),
            controlPort: ctrlPort,
            advertiseV2: true,
            preference: MiPlayAudioCodecPreference.AutoPreferLowLatency,
            bindAddressOverride: IPAddress.Loopback,
            enableSmtcSync: false);
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);

        var uri = new Uri($"http://127.0.0.2:{ctrlPort}/control");
        var ep = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", uri, uri, uri);
        var device = new RendererDevice("uuid:rust-v2-barrier", "Virtual Sound Pro", "Tests", "SoundPro", IPAddress.Parse("127.0.0.2"), uri, ep, ep, ep, "http-get:*:*:*");
        var req = new MiPlaySystemAudioRequest(
            device,
            new CaptureSelection.SystemMix("synthetic", "Synthetic"),
            MiPlayMediaFoundationAacEncoder.InProcessEncoderSentinel,
            PlaybackDelayMicroseconds: 0);

        // Deterministic lock-scope barrier inside the exact ApplyNativeVolume call site:
        // signals arrival from inside the blocking point and does NOT release until BOTH
        // transmitter.ReceiverPaused and transmitter.ReceiverVolume have finished reading.
        // If ApplyNativeVolume ever held _engineGate, uiReadDone would deterministically deadlock/timeout.
        using var applyBarrierEntered = new ManualResetEventSlim(false);
        using var releaseApplyBarrier = new ManualResetEventSlim(false);
        using var uiThreadReady = new ManualResetEventSlim(false);
        using var startUiRead = new ManualResetEventSlim(false);
        using var uiReadDone = new ManualResetEventSlim(false);
        long uiReadMs = -1;
        Exception? uiReadException = null;

        var uiReaderThread = new Thread(() =>
        {
            uiThreadReady.Set();
            startUiRead.Wait();
            try
            {
                var sw = Stopwatch.StartNew();
                _ = transmitter.ReceiverPaused;
                _ = transmitter.ReceiverVolume;
                sw.Stop();
                Volatile.Write(ref uiReadMs, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                uiReadException = ex;
            }
            finally
            {
                uiReadDone.Set();
            }
        })
        { IsBackground = true };
        uiReaderThread.Start();
        Assert.True(uiThreadReady.Wait(TimeSpan.FromSeconds(2)));

        runner.NativeVolumeApplyOverride = (invokeNative, vol) =>
        {
            applyBarrierEntered.Set();
            Assert.True(releaseApplyBarrier.Wait(TimeSpan.FromSeconds(5)), "Apply barrier was not released in time.");
            invokeNative(vol);
        };

        try
        {
            await transmitter.StartAsync(req, timeout.Token);
            await firstRtpReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var setVolTask = transmitter.SetReceiverVolumeAsync(55, timeout.Token);
            Assert.True(applyBarrierEntered.Wait(TimeSpan.FromSeconds(5)), "ApplyNativeVolume barrier was never reached.");
            Assert.False(setVolTask.IsCompleted);

            startUiRead.Set();
            Assert.True(
                uiReadDone.Wait(TimeSpan.FromMilliseconds(200)),
                "UI state read (ReceiverPaused/ReceiverVolume) deadlocked/stalled while ApplyNativeVolume was blocked at its barrier.");
            Assert.Null(uiReadException);
            Assert.False(setVolTask.IsCompleted, "ApplyNativeVolume exited before barrier release.");
            Assert.True(Volatile.Read(ref uiReadMs) < 100, $"UI state read took {Volatile.Read(ref uiReadMs)} ms.");

            releaseApplyBarrier.Set();
            await setVolTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(55, transmitter.ReceiverVolume);
        }
        finally
        {
            releaseApplyBarrier.Set();
            startUiRead.Set();
            runner.NativeVolumeApplyOverride = null;
            uiReaderThread.Join(TimeSpan.FromSeconds(2));
            timeout.Cancel();
            await transmitter.StopAsync();
            try { await receiverTask; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task TransmitterStopAsync_DuringAwaitingReceiver_NeverConnectsOrReportsError()
    {
        // Reserve an unused loopback port (bound then immediately stopped) so any accidental
        // engine.ConnectControl() call would fail with ECONNREFUSED (-2).
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Parse("127.0.0.2"), 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        var runner = new MiPlayRustSessionRunner(
            new SyntheticToneCatalog(),
            controlPort: closedPort,
            advertiseV2: true,
            preference: MiPlayAudioCodecPreference.AutoPreferLowLatency,
            bindAddressOverride: IPAddress.Loopback,
            enableSmtcSync: false);
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);

        var observedStates = new ConcurrentQueue<MiPlayCastState>();
        Task? stopTask = null;
        var stopTriggered = 0;
        transmitter.DiagnosticsChanged += (_, diag) =>
        {
            observedStates.Enqueue(diag.State);
            if (diag.State == MiPlayCastState.AwaitingReceiver && Interlocked.Exchange(ref stopTriggered, 1) == 0)
            {
                stopTask = transmitter.StopAsync();
            }
        };

        var uri = new Uri($"http://127.0.0.2:{closedPort}/control");
        var ep = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", uri, uri, uri);
        var device = new RendererDevice("uuid:rust-stop-awaiting", "Virtual Speaker", "Tests", "Model", IPAddress.Parse("127.0.0.2"), uri, ep, ep, ep, "http-get:*:*:*");
        var req = new MiPlaySystemAudioRequest(
            device,
            new CaptureSelection.SystemMix("synthetic", "Synthetic"),
            MiPlayMediaFoundationAacEncoder.InProcessEncoderSentinel,
            PlaybackDelayMicroseconds: 0);

        await transmitter.BeginStartAsync(req).WaitAsync(TimeSpan.FromSeconds(5));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref stopTask) is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "Never observed AwaitingReceiver diagnostic.");
            await Task.Delay(5);
        }

        await stopTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(transmitter.IsActive);
        Assert.Equal(MiPlayCastState.Idle, transmitter.Diagnostics.State);
        Assert.Null(transmitter.Diagnostics.LastError);
        Assert.DoesNotContain(MiPlayCastState.Error, observedStates.ToArray());
    }

    [Fact]
    public async Task TransmitterQueuePendingVolume_DuringConnectingCallback_PreservesZeroAcrossFirstStartAndRestart()
    {
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Parse("127.0.0.2"), 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        var runner = new MiPlayRustSessionRunner(
            new SyntheticToneCatalog(),
            controlPort: closedPort,
            advertiseV2: true,
            preference: MiPlayAudioCodecPreference.AutoPreferLowLatency,
            bindAddressOverride: IPAddress.Loopback,
            enableSmtcSync: false);
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);

        var uri = new Uri($"http://127.0.0.2:{closedPort}/control");
        var ep = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", uri, uri, uri);
        var device = new RendererDevice("uuid:rust-pending-handoff", "Virtual Speaker", "Tests", "Model", IPAddress.Parse("127.0.0.2"), uri, ep, ep, ep, "http-get:*:*:*");
        var req = new MiPlaySystemAudioRequest(
            device,
            new CaptureSelection.SystemMix("synthetic", "Synthetic"),
            MiPlayMediaFoundationAacEncoder.InProcessEncoderSentinel,
            PlaybackDelayMicroseconds: 0);

        // Run twice on the SAME transmitter + runner instance to verify both first start and restart.
        for (var round = 0; round < 2; round++)
        {
            int? observedAtBootstrapping = null;
            var bootstrappingSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();
            EventHandler<MiPlayCastDiagnostics>? handler = null;
            handler = (_, diag) =>
            {
                if (diag.State == MiPlayCastState.Connecting)
                {
                    transmitter.QueuePendingVolumeAsync(0, CancellationToken.None).GetAwaiter().GetResult();
                    // A pre-cancelled request must throw and must NOT overwrite the valid 0% pending volume.
                    Assert.ThrowsAny<OperationCanceledException>(
                        () => transmitter.QueuePendingVolumeAsync(80, cancelledCts.Token).GetAwaiter().GetResult());
                }
                else if (diag.State == MiPlayCastState.Bootstrapping)
                {
                    observedAtBootstrapping = runner.PendingVolume;
                    bootstrappingSeen.TrySetResult();
                }
            };

            transmitter.DiagnosticsChanged += handler;
            try
            {
                await transmitter.BeginStartAsync(req).WaitAsync(TimeSpan.FromSeconds(5));
                await bootstrappingSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, observedAtBootstrapping);
                await transmitter.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(MiPlayCastState.Idle, transmitter.Diagnostics.State);
            }
            finally
            {
                transmitter.DiagnosticsChanged -= handler;
            }
        }

        // Round 3: Token cancelled right after queueing in Connecting must NOT leave a live pending volume
        {
            using var postCancelCts = new CancellationTokenSource();
            int? observedAtBootstrapping = -1;
            var bootstrappingSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<MiPlayCastDiagnostics>? handler = null;
            handler = (_, diag) =>
            {
                if (diag.State == MiPlayCastState.Connecting)
                {
                    transmitter.QueuePendingVolumeAsync(42, postCancelCts.Token).GetAwaiter().GetResult();
                    postCancelCts.Cancel();
                }
                else if (diag.State == MiPlayCastState.Bootstrapping)
                {
                    observedAtBootstrapping = runner.PendingVolume;
                    bootstrappingSeen.TrySetResult();
                }
            };

            transmitter.DiagnosticsChanged += handler;
            try
            {
                await transmitter.BeginStartAsync(req).WaitAsync(TimeSpan.FromSeconds(5));
                await bootstrappingSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(observedAtBootstrapping);
                await transmitter.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(MiPlayCastState.Idle, transmitter.Diagnostics.State);
            }
            finally
            {
                transmitter.DiagnosticsChanged -= handler;
            }
        }
    }

    [Fact]
    public void RustCore_BuildsValidMdnsPtrQuery()
    {
        var query = MiPlayRustCore.BuildMdnsPtrQuery("_miplay._tcp.local");
        Assert.Equal(0x00, query[4]);
        Assert.Equal(0x01, query[5]); // QDCOUNT = 1
        Assert.Equal(new byte[] { 0x00, 0x0C, 0x00, 0x01 }, query.AsSpan(query.Length - 4, 4).ToArray());
    }

    [Fact]
    public async Task RustCore_DlnaHttpServer_ServesLiveWavStreamOverFfi()
    {
        using var server = new MiPlayRustDlnaServer(IPAddress.Loopback, 48_000, 2, 16);
        var port = server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        using var headResp = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"http://127.0.0.1:{port}/stream.wav"));
        Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
        Assert.Equal("audio/wav", headResp.Content.Headers.ContentType?.MediaType);

        using var getResp = await http.GetAsync($"http://127.0.0.1:{port}/stream.wav", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        await using var stream = await getResp.Content.ReadAsStreamAsync();

        var pcm = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 };
        server.PushPcm(pcm);

        var buf = new byte[44 + pcm.Length];
        var readTotal = 0;
        while (readTotal < buf.Length)
        {
            var n = await stream.ReadAsync(buf.AsMemory(readTotal));
            Assert.True(n > 0);
            readTotal += n;
        }
        Assert.Equal("RIFF", Encoding.ASCII.GetString(buf, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(buf, 8, 4));
        Assert.Equal(pcm, buf.AsSpan(44, pcm.Length).ToArray());
        Assert.True(server.GetStats().FramesSent >= 1);
        server.Stop();
    }

    private static Task CompleteHandshakeAndReadTwoRtp(int port)
    {
        const string m3Body = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";

        return Task.Run(() =>
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            using var stream = client.GetStream();
            stream.ReadTimeout = 5000;
            var rbuf = new List<byte>();
            var tmp = new byte[2048];
            string ReadRtsp()
            {
                while (true)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rbuf);
                    var end = span.IndexOf("\r\n\r\n"u8);
                    if (end >= 0)
                    {
                        var head = Encoding.ASCII.GetString(span[..end]);
                        var len = 0;
                        foreach (var l in head.Split("\r\n"))
                        {
                            if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                len = int.Parse(l[(l.IndexOf(':') + 1)..].Trim());
                        }
                        if (rbuf.Count >= end + 4 + len)
                        {
                            var s = Encoding.ASCII.GetString(span[..(end + 4 + len)]);
                            rbuf.RemoveRange(0, end + 4 + len);
                            return s;
                        }
                    }
                    var r = stream.Read(tmp, 0, tmp.Length);
                    Assert.True(r > 0);
                    for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
                }
            }
            byte[] ReadRtp()
            {
                while (rbuf.Count < 4)
                {
                    var r = stream.Read(tmp, 0, tmp.Length);
                    Assert.True(r > 0);
                    for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
                }
                var rtpLen = (rbuf[2] << 8) | rbuf[3];
                while (rbuf.Count < 4 + rtpLen)
                {
                    var r = stream.Read(tmp, 0, tmp.Length);
                    Assert.True(r > 0);
                    for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
                }
                var rtp = rbuf.Skip(4).Take(rtpLen).ToArray();
                rbuf.RemoveRange(0, 4 + rtpLen);
                return rtp;
            }

            _ = ReadRtsp();
            stream.Write("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"u8);
            stream.Write("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n"u8);
            _ = ReadRtsp();
            _ = ReadRtsp();
            stream.Write(Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {m3Body.Length}\r\n\r\n{m3Body}"));
            _ = ReadRtsp();
            stream.Write("RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n"u8);
            _ = ReadRtsp();
            stream.Write("RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n"u8);
            stream.Write("SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n"u8);
            var setupOk = ReadRtsp();
            var session = setupOk.Split("\r\n").First(l => l.StartsWith("Session:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Split(';')[0].Trim();
            stream.Write(Encoding.ASCII.GetBytes($"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {session}\r\n\r\n"));
            _ = ReadRtsp();
            _ = ReadRtsp();
            stream.Write("RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n"u8);

            Assert.Equal(33, ReadRtp()[1] & 0x7F);
            Assert.Equal(33, ReadRtp()[1] & 0x7F);
        });
    }

    [Theory]
    [InlineData(AudioChannelRoute.Stereo, 2)]
    [InlineData(AudioChannelRoute.LeftAsMono, 1)]
    public async Task LiveGroupSessionSharesOnlyMatchingRoutesAndSurvivesProducerExit(AudioChannelRoute secondRoute, int fanout)
    {
        var capture = new MiPlaySharedPcmCaptureHub(new SyntheticToneCatalog());
        using var first = new MiPlayRustStreamEngine(IPAddress.Loopback);
        using var second = new MiPlayRustStreamEngine(IPAddress.Loopback);
        first.Start();
        second.Start();
        var rx1 = CompleteHandshakeAndReadTwoRtp(first.ControlPort);
        var rx2 = CompleteHandshakeAndReadTwoRtp(second.ControlPort);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (first.GetStats().State != (uint)MiPlayRustEngineState.Streaming ||
               second.GetStats().State != (uint)MiPlayRustEngineState.Streaming)
            await Task.Delay(5, timeout.Token);

        using var a = capture.AttachOutput(first, AudioChannelRoute.Stereo, 64_000);
        var pcm = new byte[] { 0x34, 0x12, 0, 0, 0x78, 0x56, 0, 0 };
        Assert.Equal(1, a.Send(pcm, 64_000, 2, false));
        using var b = capture.AttachOutput(second, secondRoute, 32_000);
        Assert.Equal(fanout, a.Send(pcm, 84_000, 2, false));
        if (fanout == 1) Assert.Equal(1, b.Send(pcm, 32_000, 2, false));
        await rx1.WaitAsync(timeout.Token);
        a.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.Send(pcm, 104_000, 2, false));
        Assert.Equal(1, b.Send(pcm, 52_000, 2, false));
        await rx2.WaitAsync(timeout.Token);
        // The peer can read RTP before the native writer records the completed send.
        // Detach and join that writer before checking the final engine counters.
        b.Dispose();
        Assert.Equal(2UL, second.GetStats().AccessUnits);
        Assert.True(second.GetClockAnchor().LastPtsUs > 32_000);
    }

    [Fact]
    [Trait("Category", "LocalOnly")]
    public async Task RustCore_GroupSession_BroadcastsAndReplaysHistoryOverFfi()
    {
        using var hub = new MiPlayRustGroupSession(250_000);
        var (p1, _) = hub.AddMember(1, IPAddress.Loopback, advertiseV2: true, MiPlayAudioCodecPreference.AutoPreferLowLatency);
        Assert.Equal(1, hub.MemberCount);

        var rx1 = CompleteHandshakeAndReadTwoRtp(p1);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && hub.GetMemberState(1) != MiPlayRustEngineState.Streaming)
            await Task.Delay(5);
        var pcm = new byte[] { 0x34, 0x12, 0x00, 0x00, 0x78, 0x56, 0x00, 0x00 };
        Assert.Equal(1, hub.BroadcastPcm16(pcm, 48_000, 0));

        var (p2, _) = hub.AddMember(2, IPAddress.Loopback, advertiseV2: true, MiPlayAudioCodecPreference.AutoPreferLowLatency);
        var rx2 = CompleteHandshakeAndReadTwoRtp(p2);
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && hub.GetMemberState(2) != MiPlayRustEngineState.Streaming)
            await Task.Delay(5);
        Assert.Equal(2, hub.BroadcastPcm16(pcm, 48_000, 20_000));

        await Task.WhenAll(rx1, rx2);
        hub.StopAll();
        Assert.Equal(0, hub.MemberCount);
    }

    [Fact]
    public async Task RustLiveStreamServer_ServesPcmWaveEndToEnd()
    {
        await using var server = new RustLiveStreamServer();
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo);
        var uri = new Uri("http://127.0.0.1:9999/desc.xml");
        var ep = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", uri, uri, uri);
        var device = new RendererDevice("uuid:rust-dlna", "Rust DLNA", "Tests", "Model", IPAddress.Loopback, uri, ep, ep, ep, "http-get:*:audio/wav:*");

        var frame = new byte[PcmFrameFormat.Default.BytesPerFrame];
        frame[0] = 0x5A;
        frame[1] = 0x01;
        buffer.Write(frame, 0, false);

        await using var session = await server.StartSessionAsync(device, buffer, StreamProfile.PcmWave, CancellationToken.None);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var resp = await http.GetAsync(session.StreamUri, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.True(await session.WaitForClientAsync(TimeSpan.FromSeconds(5), CancellationToken.None));

        await using var stream = await resp.Content.ReadAsStreamAsync();
        var hdr = new byte[44];
        var read = 0;
        while (read < hdr.Length)
        {
            var n = await stream.ReadAsync(hdr.AsMemory(read));
            Assert.True(n > 0);
            read += n;
        }
        Assert.Equal("RIFF", Encoding.ASCII.GetString(hdr, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(hdr, 8, 4));
    }

    [Fact]
    public void RustCore_SafetyData_CrossInteropsByteForByteWithManagedCipher()
    {
        var rustDerived = MiPlayRustCore.DeriveSafetyType1Key("192.168.10.58", 8899, "192.168.10.99", 7236);
        var csDerived = MiPlaySafetyKeyDerivation.DeriveType1("192.168.10.58", 8899, "192.168.10.99", 7236);
        Assert.Equal(csDerived, rustDerived);

        var key = Encoding.ASCII.GetBytes(MiPlaySafetyKeyDerivation.SelectDerivedAesMaterial(csDerived, MiPlaySafetyKeyDerivation.FirstHalfMaterialType));
        var iv = Encoding.ASCII.GetBytes(MiPlaySafetyKeyDerivation.SelectDerivedAesMaterial(csDerived, MiPlaySafetyKeyDerivation.SecondHalfMaterialType));

        using var rustEnc = new MiPlayRustSafetyCipher(key, iv);
        using var rustDec = new MiPlayRustSafetyCipher(key, iv);
        var csEnc = new MiPlaySafetyDataSessionCipher(key, iv);
        var csDec = new MiPlaySafetyDataSessionCipher(key, iv);

        foreach (var plain in new[]
                 {
                     Array.Empty<byte>(),
                     Encoding.UTF8.GetBytes("hello 15 bytes!"),
                     Encoding.UTF8.GetBytes("0123456789abcdef"),
                     Encoding.UTF8.GetBytes("{\"refChannel\":\"dlnacast\",\"volume\":42}"),
                 })
        {
            var rustCt = rustEnc.EncryptVersion1(plain);
            var csCt = csEnc.EncryptVersion1(plain);
            Assert.Equal(csCt, rustCt);

            // Tampered frame must fail without corrupting chained IV state.
            var tampered = (byte[])csCt.Clone();
            tampered[^1] ^= 0x01;
            Assert.False(rustDec.TryDecryptVersion1(tampered, out _));

            // Cross-decrypt C# -> Rust and Rust -> C#.
            Assert.True(rustDec.TryDecryptVersion1(csCt, out var rustPt));
            Assert.Equal(plain, rustPt);
            Assert.True(csDec.TryDecryptVersion1(rustCt, out var csResult));
            Assert.NotNull(csResult);
            Assert.Equal(plain, csResult!.Plaintext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "LocalOnly")]
    public async Task RustSessionRunner_EndToEnd_LegacyLx06AacPreWarmHotSwitchAndLatencyProbe(bool useHub)
    {
        if (!OperatingSystem.IsWindows()) return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ctrlListener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        ctrlListener.Start();
        var ctrlPort = ((IPEndPoint)ctrlListener.LocalEndpoint).Port;

        byte[]? firstRtp = null;
        var keepOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiverTask = Task.Run(async () =>
        {
            using var ctrlClient = await ctrlListener.AcceptTcpClientAsync(timeout.Token);
            await using var ctrlStream = ctrlClient.GetStream();
            var cbuf = new List<byte>();
            var tmp = new byte[1024];
            var rtspPort = 0;
            var cmds = 0;
            while (cmds < 4)
            {
                var n = await ctrlStream.ReadAsync(tmp, timeout.Token);
                for (var i = 0; i < n; i++) cbuf.Add(tmp[i]);
                while (MiPlayCommandFrameCodec.TryDecode(cbuf.ToArray(), out var frame, out var consumed) && frame is not null)
                {
                    cbuf.RemoveRange(0, consumed);
                    cmds++;
                    if (frame.Command == MiPlayProtocolConstants.OpenDeviceCommand)
                    {
                        var text = Encoding.UTF8.GetString(frame.Payload).TrimEnd('\0');
                        rtspPort = int.Parse(text.Split(':')[2].Split('?')[0]);
                    }
                    await ctrlStream.WriteAsync(MiPlayRustCore.EncodeCommandFrame((ushort)(frame.Command + 1), frame.Sequence), timeout.Token);
                }
            }

            using var rtspClient = new TcpClient();
            await rtspClient.ConnectAsync(IPAddress.Loopback, rtspPort, timeout.Token);
            await using var rtspStream = rtspClient.GetStream();
            rtspStream.ReadTimeout = 5000;
            var rbuf = new List<byte>();
            string ReadRtsp()
            {
                var b = new byte[2048];
                while (true)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rbuf);
                    var end = span.IndexOf("\r\n\r\n"u8);
                    if (end >= 0)
                    {
                        var head = Encoding.ASCII.GetString(span[..end]);
                        var len = 0;
                        foreach (var l in head.Split("\r\n"))
                        {
                            if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                len = int.Parse(l[(l.IndexOf(':') + 1)..].Trim());
                        }
                        if (rbuf.Count >= end + 4 + len)
                        {
                            var s = Encoding.ASCII.GetString(span[..(end + 4 + len)]);
                            rbuf.RemoveRange(0, end + 4 + len);
                            return s;
                        }
                    }
                    var r = rtspStream.Read(b, 0, b.Length);
                    Assert.True(r > 0);
                    for (var i = 0; i < r; i++) rbuf.Add(b[i]);
                }
            }

            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"u8.ToArray(), timeout.Token);
            await rtspStream.WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n"u8.ToArray(), timeout.Token);
            _ = ReadRtsp();
            _ = ReadRtsp();
            const string m3Body = "wfd_audio_codecs: AAC 00000001 00\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
            await rtspStream.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {m3Body.Length}\r\n\r\n{m3Body}"), timeout.Token);
            var m4 = ReadRtsp();
            Assert.Contains("wfd_audio_codecs: AAC 00000001 00", m4, StringComparison.Ordinal);
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n"u8.ToArray(), timeout.Token);
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n"u8.ToArray(), timeout.Token);
            await rtspStream.WriteAsync("SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n"u8.ToArray(), timeout.Token);
            var setupOk = ReadRtsp();
            var session = setupOk.Split("\r\n").First(l => l.StartsWith("Session:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Split(';')[0].Trim();
            await rtspStream.WriteAsync(Encoding.ASCII.GetBytes($"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {session}\r\n\r\n"), timeout.Token);
            _ = ReadRtsp();
            _ = ReadRtsp();
            await rtspStream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n"u8.ToArray(), timeout.Token);

            while (rbuf.Count < 4)
            {
                var r = await rtspStream.ReadAsync(tmp, timeout.Token);
                for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
            }
            var rtpLen = (rbuf[2] << 8) | rbuf[3];
            while (rbuf.Count < 4 + rtpLen)
            {
                var r = await rtspStream.ReadAsync(tmp, timeout.Token);
                for (var i = 0; i < r; i++) rbuf.Add(tmp[i]);
            }
            firstRtp = rbuf.Skip(4).Take(rtpLen).ToArray();
            await keepOpen.Task.WaitAsync(timeout.Token);
        }, timeout.Token);

        var runner = new MiPlayRustSessionRunner(
            new SyntheticToneCatalog(),
            controlPort: ctrlPort,
            advertiseV2: false,
            preference: MiPlayAudioCodecPreference.AacOnly,
            bindAddressOverride: IPAddress.Loopback,
            sharedCaptureHub: useHub ? new MiPlaySharedPcmCaptureHub(new SyntheticToneCatalog()) : null);
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);

        var uri = new Uri($"http://127.0.0.2:{ctrlPort}/control");
        var ep = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", uri, uri, uri);
        var device = new RendererDevice("uuid:rust-lx06", "Virtual LX06", "Tests", "LX06", IPAddress.Parse("127.0.0.2"), uri, ep, ep, ep, "http-get:*:*:*");
        var req = new MiPlaySystemAudioRequest(
            device,
            new CaptureSelection.SystemMix("synthetic", "Synthetic A"),
            MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath(),
            PlaybackDelayMicroseconds: 0);

        await transmitter.StartAsync(req, timeout.Token);
        await transmitter.SetCaptureSelectionAsync(new CaptureSelection.SystemMix("synthetic-2", "Synthetic B"), timeout.Token);
        var probeStart = await transmitter.StartLatencyProbeAsync(timeout.Token);
        Assert.True(probeStart > 0);
        await Task.Delay(150, timeout.Token);
        await transmitter.StopAsync();
        keepOpen.TrySetResult();
        await receiverTask;

        Assert.NotNull(firstRtp);
        Assert.Equal(MiPlayMpegTsAudioMuxer.AacStreamType, firstRtp![12 + 188 + 5 + 12]);
    }

    [Fact]
    public void RustCore_WfdTimerCodec_MatchesManagedByteForByte()
    {
        var req = new byte[MiPlayWfdTimerPacketCodec.PacketLength];
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(0, 8), 111UL);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(8, 8), 222UL);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(32, 4), 7u);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(36, 4), 9u);

        var csTablet = MiPlayWfdTimerPacketCodec.CreateTabletResponse(req, 333UL, 444UL);
        var rsTablet = MiPlayRustCore.CreateWfdTimerResponse(req, 333UL, 444UL, tabletLayout: true);
        Assert.Equal(csTablet, rsTablet);

        var csShort = MiPlayWfdTimerPacketCodec.CreateTabletResponse(req.AsSpan(0, 8), 555UL, 666UL);
        var rsShort = MiPlayRustCore.CreateWfdTimerResponse(req.AsSpan(0, 8), 555UL, 666UL, tabletLayout: true);
        Assert.Equal(csShort, rsShort);

        var csLegacy = MiPlayWfdTimerPacketCodec.CreateResponse(req, 333UL, 444UL);
        var rsLegacy = MiPlayRustCore.CreateWfdTimerResponse(req, 333UL, 444UL, tabletLayout: false);
        Assert.Equal(csLegacy, rsLegacy);
    }

    [Fact]
    public void RustCore_SafetyAuthInfoAndAudioCipher_MatchManagedByteForByte()
    {
        var csOffer = MiPlaySafetyInfoOffer.Native18_0_0_3.ToJsonPayload();
        var rsOffer = MiPlayRustCore.EncodeSafetyInfoOffer(MiPlaySafetyInfoOffer.Native18_0_0_3);
        Assert.Equal(csOffer, rsOffer);

        var csChallenge = MiPlaySafetyAuthCodec.CreateChallenge(123_456_789L);
        var rsChallengeJson = MiPlayRustCore.CreateSafetyAuthChallengeJson(123_456_789UL);
        Assert.Equal(csChallenge.ToJsonPayload(), rsChallengeJson);

        foreach (var alg in new[]
                 {
                     MiPlaySafetyHashAlgorithm.Md5,
                     MiPlaySafetyHashAlgorithm.Sha1,
                     MiPlaySafetyHashAlgorithm.Sha256,
                 })
        {
            var csAck = MiPlaySafetyAuthCodec.CreateAcknowledgement(csChallenge.AuthMessage, "secret_key", alg);
            var rsAckJson = MiPlayRustCore.CreateSafetyAuthAckJson(csChallenge.AuthMessage, "secret_key", alg);
            Assert.Equal(csAck.ToJsonPayload(), rsAckJson);
            Assert.Equal(csAck.AuthMessageAck, MiPlayRustCore.ComputeSafetyHmacHex(csChallenge.AuthMessage, "secret_key", alg));
            Assert.True(MiPlayRustCore.VerifySafetyAuthAckJson(csChallenge.AuthMessage, "secret_key", alg, csAck.ToJsonPayload()));
            Assert.False(MiPlayRustCore.VerifySafetyAuthAckJson(csChallenge.AuthMessage, "wrong_key", alg, csAck.ToJsonPayload()));
        }

        var key = Enumerable.Repeat((byte)0x11, 16).ToArray();
        var iv = Enumerable.Repeat((byte)0x22, 16).ToArray();
        var au = Encoding.UTF8.GetBytes("0123456789abcdefTAIL!");
        var csEnc = new MiPlayAudioAccessUnitCipher(key, iv);
        var csDec = new MiPlayAudioAccessUnitCipher(key, iv);
        using var rsEnc = new MiPlayRustAudioCipher(key, iv);
        using var rsDec = new MiPlayRustAudioCipher(key, iv);

        for (var i = 0; i < 2; i++)
        {
            var csRes = csEnc.Encrypt(au);
            var rsRes = rsEnc.Encrypt(au);
            Assert.Equal(csRes.StartingIv, rsRes.StartingIv);
            Assert.Equal(csRes.Payload, rsRes.Payload);
            Assert.Equal(au, rsDec.Decrypt(csRes.Payload));
            Assert.Equal(au, csDec.Decrypt(rsRes.Payload));
        }
    }

    [Fact]
    public void RustCore_MdnsResponseParser_DecodesCompressedPtrSrvTxtAOverFfi()
    {
        var pkt = new List<byte>();
        pkt.AddRange(new byte[] { 0x00, 0x00, 0x84, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x03 });
        var svcOff = pkt.Count;
        pkt.AddRange("\x07_miplay\x04_tcp\x05local\x00"u8);
        pkt.AddRange(new byte[] { 0x00, 0x0C, 0x00, 0x01, 0x00, 0x00, 0x00, 0x78 });
        var ptrLenPos = pkt.Count;
        pkt.AddRange(new byte[] { 0x00, 0x00 });
        var instOff = pkt.Count;
        pkt.AddRange("\x06Office"u8);
        pkt.Add(0xC0);
        pkt.Add((byte)svcOff);
        var ptrLen = (ushort)(pkt.Count - ptrLenPos - 2);
        pkt[ptrLenPos] = (byte)(ptrLen >> 8);
        pkt[ptrLenPos + 1] = (byte)(ptrLen & 0xFF);

        pkt.Add(0xC0);
        pkt.Add((byte)instOff);
        pkt.AddRange(new byte[] { 0x00, 0x21, 0x00, 0x01, 0x00, 0x00, 0x00, 0x78 });
        var srvLenPos = pkt.Count;
        pkt.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x22, 0xC3 }); // port 8899
        var hostOff = pkt.Count;
        pkt.AddRange("\x04lx06\x05local\x00"u8);
        var srvLen = (ushort)(pkt.Count - srvLenPos - 2);
        pkt[srvLenPos] = (byte)(srvLen >> 8);
        pkt[srvLenPos + 1] = (byte)(srvLen & 0xFF);

        pkt.Add(0xC0);
        pkt.Add((byte)instOff);
        pkt.AddRange(new byte[] { 0x00, 0x10, 0x00, 0x01, 0x00, 0x00, 0x00, 0x78, 0x00, 0x0B });
        pkt.AddRange("\x0Amodel=LX06"u8);

        pkt.Add(0xC0);
        pkt.Add((byte)hostOff);
        pkt.AddRange(new byte[] { 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x78, 0x00, 0x04, 192, 168, 10, 58 });

        var json = MiPlayRustCore.ParseMdnsResponseJson(pkt.ToArray());
        Assert.Contains("\"instance\":\"Office._miplay._tcp.local\"", json, StringComparison.Ordinal);
        Assert.Contains("\"ipv4\":\"192.168.10.58\"", json, StringComparison.Ordinal);
        Assert.Contains("\"port\":8899", json, StringComparison.Ordinal);
        Assert.Contains("\"model\":\"LX06\"", json, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "LocalOnly")]
    public async Task RustCore_EngineRuntimeTimeOffset_SendsCSeq6OverLoopback()
    {
        using var engine = new MiPlayRustStreamEngine(
            IPAddress.Loopback,
            advertiseV2: true,
            preference: MiPlayAudioCodecPreference.AutoPreferLowLatency,
            initialTimeOffsetUs: 0);
        engine.Start();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, engine.ControlPort);
        await using var stream = client.GetStream();
        stream.ReadTimeout = 5000;
        var rxBuf = new List<byte>();

        string ReadNextRtsp()
        {
            var tmp = new byte[2048];
            while (true)
            {
                var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rxBuf);
                var headerEnd = span.IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    var head = Encoding.ASCII.GetString(span[..headerEnd]);
                    var contentLength = 0;
                    foreach (var line in head.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            contentLength = int.Parse(line[(line.IndexOf(':') + 1)..].Trim());
                    }
                    var total = headerEnd + 4 + contentLength;
                    if (rxBuf.Count >= total)
                    {
                        var text = Encoding.ASCII.GetString(span[..total]);
                        rxBuf.RemoveRange(0, total);
                        return text;
                    }
                }
                var n = stream.Read(tmp, 0, tmp.Length);
                Assert.True(n > 0);
                for (var i = 0; i < n; i++) rxBuf.Add(tmp[i]);
            }
        }

        _ = ReadNextRtsp();
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"u8.ToArray());
        await stream.WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n"u8.ToArray());
        _ = ReadNextRtsp();
        _ = ReadNextRtsp();
        const string m3Body = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {m3Body.Length}\r\n\r\n{m3Body}"));
        _ = ReadNextRtsp();
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n"u8.ToArray());
        _ = ReadNextRtsp();
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n"u8.ToArray());
        await stream.WriteAsync("SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n"u8.ToArray());
        var setupOk = ReadNextRtsp();
        var session = setupOk.Split("\r\n").First(l => l.StartsWith("Session:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Split(';')[0].Trim();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {session}\r\n\r\n"));
        _ = ReadNextRtsp();
        _ = ReadNextRtsp();
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n"u8.ToArray());

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && engine.GetStats().State != (uint)MiPlayRustEngineState.Streaming)
            await Task.Delay(5);

        engine.UpdateTimeOffsetUs(750_000UL);
        var rtTimeOffset = ReadNextRtsp();
        Assert.StartsWith("TIME_OFFSET ", rtTimeOffset, StringComparison.Ordinal);
        Assert.Contains("CSeq: 6", rtTimeOffset, StringComparison.Ordinal);
        Assert.Contains("TimeOffset:750000", rtTimeOffset, StringComparison.Ordinal);
        await stream.WriteAsync("RTSP/1.0 200 OK\r\nCSeq: 6\r\n\r\n"u8.ToArray());
        engine.Stop();
    }

    [Fact]
    public void RustCore_CoapDeviceInfoAddMirrorAndExtendedCodecs_MatchManagedByteForByte()
    {
        var coapMsg = new MiPlayCoapMessage(
            MiPlayCoapMessageType.Write,
            MiPlayCoapMessage.CreateTargetId(0x0012, 0x0034),
            Encoding.UTF8.GetBytes("hello"),
            0x01020304,
            8899,
            [0xAA, 0xBB, 0xCC]);
        var csCoap = MiPlayCoapMessageCodec.EncodeMessages([coapMsg]);
        var rsCoap = MiPlayRustCore.EncodeCoapMessage(coapMsg);
        Assert.Equal(csCoap, rsCoap);

        var devInfoBytes = MiPlayLegacyDeviceInfoPayloadCodec.Encode(
            [new("model", "S12"), new("name", "LivingRoom")]);
        var devInfoJson = MiPlayRustCore.DecodeDeviceInfoToJson(devInfoBytes);
        Assert.Equal("{\"model\":\"S12\",\"name\":\"LivingRoom\"}", devInfoJson);

        var ip = IPAddress.Parse("192.168.10.58");
        var csAddMirror = new MiPlayAddMirrorRequest(ip, 7236).ToPayloadBytes();
        var rsAddMirror = MiPlayRustCore.EncodeAddMirrorPayload(ip, 7236);
        Assert.Equal(csAddMirror, rsAddMirror);

        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        Assert.Equal(0x8C, MiPlayRustCore.MuxCodecToTs(MiPlayAudioEncodeType.AacEld, payload, 48_000, 9_000, 9_000)[188 + 5 + 12]);
        Assert.Equal(0x91, MiPlayRustCore.MuxCodecToTs(MiPlayAudioEncodeType.Flac, payload, 48_000, 9_000, 9_000)[188 + 5 + 12]);
        Assert.Equal(0x93, MiPlayRustCore.MuxCodecToTs(MiPlayAudioEncodeType.Lhdc, payload, 48_000, 9_000, 9_000)[188 + 5 + 12]);
    }

    [Fact]
    public void RustCore_PcmRingRoutingResamplingAndCoapPost_WorkOverFfi()
    {
        var frame = new byte[4];
        BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(0, 2), 1000);
        BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(2, 2), -500);
        var mono = MiPlayRustCore.RoutePcm16Stereo(frame, route: 3);
        Assert.Equal(250, BinaryPrimitives.ReadInt16LittleEndian(mono.AsSpan(0, 2)));
        Assert.Equal(250, BinaryPrimitives.ReadInt16LittleEndian(mono.AsSpan(2, 2)));

        var input44 = new byte[441 * 4];
        var resampled48 = MiPlayRustCore.ResamplePcm16Stereo(input44, 44_100, 48_000);
        Assert.InRange(resampled48.Length / 4, 478, 482);

        using var ring = new MiPlayRustPcmRingBuffer(frameBytes: 16, sampleRate: 48_000, maxFrames: 2, route: 0);
        ring.Write([1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 100);
        var (outFrame, pts, underrun) = ring.ReadOrSilence(10);
        Assert.False(underrun);
        Assert.Equal(100UL, pts);
        Assert.Equal(1, outFrame[0]);
        var (_, _, silUnderrun) = ring.ReadOrSilence(5);
        Assert.True(silUnderrun);
        Assert.Equal(1UL, ring.GetStats().Underruns);

        var coapPost = MiPlayRustCore.EncodeCoapPostPacket(0x1234, [0xAB], "/32", "hi"u8);
        Assert.Equal(0x41, coapPost[0]); // Ver=1, CON=0, TKL=1
        Assert.Equal(0x02, coapPost[1]); // POST
        Assert.Equal(0x12, coapPost[2]);
        Assert.Equal(0x34, coapPost[3]);
        Assert.Equal(0xAB, coapPost[4]);
    }

    private sealed class SyntheticToneCatalog : IAudioSourceCatalog
    {
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [new("synthetic", "Synthetic")];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => new SyntheticToneSource(selection);
    }

    [Fact]
    public void NearbyBleUwbAndP2pHelpersRoundTripViaRustFfi()
    {
        // BLE AD structure: Service Data (0x16), UUID 0xFE95, fc=0x0030 (MAC+cap), pid=0x051F, cnt=5,
        // reversed MAC 63:EE:DD:CC:BB:AA, cap=0x2D, idHash=1122
        byte[] ad =
        [
            15, 0x16, 0x95, 0xFE,
            0x30, 0x00, 0x1F, 0x05, 0x05,
            0x63, 0xEE, 0xDD, 0xCC, 0xBB, 0xAA,
            0x2D,
            0x11, 0x22,
        ];
        // Note: length byte must match remaining bytes (17)
        ad[0] = (byte)(ad.Length - 1);

        var bleJson = MiPlayRustCore.ParseBleAdvertisementJson(ad, rssiDbm: -50, txPowerDbm: -59);
        Assert.NotNull(bleJson);
        Assert.Contains("\"mac\":\"AA:BB:CC:DD:EE:63\"", bleJson, StringComparison.Ordinal);
        Assert.Contains("\"idHash\":\"1122\"", bleJson, StringComparison.Ordinal);

        Assert.True(MiPlayRustCore.IsUwbPointedAt(120, -10f, 5f));
        Assert.False(MiPlayRustCore.IsUwbPointedAt(120, 45f, 5f));
        Assert.False(MiPlayRustCore.IsUwbPointedAt(300, 0f, 0f));

        byte[] mac = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x63];
        var p2pJson = MiPlayRustCore.EncodeP2pLinkConfigJson(
            "DIRECT-LX06-6333",
            "secret123",
            5_180,
            mac,
            IPAddress.Parse("192.168.49.1"),
            5_000);
        Assert.Contains("\"p2p_ssid\":\"DIRECT-LX06-6333\"", p2pJson, StringComparison.Ordinal);
        Assert.Contains("\"p2p_freq\":5180", p2pJson, StringComparison.Ordinal);
        Assert.Contains("\"goIp\":\"192.168.49.1\"", p2pJson, StringComparison.Ordinal);
        Assert.Contains("\"p2pMac\":\"AA:BB:CC:DD:EE:63\"", p2pJson, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "LocalOnly")]
    public async Task RustEngineSendMediaMetadataEmits0x0012ControlFrame()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var controlPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var receivedTask = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync();
            await using var stream = peer.GetStream();
            var header = new byte[9];
            while (true)
            {
                await stream.ReadExactlyAsync(header);
                Assert.Equal((byte)'$', header[0]);
                var cmd = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1, 2));
                var len = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5, 4));
                var payload = new byte[len];
                if (len > 0) await stream.ReadExactlyAsync(payload);
                if (cmd == 0x0012)
                {
                    var text = Encoding.UTF8.GetString(payload);
                    if (text.Contains("\"mTitle\":\"Song\"", StringComparison.Ordinal))
                    {
                        return (cmd, text);
                    }
                }
            }
        });

        using var engine = new MiPlayRustStreamEngine(IPAddress.Loopback, advertiseV2: true);
        engine.Start();
        engine.ConnectControl(IPAddress.Loopback, controlPort);
        engine.SendMediaMetadata("Artist", "Album", "Song", 180_000, "Spotify", 40);

        var (cmd, json) = await receivedTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((ushort)0x0012, cmd);
        Assert.Contains("\"mArtist\":\"Artist\"", json, StringComparison.Ordinal);
        Assert.Contains("\"mAlbum\":\"Album\"", json, StringComparison.Ordinal);
        Assert.Contains("\"mTitle\":\"Song\"", json, StringComparison.Ordinal);
        Assert.Contains("\"mDuration\":180000", json, StringComparison.Ordinal);
        Assert.Contains("\"mSourceName\":\"Spotify\"", json, StringComparison.Ordinal);
        engine.Stop();
    }

    private sealed class SyntheticToneSource(CaptureSelection selection) : IAudioCaptureSource
    {
        private CancellationTokenSource? _cts;
        private Task? _task;
        public CaptureSelection Selection { get; } = selection;
        public bool IsRunning { get; private set; }
        public CaptureHealth Health { get; } = new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed { add { } remove { } }

        public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            IsRunning = true;
            var token = _cts.Token;
            _task = Task.Run(async () =>
            {
                var frame = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];
                long pts = 0;
                while (!token.IsCancellationRequested)
                {
                    destination.Write(frame, (ulong)pts, false);
                    pts += 21_333;
                    await Task.Delay(15, token);
                }
            }, token);
            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            IsRunning = false;
            _cts?.Cancel();
            if (_task is not null) { try { await _task; } catch { } }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _cts?.Dispose();
        }
    }

    [Fact]
    public void AlignIndexToWallClock_KeepsNormalPacingAndCatchesUpAfterStall()
    {
        var startTicks = 1_000_000L;
        ulong index = 10; // 10 * 512 / 48000 = 106.67 ms

        // 1. Small drift (15 ms ahead of index) must NOT jump index.
        var normalNowTicks = startTicks + (long)Math.Round(0.121 * Stopwatch.Frequency);
        MiPlayRustSessionRunner.AlignIndexToWallClock(ref index, 512UL, 48_000, startTicks, normalNowTicks);
        Assert.Equal(10UL, index);

        // 2. Large stall (100 ms ahead of index, e.g. 2 underruns) must advance index to wall clock.
        var stallNowTicks = startTicks + (long)Math.Round(0.2067 * Stopwatch.Frequency);
        MiPlayRustSessionRunner.AlignIndexToWallClock(ref index, 512UL, 48_000, startTicks, stallNowTicks);
        Assert.True(index >= 19UL, $"Expected catch-up index >= 19, got {index}");
    }
}
