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
use crate::clock_sync::{ClockSync, TimerSample};
use crate::control::MiPlayControlClient;
use crate::history::{AudioHistoryBuffer, HistoryPacket};
use crate::mpeg_ts::{MpegTsAudioMuxer, RtpTcpPacketizer};
use crate::rtsp::{RtspMessage, RtspPhase, WfdSourceRtspSession};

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
    stream: Mutex<Option<TcpStream>>,
    muxer: Mutex<MpegTsAudioMuxer>,
    packetizer: Mutex<RtpTcpPacketizer>,
    history: Mutex<AudioHistoryBuffer>,
    clock_sync: Mutex<ClockSync>,
    pcr_counter: AtomicU64,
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
                stream: Mutex::new(None),
                muxer: Mutex::new(MpegTsAudioMuxer::new()),
                packetizer: Mutex::new(RtpTcpPacketizer::new(1, 0x1234_5678)),
                history: Mutex::new(AudioHistoryBuffer::default()),
                clock_sync: Mutex::new(ClockSync::new(32, 3)),
                pcr_counter: AtomicU64::new(0),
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
                    if len >= 8 {
                        let t1 = i64::from_be_bytes(buf[0..8].try_into().unwrap());
                        let now_us = monotonic_us() as i64;
                        let mut resp = [0u8; 24];
                        resp[0..8].copy_from_slice(&t1.to_be_bytes());
                        resp[8..16].copy_from_slice(&now_us.to_be_bytes());
                        resp[16..24].copy_from_slice(&now_us.to_be_bytes());
                        let _ = timer_socket.send_to(&resp, peer);
                        if let Ok(mut sync) = shared_timer.clock_sync.lock() {
                            sync.add_sample(TimerSample {
                                t1_send_us: t1,
                                t2_server_recv_us: now_us,
                                t3_server_send_us: now_us,
                                t4_client_recv_us: now_us + 50,
                            });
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
            let mut rtsp = WfdSourceRtspSession::new(
                bind_addr,
                timer_port,
                session_id,
                advertise_v2,
                preference,
                true,
            );
            let start = rtsp.start();
            for msg in start.outbound {
                if !write_all_locked(&shared_ctrl, &msg) {
                    shared_ctrl.state.store(EngineState::Error as u8, Ordering::Release);
                    return;
                }
            }

            let mut rx_buf = Vec::with_capacity(4096);
            let mut tmp = [0u8; 2048];
            while !shared_ctrl.stop.load(Ordering::Acquire) {
                match reader.read(&mut tmp) {
                    Ok(0) => break,
                    Ok(n) => {
                        rx_buf.extend_from_slice(&tmp[..n]);
                        while let Some((msg, consumed)) = RtspMessage::try_decode(&rx_buf) {
                            rx_buf.drain(..consumed);
                            let t = rtsp.process_inbound(&msg, initial_offset);
                            for out in t.outbound {
                                if !write_all_locked(&shared_ctrl, &out) {
                                    shared_ctrl.state.store(EngineState::Error as u8, Ordering::Release);
                                    return;
                                }
                            }
                            if !t.accepted || t.phase == RtspPhase::Stopped {
                                shared_ctrl.state.store(EngineState::Error as u8, Ordering::Release);
                                return;
                            }
                            if t.ready {
                                let neg = rtsp.negotiated_audio_format();
                                shared_ctrl.encode_type.store(neg.encode_type as u32, Ordering::Release);
                                shared_ctrl.sample_rate.store(neg.sample_rate, Ordering::Release);
                                shared_ctrl.use_v2.store(if neg.use_v2_header { 1 } else { 0 }, Ordering::Release);
                                shared_ctrl.state.store(EngineState::Streaming as u8, Ordering::Release);
                            }
                        }
                    }
                    Err(ref e) if e.kind() == ErrorKind::WouldBlock || e.kind() == ErrorKind::TimedOut => {}
                    Err(_) => break,
                }
            }
            if !shared_ctrl.stop.load(Ordering::Acquire) {
                shared_ctrl.state.store(EngineState::Stopped as u8, Ordering::Release);
            }
        }));

        Ok(())
    }

    pub fn push_adts(&self, adts: &[u8], pts_us: u64) -> Result<(), &'static str> {
        if self.shared.state.load(Ordering::Acquire) != EngineState::Streaming as u8 {
            return Err("engine not streaming");
        }
        let pts_90khz = (pts_us.saturating_mul(9)) / 100;
        let include_pcr = self.shared.pcr_counter.fetch_add(1, Ordering::Relaxed) % 5 == 0;
        let ts = {
            let mut muxer = self.shared.muxer.lock().map_err(|_| "muxer poisoned")?;
            muxer.mux_adts_access_unit(adts, pts_90khz, if include_pcr { Some(pts_90khz) } else { None }, 0)?
        };
        if let Ok(mut history) = self.shared.history.lock() {
            history.append(HistoryPacket { bytes: adts.to_vec(), pts_us, is_lpcm: false });
            self.shared.history_count.store(history.len() as u64, Ordering::Release);
        }
        self.send_ts(&ts, pts_90khz as u32)
    }

    pub fn push_pcm16(&self, pcm16_le: &[u8], sample_rate: u32, pts_us: u64) -> Result<(), &'static str> {
        if self.shared.state.load(Ordering::Acquire) != EngineState::Streaming as u8 {
            return Err("engine not streaming");
        }
        let pts_90khz = (pts_us.saturating_mul(9)) / 100;
        let include_pcr = self.shared.pcr_counter.fetch_add(1, Ordering::Relaxed) % 5 == 0;
        let ts = {
            let mut muxer = self.shared.muxer.lock().map_err(|_| "muxer poisoned")?;
            muxer.mux_lpcm_access_unit(pcm16_le, sample_rate, pts_90khz, if include_pcr { Some(pts_90khz) } else { None }, 0)?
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
        let mut total_bytes = 0u64;
        let frame_count = frames.len() as u64;
        {
            let mut slot = self.shared.stream.lock().map_err(|_| "stream poisoned")?;
            let stream = slot.as_mut().ok_or("no active stream")?;
            for frame in &frames {
                stream.write_all(frame).map_err(|_| "write failed")?;
                total_bytes += frame.len() as u64;
            }
            let _ = stream.flush();
        }
        self.shared.access_units.fetch_add(1, Ordering::Relaxed);
        self.shared.rtp_frames.fetch_add(frame_count, Ordering::Relaxed);
        self.shared.wire_bytes.fetch_add(total_bytes, Ordering::Relaxed);
        Ok(())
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
