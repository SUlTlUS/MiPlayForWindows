//! Pure-`std`, OS-agnostic protocol codecs and state machines for:
//! - Xiaomi BLE nearby discovery (`0xFE95` MiBeacon service data & `0x038F` manufacturer data)
//! - UWB ranging & point-to-cast proximity filtering
//! - Seamless Wi-Fi P2P credential exchange (`p2p_ssid`, `p2p_psk`, `p2p_freq`, `p2pMac`, `goIp`)
//!   and handoff state machine leading directly into `MiPlayStreamEngine::connect_control`.
//!
//! Hardware radio access (BLE watcher, UWB chipset driver, OS Wi-Fi Direct APIs)
//! remains strictly outside `miplay-core` in host platform layers.

use std::collections::HashMap;
use std::fmt::Write as _;
use std::net::Ipv4Addr;

pub const XIAOMI_COMPANY_ID: u16 = 0x038F;
pub const MIBEACON_SERVICE_UUID: u16 = 0xFE95;
pub const AD_TYPE_SERVICE_DATA_16: u8 = 0x16;
pub const AD_TYPE_MANUFACTURER_DATA: u8 = 0xFF;

const MIBEACON_FC_MAC_INCLUDED: u16 = 0x0010;
const MIBEACON_FC_CAPABILITY_INCLUDED: u16 = 0x0020;

#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BleAdvSource {
    MiBeaconServiceData = 1,
    XiaomiManufacturerData = 2,
}

#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NearbyProximityZone {
    Immediate = 0,
    Near = 1,
    Far = 2,
}

#[derive(Debug, Clone, PartialEq)]
pub struct BleNearbyAdvertisement {
    pub source: BleAdvSource,
    pub frame_control: u16,
    pub product_id: u16,
    pub frame_counter: u8,
    pub mac: Option<[u8; 6]>,
    pub capability: Option<u8>,
    pub id_hash: Vec<u8>,
    pub rssi_dbm: i8,
    pub estimated_distance_m: f64,
    pub zone: NearbyProximityZone,
}

/// Estimates distance in meters from RSSI and 1-meter reference TX power using a
/// standard log-distance path loss model (`n = 2.0`).
pub fn estimate_ble_distance_meters(rssi_dbm: i8, tx_power_dbm: i8) -> f64 {
    if rssi_dbm == 0 {
        return 0.0;
    }
    let ratio = ((tx_power_dbm as f64) - (rssi_dbm as f64)) / 20.0;
    10f64.powf(ratio)
}

fn zone_from_distance(distance_m: f64) -> NearbyProximityZone {
    if distance_m < 0.5 {
        NearbyProximityZone::Immediate
    } else if distance_m < 2.0 {
        NearbyProximityZone::Near
    } else {
        NearbyProximityZone::Far
    }
}

/// Parses a raw BLE advertising payload (sequence of `[len, ad_type, data...]` LTV structures)
/// for Xiaomi `0xFE95` MiBeacon service data or `0x038F` manufacturer-specific data.
pub fn parse_ble_advertisement(
    raw_ad: &[u8],
    rssi_dbm: i8,
    tx_power_dbm: i8,
) -> Option<BleNearbyAdvertisement> {
    let mut offset = 0usize;
    while offset < raw_ad.len() {
        let len = raw_ad[offset] as usize;
        if len == 0 {
            break;
        }
        let end = offset.checked_add(1)?.checked_add(len)?;
        if end > raw_ad.len() {
            return None;
        }
        let ad_type = raw_ad[offset + 1];
        let body = &raw_ad[offset + 2..end];
        offset = end;

        if ad_type == AD_TYPE_SERVICE_DATA_16 && body.len() >= 7 {
            let uuid = u16::from_le_bytes([body[0], body[1]]);
            if uuid == MIBEACON_SERVICE_UUID {
                return decode_mibeacon_body(
                    BleAdvSource::MiBeaconServiceData,
                    &body[2..],
                    rssi_dbm,
                    tx_power_dbm,
                );
            }
        } else if ad_type == AD_TYPE_MANUFACTURER_DATA && body.len() >= 7 {
            let company = u16::from_le_bytes([body[0], body[1]]);
            if company == XIAOMI_COMPANY_ID {
                return decode_mibeacon_body(
                    BleAdvSource::XiaomiManufacturerData,
                    &body[2..],
                    rssi_dbm,
                    tx_power_dbm,
                );
            }
        }
    }
    None
}

