//! Live zero-GC MiPlay streaming engine running on dedicated OS threads.
//! Handles reverse RTSP handshake (legacy LX06 AAC and HyperOS 2.0 V2/LPCM),
//! UDP timer sync (`ClockSync`), 1-second late-join history (`AudioHistoryBuffer`),
//! MPEG-TS muxing, and interleaved RTP/TCP framing.

use std::io::{ErrorKind, Read, Write};
use std::net::{Ipv4Addr, SocketAddrV4, TcpListener, TcpStream, UdpSocket};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicU8, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Duration;

use crate::audio_formats::{AudioCodecPreference, AudioEncodeType};
use crate::clock_sync::{ClockSync, TimerResponseLayout, TimerSample, WfdMediaClock, WfdTimerPacket};
use crate::control::{MiPlayControlClient, SafetyHandshakeResult};
use crate::history::{AudioHistoryBuffer, HistoryPacket};
use crate::mpeg_ts::{
    normalize_adts_frame, should_include_program_tables, MpegTsAudioMuxer, RtpTcpPacketizer,
    AAC_ELD_STREAM_TYPE, AUDIO_STREAM_ID, DEFAULT_SSRC, WFD_LPCM_FRAME_BYTES,
};
use crate::rtsp::{RtspMessage, RtspPhase, WfdSourceRtspSession};
use crate::safety::{AudioAccessUnitCipher, AES_BLOCK_LEN};

#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EngineState {
    Idle = 0,
    Listening = 1,
    Handshaking = 2,
    Streaming = 3,
    Stopped = 4,
    Error = 5,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct MiPlayEngineStats {
    pub state: u32,
    pub negotiated_encode_type: u32,
    pub negotiated_sample_rate: u32,
    pub negotiated_use_v2: u32,
    pub control_port: u16,
    pub timer_port: u16,
    pub reserved: u32,
    pub access_units: u64,
    pub rtp_frames: u64,
    pub wire_bytes: u64,
    pub history_count: u64,
    pub best_rtt_us: i64,
    pub drift_ppm: f64,
    pub receiver_latency_ms: u32,
    pub receiver_bitrate_bps: u32,
    pub receiver_rtp_packets: u64,
    pub video_latency_reports: u64,
    pub media_encrypted: u32,
    pub recommended_buffer_ms: u32,
}

struct SharedState {
    stop: AtomicBool,
    state: AtomicU8,
    encode_type: AtomicU32,
    sample_rate: AtomicU32,
    use_v2: AtomicU32,
    access_units: AtomicU64,
    rtp_frames: AtomicU64,
    wire_bytes: AtomicU64,
    history_count: AtomicU64,
    timer_layout: AtomicU32,
    stream: Mutex<Option<TcpStream>>,
    rtsp_session: Mutex<Option<WfdSourceRtspSession>>,
    muxer: Mutex<MpegTsAudioMuxer>,
    packetizer: Mutex<RtpTcpPacketizer>,
    audio_cipher: Mutex<Option<AudioAccessUnitCipher>>,
    history: Mutex<AudioHistoryBuffer>,
    clock_sync: Mutex<ClockSync>,
    last_error: Mutex<String>,
    last_negotiation: Mutex<String>,
    lpcm_pending: Mutex<Vec<u8>>,
    wfd_lpcm_samples_sent: AtomicU64,
    pcr_counter: AtomicU64,
    receiver_latency_ms: AtomicU32,
    receiver_bitrate_bps: AtomicU32,
    receiver_rtp_packets: AtomicU64,
    video_latency_reports: AtomicU64,
    enable_media_encryption: AtomicBool,
    host_supports_aac_eld: AtomicBool,
    media_encrypted: AtomicU32,
    recommended_buffer_ms: AtomicU32,
}

pub struct MiPlayStreamEngine {
    bind_addr: Ipv4Addr,
    advertise_v2: bool,
    preference: AudioCodecPreference,
    initial_time_offset_us: u64,
    session_id: String,
    control_port: u16,
    timer_port: u16,
    shared: Arc<SharedState>,
    control_thread: Option<JoinHandle<()>>,
    timer_thread: Option<JoinHandle<()>>,
    control_client: Option<MiPlayControlClient>,
}

