//! Panic-safe C ABI exported by `miplay_core.dll` for WinUI/C# (and future multi-platform hosts).

use std::net::Ipv4Addr;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::slice;

use crate::audio_formats::{AudioCodecPreference, AudioEncodeType, AudioFormats};
use crate::clock_sync::{ClockSync, TimerResponseLayout, TimerSample, WfdTimerPacket, WFD_TIMER_PACKET_LEN};
use crate::coap::{
    decode_coap_messages, encode_coap_messages, CoapMessage, CoapMessageType, CoapPacket,
};
use crate::control::{
    device_info_to_json, encode_add_mirror_payload, try_decode_device_info_map, CommandFrame,
};
use crate::discovery::{build_mdns_ptr_query, mdns_records_to_json, parse_mdns_response};
use crate::dlna_http::{DlnaHttpStreamServer, DlnaServerStats};
use crate::mpeg_ts::MpegTsAudioMuxer;
use crate::multi_room::MiPlayMultiRoomHub;
use crate::pcm_ring::{
    resample_pcm16_stereo, route_pcm16_stereo, ChannelRoute, PcmRingBuffer, PcmRingStats,
};
use crate::safety::{
    compute_safety_hmac_hex, derive_type1_key, AudioAccessUnitCipher, SafetyAuthAck,
    SafetyAuthChallenge, SafetyDataSessionCipher, SafetyHashAlgorithm, SafetyInfoOffer,
    AES_BLOCK_LEN,
};
use crate::session::{MiPlayEngineStats, MiPlayStreamEngine};

pub const MIPLAY_CORE_ABI_VERSION: u32 = 0x0001_0000;

#[no_mangle]
pub extern "C" fn miplay_core_version() -> u32 {
    MIPLAY_CORE_ABI_VERSION
}

