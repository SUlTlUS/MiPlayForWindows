use std::io::{Read, Write};
use std::net::{Ipv4Addr, SocketAddrV4, TcpStream};
use std::thread;
use std::time::{Duration, Instant};

use miplay_core::audio_formats::{AudioCodecPreference, AudioEncodeType, AudioFormats};
use miplay_core::clock_sync::{ClockSync, TimerSample};
use miplay_core::history::{AudioHistoryBuffer, HistoryPacket, DEFAULT_RETENTION_WINDOW_US};
use miplay_core::mpeg_ts::{LPCM_STREAM_TYPE, PRIVATE_STREAM_1_ID};
use miplay_core::rtsp::RtspMessage;
use miplay_core::session::{EngineState, MiPlayStreamEngine};

fn read_next_rtsp(stream: &mut TcpStream, buf: &mut Vec<u8>) -> RtspMessage {
    let mut tmp = [0u8; 2048];
    loop {
        if let Some((msg, consumed)) = RtspMessage::try_decode(buf) {
            buf.drain(..consumed);
            return msg;
        }
        let n = stream.read(&mut tmp).expect("read failed");
        assert!(n > 0, "unexpected EOF waiting for RTSP");
        buf.extend_from_slice(&tmp[..n]);
    }
}

fn read_exact_interleaved_rtp(stream: &mut TcpStream, buf: &mut Vec<u8>) -> Vec<u8> {
    let mut tmp = [0u8; 4096];
    loop {
        if buf.len() >= 4 && buf[0] == 0x24 {
            let len = u16::from_be_bytes([buf[2], buf[3]]) as usize;
            if buf.len() >= 4 + len {
                let rtp = buf[4..4 + len].to_vec();
                buf.drain(..4 + len);
                return rtp;
            }
        }
        let n = stream.read(&mut tmp).expect("read RTP failed");
        assert!(n > 0, "unexpected EOF waiting for RTP");
        buf.extend_from_slice(&tmp[..n]);
    }
}

fn run_virtual_receiver_handshake(port: u16, m3_body: &str) -> (TcpStream, Vec<u8>, String) {
    run_virtual_receiver_handshake_with_version(port, "2.0", m3_body)
}

fn run_virtual_receiver_handshake_with_version(
    port: u16,
    lib_version: &str,
    m3_body: &str,
) -> (TcpStream, Vec<u8>, String) {
    let mut sock = TcpStream::connect(SocketAddrV4::new(Ipv4Addr::LOCALHOST, port)).unwrap();
    sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
    let mut buf = Vec::new();

    // 1. Receive source OPTIONS CSeq 1, reply 200 OK and send receiver OPTIONS CSeq 1
    let src_opt = read_next_rtsp(&mut sock, &mut buf);
    assert_eq!(src_opt.start_line, "OPTIONS * RTSP/1.0");
    sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n").unwrap();
    let rx_opt = format!(
        "OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: {}\r\n\r\n",
        lib_version
    );
    sock.write_all(rx_opt.as_bytes()).unwrap();

    // 2. Receive OPTIONS response and GET_PARAMETER CSeq 2
    let _rx_opt_ok = read_next_rtsp(&mut sock, &mut buf);
    let m3_req = read_next_rtsp(&mut sock, &mut buf);
    assert!(m3_req.start_line.starts_with("GET_PARAMETER "));
    let m3_resp = format!(
        "RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {}\r\n\r\n{}",
        m3_body.len(),
        m3_body
    );
    sock.write_all(m3_resp.as_bytes()).unwrap();

    // 3. Receive SET_PARAMETER CSeq 3 (selected codec!)
    let m4_req = read_next_rtsp(&mut sock, &mut buf);
    let selected_body = String::from_utf8(m4_req.body.clone()).unwrap();
    sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n").unwrap();

    // 4. Receive SETUP trigger CSeq 4
    let trig = read_next_rtsp(&mut sock, &mut buf);
    assert!(String::from_utf8_lossy(&trig.body).contains("wfd_trigger_method: SETUP"));
    sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n").unwrap();

    // 5. Send SETUP CSeq 2
    sock.write_all(b"SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n").unwrap();
    let setup_ok = read_next_rtsp(&mut sock, &mut buf);
    assert_eq!(setup_ok.start_line, "RTSP/1.0 200 OK");
    let session = setup_ok.get_header("Session").unwrap().split(';').next().unwrap().to_string();

    // 6. Send PLAY CSeq 3
    let play = format!("PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {}\r\n\r\n", session);
    sock.write_all(play.as_bytes()).unwrap();
    let play_ok = read_next_rtsp(&mut sock, &mut buf);
    assert_eq!(play_ok.start_line, "RTSP/1.0 200 OK");

    // 7. Receive TIME_OFFSET CSeq 5 and ack
    let to_req = read_next_rtsp(&mut sock, &mut buf);
    assert!(to_req.start_line.starts_with("TIME_OFFSET "));
    sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n").unwrap();

    (sock, buf, selected_body)
}

fn wait_until_streaming(engine: &MiPlayStreamEngine) {
    let deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < deadline {
        if engine.stats().state == EngineState::Streaming as u32 {
            return;
        }
        thread::sleep(Duration::from_millis(5));
    }
    panic!("engine did not reach Streaming state");
}

#[test]
fn loopback_legacy_lx06_aac_streams_valid_rtp_mpeg_ts() {
    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        false,
        AudioCodecPreference::AacOnly,
        0,
    );
    engine.start(0).unwrap();
    let port = engine.control_port();

    let rx = thread::spawn(move || {
        let m3 = "wfd_audio_codecs: AAC 00000001 00\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut sock, mut buf, selected) = run_virtual_receiver_handshake(port, m3);
        assert!(selected.contains("wfd_audio_codecs: AAC 00000001 00"));
        let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
        assert_eq!(rtp[1] & 0x7F, 33); // MP2T
        assert_ne!(rtp[1] & 0x80, 0);  // final-fragment marker bit
        // TS starts at rtp[12], packet 0 = PAT, packet 1 = PMT (stream_type 0x0F)
        let pmt = &rtp[12 + 188..12 + 376];
        assert_eq!(pmt[5 + 12], 0x0F);
    });

    wait_until_streaming(&engine);
    let mut adts = [0u8; 16];
    adts[0] = 0xFF;
    adts[1] = 0xF1;
    engine.push_adts(&adts, 0).unwrap();
    rx.join().unwrap();
    let st = engine.stats();
    assert_eq!(st.negotiated_encode_type, AudioEncodeType::Aac as u32);
    assert_eq!(st.access_units, 1);
    assert!(st.wire_bytes > 0);
    engine.stop();
}

#[test]
fn loopback_hyperos_v2_lpcm_streams_0x83_descriptor_and_0xbd_pes() {
    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    engine.start(0).unwrap();
    let port = engine.control_port();

    let rx = thread::spawn(move || {
        let m3 = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut sock, mut buf, selected) = run_virtual_receiver_handshake(port, m3);
        assert!(selected.contains("wfd_audio_codecs_v2: 0 1"));
        let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
        let pmt = &rtp[12 + 188..12 + 376];
        assert_eq!(pmt[5 + 12], LPCM_STREAM_TYPE);
        assert_eq!(&pmt[5 + 17..5 + 21], &[0x83, 0x02, 0x46, 0x2F]);

        let audio_pkt = &rtp[12 + 3 * 188..12 + 4 * 188];
        let adapt = audio_pkt[4] as usize;
        let pes_start = 5 + adapt;
        assert_eq!(audio_pkt[pes_start + 3], PRIVATE_STREAM_1_ID);
        // Official HyperOS 2.0 `0xFF` V2 LPCM header (MirrorIO::addPcmHead):
        // [0xFF, 0x03, len=14, ch=2, bits=16, rate=48000, samples=4, len=16, pcm_len=16, pts_us=0]
        let v2_hdr = &audio_pkt[pes_start + 16..pes_start + 48];
        assert_eq!(&v2_hdr[0..2], &[0xFF, 0x03]);
        assert_eq!(&v2_hdr[2..6], &14u32.to_be_bytes());
        assert_eq!(v2_hdr[6], 2);
        assert_eq!(v2_hdr[7], 16);
        assert_eq!(&v2_hdr[8..12], &48_000u32.to_be_bytes());
        assert_eq!(&v2_hdr[12..16], &4u32.to_be_bytes());
        assert_eq!(&v2_hdr[16..20], &16u32.to_be_bytes());
        assert_eq!(&v2_hdr[20..24], &16u32.to_be_bytes());
        let first_pts_us = u64::from_be_bytes(v2_hdr[24..32].try_into().unwrap());
        assert_eq!(first_pts_us, 0, "expected 0-based pts_us");
        // Raw little-endian PCM16 samples (no byte swap in V2 LPCM)
        assert_eq!(&audio_pkt[pes_start + 48..pes_start + 50], &[0x34, 0x12]);

        // Read frames 1..15 and verify AU 13 (which carries PAT/PMT/PCR) uses 0xFF 0x02 (data only)
        // and monotonic pts_us advances by exact frame duration (20_000 us per frame).
        let mut au13_verified = false;
        let mut prev_pts_us = first_pts_us;
        let mut seen_au = 0usize;
        while seen_au < 14 {
            let next_rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
            let ts = &next_rtp[12..];
            let mut off = 0usize;
            while off + 188 <= ts.len() {
                let pkt = &ts[off..off + 188];
                off += 188;
                let pid = (((pkt[1] & 0x1F) as u16) << 8) | (pkt[2] as u16);
                let pusi = (pkt[1] & 0x40) != 0;
                if pid == 0x1100 && pusi {
                    seen_au += 1;
                    let afc = (pkt[3] >> 4) & 0x03;
                    let pes_off = if afc == 3 { 5 + pkt[4] as usize } else { 4 };
                    assert_eq!(pkt[pes_off + 3], PRIVATE_STREAM_1_ID);
                    let hdr = &pkt[pes_off + 16..pes_off + 34];
                    assert_eq!(&hdr[0..2], &[0xFF, 0x02], "AU {} must use data-only 0xFF 0x02", seen_au);
                    assert_eq!(&hdr[2..6], &16u32.to_be_bytes());
                    assert_eq!(&hdr[6..10], &16u32.to_be_bytes());
                    let cur_pts_us = u64::from_be_bytes(hdr[10..18].try_into().unwrap());
                    assert_eq!(cur_pts_us, prev_pts_us + 20_000, "AU {} pts_us mismatch", seen_au);
                    prev_pts_us = cur_pts_us;
                    if seen_au == 13 {
                        au13_verified = true;
                    }
                }
            }
        }
        assert!(au13_verified, "expected to verify AU 13");
    });

    wait_until_streaming(&engine);
    let neg_summary = engine.last_negotiation();
    assert!(neg_summary.contains("ver=[2.0]"), "unexpected summary: {}", neg_summary);
    assert!(neg_summary.contains("m3=["), "unexpected summary: {}", neg_summary);
    assert!(
        neg_summary.contains("m4=[wfd_audio_codecs_v2: 0 1]"),
        "unexpected summary: {}",
        neg_summary
    );
    let mut pcm = [0u8; 16];
    pcm[0] = 0x34;
    pcm[1] = 0x12;
    for i in 0..15u64 {
        engine.push_pcm16(&pcm, 48_000, i * 20_000).unwrap();
    }
    rx.join().unwrap();
    let st = engine.stats();
    assert_eq!(st.negotiated_encode_type, AudioEncodeType::Lpcm as u32);
    assert_eq!(st.negotiated_use_v2, 1);
    assert_eq!(st.history_count, 15);
    engine.stop();
}

