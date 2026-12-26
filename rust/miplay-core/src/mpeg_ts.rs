//! MPEG-TS audio muxer (AAC-LC, HyperOS 2.0 LPCM, AAC-ELD, FLAC, LHDC)
//! and RTP/TCP interleaved packetizer.

use crate::audio_formats::AudioEncodeType;

pub const TS_PACKET_LENGTH: usize = 188;
pub const TS_PACKETS_PER_RTP: usize = 7;

pub const PAT_PID: u16 = 0x0000;
pub const PMT_PID: u16 = 0x0100;
pub const PCR_PID: u16 = 0x1000;
pub const AUDIO_PID: u16 = 0x1100;
pub const PROGRAM_NUMBER: u16 = 1;

pub const AAC_STREAM_TYPE: u8 = 0x0F;
pub const LPCM_STREAM_TYPE: u8 = 0x83;
pub const AAC_ELD_STREAM_TYPE: u8 = 0x8C;
pub const FLAC_STREAM_TYPE: u8 = 0x91;
pub const LHDC_STREAM_TYPE: u8 = 0x93;

pub const AUDIO_STREAM_ID: u8 = 0xC0;
pub const PRIVATE_STREAM_1_ID: u8 = 0xBD;
pub const WFD_LPCM_FRAME_BYTES: usize = 320;

pub const RTP_PAYLOAD_TYPE_MP2T: u8 = 33;
pub const DEFAULT_SSRC: u32 = 0xDEAD_BEEF;
pub const FIRST_PERIODIC_TABLE_AU: u64 = 13;
pub const PERIODIC_TABLE_AU_INTERVAL: u64 = 5;
pub const ADTS_HEADER_LEN: usize = 7;

/// Canonical 48 kHz stereo MPEG-2 AAC-LC silent access unit from the rooted capture.
pub const AAC_SILENCE_48K_STEREO: [u8; 13] = [
    0xFF, 0xF9, 0x4C, 0x80, 0x01, 0xBF, 0xFC, 0x21, 0x10, 0x04, 0x60, 0x8C, 0x1C,
];

#[inline]
pub fn should_include_program_tables(au_index: u64) -> bool {
    au_index == 0
        || (au_index >= FIRST_PERIODIC_TABLE_AU
            && (au_index - FIRST_PERIODIC_TABLE_AU) % PERIODIC_TABLE_AU_INTERVAL == 0)
}

pub fn write_adts_header(
    dst: &mut [u8],
    complete_frame_len: usize,
    sample_rate: u32,
) -> Result<(), &'static str> {
    if dst.len() < ADTS_HEADER_LEN {
        return Err("ADTS destination buffer too short");
    }
    if !(ADTS_HEADER_LEN..=0x1FFF).contains(&complete_frame_len) {
        return Err("ADTS frame length out of 13-bit range");
    }
    let freq_idx: u8 = match sample_rate {
        96_000 => 0,
        48_000 => 3,
        44_100 => 4,
        32_000 => 5,
        24_000 => 6,
        22_050 => 7,
        16_000 => 8,
        11_025 => 10,
        8_000 => 11,
        _ => return Err("unsupported ADTS sample rate"),
    };
    dst[0] = 0xFF;
    dst[1] = 0xF9;
    dst[2] = 0x40 | (freq_idx << 2);
    dst[3] = 0x80 | ((complete_frame_len >> 11) as u8);
    dst[4] = ((complete_frame_len & 0x7FF) >> 3) as u8;
    dst[5] = (((complete_frame_len & 0x07) << 5) as u8) | 0x1F;
    dst[6] = 0xFC;
    Ok(())
}