fn decode_mibeacon_body(
    source: BleAdvSource,
    body: &[u8],
    rssi_dbm: i8,
    tx_power_dbm: i8,
) -> Option<BleNearbyAdvertisement> {
    if body.len() < 5 {
        return None;
    }
    let frame_control = u16::from_le_bytes([body[0], body[1]]);
    let product_id = u16::from_le_bytes([body[2], body[3]]);
    let frame_counter = body[4];
    let mut idx = 5usize;

    let mac = if (frame_control & MIBEACON_FC_MAC_INCLUDED) != 0 {
        if idx + 6 > body.len() {
            return None;
        }
        // MiBeacon transmits MAC addresses in reversed (little-endian) byte order.
        let mut m = [0u8; 6];
        for i in 0..6 {
            m[i] = body[idx + (5 - i)];
        }
        idx += 6;
        Some(m)
    } else {
        None
    };

    let capability = if (frame_control & MIBEACON_FC_CAPABILITY_INCLUDED) != 0 {
        if idx + 1 > body.len() {
            return None;
        }
        let cap = body[idx];
        idx += 1;
        Some(cap)
    } else {
        None
    };

    let id_hash = body[idx..].to_vec();
    let estimated_distance_m = estimate_ble_distance_meters(rssi_dbm, tx_power_dbm);
    let zone = zone_from_distance(estimated_distance_m);

    Some(BleNearbyAdvertisement {
        source,
        frame_control,
        product_id,
        frame_counter,
        mac,
        capability,
        id_hash,
        rssi_dbm,
        estimated_distance_m,
        zone,
    })
}

/// Builds a full BLE LTV AD structure carrying Xiaomi `0xFE95` MiBeacon service data.
pub fn build_mibeacon_service_data(
    frame_control: u16,
    product_id: u16,
    frame_counter: u8,
    mac: Option<[u8; 6]>,
    capability: Option<u8>,
    extra: &[u8],
) -> Vec<u8> {
    let mut fc = frame_control & !(MIBEACON_FC_MAC_INCLUDED | MIBEACON_FC_CAPABILITY_INCLUDED);
    if mac.is_some() {
        fc |= MIBEACON_FC_MAC_INCLUDED;
    }
    if capability.is_some() {
        fc |= MIBEACON_FC_CAPABILITY_INCLUDED;
    }

    let mut payload = Vec::with_capacity(2 + 5 + 6 + 1 + extra.len());
    payload.extend_from_slice(&MIBEACON_SERVICE_UUID.to_le_bytes());
    payload.extend_from_slice(&fc.to_le_bytes());
    payload.extend_from_slice(&product_id.to_le_bytes());
    payload.push(frame_counter);
    if let Some(m) = mac {
        for i in (0..6).rev() {
            payload.push(m[i]);
        }
    }
    if let Some(cap) = capability {
        payload.push(cap);
    }
    payload.extend_from_slice(extra);

    let mut ad = Vec::with_capacity(2 + payload.len());
    ad.push((1 + payload.len()) as u8);
    ad.push(AD_TYPE_SERVICE_DATA_16);
    ad.extend_from_slice(&payload);
    ad
}