impl MiPlayStreamEngine {
    pub fn new(
        bind_addr: Ipv4Addr,
        advertise_v2: bool,
        preference: AudioCodecPreference,
        initial_time_offset_us: u64,
    ) -> Self {
        Self {
            bind_addr,
            advertise_v2,
            preference,
            initial_time_offset_us,
            session_id: "12345678".to_string(),
            control_port: 0,
            timer_port: 0,
            shared: Arc::new(SharedState {
                stop: AtomicBool::new(false),
                state: AtomicU8::new(EngineState::Idle as u8),
                encode_type: AtomicU32::new(AudioEncodeType::Aac as u32),
                sample_rate: AtomicU32::new(48_000),
                use_v2: AtomicU32::new(0),
                access_units: AtomicU64::new(0),
                rtp_frames: AtomicU64::new(0),
                wire_bytes: AtomicU64::new(0),
                history_count: AtomicU64::new(0),
                timer_layout: AtomicU32::new(TimerResponseLayout::Tablet as u32),
                stream: Mutex::new(None),
                rtsp_session: Mutex::new(None),
                muxer: Mutex::new(MpegTsAudioMuxer::new()),
                packetizer: Mutex::new(RtpTcpPacketizer::new(1, DEFAULT_SSRC)),
                audio_cipher: Mutex::new(None),
                history: Mutex::new(AudioHistoryBuffer::default()),
                clock_sync: Mutex::new(ClockSync::new(32, 3)),
                last_error: Mutex::new(String::new()),
                last_negotiation: Mutex::new(String::new()),
                lpcm_pending: Mutex::new(Vec::with_capacity(4096)),
                wfd_lpcm_samples_sent: AtomicU64::new(0),
                pcr_counter: AtomicU64::new(0),
                receiver_latency_ms: AtomicU32::new(0),
                receiver_bitrate_bps: AtomicU32::new(0),
                receiver_rtp_packets: AtomicU64::new(0),
                video_latency_reports: AtomicU64::new(0),
                enable_media_encryption: AtomicBool::new(advertise_v2),
                host_supports_aac_eld: AtomicBool::new(false),
                media_encrypted: AtomicU32::new(0),
                recommended_buffer_ms: AtomicU32::new(40),
            }),
            control_thread: None,
            timer_thread: None,
            control_client: None,
        }
    }

    pub fn control_port(&self) -> u16 {
        self.control_port
    }

    pub fn timer_port(&self) -> u16 {
        self.timer_port
    }

