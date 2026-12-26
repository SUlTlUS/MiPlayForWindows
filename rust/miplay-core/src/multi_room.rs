//! Multi-room broadcast hub aligned with HyperOS 2.0 `mirror::MultiMirrorDisplay`
//! and `mirror::audioSender::WritePacket` (`IsFirstWrite()` 1-second replay).

use crate::audio_formats::AudioEncodeType;
use crate::history::{AudioHistoryBuffer, HistoryPacket};
use crate::session::{EngineState, MiPlayEngineStats, MiPlayStreamEngine};

struct HubMember {
    id: u64,
    engine: MiPlayStreamEngine,
    first_write_done: bool,
}

pub struct MiPlayMultiRoomHub {
    aac_history: AudioHistoryBuffer,
    lpcm_history: AudioHistoryBuffer,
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
            aac_history: AudioHistoryBuffer::default(),
            lpcm_history: AudioHistoryBuffer::default(),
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

    pub fn get_member_mut(&mut self, id: u64) -> Option<&mut MiPlayStreamEngine> {
        self.members.iter_mut().find(|m| m.id == id).map(|m| &mut m.engine)
    }

    pub fn member_state(&self, id: u64) -> Option<u32> {
        self.members.iter().find(|m| m.id == id).map(|m| m.engine.stats().state)
    }

    pub fn member_stats(&self, id: u64) -> Option<MiPlayEngineStats> {
        self.members.iter().find(|m| m.id == id).map(|m| m.engine.stats())
    }

    /// Broadcasts an ADTS access unit to streaming AAC members, replaying recent
    /// AAC history packets once to any newly joined AAC member (`IsFirstWrite()`).
    pub fn broadcast_adts(&mut self, adts: &[u8], pts_us: u64) -> usize {
        let replay = self.aac_history.snapshot_for_late_joiner(Some(self.late_join_backfill_us));
        self.aac_history.append(HistoryPacket {
            bytes: adts.to_vec(),
            pts_us,
            is_lpcm: false,
        });

        let mut delivered = 0usize;
        for member in &mut self.members {
            let st = member.engine.stats();
            if st.state != EngineState::Streaming as u32
                || st.negotiated_encode_type != AudioEncodeType::Aac as u32
            {
                continue;
            }
            if !member.first_write_done {
                for hist in &replay {
                    let _ = member.engine.push_adts(&hist.bytes, hist.pts_us);
                }
                member.first_write_done = true;
            }
            if member.engine.push_adts(adts, pts_us).is_ok() {
                delivered += 1;
            }
        }
        delivered
    }

    /// Broadcasts a 16-bit little-endian stereo PCM frame to streaming LPCM members,
    /// replaying recent LPCM history packets once to any newly joined LPCM member.
    pub fn broadcast_pcm16(&mut self, pcm16_le: &[u8], sample_rate: u32, pts_us: u64) -> usize {
        let replay = self.lpcm_history.snapshot_for_late_joiner(Some(self.late_join_backfill_us));
        self.lpcm_history.append(HistoryPacket {
            bytes: pcm16_le.to_vec(),
            pts_us,
            is_lpcm: true,
        });

        let mut delivered = 0usize;
        for member in &mut self.members {
            let st = member.engine.stats();
            if st.state != EngineState::Streaming as u32
                || st.negotiated_encode_type != AudioEncodeType::Lpcm as u32
            {
                continue;
            }
            if !member.first_write_done {
                for hist in &replay {
                    let _ = member.engine.push_pcm16(&hist.bytes, sample_rate, hist.pts_us);
                }
                member.first_write_done = true;
            }
            if member.engine.push_pcm16(pcm16_le, sample_rate, pts_us).is_ok() {
                delivered += 1;
            }
        }
        delivered
    }

    pub fn update_time_offset_all(&self, offset_us: u64) -> usize {
        let mut updated = 0usize;
        for member in &self.members {
            if member.engine.update_time_offset_us(offset_us).is_ok() {
                updated += 1;
            }
        }
        updated
    }

    pub fn update_member_time_offset(&self, id: u64, offset_us: u64) -> Result<(), String> {
        self.members
            .iter()
            .find(|m| m.id == id)
            .ok_or_else(|| "member not found".to_string())?
            .engine
            .update_time_offset_us(offset_us)
    }

    pub fn set_member_volume(&self, id: u64, volume: u32) -> Result<(), String> {
        self.members
            .iter()
            .find(|m| m.id == id)
            .ok_or_else(|| "member not found".to_string())?
            .engine
            .set_volume(volume)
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
        self.aac_history.clear();
        self.lpcm_history.clear();
    }
}