/// Negotiates audio format from an M3 capability body.
/// Returns `0` on success, negative error code on failure.
#[no_mangle]
pub unsafe extern "C" fn miplay_negotiate_audio_format(
    m3_body_ptr: *const u8,
    m3_body_len: usize,
    preference: u32,
    out_encode_type: *mut u32,
    out_format_index: *mut u32,
    out_sample_rate: *mut u32,
    out_use_v2: *mut u32,
) -> i32 {
    catch_unwind(|| {
        if m3_body_ptr.is_null()
            || out_encode_type.is_null()
            || out_format_index.is_null()
            || out_sample_rate.is_null()
            || out_use_v2.is_null()
        {
            return -1;
        }
        let body_bytes = slice::from_raw_parts(m3_body_ptr, m3_body_len);
        let body = match std::str::from_utf8(body_bytes) {
            Ok(s) => s,
            Err(_) => return -2,
        };
        let (sink, supports_v2) = match AudioFormats::parse_from_m3_body(body) {
            Some(v) => v,
            None => return -3,
        };
        let source = AudioFormats::default_source();
        let neg = source.pick_best_format(&sink, AudioCodecPreference::from_u32(preference), supports_v2);
        *out_encode_type = neg.encode_type as u32;
        *out_format_index = neg.format_index as u32;
        *out_sample_rate = neg.sample_rate;
        *out_use_v2 = if neg.use_v2_header { 1 } else { 0 };
        0
    })
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_mux_adts_to_ts(
    adts_ptr: *const u8,
    adts_len: usize,
    pts_90khz: u64,
    include_pcr: u32,
    pcr_90khz: u64,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(|| {
        if adts_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let adts = slice::from_raw_parts(adts_ptr, adts_len);
        let mut muxer = MpegTsAudioMuxer::new();
        let ts = match muxer.mux_adts_access_unit(
            adts,
            pts_90khz,
            if include_pcr != 0 { Some(pcr_90khz) } else { None },
            0,
        ) {
            Ok(b) => b,
            Err(_) => return -2,
        };
        *out_len = ts.len();
        if ts.len() > out_cap {
            return -3;
        }
        let dst = slice::from_raw_parts_mut(out_buf, ts.len());
        dst.copy_from_slice(&ts);
        0
    })
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_mux_lpcm_to_ts(
    pcm_ptr: *const u8,
    pcm_len: usize,
    sample_rate: u32,
    pts_90khz: u64,
    include_pcr: u32,
    pcr_90khz: u64,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(|| {
        if pcm_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let pcm = slice::from_raw_parts(pcm_ptr, pcm_len);
        let mut muxer = MpegTsAudioMuxer::new();
        let ts = match muxer.mux_lpcm_access_unit(
            pcm,
            sample_rate,
            pts_90khz,
            if include_pcr != 0 { Some(pcr_90khz) } else { None },
            0,
        ) {
            Ok(b) => b,
            Err(_) => return -2,
        };
        *out_len = ts.len();
        if ts.len() > out_cap {
            return -3;
        }
        let dst = slice::from_raw_parts_mut(out_buf, ts.len());
        dst.copy_from_slice(&ts);
        0
    })
    .unwrap_or(-99)
}

// --- ClockSync FFI ---

#[no_mangle]
pub extern "C" fn miplay_clock_sync_create(window_size: u32, burst_size: u32) -> *mut ClockSync {
    catch_unwind(|| Box::into_raw(Box::new(ClockSync::new(window_size as usize, burst_size as usize))))
        .unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub unsafe extern "C" fn miplay_clock_sync_add_sample(
    handle: *mut ClockSync,
    t1: i64,
    t2: i64,
    t3: i64,
    t4: i64,
) -> i32 {
    catch_unwind(|| {
        if handle.is_null() {
            return -1;
        }
        (*handle).add_sample(TimerSample {
            t1_send_us: t1,
            t2_server_recv_us: t2,
            t3_server_send_us: t3,
            t4_client_recv_us: t4,
        });
        0
    })
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_clock_sync_calculate_us(handle: *const ClockSync, local_us: i64) -> i64 {
    catch_unwind(|| {
        if handle.is_null() {
            return local_us;
        }
        (*handle).calculate_synced_time_us(local_us)
    })
    .unwrap_or(local_us)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_clock_sync_get_drift_ppm(handle: *const ClockSync) -> f64 {
    catch_unwind(|| {
        if handle.is_null() {
            return 0.0;
        }
        (*handle).drift_ppm()
    })
    .unwrap_or(0.0)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_clock_sync_destroy(handle: *mut ClockSync) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            drop(Box::from_raw(handle));
        }
    }));
}

// --- Live MiPlayStreamEngine FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_create(
    bind_ipv4_be: u32,
    advertise_v2: u32,
    preference: u32,
    initial_time_offset_us: u64,
) -> *mut MiPlayStreamEngine {
    catch_unwind(|| {
        let addr = Ipv4Addr::from(bind_ipv4_be.to_be_bytes());
        Box::into_raw(Box::new(MiPlayStreamEngine::new(
            addr,
            advertise_v2 != 0,
            AudioCodecPreference::from_u32(preference),
            initial_time_offset_us,
        )))
    })
    .unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_start(
    handle: *mut MiPlayStreamEngine,
    requested_control_port: u16,
    out_control_port: *mut u16,
    out_timer_port: *mut u16,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_control_port.is_null() || out_timer_port.is_null() {
            return -1;
        }
        let eng = &mut *handle;
        if eng.start(requested_control_port).is_err() {
            return -2;
        }
        *out_control_port = eng.control_port();
        *out_timer_port = eng.timer_port();
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_push_adts(
    handle: *const MiPlayStreamEngine,
    adts_ptr: *const u8,
    adts_len: usize,
    pts_us: u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || adts_ptr.is_null() {
            return -1;
        }
        let data = slice::from_raw_parts(adts_ptr, adts_len);
        if (*handle).push_adts(data, pts_us).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_push_aac_eld(
    handle: *const MiPlayStreamEngine,
    au_ptr: *const u8,
    au_len: usize,
    sample_rate: u32,
    pts_us: u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || au_ptr.is_null() {
            return -1;
        }
        let data = slice::from_raw_parts(au_ptr, au_len);
        if (*handle).push_aac_eld(data, sample_rate, pts_us).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_set_media_encryption(
    handle: *const MiPlayStreamEngine,
    enabled: u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        (*handle).set_media_encryption_enabled(enabled != 0);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_set_aac_eld_supported(
    handle: *const MiPlayStreamEngine,
    enabled: u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        (*handle).set_aac_eld_supported(enabled != 0);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_push_pcm16(
    handle: *const MiPlayStreamEngine,
    pcm_ptr: *const u8,
    pcm_len: usize,
    sample_rate: u32,
    pts_us: u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || pcm_ptr.is_null() {
            return -1;
        }
        let data = slice::from_raw_parts(pcm_ptr, pcm_len);
        if (*handle).push_pcm16(data, sample_rate, pts_us).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_get_stats(
    handle: *const MiPlayStreamEngine,
    out_stats: *mut MiPlayEngineStats,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_stats.is_null() {
            return -1;
        }
        *out_stats = (*handle).stats();
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_command_encode(
    command: u16,
    sequence: u16,
    payload_ptr: *const u8,
    payload_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let payload = if payload_ptr.is_null() || payload_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(payload_ptr, payload_len)
        };
        let frame = match CommandFrame::encode(command, sequence, payload) {
            Ok(f) => f,
            Err(_) => return -2,
        };
        *out_len = frame.len();
        if frame.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, frame.len()).copy_from_slice(&frame);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_connect_control(
    handle: *mut MiPlayStreamEngine,
    receiver_ipv4_be: u32,
    control_port: u16,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        let addr = Ipv4Addr::from(receiver_ipv4_be.to_be_bytes());
        if (*handle).connect_control(addr, control_port).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_pause(handle: *const MiPlayStreamEngine) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        if (*handle).pause().is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_resume(handle: *const MiPlayStreamEngine) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        if (*handle).resume().is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_set_volume(handle: *const MiPlayStreamEngine, volume: u32) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        if (*handle).set_volume(volume).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_is_paused(handle: *const MiPlayStreamEngine) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return 0;
        }
        if (*handle).is_paused() { 1 } else { 0 }
    }))
    .unwrap_or(0)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_build_mdns_ptr_query(
    service_ptr: *const u8,
    service_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if service_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let service_bytes = slice::from_raw_parts(service_ptr, service_len);
        let service = match std::str::from_utf8(service_bytes) {
            Ok(s) => s,
            Err(_) => return -2,
        };
        let packet = match build_mdns_ptr_query(service) {
            Ok(p) => p,
            Err(_) => return -3,
        };
        *out_len = packet.len();
        if packet.len() > out_cap {
            return -4;
        }
        slice::from_raw_parts_mut(out_buf, packet.len()).copy_from_slice(&packet);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_set_media_info(
    handle: *const MiPlayStreamEngine,
    source_name_ptr: *const u8,
    source_name_len: usize,
    volume: u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || source_name_ptr.is_null() {
            return -1;
        }
        let name_bytes = slice::from_raw_parts(source_name_ptr, source_name_len);
        let name = match std::str::from_utf8(name_bytes) {
            Ok(s) => s,
            Err(_) => return -2,
        };
        if (*handle).set_media_info(name, volume).is_ok() { 0 } else { -3 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn miplay_engine_send_media_metadata(
    handle: *const MiPlayStreamEngine,
    artist_ptr: *const u8,
    artist_len: usize,
    album_ptr: *const u8,
    album_len: usize,
    title_ptr: *const u8,
    title_len: usize,
    duration_ms: i32,
    source_name_ptr: *const u8,
    source_name_len: usize,
    volume: u32,
) -> i32 {
    unsafe fn opt_utf8<'a>(ptr: *const u8, len: usize) -> Result<&'a str, ()> {
        if ptr.is_null() || len == 0 {
            return Ok("");
        }
        std::str::from_utf8(slice::from_raw_parts(ptr, len)).map_err(|_| ())
    }
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        let (Ok(artist), Ok(album), Ok(title), Ok(source_name)) = (
            opt_utf8(artist_ptr, artist_len),
            opt_utf8(album_ptr, album_len),
            opt_utf8(title_ptr, title_len),
            opt_utf8(source_name_ptr, source_name_len),
        ) else {
            return -2;
        };
        if (*handle)
            .send_media_metadata(artist, album, title, duration_ms, source_name, volume)
            .is_ok()
        {
            0
        } else {
            -3
        }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_get_volume(handle: *const MiPlayStreamEngine) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        (*handle).last_volume().map(|v| v as i32).unwrap_or(-1)
    }))
    .unwrap_or(-1)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_stop(handle: *mut MiPlayStreamEngine) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            (*handle).stop();
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn miplay_dlna_server_create(
    bind_ipv4_be: u32,
    sample_rate: u32,
    channels: u16,
    bits_per_sample: u16,
) -> *mut DlnaHttpStreamServer {
    catch_unwind(AssertUnwindSafe(|| {
        let addr = Ipv4Addr::from(bind_ipv4_be.to_be_bytes());
        Box::into_raw(Box::new(DlnaHttpStreamServer::new(addr, sample_rate, channels, bits_per_sample)))
    }))
    .unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub unsafe extern "C" fn miplay_dlna_server_start(
    handle: *mut DlnaHttpStreamServer,
    requested_port: u16,
    out_port: *mut u16,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_port.is_null() {
            return -1;
        }
        match (*handle).start(requested_port) {
            Ok(port) => {
                *out_port = port;
                0
            }
            Err(_) => -2,
        }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_dlna_server_push_pcm(
    handle: *const DlnaHttpStreamServer,
    pcm_ptr: *const u8,
    pcm_len: usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || pcm_ptr.is_null() {
            return -1;
        }
        let pcm = slice::from_raw_parts(pcm_ptr, pcm_len);
        if (*handle).push_pcm(pcm).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_dlna_server_get_stats(
    handle: *const DlnaHttpStreamServer,
    out_stats: *mut DlnaServerStats,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_stats.is_null() {
            return -1;
        }
        *out_stats = (*handle).stats();
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_dlna_server_stop(handle: *mut DlnaHttpStreamServer) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            (*handle).stop();
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn miplay_dlna_server_destroy(handle: *mut DlnaHttpStreamServer) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            drop(Box::from_raw(handle));
        }
    }));
}

// --- Multi-room hub FFI ---

#[no_mangle]
pub extern "C" fn miplay_hub_create(late_join_backfill_us: u64) -> *mut MiPlayMultiRoomHub {
    catch_unwind(AssertUnwindSafe(|| {
        Box::into_raw(Box::new(MiPlayMultiRoomHub::new(late_join_backfill_us)))
    }))
    .unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_add_member(
    hub: *mut MiPlayMultiRoomHub,
    member_id: u64,
    bind_ipv4_be: u32,
    advertise_v2: u32,
    preference: u32,
    initial_time_offset_us: u64,
    requested_control_port: u16,
    out_control_port: *mut u16,
    out_timer_port: *mut u16,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() || out_control_port.is_null() || out_timer_port.is_null() {
            return -1;
        }
        let addr = Ipv4Addr::from(bind_ipv4_be.to_be_bytes());
        let mut engine = MiPlayStreamEngine::new(
            addr,
            advertise_v2 != 0,
            AudioCodecPreference::from_u32(preference),
            initial_time_offset_us,
        );
        if engine.start(requested_control_port).is_err() {
            return -2;
        }
        *out_control_port = engine.control_port();
        *out_timer_port = engine.timer_port();
        (*hub).add_member(member_id, engine);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_connect_member_control(
    hub: *mut MiPlayMultiRoomHub,
    member_id: u64,
    receiver_ipv4_be: u32,
    control_port: u16,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() {
            return -1;
        }
        let Some(engine) = (*hub).get_member_mut(member_id) else {
            return -2;
        };
        let addr = Ipv4Addr::from(receiver_ipv4_be.to_be_bytes());
        if engine.connect_control(addr, control_port).is_ok() { 0 } else { -3 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_remove_member(hub: *mut MiPlayMultiRoomHub, member_id: u64) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() {
            return -1;
        }
        if let Some(mut engine) = (*hub).remove_member(member_id) {
            engine.stop();
            0
        } else {
            -2
        }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_member_count(hub: *const MiPlayMultiRoomHub) -> usize {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() { 0 } else { (*hub).member_count() }
    }))
    .unwrap_or(0)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_member_state(hub: *const MiPlayMultiRoomHub, member_id: u64) -> u32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() {
            return 0;
        }
        (*hub).member_state(member_id).unwrap_or(0)
    }))
    .unwrap_or(0)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_broadcast_adts(
    hub: *mut MiPlayMultiRoomHub,
    adts_ptr: *const u8,
    adts_len: usize,
    pts_us: u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() || adts_ptr.is_null() {
            return -1;
        }
        let data = slice::from_raw_parts(adts_ptr, adts_len);
        (*hub).broadcast_adts(data, pts_us) as i32
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_broadcast_pcm16(
    hub: *mut MiPlayMultiRoomHub,
    pcm_ptr: *const u8,
    pcm_len: usize,
    sample_rate: u32,
    pts_us: u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() || pcm_ptr.is_null() {
            return -1;
        }
        let data = slice::from_raw_parts(pcm_ptr, pcm_len);
        (*hub).broadcast_pcm16(data, sample_rate, pts_us) as i32
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_pause_all(hub: *const MiPlayMultiRoomHub) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !hub.is_null() {
            (*hub).pause_all();
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_resume_all(hub: *const MiPlayMultiRoomHub) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !hub.is_null() {
            (*hub).resume_all();
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_stop_all(hub: *mut MiPlayMultiRoomHub) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !hub.is_null() {
            (*hub).stop_all();
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_destroy(hub: *mut MiPlayMultiRoomHub) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !hub.is_null() {
            drop(Box::from_raw(hub));
        }
    }));
}

// --- SafetyData v1 cipher FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_derive_type1(
    str_a_ptr: *const u8,
    str_a_len: usize,
    val_a: u16,
    str_b_ptr: *const u8,
    str_b_len: usize,
    val_b: u16,
    out_hex_32: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if out_hex_32.is_null() {
            return -1;
        }
        let a_bytes = if str_a_ptr.is_null() || str_a_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(str_a_ptr, str_a_len)
        };
        let b_bytes = if str_b_ptr.is_null() || str_b_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(str_b_ptr, str_b_len)
        };
        let (Ok(a), Ok(b)) = (std::str::from_utf8(a_bytes), std::str::from_utf8(b_bytes)) else {
            return -2;
        };
        let derived = derive_type1_key(a, val_a, b, val_b);
        slice::from_raw_parts_mut(out_hex_32, 32).copy_from_slice(derived.as_bytes());
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_cipher_create(
    key_16: *const u8,
    enc_iv_16: *const u8,
    dec_iv_16: *const u8,
) -> *mut SafetyDataSessionCipher {
    catch_unwind(AssertUnwindSafe(|| {
        if key_16.is_null() || enc_iv_16.is_null() || dec_iv_16.is_null() {
            return std::ptr::null_mut();
        }
        let key: [u8; AES_BLOCK_LEN] = slice::from_raw_parts(key_16, AES_BLOCK_LEN).try_into().unwrap();
        let enc_iv: [u8; AES_BLOCK_LEN] = slice::from_raw_parts(enc_iv_16, AES_BLOCK_LEN).try_into().unwrap();
        let dec_iv: [u8; AES_BLOCK_LEN] = slice::from_raw_parts(dec_iv_16, AES_BLOCK_LEN).try_into().unwrap();
        Box::into_raw(Box::new(SafetyDataSessionCipher::new(key, enc_iv, dec_iv)))
    }))
    .unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_cipher_encrypt_v1(
    handle: *mut SafetyDataSessionCipher,
    plain_ptr: *const u8,
    plain_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let plain = if plain_ptr.is_null() || plain_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(plain_ptr, plain_len)
        };
        let enc = (*handle).encrypt_v1(plain);
        *out_len = enc.len();
        if enc.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, enc.len()).copy_from_slice(&enc);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_cipher_decrypt_v1(
    handle: *mut SafetyDataSessionCipher,
    data_ptr: *const u8,
    data_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || data_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let data = slice::from_raw_parts(data_ptr, data_len);
        let plain = match (*handle).decrypt_v1(data) {
            Ok(p) => p,
            Err(_) => return -2,
        };
        *out_len = plain.len();
        if plain.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, plain.len()).copy_from_slice(&plain);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_cipher_destroy(handle: *mut SafetyDataSessionCipher) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            drop(Box::from_raw(handle));
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_destroy(handle: *mut MiPlayStreamEngine) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            drop(Box::from_raw(handle));
        }
    }));
}