#[test]
fn clock_sync_and_history_buffer_behave_like_hyperos_2() {
    let mut sync = ClockSync::new(16, 2);
    for sec in 0..6 {
        let t1 = sec * 1_000_000i64;
        let offset = 2_000i64 + sec * 50i64;
        sync.add_sample(TimerSample { t1_send_us: t1, t2_server_recv_us: t1 + offset + 5000, t3_server_send_us: t1 + offset + 5100, t4_client_recv_us: t1 + 10200 });
        sync.add_sample(TimerSample { t1_send_us: t1, t2_server_recv_us: t1 + offset + 100, t3_server_send_us: t1 + offset + 150, t4_client_recv_us: t1 + 250 });
    }
    assert!((sync.drift_ppm() - 50.0).abs() < 5.0);

    let mut history = AudioHistoryBuffer::default();
    for i in 0..60u64 {
        history.append(HistoryPacket { bytes: vec![i as u8], pts_us: i * 25_000, is_lpcm: true });
    }
    let snap = history.snapshot_for_late_joiner(None);
    assert!(snap.last().unwrap().pts_us - snap.first().unwrap().pts_us < DEFAULT_RETENTION_WINDOW_US);

    let src = AudioFormats::default_source();
    let (lx06, v2) = AudioFormats::parse_from_m3_body("wfd_audio_codecs: AAC 00000001 00\r\n").unwrap();
    assert!(!v2);
    let chosen = src.pick_best_format(&lx06, AudioCodecPreference::AutoPreferLowLatency, v2);
    assert_eq!(chosen.encode_type, AudioEncodeType::Aac);
}

#[test]
fn loopback_full_control_channel_rtsp_and_v2_lpcm_media() {
    use miplay_core::control::{
        CommandFrame, CMD_CLOSE_DEVICE, CMD_OPEN_DEVICE, CMD_PAUSE, CMD_RESUME,
        CMD_SET_MEDIA_INFO, CMD_SET_PLAY_SOURCE, CMD_SET_VOLUME, CMD_NATIVE_SOURCE_VERSION,
    };
    use std::net::TcpListener;

    let ctrl_listener = TcpListener::bind(SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0)).unwrap();
    let ctrl_port = ctrl_listener.local_addr().unwrap().port();

    let rx = thread::spawn(move || {
        let (mut ctrl_sock, _) = ctrl_listener.accept().unwrap();
        ctrl_sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut cbuf = Vec::new();
        let mut tmp = [0u8; 1024];
        let mut cmds = Vec::new();
        let mut rtsp_port = 0u16;

        while cmds.len() < 4 {
            let n = ctrl_sock.read(&mut tmp).unwrap();
            assert!(n > 0);
            cbuf.extend_from_slice(&tmp[..n]);
            while let Some((frame, consumed)) = CommandFrame::try_decode(&cbuf) {
                cbuf.drain(..consumed);
                if frame.command == CMD_OPEN_DEVICE {
                    let s = String::from_utf8_lossy(&frame.payload);
                    let port_str = s.split(':').nth(2).unwrap().split('?').next().unwrap();
                    rtsp_port = port_str.parse::<u16>().unwrap();
                }
                let ack = CommandFrame::encode(frame.command + 1, frame.sequence, &[]).unwrap();
                ctrl_sock.write_all(&ack).unwrap();
                cmds.push(frame.command);
            }
        }
        assert_eq!(cmds, vec![CMD_NATIVE_SOURCE_VERSION, CMD_SET_PLAY_SOURCE, CMD_SET_MEDIA_INFO, CMD_OPEN_DEVICE]);

        let m3 = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut rtsp_sock, mut rbuf, selected) = run_virtual_receiver_handshake(rtsp_port, m3);
        assert!(selected.contains("wfd_audio_codecs_v2: 0 1"));

        let rtp = read_exact_interleaved_rtp(&mut rtsp_sock, &mut rbuf);
        assert_eq!(rtp[12 + 188 + 5 + 12], LPCM_STREAM_TYPE);

        // Read Pause, Resume, SetVolume, CloseDevice
        let mut late_cmds = Vec::new();
        let deadline = Instant::now() + Duration::from_secs(5);
        while late_cmds.len() < 4 && Instant::now() < deadline {
            if let Ok(n) = ctrl_sock.read(&mut tmp) {
                if n == 0 { break; }
                cbuf.extend_from_slice(&tmp[..n]);
                while let Some((frame, consumed)) = CommandFrame::try_decode(&cbuf) {
                    cbuf.drain(..consumed);
                    late_cmds.push(frame.command);
                }
            }
        }
        assert_eq!(late_cmds, vec![CMD_PAUSE, CMD_RESUME, CMD_SET_VOLUME, CMD_CLOSE_DEVICE]);
    });

    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    engine.start(0).unwrap();
    engine.connect_control(Ipv4Addr::LOCALHOST, ctrl_port).unwrap();
    wait_until_streaming(&engine);
    engine.push_pcm16(&[0x34, 0x12, 0x00, 0x00, 0x78, 0x56, 0x00, 0x00], 48_000, 0).unwrap();
    engine.pause().unwrap();
    assert!(engine.is_paused());
    engine.resume().unwrap();
    assert!(!engine.is_paused());
    engine.set_volume(65).unwrap();
    assert_eq!(engine.last_volume(), Some(65));
    engine.stop();
    rx.join().unwrap();
}

#[test]
fn discovery_helpers_and_set_media_info_payload_match_spec() {
    use miplay_core::control::encode_set_media_info_payload;
    use miplay_core::discovery::{build_mdns_ptr_query, build_ssdp_msearch, parse_ssdp_location};

    let msearch = String::from_utf8(build_ssdp_msearch("urn:schemas-upnp-org:device:MediaRenderer:1", 2)).unwrap();
    assert!(msearch.starts_with("M-SEARCH * HTTP/1.1\r\n"));
    assert!(msearch.contains("ST: urn:schemas-upnp-org:device:MediaRenderer:1\r\n"));

    let (loc, usn) = parse_ssdp_location(
        "HTTP/1.1 200 OK\r\nLocation: http://192.168.10.10:49152/desc.xml\r\nUSN: uuid:abc::upnp:rootdevice\r\n\r\n",
    )
    .unwrap();
    assert_eq!(loc, "http://192.168.10.10:49152/desc.xml");
    assert_eq!(usn.as_deref(), Some("uuid:abc::upnp:rootdevice"));

    let mdns = build_mdns_ptr_query("_miplay._tcp.local").unwrap();
    assert_eq!(&mdns[4..6], &[0x00, 0x01]); // QDCOUNT = 1
    assert_eq!(&mdns[mdns.len() - 4..], &[0x00, 0x0C, 0x00, 0x01]); // QTYPE=PTR, QCLASS=IN

    let info = String::from_utf8(encode_set_media_info_payload("Windows", "", "System Audio", 0, "Speakers", 24)).unwrap();
    assert!(info.contains("\"mArtist\":\"Windows\""));
    assert!(info.contains("\"mTitle\":\"System Audio\""));
    assert!(info.contains("\"mSourceName\":\"Speakers\""));
    assert!(info.contains("\"volume\":24"));
    assert!(info.contains("\"mDeviceState\":2"));
}

#[test]
fn multi_room_hub_broadcasts_and_replays_history_to_late_joiner() {
    use miplay_core::multi_room::MiPlayMultiRoomHub;

    let m3 = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";

    let mut e1 = MiPlayStreamEngine::new(Ipv4Addr::LOCALHOST, true, AudioCodecPreference::AutoPreferLowLatency, 0);
    e1.start(0).unwrap();
    let p1 = e1.control_port();
    let rx1 = thread::spawn(move || {
        let (mut sock, mut buf, _) = run_virtual_receiver_handshake(p1, m3);
        let rtp1 = read_exact_interleaved_rtp(&mut sock, &mut buf);
        let rtp2 = read_exact_interleaved_rtp(&mut sock, &mut buf);
        assert_eq!(rtp1[1] & 0x7F, 33);
        assert_ne!(rtp1[1] & 0x80, 0);
        assert_eq!(rtp2[1] & 0x7F, 33);
        assert_ne!(rtp2[1] & 0x80, 0);
    });
    wait_until_streaming(&e1);

    let mut hub = MiPlayMultiRoomHub::new(250_000);
    hub.add_member(1, e1);
    let pcm = [0x34u8, 0x12, 0x00, 0x00, 0x78, 0x56, 0x00, 0x00];
    assert_eq!(hub.broadcast_pcm16(&pcm, 48_000, 0), 1);

    // Late joiner connects after packet 0 was already broadcast
    let mut e2 = MiPlayStreamEngine::new(Ipv4Addr::LOCALHOST, true, AudioCodecPreference::AutoPreferLowLatency, 0);
    e2.start(0).unwrap();
    let p2 = e2.control_port();
    let rx2 = thread::spawn(move || {
        let (mut sock, mut buf, _) = run_virtual_receiver_handshake(p2, m3);
        // Should receive replayed packet 0 AND live packet 1
        let rtp_replay = read_exact_interleaved_rtp(&mut sock, &mut buf);
        let rtp_live = read_exact_interleaved_rtp(&mut sock, &mut buf);
        assert_eq!(rtp_replay[1] & 0x7F, 33);
        assert_ne!(rtp_replay[1] & 0x80, 0);
        assert_eq!(rtp_live[1] & 0x7F, 33);
        assert_ne!(rtp_live[1] & 0x80, 0);
    });
    wait_until_streaming(&e2);
    hub.add_member(2, e2);
    assert_eq!(hub.broadcast_pcm16(&pcm, 48_000, 20_000), 2);

    rx1.join().unwrap();
    rx2.join().unwrap();
    hub.stop_all();
}

