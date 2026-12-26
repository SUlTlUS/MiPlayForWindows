//! Pure-`std`, OS-agnostic PCM16 stereo DSP utilities and bounded ring buffer:
//! channel routing, linear resampling, acoustic probe tone generation, and
//! thread-safe fixed-frame buffering with overrun/underrun counters.

use std::collections::VecDeque;
use std::f32::consts::PI;
use std::sync::{Condvar, Mutex};
use std::time::Duration;

#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ChannelRoute {
    Stereo = 0,
    LeftOnly = 1,
    RightOnly = 2,
    MonoMix = 3,
}

impl ChannelRoute {
    pub fn from_u32(value: u32) -> Self {
        match value {
            1 => Self::LeftOnly,
            2 => Self::RightOnly,
            3 => Self::MonoMix,
            _ => Self::Stereo,
        }
    }
}

/// Applies stereo channel routing to 16-bit little-endian interleaved stereo PCM.
pub fn route_pcm16_stereo(input_le: &[u8], route: ChannelRoute) -> Vec<u8> {
    if route == ChannelRoute::Stereo {
        return input_le.to_vec();
    }
    let frame_count = input_le.len() / 4;
    let mut out = Vec::with_capacity(frame_count * 4);
    for frame in input_le.chunks_exact(4) {
        let l = i16::from_le_bytes([frame[0], frame[1]]);
        let r = i16::from_le_bytes([frame[2], frame[3]]);
        let (ol, or) = match route {
            ChannelRoute::Stereo => (l, r),
            ChannelRoute::LeftOnly => (l, l),
            ChannelRoute::RightOnly => (r, r),
            ChannelRoute::MonoMix => {
                let avg = ((l as i32 + r as i32) / 2) as i16;
                (avg, avg)
            }
        };
        out.extend_from_slice(&ol.to_le_bytes());
        out.extend_from_slice(&or.to_le_bytes());
    }
    out
}

/// Pure-`std` linear-interpolation resampler for 16-bit little-endian stereo PCM.
pub fn resample_pcm16_stereo(input_le: &[u8], src_rate: u32, dst_rate: u32) -> Vec<u8> {
    let in_frames = input_le.len() / 4;
    if in_frames == 0 || src_rate == 0 || dst_rate == 0 {
        return Vec::new();
    }
    if src_rate == dst_rate {
        return input_le[..in_frames * 4].to_vec();
    }

    let out_frames = ((in_frames as u64).saturating_mul(dst_rate as u64) + (src_rate as u64 / 2))
        / (src_rate as u64);
    let out_frames = out_frames.max(1) as usize;
    let mut out = Vec::with_capacity(out_frames * 4);
    let step = (src_rate as f64) / (dst_rate as f64);

    for i in 0..out_frames {
        let pos = (i as f64) * step;
        let idx0 = (pos.floor() as usize).min(in_frames - 1);
        let idx1 = (idx0 + 1).min(in_frames - 1);
        let frac = (pos - (idx0 as f64)) as f32;

        let b0 = idx0 * 4;
        let b1 = idx1 * 4;
        let l0 = i16::from_le_bytes([input_le[b0], input_le[b0 + 1]]) as f32;
        let r0 = i16::from_le_bytes([input_le[b0 + 2], input_le[b0 + 3]]) as f32;
        let l1 = i16::from_le_bytes([input_le[b1], input_le[b1 + 1]]) as f32;
        let r1 = i16::from_le_bytes([input_le[b1 + 2], input_le[b1 + 3]]) as f32;

        let l = (l0 + (l1 - l0) * frac).round().clamp(i16::MIN as f32, i16::MAX as f32) as i16;
        let r = (r0 + (r1 - r0) * frac).round().clamp(i16::MIN as f32, i16::MAX as f32) as i16;
        out.extend_from_slice(&l.to_le_bytes());
        out.extend_from_slice(&r.to_le_bytes());
    }
    out
}