    pub fn start(&mut self, requested_control_port: u16) -> Result<(), String> {
        let listener = TcpListener::bind(SocketAddrV4::new(self.bind_addr, requested_control_port))
            .map_err(|e| format!("failed to bind RTSP listener: {}", e))?;
        listener.set_nonblocking(true).map_err(|e| e.to_string())?;
        self.control_port = listener.local_addr().map_err(|e| e.to_string())?.port();

        let timer_socket = UdpSocket::bind(SocketAddrV4::new(self.bind_addr, 0))
            .map_err(|e| format!("failed to bind UDP timer socket: {}", e))?;
        timer_socket.set_read_timeout(Some(Duration::from_millis(100))).ok();
        self.timer_port = timer_socket.local_addr().map_err(|e| e.to_string())?.port();

        self.shared.stop.store(false, Ordering::Release);
        self.shared.state.store(EngineState::Listening as u8, Ordering::Release);

        let shared_timer = Arc::clone(&self.shared);
        self.timer_thread = Some(thread::spawn(move || {
            let mut buf = [0u8; 64];
            while !shared_timer.stop.load(Ordering::Acquire) {
                if let Ok((len, peer)) = timer_socket.recv_from(&mut buf) {
                    if len == 0 {
                        continue;
                    }
                    let recv_us = monotonic_us();
                    let layout = TimerResponseLayout::from_u32(
                        shared_timer.timer_layout.load(Ordering::Acquire),
                    );
                    let send_us = monotonic_us();
                    if let Ok(resp) = WfdTimerPacket::create_response(&buf[..len], recv_us, send_us, layout) {
                        let _ = timer_socket.send_to(&resp, peer);
                        if len >= 16 {
                            let t1 = i64::from_le_bytes(buf[0..8].try_into().unwrap());
                            if let Ok(mut sync) = shared_timer.clock_sync.lock() {
                                sync.add_sample(TimerSample {
                                    t1_send_us: t1,
                                    t2_server_recv_us: recv_us as i64,
                                    t3_server_send_us: send_us as i64,
                                    t4_client_recv_us: send_us as i64,
                                });
                            }
                        }
                    }
                }
            }
        }));

        let shared_ctrl = Arc::clone(&self.shared);
        let bind_addr = self.bind_addr;
        let timer_port = self.timer_port;
        let session_id = self.session_id.clone();
        let advertise_v2 = self.advertise_v2;
        let preference = self.preference;
        let initial_offset = self.initial_time_offset_us;

        self.control_thread = Some(thread::spawn(move || {
            let accepted = loop {
                if shared_ctrl.stop.load(Ordering::Acquire) {
                    shared_ctrl.state.store(EngineState::Stopped as u8, Ordering::Release);
                    return;
                }
                match listener.accept() {
                    Ok((stream, _)) => break stream,
                    Err(ref e) if e.kind() == ErrorKind::WouldBlock => {
                        thread::sleep(Duration::from_millis(5));
                    }
                    Err(_) => {
                        shared_ctrl.state.store(EngineState::Error as u8, Ordering::Release);
                        return;
                    }
                }
            };

            let _ = accepted.set_nodelay(true);
            let _ = accepted.set_nonblocking(false);
            let _ = accepted.set_read_timeout(Some(Duration::from_millis(100)));
            let _ = accepted.set_write_timeout(Some(Duration::from_secs(2)));
            let mut reader = match accepted.try_clone() {
                Ok(s) => s,
                Err(_) => {
                    shared_ctrl.state.store(EngineState::Error as u8, Ordering::Release);
                    return;
                }
            };
            {
                if let Ok(mut slot) = shared_ctrl.stream.lock() {
                    *slot = Some(accepted);
                }
            }

            shared_ctrl.state.store(EngineState::Handshaking as u8, Ordering::Release);
            let start_outbound = {
                let mut rtsp = WfdSourceRtspSession::new(
                    bind_addr,
                    timer_port,
                    session_id,
                    advertise_v2,
                    preference,
                    true,
                );
                rtsp.set_media_encryption_enabled(
                    shared_ctrl.enable_media_encryption.load(Ordering::Acquire),
                );
                rtsp.set_host_supports_aac_eld(
                    shared_ctrl.host_supports_aac_eld.load(Ordering::Acquire),
                );
                let start = rtsp.start();
                if let Ok(mut slot) = shared_ctrl.rtsp_session.lock() {
                    *slot = Some(rtsp);
                }
                start.outbound
            };
            for msg in start_outbound {
                if !write_all_locked(&shared_ctrl, &msg) {
                    set_last_error(&shared_ctrl, "failed to write initial RTSP OPTIONS");
                    if let Ok(mut slot) = shared_ctrl.rtsp_session.lock() {
                        slot.take();
                    }
                    shared_ctrl.state.store(EngineState::Error as u8, Ordering::Release);
                    return;
                }
            }

            let mut rx_buf = Vec::with_capacity(4096);
            let mut tmp = [0u8; 2048];
            while !shared_ctrl.stop.load(Ordering::Acquire) {
                match reader.read(&mut tmp) {
                    Ok(0) => {
                        set_last_error(&shared_ctrl, "receiver closed RTSP TCP connection");
                        break;
                    }
                    Ok(n) => {
                        rx_buf.extend_from_slice(&tmp[..n]);
                        while let Some((msg, consumed)) = RtspMessage::try_decode(&rx_buf) {
                            rx_buf.drain(..consumed);
                            let (outbound, accepted, phase, ready, negotiated, neg_summary, neg_enc, video_latency, rec_buf_ms, note) = {
                                let Ok(mut slot) = shared_ctrl.rtsp_session.lock() else {
                                    break;
                                };
                                let Some(rtsp) = slot.as_mut() else {
                                    break;
                                };
                                let effective_time_offset = if rtsp.phase() == RtspPhase::AwaitingPlay
                                    && rtsp.negotiated_audio_format().use_v2_header
                                    && rtsp.negotiated_audio_format().encode_type == AudioEncodeType::Lpcm
                                {
                                    monotonic_us().saturating_add(initial_offset)
                                } else {
                                    initial_offset
                                };
                                let t = rtsp.process_inbound(&msg, effective_time_offset);
                                let (neg, summary, enc) = if t.ready {
                                    (
                                        Some(rtsp.negotiated_audio_format().clone()),
                                        Some(rtsp.negotiation_summary().to_string()),
                                        rtsp.negotiated_encryption(),
                                    )
                                } else {
                                    (None, None, None)
                                };
                                (
                                    t.outbound,
                                    t.accepted,
                                    t.phase,
                                    t.ready,
                                    neg,
                                    summary,
                                    enc,
                                    rtsp.last_video_latency(),
                                    rtsp.recommended_buffer_ms(),
                                    t.note,
                                )
                            };
                            if let Some(vl) = video_latency {
                                shared_ctrl.receiver_latency_ms.store(vl.latency_ms, Ordering::Release);
                                shared_ctrl.receiver_bitrate_bps.store(vl.bitrate_bps, Ordering::Release);
                                shared_ctrl.receiver_rtp_packets.store(vl.rtp_packet_num, Ordering::Release);
                                shared_ctrl.video_latency_reports.store(vl.report_count, Ordering::Release);
                                shared_ctrl.recommended_buffer_ms.store(rec_buf_ms, Ordering::Release);
                            }
                            for out in outbound {
                                if !write_all_locked(&shared_ctrl, &out) {
                                    set_last_error(&shared_ctrl, "RTSP socket write failed");
                                    if let Ok(mut slot) = shared_ctrl.rtsp_session.lock() {
                                        slot.take();
                                    }
                                    shared_ctrl.state.store(EngineState::Error as u8, Ordering::Release);
                                    return;
                                }
                            }
                            if !accepted || phase == RtspPhase::Stopped {
                                set_last_error(&shared_ctrl, &note);
                                if let Ok(mut slot) = shared_ctrl.rtsp_session.lock() {
                                    slot.take();
                                }
                                shared_ctrl.state.store(EngineState::Error as u8, Ordering::Release);
                                return;
                            }
                            if ready {
                                if let Some(enc) = neg_enc {
                                    if let Ok(mut cslot) = shared_ctrl.audio_cipher.lock() {
                                        *cslot = Some(AudioAccessUnitCipher::with_max_len(
                                            enc.key,
                                            enc.iv,
                                            enc.encrypt_data_len,
                                        ));
                                    }
                                    shared_ctrl.media_encrypted.store(1, Ordering::Release);
                                }
                                if let Some(neg) = negotiated {
                                    shared_ctrl.encode_type.store(neg.encode_type as u32, Ordering::Release);
                                    shared_ctrl.sample_rate.store(neg.sample_rate, Ordering::Release);
                                    shared_ctrl.use_v2.store(if neg.use_v2_header { 1 } else { 0 }, Ordering::Release);
                                }
                                if let Some(summary) = neg_summary {
                                    if let Ok(mut slot) = shared_ctrl.last_negotiation.lock() {
                                        *slot = summary;
                                    }
                                }
                                shared_ctrl.state.store(EngineState::Streaming as u8, Ordering::Release);
                            }
                        }
                    }
                    Err(ref e) if e.kind() == ErrorKind::WouldBlock || e.kind() == ErrorKind::TimedOut => {}
                    Err(e) => {
                        set_last_error(&shared_ctrl, &format!("RTSP read error: {}", e));
                        break;
                    }
                }
            }
            if let Ok(mut slot) = shared_ctrl.rtsp_session.lock() {
                slot.take();
            }
            if !shared_ctrl.stop.load(Ordering::Acquire) {
                shared_ctrl.state.store(EngineState::Stopped as u8, Ordering::Release);
            }
        }));

        Ok(())
    }

