//! Pure-`std` protobuf codec for Xiaomi HyperOS Continuity/IDM CoAP mailbox
//! (`CoapMessages` / `CoapResponses`, default UDP port `56666`, path `"/32"`),
//! plus `SessionKeys` JSON payload builder.
//!
//! Matches `MiPlayCoapMessageCodec.cs` and `MiPlaySessionKeys.cs` byte-for-byte
//! with zero external crates.

use std::net::{Ipv4Addr, SocketAddrV4, UdpSocket};
use std::time::Duration;

pub const COAP_DEFAULT_PORT: u16 = 56_666;
pub const COAP_MAILBOX_PATH: &str = "/32";

const WIRE_VARINT: u64 = 0;
const WIRE_FIXED64: u64 = 1;
const WIRE_LENGTH_DELIMITED: u64 = 2;
const WIRE_FIXED32: u64 = 5;

#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CoapMessageType {
    Read = 0,
    Write = 1,
    Notify = 2,
}

impl CoapMessageType {
    pub fn from_u64(value: u64) -> Result<Self, &'static str> {
        match value {
            0 => Ok(Self::Read),
            1 => Ok(Self::Write),
            2 => Ok(Self::Notify),
            _ => Err("unsupported CoAP message type"),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CoapMessage {
    pub msg_type: CoapMessageType,
    pub target_id: i32,
    pub value: Vec<u8>,
    pub ip: i32,
    pub port: i32,
    pub id_hash: Vec<u8>,
}

impl CoapMessage {
    pub fn create_target_id(app_id: u16, attr_id: u16) -> i32 {
        (((app_id as u32) << 16) | (attr_id as u32)) as i32
    }

    pub fn application_id(&self) -> u16 {
        ((self.target_id as u32) >> 16) as u16
    }

    pub fn attribute_id(&self) -> u16 {
        (self.target_id as u32 & 0xFFFF) as u16
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CoapResponse {
    pub msg_type: CoapMessageType,
    pub target_id: i32,
    pub success: bool,
    pub has_value: bool,
    pub value: Vec<u8>,
}

pub fn encode_coap_messages(messages: &[CoapMessage]) -> Result<Vec<u8>, &'static str> {
    let mut out = Vec::new();
    for msg in messages {
        let nested = encode_single_message(msg)?;
        write_tag(&mut out, 1, WIRE_LENGTH_DELIMITED);
        write_len_delimited(&mut out, &nested);
    }
    Ok(out)
}

pub fn decode_coap_messages(payload: &[u8]) -> Result<Vec<CoapMessage>, &'static str> {
    let mut out = Vec::new();
    let mut offset = 0usize;
    while offset < payload.len() {
        let tag = read_varint(payload, &mut offset)?;
        let field = tag >> 3;
        let wire = tag & 0x07;
        if field == 1 && wire == WIRE_LENGTH_DELIMITED {
            let slice = read_len_delimited(payload, &mut offset)?;
            out.push(decode_single_message(slice)?);
        } else {
            skip_field(payload, &mut offset, wire)?;
        }
    }
    Ok(out)
}

pub fn encode_coap_responses(responses: &[CoapResponse]) -> Result<Vec<u8>, &'static str> {
    let mut out = Vec::new();
    for resp in responses {
        let nested = encode_single_response(resp)?;
        write_tag(&mut out, 1, WIRE_LENGTH_DELIMITED);
        write_len_delimited(&mut out, &nested);
    }
    Ok(out)
}

pub fn decode_coap_responses(payload: &[u8]) -> Result<Vec<CoapResponse>, &'static str> {
    let mut out = Vec::new();
    let mut offset = 0usize;
    while offset < payload.len() {
        let tag = read_varint(payload, &mut offset)?;
        let field = tag >> 3;
        let wire = tag & 0x07;
        if field == 1 && wire == WIRE_LENGTH_DELIMITED {
            let slice = read_len_delimited(payload, &mut offset)?;
            out.push(decode_single_response(slice)?);
        } else {
            skip_field(payload, &mut offset, wire)?;
        }
    }
    Ok(out)
}

