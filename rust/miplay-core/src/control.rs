//! Legacy/HyperOS MiPlay TCP control channel (`8899`).
//! Wire framing matches `MiPlayCommandFrameCodec.cs`:
//! `'$' (0x24) + command(u16 BE) + sequence(u16 BE) + length(u32 BE) + payload`.

use std::collections::{HashSet, VecDeque};
use std::io::{ErrorKind, Read, Write};
use std::net::{Ipv4Addr, Shutdown, SocketAddrV4, TcpStream};
use std::sync::atomic::{AtomicBool, AtomicU16, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use crate::safety::{
    md5_hex_lower, select_derived_aes_material, SafetyAuthAck, SafetyAuthChallenge,
    SafetyDataSessionCipher, SafetyEnvelope, SafetyHashAlgorithm, SafetyInfoAck, SafetyInfoOffer,
    AES_BLOCK_LEN, SAFETY_VALUE_TYPE,
};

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
pub const CMD_GET_POSITION: u16 = 0x0010;
pub const CMD_GET_POSITION_ACK: u16 = 0x0011;
pub const CMD_SET_MEDIA_INFO: u16 = 0x0012;
pub const CMD_SET_MEDIA_INFO_ACK: u16 = 0x0013;
pub const CMD_GET_MEDIA_INFO: u16 = 0x0014;
pub const CMD_GET_MEDIA_INFO_ACK: u16 = 0x0015;
pub const CMD_HEARTBEAT: u16 = 0x001A;
pub const CMD_HEARTBEAT_ACK: u16 = 0x001B;
pub const CMD_GET_STATE: u16 = 0x001C;
pub const CMD_GET_STATE_ACK: u16 = 0x001D;
pub const CMD_GET_DEVICE_INFO: u16 = 0x001E;
pub const CMD_GET_DEVICE_INFO_ACK: u16 = 0x001F;
pub const CMD_NOTIFY: u16 = 0x0022;
pub const CMD_LEGACY_SAFETY_CHALLENGE: u16 = 0x0028;
pub const CMD_LEGACY_SAFETY_ACK: u16 = 0x0029;
pub const CMD_ADD_MIRROR: u16 = 0x002E;
pub const CMD_ADD_MIRROR_ACK: u16 = 0x002F;
pub const CMD_GET_MIRROR_MODE: u16 = 0x0034;
pub const CMD_GET_MIRROR_MODE_ACK: u16 = 0x0035;
pub const CMD_NATIVE_SOURCE_VERSION: u16 = 0x0036;
pub const CMD_NATIVE_SOURCE_VERSION_ACK: u16 = 0x0037;
pub const CMD_SET_PLAY_SOURCE: u16 = 0x0040;
pub const CMD_SET_PLAY_SOURCE_ACK: u16 = 0x0041;
pub const CMD_SET_LOCAL_DEVICE_INFO: u16 = 0x0058;
pub const CMD_SET_LOCAL_DEVICE_INFO_ACK: u16 = 0x0059;
pub const CMD_SAFETY_INFO: u16 = 0x1400;
pub const CMD_SAFETY_INFO_ACK: u16 = 0x1401;
pub const CMD_SAFETY_AUTH: u16 = 0x1402;
pub const CMD_SAFETY_AUTH_ACK: u16 = 0x1403;

pub const NATIVE_SOURCE_VERSION_PAYLOAD: &[u8] = b"1.0.1123012\0";
pub const NATIVE_SOURCE_VERSION_18_0_0_3_PAYLOAD: &[u8] = b"3.1.6030516\0";

pub const DEFAULT_MEDIA_ARTIST: &str = "MiPlay";
pub const DEFAULT_MEDIA_TITLE: &str = "System Audio";
pub const DEFAULT_SOURCE_NAME: &str = "MiPlay Audio";

#[inline]
pub fn is_clear_handshake_command(command: u16) -> bool {
    matches!(
        command,
        CMD_NOTIFY
            | CMD_LEGACY_SAFETY_CHALLENGE
            | CMD_LEGACY_SAFETY_ACK
            | CMD_NATIVE_SOURCE_VERSION
            | CMD_NATIVE_SOURCE_VERSION_ACK
            | CMD_SAFETY_INFO
            | CMD_SAFETY_INFO_ACK
            | CMD_SAFETY_AUTH
            | CMD_SAFETY_AUTH_ACK
    )
}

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

pub const DEVICE_INFO_HEADER_LEN: usize = 3;
pub const DEVICE_INFO_STRING_VALUE_TYPE: u8 = 0x0C;
pub const DEVICE_INFO_MAX_BODY_LEN: usize = 0x00FF_FFFF;

/// Encodes the legacy/post-auth `0x001F` device-info string map:
/// `bodyLen(3 BE) + repeated [keyLen(1) + printable ASCII key + 0x0C + valLen(2 BE) + UTF-8 value]`.
pub fn encode_device_info_map(fields: &[(&str, &str)]) -> Result<Vec<u8>, &'static str> {
    if fields.is_empty() {
        return Err("at least one device-info field is required");
    }
    let mut seen = HashSet::new();
    let mut body = Vec::new();
    for &(name, value) in fields {
        let nb = name.as_bytes();
        if nb.is_empty() || nb.len() > u8::MAX as usize || nb.iter().any(|&b| !(0x21..=0x7E).contains(&b)) {
            return Err("device-info field name must be 1..=255 printable ASCII bytes");
        }
        if !seen.insert(name) {
            return Err("duplicate device-info field name");
        }
        let vb = value.as_bytes();
        if vb.len() > u16::MAX as usize {
            return Err("device-info field value exceeds u16 length");
        }
        body.push(nb.len() as u8);
        body.extend_from_slice(nb);
        body.push(DEVICE_INFO_STRING_VALUE_TYPE);
        body.extend_from_slice(&(vb.len() as u16).to_be_bytes());
        body.extend_from_slice(vb);
    }
    if body.len() > DEVICE_INFO_MAX_BODY_LEN {
        return Err("device-info body exceeds 24-bit length");
    }
    let mut out = Vec::with_capacity(DEVICE_INFO_HEADER_LEN + body.len());
    out.push(((body.len() >> 16) & 0xFF) as u8);
    out.push(((body.len() >> 8) & 0xFF) as u8);
    out.push((body.len() & 0xFF) as u8);
    out.extend_from_slice(&body);
    Ok(out)
}

