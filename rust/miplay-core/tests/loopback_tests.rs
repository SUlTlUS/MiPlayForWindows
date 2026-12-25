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
    let mut sock = TcpStream::connect(SocketAddrV4::new(Ipv4Addr::LOCALHOST, port)).unwrap();
    sock.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
    let mut buf = Vec::new();

    // 1. Receive source OPTIONS CSeq 1, reply 200 OK and send receiver OPTIONS CSeq 1
    let src_opt = read_next_rtsp(&mut sock, &mut buf);
    assert_eq!(src_opt.start_line, "OPTIONS * RTSP/1.0");
    sock.write_all(b"RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n").unwrap();
    sock.write_all(b"OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nlib_version: 2.0\r\n\r\n").unwrap();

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
        assert_eq!(rtp[1], 33); // MP2T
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
        assert_eq!(audio_pkt[pes_start + 16], 0xA0);
        // 0x1234 little-endian -> [0x12, 0x34] big-endian
        assert_eq!(&audio_pkt[pes_start + 20..pes_start + 22], &[0x12, 0x34]);
    });

    wait_until_streaming(&engine);
    let mut pcm = [0u8; 16];
    pcm[0] = 0x34;
    pcm[1] = 0x12;
    engine.push_pcm16(&pcm, 48_000, 0).unwrap();
    rx.join().unwrap();
    let st = engine.stats();
    assert_eq!(st.negotiated_encode_type, AudioEncodeType::Lpcm as u32);
    assert_eq!(st.negotiated_use_v2, 1);
    assert_eq!(st.history_count, 1);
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
        assert_eq!(rtp1[1], 33);
        assert_eq!(rtp2[1], 33);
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
        assert_eq!(rtp_replay[1], 33);
        assert_eq!(rtp_live[1], 33);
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
