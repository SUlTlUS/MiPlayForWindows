//! Legacy/HyperOS MiPlay TCP control channel (`8899`).
//! Wire framing matches `MiPlayCommandFrameCodec.cs`:
//! `'$' (0x24) + command(u16 BE) + sequence(u16 BE) + length(u32 BE) + payload`.

use std::io::{ErrorKind, Read, Write};
use std::net::{Ipv4Addr, Shutdown, SocketAddrV4, TcpStream};
use std::sync::atomic::{AtomicBool, AtomicU16, AtomicU32, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Duration;

pub const COMMAND_FRAME_MAGIC: u8 = 0x24;
pub const COMMAND_HEADER_LEN: usize = 9;
pub const MAX_PAYLOAD_LEN: usize = 4 * 1024 * 1024;
pub const DEFAULT_CONTROL_PORT: u16 = 8899;

pub const CMD_OPEN_DEVICE: u16 = 0x0000;
pub const CMD_OPEN_DEVICE_ACK: u16 = 0x0001;
pub const CMD_CLOSE_DEVICE: u16 = 0x0002;
pub const CMD_CLOSE_DEVICE_ACK: u16 = 0x0003;
pub const CMD_PAUSE: u16 = 0x0004;
pub const CMD_PAUSE_ACK: u16 = 0x0005;
pub const CMD_RESUME: u16 = 0x0006;
pub const CMD_RESUME_ACK: u16 = 0x0007;
pub const CMD_SET_VOLUME: u16 = 0x000C;
pub const CMD_SET_VOLUME_ACK: u16 = 0x000D;
pub const CMD_GET_VOLUME: u16 = 0x000E;
pub const CMD_GET_VOLUME_ACK: u16 = 0x000F;
pub const CMD_SET_MEDIA_INFO: u16 = 0x0012;
pub const CMD_SET_MEDIA_INFO_ACK: u16 = 0x0013;
pub const CMD_HEARTBEAT: u16 = 0x001A;
pub const CMD_HEARTBEAT_ACK: u16 = 0x001B;
pub const CMD_GET_DEVICE_INFO: u16 = 0x001E;
pub const CMD_GET_DEVICE_INFO_ACK: u16 = 0x001F;
pub const CMD_NATIVE_SOURCE_VERSION: u16 = 0x0036;
pub const CMD_NATIVE_SOURCE_VERSION_ACK: u16 = 0x0037;
pub const CMD_SET_PLAY_SOURCE: u16 = 0x0040;
pub const CMD_SET_PLAY_SOURCE_ACK: u16 = 0x0041;

pub const NATIVE_SOURCE_VERSION_PAYLOAD: &[u8] = b"1.0.1123012\0";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CommandFrame {
    pub command: u16,
    pub sequence: u16,
    pub payload: Vec<u8>,
}

impl CommandFrame {
    pub fn encode(command: u16, sequence: u16, payload: &[u8]) -> Result<Vec<u8>, &'static str> {
        if payload.len() > MAX_PAYLOAD_LEN {
            return Err("MiPlay command payload exceeds maximum length");
        }
        let mut frame = Vec::with_capacity(COMMAND_HEADER_LEN + payload.len());
        frame.push(COMMAND_FRAME_MAGIC);
        frame.extend_from_slice(&command.to_be_bytes());
        frame.extend_from_slice(&sequence.to_be_bytes());
        frame.extend_from_slice(&(payload.len() as u32).to_be_bytes());
        frame.extend_from_slice(payload);
        Ok(frame)
    }

    pub fn try_decode(data: &[u8]) -> Option<(Self, usize)> {
        if data.len() < COMMAND_HEADER_LEN || data[0] != COMMAND_FRAME_MAGIC {
            return None;
        }
        let command = u16::from_be_bytes([data[1], data[2]]);
        let sequence = u16::from_be_bytes([data[3], data[4]]);
        let len = u32::from_be_bytes([data[5], data[6], data[7], data[8]]) as usize;
        if len > MAX_PAYLOAD_LEN {
            return None;
        }
        let total = COMMAND_HEADER_LEN.checked_add(len)?;
        if data.len() < total {
            return None;
        }
        Some((
            Self {
                command,
                sequence,
                payload: data[COMMAND_HEADER_LEN..total].to_vec(),
            },
            total,
        ))
    }
}

pub fn encode_open_device_payload(sender_ipv4: Ipv4Addr, media_port: u16, mirror_mode: u32) -> Vec<u8> {
    format!("wfd://{}:{}?mirrorMode={}\0", sender_ipv4, media_port, mirror_mode).into_bytes()
}