#[test]
fn dlna_http_server_serves_head_and_live_wav_stream() {
    use miplay_core::dlna_http::DlnaHttpStreamServer;

    let mut server = DlnaHttpStreamServer::new(Ipv4Addr::LOCALHOST, 48_000, 2, 16);
    let port = server.start(0).unwrap();

    // HEAD check
    let mut head_sock = TcpStream::connect(SocketAddrV4::new(Ipv4Addr::LOCALHOST, port)).unwrap();
    head_sock.write_all(b"HEAD /stream.wav HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n").unwrap();
    let mut head_resp = String::new();
    head_sock.read_to_string(&mut head_resp).unwrap();
    assert!(head_resp.starts_with("HTTP/1.1 200 OK\r\n"));
    assert!(head_resp.contains("Content-Type: audio/wav"));

    // GET live stream
    let mut get_sock = TcpStream::connect(SocketAddrV4::new(Ipv4Addr::LOCALHOST, port)).unwrap();
    get_sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
    get_sock.write_all(b"GET /stream.wav HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n").unwrap();

    let payload = [0x11u8, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
    let mut data = Vec::new();
    let mut tmp = [0u8; 1024];
    server.push_pcm(&payload).unwrap();
    while !data.windows(payload.len()).any(|w| w == payload) {
        let n = get_sock.read(&mut tmp).unwrap();
        assert!(n > 0);
        data.extend_from_slice(&tmp[..n]);
    }
    let header_end = data.windows(4).position(|w| w == b"\r\n\r\n").unwrap() + 4;
    assert_eq!(&data[header_end..header_end + 4], b"RIFF");
    assert_eq!(&data[header_end + 8..header_end + 12], b"WAVE");
    assert!(server.stats().frames_sent >= 1);
    server.stop();
}

#[test]
fn safety_aes128_fips_vector_and_chained_v1_roundtrip() {
    use miplay_core::safety::{aes128_decrypt_block, aes128_encrypt_block, derive_type1_key, SafetyDataSessionCipher};

    // FIPS 197 Appendix B test vector
    let key: [u8; 16] = [
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
        0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f,
    ];
    let pt: [u8; 16] = [
        0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
        0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff,
    ];
    let expected_ct: [u8; 16] = [
        0x69, 0xc4, 0xe0, 0xd8, 0x6a, 0x7b, 0x04, 0x30,
        0xd8, 0xcd, 0xb7, 0x80, 0x70, 0xb4, 0xc5, 0x5a,
    ];
    let ct = aes128_encrypt_block(&key, &pt);
    assert_eq!(ct, expected_ct);
    assert_eq!(aes128_decrypt_block(&key, &ct), pt);

    // Derive type-1 key and run chained v1 encrypt/decrypt
    let derived = derive_type1_key("192.168.10.58", 8899, "192.168.10.99", 7236);
    assert_eq!(derived.len(), 32);
    let iv: [u8; 16] = derived.as_bytes()[..16].try_into().unwrap();
    let mut enc = SafetyDataSessionCipher::new(key, iv, iv);
    let mut dec = SafetyDataSessionCipher::new(key, iv, iv);

    for plain in [b"".as_slice(), b"hello world 123", b"0123456789abcdef"] {
        let c = enc.encrypt_v1(plain);
        // Tamper test must fail without advancing decrypt IV
        let mut bad = c.clone();
        *bad.last_mut().unwrap() ^= 0x01;
        assert!(dec.decrypt_v1(&bad).is_err());
        assert_eq!(dec.decrypt_v1(&c).unwrap(), plain);
    }
}

#[test]
fn wfd_timer_40byte_le_tablet_and_legacy_plus_live_udp_loopback() {
    use miplay_core::clock_sync::{
        TimerResponseLayout, WfdMediaClock, WfdTimerPacket, WFD_TIMER_PACKET_LEN,
    };
    use std::net::UdpSocket;

    // Tablet layout: send at +16, recv at +24 (LE)
    let mut req = [0u8; WFD_TIMER_PACKET_LEN];
    req[0..8].copy_from_slice(&111u64.to_le_bytes());
    req[8..16].copy_from_slice(&222u64.to_le_bytes());
    req[32..36].copy_from_slice(&7u32.to_le_bytes());
    req[36..40].copy_from_slice(&9u32.to_le_bytes());

    let tablet_resp = WfdTimerPacket::create_tablet_response(&req, 333, 444).unwrap();
    let decoded_tablet = WfdTimerPacket::decode(&tablet_resp).unwrap();
    assert_eq!(decoded_tablet.remote_ts0, 111);
    assert_eq!(decoded_tablet.remote_ts1, 222);
    assert_eq!(decoded_tablet.source_slot0, 444); // send at +16
    assert_eq!(decoded_tablet.source_slot1, 333); // recv at +24
    assert_eq!(decoded_tablet.sequence, 7);
    assert_eq!(decoded_tablet.reserved, 9);

    // Short probe accepted by tablet layout, zero-filled remainder
    let short_resp = WfdTimerPacket::create_tablet_response(&req[..8], 555, 666).unwrap();
    let decoded_short = WfdTimerPacket::decode(&short_resp).unwrap();
    assert_eq!(decoded_short.remote_ts0, 111);
    assert_eq!(decoded_short.remote_ts1, 0);
    assert_eq!(decoded_short.source_slot0, 666);
    assert_eq!(decoded_short.source_slot1, 555);

    // Legacy layout: recv at +16, send at +24 (LE)
    let legacy_resp = WfdTimerPacket::create_legacy_response(&req, 333, 444).unwrap();
    let decoded_legacy = WfdTimerPacket::decode(&legacy_resp).unwrap();
    assert_eq!(decoded_legacy.source_slot0, 333);
    assert_eq!(decoded_legacy.source_slot1, 444);
    assert!(WfdTimerPacket::create_legacy_response(&req[..8], 333, 444).is_err());

    // MediaClock 27 MHz math
    assert_eq!(WfdMediaClock::create_tablet_time_offset_us(2_000_000, 500_000, 1_000_000), Some(2_500_000));
    assert_eq!(WfdMediaClock::create_initial_pcr_90khz(2_500_000, 1_000_000), Some(135_000));
    let (base, ext) = WfdMediaClock::create_tablet_pcr_27mhz(1_000_001);
    assert_eq!(base, 90_000);
    assert_eq!(ext, 27);

    // Live UDP loopback against MiPlayStreamEngine timer_port
    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    engine.set_timer_layout(TimerResponseLayout::Tablet);
    engine.start(0).unwrap();
    let udp = UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0)).unwrap();
    udp.set_read_timeout(Some(Duration::from_secs(3))).unwrap();
    udp.send_to(&req, SocketAddrV4::new(Ipv4Addr::LOCALHOST, engine.timer_port())).unwrap();
    let mut resp_buf = [0u8; 64];
    let (n, _) = udp.recv_from(&mut resp_buf).unwrap();
    assert_eq!(n, WFD_TIMER_PACKET_LEN);
    let live_pkt = WfdTimerPacket::decode(&resp_buf[..n]).unwrap();
    assert_eq!(live_pkt.remote_ts0, 111);
    assert_eq!(live_pkt.remote_ts1, 222);
    assert!(live_pkt.source_slot0 >= live_pkt.source_slot1); // send >= recv in tablet layout
    assert_eq!(live_pkt.sequence, 7);
    engine.stop();
}

#[test]
fn rtsp_date_header_and_runtime_time_offset_over_loopback() {
    use miplay_core::rtsp::format_utc_date_from_unix_secs;

    assert_eq!(format_utc_date_from_unix_secs(0), "Thu, 01 Jan 1970 00:00:00 +0000");
    assert_eq!(format_utc_date_from_unix_secs(1_700_000_000), "Tue, 14 Nov 2023 22:13:20 +0000");

    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    engine.start(0).unwrap();
    let port = engine.control_port();

    let rx = thread::spawn(move || {
        let mut sock = TcpStream::connect(SocketAddrV4::new(Ipv4Addr::LOCALHOST, port)).unwrap();
        sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut buf = Vec::new();

        let src_opt = read_next_rtsp(&mut sock, &mut buf);
        let date = src_opt.get_header("Date").expect("missing RFC 1123 Date header");
        assert!(date.ends_with(" +0000"));
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n").unwrap();
        sock.write_all(b"OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n").unwrap();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        let _ = read_next_rtsp(&mut sock, &mut buf);
        let m3 = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        sock.write_all(
            format!(
                "RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {}\r\n\r\n{}",
                m3.len(),
                m3
            )
            .as_bytes(),
        )
        .unwrap();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n").unwrap();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n").unwrap();
        sock.write_all(b"SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n").unwrap();
        let setup_ok = read_next_rtsp(&mut sock, &mut buf);
        let session = setup_ok.get_header("Session").unwrap().split(';').next().unwrap().to_string();
        sock.write_all(format!("PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {}\r\n\r\n", session).as_bytes()).unwrap();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        let _ = read_next_rtsp(&mut sock, &mut buf);
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n").unwrap();

        // Wait for runtime TIME_OFFSET CSeq 6
        let rt_to = read_next_rtsp(&mut sock, &mut buf);
        assert!(rt_to.start_line.starts_with("TIME_OFFSET "));
        assert_eq!(rt_to.cseq(), Some(6));
        assert_eq!(rt_to.get_header("TimeOffset"), Some("750000"));
        assert!(rt_to.get_header("Date").unwrap().ends_with(" +0000"));
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 6\r\n\r\n").unwrap();
    });

    wait_until_streaming(&engine);
    engine.update_time_offset_us(750_000).unwrap();
    rx.join().unwrap();
    engine.stop();
}

#[test]
fn safety_sha1_sha256_hmac_envelope_info_auth_and_audio_cipher() {
    use miplay_core::safety::{
        hmac_md5, hmac_sha1, hmac_sha256, sha1_digest, sha256_digest, to_lower_hex,
        AudioAccessUnitCipher, SafetyAuthAck, SafetyAuthChallenge, SafetyCommandFrame,
        SafetyEnvelope, SafetyHashAlgorithm, SafetyInfoAck, SafetyInfoOffer, SAFETY_VALUE_TYPE,
    };

    // FIPS 180-4 vectors for "abc"
    assert_eq!(
        to_lower_hex(&sha1_digest(b"abc")),
        "a9993e364706816aba3e25717850c26c9cd0d89d"
    );
    assert_eq!(
        to_lower_hex(&sha256_digest(b"abc")),
        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
    );

    // RFC 2104 / RFC 4231 test case 2 (key="Jefe", data="what do ya want for nothing?")
    assert_eq!(
        to_lower_hex(&hmac_md5(b"Jefe", b"what do ya want for nothing?")),
        "750c783e6ab0b503eaa86e310a5db738"
    );
    assert_eq!(
        to_lower_hex(&hmac_sha1(b"Jefe", b"what do ya want for nothing?")),
        "effcdf6ae5eb2fa2d27416d5f184df9c259a7c79"
    );
    assert_eq!(
        to_lower_hex(&hmac_sha256(b"Jefe", b"what do ya want for nothing?")),
        "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"
    );

    // SafetyEnvelope + SafetyInfoOffer + SafetyCommandFrame roundtrip
    let offer = SafetyInfoOffer::NATIVE_18_0_0_3;
    let offer_json = offer.encode_json();
    assert_eq!(SafetyInfoOffer::try_decode_json(&offer_json), Some(offer));
    let env = SafetyEnvelope::encode(false, SAFETY_VALUE_TYPE, &offer_json).unwrap();
    let (dec_env, consumed) = SafetyEnvelope::try_decode(&env).unwrap();
    assert_eq!(consumed, env.len());
    assert!(!dec_env.is_ack);
    assert_eq!(dec_env.payload, offer_json);

    let cmd_frame = SafetyCommandFrame::encode(0x1400, 3, &offer_json).unwrap();
    let (dec_cmd, cmd_consumed) = SafetyCommandFrame::try_decode(&cmd_frame).unwrap();
    assert_eq!(cmd_consumed, cmd_frame.len());
    assert_eq!(dec_cmd.command, 0x1400);
    assert_eq!(dec_cmd.json_payload, offer_json);

    let ack_info_json = br#"{"result":"0","authKeyType":"1","authAlgorithmType":"4","integrityType":"1","aesKeyType":"1","aesIvType":"2"}"#;
    let ack_info = SafetyInfoAck::try_decode_json(ack_info_json).unwrap();
    assert_eq!(ack_info.result, "0");
    assert_eq!(ack_info.selection.aes_iv_type, Some(2));

    // SafetyAuth challenge/ack/verify
    let ch = SafetyAuthChallenge::create(123_456_789);
    let ch_json = ch.encode_json().unwrap();
    assert_eq!(SafetyAuthChallenge::try_decode_json(&ch_json).unwrap(), ch);
    let auth_ack = SafetyAuthAck::create(&ch.auth_message, "secret_key", SafetyHashAlgorithm::Sha256);
    assert!(auth_ack.verify(&ch.auth_message, "secret_key", SafetyHashAlgorithm::Sha256));
    assert!(!auth_ack.verify(&ch.auth_message, "wrong_key", SafetyHashAlgorithm::Sha256));
    let auth_ack_json = auth_ack.encode_json().unwrap();
    assert_eq!(SafetyAuthAck::try_decode_json(&auth_ack_json).unwrap(), auth_ack);

    // AudioAccessUnitCipher rolling CBC + clear tail
    let key = [0x11u8; 16];
    let iv = [0x22u8; 16];
    let mut enc = AudioAccessUnitCipher::new(key, iv);
    let mut dec = AudioAccessUnitCipher::new(key, iv);
    let sample = b"0123456789abcdefTAIL!";
    let (start_iv, ct) = enc.encrypt(sample);
    assert_eq!(start_iv, iv);
    assert_eq!(&ct[16..], b"TAIL!");
    assert_ne!(&ct[..16], &sample[..16]);
    assert_eq!(dec.decrypt(&ct), sample);
    // Second frame uses rolled IV
    let (start_iv2, ct2) = enc.encrypt(sample);
    assert_eq!(start_iv2, &ct[..16]);
    assert_eq!(dec.decrypt(&ct2), sample);
}