pub fn try_decode_device_info_map(payload: &[u8]) -> Option<(Vec<(String, String)>, usize)> {
    if payload.len() < DEVICE_INFO_HEADER_LEN {
        return None;
    }
    let body_len = ((payload[0] as usize) << 16) | ((payload[1] as usize) << 8) | (payload[2] as usize);
    let total = DEVICE_INFO_HEADER_LEN.checked_add(body_len)?;
    if payload.len() < total {
        return None;
    }
    let body = &payload[DEVICE_INFO_HEADER_LEN..total];
    let mut fields = Vec::new();
    let mut offset = 0usize;
    while offset < body.len() {
        let key_len = *body.get(offset)? as usize;
        offset += 1;
        if key_len == 0 || offset + key_len + 3 > body.len() {
            return None;
        }
        let key_bytes = &body[offset..offset + key_len];
        if key_bytes.iter().any(|&b| b > 0x7F) {
            return None;
        }
        let key = std::str::from_utf8(key_bytes).ok()?.to_string();
        offset += key_len;
        if body[offset] != DEVICE_INFO_STRING_VALUE_TYPE {
            return None;
        }
        offset += 1;
        let val_len = u16::from_be_bytes([body[offset], body[offset + 1]]) as usize;
        offset += 2;
        if offset + val_len > body.len() {
            return None;
        }
        let val = std::str::from_utf8(&body[offset..offset + val_len]).ok()?.to_string();
        offset += val_len;
        fields.push((key, val));
    }
    Some((fields, total))
}

pub fn device_info_to_json(fields: &[(String, String)]) -> String {
    let mut out = String::from("{");
    for (i, (k, v)) in fields.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push('"');
        out.push_str(&json_escape(k));
        out.push_str("\":\"");
        out.push_str(&json_escape(v));
        out.push('"');
    }
    out.push('}');
    out
}

pub fn encode_add_mirror_payload(sender_ipv4: Ipv4Addr, media_port: u16) -> Vec<u8> {
    format!("{}:{}&from:{}&islocal:1", sender_ipv4, media_port, sender_ipv4).into_bytes()
}