/// Serializes a parsed `BleNearbyAdvertisement` into compact JSON for FFI callers.
pub fn ble_advertisement_to_json(adv: &BleNearbyAdvertisement) -> String {
    let mut out = String::with_capacity(192);
    let mac_json = match adv.mac {
        Some(m) => format!("\"{}\"", P2pLinkConfig::format_mac(&m)),
        None => "null".to_string(),
    };
    let cap_json = match adv.capability {
        Some(c) => c.to_string(),
        None => "null".to_string(),
    };
    let mut hash_hex = String::with_capacity(adv.id_hash.len() * 2);
    for b in &adv.id_hash {
        let _ = write!(&mut hash_hex, "{:02X}", b);
    }
    let _ = write!(
        &mut out,
        "{{\"source\":{},\"frameControl\":{},\"productId\":{},\"frameCounter\":{},\"mac\":{},\"capability\":{},\"idHash\":\"{}\",\"rssiDbm\":{},\"distanceMeters\":{:.3},\"zone\":{}}}",
        adv.source as u8,
        adv.frame_control,
        adv.product_id,
        adv.frame_counter,
        mac_json,
        cap_json,
        hash_hex,
        adv.rssi_dbm,
        adv.estimated_distance_m,
        adv.zone as u8,
    );
    out
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct UwbRangingSample {
    pub distance_cm: u32,
    pub azimuth_deg: f32,
    pub elevation_deg: f32,
    pub timestamp_ms: u64,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct UwbPointingConfig {
    pub max_distance_cm: u32,
    pub max_azimuth_deg: f32,
    pub max_elevation_deg: f32,
    pub ema_alpha: f32,
}

impl Default for UwbPointingConfig {
    fn default() -> Self {
        Self {
            max_distance_cm: 200,
            max_azimuth_deg: 25.0,
            max_elevation_deg: 30.0,
            ema_alpha: 0.35,
        }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct UwbTargetState {
    pub device_id: String,
    pub smoothed_distance_cm: f32,
    pub smoothed_azimuth_deg: f32,
    pub smoothed_elevation_deg: f32,
    pub samples: u64,
    pub last_timestamp_ms: u64,
}

/// Evaluates whether a single UWB sample satisfies point-to-cast distance and angle thresholds.
pub fn uwb_is_pointed_at(
    distance_cm: u32,
    azimuth_deg: f32,
    elevation_deg: f32,
    config: &UwbPointingConfig,
) -> bool {
    distance_cm <= config.max_distance_cm
        && azimuth_deg.abs() <= config.max_azimuth_deg
        && elevation_deg.abs() <= config.max_elevation_deg
}

pub struct UwbProximityFilter {
    config: UwbPointingConfig,
    targets: HashMap<String, UwbTargetState>,
}

impl UwbProximityFilter {
    pub fn new(config: UwbPointingConfig) -> Self {
        Self { config, targets: HashMap::new() }
    }

    pub fn update(&mut self, device_id: &str, sample: UwbRangingSample) -> UwbTargetState {
        let alpha = self.config.ema_alpha.clamp(0.01, 1.0);
        let inv = 1.0 - alpha;
        let entry = self.targets.entry(device_id.to_string()).or_insert_with(|| UwbTargetState {
            device_id: device_id.to_string(),
            smoothed_distance_cm: sample.distance_cm as f32,
            smoothed_azimuth_deg: sample.azimuth_deg,
            smoothed_elevation_deg: sample.elevation_deg,
            samples: 0,
            last_timestamp_ms: sample.timestamp_ms,
        });
        if entry.samples > 0 {
            entry.smoothed_distance_cm =
                entry.smoothed_distance_cm * inv + (sample.distance_cm as f32) * alpha;
            entry.smoothed_azimuth_deg = entry.smoothed_azimuth_deg * inv + sample.azimuth_deg * alpha;
            entry.smoothed_elevation_deg =
                entry.smoothed_elevation_deg * inv + sample.elevation_deg * alpha;
        }
        entry.samples = entry.samples.saturating_add(1);
        entry.last_timestamp_ms = sample.timestamp_ms;
        entry.clone()
    }

    pub fn is_pointed_at(&self, device_id: &str) -> bool {
        let Some(t) = self.targets.get(device_id) else {
            return false;
        };
        t.smoothed_distance_cm <= (self.config.max_distance_cm as f32)
            && t.smoothed_azimuth_deg.abs() <= self.config.max_azimuth_deg
            && t.smoothed_elevation_deg.abs() <= self.config.max_elevation_deg
    }

    /// Selects the closest fresh target within the pointing cone, breaking ties by smallest `|azimuth|`.
    pub fn select_best_target(&self, now_ms: u64, max_age_ms: u64) -> Option<UwbTargetState> {
        let mut best: Option<&UwbTargetState> = None;
        for target in self.targets.values() {
            if now_ms.saturating_sub(target.last_timestamp_ms) > max_age_ms {
                continue;
            }
            if !self.is_pointed_at(&target.device_id) {
                continue;
            }
            best = match best {
                None => Some(target),
                Some(curr) => {
                    let dist_cmp = target
                        .smoothed_distance_cm
                        .partial_cmp(&curr.smoothed_distance_cm)
                        .unwrap_or(std::cmp::Ordering::Equal);
                    if dist_cmp == std::cmp::Ordering::Less
                        || (dist_cmp == std::cmp::Ordering::Equal
                            && target.smoothed_azimuth_deg.abs() < curr.smoothed_azimuth_deg.abs())
                    {
                        Some(target)
                    } else {
                        Some(curr)
                    }
                }
            };
        }
        best.cloned()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct P2pLinkConfig {
    pub ssid: String,
    pub psk: String,
    pub freq_mhz: u32,
    pub go_mac: [u8; 6],
    pub go_ip: Ipv4Addr,
    pub control_port: u16,
    pub id_hash: Vec<u8>,
}

impl Default for P2pLinkConfig {
    fn default() -> Self {
        Self {
            ssid: String::new(),
            psk: String::new(),
            freq_mhz: 5_180,
            go_mac: [0u8; 6],
            go_ip: Ipv4Addr::new(192, 168, 49, 1),
            control_port: 5_000,
            id_hash: Vec::new(),
        }
    }
}

impl P2pLinkConfig {
    pub fn format_mac(mac: &[u8; 6]) -> String {
        format!(
            "{:02X}:{:02X}:{:02X}:{:02X}:{:02X}:{:02X}",
            mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]
        )
    }

    pub fn parse_mac(s: &str) -> Option<[u8; 6]> {
        let parts: Vec<&str> = s.trim().split([':', '-']).collect();
        if parts.len() != 6 {
            return None;
        }
        let mut mac = [0u8; 6];
        for (i, part) in parts.iter().enumerate() {
            mac[i] = u8::from_str_radix(part, 16).ok()?;
        }
        Some(mac)
    }

    /// Encodes P2P handoff credentials using Xiaomi `MiLink.apk` wire keys
    /// (`p2p_ssid`, `p2p_psk`, `p2p_freq`, `p2pMac`, `goIp`, `port`, `idHash`).
    pub fn encode_json(&self) -> Vec<u8> {
        let mut hash_hex = String::with_capacity(self.id_hash.len() * 2);
        for b in &self.id_hash {
            let _ = write!(&mut hash_hex, "{:02X}", b);
        }
        let mut out = String::with_capacity(192 + self.ssid.len() + self.psk.len());
        let _ = write!(
            &mut out,
            "{{\"p2p_ssid\":\"{}\",\"p2p_psk\":\"{}\",\"p2p_freq\":{},\"p2pMac\":\"{}\",\"goIp\":\"{}\",\"port\":{},\"idHash\":\"{}\"}}",
            escape_json(&self.ssid),
            escape_json(&self.psk),
            self.freq_mhz,
            Self::format_mac(&self.go_mac),
            self.go_ip,
            self.control_port,
            hash_hex,
        );
        out.into_bytes()
    }

    pub fn try_decode_json(bytes: &[u8]) -> Option<Self> {
        let text = std::str::from_utf8(bytes).ok()?;
        let ssid = extract_json_string(text, "p2p_ssid")?;
        let psk = extract_json_string(text, "p2p_psk").unwrap_or_default();
        let freq_mhz = extract_json_u64(text, "p2p_freq").unwrap_or(5_180) as u32;
        let go_mac = extract_json_string(text, "p2pMac")
            .and_then(|s| Self::parse_mac(&s))
            .unwrap_or([0u8; 6]);
        let go_ip = extract_json_string(text, "goIp")
            .and_then(|s| s.parse::<Ipv4Addr>().ok())
            .unwrap_or(Ipv4Addr::new(192, 168, 49, 1));
        let control_port = extract_json_u64(text, "port").unwrap_or(5_000) as u16;
        let id_hash = extract_json_string(text, "idHash")
            .map(|h| decode_hex_bytes(&h))
            .unwrap_or_default();

        Some(Self {
            ssid,
            psk,
            freq_mhz,
            go_mac,
            go_ip,
            control_port,
            id_hash,
        })
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum P2pHandoffState {
    Idle,
    NearbyDetected { device_id: String },
    CredentialsReady { config: P2pLinkConfig },
    P2pConnected { go_ip: Ipv4Addr, control_port: u16 },
    Failed(String),
}

#[derive(Debug, Clone)]
pub struct P2pHandoffStateMachine {
    state: P2pHandoffState,
}

impl Default for P2pHandoffStateMachine {
    fn default() -> Self {
        Self::new()
    }
}

impl P2pHandoffStateMachine {
    pub fn new() -> Self {
        Self { state: P2pHandoffState::Idle }
    }

    pub fn state(&self) -> &P2pHandoffState {
        &self.state
    }

    pub fn on_nearby_trigger(&mut self, device_id: impl Into<String>) -> bool {
        let id = device_id.into();
        if id.is_empty() {
            return false;
        }
        match self.state {
            P2pHandoffState::Idle | P2pHandoffState::Failed(_) => {
                self.state = P2pHandoffState::NearbyDetected { device_id: id };
                true
            }
            _ => false,
        }
    }

    pub fn on_p2p_credentials_json(&mut self, json: &[u8]) -> Result<P2pLinkConfig, &'static str> {
        let cfg = P2pLinkConfig::try_decode_json(json)
            .ok_or("invalid Wi-Fi P2P credentials JSON")?;
        if cfg.ssid.is_empty() {
            return Err("Wi-Fi P2P SSID must not be empty");
        }
        self.state = P2pHandoffState::CredentialsReady { config: cfg.clone() };
        Ok(cfg)
    }

    /// Marks the OS Wi-Fi Direct link as established and returns `(go_ip, control_port)`
    /// ready to pass to `MiPlayStreamEngine::connect_control`.
    pub fn on_p2p_link_up(
        &mut self,
        peer_ip: Option<Ipv4Addr>,
    ) -> Result<(Ipv4Addr, u16), &'static str> {
        let (go_ip, control_port) = match &self.state {
            P2pHandoffState::CredentialsReady { config } => {
                (peer_ip.unwrap_or(config.go_ip), config.control_port)
            }
            _ => return Err("cannot mark P2P link up without credentials"),
        };
        self.state = P2pHandoffState::P2pConnected { go_ip, control_port };
        Ok((go_ip, control_port))
    }

    pub fn on_error(&mut self, reason: impl Into<String>) {
        self.state = P2pHandoffState::Failed(reason.into());
    }

    pub fn reset(&mut self) {
        self.state = P2pHandoffState::Idle;
    }
}

fn escape_json(s: &str) -> String {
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

fn extract_json_string(json: &str, key: &str) -> Option<String> {
    let needle = format!("\"{}\"", key);
    let key_pos = json.find(&needle)?;
    let after_key = json[key_pos + needle.len()..].trim_start();
    let after_colon = after_key.strip_prefix(':')?.trim_start();
    let rest = after_colon.strip_prefix('"')?;
    let mut out = String::new();
    let mut chars = rest.chars();
    while let Some(ch) = chars.next() {
        match ch {
            '\\' => {
                let esc = chars.next()?;
                match esc {
                    '"' => out.push('"'),
                    '\\' => out.push('\\'),
                    'n' => out.push('\n'),
                    'r' => out.push('\r'),
                    't' => out.push('\t'),
                    other => out.push(other),
                }
            }
            '"' => return Some(out),
            other => out.push(other),
        }
    }
    None
}

fn extract_json_u64(json: &str, key: &str) -> Option<u64> {
    let needle = format!("\"{}\"", key);
    let key_pos = json.find(&needle)?;
    let after_key = json[key_pos + needle.len()..].trim_start();
    let after_colon = after_key.strip_prefix(':')?.trim_start();
    let digits: String = after_colon.chars().take_while(|c| c.is_ascii_digit()).collect();
    if digits.is_empty() {
        None
    } else {
        digits.parse::<u64>().ok()
    }
}

fn decode_hex_bytes(hex: &str) -> Vec<u8> {
    let bytes = hex.trim().as_bytes();
    let mut out = Vec::with_capacity(bytes.len() / 2);
    let mut i = 0usize;
    while i + 1 < bytes.len() {
        if let Ok(s) = std::str::from_utf8(&bytes[i..i + 2]) {
            if let Ok(v) = u8::from_str_radix(s, 16) {
                out.push(v);
            } else {
                break;
            }
        }
        i += 2;
    }
    out
}