#[test]
fn control_channel_safety_data_encrypted_loopback() {
    use miplay_core::control::{
        CommandFrame, MiPlayControlClient, CMD_PAUSE, CMD_SET_MEDIA_INFO, CMD_SET_VOLUME,
        CMD_SET_VOLUME_ACK,
    };
    use miplay_core::safety::SafetyDataSessionCipher;
    use std::net::TcpListener;

    let key = [0x33u8; 16];
    let enc_iv = [0x44u8; 16];
    let dec_iv = [0x55u8; 16];

    let listener = TcpListener::bind(SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0)).unwrap();
    let port = listener.local_addr().unwrap().port();

    let server = thread::spawn(move || {
        let (mut sock, _) = listener.accept().unwrap();
        sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut peer_cipher = SafetyDataSessionCipher::new(key, dec_iv, enc_iv);
        let mut buf = Vec::new();
        let mut tmp = [0u8; 1024];
        let mut received = Vec::new();

        while received.len() < 3 {
            let n = sock.read(&mut tmp).unwrap();
            assert!(n > 0);
            buf.extend_from_slice(&tmp[..n]);
            while let Some((frame, consumed)) = CommandFrame::try_decode(&buf) {
                buf.drain(..consumed);
                let plain = peer_cipher.decrypt_v1(&frame.payload).expect("expected valid SafetyData v1");
                if frame.command == CMD_SET_VOLUME {
                    let enc_ack = peer_cipher.encrypt_v1(&72u32.to_be_bytes());
                    let ack_frame = CommandFrame::encode(CMD_SET_VOLUME_ACK, frame.sequence, &enc_ack).unwrap();
                    sock.write_all(&ack_frame).unwrap();
                }
                received.push((frame.command, plain));
            }
        }
        received
    });

    let mut client = MiPlayControlClient::connect(Ipv4Addr::LOCALHOST, port).unwrap();
    client.enable_safety_cipher(key, enc_iv, dec_iv).unwrap();
    client.pause().unwrap();
    client.set_volume(72).unwrap();
    client.send_set_media_info("Test Source", 72).unwrap();
    thread::sleep(Duration::from_millis(100));
    assert_eq!(client.last_volume(), Some(72));
    client.close();

    let got = server.join().unwrap();
    assert_eq!(got[0].0, CMD_PAUSE);
    assert!(got[0].1.is_empty());
    assert_eq!(got[1].0, CMD_SET_VOLUME);
    assert_eq!(got[1].1, 72u32.to_be_bytes());
    assert_eq!(got[2].0, CMD_SET_MEDIA_INFO);
    let info = String::from_utf8(got[2].1.clone()).unwrap();
    assert!(info.contains("\"mArtist\":\"MiPlay\""));
    assert!(info.contains("\"mSourceName\":\"Test Source\""));
}

#[test]
fn adts_normalizer_stream_parser_and_mdns_response_parser() {
    use miplay_core::discovery::parse_mdns_response;
    use miplay_core::mpeg_ts::{normalize_adts_frame, AdtsStreamParser, AAC_SILENCE_48K_STEREO};

    // Build an MPEG-4 AAC-LC 48 kHz stereo ADTS frame WITH 2-byte CRC (9-byte header)
    let raw_payload = [0x21u8, 0x10, 0x04, 0x60, 0x8C, 0x1C];
    let total_crc_len = 9 + raw_payload.len();
    let mut crc_frame = vec![
        0xFF,
        0xF0, // MPEG-4 (bit3=0), protection_absent=0 (9-byte header)
        0x4C, // AAC-LC (1), 48 kHz (3)
        0x80 | ((total_crc_len >> 11) as u8),
        ((total_crc_len & 0x7FF) >> 3) as u8,
        (((total_crc_len & 0x07) << 5) as u8) | 0x1F,
        0xFC,
        0xAA,
        0xBB, // CRC bytes stripped on normalize
    ];
    crc_frame.extend_from_slice(&raw_payload);
    let normalized = normalize_adts_frame(&crc_frame).unwrap();
    assert_eq!(normalized, AAC_SILENCE_48K_STEREO);

    // Incremental parser fed byte-by-byte / split chunks
    let mut parser = AdtsStreamParser::new();
    let mut combined = Vec::new();
    combined.extend_from_slice(&crc_frame);
    combined.extend_from_slice(&AAC_SILENCE_48K_STEREO);
    assert!(parser.push(&combined[..5]).unwrap().is_empty());
    let first = parser.push(&combined[5..crc_frame.len() + 3]).unwrap();
    assert_eq!(first.len(), 1);
    assert_eq!(first[0], AAC_SILENCE_48K_STEREO);
    let second = parser.push(&combined[crc_frame.len() + 3..]).unwrap();
    assert_eq!(second.len(), 1);
    assert_eq!(second[0], AAC_SILENCE_48K_STEREO);
    assert_eq!(parser.pending_len(), 0);

    // Build pointer-compressed mDNS response with PTR + SRV + TXT + A
    let mut pkt = Vec::new();
    pkt.extend_from_slice(&[0x00, 0x00, 0x84, 0x00]); // ID=0, QR=1, AA=1
    pkt.extend_from_slice(&[0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x03]); // AN=1, AR=3

    // Answer: PTR _miplay._tcp.local -> LivingRoom._miplay._tcp.local (uses compression pointer to offset 12)
    let svc_offset = pkt.len(); // 12
    pkt.extend_from_slice(b"\x07_miplay\x04_tcp\x05local\x00");
    pkt.extend_from_slice(&12u16.to_be_bytes()); // PTR
    pkt.extend_from_slice(&1u16.to_be_bytes());  // IN
    pkt.extend_from_slice(&120u32.to_be_bytes());
    let ptr_rdata_len_pos = pkt.len();
    pkt.extend_from_slice(&0u16.to_be_bytes());
    let inst_offset = pkt.len();
    pkt.extend_from_slice(b"\x0ALivingRoom");
    pkt.push(0xC0);
    pkt.push(svc_offset as u8);
    let ptr_len = (pkt.len() - ptr_rdata_len_pos - 2) as u16;
    pkt[ptr_rdata_len_pos..ptr_rdata_len_pos + 2].copy_from_slice(&ptr_len.to_be_bytes());

    // Additional 1: SRV LivingRoom._miplay._tcp.local -> port 8899, host lx06.local
    pkt.push(0xC0);
    pkt.push(inst_offset as u8);
    pkt.extend_from_slice(&33u16.to_be_bytes()); // SRV
    pkt.extend_from_slice(&1u16.to_be_bytes());
    pkt.extend_from_slice(&120u32.to_be_bytes());
    let srv_len_pos = pkt.len();
    pkt.extend_from_slice(&0u16.to_be_bytes());
    pkt.extend_from_slice(&0u16.to_be_bytes()); // prio
    pkt.extend_from_slice(&0u16.to_be_bytes()); // weight
    pkt.extend_from_slice(&8899u16.to_be_bytes()); // port
    let host_offset = pkt.len();
    pkt.extend_from_slice(b"\x04lx06\x05local\x00");
    let srv_len = (pkt.len() - srv_len_pos - 2) as u16;
    pkt[srv_len_pos..srv_len_pos + 2].copy_from_slice(&srv_len.to_be_bytes());

    // Additional 2: TXT LivingRoom._miplay._tcp.local -> model=LX06, ver=2
    pkt.push(0xC0);
    pkt.push(inst_offset as u8);
    pkt.extend_from_slice(&16u16.to_be_bytes()); // TXT
    pkt.extend_from_slice(&1u16.to_be_bytes());
    pkt.extend_from_slice(&120u32.to_be_bytes());
    let txt1 = b"model=LX06";
    let txt2 = b"ver=2";
    let txt_rdata_len = (1 + txt1.len() + 1 + txt2.len()) as u16;
    pkt.extend_from_slice(&txt_rdata_len.to_be_bytes());
    pkt.push(txt1.len() as u8);
    pkt.extend_from_slice(txt1);
    pkt.push(txt2.len() as u8);
    pkt.extend_from_slice(txt2);

    // Additional 3: A lx06.local -> 192.168.10.58
    pkt.push(0xC0);
    pkt.push(host_offset as u8);
    pkt.extend_from_slice(&1u16.to_be_bytes()); // A
    pkt.extend_from_slice(&1u16.to_be_bytes());
    pkt.extend_from_slice(&120u32.to_be_bytes());
    pkt.extend_from_slice(&4u16.to_be_bytes());
    pkt.extend_from_slice(&[192, 168, 10, 58]);

    let recs = parse_mdns_response(&pkt);
    assert_eq!(recs.len(), 1);
    assert_eq!(recs[0].instance_name, "LivingRoom._miplay._tcp.local");
    assert_eq!(recs[0].service_type, "_miplay._tcp.local");
    assert_eq!(recs[0].host_name, "lx06.local");
    assert_eq!(recs[0].ipv4, Some(Ipv4Addr::new(192, 168, 10, 58)));
    assert_eq!(recs[0].port, 8899);
    assert_eq!(
        recs[0].txt,
        vec![
            ("model".to_string(), "LX06".to_string()),
            ("ver".to_string(), "2".to_string()),
        ]
    );
}

#[test]
fn multi_room_hub_mixed_codec_isolation_and_runtime_controls() {
    use miplay_core::mpeg_ts::AAC_SILENCE_48K_STEREO;
    use miplay_core::multi_room::MiPlayMultiRoomHub;

    let mut e_lpcm = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    e_lpcm.start(0).unwrap();
    let p_lpcm = e_lpcm.control_port();
    let rx_lpcm = thread::spawn(move || {
        let m3 = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut sock, mut buf, _) = run_virtual_receiver_handshake(p_lpcm, m3);
        let rt_to = read_next_rtsp(&mut sock, &mut buf);
        assert_eq!(rt_to.cseq(), Some(6));
        assert_eq!(rt_to.get_header("TimeOffset"), Some("500000"));
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 6\r\n\r\n").unwrap();
        let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
        assert_eq!(rtp[12 + 188 + 5 + 12], LPCM_STREAM_TYPE);
    });
    wait_until_streaming(&e_lpcm);

    let mut e_aac = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        false,
        AudioCodecPreference::AacOnly,
        0,
    );
    e_aac.start(0).unwrap();
    let p_aac = e_aac.control_port();
    let rx_aac = thread::spawn(move || {
        let m3 = "wfd_audio_codecs: AAC 00000001 00\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut sock, mut buf, _) = run_virtual_receiver_handshake(p_aac, m3);
        let rt_to = read_next_rtsp(&mut sock, &mut buf);
        assert_eq!(rt_to.cseq(), Some(6));
        assert_eq!(rt_to.get_header("TimeOffset"), Some("500000"));
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 6\r\n\r\n").unwrap();
        let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
        assert_eq!(rtp[12 + 188 + 5 + 12], 0x0F);
    });
    wait_until_streaming(&e_aac);

    let mut hub = MiPlayMultiRoomHub::new(250_000);
    hub.add_member(1, e_lpcm);
    hub.add_member(2, e_aac);

    assert_eq!(hub.update_time_offset_all(500_000), 2);
    assert_eq!(hub.broadcast_pcm16(&[0x34, 0x12, 0x00, 0x00], 48_000, 0), 1);
    assert_eq!(hub.broadcast_adts(&AAC_SILENCE_48K_STEREO, 0), 1);
    assert_eq!(hub.member_stats(1).unwrap().negotiated_encode_type, AudioEncodeType::Lpcm as u32);
    assert_eq!(hub.member_stats(2).unwrap().negotiated_encode_type, AudioEncodeType::Aac as u32);

    rx_lpcm.join().unwrap();
    rx_aac.join().unwrap();
    hub.stop_all();
}

#[test]
fn coap_protobuf_messages_responses_and_session_keys() {
    use miplay_core::coap::{
        decode_coap_messages, decode_coap_responses, encode_coap_messages, encode_coap_responses,
        CoapMessage, CoapMessageType, CoapResponse, SessionKeys,
    };

    let msg = CoapMessage {
        msg_type: CoapMessageType::Write,
        target_id: CoapMessage::create_target_id(0x0012, 0x0034),
        value: b"payload".to_vec(),
        ip: 0x0102_0304,
        port: 8899,
        id_hash: vec![0xAA, 0xBB, 0xCC],
    };
    assert_eq!(msg.application_id(), 0x0012);
    assert_eq!(msg.attribute_id(), 0x0034);
    let encoded = encode_coap_messages(&[msg.clone()]).unwrap();
    let decoded = decode_coap_messages(&encoded).unwrap();
    assert_eq!(decoded, vec![msg]);

    let resp = CoapResponse {
        msg_type: CoapMessageType::Notify,
        target_id: CoapMessage::create_target_id(1, 2),
        success: true,
        has_value: true,
        value: b"ok".to_vec(),
    };
    let renc = encode_coap_responses(&[resp.clone()]).unwrap();
    let rdec = decode_coap_responses(&renc).unwrap();
    assert_eq!(rdec, vec![resp]);

    let keys = SessionKeys::new(
        Ipv4Addr::new(192, 168, 10, 58),
        "0123456789abcdef",
        "fedcba9876543210",
        "aaaabbbbccccdddd",
    )
    .unwrap();
    assert_eq!(
        keys.to_json(),
        "{\"wlan0ip\":\"192.168.10.58\",\"authKey\":\"0123456789abcdef\",\"streamKey\":\"fedcba9876543210\",\"streamIV\":\"aaaabbbbccccdddd\"}"
    );
    assert!(SessionKeys::new(Ipv4Addr::LOCALHOST, "short", "fedcba9876543210", "aaaabbbbccccdddd").is_err());
}

