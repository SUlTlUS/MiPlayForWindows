//! Wire codec and source-side state machine for WFD/RTSP (legacy LX06 AAC and HyperOS 2.0 V2/LPCM).

use std::net::Ipv4Addr;

use crate::audio_formats::{AudioCodecPreference, AudioFormats, NegotiatedAudioFormat};

pub const WFD_TARGET: &str = "rtsp://localhost/wfd1.0";
pub const SOURCE_PUBLIC_METHODS: &str =
    "org.wfa.wfd1.0, SETUP, TEARDOWN, PLAY, PAUSE, GET_PARAMETER, SET_PARAMETER";

pub const CAPABILITY_QUERY_BODY_LEGACY: &str = concat!(
    "wfd_video_formats\r\n",
    "wfd_audio_codecs\r\n",
    "wfd_client_rtp_ports\r\n",
    "wfd_tcp_enable\r\n",
    "wfd_tcp_multi_session_enable\r\n",
    "wfd_image_enable\r\n",
    "wfd_dynamic_video_enable\r\n",
    "wfd_standby_resume_capability\r\n",
    "wfd_video_bitrate\r\n",
    "wfd_current_video_info\r\n",
);

pub const CAPABILITY_QUERY_BODY_V2: &str = concat!(
    "wfd_video_formats\r\n",
    "wfd_audio_codecs\r\n",
    "wfd_audio_codecs_v2\r\n",
    "wfd_client_rtp_ports\r\n",
    "wfd_tcp_enable\r\n",
    "wfd_tcp_multi_session_enable\r\n",
    "wfd_image_enable\r\n",
    "wfd_dynamic_video_enable\r\n",
    "wfd_standby_resume_capability\r\n",
    "wfd_video_bitrate\r\n",
    "wfd_current_video_info\r\n",
);

#[derive(Debug, Clone)]
pub struct RtspMessage {
    pub start_line: String,
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

impl RtspMessage {
    pub fn get_header(&self, name: &str) -> Option<&str> {
        self.headers
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    }

    pub fn cseq(&self) -> Option<u32> {
        self.get_header("CSeq")?.trim().parse::<u32>().ok()
    }

    pub fn encode(start_line: &str, headers: &[(&str, String, bool)], body: &[u8]) -> Vec<u8> {
        let mut out = String::with_capacity(256 + body.len());
        out.push_str(start_line);
        out.push_str("\r\n");
        for (name, value, space_after_colon) in headers {
            out.push_str(name);
            out.push(':');
            if *space_after_colon {
                out.push(' ');
            }
            out.push_str(value);
            out.push_str("\r\n");
        }
        out.push_str("\r\n");
        let mut bytes = out.into_bytes();
        bytes.extend_from_slice(body);
        bytes
    }

