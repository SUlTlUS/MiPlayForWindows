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
