//! Clock drift and offset estimator aligned with HyperOS 2.0
//! `mirror::LinearRegression`, `mirror::TimerAlgorithm`, and `mirror::ClockSync`.

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct TimerSample {
    pub t1_send_us: i64,
    pub t2_server_recv_us: i64,
    pub t3_server_send_us: i64,
    pub t4_client_recv_us: i64,
}

impl TimerSample {
    pub fn round_trip_us(&self) -> i64 {
        (self.t4_client_recv_us - self.t1_send_us) - (self.t3_server_send_us - self.t2_server_recv_us)
    }

    pub fn offset_us(&self) -> f64 {
        ((self.t2_server_recv_us - self.t1_send_us) + (self.t3_server_send_us - self.t4_client_recv_us)) as f64 / 2.0
    }

    pub fn midpoint_us(&self) -> i64 {
        self.t1_send_us + (self.t4_client_recv_us - self.t1_send_us) / 2
    }
}

pub struct LinearRegression {
    max_window: usize,
    points: Vec<(f64, f64)>,
}

impl LinearRegression {
    pub fn new(max_window: usize) -> Self {
        Self { max_window: max_window.max(2), points: Vec::new() }
    }

    pub fn add_point(&mut self, x: f64, y: f64) {
        if !x.is_finite() || !y.is_finite() {
            return;
        }
        self.points.push((x, y));
        if self.points.len() > self.max_window {
            self.points.remove(0);
        }
    }

    pub fn clear(&mut self) {
        self.points.clear();
    }

    /// Returns `(slope, intercept, r_squared)` if at least 2 points are present.
    pub fn approximate_line(&self) -> Option<(f64, f64, f64)> {
        if self.points.len() < 2 {
            return None;
        }
        let n = self.points.len() as f64;
        let mean_x = self.points.iter().map(|p| p.0).sum::<f64>() / n;
        let mean_y = self.points.iter().map(|p| p.1).sum::<f64>() / n;
        let (mut sxx, mut sxy, mut syy) = (0.0, 0.0, 0.0);
        for &(x, y) in &self.points {
            let dx = x - mean_x;
            let dy = y - mean_y;
            sxx += dx * dx;
            sxy += dx * dy;
            syy += dy * dy;
        }
        if sxx <= 1e-12 {
            let r2 = if syy <= 1e-12 { 1.0 } else { 0.0 };
            return Some((0.0, mean_y, r2));
        }
        let slope = sxy / sxx;
        let intercept = mean_y - slope * mean_x;
        let r2 = if syy <= 1e-12 {
            1.0
        } else {
            let r = sxy / (sxx * syy).sqrt();
            (r * r).clamp(0.0, 1.0)
        };
        Some((slope, intercept, r2))
    }
}

pub struct ClockSync {
    regression: LinearRegression,
    burst: Vec<TimerSample>,
    burst_size: usize,
    anchor_local_us: Option<i64>,
    slope: f64,
    intercept_us: f64,
    manual_offset_us: i64,
    best_rtt_us: i64,
    accepted_count: u64,
}

impl ClockSync {
    pub fn new(regression_window: usize, burst_size: usize) -> Self {
        Self {
            regression: LinearRegression::new(regression_window),
            burst: Vec::new(),
            burst_size: burst_size.max(1),
            anchor_local_us: None,
            slope: 0.0,
            intercept_us: 0.0,
            manual_offset_us: 0,
            best_rtt_us: i64::MAX,
            accepted_count: 0,
        }
    }

    pub fn add_sample(&mut self, sample: TimerSample) {
        if sample.round_trip_us() < 0 {
            return;
        }
        self.burst.push(sample);
        if self.burst.len() >= self.burst_size {
            self.flush_burst();
        }
    }

    pub fn flush_burst(&mut self) {
        if self.burst.is_empty() {
            return;
        }
        let best = *self.burst.iter().min_by_key(|s| s.round_trip_us()).unwrap();
        self.burst.clear();
        let rtt = best.round_trip_us();
        if rtt < self.best_rtt_us {
            self.best_rtt_us = rtt;
        }
        let anchor = *self.anchor_local_us.get_or_insert(best.midpoint_us());
        if self.accepted_count == 0 {
            self.intercept_us = best.offset_us();
        }
        let x = (best.midpoint_us() - anchor) as f64;
        self.regression.add_point(x, best.offset_us());
        self.accepted_count += 1;
        if let Some((slope, intercept, _)) = self.regression.approximate_line() {
            self.slope = slope;
            self.intercept_us = intercept;
        }
    }