pub fn encode_bt_mac_md5_hex(bluetooth_mac: &str) -> String {
    if bluetooth_mac.is_empty() {
        return String::new();
    }
    let normalized: String = bluetooth_mac.chars().filter(|&c| c != ':').collect();
    let hex = md5_hex_lower(normalized.as_bytes());
    String::from_utf8(hex.to_vec()).unwrap()
}

pub fn encode_local_source_name_json(
    source_name: &str,
    bt_mac_hash: &str,
    can_alone_play_ctrl: &str,
    include_control_fields: bool,
) -> Result<Vec<u8>, &'static str> {
    if source_name.is_empty() {
        return Err("source_name must not be empty");
    }
    let mut s = format!(
        "{{\"sourceName\":\"{}\",\"mSourceBtMac\":\"{}\"",
        json_escape(source_name),
        json_escape(bt_mac_hash)
    );
    if include_control_fields {
        s.push_str(&format!(
            ",\"canAlonePlayCtrl\":\"{}\",\"canHeadsetCtrl\":\"1\"",
            json_escape(can_alone_play_ctrl)
        ));
    }
    s.push('}');
    Ok(s.into_bytes())
}

pub fn encode_can_alone_play_ctrl_json(value: &str) -> Vec<u8> {
    format!("{{\"canAlonePlayCtrl\":\"{}\"}}", json_escape(value)).into_bytes()
}