#[test]
fn extended_codecs_aac_eld_flac_lhdc_muxing() {
    use miplay_core::mpeg_ts::{
        MpegTsAudioMuxer, AAC_ELD_STREAM_TYPE, AUDIO_STREAM_ID, FLAC_STREAM_TYPE,
        LHDC_STREAM_TYPE, PRIVATE_STREAM_1_ID,
    };

    let mut muxer = MpegTsAudioMuxer::new();
    let payload = [0x01u8, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];

    for (codec, expected_type, expected_sid) in [
        (AudioEncodeType::AacEld, AAC_ELD_STREAM_TYPE, AUDIO_STREAM_ID),
        (AudioEncodeType::Flac, FLAC_STREAM_TYPE, PRIVATE_STREAM_1_ID),
        (AudioEncodeType::Lhdc, LHDC_STREAM_TYPE, PRIVATE_STREAM_1_ID),
    ] {
        let ts = muxer
            .mux_codec_access_unit(codec, &payload, 48_000, 9_000, Some(9_000), 12)
            .unwrap();
        assert_eq!(ts.len(), 4 * 188);
        assert_eq!(ts[188 + 5 + 12], expected_type);
        let audio_pkt = &ts[3 * 188..4 * 188];
        let pes_start = 5 + audio_pkt[4] as usize;
        assert_eq!(audio_pkt[pes_start + 3], expected_sid);
    }
    assert!(muxer
        .mux_codec_access_unit(AudioEncodeType::Opus, &payload, 48_000, 0, None, 0)
        .is_err());
}

#[test]
fn modern_safety_handshake_and_encrypted_post_auth_control_loopback() {
    use miplay_core::control::{
        encode_device_info_map, CommandFrame, MiPlayControlClient, CMD_ADD_MIRROR,
        CMD_GET_DEVICE_INFO, CMD_GET_DEVICE_INFO_ACK, CMD_GET_MIRROR_MODE,
        CMD_GET_MIRROR_MODE_ACK, CMD_NATIVE_SOURCE_VERSION, CMD_NATIVE_SOURCE_VERSION_ACK,
        CMD_NOTIFY, CMD_SAFETY_AUTH, CMD_SAFETY_AUTH_ACK, CMD_SAFETY_INFO, CMD_SAFETY_INFO_ACK,
        NATIVE_SOURCE_VERSION_18_0_0_3_PAYLOAD,
    };
    use miplay_core::safety::{
        SafetyAuthAck, SafetyAuthChallenge, SafetyDataSessionCipher, SafetyEnvelope,
        SafetyHashAlgorithm, SafetyInfoAck, SafetyInfoOffer, SafetyInfoSelection, SAFETY_VALUE_TYPE,
    };
    use std::net::TcpListener;

    let auth_key = "0123456789abcdefABCDEF0123456789"; // 32 ASCII bytes
    let key: [u8; 16] = auth_key.as_bytes()[..16].try_into().unwrap();
    let iv: [u8; 16] = auth_key.as_bytes()[16..32].try_into().unwrap();

    let listener = TcpListener::bind(SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0)).unwrap();
    let port = listener.local_addr().unwrap().port();
    let auth_key_server = auth_key.to_string();

    let rx = thread::spawn(move || {
        let (mut sock, _) = listener.accept().unwrap();
        sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut buf = Vec::new();
        let mut tmp = [0u8; 2048];
        let mut read_frame = |s: &mut TcpStream, b: &mut Vec<u8>| -> CommandFrame {
            loop {
                if let Some((f, consumed)) = CommandFrame::try_decode(b) {
                    b.drain(..consumed);
                    return f;
                }
                let n = s.read(&mut tmp).unwrap();
                assert!(n > 0);
                b.extend_from_slice(&tmp[..n]);
            }
        };

        // 1. NativeSourceVersion 3.1.6030516
        let f_ver = read_frame(&mut sock, &mut buf);
        assert_eq!(f_ver.command, CMD_NATIVE_SOURCE_VERSION);
        assert_eq!(f_ver.payload, NATIVE_SOURCE_VERSION_18_0_0_3_PAYLOAD);
        sock.write_all(&CommandFrame::encode(CMD_NATIVE_SOURCE_VERSION_ACK, f_ver.sequence, &[]).unwrap())
            .unwrap();

        // Interleave a Notify frame before SafetyInfoAck
        sock.write_all(&CommandFrame::encode(CMD_NOTIFY, 99, b"ready").unwrap()).unwrap();

        // 2. SafetyInfo offer -> reply SafetyInfoAck (SHA-256, key=1, iv=2)
        let f_info = read_frame(&mut sock, &mut buf);
        assert_eq!(f_info.command, CMD_SAFETY_INFO);
        let (info_env, _) = SafetyEnvelope::try_decode(&f_info.payload).unwrap();
        assert_eq!(SafetyInfoOffer::try_decode_json(&info_env.payload), Some(SafetyInfoOffer::NATIVE_18_0_0_3));
        let info_ack = SafetyInfoAck {
            result: "0".to_string(),
            selection: SafetyInfoSelection {
                auth_key_type: Some(1),
                auth_algorithm_type: Some(4), // SHA-256
                integrity_type: Some(1),
                aes_key_type: Some(1),
                aes_iv_type: Some(2),
            },
        };
        let info_ack_env = SafetyEnvelope::encode(true, SAFETY_VALUE_TYPE, &info_ack.encode_json().unwrap()).unwrap();
        sock.write_all(&CommandFrame::encode(CMD_SAFETY_INFO_ACK, f_info.sequence, &info_ack_env).unwrap())
            .unwrap();

        // 3. SafetyAuth challenge -> reply HMAC-SHA256 SafetyAuthAck
        let f_auth = read_frame(&mut sock, &mut buf);
        assert_eq!(f_auth.command, CMD_SAFETY_AUTH);
        let (auth_env, _) = SafetyEnvelope::try_decode(&f_auth.payload).unwrap();
        let ch = SafetyAuthChallenge::try_decode_json(&auth_env.payload).unwrap();
        let ack = SafetyAuthAck::create(&ch.auth_message, &auth_key_server, SafetyHashAlgorithm::Sha256);
        let ack_env = SafetyEnvelope::encode(true, SAFETY_VALUE_TYPE, &ack.encode_json().unwrap()).unwrap();
        sock.write_all(&CommandFrame::encode(CMD_SAFETY_AUTH_ACK, f_auth.sequence, &ack_env).unwrap())
            .unwrap();

        // 4. Encrypted post-auth channel
        let mut peer_cipher = SafetyDataSessionCipher::new(key, iv, iv);

        let f_dev = read_frame(&mut sock, &mut buf);
        assert_eq!(f_dev.command, CMD_GET_DEVICE_INFO);
        assert!(peer_cipher.decrypt_v1(&f_dev.payload).unwrap().is_empty());
        let dev_map = encode_device_info_map(&[("model", "S12"), ("name", "LivingRoom")]).unwrap();
        let enc_dev = peer_cipher.encrypt_v1(&dev_map);
        sock.write_all(&CommandFrame::encode(CMD_GET_DEVICE_INFO_ACK, f_dev.sequence, &enc_dev).unwrap())
            .unwrap();

        let f_mm = read_frame(&mut sock, &mut buf);
        assert_eq!(f_mm.command, CMD_GET_MIRROR_MODE);
        assert!(peer_cipher.decrypt_v1(&f_mm.payload).unwrap().is_empty());
        let mm_plain = [0u8, 0x00, 0x00, 0x00, 0x02];
        let enc_mm = peer_cipher.encrypt_v1(&mm_plain);
        sock.write_all(&CommandFrame::encode(CMD_GET_MIRROR_MODE_ACK, f_mm.sequence, &enc_mm).unwrap())
            .unwrap();

        let f_add = read_frame(&mut sock, &mut buf);
        assert_eq!(f_add.command, CMD_ADD_MIRROR);
        let add_plain = String::from_utf8(peer_cipher.decrypt_v1(&f_add.payload).unwrap()).unwrap();
        assert_eq!(add_plain, "192.168.10.58:7236&from:192.168.10.58&islocal:1");
    });

    let mut client = MiPlayControlClient::connect(Ipv4Addr::LOCALHOST, port).unwrap();
    let hs = client
        .perform_safety_handshake(auth_key, 999_888_777, Duration::from_secs(5))
        .unwrap();
    assert_eq!(hs.algorithm, SafetyHashAlgorithm::Sha256);
    assert_eq!(hs.aes_key_type, 1);
    assert_eq!(hs.aes_iv_type, 2);
    assert_eq!(client.notify_count(), 1);

    let info = client.get_device_info(Duration::from_secs(5)).unwrap();
    assert_eq!(
        info,
        vec![
            ("model".to_string(), "S12".to_string()),
            ("name".to_string(), "LivingRoom".to_string()),
        ]
    );
    assert_eq!(client.get_mirror_mode(Duration::from_secs(5)).unwrap(), 2);
    client.add_mirror(Ipv4Addr::new(192, 168, 10, 58), 7236).unwrap();
    client.close();
    rx.join().unwrap();
}

#[test]
fn pcm_ring_routing_resampling_and_probe_burst() {
    use miplay_core::pcm_ring::{
        generate_probe_burst_pcm16_stereo, resample_pcm16_stereo, route_pcm16_stereo,
        ChannelRoute, PcmRingBuffer,
    };

    // Stereo frame: L = 1000, R = -500
    let mut frame = [0u8; 4];
    frame[0..2].copy_from_slice(&1000i16.to_le_bytes());
    frame[2..4].copy_from_slice(&(-500i16).to_le_bytes());

    let left = route_pcm16_stereo(&frame, ChannelRoute::LeftOnly);
    assert_eq!(i16::from_le_bytes([left[0], left[1]]), 1000);
    assert_eq!(i16::from_le_bytes([left[2], left[3]]), 1000);

    let right = route_pcm16_stereo(&frame, ChannelRoute::RightOnly);
    assert_eq!(i16::from_le_bytes([right[0], right[1]]), -500);
    assert_eq!(i16::from_le_bytes([right[2], right[3]]), -500);

    let mono = route_pcm16_stereo(&frame, ChannelRoute::MonoMix);
    assert_eq!(i16::from_le_bytes([mono[0], mono[1]]), 250);
    assert_eq!(i16::from_le_bytes([mono[2], mono[3]]), 250);

    // Resample 44.1 kHz -> 48 kHz
    let burst = generate_probe_burst_pcm16_stereo(44_100, 1000.0, 20, 0.5);
    assert!(!burst.is_empty());
    let has_energy = burst
        .chunks_exact(2)
        .any(|c| i16::from_le_bytes([c[0], c[1]]).abs() > 1000);
    assert!(has_energy);
    let resampled = resample_pcm16_stereo(&burst, 44_100, 48_000);
    let expected_frames = 48_000 * 20 / 1000;
    let actual_frames = resampled.len() / 4;
    assert!((actual_frames as i64 - expected_frames as i64).abs() <= 2);

    // Ring buffer overrun & underrun counters
    let ring = PcmRingBuffer::new(16, 48_000, 2, ChannelRoute::Stereo);
    ring.write_pcm(&[1u8; 16], 0);
    ring.write_pcm(&[2u8; 16], 1000);
    ring.write_pcm(&[3u8; 16], 2000); // drops frame 1 -> overrun = 1
    assert_eq!(ring.stats().overruns, 1);
    let (f1, _, u1) = ring.read_frame_or_silence(Duration::from_millis(5));
    assert!(!u1);
    assert_eq!(f1[0], 2);
    let (_, _, u2) = ring.read_frame_or_silence(Duration::from_millis(5));
    assert!(!u2);
    let (sil, _, u3) = ring.read_frame_or_silence(Duration::from_millis(5));
    assert!(u3);
    assert!(sil.iter().all(|&b| b == 0));
    assert_eq!(ring.stats().underruns, 1);
}