fn encode_single_message(msg: &CoapMessage) -> Result<Vec<u8>, &'static str> {
    if msg.target_id < 0 || msg.ip < 0 || msg.port < 0 {
        return Err("CoapMessage integer fields must be non-negative");
    }
    let mut out = Vec::new();
    if msg.msg_type != CoapMessageType::Read {
        write_tag(&mut out, 1, WIRE_VARINT);
        write_varint(&mut out, msg.msg_type as u64);
    }
    if msg.target_id != 0 {
        write_tag(&mut out, 2, WIRE_VARINT);
        write_varint(&mut out, msg.target_id as u64);
    }
    if !msg.value.is_empty() {
        write_tag(&mut out, 3, WIRE_LENGTH_DELIMITED);
        write_len_delimited(&mut out, &msg.value);
    }
    if msg.ip != 0 {
        write_tag(&mut out, 4, WIRE_VARINT);
        write_varint(&mut out, msg.ip as u64);
    }
    if msg.port != 0 {
        write_tag(&mut out, 5, WIRE_VARINT);
        write_varint(&mut out, msg.port as u64);
    }
    if !msg.id_hash.is_empty() {
        write_tag(&mut out, 6, WIRE_LENGTH_DELIMITED);
        write_len_delimited(&mut out, &msg.id_hash);
    }
    Ok(out)
}

fn decode_single_message(payload: &[u8]) -> Result<CoapMessage, &'static str> {
    let mut msg_type = CoapMessageType::Read;
    let mut target_id = 0i32;
    let mut value = Vec::new();
    let mut ip = 0i32;
    let mut port = 0i32;
    let mut id_hash = Vec::new();
    let mut offset = 0usize;

    while offset < payload.len() {
        let tag = read_varint(payload, &mut offset)?;
        let field = tag >> 3;
        let wire = tag & 0x07;
        match (field, wire) {
            (1, WIRE_VARINT) => msg_type = CoapMessageType::from_u64(read_varint(payload, &mut offset)?)?,
            (2, WIRE_VARINT) => target_id = read_int32(payload, &mut offset)?,
            (3, WIRE_LENGTH_DELIMITED) => value = read_len_delimited(payload, &mut offset)?.to_vec(),
            (4, WIRE_VARINT) => ip = read_int32(payload, &mut offset)?,
            (5, WIRE_VARINT) => port = read_int32(payload, &mut offset)?,
            (6, WIRE_LENGTH_DELIMITED) => id_hash = read_len_delimited(payload, &mut offset)?.to_vec(),
            _ => skip_field(payload, &mut offset, wire)?,
        }
    }

    Ok(CoapMessage {
        msg_type,
        target_id,
        value,
        ip,
        port,
        id_hash,
    })
}

fn encode_single_response(resp: &CoapResponse) -> Result<Vec<u8>, &'static str> {
    if resp.target_id < 0 {
        return Err("CoapResponse target_id must be non-negative");
    }
    let mut out = Vec::new();
    if resp.msg_type != CoapMessageType::Read {
        write_tag(&mut out, 1, WIRE_VARINT);
        write_varint(&mut out, resp.msg_type as u64);
    }
    if resp.target_id != 0 {
        write_tag(&mut out, 2, WIRE_VARINT);
        write_varint(&mut out, resp.target_id as u64);
    }
    if resp.success {
        write_tag(&mut out, 3, WIRE_VARINT);
        write_varint(&mut out, 1);
    }
    if resp.has_value {
        write_tag(&mut out, 4, WIRE_VARINT);
        write_varint(&mut out, 1);
    }
    if !resp.value.is_empty() {
        write_tag(&mut out, 5, WIRE_LENGTH_DELIMITED);
        write_len_delimited(&mut out, &resp.value);
    }
    Ok(out)
}

