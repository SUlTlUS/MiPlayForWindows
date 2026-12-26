//! Pure-`std` SSDP and mDNS (RFC 6762) discovery packet helpers.

use std::collections::HashSet;
use std::io::ErrorKind;
use std::net::{Ipv4Addr, SocketAddrV4, UdpSocket};
use std::time::{Duration, Instant};

pub const SSDP_MULTICAST_ADDR: Ipv4Addr = Ipv4Addr::new(239, 255, 255, 250);
pub const SSDP_PORT: u16 = 1900;
pub const MDNS_MULTICAST_ADDR: Ipv4Addr = Ipv4Addr::new(224, 0, 0, 251);
pub const MDNS_PORT: u16 = 5353;

pub fn build_ssdp_msearch(search_target: &str, mx_seconds: u8) -> Vec<u8> {
    let mx = mx_seconds.clamp(1, 5);
    format!(
        "M-SEARCH * HTTP/1.1\r\nHOST: {}:{}\r\nMAN: \"ssdp:discover\"\r\nMX: {}\r\nST: {}\r\n\r\n",
        SSDP_MULTICAST_ADDR, SSDP_PORT, mx, search_target
    )
    .into_bytes()
}

/// Extracts `(LOCATION, USN)` headers from an SSDP HTTP response.
pub fn parse_ssdp_location(response: &str) -> Option<(String, Option<String>)> {
    let mut location = None;
    let mut usn = None;
    for line in response.lines() {
        if let Some((key, value)) = line.split_once(':') {
            let k = key.trim();
            let v = value.trim();
            if k.eq_ignore_ascii_case("LOCATION") && !v.is_empty() {
                location = Some(v.to_string());
            } else if k.eq_ignore_ascii_case("USN") && !v.is_empty() {
                usn = Some(v.to_string());
            }
        }
    }
    location.map(|loc| (loc, usn))
}

/// Sends an SSDP M-SEARCH multicast probe and returns unique `LOCATION` URLs.
pub fn discover_ssdp_locations(search_target: &str, timeout_ms: u64) -> Vec<String> {
    let mut locations = Vec::new();
    let mut seen = HashSet::new();
    let Ok(socket) = UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0)) else {
        return locations;
    };
    let _ = socket.set_read_timeout(Some(Duration::from_millis(100)));
    let packet = build_ssdp_msearch(search_target, 2);
    let target = SocketAddrV4::new(SSDP_MULTICAST_ADDR, SSDP_PORT);
    let _ = socket.send_to(&packet, target);

    let deadline = Instant::now() + Duration::from_millis(timeout_ms.max(100));
    let mut buf = [0u8; 4096];
    while Instant::now() < deadline {
        match socket.recv_from(&mut buf) {
            Ok((n, _)) => {
                if let Ok(text) = std::str::from_utf8(&buf[..n]) {
                    if let Some((loc, _)) = parse_ssdp_location(text) {
                        if seen.insert(loc.clone()) {
                            locations.push(loc);
                        }
                    }
                }
            }
            Err(ref e) if e.kind() == ErrorKind::WouldBlock || e.kind() == ErrorKind::TimedOut => {}
            Err(_) => break,
        }
    }
    locations
}

/// Builds an RFC 6762 DNS PTR query packet (QTYPE = 12, QCLASS = 1 / IN)
/// for services like `_miplay._tcp.local` or `_airplay._tcp.local`.
pub fn build_mdns_ptr_query(service_name: &str) -> Result<Vec<u8>, &'static str> {
    let trimmed = service_name.trim().trim_matches('.');
    if trimmed.is_empty() {
        return Err("mDNS service name must not be empty");
    }

    let mut packet = Vec::with_capacity(18 + trimmed.len());
    // Header: ID=0, Flags=0, QDCOUNT=1, ANCOUNT=0, NSCOUNT=0, ARCOUNT=0
    packet.extend_from_slice(&[0x00, 0x00, 0x00, 0x00]);
    packet.extend_from_slice(&1u16.to_be_bytes());
    packet.extend_from_slice(&[0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);

    for label in trimmed.split('.') {
        if label.is_empty() || label.len() > 63 {
            return Err("invalid DNS label length");
        }
        packet.push(label.len() as u8);
        packet.extend_from_slice(label.as_bytes());
    }
    packet.push(0x00); // root terminator
    packet.extend_from_slice(&12u16.to_be_bytes()); // QTYPE = PTR
    packet.extend_from_slice(&1u16.to_be_bytes());  // QCLASS = IN
    Ok(packet)
}

// --- RFC 1035 / RFC 6762 mDNS response parser & live discovery ---

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MdnsServiceRecord {
    pub instance_name: String,
    pub service_type: String,
    pub host_name: String,
    pub ipv4: Option<Ipv4Addr>,
    pub port: u16,
    pub txt: Vec<(String, String)>,
}