/// Normalizes a complete AAC-LC stereo ADTS frame (48 kHz or 44.1 kHz, MPEG-2/4, with or
/// without CRC) to the canonical 7-byte MPEG-2 `0xFF 0xF9` ADTS header shape.
pub fn normalize_adts_frame(adts: &[u8]) -> Result<Vec<u8>, &'static str> {
    if adts.len() < ADTS_HEADER_LEN || adts[0] != 0xFF || (adts[1] & 0xF6) != 0xF0 {
        return Err("invalid ADTS sync header");
    }
    let header_len = if (adts[1] & 1) != 0 { 7 } else { 9 };
    let frame_len =
        (((adts[3] & 0x03) as usize) << 11) | ((adts[4] as usize) << 3) | ((adts[5] >> 5) as usize);
    let profile = adts[2] >> 6;
    let freq_idx = (adts[2] >> 2) & 0x0F;
    let channels = ((adts[2] & 0x01) << 2) | (adts[3] >> 6);
    let sample_rate = match freq_idx {
        3 => 48_000,
        4 => 44_100,
        _ => return Err("ADTS sample rate must be 48000 or 44100 Hz"),
    };
    if frame_len != adts.len() || adts.len() < header_len || profile != 1 || channels != 2 {
        return Err("ADTS frame must be a complete AAC-LC stereo access unit");
    }
    let payload = &adts[header_len..];
    let total_len = ADTS_HEADER_LEN + payload.len();
    let mut out = vec![0u8; total_len];
    write_adts_header(&mut out, total_len, sample_rate)?;
    out[ADTS_HEADER_LEN..].copy_from_slice(payload);
    Ok(out)
}

/// Incremental ADTS byte-stream parser producing normalized MPEG-2 AAC-LC frames.
#[derive(Default)]
pub struct AdtsStreamParser {
    pending: Vec<u8>,
}

impl AdtsStreamParser {
    pub fn new() -> Self {
        Self { pending: Vec::with_capacity(8 * 1024) }
    }

    pub fn pending_len(&self) -> usize {
        self.pending.len()
    }

    pub fn push(&mut self, bytes: &[u8]) -> Result<Vec<Vec<u8>>, &'static str> {
        self.pending.extend_from_slice(bytes);
        let mut units = Vec::new();
        let mut offset = 0usize;
        while self.pending.len() - offset >= ADTS_HEADER_LEN {
            let frame = &self.pending[offset..];
            if frame[0] != 0xFF || (frame[1] & 0xF6) != 0xF0 {
                return Err("ADTS stream lost synchronization");
            }
            let header_len = if (frame[1] & 1) != 0 { 7 } else { 9 };
            let frame_len = (((frame[3] & 0x03) as usize) << 11)
                | ((frame[4] as usize) << 3)
                | ((frame[5] >> 5) as usize);
            if frame_len < header_len || frame_len > 0x1FFF {
                return Err("ADTS frame length outside 13-bit boundary");
            }
            if frame.len() < frame_len {
                break;
            }
            units.push(normalize_adts_frame(&frame[..frame_len])?);
            offset += frame_len;
        }
        if offset > 0 {
            self.pending.drain(..offset);
        }
        Ok(units)
    }
}

pub struct MpegTsAudioMuxer {
    pat_cc: u8,
    pmt_cc: u8,
    audio_cc: u8,
}

impl Default for MpegTsAudioMuxer {
    fn default() -> Self {
        Self::new()
    }
}

impl MpegTsAudioMuxer {
    pub fn new() -> Self {
        Self { pat_cc: 1, pmt_cc: 1, audio_cc: 0 }
    }

    pub fn new_with_continuity(pat_cc: u8, pmt_cc: u8, audio_cc: u8) -> Self {
        Self {
            pat_cc: pat_cc & 0x0F,
            pmt_cc: pmt_cc & 0x0F,
            audio_cc: audio_cc & 0x0F,
        }
    }