// --- WFD 40-byte LE timer codec FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_timer_create_response(
    req_ptr: *const u8,
    req_len: usize,
    recv_us: u64,
    send_us: u64,
    layout: u32,
    out_40: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if req_ptr.is_null() || out_40.is_null() {
            return -1;
        }
        let req = slice::from_raw_parts(req_ptr, req_len);
        let resp = match WfdTimerPacket::create_response(
            req,
            recv_us,
            send_us,
            TimerResponseLayout::from_u32(layout),
        ) {
            Ok(r) => r,
            Err(_) => return -2,
        };
        slice::from_raw_parts_mut(out_40, WFD_TIMER_PACKET_LEN).copy_from_slice(&resp);
        0
    }))
    .unwrap_or(-99)
}

// --- Engine runtime TIME_OFFSET & SafetyData FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_update_time_offset(
    handle: *const MiPlayStreamEngine,
    offset_us: u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() {
            return -1;
        }
        if (*handle).update_time_offset_us(offset_us).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_enable_control_safety(
    handle: *const MiPlayStreamEngine,
    key_16: *const u8,
    enc_iv_16: *const u8,
    dec_iv_16: *const u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || key_16.is_null() || enc_iv_16.is_null() || dec_iv_16.is_null() {
            return -1;
        }
        let key: [u8; AES_BLOCK_LEN] = slice::from_raw_parts(key_16, AES_BLOCK_LEN).try_into().unwrap();
        let enc_iv: [u8; AES_BLOCK_LEN] = slice::from_raw_parts(enc_iv_16, AES_BLOCK_LEN).try_into().unwrap();
        let dec_iv: [u8; AES_BLOCK_LEN] = slice::from_raw_parts(dec_iv_16, AES_BLOCK_LEN).try_into().unwrap();
        if (*handle).enable_control_safety(key, enc_iv, dec_iv).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

// --- Safety HMAC, SafetyInfo, SafetyAuth & AudioAccessUnitCipher FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_hmac(
    alg: u32,
    msg_ptr: *const u8,
    msg_len: usize,
    key_ptr: *const u8,
    key_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let Some(algorithm) = SafetyHashAlgorithm::from_u32(alg) else {
            return -2;
        };
        let msg_bytes = if msg_ptr.is_null() || msg_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(msg_ptr, msg_len)
        };
        let key_bytes = if key_ptr.is_null() || key_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(key_ptr, key_len)
        };
        let (Ok(msg), Ok(key)) = (std::str::from_utf8(msg_bytes), std::str::from_utf8(key_bytes)) else {
            return -2;
        };
        let hex = compute_safety_hmac_hex(msg, key, algorithm);
        let bytes = hex.as_bytes();
        *out_len = bytes.len();
        if bytes.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, bytes.len()).copy_from_slice(bytes);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_info_encode_offer(
    auth_key_types: u32,
    auth_alg_types: u32,
    integrity_types: u32,
    aes_key_types: u32,
    aes_iv_types: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let offer = SafetyInfoOffer {
            auth_key_types,
            auth_algorithm_types: auth_alg_types,
            integrity_types,
            aes_key_types,
            aes_iv_types,
        };
        let json = offer.encode_json();
        *out_len = json.len();
        if json.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, json.len()).copy_from_slice(&json);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_auth_create_challenge(
    timestamp_us: u64,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let challenge = SafetyAuthChallenge::create(timestamp_us);
        let Ok(json) = challenge.encode_json() else {
            return -2;
        };
        *out_len = json.len();
        if json.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, json.len()).copy_from_slice(&json);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_auth_create_ack(
    peer_msg_ptr: *const u8,
    peer_msg_len: usize,
    key_ptr: *const u8,
    key_len: usize,
    alg: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if peer_msg_ptr.is_null() || key_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let Some(algorithm) = SafetyHashAlgorithm::from_u32(alg) else {
            return -2;
        };
        let (Ok(peer_msg), Ok(key)) = (
            std::str::from_utf8(slice::from_raw_parts(peer_msg_ptr, peer_msg_len)),
            std::str::from_utf8(slice::from_raw_parts(key_ptr, key_len)),
        ) else {
            return -2;
        };
        let ack = SafetyAuthAck::create(peer_msg, key, algorithm);
        let Ok(json) = ack.encode_json() else {
            return -2;
        };
        *out_len = json.len();
        if json.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, json.len()).copy_from_slice(&json);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_safety_auth_verify_ack(
    local_msg_ptr: *const u8,
    local_msg_len: usize,
    key_ptr: *const u8,
    key_len: usize,
    alg: u32,
    ack_json_ptr: *const u8,
    ack_json_len: usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if local_msg_ptr.is_null() || key_ptr.is_null() || ack_json_ptr.is_null() {
            return -1;
        }
        let Some(algorithm) = SafetyHashAlgorithm::from_u32(alg) else {
            return -2;
        };
        let (Ok(local_msg), Ok(key)) = (
            std::str::from_utf8(slice::from_raw_parts(local_msg_ptr, local_msg_len)),
            std::str::from_utf8(slice::from_raw_parts(key_ptr, key_len)),
        ) else {
            return -2;
        };
        let ack_json = slice::from_raw_parts(ack_json_ptr, ack_json_len);
        let Some(ack) = SafetyAuthAck::try_decode_json(ack_json) else {
            return 0;
        };
        if ack.verify(local_msg, key, algorithm) { 1 } else { 0 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_audio_cipher_create(
    key_16: *const u8,
    iv_16: *const u8,
) -> *mut AudioAccessUnitCipher {
    catch_unwind(AssertUnwindSafe(|| {
        if key_16.is_null() || iv_16.is_null() {
            return std::ptr::null_mut();
        }
        let key: [u8; AES_BLOCK_LEN] = slice::from_raw_parts(key_16, AES_BLOCK_LEN).try_into().unwrap();
        let iv: [u8; AES_BLOCK_LEN] = slice::from_raw_parts(iv_16, AES_BLOCK_LEN).try_into().unwrap();
        Box::into_raw(Box::new(AudioAccessUnitCipher::new(key, iv)))
    }))
    .unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub unsafe extern "C" fn miplay_audio_cipher_encrypt(
    handle: *mut AudioAccessUnitCipher,
    in_ptr: *const u8,
    in_len: usize,
    out_iv_16: *mut u8,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_iv_16.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let input = if in_ptr.is_null() || in_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(in_ptr, in_len)
        };
        let (start_iv, enc) = (*handle).encrypt(input);
        *out_len = enc.len();
        if enc.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_iv_16, AES_BLOCK_LEN).copy_from_slice(&start_iv);
        if !enc.is_empty() {
            slice::from_raw_parts_mut(out_buf, enc.len()).copy_from_slice(&enc);
        }
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_audio_cipher_decrypt(
    handle: *mut AudioAccessUnitCipher,
    in_ptr: *const u8,
    in_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let input = if in_ptr.is_null() || in_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(in_ptr, in_len)
        };
        let dec = (*handle).decrypt(input);
        *out_len = dec.len();
        if dec.len() > out_cap {
            return -3;
        }
        if !dec.is_empty() {
            slice::from_raw_parts_mut(out_buf, dec.len()).copy_from_slice(&dec);
        }
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_audio_cipher_destroy(handle: *mut AudioAccessUnitCipher) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            drop(Box::from_raw(handle));
        }
    }));
}