    pub fn push_adts(&self, adts: &[u8], pts_us: u64) -> Result<(), &'static str> {
        let state = self.shared.state.load(Ordering::Acquire);
        if state != EngineState::Streaming as u8 {
            set_last_error_if_empty(
                &self.shared,
                &format!("push_adts called while engine state is {}", state),
            );
            return Err("engine not streaming");
        }
        let pts_90khz = (pts_us.saturating_mul(9)) / 100;
        let au_idx = self.shared.pcr_counter.fetch_add(1, Ordering::Relaxed);
        let (pcr_opt, pcr_ext) = if should_include_program_tables(au_idx) {
            let (base, ext) = WfdMediaClock::create_tablet_pcr_27mhz(pts_us);
            (Some(base), ext)
        } else {
            (None, 0)
        };
        let normalized = normalize_adts_frame(adts);
        let clear_au = match &normalized {
            Ok(norm) => norm.as_slice(),
            Err(_) => adts,
        };
        let encrypted = {
            let mut cslot = self.shared.audio_cipher.lock().map_err(|_| "audio cipher poisoned")?;
            cslot.as_mut().map(|c| c.encrypt(clear_au))
        };
        let ts = {
            let mut muxer = self.shared.muxer.lock().map_err(|_| "muxer poisoned")?;
            let mux_res = if let Some((ref start_iv, ref ct)) = encrypted {
                muxer.mux_adts_access_unit_encrypted(ct, start_iv, pts_90khz, pcr_opt, pcr_ext)
            } else {
                muxer.mux_adts_access_unit(clear_au, pts_90khz, pcr_opt, pcr_ext)
            };
            match mux_res {
                Ok(b) => b,
                Err(e) => {
                    set_last_error(&self.shared, &format!("ADTS mux failed (len={}): {}", adts.len(), e));
                    return Err(e);
                }
            }
        };
        if let Ok(mut history) = self.shared.history.lock() {
            history.append(HistoryPacket { bytes: clear_au.to_vec(), pts_us, is_lpcm: false });
            self.shared.history_count.store(history.len() as u64, Ordering::Release);
        }
        self.send_ts(&ts, pts_90khz as u32)
    }

    /// Muxes and sends an AAC-ELD access unit produced by a host-side encoder (e.g. external
    /// FFmpeg with `libfdk_aac`) over `stream_type = 0x8C`, `stream_id = 0xC0`.
    pub fn push_aac_eld(
        &self,
        aac_eld_au: &[u8],
        _sample_rate: u32,
        pts_us: u64,
    ) -> Result<(), &'static str> {
        let state = self.shared.state.load(Ordering::Acquire);
        if state != EngineState::Streaming as u8 {
            set_last_error_if_empty(
                &self.shared,
                &format!("push_aac_eld called while engine state is {}", state),
            );
            return Err("engine not streaming");
        }
        if aac_eld_au.is_empty() {
            return Err("AAC-ELD access unit must not be empty");
        }
        let pts_90khz = (pts_us.saturating_mul(9)) / 100;
        let au_idx = self.shared.pcr_counter.fetch_add(1, Ordering::Relaxed);
        let (pcr_opt, pcr_ext) = if should_include_program_tables(au_idx) {
            let (base, ext) = WfdMediaClock::create_tablet_pcr_27mhz(pts_us);
            (Some(base), ext)
        } else {
            (None, 0)
        };
        let encrypted = {
            let mut cslot = self.shared.audio_cipher.lock().map_err(|_| "audio cipher poisoned")?;
            cslot.as_mut().map(|c| c.encrypt(aac_eld_au))
        };
        let ts = {
            let mut muxer = self.shared.muxer.lock().map_err(|_| "muxer poisoned")?;
            let (payload, iv_opt) = match &encrypted {
                Some((iv, ct)) => (ct.as_slice(), Some(iv)),
                None => (aac_eld_au, None),
            };
            match muxer.mux_extended_codec_with_iv(
                AAC_ELD_STREAM_TYPE,
                AUDIO_STREAM_ID,
                payload,
                pts_90khz,
                pcr_opt,
                pcr_ext,
                iv_opt,
            ) {
                Ok(b) => b,
                Err(e) => {
                    set_last_error(&self.shared, &format!("AAC-ELD mux failed: {}", e));
                    return Err(e);
                }
            }
        };
        self.send_ts(&ts, pts_90khz as u32)
    }

    pub fn push_pcm16(&self, pcm16_le: &[u8], sample_rate: u32, pts_us: u64) -> Result<(), &'static str> {
        let state = self.shared.state.load(Ordering::Acquire);
        if state != EngineState::Streaming as u8 {
            set_last_error_if_empty(
                &self.shared,
                &format!("push_pcm16 called while engine state is {}", state),
            );
            return Err("engine not streaming");
        }
        if pcm16_le.is_empty() || (pcm16_le.len() % 4) != 0 {
            set_last_error(
                &self.shared,
                &format!("invalid LPCM buffer length {} (must be non-empty multiple of 4)", pcm16_le.len()),
            );
            return Err("LPCM input must contain complete stereo 16-bit frames");
        }
        if self.shared.use_v2.load(Ordering::Acquire) != 0 {
            return self.push_xiaomi_v2_lpcm(pcm16_le, sample_rate, pts_us);
        }
        // Standard WFD LPCM (including LX06 `audio-speaker-mico-cloud`) requires exact
        // multiples of 320 bytes (80 stereo 16-bit samples per frame_count unit).
        // Buffer any remainder and emit 1..=6 frames (320..=1920 bytes) per AU.
        const MAX_WFD_LPCM_CHUNK_BYTES: usize = 6 * WFD_LPCM_FRAME_BYTES;
        {
            let mut pending = self.shared.lpcm_pending.lock().map_err(|_| "lpcm pending lock poisoned")?;
            pending.extend_from_slice(pcm16_le);
        }
        loop {
            let chunk = {
                let mut pending = self.shared.lpcm_pending.lock().map_err(|_| "lpcm pending lock poisoned")?;
                if pending.len() < WFD_LPCM_FRAME_BYTES {
                    break;
                }
                let take = ((pending.len() / WFD_LPCM_FRAME_BYTES) * WFD_LPCM_FRAME_BYTES)
                    .min(MAX_WFD_LPCM_CHUNK_BYTES);
                pending.drain(..take).collect::<Vec<u8>>()
            };
            let chunk_samples = (chunk.len() / 4) as u64;
            let sent_before = self.shared.wfd_lpcm_samples_sent.fetch_add(chunk_samples, Ordering::Relaxed);
            let chunk_pts_us = sent_before.saturating_mul(1_000_000) / (sample_rate.max(1) as u64);
            self.push_pcm16_chunk(&chunk, sample_rate, chunk_pts_us)?;
        }
        Ok(())
    }

    fn push_xiaomi_v2_lpcm(&self, pcm16_le: &[u8], sample_rate: u32, pts_us: u64) -> Result<(), &'static str> {
        let pts_90khz = (pts_us.saturating_mul(9)) / 100;
        let au_idx = self.shared.pcr_counter.fetch_add(1, Ordering::Relaxed);
        let include_config = au_idx == 0;
        let include_pcr = should_include_program_tables(au_idx);
        let (pcr_opt, pcr_ext) = if include_pcr {
            let (base, ext) = WfdMediaClock::create_tablet_pcr_27mhz(monotonic_us());
            (Some(base), ext)
        } else {
            (None, 0)
        };
        let encrypted = {
            let mut cslot = self.shared.audio_cipher.lock().map_err(|_| "audio cipher poisoned")?;
            cslot.as_mut().map(|c| c.encrypt(pcm16_le).1)
        };
        let payload = encrypted.as_deref().unwrap_or(pcm16_le);
        let ts = {
            let mut muxer = self.shared.muxer.lock().map_err(|_| "muxer poisoned")?;
            match muxer.mux_xiaomi_v2_lpcm_access_unit(
                payload,
                sample_rate,
                2,
                16,
                pts_us,
                include_config,
                pcr_opt,
                pcr_ext,
            ) {
                Ok(b) => b,
                Err(e) => {
                    set_last_error(
                        &self.shared,
                        &format!("V2 LPCM mux failed (len={}, rate={}): {}", pcm16_le.len(), sample_rate, e),
                    );
                    return Err(e);
                }
            }
        };
        if let Ok(mut history) = self.shared.history.lock() {
            history.append(HistoryPacket { bytes: pcm16_le.to_vec(), pts_us, is_lpcm: true });
            self.shared.history_count.store(history.len() as u64, Ordering::Release);
        }
        self.send_ts(&ts, pts_90khz as u32)
    }

    fn push_pcm16_chunk(&self, pcm16_le: &[u8], sample_rate: u32, pts_us: u64) -> Result<(), &'static str> {
        let pts_90khz = (pts_us.saturating_mul(9)) / 100;
        let au_idx = self.shared.pcr_counter.fetch_add(1, Ordering::Relaxed);
        let (pcr_opt, pcr_ext) = if should_include_program_tables(au_idx) {
            let (base, ext) = WfdMediaClock::create_tablet_pcr_27mhz(pts_us);
            (Some(base), ext)
        } else {
            (None, 0)
        };
        let encrypted = {
            let mut cslot = self.shared.audio_cipher.lock().map_err(|_| "audio cipher poisoned")?;
            cslot.as_mut().map(|c| c.encrypt(pcm16_le).1)
        };
        let payload = encrypted.as_deref().unwrap_or(pcm16_le);
        let ts = {
            let mut muxer = self.shared.muxer.lock().map_err(|_| "muxer poisoned")?;
            match muxer.mux_lpcm_access_unit(payload, sample_rate, pts_90khz, pcr_opt, pcr_ext) {
                Ok(b) => b,
                Err(e) => {
                    set_last_error(
                        &self.shared,
                        &format!("LPCM mux failed (len={}, rate={}): {}", pcm16_le.len(), sample_rate, e),
                    );
                    return Err(e);
                }
            }
        };
        if let Ok(mut history) = self.shared.history.lock() {
            history.append(HistoryPacket { bytes: pcm16_le.to_vec(), pts_us, is_lpcm: true });
            self.shared.history_count.store(history.len() as u64, Ordering::Release);
        }
        self.send_ts(&ts, pts_90khz as u32)
    }

    fn send_ts(&self, ts: &[u8], rtp_ts: u32) -> Result<(), &'static str> {
        let frames = {
            let mut pkt = self.shared.packetizer.lock().map_err(|_| "packetizer poisoned")?;
            pkt.packetize_interleaved(ts, rtp_ts)
        };
        let frame_count = frames.len() as u64;
        let total_bytes: usize = frames.iter().map(|f| f.len()).sum();
        let batched = if frames.len() > 1 {
            let mut buf = Vec::with_capacity(total_bytes);
            for frame in &frames {
                buf.extend_from_slice(frame);
            }
            Some(buf)
        } else {
            None
        };
        {
            let mut slot = self.shared.stream.lock().map_err(|_| "stream poisoned")?;
            let stream = slot.as_mut().ok_or("no active stream")?;
            let write_res = if let Some(ref buf) = batched {
                stream.write_all(buf)
            } else if let Some(single) = frames.first() {
                stream.write_all(single)
            } else {
                Ok(())
            };
            if let Err(e) = write_res {
                set_last_error(&self.shared, &format!("RTP/TCP write failed: {}", e));
                self.shared.state.store(EngineState::Error as u8, Ordering::Release);
                return Err("write failed");
            }
            let _ = stream.flush();
        }
        self.shared.access_units.fetch_add(1, Ordering::Relaxed);
        self.shared.rtp_frames.fetch_add(frame_count, Ordering::Relaxed);
        self.shared.wire_bytes.fetch_add(total_bytes as u64, Ordering::Relaxed);
        Ok(())
    }

    pub fn last_error(&self) -> String {
        self.shared
            .last_error
            .lock()
            .map(|s| s.clone())
            .unwrap_or_default()
    }

    pub fn last_negotiation(&self) -> String {
        self.shared
            .last_negotiation
            .lock()
            .map(|s| s.clone())
            .unwrap_or_default()
    }

    pub fn stats(&self) -> MiPlayEngineStats {
        let (best_rtt_us, drift_ppm) = if let Ok(sync) = self.shared.clock_sync.lock() {
            (sync.best_rtt_us(), sync.drift_ppm())
        } else {
            (0, 0.0)
        };
        MiPlayEngineStats {
            state: self.shared.state.load(Ordering::Acquire) as u32,
            negotiated_encode_type: self.shared.encode_type.load(Ordering::Acquire),
            negotiated_sample_rate: self.shared.sample_rate.load(Ordering::Acquire),
            negotiated_use_v2: self.shared.use_v2.load(Ordering::Acquire),
            control_port: self.control_port,
            timer_port: self.timer_port,
            reserved: 0,
            access_units: self.shared.access_units.load(Ordering::Relaxed),
            rtp_frames: self.shared.rtp_frames.load(Ordering::Relaxed),
            wire_bytes: self.shared.wire_bytes.load(Ordering::Relaxed),
            history_count: self.shared.history_count.load(Ordering::Acquire),
            best_rtt_us,
            drift_ppm,
            receiver_latency_ms: self.shared.receiver_latency_ms.load(Ordering::Acquire),
            receiver_bitrate_bps: self.shared.receiver_bitrate_bps.load(Ordering::Acquire),
            receiver_rtp_packets: self.shared.receiver_rtp_packets.load(Ordering::Acquire),
            video_latency_reports: self.shared.video_latency_reports.load(Ordering::Acquire),
            media_encrypted: self.shared.media_encrypted.load(Ordering::Acquire),
            recommended_buffer_ms: self.shared.recommended_buffer_ms.load(Ordering::Acquire),
        }
    }

    pub fn connect_control(&mut self, receiver_addr: Ipv4Addr, control_port: u16) -> Result<(), String> {
        if self.control_port == 0 {
            return Err("engine RTSP listener must be started before connecting control".to_string());
        }
        let client = MiPlayControlClient::connect(receiver_addr, control_port)?;
        client.send_bootstrap_and_open(self.bind_addr, self.control_port)?;
        self.control_client = Some(client);
        Ok(())
    }

    pub fn connect_control_raw(&mut self, receiver_addr: Ipv4Addr, control_port: u16) -> Result<(), String> {
        let client = MiPlayControlClient::connect(receiver_addr, control_port)?;
        self.control_client = Some(client);
        Ok(())
    }

    pub fn perform_safety_handshake(
        &self,
        auth_key: &str,
        timestamp_us: u64,
        timeout: Duration,
    ) -> Result<SafetyHandshakeResult, String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .perform_safety_handshake(auth_key, timestamp_us, timeout)
    }

    pub fn get_device_info(&self, timeout: Duration) -> Result<Vec<(String, String)>, String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .get_device_info(timeout)
    }

    pub fn get_mirror_mode(&self, timeout: Duration) -> Result<u32, String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .get_mirror_mode(timeout)
    }

    pub fn add_mirror(&self, media_port: u16) -> Result<(), String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .add_mirror(self.bind_addr, media_port)
    }

    pub fn notify_count(&self) -> u64 {
        self.control_client.as_ref().map(|c| c.notify_count()).unwrap_or(0)
    }

    pub fn pause(&self) -> Result<(), String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .pause()
    }

    pub fn resume(&self) -> Result<(), String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .resume()
    }

    pub fn set_volume(&self, volume: u32) -> Result<(), String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .set_volume(volume)
    }

    pub fn set_media_info(&self, source_name: &str, volume: u32) -> Result<(), String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .send_set_media_info(source_name, volume)
    }

    pub fn send_media_metadata(
        &self,
        artist: &str,
        album: &str,
        title: &str,
        duration_ms: i32,
        source_name: &str,
        volume: u32,
    ) -> Result<(), String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .send_media_metadata(artist, album, title, duration_ms, source_name, volume)
    }

    pub fn set_timer_layout(&self, layout: TimerResponseLayout) {
        self.shared.timer_layout.store(layout as u32, Ordering::Release);
    }

    pub fn update_time_offset_us(&self, offset_us: u64) -> Result<(), String> {
        let outbound = {
            let mut slot = self
                .shared
                .rtsp_session
                .lock()
                .map_err(|_| "rtsp session lock poisoned".to_string())?;
            let rtsp = slot.as_mut().ok_or_else(|| "no active RTSP session".to_string())?;
            let t = rtsp.prepare_runtime_time_offset(offset_us);
            if !t.accepted {
                return Err(t.note);
            }
            t.outbound
        };
        for msg in outbound {
            if !write_all_locked(&self.shared, &msg) {
                return Err("failed to write runtime TIME_OFFSET".to_string());
            }
        }
        if let Ok(mut slot) = self.shared.rtsp_session.lock() {
            if let Some(rtsp) = slot.as_mut() {
                let _ = rtsp.mark_runtime_time_offset_sent();
            }
        }
        Ok(())
    }

    pub fn enable_control_safety(
        &self,
        key: [u8; AES_BLOCK_LEN],
        encrypt_iv: [u8; AES_BLOCK_LEN],
        decrypt_iv: [u8; AES_BLOCK_LEN],
    ) -> Result<(), String> {
        self.control_client
            .as_ref()
            .ok_or_else(|| "control client not connected".to_string())?
            .enable_safety_cipher(key, encrypt_iv, decrypt_iv)
    }

    pub fn set_media_encryption_enabled(&self, enabled: bool) {
        self.shared.enable_media_encryption.store(enabled, Ordering::Release);
    }

    pub fn set_aac_eld_supported(&self, enabled: bool) {
        self.shared.host_supports_aac_eld.store(enabled, Ordering::Release);
    }

    pub fn enable_audio_cipher(
        &self,
        key: [u8; AES_BLOCK_LEN],
        iv: [u8; AES_BLOCK_LEN],
    ) -> Result<(), String> {
        let mut slot = self
            .shared
            .audio_cipher
            .lock()
            .map_err(|_| "audio cipher lock poisoned".to_string())?;
        *slot = Some(AudioAccessUnitCipher::new(key, iv));
        self.shared.media_encrypted.store(1, Ordering::Release);
        Ok(())
    }

    pub fn is_paused(&self) -> bool {
        self.control_client.as_ref().map(|c| c.is_paused()).unwrap_or(false)
    }

    pub fn last_volume(&self) -> Option<u32> {
        self.control_client.as_ref().and_then(|c| c.last_volume())
    }

    pub fn stop(&mut self) {
        if let Some(mut client) = self.control_client.take() {
            client.close();
        }
        self.shared.stop.store(true, Ordering::Release);
        if let Ok(mut slot) = self.shared.stream.lock() {
            if let Some(s) = slot.take() {
                let _ = s.shutdown(std::net::Shutdown::Both);
            }
        }
        if let Some(h) = self.control_thread.take() {
            let _ = h.join();
        }
        if let Some(h) = self.timer_thread.take() {
            let _ = h.join();
        }
        self.shared.state.store(EngineState::Stopped as u8, Ordering::Release);
    }
}

impl Drop for MiPlayStreamEngine {
    fn drop(&mut self) {
        self.stop();
    }
}

fn set_last_error(shared: &SharedState, msg: &str) {
    if let Ok(mut slot) = shared.last_error.lock() {
        slot.clear();
        slot.push_str(msg);
    }
}

fn set_last_error_if_empty(shared: &SharedState, msg: &str) {
    if let Ok(mut slot) = shared.last_error.lock() {
        if slot.is_empty() {
            slot.push_str(msg);
        }
    }
}

fn write_all_locked(shared: &SharedState, bytes: &[u8]) -> bool {
    if let Ok(mut slot) = shared.stream.lock() {
        if let Some(s) = slot.as_mut() {
            return s.write_all(bytes).is_ok() && s.flush().is_ok();
        }
    }
    false
}

fn monotonic_us() -> u64 {
    use std::sync::OnceLock;
    use std::time::Instant;
    static START: OnceLock<Instant> = OnceLock::new();
    START.get_or_init(Instant::now).elapsed().as_micros() as u64
}