    pub fn mux_adts_access_unit(
        &mut self,
        adts: &[u8],
        pts_90khz: u64,
        pcr_90khz: Option<u64>,
        pcr_ext: u16,
    ) -> Result<Vec<u8>, &'static str> {
        if adts.len() < ADTS_HEADER_LEN || adts[0] != 0xFF || (adts[1] & 0xF0) != 0xF0 {
            return Err("invalid ADTS access unit");
        }
        if pcr_ext >= 300 {
            return Err("pcr_ext out of range");
        }
        let normalized = normalize_adts_frame(adts);
        let au_bytes = match &normalized {
            Ok(norm) => norm.as_slice(),
            Err(_) => adts,
        };
        let pes = build_adts_pes(au_bytes, pts_90khz)?;
        let mut out = Vec::with_capacity(((pes.len() / 184) + 5) * TS_PACKET_LENGTH);
        if let Some(pcr) = pcr_90khz {
            self.write_pat(&mut out);
            self.write_aac_pmt(&mut out);
            write_pcr(&mut out, pcr, pcr_ext);
        }
        self.packetize_pes(&pes, &mut out);
        Ok(out)
    }

    /// Muxes an already AES-128-CBC encrypted AAC-LC access unit with the official
    /// HyperOS 2.0 PES header extension (`0x84 0x81 0x18 ... 0x8E <16B IV> 0xFF 0xFF`).
    /// Skips ADTS syncword checks because `encrypted_payload` is ciphertext.
    pub fn mux_adts_access_unit_encrypted(
        &mut self,
        encrypted_payload: &[u8],
        iv: &[u8; 16],
        pts_90khz: u64,
        pcr_90khz: Option<u64>,
        pcr_ext: u16,
    ) -> Result<Vec<u8>, &'static str> {
        if encrypted_payload.is_empty() {
            return Err("encrypted AAC payload must not be empty");
        }
        if pcr_ext >= 300 {
            return Err("pcr_ext out of range");
        }
        let pes = build_generic_pes_with_iv(AUDIO_STREAM_ID, encrypted_payload, pts_90khz, Some(iv))?;
        let mut out = Vec::with_capacity(((pes.len() / 184) + 5) * TS_PACKET_LENGTH);
        if let Some(pcr) = pcr_90khz {
            self.write_pat(&mut out);
            self.write_aac_pmt(&mut out);
            write_pcr(&mut out, pcr, pcr_ext);
        }
        self.packetize_pes(&pes, &mut out);
        Ok(out)
    }

    /// HyperOS 2.0 `TSPacketizer` LPCM muxing:
    /// - PMT `stream_type = 0x83`, descriptor `{ 0x83, 0x02, 0x26 (44.1k) | 0x46 (48k), 0x2F }`
    /// - PES `stream_id = 0xBD`, subheader `{ 0xA0, frame_count, 0x00, 0x00 }`
    /// - Big-endian 16-bit stereo PCM samples
    pub fn mux_lpcm_access_unit(
        &mut self,
        pcm16_le: &[u8],
        sample_rate: u32,
        pts_90khz: u64,
        pcr_90khz: Option<u64>,
        pcr_ext: u16,
    ) -> Result<Vec<u8>, &'static str> {
        if sample_rate != 44_100 && sample_rate != 48_000 {
            return Err("WFD LPCM supports 44100 or 48000 Hz");
        }
        if pcm16_le.is_empty() || (pcm16_le.len() % 4) != 0 {
            return Err("LPCM input must contain complete stereo 16-bit frames");
        }
        if pcr_ext >= 300 {
            return Err("pcr_ext out of range");
        }
        let pes = build_lpcm_pes(pcm16_le, sample_rate, pts_90khz)?;
        let mut out = Vec::with_capacity(((pes.len() / 184) + 5) * TS_PACKET_LENGTH);
        if let Some(pcr) = pcr_90khz {
            self.write_pat(&mut out);
            self.write_lpcm_pmt(&mut out, sample_rate);
            write_pcr(&mut out, pcr, pcr_ext);
        }
        self.packetize_pes(&pes, &mut out);
        Ok(out)
    }

    /// Official HyperOS 2.0 `mirror::MirrorIO::addPcmHead` / `ElementaryStreamQueue::dequeueAccessUnitPCMAudio`
    /// V2 LPCM muxing (`wfd_audio_codecs_v2: 0 1`):
    /// - PMT `stream_type = 0x83`, descriptor `{ 0x83, 0x02, 0x26 (44.1k) | 0x46 (48k), 0x2F }`
    /// - PES `stream_id = 0xBD`
    /// - Payload: `0xFF` + `flags` (`0x03` config+data | `0x02` data) + optional 14-byte config block +
    ///   16-byte data block (`len=16`, `pcm_len`, `pts_us`) + raw little-endian 16-bit stereo PCM.
    #[allow(clippy::too_many_arguments)]
    pub fn mux_xiaomi_v2_lpcm_access_unit(
        &mut self,
        pcm16_le: &[u8],
        sample_rate: u32,
        channels: u8,
        bits_per_sample: u8,
        pts_us: u64,
        include_config: bool,
        pcr_90khz: Option<u64>,
        pcr_ext: u16,
    ) -> Result<Vec<u8>, &'static str> {
        if sample_rate != 44_100 && sample_rate != 48_000 {
            return Err("HyperOS V2 LPCM supports 44100 or 48000 Hz");
        }
        if pcm16_le.is_empty() || (pcm16_le.len() % 4) != 0 {
            return Err("LPCM input must contain complete stereo 16-bit frames");
        }
        if pcr_ext >= 300 {
            return Err("pcr_ext out of range");
        }
        let pts_90khz = (pts_us.saturating_mul(9)) / 100;
        let payload = build_xiaomi_v2_lpcm_payload(
            pcm16_le,
            sample_rate,
            channels,
            bits_per_sample,
            pts_us,
            include_config,
        );
        let pes = build_generic_pes(PRIVATE_STREAM_1_ID, &payload, pts_90khz)?;
        let mut out = Vec::with_capacity(((pes.len() / 184) + 5) * TS_PACKET_LENGTH);
        if let Some(pcr) = pcr_90khz {
            self.write_pat(&mut out);
            self.write_lpcm_pmt(&mut out, sample_rate);
            write_pcr(&mut out, pcr, pcr_ext);
        }
        self.packetize_pes(&pes, &mut out);
        Ok(out)
    }

    /// Unified HyperOS 2.0 `TSPacketizer` muxing entry point supporting AAC-LC (`0x0F`),
    /// LPCM (`0x83`), AAC-ELD (`0x8C`), FLAC (`0x91`), and LHDC (`0x93`).
    pub fn mux_codec_access_unit(
        &mut self,
        encode_type: AudioEncodeType,
        payload: &[u8],
        sample_rate: u32,
        pts_90khz: u64,
        pcr_90khz: Option<u64>,
        pcr_ext: u16,
    ) -> Result<Vec<u8>, &'static str> {
        match encode_type {
            AudioEncodeType::Aac => self.mux_adts_access_unit(payload, pts_90khz, pcr_90khz, pcr_ext),
            AudioEncodeType::Lpcm => {
                self.mux_lpcm_access_unit(payload, sample_rate, pts_90khz, pcr_90khz, pcr_ext)
            }
            AudioEncodeType::AacEld => self.mux_extended_codec(
                AAC_ELD_STREAM_TYPE,
                AUDIO_STREAM_ID,
                payload,
                pts_90khz,
                pcr_90khz,
                pcr_ext,
            ),
            AudioEncodeType::Flac => self.mux_extended_codec(
                FLAC_STREAM_TYPE,
                PRIVATE_STREAM_1_ID,
                payload,
                pts_90khz,
                pcr_90khz,
                pcr_ext,
            ),
            AudioEncodeType::Lhdc => self.mux_extended_codec(
                LHDC_STREAM_TYPE,
                PRIVATE_STREAM_1_ID,
                payload,
                pts_90khz,
                pcr_90khz,
                pcr_ext,
            ),
            AudioEncodeType::Opus => Err("Opus MPEG-TS muxing is not supported"),
        }
    }

    fn mux_extended_codec(
        &mut self,
        stream_type: u8,
        stream_id: u8,
        payload: &[u8],
        pts_90khz: u64,
        pcr_90khz: Option<u64>,
        pcr_ext: u16,
    ) -> Result<Vec<u8>, &'static str> {
        self.mux_extended_codec_with_iv(stream_type, stream_id, payload, pts_90khz, pcr_90khz, pcr_ext, None)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn mux_extended_codec_with_iv(
        &mut self,
        stream_type: u8,
        stream_id: u8,
        payload: &[u8],
        pts_90khz: u64,
        pcr_90khz: Option<u64>,
        pcr_ext: u16,
        encryption_iv: Option<&[u8; 16]>,
    ) -> Result<Vec<u8>, &'static str> {
        if payload.is_empty() {
            return Err("codec access unit must not be empty");
        }
        if pcr_ext >= 300 {
            return Err("pcr_ext out of range");
        }
        let pes = build_generic_pes_with_iv(stream_id, payload, pts_90khz, encryption_iv)?;
        let mut out = Vec::with_capacity(((pes.len() / 184) + 5) * TS_PACKET_LENGTH);
        if let Some(pcr) = pcr_90khz {
            self.write_pat(&mut out);
            self.write_simple_pmt(&mut out, stream_type);
            write_pcr(&mut out, pcr, pcr_ext);
        }
        self.packetize_pes(&pes, &mut out);
        Ok(out)
    }

    fn write_pat(&mut self, out: &mut Vec<u8>) {
        let mut section = [0u8; 16];
        section[0] = 0x00;
        section[1] = 0xB0;
        section[2] = 0x0D;
        section[3..5].copy_from_slice(&0u16.to_be_bytes());
        section[5] = 0xC3;
        section[6] = 0;
        section[7] = 0;
        section[8..10].copy_from_slice(&PROGRAM_NUMBER.to_be_bytes());
        section[10] = 0xE0 | ((PMT_PID >> 8) as u8);
        section[11] = (PMT_PID & 0xFF) as u8;
        let crc = mpeg_crc32(&section[..12]);
        section[12..16].copy_from_slice(&crc.to_be_bytes());
        write_psi_packet(out, PAT_PID, &section, &mut self.pat_cc);
    }

    fn write_aac_pmt(&mut self, out: &mut Vec<u8>) {
        self.write_simple_pmt(out, AAC_STREAM_TYPE);
    }

    fn write_simple_pmt(&mut self, out: &mut Vec<u8>, stream_type: u8) {
        let mut section = [0u8; 21];
        section[0] = 0x02;
        section[1] = 0xB0;
        section[2] = 0x12;
        section[3..5].copy_from_slice(&PROGRAM_NUMBER.to_be_bytes());
        section[5] = 0xC3;
        section[6] = 0;
        section[7] = 0;
        section[8] = 0xE0 | ((PCR_PID >> 8) as u8);
        section[9] = (PCR_PID & 0xFF) as u8;
        section[10] = 0xF0;
        section[11] = 0;
        section[12] = stream_type;
        section[13] = 0xE0 | ((AUDIO_PID >> 8) as u8);
        section[14] = (AUDIO_PID & 0xFF) as u8;
        section[15] = 0xF0;
        section[16] = 0;
        let crc = mpeg_crc32(&section[..17]);
        section[17..21].copy_from_slice(&crc.to_be_bytes());
        write_psi_packet(out, PMT_PID, &section, &mut self.pmt_cc);
    }

    fn write_lpcm_pmt(&mut self, out: &mut Vec<u8>, sample_rate: u32) {
        let mut section = [0u8; 25];
        section[0] = 0x02;
        section[1] = 0xB0;
        section[2] = 0x16;
        section[3..5].copy_from_slice(&PROGRAM_NUMBER.to_be_bytes());
        section[5] = 0xC3;
        section[6] = 0;
        section[7] = 0;
        section[8] = 0xE0 | ((PCR_PID >> 8) as u8);
        section[9] = (PCR_PID & 0xFF) as u8;
        section[10] = 0xF0;
        section[11] = 0;
        section[12] = LPCM_STREAM_TYPE;
        section[13] = 0xE0 | ((AUDIO_PID >> 8) as u8);
        section[14] = (AUDIO_PID & 0xFF) as u8;
        section[15] = 0xF0;
        section[16] = 4;
        section[17] = 0x83;
        section[18] = 0x02;
        section[19] = if sample_rate == 44_100 { 0x26 } else { 0x46 };
        section[20] = 0x2F;
        let crc = mpeg_crc32(&section[..21]);
        section[21..25].copy_from_slice(&crc.to_be_bytes());
        write_psi_packet(out, PMT_PID, &section, &mut self.pmt_cc);
    }

    fn packetize_pes(&mut self, pes: &[u8], out: &mut Vec<u8>) {
        let mut offset = 0usize;
        let mut first = true;
        while offset < pes.len() {
            let payload_len = (pes.len() - offset).min(184);
            let mut pkt = [0xFFu8; TS_PACKET_LENGTH];
            if payload_len == 184 {
                write_ts_header(&mut pkt, AUDIO_PID, first, 1, self.audio_cc);
                pkt[4..].copy_from_slice(&pes[offset..offset + payload_len]);
            } else {
                write_ts_header(&mut pkt, AUDIO_PID, first, 3, self.audio_cc);
                let adapt_len = 183 - payload_len;
                pkt[4] = adapt_len as u8;
                if adapt_len > 0 {
                    pkt[5] = 0;
                }
                let start = 5 + adapt_len;
                pkt[start..start + payload_len].copy_from_slice(&pes[offset..offset + payload_len]);
            }
            out.extend_from_slice(&pkt);
            self.audio_cc = (self.audio_cc + 1) & 0x0F;
            offset += payload_len;
            first = false;
        }
    }
}