// --- Multi-room hub extended runtime FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_update_time_offset_all(
    hub: *const MiPlayMultiRoomHub,
    offset_us: u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() {
            return -1;
        }
        (*hub).update_time_offset_all(offset_us) as i32
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_set_member_volume(
    hub: *const MiPlayMultiRoomHub,
    member_id: u64,
    volume: u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() {
            return -1;
        }
        if (*hub).set_member_volume(member_id, volume).is_ok() { 0 } else { -2 }
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_hub_get_member_stats(
    hub: *const MiPlayMultiRoomHub,
    member_id: u64,
    out_stats: *mut MiPlayEngineStats,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if hub.is_null() || out_stats.is_null() {
            return -1;
        }
        let Some(stats) = (*hub).member_stats(member_id) else {
            return -2;
        };
        *out_stats = stats;
        0
    }))
    .unwrap_or(-99)
}

// --- mDNS response parser FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_parse_mdns_response_json(
    pkt_ptr: *const u8,
    pkt_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if pkt_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let pkt = slice::from_raw_parts(pkt_ptr, pkt_len);
        let records = parse_mdns_response(pkt);
        let json = mdns_records_to_json(&records);
        let bytes = json.as_bytes();
        *out_len = bytes.len();
        if bytes.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, bytes.len()).copy_from_slice(bytes);
        0
    }))
    .unwrap_or(-99)
}

