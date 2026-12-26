pub mod audio_formats;
pub mod clock_sync;
pub mod coap;
pub mod control;
pub mod discovery;
pub mod dlna_http;
pub mod ffi;
pub mod history;
pub mod mpeg_ts;
pub mod multi_room;
pub mod nearby;
pub mod pcm_ring;
pub mod rtsp;
pub mod safety;
pub mod session;

pub use audio_formats::{AudioCodecPreference, AudioEncodeType, AudioFormats, NegotiatedAudioFormat};
pub use clock_sync::{
    ClockSync, LinearRegression, TimerResponseLayout, TimerSample, WfdMediaClock, WfdTimerPacket,
    WFD_TIMER_PACKET_LEN,
};
pub use coap::{
    decode_coap_messages, decode_coap_responses, encode_coap_messages, encode_coap_responses,
    exchange_coap_udp, CoapMessage, CoapMessageType, CoapOption, CoapPacket, CoapPacketType,
    CoapResponse, SessionKeys, COAP_CODE_CHANGED, COAP_CODE_CONTENT, COAP_CODE_GET,
    COAP_CODE_POST, COAP_DEFAULT_PORT, COAP_MAILBOX_PATH, COAP_OPT_CONTENT_FORMAT,
    COAP_OPT_URI_PATH,
};
pub use control::{
    device_info_to_json, encode_add_mirror_payload, encode_alone_play_capacity_json,
    encode_bt_mac_md5_hex, encode_can_alone_play_ctrl_json, encode_device_info_map,
    encode_local_source_name_json, try_decode_device_info_map, CommandFrame, MiPlayControlClient,
    SafetyHandshakeResult,
};
pub use discovery::{
    build_mdns_ptr_query, build_ssdp_msearch, decode_dns_name, discover_mdns_services,
    discover_ssdp_locations, mdns_records_to_json, parse_mdns_response, parse_ssdp_location,
    MdnsServiceRecord,
};
pub use dlna_http::{build_indefinite_wav_header, DlnaHttpStreamServer, DlnaServerStats};
pub use history::{AudioHistoryBuffer, HistoryPacket, DEFAULT_RETENTION_WINDOW_US};
pub use mpeg_ts::{
    build_xiaomi_v2_lpcm_payload, normalize_adts_frame, should_include_program_tables,
    write_adts_header, AdtsStreamParser, MpegTsAudioMuxer, RtpTcpPacketizer,
    AAC_SILENCE_48K_STEREO, DEFAULT_SSRC,
};
pub use multi_room::MiPlayMultiRoomHub;
pub use nearby::{
    ble_advertisement_to_json, build_mibeacon_service_data, estimate_ble_distance_meters,
    parse_ble_advertisement, uwb_is_pointed_at, BleAdvSource, BleNearbyAdvertisement,
    NearbyProximityZone, P2pHandoffState, P2pHandoffStateMachine, P2pLinkConfig,
    UwbPointingConfig, UwbProximityFilter, UwbRangingSample, UwbTargetState,
    AD_TYPE_MANUFACTURER_DATA, AD_TYPE_SERVICE_DATA_16, MIBEACON_SERVICE_UUID, XIAOMI_COMPANY_ID,
};
pub use pcm_ring::{
    generate_probe_burst_pcm16_stereo, resample_pcm16_stereo, route_pcm16_stereo, ChannelRoute,
    PcmRingBuffer, PcmRingStats,
};
pub use rtsp::{
    format_utc_date_from_unix_secs, mask_m4_encryption_bytes, parse_sp_protection_encrypt_len,
    parse_sp_protection_supports_aes_cbc, NegotiatedMediaEncryption, RtspMessage, RtspPhase,
    VideoLatencyReport, WfdSourceRtspSession, M4_ENCRYPTION_XOR_MASK, SOURCE_LIB_VERSION,
};
pub use safety::{
    aes128_decrypt_block, aes128_encrypt_block, compute_safety_hmac_hex, constant_time_eq,
    derive_type1_key, hmac_md5, hmac_sha1, hmac_sha256, sha1_digest, sha256_digest,
    AudioAccessUnitCipher, SafetyAuthAck, SafetyAuthChallenge, SafetyCommandFrame,
    SafetyDataSessionCipher, SafetyEnvelope, SafetyHashAlgorithm, SafetyInfoAck, SafetyInfoOffer,
    SafetyInfoSelection,
};
pub use session::{EngineState, MiPlayEngineStats, MiPlayStreamEngine};
