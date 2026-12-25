//! MPEG-TS audio muxer (AAC-LC & HyperOS 2.0 LPCM) and RTP/TCP interleaved packetizer.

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

pub const RTP_PAYLOAD_TYPE_MP2T: u8 = 33;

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
        Self { pat_cc: 0, pmt_cc: 0, audio_cc: 0 }
    }

    pub fn mux_adts_access_unit(
        &mut self,
        adts: &[u8],
        pts_90khz: u64,
        pcr_90khz: Option<u64>,
        pcr_ext: u16,
    ) -> Result<Vec<u8>, &'static str> {
        if adts.len() < 7 || adts[0] != 0xFF || (adts[1] & 0xF0) != 0xF0 {
            return Err("invalid ADTS access unit");
        }
        if pcr_ext >= 300 {
            return Err("pcr_ext out of range");
        }
        let pes = build_adts_pes(adts, pts_90khz)?;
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
        let pes = build_lpcm_pes(pcm16_le, pts_90khz)?;
        let mut out = Vec::with_capacity(((pes.len() / 184) + 5) * TS_PACKET_LENGTH);
        if let Some(pcr) = pcr_90khz {
            self.write_pat(&mut out);
            self.write_lpcm_pmt(&mut out, sample_rate);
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
        section[12] = AAC_STREAM_TYPE;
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
    pub fn packetize_interleaved(&mut self, ts: &[u8], rtp_timestamp_90khz: u32) -> Vec<Vec<u8>> {
        let mut frames = Vec::new();
        let max_payload = TS_PACKETS_PER_RTP * TS_PACKET_LENGTH;
        for chunk in ts.chunks(max_payload) {
            let rtp_len = 12 + chunk.len();
            let mut frame = Vec::with_capacity(4 + rtp_len);
            frame.push(0x24); // '$'
            frame.push(0x00); // RTP channel 0
            frame.extend_from_slice(&(rtp_len as u16).to_be_bytes());
            // RTP header
            frame.push(0x80); // V=2
            frame.push(RTP_PAYLOAD_TYPE_MP2T);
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
    let pes_len = 10 + adts.len();
    if pes_len > u16::MAX as usize {
        return Err("ADTS access unit too large for PES");
    }
    let mut pes = Vec::with_capacity(6 + pes_len);
    pes.extend_from_slice(&[0x00, 0x00, 0x01, AUDIO_STREAM_ID]);
    pes.extend_from_slice(&(pes_len as u16).to_be_bytes());
    pes.extend_from_slice(&[0x84, 0x80, 0x07]);
    let mut pts = [0u8; 5];
    write_pts(&mut pts, pts_90khz);
    pes.extend_from_slice(&pts);
    pes.extend_from_slice(&[0xFF, 0xFF]);
    pes.extend_from_slice(adts);
    Ok(pes)
}

fn build_lpcm_pes(pcm16_le: &[u8], pts_90khz: u64) -> Result<Vec<u8>, &'static str> {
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
    let frame_count = (pcm16_le.len() / 4).min(u8::MAX as usize) as u8;
    pes.extend_from_slice(&[0xA0, frame_count, 0x00, 0x00]);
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
