# 01 — Audio Format, Threading & Ownership Contract

> Status: **FROZEN (v1.0)** · Owner: **Antigravity Architect (Gemini)**  
> Scope: `mimiwire-core`, `windows/`, `android/`

## 1. Canonical Internal Audio Format
All internal audio buffers across `mimiwire-core`, Windows WASAPI adapters, and Android audio adapters MUST use one single canonical format:

- **Sample Rate**: `48000` Hz (fixed; never 44.1 kHz internally)
- **Channels**: `2` (stereo, interleaved `L, R, L, R...`)
- **Sample Type**: `float32` in `[-1.0f, +1.0f]`
- **Canonical Block Size**: `480` frames (`10 ms`, `960` floats, `3840` bytes)
  - Supported Codec Frame Durations: `5 ms` (`240` frames, USB/PCM), `10 ms` (`480` frames, default LAN/USB), `20 ms` (`960` frames, high-bitrate music / Bluetooth RFCOMM).
  - Uncompressed PCM wire blocks MUST chunk to `<= 5 ms` (`<= 240` stereo `int16` frames = `960` bytes) on Datagram links to stay strictly under 1200 B MTU payload budget.
- **Media Timestamp**: Per-stream monotonic `uint64_t` sample index at `48000 Hz`, advanced by frames produced on the source hardware clock. A packet timestamps its first stereo frame. Only the low 32 bits go on the wire; extend relative to adjacent media using signed modulo-2^32 deltas in sequence order. A reordered packet cannot advance the source clock.

## 2. Two-Layer Real-Time Engine Architecture
Do NOT merge network jitter handling and hardware clock drift compensation into a single control loop.

1. **Layer 1 — Network Jitter Buffer (`mw_jitter_buffer`)**:
   - Reorders incoming packets by `seq` (unsigned 32-bit wrap-safe) and `ts_samples`.
   - Applies RED (application-layer redundant previous frame) recovery before falling back to Opus PLC.
   - Adaptive target depth: **fast expand** (100 ms scale) on late-packet bursts, **slow shrink** (minute scale) via low-energy / silence trimming or gentle WSOLA — NEVER via pitch-shifting resampler.
   - Emits continuous `480`-frame blocks to Layer 2.
2. **Layer 2 — Playback FIFO + Hardware Clock Drift Compensator (`mw_drift_ctrl` + `speexdsp`)**:
   - Measures real consumer consumption rate against hardware audio clock (`IAudioClock::GetPosition` + QPC on Windows; `AudioTrack.getTimestamp()` / Oboe frame position on Android).
   - Uses long-window (30–60 s) linear regression feedforward + PI feedback on 1–2 s windowed minimum/median FIFO depth.
   - **Hard Ratio Clamps**: steady-state `±300 ppm` (`0.9997`–`1.0003`), hard cap `±1000 ppm`.
   - **Integrator Freeze/Reset**: MUST freeze or reset PI integrator whenever jitter target depth changes, stream restarts, device switches, or an underrun/rebuffer occurs.
   - Large backlog (> `target + 80 ms`) resolves via explicit rebuffer with `5 ms` cosine crossfade, NOT aggressive speed-up.

## 3. Thread Ownership & Zero-Allocation Rules
- **Audio Capture / Render Callbacks (Real-Time Priority / MMCSS `Pro Audio`)**:
  - **FORBIDDEN**: locks/mutexes that can contend with UI/network, `async/await`, heap allocations (`new`/`malloc`), logging I/O, network I/O, or direct UI event marshalling.
  - **ALLOWED**: lock-free Single-Producer Single-Consumer (SPSC) ring buffer reads/writes and relaxed atomic counter/peak writes.
- **DSP / Network Worker Thread**:
  - Owns encoder/decoder, jitter buffer, drift resampler, AEAD crypto, and socket send/receive loops.
- **UI Thread**:
  - Reads atomic peak levels (left/right RMS & peak) and telemetry snapshots on a `30 Hz` timer. Audio threads NEVER push messages to UI threads.
- **Managed C# Hot-Path Verification**:
  - Windows audio callback/pump unit tests MUST assert zero per-block heap allocation using `GC.GetAllocatedBytesForCurrentThread()`.
- **Lifecycle Safety**:
  - `Stop()` MUST be idempotent. Any thread may request stop; quiescing workers and releasing handles run off the callback thread.
  - Late audio callbacks arriving after `Stop()` begins MUST check an atomic active flag and immediately output silence / discard input without dereferencing freed handles.

## 4. Platform Audio Invariants
### Windows 11 (`WASAPI`)
- Use `IAudioClient3` low-latency shared mode for playback where supported (fallback to event-driven `IAudioClient`).
- For **PC System → Phone**, prefer Windows 11 **Process-Exclusion Loopback** (`AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS` excluding MimiWire's own PID) using lean `[GeneratedComInterface]` COM interop (NO NAudio on hot path). Explicitly specify `48kHz / 2ch / float32` with `AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM` and an agile/free-threaded completion handler.
- **Loopback Silence Synthesis**: WASAPI loopback produces zero callbacks when no system audio is playing. The capture pump MUST synthesize zeroed `10 ms` blocks using wall-clock pacing so the receiver never experiences false disconnects or corrupted drift estimates.
- **Virtual Mic Privacy Invariant**: Persist selected Windows output endpoints by **MMDevice Endpoint ID** (friendly name is display-only). If a virtual cable endpoint (e.g., `CABLE Input`) disappears, enter `OutputEndpointState.EndpointMissing` (spec 04) and **NEVER silently fall back to system speakers**.
- **Output Device Hotplug**: Register `IMMNotificationClient` to follow Windows default device changes only when user selected `"System Default"`.

### Android 17 (OnePlus 13T / Moto edge s XT2125-4)
- **Standard App Capture (`MediaProjection` + `AudioPlaybackCapture`)**:
  - Single-use token lifecycle: obtain user consent → start `mediaProjection` FGS → call `registerCallback(onStop)` → create `AudioRecord` (NO dummy `VirtualDisplay`).
  - Capture usages: `USAGE_MEDIA`, `USAGE_GAME`, `USAGE_UNKNOWN`; call `excludeUid(myUid)` by default (and MANDATORY whenever stream 2 PC→Phone playback is active; may only be disabled for unidirectional diagnostic self-tone loopback tests when stream 2 is stopped).
  - Playback `AudioTrack` / Oboe output MUST set `ALLOW_CAPTURE_BY_NONE` to prevent bidirectional loopback howling.
- **Optional Root / ADB Shell Capture (`IAudioSource` External PCM Provider)**:
  - `IAudioSource` abstracts audio acquisition so a privileged helper process (via `su` on rooted devices or `adb shell app_process` reusing the same APK) can capture via `REMOTE_SUBMIX` / system capture and feed canonical 48 kHz PCM over a local Unix abstract socket, enabling zero-popup start, lock-screen survival, and automatic phone speaker muting.
- **Foreground Service Types**: Declare `mediaProjection|microphone|mediaPlayback|connectedDevice`. NEVER use `dataSync`.
- **Acoustic Echo Warning**: Full-duplex loudspeaker + mic causes acoustic echo; UI defaults full-duplex to headset recommendation / push-to-talk until AEC is verified.
