# MiPlayCore

OS-agnostic, pure-`std` Rust core implementing the Xiaomi HyperOS 2.0 MiPlay audio streaming protocol with a panic-safe C ABI (`cdylib` + `rlib`).

## Features

- Zero external crates, zero OS-specific code
- WFD / RTSP V1 & V2 source state machine with receiver-aware codec negotiation (`wfd_audio_codecs_v2: 1 1` AAC-LC, `0 1` LPCM, `2 1` AAC-ELD)
- HyperOS 2.0 media stream encryption (`wfd_content_SP_protection`, M4 XOR-masked key/IV, per-AU `data_len` cap, PES `0x8E` + 16-byte IV)
- `VIDEO_LATENCY` telemetry parsing & EMA recommended buffer sizing
- MPEG-TS audio muxing (AAC-LC `0x0F`, LPCM `0x83`, AAC-ELD `0x8C`, FLAC `0x91`, LHDC `0x93`) and interleaved RTP/TCP packetization
- UDP `WfdTimerPacket` + `ClockSync` drift regression & 1 s late-join `AudioHistoryBuffer`
- TCP control channel (`8899`), `SafetyData` crypto primitives (SHA-1/SHA-256/HMAC/AES-128-CBC), CoAP protobuf mailbox, multi-room hub
- Nearby discovery codecs & state machines (BLE `0xFE95`/`0x038F`, UWB pointing filter, Wi-Fi P2P handoff)

## Build & Test

```bash
cargo test --jobs 1
cargo build --release
```