pub fn encode_set_play_source_payload(ref_channel: &str, ref_function: &str, ref_content: &str) -> Vec<u8> {
    format!(
        "{{\"refChannel\":\"{}\",\"refFunction\":\"{}\",\"refContent\":\"{}\"}}",
        json_escape(ref_channel),
        json_escape(ref_function),
        json_escape(ref_content),
    )
    .into_bytes()
}

pub fn encode_set_volume_payload(volume: u32) -> Result<[u8; 4], &'static str> {
    if volume > 100 {
        return Err("volume must be in 0..=100");
    }
    Ok(volume.to_be_bytes())
}

/// Exact 11-field JSON payload for legacy `Cmd_SetMediaInfo` (`0x0012`),
/// matching `MiPlaySetMediaInfoPayloadCodec.cs`.
pub fn encode_set_media_info_payload(
    artist: &str,
    album: &str,
    title: &str,
    duration_ms: i32,
    source_name: &str,
    volume: u32,
) -> Vec<u8> {
    let clamped_vol = volume.min(100);
    format!(
        "{{\"mArtist\":\"{}\",\"mAlbum\":\"{}\",\"mTitle\":\"{}\",\"mDuration\":{},\"id\":\"\",\"mCoverUrl\":\"\",\"status\":0,\"volume\":{},\"mArt\":\"\",\"mSourceName\":\"{}\",\"mDeviceState\":2}}",
        json_escape(artist),
        json_escape(album),
        json_escape(title),
        duration_ms,
        clamped_vol,
        json_escape(source_name),
    )
    .into_bytes()
}

fn json_escape(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for ch in s.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c => out.push(c),
        }
    }
    out
}

struct ControlShared {
    stop: AtomicBool,
    paused: AtomicBool,
    has_volume: AtomicBool,
    last_volume: AtomicU32,
    next_seq: AtomicU16,
    stream: Mutex<Option<TcpStream>>,
}

impl ControlShared {
    fn send_command(&self, command: u16, payload: &[u8]) -> Result<u16, String> {
        let seq = self.next_seq.fetch_add(1, Ordering::Relaxed);
        let frame = CommandFrame::encode(command, seq, payload).map_err(|e| e.to_string())?;
        let mut slot = self.stream.lock().map_err(|_| "control stream lock poisoned".to_string())?;
        let stream = slot.as_mut().ok_or_else(|| "control channel is closed".to_string())?;
        stream.write_all(&frame).map_err(|e| format!("control write failed: {}", e))?;
        stream.flush().map_err(|e| format!("control flush failed: {}", e))?;
        Ok(seq)
    }
}

pub struct MiPlayControlClient {
    shared: Arc<ControlShared>,
    reader_thread: Option<JoinHandle<()>>,
    heartbeat_thread: Option<JoinHandle<()>>,
}

impl MiPlayControlClient {
    pub fn connect(receiver_addr: Ipv4Addr, control_port: u16) -> Result<Self, String> {
        let addr = SocketAddrV4::new(receiver_addr, control_port);
        let stream = TcpStream::connect_timeout(&addr.into(), Duration::from_secs(5))
            .map_err(|e| format!("failed to connect MiPlay control {}: {}", addr, e))?;
        let _ = stream.set_nodelay(true);
        let _ = stream.set_read_timeout(Some(Duration::from_millis(100)));
        let _ = stream.set_write_timeout(Some(Duration::from_secs(5)));

        let mut reader = stream.try_clone().map_err(|e| format!("control clone failed: {}", e))?;
        let shared = Arc::new(ControlShared {
            stop: AtomicBool::new(false),
            paused: AtomicBool::new(false),
            has_volume: AtomicBool::new(false),
            last_volume: AtomicU32::new(0),
            next_seq: AtomicU16::new(1),
            stream: Mutex::new(Some(stream)),
        });

        let shared_rx = Arc::clone(&shared);
        let reader_thread = thread::spawn(move || {
            let mut rx_buf = Vec::with_capacity(2048);
            let mut tmp = [0u8; 1024];
            while !shared_rx.stop.load(Ordering::Acquire) {
                match reader.read(&mut tmp) {
                    Ok(0) => break,
                    Ok(n) => {
                        rx_buf.extend_from_slice(&tmp[..n]);
                        while let Some((frame, consumed)) = CommandFrame::try_decode(&rx_buf) {
                            rx_buf.drain(..consumed);
                            match frame.command {
                                CMD_PAUSE_ACK => {
                                    shared_rx.paused.store(true, Ordering::Release);
                                }
                                CMD_RESUME_ACK => {
                                    shared_rx.paused.store(false, Ordering::Release);
                                }
                                CMD_SET_VOLUME_ACK => {
                                    if frame.payload.len() == 4 {
                                        let vol = u32::from_be_bytes([
                                            frame.payload[0],
                                            frame.payload[1],
                                            frame.payload[2],
                                            frame.payload[3],
                                        ]);
                                        if vol <= 100 {
                                            shared_rx.last_volume.store(vol, Ordering::Release);
                                            shared_rx.has_volume.store(true, Ordering::Release);
                                        }
                                    }
                                }
                                CMD_GET_VOLUME_ACK => {
                                    if frame.payload.len() >= 4 {
                                        let slice = &frame.payload[frame.payload.len() - 4..];
                                        let vol = u32::from_be_bytes([
                                            slice[0], slice[1], slice[2], slice[3],
                                        ]);
                                        if vol <= 100 {
                                            shared_rx.last_volume.store(vol, Ordering::Release);
                                            shared_rx.has_volume.store(true, Ordering::Release);
                                        }
                                    }
                                }
                                _ => {}
                            }
                        }
                    }
                    Err(ref e) if e.kind() == ErrorKind::WouldBlock || e.kind() == ErrorKind::TimedOut => {}
                    Err(_) => break,
                }
            }
        });

        let shared_hb = Arc::clone(&shared);
        let heartbeat_thread = thread::spawn(move || {
            let mut ticks = 0u32;
            while !shared_hb.stop.load(Ordering::Acquire) {
                thread::sleep(Duration::from_millis(100));
                ticks += 1;
                if ticks >= 50 {
                    ticks = 0;
                    if shared_hb.send_command(CMD_HEARTBEAT, &[]).is_err() {
                        break;
                    }
                }
            }
        });

        Ok(Self {
            shared,
            reader_thread: Some(reader_thread),
            heartbeat_thread: Some(heartbeat_thread),
        })
    }