/// Decodes a DNS domain name with RFC 1035 compression pointer support and a jump guard.
pub fn decode_dns_name(packet: &[u8], start_offset: usize) -> Option<(String, usize)> {
    let mut labels = Vec::new();
    let mut pos = start_offset;
    let mut next_offset = start_offset;
    let mut jumped = false;
    let mut jumps = 0usize;

    loop {
        if pos >= packet.len() {
            return None;
        }
        let len = packet[pos];
        if len == 0 {
            if !jumped {
                next_offset = pos + 1;
            }
            break;
        }
        if (len & 0xC0) == 0xC0 {
            if pos + 1 >= packet.len() {
                return None;
            }
            let target = (((len & 0x3F) as usize) << 8) | (packet[pos + 1] as usize);
            if !jumped {
                next_offset = pos + 2;
                jumped = true;
            }
            jumps += 1;
            if jumps > 16 || target >= packet.len() {
                return None;
            }
            pos = target;
            continue;
        }
        if (len & 0xC0) != 0 {
            return None;
        }
        let label_len = len as usize;
        let start = pos + 1;
        let end = start.checked_add(label_len)?;
        if end > packet.len() {
            return None;
        }
        let label = std::str::from_utf8(&packet[start..end]).ok()?;
        labels.push(label);
        pos = end;
        if !jumped {
            next_offset = pos;
        }
    }

    Some((labels.join("."), next_offset))
}

/// Parses an RFC 6762 DNS/mDNS response packet and correlates PTR, SRV, TXT, and A records.
pub fn parse_mdns_response(packet: &[u8]) -> Vec<MdnsServiceRecord> {
    use std::collections::BTreeMap;

    if packet.len() < 12 {
        return Vec::new();
    }
    let qdcount = u16::from_be_bytes([packet[4], packet[5]]) as usize;
    let ancount = u16::from_be_bytes([packet[6], packet[7]]) as usize;
    let nscount = u16::from_be_bytes([packet[8], packet[9]]) as usize;
    let arcount = u16::from_be_bytes([packet[10], packet[11]]) as usize;

    let mut pos = 12usize;
    for _ in 0..qdcount {
        let Some((_, next)) = decode_dns_name(packet, pos) else {
            return Vec::new();
        };
        if next + 4 > packet.len() {
            return Vec::new();
        }
        pos = next + 4; // QTYPE + QCLASS
    }

    let mut ptr_service_by_instance: BTreeMap<String, String> = BTreeMap::new();
    let mut srv_by_instance: BTreeMap<String, (u16, String)> = BTreeMap::new();
    let mut txt_by_instance: BTreeMap<String, Vec<(String, String)>> = BTreeMap::new();
    let mut ipv4_by_host: BTreeMap<String, Ipv4Addr> = BTreeMap::new();

    let total_rrs = ancount.saturating_add(nscount).saturating_add(arcount);
    for _ in 0..total_rrs {
        let Some((name, after_name)) = decode_dns_name(packet, pos) else {
            break;
        };
        if after_name + 10 > packet.len() {
            break;
        }
        let rtype = u16::from_be_bytes([packet[after_name], packet[after_name + 1]]);
        let rdlength = u16::from_be_bytes([packet[after_name + 8], packet[after_name + 9]]) as usize;
        let rdata_start = after_name + 10;
        let Some(rdata_end) = rdata_start.checked_add(rdlength) else {
            break;
        };
        if rdata_end > packet.len() {
            break;
        }

        match rtype {
            // PTR
            12 => {
                if let Some((target, _)) = decode_dns_name(packet, rdata_start) {
                    if !target.is_empty() {
                        ptr_service_by_instance.entry(target).or_insert_with(|| name.clone());
                    }
                }
            }
            // SRV
            33 => {
                if rdlength >= 6 {
                    let port = u16::from_be_bytes([packet[rdata_start + 4], packet[rdata_start + 5]]);
                    if let Some((host, _)) = decode_dns_name(packet, rdata_start + 6) {
                        srv_by_instance.insert(name.clone(), (port, host));
                    }
                }
            }
            // TXT
            16 => {
                let mut entries = Vec::new();
                let mut tp = rdata_start;
                while tp < rdata_end {
                    let slen = packet[tp] as usize;
                    tp += 1;
                    if tp + slen > rdata_end {
                        break;
                    }
                    if slen > 0 {
                        if let Ok(s) = std::str::from_utf8(&packet[tp..tp + slen]) {
                            if let Some((k, v)) = s.split_once('=') {
                                entries.push((k.to_string(), v.to_string()));
                            } else {
                                entries.push((s.to_string(), String::new()));
                            }
                        }
                    }
                    tp += slen;
                }
                if !entries.is_empty() {
                    txt_by_instance.insert(name.clone(), entries);
                }
            }
            // A (IPv4)
            1 => {
                if rdlength == 4 {
                    let addr = Ipv4Addr::new(
                        packet[rdata_start],
                        packet[rdata_start + 1],
                        packet[rdata_start + 2],
                        packet[rdata_start + 3],
                    );
                    ipv4_by_host.insert(name.to_ascii_lowercase(), addr);
                }
            }
            _ => {}
        }
        pos = rdata_end;
    }

    let mut instance_names: Vec<String> = Vec::new();
    let mut seen = HashSet::new();
    for key in ptr_service_by_instance.keys().chain(srv_by_instance.keys()) {
        if seen.insert(key.to_ascii_lowercase()) {
            instance_names.push(key.clone());
        }
    }

    let mut records = Vec::with_capacity(instance_names.len());
    for instance in instance_names {
        let (port, host_name) = srv_by_instance
            .get(&instance)
            .cloned()
            .unwrap_or((0, String::new()));
        let service_type = ptr_service_by_instance
            .get(&instance)
            .cloned()
            .unwrap_or_else(|| {
                instance
                    .split_once('.')
                    .map(|(_, rest)| rest.to_string())
                    .unwrap_or_default()
            });
        let ipv4 = if host_name.is_empty() {
            None
        } else {
            ipv4_by_host.get(&host_name.to_ascii_lowercase()).copied()
        };
        let txt = txt_by_instance.get(&instance).cloned().unwrap_or_default();
        records.push(MdnsServiceRecord {
            instance_name: instance,
            service_type,
            host_name,
            ipv4,
            port,
            txt,
        });
    }
    records
}