pub struct RtpTcpPacketizer {
    sequence: u16,
    ssrc: u32,
}

impl RtpTcpPacketizer {
    pub fn new(initial_sequence: u16, ssrc: u32) -> Self {
        Self { sequence: initial_sequence, ssrc }
    }

    /// Splits a complete MPEG-TS buffer into RTSP interleaved `$` frames
    /// (channel 0), each carrying 1..=7 TS packets inside one RTP packet.
    /// The RTP marker bit (`0x80`) is set on the final fragment only.
    pub fn packetize_interleaved(&mut self, ts: &[u8], rtp_timestamp_90khz: u32) -> Vec<Vec<u8>> {
        let mut frames = Vec::new();
        let max_payload = TS_PACKETS_PER_RTP * TS_PACKET_LENGTH;
        let chunk_count = ts.chunks(max_payload).len();
        for (idx, chunk) in ts.chunks(max_payload).enumerate() {
            let is_last = idx + 1 == chunk_count;
            let rtp_len = 12 + chunk.len();
            let mut frame = Vec::with_capacity(4 + rtp_len);
            frame.push(0x24); // '$'
            frame.push(0x00); // RTP channel 0
            frame.extend_from_slice(&(rtp_len as u16).to_be_bytes());
            // RTP header
            frame.push(0x80); // V=2
            frame.push((if is_last { 0x80 } else { 0 }) | RTP_PAYLOAD_TYPE_MP2T);
            frame.extend_from_slice(&self.sequence.to_be_bytes());
            frame.extend_from_slice(&rtp_timestamp_90khz.to_be_bytes());
            frame.extend_from_slice(&self.ssrc.to_be_bytes());
            frame.extend_from_slice(chunk);
            self.sequence = self.sequence.wrapping_add(1);
            frames.push(frame);
        }
        frames
    }
}

