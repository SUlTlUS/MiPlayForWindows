//! Zero-GC HTTP/1.1 live WAV streaming server for DLNA MediaRenderers.

use std::collections::VecDeque;
use std::io::{ErrorKind, Read, Write};
use std::net::{Ipv4Addr, Shutdown, SocketAddrV4, TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Duration;

const MAX_QUEUED_CHUNKS: usize = 32;

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct DlnaServerStats {
    pub port: u16,
    pub connected: u16,
    pub reserved: u32,
    pub frames_sent: u64,
    pub bytes_sent: u64,
}

/// Builds a 44-byte RIFF/WAVE header with indefinite length (`0x7FFF_FFFF` / `0x7FFF_FFD8`)
/// suitable for live HTTP PCM streaming to DLNA MediaRenderers.
pub fn build_indefinite_wav_header(sample_rate: u32, channels: u16, bits_per_sample: u16) -> [u8; 44] {
    let block_align = channels * (bits_per_sample / 8);
    let byte_rate = sample_rate * block_align as u32;
    let data_size: u32 = 0x7FFF_FFD8;
    let riff_size: u32 = data_size + 36;

    let mut hdr = [0u8; 44];
    hdr[0..4].copy_from_slice(b"RIFF");
    hdr[4..8].copy_from_slice(&riff_size.to_le_bytes());
    hdr[8..12].copy_from_slice(b"WAVE");
    hdr[12..16].copy_from_slice(b"fmt ");
    hdr[16..20].copy_from_slice(&16u32.to_le_bytes()); // PCM fmt chunk size
    hdr[20..22].copy_from_slice(&1u16.to_le_bytes());  // PCM format = 1
    hdr[22..24].copy_from_slice(&channels.to_le_bytes());
    hdr[24..28].copy_from_slice(&sample_rate.to_le_bytes());
    hdr[28..32].copy_from_slice(&byte_rate.to_le_bytes());
    hdr[32..34].copy_from_slice(&block_align.to_le_bytes());
    hdr[34..36].copy_from_slice(&bits_per_sample.to_le_bytes());
    hdr[36..40].copy_from_slice(b"data");
    hdr[40..44].copy_from_slice(&data_size.to_le_bytes());
    hdr
}

struct SharedDlnaState {
    stop: AtomicBool,
    connected: AtomicBool,
    frames_sent: AtomicU64,
    bytes_sent: AtomicU64,
    queue: Mutex<VecDeque<Vec<u8>>>,
    cvar: Condvar,
    active_stream: Mutex<Option<TcpStream>>,
}

pub struct DlnaHttpStreamServer {
    bind_addr: Ipv4Addr,
    sample_rate: u32,
    channels: u16,
    bits_per_sample: u16,
    port: u16,
    shared: Arc<SharedDlnaState>,
    thread: Option<JoinHandle<()>>,
}

impl DlnaHttpStreamServer {
    pub fn new(bind_addr: Ipv4Addr, sample_rate: u32, channels: u16, bits_per_sample: u16) -> Self {
        Self {
            bind_addr,
            sample_rate,
            channels,
            bits_per_sample,
            port: 0,
            shared: Arc::new(SharedDlnaState {
                stop: AtomicBool::new(false),
                connected: AtomicBool::new(false),
                frames_sent: AtomicU64::new(0),
                bytes_sent: AtomicU64::new(0),
                queue: Mutex::new(VecDeque::with_capacity(MAX_QUEUED_CHUNKS)),
                cvar: Condvar::new(),
                active_stream: Mutex::new(None),
            }),
            thread: None,
        }
    }

    pub fn port(&self) -> u16 {
        self.port
    }

    pub fn start(&mut self, requested_port: u16) -> Result<u16, String> {
        let listener = TcpListener::bind(SocketAddrV4::new(self.bind_addr, requested_port))
            .map_err(|e| format!("failed to bind DLNA HTTP listener: {}", e))?;
        listener.set_nonblocking(true).map_err(|e| e.to_string())?;
        self.port = listener.local_addr().map_err(|e| e.to_string())?.port();

        self.shared.stop.store(false, Ordering::Release);
        let shared = Arc::clone(&self.shared);
        let sample_rate = self.sample_rate;
        let channels = self.channels;
        let bits = self.bits_per_sample;

        self.thread = Some(thread::spawn(move || {
            let wav_header = build_indefinite_wav_header(sample_rate, channels, bits);
            let http_headers = concat!(
                "HTTP/1.1 200 OK\r\n",
                "Content-Type: audio/wav\r\n",
                "transferMode.dlna.org: Streaming\r\n",
                "contentFeatures.dlna.org: DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n",
                "Accept-Ranges: none\r\n",
                "Cache-Control: no-store\r\n",
                "Connection: close\r\n\r\n",
            );

            while !shared.stop.load(Ordering::Acquire) {
                let mut stream = match listener.accept() {
                    Ok((s, _)) => s,
                    Err(ref e) if e.kind() == ErrorKind::WouldBlock => {
                        thread::sleep(Duration::from_millis(5));
                        continue;
                    }
                    Err(_) => break,
                };
                let _ = stream.set_nodelay(true);
                let _ = stream.set_nonblocking(false);
                let _ = stream.set_read_timeout(Some(Duration::from_secs(2)));
                let _ = stream.set_write_timeout(Some(Duration::from_secs(2)));

                let mut req_buf = [0u8; 2048];
                let Ok(n) = stream.read(&mut req_buf) else {
                    continue;
                };
                if n == 0 {
                    continue;
                }
                let req = String::from_utf8_lossy(&req_buf[..n]);
                let is_head = req.starts_with("HEAD ");

                if stream.write_all(http_headers.as_bytes()).is_err() || stream.flush().is_err() {
                    continue;
                }
                if is_head {
                    let _ = stream.shutdown(Shutdown::Both);
                    continue;
                }

                // GET streaming session
                if let Ok(stream_clone) = stream.try_clone() {
                    if let Ok(mut slot) = shared.active_stream.lock() {
                        *slot = Some(stream_clone);
                    }
                }
                shared.connected.store(true, Ordering::Release);
                if stream.write_all(&wav_header).is_err() || stream.flush().is_err() {
                    shared.connected.store(false, Ordering::Release);
                    if let Ok(mut slot) = shared.active_stream.lock() {
                        slot.take();
                    }
                    continue;
                }
                shared.bytes_sent.fetch_add(wav_header.len() as u64, Ordering::Relaxed);

                while !shared.stop.load(Ordering::Acquire) {
                    let chunk = {
                        let Ok(q) = shared.queue.lock() else { break };
                        let mut q = q;
                        while q.is_empty() && !shared.stop.load(Ordering::Acquire) {
                            match shared.cvar.wait_timeout(q, Duration::from_millis(50)) {
                                Ok((guard, _)) => q = guard,
                                Err(_) => return,
                            }
                        }
                        if shared.stop.load(Ordering::Acquire) && q.is_empty() {
                            break;
                        }
                        q.pop_front()
                    };
                    if let Some(bytes) = chunk {
                        if stream.write_all(&bytes).is_err() {
                            break;
                        }
                        let _ = stream.flush();
                        shared.frames_sent.fetch_add(1, Ordering::Relaxed);
                        shared.bytes_sent.fetch_add(bytes.len() as u64, Ordering::Relaxed);
                    }
                }

                shared.connected.store(false, Ordering::Release);
                if let Ok(mut slot) = shared.active_stream.lock() {
                    if let Some(s) = slot.take() {
                        let _ = s.shutdown(Shutdown::Both);
                    }
                }
            }
        }));

        Ok(self.port)
    }

    pub fn push_pcm(&self, pcm: &[u8]) -> Result<(), &'static str> {
        if pcm.is_empty() {
            return Ok(());
        }
        let mut q = self.shared.queue.lock().map_err(|_| "queue poisoned")?;
        if q.len() >= MAX_QUEUED_CHUNKS {
            q.pop_front();
        }
        q.push_back(pcm.to_vec());
        self.shared.cvar.notify_one();
        Ok(())
    }

    pub fn stats(&self) -> DlnaServerStats {
        DlnaServerStats {
            port: self.port,
            connected: if self.shared.connected.load(Ordering::Acquire) { 1 } else { 0 },
            reserved: 0,
            frames_sent: self.shared.frames_sent.load(Ordering::Relaxed),
            bytes_sent: self.shared.bytes_sent.load(Ordering::Relaxed),
        }
    }

    pub fn stop(&mut self) {
        self.shared.stop.store(true, Ordering::Release);
        self.shared.cvar.notify_all();
        if let Ok(mut slot) = self.shared.active_stream.lock() {
            if let Some(s) = slot.take() {
                let _ = s.shutdown(Shutdown::Both);
            }
        }
        if let Some(h) = self.thread.take() {
            let _ = h.join();
        }
    }
}

impl Drop for DlnaHttpStreamServer {
    fn drop(&mut self) {
        self.stop();
    }
}