// --- Extended codec TS muxing, CoAP protobuf, DeviceInfo & AddMirror FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_mux_codec_to_ts(
    encode_type: u32,
    payload_ptr: *const u8,
    payload_len: usize,
    sample_rate: u32,
    pts_90khz: u64,
    include_pcr: u32,
    pcr_90khz: u64,
    pcr_ext: u16,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if payload_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let Some(codec) = AudioEncodeType::from_u32(encode_type) else {
            return -2;
        };
        let payload = slice::from_raw_parts(payload_ptr, payload_len);
        let mut muxer = MpegTsAudioMuxer::new();
        let ts = match muxer.mux_codec_access_unit(
            codec,
            payload,
            sample_rate,
            pts_90khz,
            if include_pcr != 0 { Some(pcr_90khz) } else { None },
            pcr_ext,
        ) {
            Ok(b) => b,
            Err(_) => return -2,
        };
        *out_len = ts.len();
        if ts.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, ts.len()).copy_from_slice(&ts);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_coap_encode_message(
    msg_type: u32,
    target_id: i32,
    value_ptr: *const u8,
    value_len: usize,
    ip: i32,
    port: i32,
    id_hash_ptr: *const u8,
    id_hash_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let Ok(mt) = CoapMessageType::from_u64(msg_type as u64) else {
            return -2;
        };
        let value = if value_ptr.is_null() || value_len == 0 {
            Vec::new()
        } else {
            slice::from_raw_parts(value_ptr, value_len).to_vec()
        };
        let id_hash = if id_hash_ptr.is_null() || id_hash_len == 0 {
            Vec::new()
        } else {
            slice::from_raw_parts(id_hash_ptr, id_hash_len).to_vec()
        };
        let msg = CoapMessage {
            msg_type: mt,
            target_id,
            value,
            ip,
            port,
            id_hash,
        };
        let Ok(encoded) = encode_coap_messages(&[msg]) else {
            return -2;
        };
        *out_len = encoded.len();
        if encoded.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, encoded.len()).copy_from_slice(&encoded);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_coap_decode_first_message(
    payload_ptr: *const u8,
    payload_len: usize,
    out_type: *mut u32,
    out_target_id: *mut i32,
    out_ip: *mut i32,
    out_port: *mut i32,
    out_val_buf: *mut u8,
    out_val_cap: usize,
    out_val_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if payload_ptr.is_null()
            || out_type.is_null()
            || out_target_id.is_null()
            || out_ip.is_null()
            || out_port.is_null()
            || out_val_buf.is_null()
            || out_val_len.is_null()
        {
            return -1;
        }
        let data = slice::from_raw_parts(payload_ptr, payload_len);
        let Ok(msgs) = decode_coap_messages(data) else {
            return -2;
        };
        let Some(first) = msgs.first() else {
            return -2;
        };
        *out_type = first.msg_type as u32;
        *out_target_id = first.target_id;
        *out_ip = first.ip;
        *out_port = first.port;
        *out_val_len = first.value.len();
        if first.value.len() > out_val_cap {
            return -3;
        }
        if !first.value.is_empty() {
            slice::from_raw_parts_mut(out_val_buf, first.value.len()).copy_from_slice(&first.value);
        }
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_device_info_decode_json(
    payload_ptr: *const u8,
    payload_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if payload_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let data = slice::from_raw_parts(payload_ptr, payload_len);
        let Some((fields, consumed)) = try_decode_device_info_map(data) else {
            return -2;
        };
        if consumed != data.len() {
            return -2;
        }
        let json = device_info_to_json(&fields);
        let bytes = json.as_bytes();
        *out_len = bytes.len();
        if bytes.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, bytes.len()).copy_from_slice(bytes);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_encode_add_mirror(
    sender_ipv4_be: u32,
    media_port: u16,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let addr = Ipv4Addr::from(sender_ipv4_be.to_be_bytes());
        let bytes = encode_add_mirror_payload(addr, media_port);
        *out_len = bytes.len();
        if bytes.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, bytes.len()).copy_from_slice(&bytes);
        0
    }))
    .unwrap_or(-99)
}