fn decode_single_response(payload: &[u8]) -> Result<CoapResponse, &'static str> {
    let mut msg_type = CoapMessageType::Read;
    let mut target_id = 0i32;
    let mut success = false;
    let mut has_value = false;
    let mut value = Vec::new();
    let mut offset = 0usize;

    while offset < payload.len() {
        let tag = read_varint(payload, &mut offset)?;
        let field = tag >> 3;
        let wire = tag & 0x07;
        match (field, wire) {
            (1, WIRE_VARINT) => msg_type = CoapMessageType::from_u64(read_varint(payload, &mut offset)?)?,
            (2, WIRE_VARINT) => target_id = read_int32(payload, &mut offset)?,
            (3, WIRE_VARINT) => success = read_varint(payload, &mut offset)? != 0,
            (4, WIRE_VARINT) => has_value = read_varint(payload, &mut offset)? != 0,
            (5, WIRE_LENGTH_DELIMITED) => value = read_len_delimited(payload, &mut offset)?.to_vec(),
            _ => skip_field(payload, &mut offset, wire)?,
        }
    }

    Ok(CoapResponse {
        msg_type,
        target_id,
        success,
        has_value,
        value,
    })
}

#[inline]
fn write_tag(out: &mut Vec<u8>, field: u64, wire: u64) {
    write_varint(out, (field << 3) | wire);
}

fn write_varint(out: &mut Vec<u8>, mut value: u64) {
    loop {
        let mut byte = (value & 0x7F) as u8;
        value >>= 7;
        if value != 0 {
            byte |= 0x80;
        }
        out.push(byte);
        if value == 0 {
            break;
        }
    }
}

fn write_len_delimited(out: &mut Vec<u8>, data: &[u8]) {
    write_varint(out, data.len() as u64);
    out.extend_from_slice(data);
}

fn read_varint(data: &[u8], offset: &mut usize) -> Result<u64, &'static str> {
    let mut result = 0u64;
    let mut shift = 0u32;
    while *offset < data.len() {
        let byte = data[*offset];
        *offset += 1;
        if shift >= 64 {
            return Err("varint overflow");
        }
        result |= ((byte & 0x7F) as u64) << shift;
        if (byte & 0x80) == 0 {
            return Ok(result);
        }
        shift += 7;
    }
    Err("truncated varint")
}

fn read_int32(data: &[u8], offset: &mut usize) -> Result<i32, &'static str> {
    let v = read_varint(data, offset)?;
    if v > i32::MAX as u64 {
        return Err("varint exceeds i32::MAX");
    }
    Ok(v as i32)
}

fn read_len_delimited<'a>(data: &'a [u8], offset: &mut usize) -> Result<&'a [u8], &'static str> {
    let len = read_varint(data, offset)? as usize;
    let end = offset.checked_add(len).ok_or("length overflow")?;
    if end > data.len() {
        return Err("truncated length-delimited field");
    }
    let slice = &data[*offset..end];
    *offset = end;
    Ok(slice)
}

fn skip_field(data: &[u8], offset: &mut usize, wire: u64) -> Result<(), &'static str> {
    match wire {
        WIRE_VARINT => {
            let _ = read_varint(data, offset)?;
            Ok(())
        }
        WIRE_FIXED64 => {
            let end = offset.checked_add(8).ok_or("overflow")?;
            if end > data.len() {
                return Err("truncated fixed64");
            }
            *offset = end;
            Ok(())
        }
        WIRE_LENGTH_DELIMITED => {
            let _ = read_len_delimited(data, offset)?;
            Ok(())
        }
        WIRE_FIXED32 => {
            let end = offset.checked_add(4).ok_or("overflow")?;
            if end > data.len() {
                return Err("truncated fixed32");
            }
            *offset = end;
            Ok(())
        }
        _ => Err("unsupported protobuf wire type"),
    }
}

/// MiPlay session key bundle (`wlan0ip`, `authKey`, `streamKey`, `streamIV`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SessionKeys {
    pub wlan0_ip: Ipv4Addr,
    pub auth_key: String,
    pub stream_key: String,
    pub stream_iv: String,
}

