using System.Buffers.Binary;
using System.Net;
using System.Text;
using DLNACast.Core.MiPlay;

namespace DLNACast.Tests;

public sealed class MiPlayOfficialProtocolAlignmentTests
{
    [Fact]
    public void AudioFormats_ParsesAndFormatsHyperOsV2Spec()
    {
        Assert.True(MiPlayAudioFormats.TryParseV2FormatSpec("3 3 2", out var parsed));
        Assert.True(parsed.IsEnabled(MiPlayAudioEncodeType.Lpcm, 0));
        Assert.True(parsed.IsEnabled(MiPlayAudioEncodeType.Lpcm, 1));
        Assert.True(parsed.IsEnabled(MiPlayAudioEncodeType.Aac, 0));
        Assert.True(parsed.IsEnabled(MiPlayAudioEncodeType.Aac, 1));
        Assert.False(parsed.IsEnabled(MiPlayAudioEncodeType.AacEld, 0));
        Assert.True(parsed.IsEnabled(MiPlayAudioEncodeType.AacEld, 1));
        Assert.Equal("3 3 2", parsed.FormatV2Spec());
    }

    [Fact]
    public void AudioFormats_PickBestFormat_FallsBackToLegacyAac48kForLx06()
    {
        var source = MiPlayAudioFormats.CreateDefaultSourceFormats();
        var lx06Body =
            "wfd_audio_codecs: AAC 00000001 00\r\n" +
            "wfd_video_formats: none\r\n" +
            "wfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";

        Assert.True(MiPlayAudioFormats.TryParseFromM3Body(lx06Body, out var sink, out var supportsV2));
        Assert.False(supportsV2);

        var negotiated = source.PickBestFormat(sink, MiPlayAudioCodecPreference.AutoPreferLowLatency, supportsV2);
        Assert.Equal(MiPlayAudioEncodeType.Aac, negotiated.EncodeType);
        Assert.Equal(48_000, negotiated.SampleRate);
        Assert.False(negotiated.UseV2Header);
        Assert.Equal("AAC 00000001 00", negotiated.LegacyToken);
        Assert.Equal("wfd_audio_codecs: AAC 00000001 00", negotiated.ToHeaderLine());
    }

    [Fact]
    public void AudioFormats_PickBestFormat_SelectsLegacyLpcmWhenAdvertised()
    {
        var source = MiPlayAudioFormats.CreateDefaultSourceFormats();
        var body =
            "wfd_audio_codecs: LPCM 00000002 00, AAC 00000001 00\r\n" +
            "wfd_video_formats: none\r\n" +
            "wfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";

        Assert.True(MiPlayAudioFormats.TryParseFromM3Body(body, out var sink, out var supportsV2));
        Assert.False(supportsV2);

        var negotiated = source.PickBestFormat(sink, MiPlayAudioCodecPreference.LpcmPreferred, supportsV2);
        Assert.Equal(MiPlayAudioEncodeType.Lpcm, negotiated.EncodeType);
        Assert.Equal(48_000, negotiated.SampleRate);
        Assert.Equal("LPCM 00000002 00", negotiated.LegacyToken);
        Assert.Equal("wfd_audio_codecs: LPCM 00000002 00", negotiated.ToHeaderLine());
    }

    [Fact]
    public void AudioFormats_PickBestFormat_SelectsV2LpcmWhenSinkSupportsV2()
    {
        var source = MiPlayAudioFormats.CreateDefaultSourceFormats();
        var body =
            "wfd_audio_codecs_v2: 3 3 0\r\n" +
            "wfd_video_formats: none\r\n" +
            "wfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";

        Assert.True(MiPlayAudioFormats.TryParseFromM3Body(body, out var sink, out var supportsV2));
        Assert.True(supportsV2);

        var negotiated = source.PickBestFormat(sink, MiPlayAudioCodecPreference.AutoPreferLowLatency, supportsV2);
        Assert.Equal(MiPlayAudioEncodeType.Lpcm, negotiated.EncodeType);
        Assert.Equal(1, negotiated.FormatIndex);
        Assert.True(negotiated.UseV2Header);
        Assert.Equal("wfd_audio_codecs_v2: 0 1", negotiated.ToHeaderLine());
    }