fn write_psi_packet(out: &mut Vec<u8>, pid: u16, section: &[u8], cc: &mut u8) {
    let mut pkt = [0xFFu8; TS_PACKET_LENGTH];
    write_ts_header(&mut pkt, pid, true, 1, *cc);
    pkt[4] = 0; // pointer_field
    pkt[5..5 + section.len()].copy_from_slice(section);
    out.extend_from_slice(&pkt);
    *cc = (*cc + 1) & 0x0F;
}

fn write_pcr(out: &mut Vec<u8>, pcr_90khz: u64, ext: u16) {
    let mut pkt = [0xFFu8; TS_PACKET_LENGTH];
    write_ts_header(&mut pkt, PCR_PID, true, 2, 0);
    pkt[4] = 183;
    pkt[5] = 0x10;
    let base = pcr_90khz & 0x1_FFFF_FFFF;
    pkt[6] = (base >> 25) as u8;
    pkt[7] = (base >> 17) as u8;
    pkt[8] = (base >> 9) as u8;
    pkt[9] = (base >> 1) as u8;
    pkt[10] = (((base & 1) << 7) as u8) | 0x7E | ((ext >> 8) as u8);
    pkt[11] = (ext & 0xFF) as u8;
    out.extend_from_slice(&pkt);
}