/// Sends an RFC 6762 mDNS PTR query and merges discovered service records until `timeout_ms`.
pub fn discover_mdns_services(service_name: &str, timeout_ms: u64) -> Vec<MdnsServiceRecord> {
    let mut results: Vec<MdnsServiceRecord> = Vec::new();
    let Ok(query) = build_mdns_ptr_query(service_name) else {
        return results;
    };
    let Ok(socket) = UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0)) else {
        return results;
    };
    let _ = socket.set_read_timeout(Some(Duration::from_millis(100)));
    let target = SocketAddrV4::new(MDNS_MULTICAST_ADDR, MDNS_PORT);
    let _ = socket.send_to(&query, target);

    let deadline = Instant::now() + Duration::from_millis(timeout_ms.max(100));
    let mut buf = [0u8; 4096];
    while Instant::now() < deadline {
        match socket.recv_from(&mut buf) {
            Ok((n, _)) => {
                for rec in parse_mdns_response(&buf[..n]) {
                    if let Some(existing) = results
                        .iter_mut()
                        .find(|r| r.instance_name.eq_ignore_ascii_case(&rec.instance_name))
                    {
                        if existing.ipv4.is_none() && rec.ipv4.is_some() {
                            existing.ipv4 = rec.ipv4;
                        }
                        if existing.port == 0 && rec.port != 0 {
                            existing.port = rec.port;
                        }
                        if existing.host_name.is_empty() && !rec.host_name.is_empty() {
                            existing.host_name = rec.host_name;
                        }
                        if existing.txt.is_empty() && !rec.txt.is_empty() {
                            existing.txt = rec.txt;
                        }
                    } else {
                        results.push(rec);
                    }
                }
            }
            Err(ref e) if e.kind() == ErrorKind::WouldBlock || e.kind() == ErrorKind::TimedOut => {}
            Err(_) => break,
        }
    }
    results
}

fn escape_json_str(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for ch in s.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                use std::fmt::Write;
                let _ = write!(out, "\\u{:04x}", c as u32);
            }
            c => out.push(c),
        }
    }
    out
}

pub fn mdns_records_to_json(records: &[MdnsServiceRecord]) -> String {
    let mut out = String::from("[");
    for (i, rec) in records.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push_str("{\"instance\":\"");
        out.push_str(&escape_json_str(&rec.instance_name));
        out.push_str("\",\"service\":\"");
        out.push_str(&escape_json_str(&rec.service_type));
        out.push_str("\",\"host\":\"");
        out.push_str(&escape_json_str(&rec.host_name));
        out.push_str("\",\"ipv4\":");
        if let Some(ip) = rec.ipv4 {
            out.push('"');
            out.push_str(&ip.to_string());
            out.push('"');
        } else {
            out.push_str("null");
        }
        out.push_str(",\"port\":");
        out.push_str(&rec.port.to_string());
        out.push_str(",\"txt\":{");
        for (j, (k, v)) in rec.txt.iter().enumerate() {
            if j > 0 {
                out.push(',');
            }
            out.push('"');
            out.push_str(&escape_json_str(k));
            out.push_str("\":\"");
            out.push_str(&escape_json_str(v));
            out.push('"');
        }
        out.push_str("}}");
    }
    out.push(']');
    out
}