    [Fact]
    public void WfdRtspSession_V2Mode_NegotiatesLpcmWhileLegacyDefaultUnchanged()
    {
        var timestamp = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var defaultQuery = Encoding.ASCII.GetString(MiPlayWfdSourceRtspMessages.EncodeCapabilityQuery(timestamp));
        Assert.DoesNotContain("wfd_audio_codecs_v2", defaultQuery, StringComparison.Ordinal);

        var v2Query = Encoding.ASCII.GetString(MiPlayWfdSourceRtspMessages.EncodeCapabilityQuery(timestamp, includeV2AudioCodecs: true));
        Assert.Contains("wfd_audio_codecs_v2\r\n", v2Query, StringComparison.Ordinal);

        var session = new MiPlayWfdSourceRtspSession(
            IPAddress.Parse("192.168.10.58"),
            7275,
            "123456",
            advertiseV2AudioCodecs: true,
            audioCodecPreference: MiPlayAudioCodecPreference.AutoPreferLowLatency);
        var start = session.Start(timestamp);
        Assert.True(start.Accepted);

        var okOptions = Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n");
        var rxOptions = Encoding.ASCII.GetBytes(
            "OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n");
        Assert.True(session.ProcessInbound(okOptions, timestamp, 0).Accepted);
        var capTransition = session.ProcessInbound(rxOptions, timestamp, 0);
        Assert.True(capTransition.Accepted);
        Assert.Contains("wfd_audio_codecs_v2\r\n", Encoding.ASCII.GetString(capTransition.OutboundMessages[1]), StringComparison.Ordinal);

        var m3Body =
            "wfd_audio_codecs_v2: 2 2 0\r\n" +
            "wfd_video_formats: none\r\n" +
            "wfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        var m3Response = Encoding.ASCII.GetBytes(
            $"RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {m3Body.Length}\r\n\r\n{m3Body}");
        var m4Transition = session.ProcessInbound(m3Response, timestamp, 0);
        Assert.True(m4Transition.Accepted);
        Assert.Equal(MiPlayAudioEncodeType.Lpcm, session.NegotiatedAudioFormat.EncodeType);
        Assert.True(session.NegotiatedAudioFormat.UseV2Header);
        Assert.Contains("wfd_audio_codecs_v2: 0 1\r\n", Encoding.ASCII.GetString(m4Transition.OutboundMessages[0]), StringComparison.Ordinal);
    }

    [Fact]
    public void MpegTsAudioMuxer_MuxLpcmAccessUnit_EmitsOfficialDescriptorAndBigEndianSamples()
    {
        var muxer = new MiPlayMpegTsAudioMuxer();
        var pcm = new byte[16];
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(0, 2), 0x1234);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2, 2), -0x2345);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4, 2), 0x5678);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(6, 2), 0x0001);

        var accessUnit = muxer.MuxLpcmAccessUnit(pcm, 48_000, presentationTimestamp90Khz: 9_000, programClockReference90Khz: 9_000);
        Assert.True(accessUnit.ContainsProgramTables);
        Assert.Equal(4, accessUnit.PacketCount); // PAT + PMT + PCR + PES

        // Packet 1 is PMT (PID 0x0100)
        var pmt = accessUnit.TransportStream.AsSpan(188, 188);
        Assert.Equal(0x47, pmt[0]);
        Assert.Equal(0x41, pmt[1]);
        Assert.Equal(0x00, pmt[2]);
        // pointer_field = 0 at byte 4, section starts at byte 5
        Assert.Equal(MiPlayMpegTsAudioMuxer.LpcmStreamType, pmt[5 + 12]);
        Assert.Equal(4, pmt[5 + 16]); // descriptor length
        Assert.Equal(0x83, pmt[5 + 17]);
        Assert.Equal(0x02, pmt[5 + 18]);
        Assert.Equal(0x46, pmt[5 + 19]); // 48 kHz
        Assert.Equal(0x2f, pmt[5 + 20]);

        // Packet 3 is PES (PID 0x1100) with adaptation field stuffing because PES is 36 bytes.
        var audioPacket = accessUnit.TransportStream.AsSpan(3 * 188, 188);
        var adaptationLen = audioPacket[4];
        var pesStart = 5 + adaptationLen;
        Assert.Equal(0x00, audioPacket[pesStart]);
        Assert.Equal(0x00, audioPacket[pesStart + 1]);
        Assert.Equal(0x01, audioPacket[pesStart + 2]);
        Assert.Equal(MiPlayMpegTsAudioMuxer.PrivateStream1Id, audioPacket[pesStart + 3]);
        Assert.Equal(0xa0, audioPacket[pesStart + 16]);
        Assert.Equal(4, audioPacket[pesStart + 17]); // 16 bytes / 4 bytes per stereo 16-bit frame
        Assert.Equal(0x12, audioPacket[pesStart + 20]);
        Assert.Equal(0x34, audioPacket[pesStart + 21]);
        Assert.Equal(unchecked((short)-0x2345), BinaryPrimitives.ReadInt16BigEndian(audioPacket.Slice(pesStart + 22, 2)));
    }

    [Fact]
    public void ClockSync_LinearRegressionAndBurstFiltering_TracksDriftAndManualOffset()
    {
        var regression = new MiPlayLinearRegression(16);
        for (var i = 0; i < 10; i++)
        {
            regression.AddPoint(i, 50.0 + (2.5 * i));
        }

        Assert.True(regression.TryApproximateLine(out var slope, out var intercept, out var rSquared));
        Assert.InRange(slope, 2.499, 2.501);
        Assert.InRange(intercept, 49.999, 50.001);
        Assert.InRange(rSquared, 0.9999, 1.0001);

        var sync = new MiPlayClockSync(regressionWindowSize: 16, burstSize: 2);
        // True offset grows by +100 ppm (+100 us per 1 s).
        for (var sec = 0; sec < 6; sec++)
        {
            var t1 = sec * 1_000_000L;
            var offset = 5_000L + (sec * 100L);
            // High-RTT noisy sample should be ignored in favor of low-RTT sample.
            sync.AddSample(new MiPlayTimerSample(t1, t1 + offset + 5_000, t1 + offset + 5_100, t1 + 10_200));
            sync.AddSample(new MiPlayTimerSample(t1, t1 + offset + 100, t1 + offset + 150, t1 + 250));
        }

        Assert.Equal(6, sync.AcceptedSampleCount);
        Assert.InRange(sync.CurrentDriftPpm, 95.0, 105.0);
        Assert.Equal(200, sync.BestRoundTripUs);

        sync.ApplyManualOffsetUs(500);
        var projected = sync.CalculateSyncedTimeUs(10_000_000);
        Assert.InRange(projected, 10_000_000 + 6_500 - 20, 10_000_000 + 6_500 + 20);
    }

    [Fact]
    public void AudioHistoryBuffer_RetainsOneSecondAndProvidesLateJoinSnapshot()
    {
        var buffer = new MiPlayAudioHistoryBuffer();
        for (var i = 0; i < 60; i++)
        {
            buffer.Append(new MiPlayEncodedAccessUnit([(byte)i], PresentationTimeMicroseconds: (ulong)(i * 25_000L), false));
        }

        // Total span is 59 * 25 ms = 1475 ms; oldest entries >= 1000 ms old are pruned.
        var snapshot = buffer.SnapshotForLateJoiner();
        Assert.NotEmpty(snapshot);
        var newestPts = snapshot[^1].PresentationTimeMicroseconds;
        var oldestPts = snapshot[0].PresentationTimeMicroseconds;
        Assert.True(newestPts - oldestPts < (ulong)MiPlayAudioHistoryBuffer.DefaultRetentionWindowUs);

        var shortBackfill = buffer.SnapshotForLateJoiner(TimeSpan.FromMilliseconds(100));
        Assert.True(shortBackfill.Count <= 5);
        Assert.Equal(newestPts, shortBackfill[^1].PresentationTimeMicroseconds);
    }
}