fn build_adts_pes(adts: &[u8], pts_90khz: u64) -> Result<Vec<u8>, &'static str> {
    build_generic_pes(AUDIO_STREAM_ID, adts, pts_90khz)
}

fn build_generic_pes(stream_id: u8, payload: &[u8], pts_90khz: u64) -> Result<Vec<u8>, &'static str> {
    build_generic_pes_with_iv(stream_id, payload, pts_90khz, None)
}

fn build_generic_pes_with_iv(
    stream_id: u8,
    payload: &[u8],
    pts_90khz: u64,
    encryption_iv: Option<&[u8; 16]>,
) -> Result<Vec<u8>, &'static str> {
    let hdr_extra = if encryption_iv.is_some() { 17 } else { 0 };
    let pes_len = 10 + hdr_extra + payload.len();
    if pes_len > u16::MAX as usize {
        return Err("audio access unit too large for PES");
    }
    let mut pes = Vec::with_capacity(6 + pes_len);
    pes.extend_from_slice(&[0x00, 0x00, 0x01, stream_id]);
    pes.extend_from_slice(&(pes_len as u16).to_be_bytes());
    let mut pts = [0u8; 5];
    write_pts(&mut pts, pts_90khz);
    if let Some(iv) = encryption_iv {
        // HyperOS 2.0 encrypted PES header verified from miplay_lx06.pcap:
        // flags1=0x84, flags2=0x81 (PES_extension_flag=1), header_data_length=0x18 (24 bytes),
        // PTS(5) + 0x8E + IV(16) + 0xFF 0xFF.
        pes.extend_from_slice(&[0x84, 0x81, 0x18]);
        pes.extend_from_slice(&pts);
        pes.push(0x8E);
        pes.extend_from_slice(iv);
        pes.extend_from_slice(&[0xFF, 0xFF]);
    } else {
        pes.extend_from_slice(&[0x84, 0x80, 0x07]);
        pes.extend_from_slice(&pts);
        pes.extend_from_slice(&[0xFF, 0xFF]);
    }
    pes.extend_from_slice(payload);
    Ok(pes)
}

