# MiPlay OH2P mpas/mpap receiver evidence

Date: 2026-12-28

Scope: offline static analysis only. No device shell, flashing, or live protocol
probe was performed while collecting this evidence.

## Artifact identity

- Extracted rootfs: `artifacts/firmware/mico_oh2p_1.62.41/rootfs-extracted`
- Source image: `artifacts/firmware/mico_oh2p_1.62.41/mico_all_3c21565bd_1.62.41.bin`
  - Size: `38,257,560` bytes
  - MD5: `e74b985a5e127c68ec317a03c21565bd`
  - SquashFS 4.0 (XZ, block size `131,072`) at file offset `0x3a8` (`936`), `bytes_used = 32,168,362` (`0x1ead9aa`), `inodes = 2,123`
  - Created: `2026-11-03 13:52:34`
- Hardware: `OH2P`
- ROM channel / version: `release` `1.62.41`

Key binaries:

- `usr/bin/mpas`: `1,472,988` bytes, ELF32 little-endian ARM, C++ symbols retained
- `usr/bin/mpap`: `1,680,668` bytes, ELF32 little-endian ARM, entry `0x0001e714`
- `usr/bin/mdnsd`: `386,824` bytes
- `usr/lib/libmicontinuity_sdk.so`: `1,324,800` bytes
- `usr/lib/libiotdcm.so`: present (no DLNA/UPnP MediaRenderer)

## Public OTA lookup reference (`grayupgrade/v2`)

```text
secret = "8007236f-a2d6-4847-ac83-c49395ad6d65"
raw    = "channel=<channel>&filterID=<SN>&locale=zh_CN&model=<model>&time=<unix_ts>&version=<version>&" + secret
s      = UPPERCASE_MD5(BASE64(raw))
url    = "http://api.miwifi.com/rs/grayupgrade/v2/<model>?model=<model>&version=<version>&channel=<channel>&filterID=<SN>&locale=zh_CN&time=<unix_ts>&s=<s>"
```

Observed OH2P responses on 2026-12-28 (`model=oh2p`, `version=1.0.0`, `filterID=00000/000000000`):

- `release`: `1.62.41` (`mico_all_3c21565bd_1.62.41.bin`, `38,257,560` bytes, MD5 `e74b985a5e127c68ec317a03c21565bd`)
- `stable`: `1.57.201` (`mico_all_4bd770a19_1.57.201.bin`, `36,041,848` bytes, MD5 `1b9637fc296ea47546023614bd770a19`)
- `current`: `1.55.8` (`mico_firmware_7f6348b47_1.55.8.bin`, `37,602,200` bytes, MD5 `fc7481b62c458b23bc8b0677f6348b47`)

## Service startup & discovery stack

`etc/init.d/miplay`:

- Starts `/usr/bin/mpas` with `procd_set_param nice -10` and `procd_set_param respawn 3600 5 0`.
- Stops via `ubus call mediaplayer notify_mdplay_status '{"status":0}'` and removes `/tmp/multiroom.fifo`.

DLNA / UPnP absence:

- No DLNA/UPnP `MediaRenderer` or `AVTransport` service exists under `etc/init.d/`, `usr/bin/`, or `usr/lib/`.
- `usr/lib/libiotdcm.so` only contains `urn:schemas-upnp-org:device:neabyawake:1`.
- Standard SSDP `MediaRenderer` discovery cannot find OH2P.

mDNS / Lyra discovery:

- Unlike LX06 `1.88.51` (which hardcodes `_miplay_audio._tcp.local.` in `mpas`), OH2P `1.62.41` `mpas` delegates service registration/discovery to `mirror::DiscoveryLyraImpl` backed by `usr/lib/libmicontinuity_sdk.so` and `usr/bin/mdnsd`.
- No literal `_miplay_audio._tcp.local.` string appears in OH2P `mpas` or `usr/bin/`.

## TCP 8899 `ControlManager` concurrency & commands (`usr/bin/mpas`)

Compared with LX06 `1.88.51` (`ServerApp`), OH2P `1.62.41` refactored TCP 8899 handling into `ControlManager`, preserving the same multi-client pool design:

- **Multi-client storage**:
  - `std::vector<std::shared_ptr<CtrlClient>>` at `[this + 0x30 .. 0x38]`.
  - Free-index list at `[this + 0x3c .. 0x44]`.
  - Active client index (`m_activeClientIndex`) at `[this + 0x4c]`.
- **`ControlManager::onAccept` (`0x60bc0`) & `addClient` (`0x60944`)**:
  - Allocates a new `CtrlClient`, assigns a free index or pushes back onto `m_clients`, writes `client->index` (`[client + 0xe8]`), logs `add client %d`.
  - Calls helper `0x5028c` (logs `client_ip=%s` and records client info in a map at `[this + 0x7c]`), helper `0x509e4` (sends auth challenge), and arms an auth countdown timer of `0xbb8` (`3000 ms`).
  - **No single-client cap**: accepting a second TCP 8899 connection does **not** kick or close existing clients.
- **`ControlManager::removeClient` (`0x65ecc`)**:
  - Only resets `m_activeClientIndex` (`[this + 0x4c]`) to `-1` when `m_activeClientIndex == client->index`.
  - Clears only `m_clients[client->index]` and pushes `client->index` back to the free-index list.
  - Disconnecting a short-lived probe/volume socket without sending `Cmd_Open` or `Cmd_Close` does not tear down another active client's playback session.