    pub fn send_bootstrap_and_open(&self, sender_ipv4: Ipv4Addr, rtsp_port: u16) -> Result<(), String> {
        self.shared.send_command(CMD_NATIVE_SOURCE_VERSION, NATIVE_SOURCE_VERSION_PAYLOAD)?;
        let play_source = encode_set_play_source_payload("dlnacast", "", "");
        self.shared.send_command(CMD_SET_PLAY_SOURCE, &play_source)?;
        self.send_set_media_info("Windows System Audio", 24)?;
        let open = encode_open_device_payload(sender_ipv4, rtsp_port, 1);
        self.shared.send_command(CMD_OPEN_DEVICE, &open)?;
        Ok(())
    }

    pub fn send_set_media_info(&self, source_name: &str, volume: u32) -> Result<(), String> {
        let payload = encode_set_media_info_payload("Windows", "", "System Audio", 0, source_name, volume);
        self.shared.send_command(CMD_SET_MEDIA_INFO, &payload)?;
        Ok(())
    }

    pub fn pause(&self) -> Result<(), String> {
        self.shared.send_command(CMD_PAUSE, &[])?;
        self.shared.paused.store(true, Ordering::Release);
        Ok(())
    }

    pub fn resume(&self) -> Result<(), String> {
        self.shared.send_command(CMD_RESUME, &[])?;
        self.shared.paused.store(false, Ordering::Release);
        Ok(())
    }

    pub fn set_volume(&self, volume: u32) -> Result<(), String> {
        let payload = encode_set_volume_payload(volume).map_err(|e| e.to_string())?;
        self.shared.send_command(CMD_SET_VOLUME, &payload)?;
        self.shared.last_volume.store(volume, Ordering::Release);
        self.shared.has_volume.store(true, Ordering::Release);
        Ok(())
    }

    pub fn is_paused(&self) -> bool {
        self.shared.paused.load(Ordering::Acquire)
    }

    pub fn last_volume(&self) -> Option<u32> {
        if self.shared.has_volume.load(Ordering::Acquire) {
            Some(self.shared.last_volume.load(Ordering::Acquire))
        } else {
            None
        }
    }

    pub fn close(&mut self) {
        if self.shared.stop.swap(true, Ordering::AcqRel) {
            return;
        }
        let _ = self.shared.send_command(CMD_CLOSE_DEVICE, &[]);
        if let Ok(mut slot) = self.shared.stream.lock() {
            if let Some(s) = slot.take() {
                let _ = s.shutdown(Shutdown::Both);
            }
        }
        if let Some(h) = self.reader_thread.take() {
            let _ = h.join();
        }
        if let Some(h) = self.heartbeat_thread.take() {
            let _ = h.join();
        }
    }
}

impl Drop for MiPlayControlClient {
    fn drop(&mut self) {
        self.close();
    }
}
