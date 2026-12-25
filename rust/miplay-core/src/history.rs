//! 1-second audio history retention buffer aligned with HyperOS 2.0
//! `mirror::audioSender::WritePacket` (`libaudiomirror-jni.so @ 0x14be08..0x14beac`,
//! retention constant `0xF4240` = 1,000,000 us).

use std::collections::VecDeque;

pub const DEFAULT_RETENTION_WINDOW_US: u64 = 1_000_000;

#[derive(Debug, Clone)]
pub struct HistoryPacket {
    pub bytes: Vec<u8>,
    pub pts_us: u64,
    pub is_lpcm: bool,
}

pub struct AudioHistoryBuffer {
    retention_window_us: u64,
    packets: VecDeque<HistoryPacket>,
}

impl Default for AudioHistoryBuffer {
    fn default() -> Self {
        Self::new(DEFAULT_RETENTION_WINDOW_US)
    }
}

impl AudioHistoryBuffer {
    pub fn new(retention_window_us: u64) -> Self {
        Self { retention_window_us, packets: VecDeque::new() }
    }

    pub fn append(&mut self, packet: HistoryPacket) {
        let newest_pts = packet.pts_us;
        self.packets.push_back(packet);
        while self.packets.len() >= 2 {
            let oldest_pts = self.packets.front().unwrap().pts_us;
            if newest_pts <= oldest_pts {
                break;
            }
            if newest_pts - oldest_pts < self.retention_window_us {
                break;
            }
            self.packets.pop_front();
        }
    }

    pub fn snapshot_for_late_joiner(&self, max_backfill_us: Option<u64>) -> Vec<HistoryPacket> {
        let Some(last) = self.packets.back() else {
            return Vec::new();
        };
        match max_backfill_us {
            None => self.packets.iter().cloned().collect(),
            Some(limit_us) => self
                .packets
                .iter()
                .filter(|p| last.pts_us >= p.pts_us && last.pts_us - p.pts_us <= limit_us)
                .cloned()
                .collect(),
        }
    }

    pub fn len(&self) -> usize {
        self.packets.len()
    }

    pub fn is_empty(&self) -> bool {
        self.packets.is_empty()
    }

    pub fn clear(&mut self) {
        self.packets.clear();
    }
}
