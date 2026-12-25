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
