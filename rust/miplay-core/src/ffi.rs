//! Panic-safe C ABI exported by `miplay_core.dll` for WinUI/C# (and future multi-platform hosts).

use std::net::Ipv4Addr;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::slice;

use crate::audio_formats::{AudioCodecPreference, AudioFormats};
use crate::clock_sync::{ClockSync, TimerSample};
use crate::control::CommandFrame;
use crate::discovery::build_mdns_ptr_query;
use crate::dlna_http::{DlnaHttpStreamServer, DlnaServerStats};
use crate::mpeg_ts::MpegTsAudioMuxer;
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

#[no_mangle]
pub unsafe extern "C" fn miplay_engine_destroy(handle: *mut MiPlayStreamEngine) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            drop(Box::from_raw(handle));
        }
    }));
}
