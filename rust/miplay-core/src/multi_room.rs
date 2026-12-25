//! Multi-room broadcast hub aligned with HyperOS 2.0 `mirror::MultiMirrorDisplay`
//! and `mirror::audioSender::WritePacket` (`IsFirstWrite()` 1-second replay).

use crate::history::{AudioHistoryBuffer, HistoryPacket};
use crate::session::{EngineState, MiPlayStreamEngine};

struct HubMember {
    id: u64,
    engine: MiPlayStreamEngine,
    first_write_done: bool,
}

pub struct MiPlayMultiRoomHub {
    history: AudioHistoryBuffer,
    members: Vec<HubMember>,
    late_join_backfill_us: u64,
}

impl Default for MiPlayMultiRoomHub {
    fn default() -> Self {
        Self::new(250_000)
    }
}

impl MiPlayMultiRoomHub {
    pub fn new(late_join_backfill_us: u64) -> Self {
        Self {
            history: AudioHistoryBuffer::default(),
            members: Vec::new(),
            late_join_backfill_us,
        }
    }

    pub fn add_member(&mut self, id: u64, engine: MiPlayStreamEngine) {
        self.members.push(HubMember {
            id,
            engine,
            first_write_done: false,
        });
    }

    pub fn remove_member(&mut self, id: u64) -> Option<MiPlayStreamEngine> {
        let idx = self.members.iter().position(|m| m.id == id)?;
        Some(self.members.remove(idx).engine)
    }

    pub fn member_count(&self) -> usize {
        self.members.len()
    }

    /// Broadcasts an ADTS access unit to all streaming members, replaying recent
    /// history packets once to any newly joined member (`IsFirstWrite()`).
    pub fn broadcast_adts(&mut self, adts: &[u8], pts_us: u64) -> usize {
        let replay = self.history.snapshot_for_late_joiner(Some(self.late_join_backfill_us));
        self.history.append(HistoryPacket {
            bytes: adts.to_vec(),
            pts_us,
            is_lpcm: false,
        });

        let mut delivered = 0usize;
        for member in &mut self.members {
            if member.engine.stats().state != EngineState::Streaming as u32 {
                continue;
            }
            if !member.first_write_done {
                for hist in &replay {
                    if !hist.is_lpcm {
                        let _ = member.engine.push_adts(&hist.bytes, hist.pts_us);
                    }
                }
                member.first_write_done = true;
            }
            if member.engine.push_adts(adts, pts_us).is_ok() {
                delivered += 1;
            }
        }
        delivered
    }

    /// Broadcasts a 16-bit little-endian stereo PCM frame to all streaming members,
    /// replaying recent history packets once to any newly joined member.
    pub fn broadcast_pcm16(&mut self, pcm16_le: &[u8], sample_rate: u32, pts_us: u64) -> usize {
        let replay = self.history.snapshot_for_late_joiner(Some(self.late_join_backfill_us));
        self.history.append(HistoryPacket {
            bytes: pcm16_le.to_vec(),
            pts_us,
            is_lpcm: true,
        });

        let mut delivered = 0usize;
        for member in &mut self.members {
            if member.engine.stats().state != EngineState::Streaming as u32 {
                continue;
            }
            if !member.first_write_done {
                for hist in &replay {
                    if hist.is_lpcm {
                        let _ = member.engine.push_pcm16(&hist.bytes, sample_rate, hist.pts_us);
                    }
                }
                member.first_write_done = true;
            }
            if member.engine.push_pcm16(pcm16_le, sample_rate, pts_us).is_ok() {
                delivered += 1;
            }
        }
        delivered
    }

    pub fn pause_all(&self) {
        for member in &self.members {
            let _ = member.engine.pause();
        }
    }

    pub fn resume_all(&self) {
        for member in &self.members {
            let _ = member.engine.resume();
        }
    }

    pub fn stop_all(&mut self) {
        for member in &mut self.members {
            member.engine.stop();
        }
        self.members.clear();
        self.history.clear();
    }
}