impl SessionKeys {
    pub fn new(
        wlan0_ip: Ipv4Addr,
        auth_key: impl Into<String>,
        stream_key: impl Into<String>,
        stream_iv: impl Into<String>,
    ) -> Result<Self, &'static str> {
        let auth_key = auth_key.into();
        let stream_key = stream_key.into();
        let stream_iv = stream_iv.into();
        for k in [&auth_key, &stream_key, &stream_iv] {
            if k.len() != 16 || !k.bytes().all(|b| b <= 0x7F) {
                return Err("MiPlay session keys must be exactly 16 ASCII bytes");
            }
        }
        Ok(Self {
            wlan0_ip,
            auth_key,
            stream_key,
            stream_iv,
        })
    }

    pub fn to_json(&self) -> String {
        format!(
            "{{\"wlan0ip\":\"{}\",\"authKey\":\"{}\",\"streamKey\":\"{}\",\"streamIV\":\"{}\"}}",
            self.wlan0_ip, self.auth_key, self.stream_key, self.stream_iv
        )
    }
}

// --- RFC 7252 CoAP UDP packet codec & mailbox exchange ---

pub const COAP_CODE_GET: u8 = 0x01;
pub const COAP_CODE_POST: u8 = 0x02;
pub const COAP_CODE_CHANGED: u8 = 0x44; // 2.04 Changed
pub const COAP_CODE_CONTENT: u8 = 0x45; // 2.05 Content

pub const COAP_OPT_URI_PATH: u16 = 11;
pub const COAP_OPT_CONTENT_FORMAT: u16 = 12;

#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CoapPacketType {
    Confirmable = 0,
    NonConfirmable = 1,
    Acknowledgement = 2,
    Reset = 3,
}