- **Idle commands (no `Cmd_Open` required after `0x0028` challenge)**:
  - `ControlManager::handleCmd_GetDeviceInfo` (`0x51ee4`): 0 references to `[this + 0x4c]`.
  - `ControlManager::handleCmd_GetVolume` (`0x520f8`): 0 references to `[this + 0x4c]`; reads directly from `SpeakerBus`.
  - `ControlManager::handleCmd_SetVolume` (`0x5ca40`): 0 references to `[this + 0x4c]`; clamps `0..=100` and writes directly via `SpeakerBus`.
- **Client version gate**:
  - `isAllowToAccessMiPlay` checks client version strings and logs `version:%s < version:%s not allow to access!` on rejection.

## Media receiver & clock sync (`usr/bin/mpap`)

`SyncPlayer` (`N6mirror10SyncPlayerE`):

- Methods present: `playWait`, `checkSyncStatus`, `syncPlayTime`, `outPCM`, `threadLoop`, `muteAudio`, `zeroVolumeAudio`, `SetTimeOffset`.
- Sync logs:
  - `SyncPlayer::playWait [%lld]`
  - `first_sync:%d waitTime:%lld offsetSize:%d`
  - `no sync, sys time:%lld, time offset:%lld`
  - `needOffsetTime:%lld  sysTime:%lld timeOffset:%lld playTime:%lld`
  - `audio sync,bufSize:%d, isSpace:%d, st:%lld, pt:%lld, pts:%lld, so:%lld, no:%lld`
  - `update time offset:%lld` / `set time offset:%lld`
- **No `PCR` dependency**: the literal `PCR` / `pcr` does not appear in `mpap`. Playback scheduling depends on `sysTime` (UDP Timer clock), `timeOffset` (RTSP `TIME_OFFSET`), and PES `pts`.

`ATSParser.cpp` (`N6mirror9ATSParserE`):

- Handles AAC (`onPayloadData audio stream`), LPCM (`onPayloadData audio pcm stream`), and AAC-ELD (`onPayloadData audio aaceld stream`).
- Decrypts payloads using per-PES IV/counter state (`mTrackIndex:%x, mInputCTR:%llx`, logs `decrypt err` on failure).
- Strict length / descriptor assertions:
  - `ATSParser.cpp:561 CHECK_GE( desc_bytes_remaining,2 + descLength) failed:`
  - `ATSParser.cpp:574 CHECK_EQ( desc_bytes_remaining,0u) failed:`
  - `TSPacketizer.cpp:750 CHECK_LE( PES_header_size,188u - 4u) failed:`
  - `PES packet does not carry enough data to contain payload. (numBitsLeft = %zu, required = %u)`

`PlayerRenderer.cpp`:

- Contains strict `CHECK` assertions including `PlayerRenderer.cpp:1605 CHECK_EQ( copy % mCurrentPcmInfo.mBytesPerFrame,0U) failed:`.
- Any assertion failure aborts `mpap`, manifesting on the sender side as an immediate TCP RST (`10054`).
- Relevant codec capability strings: `wfd_audio_codecs_v2: %d %d`, `wfd_audio_codecs_v2 support type %d`, `LPCM 00000002 00`, `LPCM error!!!!!`, `AAC error!!!!!`.

`ElementaryStreamQueue::dequeueAccessUnitPCMAudio` (`0x15b54c`):

- Parses the `0xFF 0x03` 14-byte V2 LPCM config header (`channels`, `bitsPerSample`, `sampleRate`, `samplesPerFrame`).
- At `0x15b8a4..0x15b8c0`, computes `frameBytes = ((channels * bitsPerSample) >> 3) * samplesPerFrame` and stores it via `mMirrorOption->setInt32(0x100030, frameBytes)`.
- Combined with `PlayerRenderer.cpp:1605 CHECK_EQ(copy % mCurrentPcmInfo.mBytesPerFrame, 0U)`, every subsequent V2 LPCM access unit must have a PCM payload byte length matching AU 0's declared `samplesPerFrame` (otherwise `mpap` aborts on the first mismatched AU and resets the TCP connection).

`MiPlay_AudioDecodeImpl::open` (`0x000321dc..0x00032454`):

- Compares the MIME string only against `"audio/mp4a-latm"` (`0x00032258` -> `0x00171fbc`) and `"audio/aac-eld"` (`0x00032274` -> `0x00171fd8`).
- No `"audio/raw"` branch exists; falling through reaches `0x0003241c`, logging `[%s:%d]failed create %s decoder` for `"audio/raw"` and returning failure (closing the RTSP TCP session). OH2P therefore behaves like LX06 (`audio-speaker-mico-cloud`) in advertising raw LPCM bits in M3 without shipping a raw LPCM decoder.

## Cross-reference with LX06 `1.88.51`

- Same multi-client TCP 8899 pool architecture (`ServerApp` in LX06 vs `ControlManager` in OH2P).
- Same idle `GetDeviceInfo` / `GetVolume` / `SetVolume` support after `0x0028` challenge.
- Difference in discovery: LX06 advertises `_miplay_audio._tcp.local.` directly in `mpas`, whereas OH2P uses `DiscoveryLyraImpl` (`libmicontinuity_sdk.so` + `mdnsd`) and ships no DLNA/UPnP `MediaRenderer`.
- See also: [miplay-lx06-mpas-receiver-evidence.md](miplay-lx06-mpas-receiver-evidence.md).