#[test]
fn rfc7252_coap_packet_codec_and_udp_mailbox_loopback() {
    use miplay_core::coap::{
        decode_coap_messages, decode_coap_responses, encode_coap_messages, encode_coap_responses,
        exchange_coap_udp, CoapMessage, CoapMessageType, CoapPacket, CoapPacketType, CoapResponse,
        COAP_CODE_CONTENT, COAP_MAILBOX_PATH, COAP_OPT_URI_PATH,
    };
    use std::net::UdpSocket;

    let msg = CoapMessage {
        msg_type: CoapMessageType::Read,
        target_id: CoapMessage::create_target_id(0x0001, 0x0002),
        value: b"probe".to_vec(),
        ip: 0x7F00_0001,
        port: 56666,
        id_hash: vec![1, 2, 3],
    };
    let req_payload = encode_coap_messages(&[msg.clone()]).unwrap();
    let req = CoapPacket::new_post(0x1234, &[0xAB, 0xCD], COAP_MAILBOX_PATH, req_payload);

    let server_sock = UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0)).unwrap();
    server_sock.set_read_timeout(Some(Duration::from_secs(3))).unwrap();
    let port = server_sock.local_addr().unwrap().port();

    let server = thread::spawn(move || {
        let mut buf = [0u8; 4096];
        let (n, peer) = server_sock.recv_from(&mut buf).unwrap();
        let pkt = CoapPacket::decode(&buf[..n]).unwrap();
        assert_eq!(pkt.message_id, 0x1234);
        assert_eq!(pkt.token, vec![0xAB, 0xCD]);
        assert!(pkt.options.iter().any(|o| o.number == COAP_OPT_URI_PATH && o.value == b"32"));
        let msgs = decode_coap_messages(&pkt.payload).unwrap();
        assert_eq!(msgs, vec![msg]);

        let resp_pb = encode_coap_responses(&[CoapResponse {
            msg_type: CoapMessageType::Read,
            target_id: CoapMessage::create_target_id(0x0001, 0x0002),
            success: true,
            has_value: true,
            value: b"ok".to_vec(),
        }])
        .unwrap();
        let ack = CoapPacket {
            packet_type: CoapPacketType::Acknowledgement,
            code: COAP_CODE_CONTENT,
            message_id: pkt.message_id,
            token: pkt.token,
            options: Vec::new(),
            payload: resp_pb,
        };
        server_sock.send_to(&ack.encode().unwrap(), peer).unwrap();
    });

    let resp_pkt = exchange_coap_udp(
        SocketAddrV4::new(Ipv4Addr::LOCALHOST, port),
        &req,
        Duration::from_secs(3),
    )
    .unwrap();
    assert_eq!(resp_pkt.packet_type, CoapPacketType::Acknowledgement);
    assert_eq!(resp_pkt.code, COAP_CODE_CONTENT);
    let resps = decode_coap_responses(&resp_pkt.payload).unwrap();
    assert_eq!(resps.len(), 1);
    assert!(resps[0].success);
    assert_eq!(resps[0].value, b"ok");
    server.join().unwrap();
}

#[test]
fn engine_records_last_error_on_rejected_handshake() {
    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        false,
        AudioCodecPreference::AacOnly,
        0,
    );
    engine.start(0).unwrap();
    let port = engine.control_port();

    let rx = thread::spawn(move || {
        let mut sock = TcpStream::connect(SocketAddrV4::new(Ipv4Addr::LOCALHOST, port)).unwrap();
        sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut buf = Vec::new();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n").unwrap();
        sock.write_all(b"OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n").unwrap();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        let _ = read_next_rtsp(&mut sock, &mut buf);
        // Missing audio-only interleaved profile
        let bad_m3 = "wfd_video_formats: 00 00 00\r\n";
        sock.write_all(
            format!(
                "RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Length: {}\r\n\r\n{}",
                bad_m3.len(),
                bad_m3
            )
            .as_bytes(),
        )
        .unwrap();
    });

    let deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < deadline && engine.stats().state != EngineState::Error as u32 {
        thread::sleep(Duration::from_millis(10));
    }
    assert_eq!(engine.stats().state, EngineState::Error as u32);
    assert!(!engine.last_error().is_empty());
    rx.join().unwrap();
    engine.stop();
}

#[test]
fn auto_preference_picks_aac_on_legacy_non_v2_and_chunks_large_lpcm_frames() {
    let src = AudioFormats::default_source();
    let (legacy, is_v2) =
        AudioFormats::parse_from_m3_body("wfd_audio_codecs: LPCM 00000002 00, AAC 00000001 00\r\n")
            .unwrap();
    assert!(!is_v2);
    let chosen_legacy =
        src.pick_best_format(&legacy, AudioCodecPreference::AutoPreferLowLatency, is_v2);
    assert_eq!(chosen_legacy.encode_type, AudioEncodeType::Aac);
    assert_eq!(chosen_legacy.legacy_token, Some("AAC 00000001 00"));

    // Explicit LpcmPreferred still selects legacy LPCM when advertised.
    let chosen_lpcm = src.pick_best_format(&legacy, AudioCodecPreference::LpcmPreferred, is_v2);
    assert_eq!(chosen_lpcm.encode_type, AudioEncodeType::Lpcm);
    assert_eq!(chosen_lpcm.legacy_token, Some("LPCM 00000002 00"));

    // V2 sink still prefers low-latency LPCM under AutoPreferLowLatency.
    let (v2_sink, is_v2) = AudioFormats::parse_from_m3_body("wfd_audio_codecs_v2: 3 3 0\r\n").unwrap();
    assert!(is_v2);
    let chosen_v2 =
        src.pick_best_format(&v2_sink, AudioCodecPreference::AutoPreferLowLatency, is_v2);
    assert_eq!(chosen_v2.encode_type, AudioEncodeType::Lpcm);
    assert!(chosen_v2.use_v2_header);

    // V2 LPCM sends a 4096-byte (1024-sample) frame as 1 official `0xFF 0x03` access unit.
    let mut v2_engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    v2_engine.start(0).unwrap();
    let v2_port = v2_engine.control_port();
    let rx_v2 = thread::spawn(move || {
        let m3 = "wfd_audio_codecs_v2: 3 3 0\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut sock, mut buf, _) = run_virtual_receiver_handshake(v2_port, m3);
        let mut received_aus = 0usize;
        let mut saw_v2_header = false;
        while received_aus < 1 {
            let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
            assert_eq!(rtp[1] & 0x7F, 33);
            if !saw_v2_header {
                let audio_pkt = &rtp[12 + 3 * 188..12 + 4 * 188];
                assert_eq!(&audio_pkt[4..6], &[0x00, 0x00]); // full 184-byte PES payload starts at byte 4
                assert_eq!(audio_pkt[4 + 16], 0xFF);
                assert_eq!(audio_pkt[4 + 17], 0x03);
                saw_v2_header = true;
            }
            if (rtp[1] & 0x80) != 0 {
                received_aus += 1;
            }
        }
        assert!(saw_v2_header);
    });
    wait_until_streaming(&v2_engine);
    let pcm_4096 = vec![0x12u8; 4096];
    v2_engine.push_pcm16(&pcm_4096, 48_000, 0).unwrap();
    rx_v2.join().unwrap();
    assert_eq!(v2_engine.stats().access_units, 1);
    v2_engine.stop();

    // Legacy non-V2 WFD LPCM emits exact 320-byte-multiple chunks (1920 + 1920 = 3840 bytes, 256B buffered).
    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        false,
        AudioCodecPreference::LpcmPreferred,
        0,
    );
    engine.start(0).unwrap();
    let port = engine.control_port();
    let rx = thread::spawn(move || {
        let m3 = "wfd_audio_codecs: LPCM 00000002 00, AAC 00000001 00\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut sock, mut buf, _) = run_virtual_receiver_handshake(port, m3);
        let mut received_aus = 0usize;
        while received_aus < 2 {
            let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
            assert_eq!(rtp[1] & 0x7F, 33);
            if (rtp[1] & 0x80) != 0 {
                received_aus += 1;
            }
        }
        assert_eq!(received_aus, 2);
    });
    wait_until_streaming(&engine);
    engine.push_pcm16(&pcm_4096, 48_000, 0).unwrap();
    rx.join().unwrap();
    assert_eq!(engine.stats().access_units, 2);
    engine.stop();
}

#[test]
fn loopback_lx06_mico_cloud_v2_negotiates_aac_and_reports_video_latency() {
    use miplay_core::mpeg_ts::AAC_SILENCE_48K_STEREO;

    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    engine.start(0).unwrap();
    let port = engine.control_port();
    let rx = thread::spawn(move || {
        let m3 = "wfd_audio_codecs_v2: 63 3 3\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut sock, mut buf, selected) = run_virtual_receiver_handshake_with_version(
            port,
            "audio-speaker-mico-cloud 2.1.5091615",
            m3,
        );
        assert!(
            selected.contains("wfd_audio_codecs_v2: 1 1\r\n"),
            "expected V2 AAC 48kHz, got: {}",
            selected
        );

        let video_latency = concat!(
            "VIDEO_LATENCY rtsp://localhost/wfd1.0 RTSP/1.0\r\n",
            "Date: Sat, 26 Dec 2026 03:44:16 +0000\r\n",
            "User-Agent: stagefright/1.1 (Linux;Android 4.1)\r\n",
            "CSeq: 107\r\n",
            "Content-Type: text/parameters\r\n",
            "latency:469\r\n",
            "bitrate:254476\r\n",
            "rtpPacketNum:1476\r\n",
            "Content-Length:0\r\n",
            "\r\n",
        );
        sock.write_all(video_latency.as_bytes()).unwrap();
        let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
        assert_eq!(rtp[1] & 0x7F, 33);
    });

    wait_until_streaming(&engine);
    let st_init = engine.stats();
    assert_eq!(st_init.negotiated_encode_type, AudioEncodeType::Aac as u32);
    assert_eq!(st_init.negotiated_sample_rate, 48_000);
    assert_eq!(st_init.negotiated_use_v2, 1);

    let deadline = std::time::Instant::now() + Duration::from_secs(2);
    while engine.stats().video_latency_reports == 0 && std::time::Instant::now() < deadline {
        thread::sleep(Duration::from_millis(10));
    }
    engine.push_adts(&AAC_SILENCE_48K_STEREO, 0).unwrap();
    rx.join().unwrap();

    let st = engine.stats();
    assert_eq!(st.video_latency_reports, 1);
    assert_eq!(st.receiver_latency_ms, 469);
    assert_eq!(st.receiver_bitrate_bps, 254_476);
    assert_eq!(st.receiver_rtp_packets, 1_476);
    assert_eq!(st.access_units, 1);
    engine.stop();
}