/// Builds Xiaomi HyperOS 2.0's `0xFF` framed V2 LPCM payload matching
/// `mirror::MirrorIO::addPcmHead` (`0x1cb88c`) and `ElementaryStreamQueue::dequeueAccessUnitPCMAudio` (`0x19b604`).
pub fn build_xiaomi_v2_lpcm_payload(
    pcm16_le: &[u8],
    sample_rate: u32,
    channels: u8,
    bits_per_sample: u8,
    pts_us: u64,
    include_config: bool,
) -> Vec<u8> {
    let bytes_per_frame = ((channels as usize) * (bits_per_sample as usize) / 8).max(1);
    let samples_per_frame = (pcm16_le.len() / bytes_per_frame) as u32;
    let header_len = if include_config { 2 + 14 + 16 } else { 2 + 16 };
    let mut out = Vec::with_capacity(header_len + pcm16_le.len());
    out.push(0xFF);
    out.push(if include_config { 0x03 } else { 0x02 });
    if include_config {
        out.extend_from_slice(&14u32.to_be_bytes());
        out.push(channels);
        out.push(bits_per_sample);
        out.extend_from_slice(&sample_rate.to_be_bytes());
        out.extend_from_slice(&samples_per_frame.to_be_bytes());
    }
    out.extend_from_slice(&16u32.to_be_bytes());
    out.extend_from_slice(&(pcm16_le.len() as u32).to_be_bytes());
    out.extend_from_slice(&pts_us.to_be_bytes());
    // Raw little-endian PCM16 samples (no byte swap in HyperOS 2.0 V2 LPCM).
    out.extend_from_slice(pcm16_le);
    out
}