    /// Attempts to decode one complete RTSP message from `buf`, returning `(msg, consumed)`.
    pub fn try_decode(buf: &[u8]) -> Option<(Self, usize)> {
        let header_end = buf.windows(4).position(|w| w == b"\r\n\r\n")?;
        let head = std::str::from_utf8(&buf[..header_end]).ok()?;
        let mut lines = head.split("\r\n");
        let start_line = lines.next()?.to_string();
        let mut headers = Vec::new();
        let mut content_length = 0usize;
        for line in lines {
            if let Some((k, v)) = line.split_once(':') {
                let key = k.trim().to_string();
                let val = v.trim().to_string();
                if key.eq_ignore_ascii_case("Content-Length") {
                    content_length = val.parse::<usize>().ok()?;
                }
                headers.push((key, val));
            }
        }
        let body_start = header_end + 4;
        let total = body_start.checked_add(content_length)?;
        if buf.len() < total {
            return None;
        }
        let body = buf[body_start..total].to_vec();
        Some((Self { start_line, headers, body }, total))
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RtspPhase {
    Created,
    AwaitingInitialOptions,
    AwaitingCapabilities,
    AwaitingSelectedParametersAck,
    AwaitingSetupTriggerAck,
    AwaitingSetup,
    AwaitingPlay,
    AwaitingTimeOffsetAck,
    Ready,
    Stopped,
}

#[derive(Debug)]
pub struct RtspTransition {
    pub accepted: bool,
    pub phase: RtspPhase,
    pub outbound: Vec<Vec<u8>>,
    pub ready: bool,
    pub note: String,
}

pub struct WfdSourceRtspSession {
    source_addr: Ipv4Addr,
    timer_port: u16,
    session_id: String,
    advertise_v2: bool,
    preference: AudioCodecPreference,
    source_formats: AudioFormats,
    wait_initial_time_offset_ack: bool,
    source_options_ack: bool,
    receiver_options_seen: bool,
    next_runtime_cseq: u32,
    phase: RtspPhase,
    negotiated: NegotiatedAudioFormat,
}

impl WfdSourceRtspSession {
    pub fn new(
        source_addr: Ipv4Addr,
        timer_port: u16,
        session_id: impl Into<String>,
        advertise_v2: bool,
        preference: AudioCodecPreference,
        wait_initial_time_offset_ack: bool,
    ) -> Self {
        let source_formats = if preference == AudioCodecPreference::AacOnly {
            AudioFormats::aac_only_source()
        } else {
            AudioFormats::default_source()
        };
        Self {
            source_addr,
            timer_port,
            session_id: session_id.into(),
            advertise_v2,
            preference,
            source_formats,
            wait_initial_time_offset_ack,
            source_options_ack: false,
            receiver_options_seen: false,
            next_runtime_cseq: 6,
            phase: RtspPhase::Created,
            negotiated: NegotiatedAudioFormat::legacy_aac_48k(),
        }
    }

    pub fn phase(&self) -> RtspPhase {
        self.phase
    }

    pub fn negotiated_audio_format(&self) -> &NegotiatedAudioFormat {
        &self.negotiated
    }

    pub fn start(&mut self) -> RtspTransition {
        if self.phase != RtspPhase::Created {
            return self.reject("already started");
        }
        self.phase = RtspPhase::AwaitingInitialOptions;
        let ip_u32 = u32::from(self.source_addr);
        let msg = RtspMessage::encode(
            "OPTIONS * RTSP/1.0",
            &[
                ("Server", String::new(), true),
                ("CSeq", "1".to_string(), true),
                ("Require", "org.wfa.wfd1.0".to_string(), true),
                ("wfd_timer_server_port", format!("{}:{}", ip_u32, self.timer_port), false),
            ],
            b"",
        );
        self.accept(vec![msg], "sent initial OPTIONS")
    }

    pub fn process_inbound(&mut self, msg: &RtspMessage, time_offset_us: u64) -> RtspTransition {
        match self.phase {
            RtspPhase::AwaitingInitialOptions => self.on_initial_options(msg),
            RtspPhase::AwaitingCapabilities => self.on_capabilities(msg),
            RtspPhase::AwaitingSelectedParametersAck => self.on_selected_params_ack(msg),
            RtspPhase::AwaitingSetupTriggerAck => self.on_setup_trigger_ack(msg),
            RtspPhase::AwaitingSetup => self.on_setup(msg),
            RtspPhase::AwaitingPlay => self.on_play(msg, time_offset_us),
            RtspPhase::AwaitingTimeOffsetAck => self.on_time_offset_ack(msg),
            RtspPhase::Ready => self.on_ready_message(msg),
            RtspPhase::Created | RtspPhase::Stopped => self.reject("session not active"),
        }
    }

    pub fn mark_initial_time_offset_sent(&mut self) {
        if self.phase == RtspPhase::AwaitingTimeOffsetAck && !self.wait_initial_time_offset_ack {
            self.phase = RtspPhase::Ready;
        }
    }

    pub fn encode_runtime_time_offset(&mut self, offset_us: u64) -> Vec<u8> {
        let cseq = self.next_runtime_cseq;
        self.next_runtime_cseq += 1;
        encode_time_offset(cseq, offset_us)
    }

    fn on_initial_options(&mut self, msg: &RtspMessage) -> RtspTransition {
        let mut outbound = Vec::new();
        if is_ok(msg, 1) {
            if self.source_options_ack {
                return self.stop("duplicate OPTIONS 200 OK");
            }
            self.source_options_ack = true;
        } else if msg.start_line == "OPTIONS * RTSP/1.0" && msg.cseq() == Some(1) {
            if self.receiver_options_seen {
                return self.stop("duplicate receiver OPTIONS");
            }
            self.receiver_options_seen = true;
            outbound.push(encode_options_response(1, None));
        } else {
            return self.stop("unexpected message during initial OPTIONS");
        }

        if self.source_options_ack && self.receiver_options_seen {
            let body = if self.advertise_v2 {
                CAPABILITY_QUERY_BODY_V2.as_bytes()
            } else {
                CAPABILITY_QUERY_BODY_LEGACY.as_bytes()
            };
            outbound.push(encode_params_request("GET_PARAMETER", 2, body));
            self.phase = RtspPhase::AwaitingCapabilities;
        }
        self.accept(outbound, "processed initial OPTIONS")
    }

    fn on_capabilities(&mut self, msg: &RtspMessage) -> RtspTransition {
        if !is_ok(msg, 2) {
            return self.stop("expected RTSP 200 CSeq 2 for capabilities");
        }
        let body = match std::str::from_utf8(&msg.body) {
            Ok(s) => s,
            Err(_) => return self.stop("capability body not UTF-8"),
        };
        if !body.contains("wfd_video_formats: none")
            || !body.contains("RTP/AVP/TCP;interleaved mode=play")
        {
            return self.stop("receiver capabilities missing audio-only interleaved TCP support");
        }

        let chosen = if !self.advertise_v2 && self.preference == AudioCodecPreference::AacOnly {
            if !body.contains("wfd_audio_codecs: AAC 00000001 00") {
                return self.stop("legacy LX06 receiver missing AAC 00000001 00");
            }
            NegotiatedAudioFormat::legacy_aac_48k()
        } else if let Some((sink_formats, supports_v2)) = AudioFormats::parse_from_m3_body(body) {
            self.source_formats.pick_best_format(&sink_formats, self.preference, supports_v2)
        } else {
            return self.stop("no supported audio codec in M3 response");
        };

        let selected_body = format!(
            "{}\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\nwfd_presentation_URL: rtsp://{}/wfd1.0/streamid=0 none\r\n",
            chosen.to_header_line(),
            self.source_addr
        );
        self.negotiated = chosen;
        self.phase = RtspPhase::AwaitingSelectedParametersAck;
        self.accept(
            vec![encode_params_request("SET_PARAMETER", 3, selected_body.as_bytes())],
            "sent selected parameters",
        )
    }

    fn on_selected_params_ack(&mut self, msg: &RtspMessage) -> RtspTransition {
        if !is_ok(msg, 3) {
            return self.stop("expected RTSP 200 CSeq 3");
        }
        self.phase = RtspPhase::AwaitingSetupTriggerAck;
        self.accept(
            vec![encode_params_request("SET_PARAMETER", 4, b"wfd_trigger_method: SETUP\r\n")],
            "sent SETUP trigger",
        )
    }

    fn on_setup_trigger_ack(&mut self, msg: &RtspMessage) -> RtspTransition {
        if !is_ok(msg, 4) {
            return self.stop("expected RTSP 200 CSeq 4");
        }
        self.phase = RtspPhase::AwaitingSetup;
        self.accept(vec![], "awaiting SETUP")
    }

    fn on_setup(&mut self, msg: &RtspMessage) -> RtspTransition {
        if !msg.start_line.starts_with("SETUP ") || msg.cseq() != Some(2) {
            return self.stop("expected SETUP CSeq 2");
        }
        let transport = match msg.get_header("Transport") {
            Some(t) if t.contains("RTP/AVP/TCP;interleaved=0-1") => t,
            _ => return self.stop("SETUP missing interleaved=0-1 transport"),
        };
        let tval = if transport.ends_with(';') {
            transport.to_string()
        } else {
            format!("{};", transport)
        };
        let resp = RtspMessage::encode(
            "RTSP/1.0 200 OK",
            &[
                ("Server", String::new(), true),
                ("CSeq", "2".to_string(), true),
                ("Session", format!("{};timeout=60", self.session_id), true),
                ("Transport", tval, true),
            ],
            b"",
        );
        self.phase = RtspPhase::AwaitingPlay;
        self.accept(vec![resp], "accepted SETUP")
    }

    fn on_play(&mut self, msg: &RtspMessage, time_offset_us: u64) -> RtspTransition {
        if !msg.start_line.starts_with("PLAY ") || msg.cseq() != Some(3) {
            return self.stop("expected PLAY CSeq 3");
        }
        let play_resp = RtspMessage::encode(
            "RTSP/1.0 200 OK",
            &[
                ("Server", String::new(), true),
                ("CSeq", "3".to_string(), true),
                ("Session", format!("{};timeout=60", self.session_id), true),
                ("Range", "npt=now-".to_string(), true),
            ],
            b"",
        );
        let time_offset_req = encode_time_offset(5, time_offset_us);
        self.phase = RtspPhase::AwaitingTimeOffsetAck;
        self.accept(vec![play_resp, time_offset_req], "accepted PLAY and sent TIME_OFFSET")
    }

    fn on_time_offset_ack(&mut self, msg: &RtspMessage) -> RtspTransition {
        if !is_ok(msg, 5) {
            return self.stop("expected RTSP 200 CSeq 5");
        }
        self.phase = RtspPhase::Ready;
        self.accept(vec![], "RTSP ready")
    }

    fn on_ready_message(&mut self, msg: &RtspMessage) -> RtspTransition {
        if msg.start_line.starts_with("RTSP/") {
            return self.accept(vec![], "ignored async response");
        }
        let cseq = match msg.cseq() {
            Some(c) => c,
            None => return self.stop("missing CSeq in ready state"),
        };
        let method = msg.start_line.split_whitespace().next().unwrap_or("");
        match method {
            "OPTIONS" => self.accept(vec![encode_options_response(cseq, Some(&self.session_id))], "OPTIONS keepalive"),
            "GET_PARAMETER" => self.accept(vec![encode_simple_ok(cseq, &self.session_id)], "GET_PARAMETER keepalive"),
            "VIDEO_LATENCY" => self.accept(vec![], "VIDEO_LATENCY observed"),
            "SET_PARAMETER" => self.accept(vec![encode_simple_ok(cseq, &self.session_id)], "SET_PARAMETER ack"),
            _ => self.accept(vec![], "ignored ready-state request"),
        }
    }

    fn accept(&self, outbound: Vec<Vec<u8>>, note: &str) -> RtspTransition {
        RtspTransition {
            accepted: true,
            phase: self.phase,
            outbound,
            ready: self.phase == RtspPhase::Ready,
            note: note.to_string(),
        }
    }

    fn reject(&self, note: &str) -> RtspTransition {
        RtspTransition {
            accepted: false,
            phase: self.phase,
            outbound: vec![],
            ready: self.phase == RtspPhase::Ready,
            note: note.to_string(),
        }
    }

    fn stop(&mut self, note: &str) -> RtspTransition {
        self.phase = RtspPhase::Stopped;
        self.reject(note)
    }
}

fn is_ok(msg: &RtspMessage, cseq: u32) -> bool {
    msg.start_line == "RTSP/1.0 200 OK" && msg.cseq() == Some(cseq)
}

fn encode_options_response(cseq: u32, session_id: Option<&str>) -> Vec<u8> {
    let mut headers = vec![
        ("Server", String::new(), true),
        ("CSeq", cseq.to_string(), true),
    ];
    if let Some(sid) = session_id {
        headers.push(("Session", format!("{};timeout=60", sid), true));
    }
    headers.push(("Public", SOURCE_PUBLIC_METHODS.to_string(), true));
    RtspMessage::encode("RTSP/1.0 200 OK", &headers, b"")
}

fn encode_simple_ok(cseq: u32, session_id: &str) -> Vec<u8> {
    RtspMessage::encode(
        "RTSP/1.0 200 OK",
        &[
            ("Server", String::new(), true),
            ("CSeq", cseq.to_string(), true),
            ("Session", format!("{};timeout=60", session_id), true),
            ("Content-Length", "0".to_string(), true),
        ],
        b"",
    )
}

fn encode_params_request(method: &str, cseq: u32, body: &[u8]) -> Vec<u8> {
    RtspMessage::encode(
        &format!("{} {} RTSP/1.0", method, WFD_TARGET),
        &[
            ("Server", String::new(), true),
            ("CSeq", cseq.to_string(), true),
            ("Content-Type", "text/parameters".to_string(), true),
            ("Content-Length", body.len().to_string(), true),
        ],
        body,
    )
}

fn encode_time_offset(cseq: u32, offset_us: u64) -> Vec<u8> {
    RtspMessage::encode(
        &format!("TIME_OFFSET {} RTSP/1.0", WFD_TARGET),
        &[
            ("Server", String::new(), true),
            ("CSeq", cseq.to_string(), true),
            ("Content-Type", "text/parameters".to_string(), true),
            ("TimeOffset", offset_us.to_string(), false),
            ("Content-Length", "0".to_string(), true),
        ],
        b"",
    )
}