#[test]
fn receiver_aware_codec_selection_and_video_latency_unit() {
    use miplay_core::audio_formats::NegotiatedAudioFormat;
    use miplay_core::rtsp::{RtspMessage, RtspPhase, VideoLatencyReport, WfdSourceRtspSession};

    fn negotiate_with_version(version: &str, m3_body: &str, advertise_v2: bool) -> (String, NegotiatedAudioFormat) {
        let mut s = WfdSourceRtspSession::new(
            Ipv4Addr::LOCALHOST,
            5000,
            "12345678",
            advertise_v2,
            AudioCodecPreference::AutoPreferLowLatency,
            false,
        );
        let _ = s.start();
        let (ok1, _) = RtspMessage::try_decode(b"RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n").unwrap();
        let _ = s.process_inbound(&ok1, 0);
        let opt = format!(
            "OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nlib_version: {}\r\n\r\n",
            version
        );
        let (opt_msg, _) = RtspMessage::try_decode(opt.as_bytes()).unwrap();
        let _ = s.process_inbound(&opt_msg, 0);
        let m3 = format!(
            "RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {}\r\n\r\n{}",
            m3_body.len(),
            m3_body
        );
        let (m3_msg, _) = RtspMessage::try_decode(m3.as_bytes()).unwrap();
        let tr = s.process_inbound(&m3_msg, 0);
        assert!(tr.accepted);
        let header = s.negotiated_audio_format().to_header_line();
        (header, s.negotiated_audio_format().clone())
    }

    let v2_m3 = "wfd_audio_codecs_v2: 63 3 3\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
    let v1_m3 = "wfd_audio_codecs: AAC 00000001 00\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";

    // 1. mico-cloud speaker + V2 63 3 3 -> V2 AAC 48kHz (`wfd_audio_codecs_v2: 1 1`)
    let (h_mico, f_mico) = negotiate_with_version("audio-speaker-mico-cloud 2.1.5091615", v2_m3, true);
    assert_eq!(h_mico, "wfd_audio_codecs_v2: 1 1");
    assert_eq!(f_mico.encode_type, AudioEncodeType::Aac);
    assert_eq!(f_mico.sample_rate, 48_000);
    assert!(f_mico.use_v2_header);

    // 2. non-mico-cloud V2 receiver + V2 63 3 3 -> V2 LPCM 48kHz (`wfd_audio_codecs_v2: 0 1`)
    let (h_disp, f_disp) = negotiate_with_version("audio-display-release2.1 2.1.5061014", v2_m3, true);
    assert_eq!(h_disp, "wfd_audio_codecs_v2: 0 1");
    assert_eq!(f_disp.encode_type, AudioEncodeType::Lpcm);
    assert_eq!(f_disp.sample_rate, 48_000);
    assert!(f_disp.use_v2_header);

    // 3. Legacy V1 speaker -> V1 AAC (`wfd_audio_codecs: AAC 00000001 00`)
    let (h_leg, f_leg) = negotiate_with_version("audio-speaker-mico-cloud 1.88.51", v1_m3, true);
    assert_eq!(h_leg, "wfd_audio_codecs: AAC 00000001 00");
    assert_eq!(f_leg.encode_type, AudioEncodeType::Aac);
    assert!(!f_leg.use_v2_header);

    // 4. VIDEO_LATENCY header parsing produces zero outbound bytes
    let mut s = WfdSourceRtspSession::new(
        Ipv4Addr::LOCALHOST,
        5000,
        "12345678",
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        false,
    );
    let _ = s.start();
    let (ok1, _) = RtspMessage::try_decode(b"RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n").unwrap();
    let _ = s.process_inbound(&ok1, 0);
    let (opt, _) = RtspMessage::try_decode(b"OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nlib_version: audio-speaker-mico-cloud 2.1.5091615\r\n\r\n").unwrap();
    let _ = s.process_inbound(&opt, 0);
    let m3 = format!("RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {}\r\n\r\n{}", v2_m3.len(), v2_m3);
    let (m3_msg, _) = RtspMessage::try_decode(m3.as_bytes()).unwrap();
    let _ = s.process_inbound(&m3_msg, 0);
    let (ok3, _) = RtspMessage::try_decode(b"RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n").unwrap();
    let _ = s.process_inbound(&ok3, 0);
    let (ok4, _) = RtspMessage::try_decode(b"RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n").unwrap();
    let _ = s.process_inbound(&ok4, 0);
    let (setup, _) = RtspMessage::try_decode(b"SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n").unwrap();
    let _ = s.process_inbound(&setup, 0);
    let (play, _) = RtspMessage::try_decode(b"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: 12345678\r\n\r\n").unwrap();
    let _ = s.process_inbound(&play, 0);
    s.mark_initial_time_offset_sent();
    assert_eq!(s.phase(), RtspPhase::Ready);

    let vl_wire = concat!(
        "VIDEO_LATENCY rtsp://localhost/wfd1.0 RTSP/1.0\r\n",
        "Date: Sat, 26 Dec 2026 03:44:16 +0000\r\n",
        "User-Agent: stagefright/1.1 (Linux;Android 4.1)\r\n",
        "CSeq: 107\r\n",
        "Content-Type: text/parameters\r\n",
        "latency:469\r\n",
        "bitrate:254476\r\n",
        "rtpPacketNum:1476\r\n",
        "Content-Length:0\r\n",
        "\r\n",
    );
    let (vl_msg, _) = RtspMessage::try_decode(vl_wire.as_bytes()).unwrap();
    let vl_tr = s.process_inbound(&vl_msg, 0);
    assert!(vl_tr.accepted);
    assert!(vl_tr.outbound.is_empty());
    assert_eq!(
        s.last_video_latency(),
        Some(VideoLatencyReport {
            latency_ms: 469,
            bitrate_bps: 254_476,
            rtp_packet_num: 1_476,
            report_count: 1,
        })
    );
}

#[test]
fn loopback_v2_encrypted_aac_negotiates_sp_protection_and_emits_pes_0x8e_iv() {
    use miplay_core::mpeg_ts::AAC_SILENCE_48K_STEREO;
    use miplay_core::rtsp::{mask_m4_encryption_bytes, SOURCE_LIB_VERSION};
    use miplay_core::safety::AudioAccessUnitCipher;

    fn parse_spaced_hex_16(val: &str) -> [u8; 16] {
        let bytes: Vec<u8> = val
            .split_whitespace()
            .map(|t| u8::from_str_radix(t, 16).unwrap())
            .collect();
        assert_eq!(bytes.len(), 16, "expected 16 hex bytes, got: {}", val);
        bytes.try_into().unwrap()
    }

    // Do NOT manually call set_media_encryption_enabled(true): V2 auto-enables encryption
    // when the receiver advertises wfd_content_SP_protection with bit 4 set.
    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    engine.start(0).unwrap();
    let port = engine.control_port();

    // Build a 300-byte fake ADTS AAC-LC 48kHz stereo frame so >256 bytes tests the data_len cap.
    let mut large_adts = vec![0xA5u8; 300];
    miplay_core::mpeg_ts::write_adts_header(&mut large_adts, 300, 48_000).unwrap();
    let large_adts_expected = large_adts.clone();

    let rx = thread::spawn(move || {
        let mut sock = TcpStream::connect(SocketAddrV4::new(Ipv4Addr::LOCALHOST, port)).unwrap();
        sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut buf = Vec::new();

        // M1: verify source OPTIONS includes HyperOS 2.0 lib_version header
        let m1 = read_next_rtsp(&mut sock, &mut buf);
        assert_eq!(m1.get_header("lib_version"), Some(SOURCE_LIB_VERSION));

        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n").unwrap();
        sock.write_all(
            b"OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: audio-speaker-mico-cloud 2.1.5091615\r\n\r\n",
        )
        .unwrap();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        let m3_req = read_next_rtsp(&mut sock, &mut buf);
        let m3_req_body = std::str::from_utf8(&m3_req.body).unwrap();
        assert!(m3_req_body.contains("wfd_content_SP_protection"));

        let m3_resp = concat!(
            "wfd_content_SP_protection: 4 1 256 2 1 1 0 0\r\n",
            "wfd_audio_codecs_v2: 63 3 3\r\n",
            "wfd_video_formats: none\r\n",
            "wfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n",
        );
        sock.write_all(
            format!(
                "RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {}\r\n\r\n{}",
                m3_resp.len(),
                m3_resp
            )
            .as_bytes(),
        )
        .unwrap();

        let m4 = read_next_rtsp(&mut sock, &mut buf);
        let m4_body = std::str::from_utf8(&m4.body).unwrap();
        assert!(m4_body.contains("wfd_type_encryp: 4 1 1 0 0\r\n"), "m4={}", m4_body);
        assert!(m4_body.contains("wfd_audio_codecs_v2: 1 1\r\n"), "m4={}", m4_body);

        let mut masked_key = [0u8; 16];
        let mut masked_iv = [0u8; 16];
        for line in m4_body.lines() {
            if let Some(v) = line.strip_prefix("wfd_encry_key:") {
                masked_key = parse_spaced_hex_16(v);
            } else if let Some(v) = line.strip_prefix("wfd_encry_iv:") {
                masked_iv = parse_spaced_hex_16(v);
            }
        }
        let key = mask_m4_encryption_bytes(&masked_key);
        let iv = mask_m4_encryption_bytes(&masked_iv);

        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n").unwrap();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n").unwrap();
        sock.write_all(b"SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n").unwrap();
        let setup_ok = read_next_rtsp(&mut sock, &mut buf);
        let session = setup_ok.get_header("Session").unwrap().split(';').next().unwrap().to_string();
        sock.write_all(format!("PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: {}\r\n\r\n", session).as_bytes()).unwrap();
        let _ = read_next_rtsp(&mut sock, &mut buf);
        let _ = read_next_rtsp(&mut sock, &mut buf);
        sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 5\r\n\r\n").unwrap();

        // AU 0: 13-byte AAC_SILENCE_48K_STEREO (< 16 bytes -> unencrypted tail, IV unchanged)
        let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
        let audio_pkt = &rtp[12 + 3 * 188..12 + 4 * 188];
        let pes_start = 5 + audio_pkt[4] as usize;
        assert_eq!(&audio_pkt[pes_start..pes_start + 4], &[0x00, 0x00, 0x01, 0xC0]);
        assert_eq!(audio_pkt[pes_start + 6], 0x84);
        assert_eq!(audio_pkt[pes_start + 7], 0x81);
        assert_eq!(audio_pkt[pes_start + 8], 0x18);
        assert_eq!(audio_pkt[pes_start + 14], 0x8E);
        let pes_iv: [u8; 16] = audio_pkt[pes_start + 15..pes_start + 31].try_into().unwrap();
        assert_eq!(pes_iv, iv);
        assert_eq!(&audio_pkt[pes_start + 31..pes_start + 33], &[0xFF, 0xFF]);

        let ct_len = AAC_SILENCE_48K_STEREO.len();
        let ct = &audio_pkt[pes_start + 33..pes_start + 33 + ct_len];
        let mut dec = AudioAccessUnitCipher::with_max_len(key, pes_iv, 256);
        let plain = dec.decrypt(ct);
        assert_eq!(plain.as_slice(), &AAC_SILENCE_48K_STEREO);

        // AU 1: 300-byte frame (> 256 bytes -> only first 256 bytes encrypted, tail clear!)
        let mut pes1 = Vec::new();
        loop {
            let next = read_exact_interleaved_rtp(&mut sock, &mut buf);
            let ts = &next[12..];
            for pkt in ts.chunks_exact(188) {
                let pid = (((pkt[1] & 0x1F) as u16) << 8) | (pkt[2] as u16);
                if pid == 0x1100 {
                    let afc = (pkt[3] >> 4) & 3;
                    let off = if afc == 3 { 5 + pkt[4] as usize } else { 4 };
                    pes1.extend_from_slice(&pkt[off..]);
                }
            }
            if (next[1] & 0x80) != 0 {
                break;
            }
        }
        assert_eq!(&pes1[..4], &[0x00, 0x00, 0x01, 0xC0]);
        assert_eq!(pes1[14], 0x8E);
        let pes1_iv: [u8; 16] = pes1[15..31].try_into().unwrap();
        assert_eq!(pes1_iv, iv);
        let ct1 = &pes1[33..33 + 300];
        // First 256 bytes must be encrypted, bytes 256..300 must remain cleartext (0xA5).
        assert_ne!(&ct1[..16], &large_adts_expected[..16]);
        assert_eq!(&ct1[256..300], &large_adts_expected[256..300]);
        let plain1 = dec.decrypt(ct1);
        assert_eq!(plain1, large_adts_expected);
    });

    wait_until_streaming(&engine);
    assert_eq!(engine.stats().media_encrypted, 1);
    engine.push_adts(&AAC_SILENCE_48K_STEREO, 0).unwrap();
    engine.push_adts(&large_adts, 21_333).unwrap();
    rx.join().unwrap();
    engine.stop();
}