/// Generates a Hann-windowed sine burst in 16-bit little-endian stereo PCM for latency probes.
pub fn generate_probe_burst_pcm16_stereo(
    sample_rate: u32,
    freq_hz: f32,
    duration_ms: u32,
    amplitude: f32,
) -> Vec<u8> {
    if sample_rate == 0 || duration_ms == 0 {
        return Vec::new();
    }
    let frames = ((sample_rate as u64) * (duration_ms as u64) / 1000).max(1) as usize;
    let amp = amplitude.clamp(0.0, 1.0) * (i16::MAX as f32);
    let mut out = Vec::with_capacity(frames * 4);
    let denom = (frames.saturating_sub(1)).max(1) as f32;
    for n in 0..frames {
        let t = (n as f32) / (sample_rate as f32);
        let window = 0.5 * (1.0 - (2.0 * PI * (n as f32) / denom).cos());
        let sample = (amp * window * (2.0 * PI * freq_hz * t).sin())
            .round()
            .clamp(i16::MIN as f32, i16::MAX as f32) as i16;
        let bytes = sample.to_le_bytes();
        out.extend_from_slice(&bytes);
        out.extend_from_slice(&bytes);
    }
    out
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct PcmRingStats {
    pub buffered_frames: u64,
    pub buffered_ms: u64,
    pub overruns: u64,
    pub underruns: u64,
    pub frames_written: u64,
    pub frames_read: u64,
}

struct RingInner {
    route: ChannelRoute,
    staging: Vec<u8>,
    staging_pts_us: u64,
    frames: VecDeque<(Vec<u8>, u64)>,
    overruns: u64,
    underruns: u64,
    frames_written: u64,
    frames_read: u64,
}

pub struct PcmRingBuffer {
    frame_bytes: usize,
    sample_rate: u32,
    max_frames: usize,
    inner: Mutex<RingInner>,
    cvar: Condvar,
}

impl PcmRingBuffer {
    pub fn new(frame_bytes: usize, sample_rate: u32, max_frames: usize, route: ChannelRoute) -> Self {
        let fb = frame_bytes.max(4);
        let mf = max_frames.max(1);
        Self {
            frame_bytes: fb,
            sample_rate: sample_rate.max(1),
            max_frames: mf,
            inner: Mutex::new(RingInner {
                route,
                staging: Vec::with_capacity(fb * 2),
                staging_pts_us: 0,
                frames: VecDeque::with_capacity(mf),
                overruns: 0,
                underruns: 0,
                frames_written: 0,
                frames_read: 0,
            }),
            cvar: Condvar::new(),
        }
    }

    pub fn set_route(&self, route: ChannelRoute) {
        if let Ok(mut g) = self.inner.lock() {
            g.route = route;
        }
    }

    pub fn write_pcm(&self, pcm16_le: &[u8], pts_us: u64) {
        if pcm16_le.is_empty() {
            return;
        }
        let Ok(mut g) = self.inner.lock() else { return };
        let routed = route_pcm16_stereo(pcm16_le, g.route);
        if g.staging.is_empty() {
            g.staging_pts_us = pts_us;
        }
        g.staging.extend_from_slice(&routed);

        let frame_duration_us =
            ((self.frame_bytes / 4) as u64).saturating_mul(1_000_000) / (self.sample_rate as u64);
        let mut emitted = false;
        while g.staging.len() >= self.frame_bytes {
            let chunk: Vec<u8> = g.staging.drain(..self.frame_bytes).collect();
            let fpts = g.staging_pts_us;
            g.staging_pts_us = g.staging_pts_us.saturating_add(frame_duration_us);
            if g.frames.len() >= self.max_frames {
                g.frames.pop_front();
                g.overruns = g.overruns.saturating_add(1);
            }
            g.frames.push_back((chunk, fpts));
            g.frames_written = g.frames_written.saturating_add(1);
            emitted = true;
        }
        if emitted {
            self.cvar.notify_one();
        }
    }

    /// Reads the next fixed-size PCM frame, or returns a zeroed silence frame on timeout.
    /// Returns `(bytes, pts_us, was_underrun)`.
    pub fn read_frame_or_silence(&self, timeout: Duration) -> (Vec<u8>, u64, bool) {
        let Ok(mut g) = self.inner.lock() else {
            return (vec![0u8; self.frame_bytes], 0, true);
        };
        if g.frames.is_empty() {
            if let Ok((guard, _)) = self.cvar.wait_timeout(g, timeout) {
                g = guard;
            } else {
                return (vec![0u8; self.frame_bytes], 0, true);
            }
        }
        if let Some((frame, pts)) = g.frames.pop_front() {
            g.frames_read = g.frames_read.saturating_add(1);
            (frame, pts, false)
        } else {
            g.underruns = g.underruns.saturating_add(1);
            (vec![0u8; self.frame_bytes], 0, true)
        }
    }

    pub fn stats(&self) -> PcmRingStats {
        let Ok(g) = self.inner.lock() else {
            return PcmRingStats::default();
        };
        let buffered_frames = g.frames.len() as u64;
        let samples_per_frame = (self.frame_bytes / 4) as u64;
        let buffered_ms = buffered_frames
            .saturating_mul(samples_per_frame)
            .saturating_mul(1000)
            / (self.sample_rate as u64);
        PcmRingStats {
            buffered_frames,
            buffered_ms,
            overruns: g.overruns,
            underruns: g.underruns,
            frames_written: g.frames_written,
            frames_read: g.frames_read,
        }
    }

    pub fn clear(&self) {
        if let Ok(mut g) = self.inner.lock() {
            g.staging.clear();
            g.frames.clear();
        }
    }
}