impl CoapPacketType {
    pub fn from_u8(v: u8) -> Result<Self, &'static str> {
        match v & 0x03 {
            0 => Ok(Self::Confirmable),
            1 => Ok(Self::NonConfirmable),
            2 => Ok(Self::Acknowledgement),
            3 => Ok(Self::Reset),
            _ => unreachable!(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CoapOption {
    pub number: u16,
    pub value: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CoapPacket {
    pub packet_type: CoapPacketType,
    pub code: u8,
    pub message_id: u16,
    pub token: Vec<u8>,
    pub options: Vec<CoapOption>,
    pub payload: Vec<u8>,
}

impl CoapPacket {
    pub fn new_post(message_id: u16, token: &[u8], uri_path: &str, payload: Vec<u8>) -> Self {
        let mut options = Vec::new();
        for seg in uri_path.split('/').filter(|s| !s.is_empty()) {
            options.push(CoapOption {
                number: COAP_OPT_URI_PATH,
                value: seg.as_bytes().to_vec(),
            });
        }
        Self {
            packet_type: CoapPacketType::Confirmable,
            code: COAP_CODE_POST,
            message_id,
            token: token.to_vec(),
            options,
            payload,
        }
    }

    pub fn encode(&self) -> Result<Vec<u8>, &'static str> {
        if self.token.len() > 8 {
            return Err("CoAP token length must be <= 8 bytes");
        }
        let mut out = Vec::with_capacity(4 + self.token.len() + self.payload.len() + 16);
        let byte0 = 0x40 | ((self.packet_type as u8) << 4) | (self.token.len() as u8);
        out.push(byte0);
        out.push(self.code);
        out.extend_from_slice(&self.message_id.to_be_bytes());
        out.extend_from_slice(&self.token);

        let mut sorted = self.options.clone();
        sorted.sort_by_key(|o| o.number);
        let mut prev_num = 0u16;
        for opt in &sorted {
            let delta = opt.number - prev_num;
            prev_num = opt.number;
            let len = opt.value.len();
            if len > u16::MAX as usize + 269 {
                return Err("CoAP option value too large");
            }
            let (dn, d_ext) = encode_opt_nibble(delta as usize)?;
            let (ln, l_ext) = encode_opt_nibble(len)?;
            out.push((dn << 4) | ln);
            out.extend_from_slice(&d_ext);
            out.extend_from_slice(&l_ext);
            out.extend_from_slice(&opt.value);
        }

        if !self.payload.is_empty() {
            out.push(0xFF);
            out.extend_from_slice(&self.payload);
        }
        Ok(out)
    }

    pub fn decode(data: &[u8]) -> Result<Self, &'static str> {
        if data.len() < 4 {
            return Err("CoAP packet shorter than 4 bytes");
        }
        let ver = (data[0] >> 6) & 0x03;
        if ver != 1 {
            return Err("unsupported CoAP version");
        }
        let packet_type = CoapPacketType::from_u8((data[0] >> 4) & 0x03)?;
        let tkl = (data[0] & 0x0F) as usize;
        if tkl > 8 || 4 + tkl > data.len() {
            return Err("invalid CoAP token length");
        }
        let code = data[1];
        let message_id = u16::from_be_bytes([data[2], data[3]]);
        let token = data[4..4 + tkl].to_vec();

        let mut pos = 4 + tkl;
        let mut options = Vec::new();
        let mut prev_num = 0u16;
        let mut payload = Vec::new();

        while pos < data.len() {
            if data[pos] == 0xFF {
                pos += 1;
                payload = data[pos..].to_vec();
                break;
            }
            let byte = data[pos];
            pos += 1;
            let delta = decode_opt_nibble(byte >> 4, data, &mut pos)?;
            let len = decode_opt_nibble(byte & 0x0F, data, &mut pos)?;
            let opt_num = prev_num.checked_add(delta as u16).ok_or("CoAP option number overflow")?;
            let end = pos.checked_add(len).ok_or("CoAP option length overflow")?;
            if end > data.len() {
                return Err("truncated CoAP option value");
            }
            options.push(CoapOption {
                number: opt_num,
                value: data[pos..end].to_vec(),
            });
            prev_num = opt_num;
            pos = end;
        }

        Ok(Self {
            packet_type,
            code,
            message_id,
            token,
            options,
            payload,
        })
    }
}

fn encode_opt_nibble(value: usize) -> Result<(u8, Vec<u8>), &'static str> {
    if value < 13 {
        Ok((value as u8, Vec::new()))
    } else if value < 269 {
        Ok((13, vec![(value - 13) as u8]))
    } else if value < 65_805 {
        Ok((14, ((value - 269) as u16).to_be_bytes().to_vec()))
    } else {
        Err("CoAP option delta/length out of range")
    }
}

fn decode_opt_nibble(nibble: u8, data: &[u8], pos: &mut usize) -> Result<usize, &'static str> {
    match nibble {
        0..=12 => Ok(nibble as usize),
        13 => {
            if *pos >= data.len() {
                return Err("truncated CoAP 8-bit extended option");
            }
            let v = 13 + data[*pos] as usize;
            *pos += 1;
            Ok(v)
        }
        14 => {
            if *pos + 2 > data.len() {
                return Err("truncated CoAP 16-bit extended option");
            }
            let v = 269 + u16::from_be_bytes([data[*pos], data[*pos + 1]]) as usize;
            *pos += 2;
            Ok(v)
        }
        _ => Err("reserved CoAP option nibble 15"),
    }
}

/// Sends a CoAP packet over UDP and decodes the peer's response packet.
pub fn exchange_coap_udp(
    target: SocketAddrV4,
    request: &CoapPacket,
    timeout: Duration,
) -> Result<CoapPacket, String> {
    let encoded = request.encode().map_err(|e| e.to_string())?;
    let socket = UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0))
        .map_err(|e| format!("failed to bind CoAP UDP socket: {}", e))?;
    socket.set_read_timeout(Some(timeout)).map_err(|e| e.to_string())?;
    socket
        .send_to(&encoded, target)
        .map_err(|e| format!("failed to send CoAP packet: {}", e))?;
    let mut buf = [0u8; 4096];
    let (n, _) = socket
        .recv_from(&mut buf)
        .map_err(|e| format!("failed to receive CoAP response: {}", e))?;
    CoapPacket::decode(&buf[..n]).map_err(|e| e.to_string())
}