fn build_lpcm_pes(pcm16_le: &[u8], sample_rate: u32, pts_90khz: u64) -> Result<Vec<u8>, &'static str> {
    let pes_len = 14 + pcm16_le.len();
    if pes_len > u16::MAX as usize {
        return Err("LPCM access unit too large for PES");
    }
    let mut pes = Vec::with_capacity(6 + pes_len);
    pes.extend_from_slice(&[0x00, 0x00, 0x01, PRIVATE_STREAM_1_ID]);
    pes.extend_from_slice(&(pes_len as u16).to_be_bytes());
    pes.extend_from_slice(&[0x84, 0x80, 0x07]);
    let mut pts = [0u8; 5];
    write_pts(&mut pts, pts_90khz);
    pes.extend_from_slice(&pts);
    pes.extend_from_slice(&[0xFF, 0xFF]);
    let frame_count = (pcm16_le.len() / WFD_LPCM_FRAME_BYTES).clamp(1, u8::MAX as usize) as u8;
    let format_byte: u8 = if sample_rate == 44_100 { 0x09 } else { 0x11 };
    pes.extend_from_slice(&[0xA0, frame_count, 0x00, format_byte]);
    for pair in pcm16_le.chunks_exact(2) {
        // Little-endian signed 16-bit -> big-endian signed 16-bit
        pes.push(pair[1]);
        pes.push(pair[0]);
    }
    Ok(pes)
}

fn write_ts_header(pkt: &mut [u8; TS_PACKET_LENGTH], pid: u16, pusi: bool, afc: u8, cc: u8) {
    pkt[0] = 0x47;
    pkt[1] = (if pusi { 0x40 } else { 0 }) | (((pid >> 8) as u8) & 0x1F);
    pkt[2] = (pid & 0xFF) as u8;
    pkt[3] = (afc << 4) | (cc & 0x0F);
}

fn write_pts(dst: &mut [u8; 5], ts_90khz: u64) {
    let pts = ts_90khz & 0x1_FFFF_FFFF;
    dst[0] = 0x21 | (((pts >> 29) & 0x0E) as u8);
    dst[1] = (pts >> 22) as u8;
    dst[2] = (((pts >> 14) & 0xFE) as u8) | 1;
    dst[3] = (pts >> 7) as u8;
    dst[4] = (((pts << 1) & 0xFE) as u8) | 1;
}

pub fn mpeg_crc32(bytes: &[u8]) -> u32 {
    let mut crc = u32::MAX;
    for &b in bytes {
        crc ^= (b as u32) << 24;
        for _ in 0..8 {
            crc = if (crc & 0x8000_0000) != 0 {
                (crc << 1) ^ 0x04C1_1DB7
            } else {
                crc << 1
            };
        }
    }
    crc
}