    pub fn apply_manual_offset_us(&mut self, delta_us: i64) {
        self.manual_offset_us += delta_us;
    }

    pub fn calculate_synced_time_us(&self, local_time_us: i64) -> i64 {
        let Some(anchor) = self.anchor_local_us else {
            return local_time_us + self.manual_offset_us;
        };
        let x = (local_time_us - anchor) as f64;
        let offset = self.intercept_us + self.slope * x;
        local_time_us + offset.round() as i64 + self.manual_offset_us
    }

    pub fn drift_ppm(&self) -> f64 {
        self.slope * 1_000_000.0
    }

    pub fn best_rtt_us(&self) -> i64 {
        if self.best_rtt_us == i64::MAX { 0 } else { self.best_rtt_us }
    }

    pub fn accepted_count(&self) -> u64 {
        self.accepted_count
    }

    pub fn reset(&mut self) {
        self.regression.clear();
        self.burst.clear();
        self.anchor_local_us = None;
        self.slope = 0.0;
        self.intercept_us = 0.0;
        self.manual_offset_us = 0;
        self.best_rtt_us = i64::MAX;
        self.accepted_count = 0;
    }
}

// --- Official 40-byte little-endian WFD UDP timer packet codec ---

pub const WFD_TIMER_PACKET_LEN: usize = 40;
pub const PROGRAM_CLOCK_RATE: u64 = 90_000;
pub const MICROSECONDS_PER_SECOND: u64 = 1_000_000;
pub const PROGRAM_CLOCK_MODULUS: u64 = 1u64 << 33;
pub const PROGRAM_CLOCK_MODULUS_27MHZ: u128 = (1u128 << 33) * 300;

#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TimerResponseLayout {
    /// ARM64 `TimerService::Sync`: send timestamp at +16, receive timestamp at +24.
    Tablet = 0,
    /// Legacy layout: receive timestamp at +16, send timestamp at +24.
    Legacy = 1,
}

