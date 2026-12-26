//! Audio format table and negotiation aligned with HyperOS 2.0
//! `libaudiomirror-jni.so` (`mirror::AudioFormats` & `mTable @ 0x100ea0`).

#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AudioEncodeType {
    Lpcm = 0,
    Aac = 1,
    AacEld = 2,
    Flac = 3,
    Opus = 4,
    Lhdc = 5,
}

impl AudioEncodeType {
    pub fn from_u32(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Lpcm),
            1 => Some(Self::Aac),
            2 => Some(Self::AacEld),
            3 => Some(Self::Flac),
            4 => Some(Self::Opus),
            5 => Some(Self::Lhdc),
            _ => None,
        }
    }
}

#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AudioCodecPreference {
    AutoPreferLowLatency = 0,
    AacOnly = 1,
    LpcmPreferred = 2,
}

impl AudioCodecPreference {
    pub fn from_u32(value: u32) -> Self {
        match value {
            1 => Self::AacOnly,
            2 => Self::LpcmPreferred,
            _ => Self::AutoPreferLowLatency,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct AudioFormatEntry {
    pub encode_type: AudioEncodeType,
    pub format_index: usize,
    pub bits_per_sample: u32,
    pub sample_rate: u32,
    pub channels: u32,
}

/// Official HyperOS 2.0 format table extracted from `mirror::AudioFormats::mTable` (`0x100ea0`).
pub const OFFICIAL_TABLE: &[AudioFormatEntry] = &[
    // Type 0: LPCM
    AudioFormatEntry { encode_type: AudioEncodeType::Lpcm, format_index: 0, bits_per_sample: 16, sample_rate: 44_100, channels: 2 },
    AudioFormatEntry { encode_type: AudioEncodeType::Lpcm, format_index: 1, bits_per_sample: 16, sample_rate: 48_000, channels: 2 },
    AudioFormatEntry { encode_type: AudioEncodeType::Lpcm, format_index: 2, bits_per_sample: 16, sample_rate: 8_000, channels: 2 },
    AudioFormatEntry { encode_type: AudioEncodeType::Lpcm, format_index: 3, bits_per_sample: 16, sample_rate: 8_000, channels: 1 },
    // Type 1: AAC
    AudioFormatEntry { encode_type: AudioEncodeType::Aac, format_index: 0, bits_per_sample: 16, sample_rate: 44_100, channels: 2 },
    AudioFormatEntry { encode_type: AudioEncodeType::Aac, format_index: 1, bits_per_sample: 16, sample_rate: 48_000, channels: 2 },
    // Type 2: AAC-ELD
    AudioFormatEntry { encode_type: AudioEncodeType::AacEld, format_index: 0, bits_per_sample: 16, sample_rate: 44_100, channels: 2 },
    AudioFormatEntry { encode_type: AudioEncodeType::AacEld, format_index: 1, bits_per_sample: 16, sample_rate: 48_000, channels: 2 },
];

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct NegotiatedAudioFormat {
    pub encode_type: AudioEncodeType,
    pub format_index: usize,
    pub sample_rate: u32,
    pub channels: u32,
    pub bits_per_sample: u32,
    pub use_v2_header: bool,
    pub legacy_token: Option<&'static str>,
}

impl NegotiatedAudioFormat {
    pub const fn legacy_aac_48k() -> Self {
        Self {
            encode_type: AudioEncodeType::Aac,
            format_index: 1,
            sample_rate: 48_000,
            channels: 2,
            bits_per_sample: 16,
            use_v2_header: false,
            legacy_token: Some("AAC 00000001 00"),
        }
    }

    pub fn to_header_line(&self) -> String {
        if self.use_v2_header {
            format!("wfd_audio_codecs_v2: {} {}", self.encode_type as u32, self.format_index)
        } else {
            format!("wfd_audio_codecs: {}", self.legacy_token.unwrap_or("AAC 00000001 00"))
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct AudioFormats {
    masks: [u32; 3],
}

impl AudioFormats {
    pub fn default_source() -> Self {
        let mut f = Self::default();
        f.enable(AudioEncodeType::Lpcm, 1);
        f.enable(AudioEncodeType::Lpcm, 0);
        f.enable(AudioEncodeType::Aac, 1);
        f.enable(AudioEncodeType::Aac, 0);
        f
    }

    pub fn aac_only_source() -> Self {
        let mut f = Self::default();
        f.enable(AudioEncodeType::Aac, 1);
        f.enable(AudioEncodeType::Aac, 0);
        f
    }

    pub fn aac_eld_and_aac_source() -> Self {
        let mut f = Self::aac_only_source();
        f.enable(AudioEncodeType::AacEld, 1);
        f.enable(AudioEncodeType::AacEld, 0);
        f
    }

    /// Returns `false` for receiver stacks known to advertise raw LPCM bits in M3
    /// without implementing an `audio/raw` decoder (e.g. LX06 `audio-speaker-mico-cloud`).
    pub fn receiver_supports_raw_lpcm(receiver_lib_version: &str) -> bool {
        !receiver_lib_version
            .to_ascii_lowercase()
            .contains("audio-speaker-mico-cloud")
    }

    /// Returns the effective source format mask and codec preference for a receiver,
    /// keeping LPCM intact for non-`mico-cloud` receivers and explicit `LpcmPreferred` overrides.
    pub fn source_for_receiver(
        receiver_lib_version: &str,
        preference: AudioCodecPreference,
    ) -> (Self, AudioCodecPreference) {
        Self::source_for_receiver_with_caps(receiver_lib_version, preference, false)
    }

    /// Same as `source_for_receiver`, additionally enabling `AAC-ELD` when the host
    /// provides an external AAC-ELD encoder (e.g. host FFmpeg with `libfdk_aac`).
    pub fn source_for_receiver_with_caps(
        receiver_lib_version: &str,
        preference: AudioCodecPreference,
        host_supports_aac_eld: bool,
    ) -> (Self, AudioCodecPreference) {
        match preference {
            AudioCodecPreference::AacOnly => {
                (Self::aac_only_source(), AudioCodecPreference::AacOnly)
            }
            AudioCodecPreference::LpcmPreferred => {
                (Self::default_source(), AudioCodecPreference::LpcmPreferred)
            }
            AudioCodecPreference::AutoPreferLowLatency => {
                if Self::receiver_supports_raw_lpcm(receiver_lib_version) {
                    let mut src = Self::default_source();
                    if host_supports_aac_eld {
                        src.enable(AudioEncodeType::AacEld, 1);
                        src.enable(AudioEncodeType::AacEld, 0);
                    }
                    (src, AudioCodecPreference::AutoPreferLowLatency)
                } else if host_supports_aac_eld {
                    (
                        Self::aac_eld_and_aac_source(),
                        AudioCodecPreference::AutoPreferLowLatency,
                    )
                } else {
                    (Self::aac_only_source(), AudioCodecPreference::AacOnly)
                }
            }
        }
    }

    pub fn enable(&mut self, encode_type: AudioEncodeType, format_index: usize) -> bool {
        let idx = encode_type as usize;
        if idx >= 3 || format_index >= 8 || Self::get_config(encode_type, format_index).is_none() {
            return false;
        }
        self.masks[idx] |= 1u32 << format_index;
        true
    }

    pub fn is_enabled(&self, encode_type: AudioEncodeType, format_index: usize) -> bool {
        let idx = encode_type as usize;
        if idx >= 3 || format_index >= 8 {
            return false;
        }
        (self.masks[idx] & (1u32 << format_index)) != 0
    }

    pub fn format_v2_spec(&self) -> String {
        format!("{} {} {}", self.masks[0], self.masks[1], self.masks[2])
    }

    pub fn parse_v2_spec(spec: &str) -> Option<Self> {
        let mut parts = spec.split_whitespace();
        let m0 = parts.next()?.parse::<u32>().ok()?;
        let m1 = parts.next()?.parse::<u32>().ok()?;
        let m2 = parts.next()?.parse::<u32>().ok()?;
        Some(Self { masks: [m0, m1, m2] })
    }

    pub fn parse_legacy_codecs(value: &str) -> Option<Self> {
        let trimmed = value.trim();
        if trimmed.is_empty() || trimmed.eq_ignore_ascii_case("none") {
            return None;
        }
        let mut f = Self::default();
        let mut found = false;
        for entry in trimmed.split(',') {
            let mut tokens = entry.split_whitespace();
            let codec = match tokens.next() {
                Some(c) => c,
                None => continue,
            };
            let modes = match tokens.next().and_then(|s| u32::from_str_radix(s, 16).ok()) {
                Some(m) => m,
                None => continue,
            };
            if codec.eq_ignore_ascii_case("LPCM") {
                if (modes & 0x01) != 0 {
                    found |= f.enable(AudioEncodeType::Lpcm, 0);
                }
                if (modes & 0x02) != 0 {
                    found |= f.enable(AudioEncodeType::Lpcm, 1);
                }
            } else if codec.eq_ignore_ascii_case("AAC") {
                if (modes & 0x01) != 0 {
                    found |= f.enable(AudioEncodeType::Aac, 1);
                }
                if (modes & 0x10) != 0 {
                    found |= f.enable(AudioEncodeType::Aac, 0);
                }
            }
        }
        if found { Some(f) } else { None }
    }

    pub fn parse_from_m3_body(body: &str) -> Option<(Self, bool)> {
        for line in body.lines() {
            if let Some((key, value)) = line.split_once(':') {
                if key.trim().eq_ignore_ascii_case("wfd_audio_codecs_v2") {
                    if let Some(formats) = Self::parse_v2_spec(value.trim()) {
                        return Some((formats, true));
                    }
                }
            }
        }
        for line in body.lines() {
            if let Some((key, value)) = line.split_once(':') {
                if key.trim().eq_ignore_ascii_case("wfd_audio_codecs") {
                    if let Some(formats) = Self::parse_legacy_codecs(value.trim()) {
                        return Some((formats, false));
                    }
                }
            }
        }
        None
    }

    pub fn get_config(encode_type: AudioEncodeType, format_index: usize) -> Option<&'static AudioFormatEntry> {
        OFFICIAL_TABLE.iter().find(|e| e.encode_type == encode_type && e.format_index == format_index)
    }

    pub fn pick_best_format(
        &self,
        sink: &Self,
        preference: AudioCodecPreference,
        sink_supports_v2: bool,
    ) -> NegotiatedAudioFormat {
        let order: &[AudioEncodeType] = match preference {
            AudioCodecPreference::AacOnly => &[AudioEncodeType::Aac],
            AudioCodecPreference::LpcmPreferred => &[AudioEncodeType::Lpcm, AudioEncodeType::Aac],
            AudioCodecPreference::AutoPreferLowLatency => {
                if sink_supports_v2 {
                    &[
                        AudioEncodeType::Lpcm,
                        AudioEncodeType::AacEld,
                        AudioEncodeType::Aac,
                    ]
                } else {
                    // Legacy non-V2 speakers (e.g. LX06) advertise LPCM in M3 but expect
                    // AAC 00000001 00; prefer AAC unless the sink speaks wfd_audio_codecs_v2
                    // or the caller explicitly requests LpcmPreferred.
                    &[AudioEncodeType::Aac, AudioEncodeType::Lpcm]
                }
            }
        };
        let index_order = [1usize, 0usize];

        for &encode_type in order {
            if encode_type == AudioEncodeType::AacEld && !sink_supports_v2 {
                continue;
            }
            for &index in &index_order {
                if !self.is_enabled(encode_type, index) || !sink.is_enabled(encode_type, index) {
                    continue;
                }
                if let Some(entry) = Self::get_config(encode_type, index) {
                    if sink_supports_v2 {
                        return NegotiatedAudioFormat {
                            encode_type: entry.encode_type,
                            format_index: entry.format_index,
                            sample_rate: entry.sample_rate,
                            channels: entry.channels,
                            bits_per_sample: entry.bits_per_sample,
                            use_v2_header: true,
                            legacy_token: None,
                        };
                    }
                    let token = match (entry.encode_type, entry.sample_rate) {
                        (AudioEncodeType::Lpcm, 48_000) => Some("LPCM 00000002 00"),
                        (AudioEncodeType::Aac, 48_000) => Some("AAC 00000001 00"),
                        (AudioEncodeType::Aac, 44_100) => Some("AAC 00000010 00"),
                        _ => None,
                    };
                    if let Some(legacy_token) = token {
                        return NegotiatedAudioFormat {
                            encode_type: entry.encode_type,
                            format_index: entry.format_index,
                            sample_rate: entry.sample_rate,
                            channels: entry.channels,
                            bits_per_sample: entry.bits_per_sample,
                            use_v2_header: false,
                            legacy_token: Some(legacy_token),
                        };
                    }
                }
            }
        }

        NegotiatedAudioFormat::legacy_aac_48k()
    }
}