pub fn encode_alone_play_capacity_json(value: &str) -> Vec<u8> {
    format!("{{\"alonePlayCapacity\":\"{}\"}}", json_escape(value)).into_bytes()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SafetyHandshakeResult {
    pub algorithm: SafetyHashAlgorithm,
    pub aes_key_type: u32,
    pub aes_iv_type: u32,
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

const MAX_INBOX_FRAMES: usize = 64;

fn is_queued_response_command(command: u16) -> bool {
    matches!(
        command,
        CMD_NATIVE_SOURCE_VERSION_ACK
            | CMD_LEGACY_SAFETY_ACK
            | CMD_SAFETY_INFO_ACK
            | CMD_SAFETY_AUTH
            | CMD_SAFETY_AUTH_ACK
            | CMD_GET_DEVICE_INFO_ACK
            | CMD_GET_MIRROR_MODE_ACK
            | CMD_GET_STATE_ACK
            | CMD_SET_LOCAL_DEVICE_INFO_ACK
            | CMD_ADD_MIRROR_ACK
    )
}

struct ControlShared {
    stop: AtomicBool,
    paused: AtomicBool,
    has_volume: AtomicBool,
    last_volume: AtomicU32,
    notify_count: AtomicU64,
    next_seq: AtomicU16,
    stream: Mutex<Option<TcpStream>>,
    safety_cipher: Mutex<Option<SafetyDataSessionCipher>>,
    inbox: Mutex<VecDeque<CommandFrame>>,
    inbox_cv: Condvar,
}

impl ControlShared {
    fn send_command(&self, command: u16, payload: &[u8]) -> Result<u16, String> {
        let seq = self.next_seq.fetch_add(1, Ordering::Relaxed);
        // Lock `stream` BEFORE `safety_cipher` so wire transmission order always
        // matches the rolling AES-128-CBC encrypt IV chain.
        let mut slot = self.stream.lock().map_err(|_| "control stream lock poisoned".to_string())?;
        let stream = slot.as_mut().ok_or_else(|| "control channel is closed".to_string())?;
        let encrypted_payload = if is_clear_handshake_command(command) {
            None
        } else {
            let mut cipher_slot = self
                .safety_cipher
                .lock()
                .map_err(|_| "safety cipher lock poisoned".to_string())?;
            cipher_slot.as_mut().map(|c| c.encrypt_v1(payload))
        };
        let wire_payload = encrypted_payload.as_deref().unwrap_or(payload);
        let frame = CommandFrame::encode(command, seq, wire_payload).map_err(|e| e.to_string())?;
        stream.write_all(&frame).map_err(|e| format!("control write failed: {}", e))?;
        stream.flush().map_err(|e| format!("control flush failed: {}", e))?;
        Ok(seq)
    }

    fn wait_for_frame(
        &self,
        expected_cmd: u16,
        expected_seq: Option<u16>,
        timeout: Duration,
    ) -> Result<CommandFrame, String> {
        let deadline = Instant::now() + timeout;
        let mut guard = self.inbox.lock().map_err(|_| "control inbox lock poisoned".to_string())?;
        loop {
            if let Some(pos) = guard.iter().position(|f| {
                f.command == expected_cmd && expected_seq.map_or(true, |s| f.sequence == s)
            }) {
                return Ok(guard.remove(pos).unwrap());
            }
            if self.stop.load(Ordering::Acquire) {
                return Err("control channel closed while waiting for response".to_string());
            }
            let now = Instant::now();
            if now >= deadline {
                return Err(format!("timed out waiting for MiPlay command 0x{:04X}", expected_cmd));
            }
            let remaining = deadline - now;
            let (next_guard, _) = self
                .inbox_cv
                .wait_timeout(guard, remaining)
                .map_err(|_| "control inbox wait failed".to_string())?;
            guard = next_guard;
        }
    }

    fn try_take_frame(&self, expected_cmd: u16) -> Option<CommandFrame> {
        let mut guard = self.inbox.lock().ok()?;
        let pos = guard.iter().position(|f| f.command == expected_cmd)?;
        guard.remove(pos)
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
            notify_count: AtomicU64::new(0),
            next_seq: AtomicU16::new(1),
            stream: Mutex::new(Some(stream)),
            safety_cipher: Mutex::new(None),
            inbox: Mutex::new(VecDeque::with_capacity(16)),
            inbox_cv: Condvar::new(),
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
                        while let Some((mut frame, consumed)) = CommandFrame::try_decode(&rx_buf) {
                            rx_buf.drain(..consumed);
                            if !is_clear_handshake_command(frame.command) {
                                if let Ok(mut cipher_slot) = shared_rx.safety_cipher.lock() {
                                    if let Some(cipher) = cipher_slot.as_mut() {
                                        if let Ok(plain) = cipher.decrypt_v1(&frame.payload) {
                                            frame.payload = plain;
                                        }
                                    }
                                }
                            }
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
                                CMD_NOTIFY => {
                                    shared_rx.notify_count.fetch_add(1, Ordering::Relaxed);
                                }
                                _ => {}
                            }
                            if is_queued_response_command(frame.command) {
                                if let Ok(mut inbox) = shared_rx.inbox.lock() {
                                    if inbox.len() >= MAX_INBOX_FRAMES {
                                        inbox.pop_front();
                                    }
                                    inbox.push_back(frame);
                                    shared_rx.inbox_cv.notify_all();
                                }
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
        self.send_set_media_info(DEFAULT_SOURCE_NAME, 24)?;
        let open = encode_open_device_payload(sender_ipv4, rtsp_port, 1);
        self.shared.send_command(CMD_OPEN_DEVICE, &open)?;
        Ok(())
    }

    pub fn send_set_media_info(&self, source_name: &str, volume: u32) -> Result<(), String> {
        self.send_media_metadata(DEFAULT_MEDIA_ARTIST, "", DEFAULT_MEDIA_TITLE, 0, source_name, volume)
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
        let payload = encode_set_media_info_payload(artist, album, title, duration_ms, source_name, volume);
        self.shared.send_command(CMD_SET_MEDIA_INFO, &payload)?;
        Ok(())
    }

    pub fn enable_safety_cipher(
        &self,
        key: [u8; AES_BLOCK_LEN],
        encrypt_iv: [u8; AES_BLOCK_LEN],
        decrypt_iv: [u8; AES_BLOCK_LEN],
    ) -> Result<(), String> {
        let mut slot = self
            .shared
            .safety_cipher
            .lock()
            .map_err(|_| "safety cipher lock poisoned".to_string())?;
        *slot = Some(SafetyDataSessionCipher::new(key, encrypt_iv, decrypt_iv));
        Ok(())
    }

    pub fn disable_safety_cipher(&self) -> Result<(), String> {
        let mut slot = self
            .shared
            .safety_cipher
            .lock()
            .map_err(|_| "safety cipher lock poisoned".to_string())?;
        *slot = None;
        Ok(())
    }

    pub fn send_raw_command(&self, command: u16, payload: &[u8]) -> Result<u16, String> {
        self.shared.send_command(command, payload)
    }

    pub fn notify_count(&self) -> u64 {
        self.shared.notify_count.load(Ordering::Relaxed)
    }

    /// Executes the modern MiPlay Safety handshake:
    /// `0x0036 (3.1.6030516)` -> `0x1400/0x1401 SafetyInfo` -> `0x1402/0x1403 SafetyAuth`
    /// -> verifies peer HMAC -> enables rolling `SafetyData v1` AES-128-CBC cipher.
    pub fn perform_safety_handshake(
        &self,
        auth_key: &str,
        timestamp_us: u64,
        timeout: Duration,
    ) -> Result<SafetyHandshakeResult, String> {
        if auth_key.len() != 16 && auth_key.len() != 32 {
            return Err("auth_key must be 16 or 32 ASCII bytes".to_string());
        }

        // 1. NativeSourceVersion (18.0.0.3)
        let ver_seq = self
            .shared
            .send_command(CMD_NATIVE_SOURCE_VERSION, NATIVE_SOURCE_VERSION_18_0_0_3_PAYLOAD)?;
        let _ = self
            .shared
            .wait_for_frame(CMD_NATIVE_SOURCE_VERSION_ACK, Some(ver_seq), timeout)?;

        // 2. SafetyInfo offer (0x1400) -> ack (0x1401)
        let offer_json = SafetyInfoOffer::NATIVE_18_0_0_3.encode_json();
        let offer_env = SafetyEnvelope::encode(false, SAFETY_VALUE_TYPE, &offer_json)
            .map_err(|e| e.to_string())?;
        let info_seq = self.shared.send_command(CMD_SAFETY_INFO, &offer_env)?;
        let info_ack_frame = self
            .shared
            .wait_for_frame(CMD_SAFETY_INFO_ACK, Some(info_seq), timeout)?;
        let (info_env, consumed) = SafetyEnvelope::try_decode(&info_ack_frame.payload)
            .ok_or_else(|| "invalid SafetyInfoAck OPack envelope".to_string())?;
        if consumed != info_ack_frame.payload.len() || !info_env.is_ack {
            return Err("unexpected SafetyInfoAck envelope framing".to_string());
        }
        let info_ack = SafetyInfoAck::try_decode_json(&info_env.payload)
            .ok_or_else(|| "invalid SafetyInfoAck JSON payload".to_string())?;
        if info_ack.result != "0" {
            return Err(format!("receiver rejected SafetyInfo with result {}", info_ack.result));
        }

        let alg = info_ack
            .selection
            .auth_algorithm_type
            .and_then(SafetyHashAlgorithm::from_u32)
            .unwrap_or(SafetyHashAlgorithm::Sha256);
        let aes_key_type = info_ack.selection.aes_key_type.unwrap_or(1);
        let aes_iv_type = info_ack.selection.aes_iv_type.unwrap_or(2);

        // 3. SafetyAuth challenge (0x1402) -> ack (0x1403)
        let challenge = SafetyAuthChallenge::create(timestamp_us);
        let ch_json = challenge.encode_json().map_err(|e| e.to_string())?;
        let ch_env = SafetyEnvelope::encode(false, SAFETY_VALUE_TYPE, &ch_json)
            .map_err(|e| e.to_string())?;
        let auth_seq = self.shared.send_command(CMD_SAFETY_AUTH, &ch_env)?;
        let auth_ack_frame = self
            .shared
            .wait_for_frame(CMD_SAFETY_AUTH_ACK, Some(auth_seq), timeout)?;
        let (auth_env, auth_consumed) = SafetyEnvelope::try_decode(&auth_ack_frame.payload)
            .ok_or_else(|| "invalid SafetyAuthAck OPack envelope".to_string())?;
        if auth_consumed != auth_ack_frame.payload.len() || !auth_env.is_ack {
            return Err("unexpected SafetyAuthAck envelope framing".to_string());
        }
        let auth_ack = SafetyAuthAck::try_decode_json(&auth_env.payload)
            .ok_or_else(|| "invalid SafetyAuthAck JSON payload".to_string())?;
        if !auth_ack.verify(&challenge.auth_message, auth_key, alg) {
            return Err("SafetyAuthAck HMAC verification failed".to_string());
        }

        // Answer interleaved peer SafetyAuth challenge if one arrived.
        if let Some(peer_ch_frame) = self.shared.try_take_frame(CMD_SAFETY_AUTH) {
            if let Some((peer_env, peer_len)) = SafetyEnvelope::try_decode(&peer_ch_frame.payload) {
                if peer_len == peer_ch_frame.payload.len() && !peer_env.is_ack {
                    if let Some(peer_ch) = SafetyAuthChallenge::try_decode_json(&peer_env.payload) {
                        let reply = SafetyAuthAck::create(&peer_ch.auth_message, auth_key, alg);
                        if let Ok(reply_json) = reply.encode_json() {
                            if let Ok(reply_env) =
                                SafetyEnvelope::encode(true, SAFETY_VALUE_TYPE, &reply_json)
                            {
                                let _ = self.shared.send_command(CMD_SAFETY_AUTH_ACK, &reply_env);
                            }
                        }
                    }
                }
            }
        }

        // 4. Derive AES-128-CBC key and IV and activate SafetyData v1.
        let (key_slice, iv_slice) = if auth_key.len() == 16 {
            if aes_key_type != 1 || aes_iv_type != 1 {
                return Err("16-byte auth_key requires aes_key_type=1 and aes_iv_type=1".to_string());
            }
            (auth_key, auth_key)
        } else {
            let k = select_derived_aes_material(auth_key, aes_key_type).map_err(|e| e.to_string())?;
            let v = select_derived_aes_material(auth_key, aes_iv_type).map_err(|e| e.to_string())?;
            (k, v)
        };
        let key: [u8; AES_BLOCK_LEN] = key_slice
            .as_bytes()
            .try_into()
            .map_err(|_| "derived AES key must be 16 bytes".to_string())?;
        let iv: [u8; AES_BLOCK_LEN] = iv_slice
            .as_bytes()
            .try_into()
            .map_err(|_| "derived AES IV must be 16 bytes".to_string())?;
        self.enable_safety_cipher(key, iv, iv)?;

        Ok(SafetyHandshakeResult {
            algorithm: alg,
            aes_key_type,
            aes_iv_type,
        })
    }

    pub fn get_device_info(&self, timeout: Duration) -> Result<Vec<(String, String)>, String> {
        let seq = self.shared.send_command(CMD_GET_DEVICE_INFO, &[])?;
        let ack = self
            .shared
            .wait_for_frame(CMD_GET_DEVICE_INFO_ACK, Some(seq), timeout)?;
        let (fields, consumed) = try_decode_device_info_map(&ack.payload)
            .ok_or_else(|| "invalid GetDeviceInfoAck payload".to_string())?;
        if consumed != ack.payload.len() {
            return Err("GetDeviceInfoAck contained trailing bytes".to_string());
        }
        Ok(fields)
    }

    pub fn set_local_device_info(&self, json_payload: &[u8]) -> Result<(), String> {
        self.shared.send_command(CMD_SET_LOCAL_DEVICE_INFO, json_payload)?;
        Ok(())
    }

    pub fn get_mirror_mode(&self, timeout: Duration) -> Result<u32, String> {
        let seq = self.shared.send_command(CMD_GET_MIRROR_MODE, &[])?;
        let ack = self
            .shared
            .wait_for_frame(CMD_GET_MIRROR_MODE_ACK, Some(seq), timeout)?;
        if ack.payload.len() != 5 || ack.payload[0] != 0 {
            return Err("invalid GetMirrorModeAck payload".to_string());
        }
        Ok(u32::from_be_bytes([
            ack.payload[1],
            ack.payload[2],
            ack.payload[3],
            ack.payload[4],
        ]))
    }

    pub fn add_mirror(&self, sender_ipv4: Ipv4Addr, media_port: u16) -> Result<(), String> {
        let payload = encode_add_mirror_payload(sender_ipv4, media_port);
        self.shared.send_command(CMD_ADD_MIRROR, &payload)?;
        Ok(())
    }

    pub fn get_state(&self, timeout: Duration) -> Result<Vec<u8>, String> {
        let seq = self.shared.send_command(CMD_GET_STATE, &[])?;
        let ack = self.shared.wait_for_frame(CMD_GET_STATE_ACK, Some(seq), timeout)?;
        Ok(ack.payload)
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
        self.shared.inbox_cv.notify_all();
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