impl TimerResponseLayout {
    pub fn from_u32(value: u32) -> Self {
        match value {
            1 => Self::Legacy,
            _ => Self::Tablet,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WfdTimerPacket {
    pub remote_ts0: u64,
    pub remote_ts1: u64,
    pub source_slot0: u64,
    pub source_slot1: u64,
    pub sequence: u32,
    pub reserved: u32,
}

impl WfdTimerPacket {
    pub fn decode(packet: &[u8]) -> Result<Self, &'static str> {
        if packet.len() != WFD_TIMER_PACKET_LEN {
            return Err("WFD timer packet must be exactly 40 bytes");
        }
        Ok(Self {
            remote_ts0: u64::from_le_bytes(packet[0..8].try_into().unwrap()),
            remote_ts1: u64::from_le_bytes(packet[8..16].try_into().unwrap()),
            source_slot0: u64::from_le_bytes(packet[16..24].try_into().unwrap()),
            source_slot1: u64::from_le_bytes(packet[24..32].try_into().unwrap()),
            sequence: u32::from_le_bytes(packet[32..36].try_into().unwrap()),
            reserved: u32::from_le_bytes(packet[36..40].try_into().unwrap()),
        })
    }

    pub fn encode(&self) -> [u8; WFD_TIMER_PACKET_LEN] {
        let mut out = [0u8; WFD_TIMER_PACKET_LEN];
        out[0..8].copy_from_slice(&self.remote_ts0.to_le_bytes());
        out[8..16].copy_from_slice(&self.remote_ts1.to_le_bytes());
        out[16..24].copy_from_slice(&self.source_slot0.to_le_bytes());
        out[24..32].copy_from_slice(&self.source_slot1.to_le_bytes());
        out[32..36].copy_from_slice(&self.sequence.to_le_bytes());
        out[36..40].copy_from_slice(&self.reserved.to_le_bytes());
        out
    }

    /// Mirrors ARM64 `TimerService::Sync`: copies up to 40 bytes into a zeroed buffer,
    /// writes `source_send_us` at +16 and `source_recv_us` at +24 (little-endian).
    pub fn create_tablet_response(
        request: &[u8],
        source_recv_us: u64,
        source_send_us: u64,
    ) -> Result<[u8; WFD_TIMER_PACKET_LEN], &'static str> {
        if request.is_empty() {
            return Err("WFD timer request must contain at least one byte");
        }
        let mut resp = [0u8; WFD_TIMER_PACKET_LEN];
        let copy_len = request.len().min(WFD_TIMER_PACKET_LEN);
        resp[..copy_len].copy_from_slice(&request[..copy_len]);
        resp[16..24].copy_from_slice(&source_send_us.to_le_bytes());
        resp[24..32].copy_from_slice(&source_recv_us.to_le_bytes());
        Ok(resp)
    }

    /// Legacy 40-byte response: requires exact 40-byte request, writes
    /// `source_recv_us` at +16 and `source_send_us` at +24 (little-endian).
    pub fn create_legacy_response(
        request: &[u8],
        source_recv_us: u64,
        source_send_us: u64,
    ) -> Result<[u8; WFD_TIMER_PACKET_LEN], &'static str> {
        if request.len() != WFD_TIMER_PACKET_LEN {
            return Err("legacy WFD timer request must be exactly 40 bytes");
        }
        let mut resp = [0u8; WFD_TIMER_PACKET_LEN];
        resp.copy_from_slice(request);
        resp[16..24].copy_from_slice(&source_recv_us.to_le_bytes());
        resp[24..32].copy_from_slice(&source_send_us.to_le_bytes());
        Ok(resp)
    }

    pub fn create_response(
        request: &[u8],
        source_recv_us: u64,
        source_send_us: u64,
        layout: TimerResponseLayout,
    ) -> Result<[u8; WFD_TIMER_PACKET_LEN], &'static str> {
        match layout {
            TimerResponseLayout::Tablet => Self::create_tablet_response(request, source_recv_us, source_send_us),
            TimerResponseLayout::Legacy => Self::create_legacy_response(request, source_recv_us, source_send_us),
        }
    }
}

/// Official media-clock conversions matching `MultiMirrorDisplay::updateTimeOffset`
/// and `TSPacketizer::packetize` (90 kHz base + 27 MHz extension).
pub struct WfdMediaClock;

impl WfdMediaClock {
    pub fn create_tablet_time_offset_us(
        server_now_us: u64,
        first_audio_pts_us: u64,
        playback_delay_us: u64,
    ) -> Option<u64> {
        server_now_us.checked_sub(first_audio_pts_us)?.checked_add(playback_delay_us)
    }

    pub fn create_initial_pcr_90khz(
        time_offset_us: u64,
        playback_delay_us: u64,
    ) -> Option<u64> {
        let origin_us = time_offset_us.checked_sub(playback_delay_us)?;
        let whole_s = origin_us / MICROSECONDS_PER_SECOND;
        let rem_us = origin_us % MICROSECONDS_PER_SECOND;
        let unwrapped = whole_s
            .checked_mul(PROGRAM_CLOCK_RATE)?
            .checked_add((rem_us.checked_mul(PROGRAM_CLOCK_RATE)?) / MICROSECONDS_PER_SECOND)?;
        Some(unwrapped % PROGRAM_CLOCK_MODULUS)
    }

    pub fn create_pcr_27mhz(
        monotonic_us: u64,
        playback_delay_us: u64,
    ) -> Option<(u64, u16)> {
        let origin_us = monotonic_us.checked_sub(playback_delay_us)?;
        Some(Self::create_tablet_pcr_27mhz(origin_us))
    }

    pub fn create_tablet_pcr_27mhz(native_now_us: u64) -> (u64, u16) {
        let ticks = ((native_now_us as u128) * 27) % PROGRAM_CLOCK_MODULUS_27MHZ;
        ((ticks / 300) as u64, (ticks % 300) as u16)
    }
}