// --- Engine last_error, PCM DSP/ring buffer & RFC 7252 CoAP POST FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_last_error(
    handle: *const MiPlayStreamEngine,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let msg = (*handle).last_error();
        let bytes = msg.as_bytes();
        *out_len = bytes.len();
        if bytes.len() > out_cap {
            return -3;
        }
        if !bytes.is_empty() {
            slice::from_raw_parts_mut(out_buf, bytes.len()).copy_from_slice(bytes);
        }
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_last_negotiation(
    handle: *const MiPlayStreamEngine,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let msg = (*handle).last_negotiation();
        let bytes = msg.as_bytes();
        *out_len = bytes.len();
        if bytes.len() > out_cap {
            return -3;
        }
        if !bytes.is_empty() {
            slice::from_raw_parts_mut(out_buf, bytes.len()).copy_from_slice(bytes);
        }
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_pcm_route_stereo(
    in_ptr: *const u8,
    in_len: usize,
    route: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if in_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let input = slice::from_raw_parts(in_ptr, in_len);
        let routed = route_pcm16_stereo(input, ChannelRoute::from_u32(route));
        *out_len = routed.len();
        if routed.len() > out_cap {
            return -3;
        }
        if !routed.is_empty() {
            slice::from_raw_parts_mut(out_buf, routed.len()).copy_from_slice(&routed);
        }
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_pcm_resample_stereo(
    in_ptr: *const u8,
    in_len: usize,
    src_rate: u32,
    dst_rate: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if in_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let input = slice::from_raw_parts(in_ptr, in_len);
        let resampled = resample_pcm16_stereo(input, src_rate, dst_rate);
        *out_len = resampled.len();
        if resampled.len() > out_cap {
            return -3;
        }
        if !resampled.is_empty() {
            slice::from_raw_parts_mut(out_buf, resampled.len()).copy_from_slice(&resampled);
        }
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub extern "C" fn miplay_pcm_ring_create(
    frame_bytes: usize,
    sample_rate: u32,
    max_frames: usize,
    route: u32,
) -> *mut PcmRingBuffer {
    catch_unwind(AssertUnwindSafe(|| {
        Box::into_raw(Box::new(PcmRingBuffer::new(
            frame_bytes,
            sample_rate,
            max_frames,
            ChannelRoute::from_u32(route),
        )))
    }))
    .unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub unsafe extern "C" fn miplay_pcm_ring_write(
    handle: *const PcmRingBuffer,
    pcm_ptr: *const u8,
    pcm_len: usize,
    pts_us: u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || pcm_ptr.is_null() {
            return -1;
        }
        let pcm = slice::from_raw_parts(pcm_ptr, pcm_len);
        (*handle).write_pcm(pcm, pts_us);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_pcm_ring_read(
    handle: *const PcmRingBuffer,
    timeout_ms: u64,
    out_buf: *mut u8,
    out_cap: usize,
    out_pts_us: *mut u64,
    out_underrun: *mut u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_buf.is_null() || out_pts_us.is_null() || out_underrun.is_null() {
            return -1;
        }
        let (frame, pts, underrun) =
            (*handle).read_frame_or_silence(std::time::Duration::from_millis(timeout_ms));
        if frame.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, frame.len()).copy_from_slice(&frame);
        *out_pts_us = pts;
        *out_underrun = if underrun { 1 } else { 0 };
        frame.len() as i32
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_pcm_ring_get_stats(
    handle: *const PcmRingBuffer,
    out_stats: *mut PcmRingStats,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if handle.is_null() || out_stats.is_null() {
            return -1;
        }
        *out_stats = (*handle).stats();
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_pcm_ring_destroy(handle: *mut PcmRingBuffer) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            drop(Box::from_raw(handle));
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn miplay_coap_packet_encode_post(
    msg_id: u16,
    token_ptr: *const u8,
    token_len: usize,
    path_ptr: *const u8,
    path_len: usize,
    payload_ptr: *const u8,
    payload_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if path_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let token = if token_ptr.is_null() || token_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(token_ptr, token_len)
        };
        let Ok(path) = std::str::from_utf8(slice::from_raw_parts(path_ptr, path_len)) else {
            return -2;
        };
        let payload = if payload_ptr.is_null() || payload_len == 0 {
            Vec::new()
        } else {
            slice::from_raw_parts(payload_ptr, payload_len).to_vec()
        };
        let pkt = CoapPacket::new_post(msg_id, token, path, payload);
        let Ok(encoded) = pkt.encode() else {
            return -2;
        };
        *out_len = encoded.len();
        if encoded.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, encoded.len()).copy_from_slice(&encoded);
        0
    }))
    .unwrap_or(-99)
}

// --- BLE / UWB Nearby Discovery & Wi-Fi P2P Handoff FFI ---

#[no_mangle]
pub unsafe extern "C" fn miplay_ble_parse_advertisement(
    raw_ptr: *const u8,
    raw_len: usize,
    rssi_dbm: i8,
    tx_power_dbm: i8,
    out_json_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if raw_ptr.is_null() || out_json_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let raw = slice::from_raw_parts(raw_ptr, raw_len);
        let Some(adv) = crate::nearby::parse_ble_advertisement(raw, rssi_dbm, tx_power_dbm) else {
            return -2;
        };
        let json = crate::nearby::ble_advertisement_to_json(&adv);
        let bytes = json.as_bytes();
        *out_len = bytes.len();
        if bytes.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_json_buf, bytes.len()).copy_from_slice(bytes);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub unsafe extern "C" fn miplay_p2p_encode_config_json(
    ssid_ptr: *const u8,
    ssid_len: usize,
    psk_ptr: *const u8,
    psk_len: usize,
    freq_mhz: u32,
    mac_ptr: *const u8,
    go_ip_be: u32,
    control_port: u16,
    out_buf: *mut u8,
    out_cap: usize,
    out_len: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if ssid_ptr.is_null() || out_buf.is_null() || out_len.is_null() {
            return -1;
        }
        let Ok(ssid) = std::str::from_utf8(slice::from_raw_parts(ssid_ptr, ssid_len)) else {
            return -2;
        };
        let psk = if psk_ptr.is_null() || psk_len == 0 {
            ""
        } else {
            match std::str::from_utf8(slice::from_raw_parts(psk_ptr, psk_len)) {
                Ok(s) => s,
                Err(_) => return -2,
            }
        };
        let mut go_mac = [0u8; 6];
        if !mac_ptr.is_null() {
            go_mac.copy_from_slice(slice::from_raw_parts(mac_ptr, 6));
        }
        let cfg = crate::nearby::P2pLinkConfig {
            ssid: ssid.to_string(),
            psk: psk.to_string(),
            freq_mhz,
            go_mac,
            go_ip: Ipv4Addr::from(go_ip_be.to_be_bytes()),
            control_port,
            id_hash: Vec::new(),
        };
        let bytes = cfg.encode_json();
        *out_len = bytes.len();
        if bytes.len() > out_cap {
            return -3;
        }
        slice::from_raw_parts_mut(out_buf, bytes.len()).copy_from_slice(&bytes);
        0
    }))
    .unwrap_or(-99)
}

#[no_mangle]
pub extern "C" fn miplay_uwb_is_pointed_at(
    distance_cm: u32,
    azimuth_deg: f32,
    elevation_deg: f32,
    max_distance_cm: u32,
    max_azimuth_deg: f32,
    max_elevation_deg: f32,
) -> i32 {
    catch_unwind(|| {
        let cfg = crate::nearby::UwbPointingConfig {
            max_distance_cm,
            max_azimuth_deg,
            max_elevation_deg,
            ema_alpha: 1.0,
        };
        if crate::nearby::uwb_is_pointed_at(distance_cm, azimuth_deg, elevation_deg, &cfg) {
            1
        } else {
            0
        }
    })
    .unwrap_or(-99)
}