#[test]
fn real_hyperos_pcap_sp_protection_vector_decrypts_cleanly() {
    use miplay_core::rtsp::{mask_m4_encryption_bytes, parse_sp_protection_encrypt_len};
    use miplay_core::safety::AudioAccessUnitCipher;

    let m3 = "wfd_content_SP_protection: 4 1 256 2 1 1 0 0\r\n";
    assert_eq!(parse_sp_protection_encrypt_len(m3), Some(256));
    assert_eq!(parse_sp_protection_encrypt_len("wfd_content_SP_protection: 0 0 0 0 0 0 0 0\r\n"), None);

    // Exact wire bytes captured from HyperOS 2.0 phone -> LX06 speaker (`miplay_lx06.pcap`)
    let m4_key: [u8; 16] = [
        0x2f, 0x7b, 0x13, 0x11, 0x20, 0xa7, 0xd8, 0xad,
        0xa7, 0xfa, 0x1b, 0x87, 0x19, 0xde, 0x5d, 0x2f,
    ];
    let m4_iv: [u8; 16] = [
        0x04, 0x04, 0x04, 0x04, 0x0c, 0x0c, 0x0c, 0x0c,
        0x04, 0x04, 0x04, 0x04, 0x1c, 0x1c, 0x1c, 0x1c,
    ];
    let real_key = mask_m4_encryption_bytes(&m4_key);
    let real_iv = mask_m4_encryption_bytes(&m4_iv);
    assert_eq!(
        real_iv,
        [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f]
    );
    let ct: [u8; 32] = [
        0xea, 0x36, 0xbd, 0x30, 0x6a, 0xcd, 0xb3, 0x07,
        0xe7, 0x98, 0x5b, 0x5f, 0x2f, 0x94, 0xf0, 0xbf,
        0x91, 0x20, 0xad, 0xf0, 0xcc, 0xa8, 0xda, 0x10,
        0x1f, 0x73, 0x65, 0xbf, 0xf0, 0x83, 0x8c, 0x4c,
    ];
    let mut dec = AudioAccessUnitCipher::with_max_len(real_key, real_iv, 256);
    let pt = dec.decrypt(&ct);
    assert_eq!(
        &pt[..16],
        &[0xff, 0xf9, 0x4c, 0x80, 0x40, 0xff, 0xfc, 0x21, 0x10, 0x05, 0x20, 0xa4, 0x1b, 0xff, 0xc0, 0x00]
    );
}

#[test]
fn loopback_mico_cloud_with_host_aac_eld_negotiates_v2_2_1_and_streams_0x8c() {
    let mut engine = MiPlayStreamEngine::new(
        Ipv4Addr::LOCALHOST,
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        0,
    );
    engine.set_aac_eld_supported(true);
    engine.start(0).unwrap();
    let port = engine.control_port();

    let rx = thread::spawn(move || {
        let m3 = "wfd_audio_codecs_v2: 63 3 3\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
        let (mut sock, mut buf, selected) = run_virtual_receiver_handshake_with_version(
            port,
            "audio-speaker-mico-cloud 2.1.5091615",
            m3,
        );
        assert!(
            selected.contains("wfd_audio_codecs_v2: 2 1\r\n"),
            "expected V2 AAC-ELD 48kHz, got: {}",
            selected
        );

        let rtp = read_exact_interleaved_rtp(&mut sock, &mut buf);
        let pmt = &rtp[12 + 188..12 + 376];
        assert_eq!(pmt[5 + 12], 0x8C); // AAC_ELD_STREAM_TYPE
        let audio_pkt = &rtp[12 + 3 * 188..12 + 4 * 188];
        let pes_start = 5 + audio_pkt[4] as usize;
        assert_eq!(&audio_pkt[pes_start..pes_start + 4], &[0x00, 0x00, 0x01, 0xC0]);
    });

    wait_until_streaming(&engine);
    let st_init = engine.stats();
    assert_eq!(st_init.negotiated_encode_type, AudioEncodeType::AacEld as u32);
    assert_eq!(st_init.negotiated_sample_rate, 48_000);
    assert_eq!(st_init.negotiated_use_v2, 1);

    let fake_eld_au = [0x56u8, 0xE0, 0x04, 0x11, 0x22, 0x33, 0x44];
    engine.push_aac_eld(&fake_eld_au, 48_000, 0).unwrap();
    rx.join().unwrap();
    engine.stop();
}

#[test]
fn video_latency_ema_adjusts_recommended_buffer_ms() {
    use miplay_core::rtsp::{RtspMessage, RtspPhase, WfdSourceRtspSession};

    let mut s = WfdSourceRtspSession::new(
        Ipv4Addr::LOCALHOST,
        5000,
        "12345678",
        true,
        AudioCodecPreference::AutoPreferLowLatency,
        false,
    );
    assert_eq!(s.recommended_buffer_ms(), 40);

    let _ = s.start();
    let (ok1, _) = RtspMessage::try_decode(b"RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n").unwrap();
    let _ = s.process_inbound(&ok1, 0);
    let (opt, _) = RtspMessage::try_decode(b"OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nlib_version: audio-speaker-mico-cloud 2.1.5091615\r\n\r\n").unwrap();
    let _ = s.process_inbound(&opt, 0);
    let v2_m3 = "wfd_audio_codecs_v2: 63 3 3\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n";
    let m3 = format!("RTSP/1.0 200 OK\r\nCSeq: 2\r\nContent-Type: text/parameters\r\nContent-Length: {}\r\n\r\n{}", v2_m3.len(), v2_m3);
    let (m3_msg, _) = RtspMessage::try_decode(m3.as_bytes()).unwrap();
    let _ = s.process_inbound(&m3_msg, 0);
    let (ok3, _) = RtspMessage::try_decode(b"RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n").unwrap();
    let _ = s.process_inbound(&ok3, 0);
    let (ok4, _) = RtspMessage::try_decode(b"RTSP/1.0 200 OK\r\nCSeq: 4\r\n\r\n").unwrap();
    let _ = s.process_inbound(&ok4, 0);
    let (setup, _) = RtspMessage::try_decode(b"SETUP rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n").unwrap();
    let _ = s.process_inbound(&setup, 0);
    let (play, _) = RtspMessage::try_decode(b"PLAY rtsp://127.0.0.1/wfd1.0/streamid=0 RTSP/1.0\r\nCSeq: 3\r\nSession: 12345678\r\n\r\n").unwrap();
    let _ = s.process_inbound(&play, 0);
    s.mark_initial_time_offset_sent();
    assert_eq!(s.phase(), RtspPhase::Ready);

    // High latency (650 ms) tightens recommended buffer to 20 ms.
    let high_vl = "VIDEO_LATENCY rtsp://localhost/wfd1.0 RTSP/1.0\r\nCSeq: 10\r\nlatency:650\r\nbitrate:250000\r\nrtpPacketNum:10\r\nContent-Length:0\r\n\r\n";
    let (msg_hi, _) = RtspMessage::try_decode(high_vl.as_bytes()).unwrap();
    let _ = s.process_inbound(&msg_hi, 0);
    assert_eq!(s.recommended_buffer_ms(), 20);

    // Sustained low latency (120 ms) drives EMA < 180 ms -> recommended buffer 45 ms.
    let low_vl = "VIDEO_LATENCY rtsp://localhost/wfd1.0 RTSP/1.0\r\nCSeq: 11\r\nlatency:120\r\nbitrate:250000\r\nrtpPacketNum:20\r\nContent-Length:0\r\n\r\n";
    let (msg_lo, _) = RtspMessage::try_decode(low_vl.as_bytes()).unwrap();
    for _ in 0..8 {
        let _ = s.process_inbound(&msg_lo, 0);
    }
    assert_eq!(s.recommended_buffer_ms(), 45);
}

#[test]
fn nearby_ble_mibeacon_uwb_pointing_and_p2p_handoff_state_machine() {
    use miplay_core::nearby::{
        ble_advertisement_to_json, build_mibeacon_service_data, parse_ble_advertisement,
        BleAdvSource, NearbyProximityZone, P2pHandoffState, P2pHandoffStateMachine, P2pLinkConfig,
        UwbPointingConfig, UwbProximityFilter, UwbRangingSample, AD_TYPE_MANUFACTURER_DATA,
        XIAOMI_COMPANY_ID,
    };

    // 1. BLE MiBeacon (0xFE95) service data build + parse
    let mac = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x63];
    let ad = build_mibeacon_service_data(0x0000, 0x051F, 7, Some(mac), Some(0x2D), &[0x11, 0x22]);
    let parsed = parse_ble_advertisement(&ad, -50, -59).expect("valid MiBeacon AD");
    assert_eq!(parsed.source, BleAdvSource::MiBeaconServiceData);
    assert_eq!(parsed.product_id, 0x051F);
    assert_eq!(parsed.frame_counter, 7);
    assert_eq!(parsed.mac, Some(mac));
    assert_eq!(parsed.capability, Some(0x2D));
    assert_eq!(parsed.id_hash, vec![0x11, 0x22]);
    assert_eq!(parsed.zone, NearbyProximityZone::Immediate);
    let json = ble_advertisement_to_json(&parsed);
    assert!(json.contains("\"mac\":\"AA:BB:CC:DD:EE:63\""), "json={}", json);
    assert!(json.contains("\"idHash\":\"1122\""), "json={}", json);

    // 2. Xiaomi Manufacturer Data (0x038F) parse
    let mut mfg = vec![0x0A, AD_TYPE_MANUFACTURER_DATA];
    mfg.extend_from_slice(&XIAOMI_COMPANY_ID.to_le_bytes());
    mfg.extend_from_slice(&0x0000u16.to_le_bytes()); // frame control
    mfg.extend_from_slice(&0x0888u16.to_le_bytes()); // product id
    mfg.push(3); // frame counter
    mfg.extend_from_slice(&[0xDE, 0xAD]); // id hash
    let parsed_mfg = parse_ble_advertisement(&mfg, -75, -59).expect("valid Xiaomi mfg AD");
    assert_eq!(parsed_mfg.source, BleAdvSource::XiaomiManufacturerData);
    assert_eq!(parsed_mfg.product_id, 0x0888);
    assert_eq!(parsed_mfg.id_hash, vec![0xDE, 0xAD]);
    assert_eq!(parsed_mfg.zone, NearbyProximityZone::Far);

    // 3. UWB ranging EMA & multi-target pointing selection
    let mut filter = UwbProximityFilter::new(UwbPointingConfig::default());
    filter.update(
        "lx06-far",
        UwbRangingSample { distance_cm: 180, azimuth_deg: 5.0, elevation_deg: 0.0, timestamp_ms: 100 },
    );
    filter.update(
        "lx06-side",
        UwbRangingSample { distance_cm: 90, azimuth_deg: 45.0, elevation_deg: 0.0, timestamp_ms: 100 },
    );
    filter.update(
        "lx06-near",
        UwbRangingSample { distance_cm: 110, azimuth_deg: -8.0, elevation_deg: 4.0, timestamp_ms: 100 },
    );
    assert!(filter.is_pointed_at("lx06-near"));
    assert!(!filter.is_pointed_at("lx06-side"));
    let best = filter.select_best_target(250, 500).expect("should select lx06-near");
    assert_eq!(best.device_id, "lx06-near");
    assert!(filter.select_best_target(900, 500).is_none()); // stale sample rejected

    // 4. Wi-Fi P2P credentials JSON roundtrip & handoff state machine
    let cfg = P2pLinkConfig {
        ssid: "DIRECT-LX06-\"6333\"".to_string(),
        psk: "pass\\word123".to_string(),
        freq_mhz: 5_180,
        go_mac: mac,
        go_ip: Ipv4Addr::new(192, 168, 49, 1),
        control_port: 5_000,
        id_hash: vec![0xAB, 0xCD],
    };
    let encoded = cfg.encode_json();
    assert_eq!(P2pLinkConfig::try_decode_json(&encoded), Some(cfg.clone()));

    let mut sm = P2pHandoffStateMachine::new();
    assert_eq!(sm.state(), &P2pHandoffState::Idle);
    assert!(sm.on_nearby_trigger("lx06-near"));
    assert_eq!(
        sm.state(),
        &P2pHandoffState::NearbyDetected { device_id: "lx06-near".to_string() }
    );
    let decoded_cfg = sm.on_p2p_credentials_json(&encoded).unwrap();
    assert_eq!(decoded_cfg.freq_mhz, 5_180);
    let (go_ip, port) = sm.on_p2p_link_up(None).unwrap();
    assert_eq!(go_ip, Ipv4Addr::new(192, 168, 49, 1));
    assert_eq!(port, 5_000);
    assert_eq!(sm.state(), &P2pHandoffState::P2pConnected { go_ip, control_port: port });
}
