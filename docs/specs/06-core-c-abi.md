# 06 — Shared C/C++ Core ABI (`mimiwire_core.h`) & Root Optional Extensions

> Status: **FROZEN (v1.0)** · Owner: **Antigravity Architect (Gemini)**  
> Build Targets:
> - Windows x64: `mimiwire_core.dll` (built via `zig cc` on `E:\DevTools\zig`, zero MSVC required)
> - Android arm64-v8a: `libmimiwire_core.so` (built via Android NDK r28+ with `-Wl,-z,max-page-size=16384` for Android 15–17 16 KB ELF page alignment, plus thin JNI bridge `libmimiwire_jni.so` or combined `.so`)

## 1. Responsibility Boundary of `mimiwire-core`
`mimiwire-core` is **100% pure, platform-independent C11/C++20** with ZERO OS socket/audio/UI dependencies. It owns the entire real-time media & DSP hot path so Windows and Android behave identically:

1. **Wire Header & RED Framing**: Deterministic serialize/deserialize of the 16-byte header + RED piggyback frames + Stream 2-byte length prefix framing.
2. **Opus Codec Wrapper** (statically linked pinned `libopus 1.5.x`, NEON enabled on arm64, SSE/AVX on x64):
   - DTX explicitly disabled (`OPUS_SET_DTX(0)`).
   - Supports on-the-fly bitrate / complexity updates with zero re-init; `mw_encoder_update_opus_app` re-initializes the pre-allocated `OpusEncoder` in-place via `opus_encoder_init` (zero heap allocation, re-applying bitrate & `DTX=0`, clearing RED history while keeping handle & session sequence intact).
3. **Layer 1 Adaptive Jitter Buffer**:
   - Seq wrap-safe ring map, RED recovery prior to Opus PLC, fast-expand / slow-shrink (silence/low-energy trim).
4. **Layer 2 Playback FIFO + Drift Controller + Resampler** (statically linked `speexdsp` resampler, quality 4):
   - Feedforward linear regression + PI feedback with deadband, anti-windup clamp (`±300 ppm` steady, `±1000 ppm` hard max), and integrator freeze/reset on mode/target changes.
   - Smooth 5 ms cosine crossfade on explicit rebuffer or underrun recovery.
5. **Gain & Soft Limiter**: Prevent digital clipping (`> 0 dBFS`) when software gain > 0 dB is applied.
6. **`ChaosLink` Deterministic Simulator**: Pure C++ test harness injecting seeded loss, burst jitter, reordering, and `±200 ppm` clock drift for sub-second CI/unit verification.

> Note on AES-256-GCM & ECDH P-256: Handshake (ECDH + HKDF) uses native platform crypto (`.NET` / Android JCA) to avoid shipping OpenSSL. Per-frame AES-256-GCM runs either via platform hardware-accelerated AEAD right at the transport boundary (zero extra C crypto dependencies!) or via an injected callback — keeping `mimiwire-core` tiny, auditable, and dependency-minimal.

## 2. Flat C ABI Sketch (`core/include/mimiwire_core.h`)
```c
#pragma once
#include <stdint.h>
#include <stddef.h>

#if defined(_WIN32) && defined(MW_BUILDING_CORE)
  #define MW_API __declspec(dllexport)
#elif defined(_WIN32)
  #define MW_API __declspec(dllimport)
#else
  #define MW_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct mw_encoder mw_encoder_t;
typedef struct mw_receiver mw_receiver_t;

typedef enum {
    MW_OK = 0,
    MW_INVALID_ARGUMENT = -1,
    MW_INVALID_FRAME = -2,
    MW_BUFFER_TOO_SMALL = -3,
    MW_CODEC_ERROR = -4
} mw_status_t;

typedef enum {
    MW_CODEC_OPUS  = 1,
    MW_CODEC_PCM16 = 2
} mw_codec_t;

typedef enum {
    MW_OPUS_AUDIO    = 0,
    MW_OPUS_LOWDELAY = 1
} mw_opus_app_t;

typedef struct {
    mw_codec_t    codec;
    mw_opus_app_t opus_app;
    uint16_t      frame_ms;      /* 5, 10, or 20 */
    uint32_t      bitrate_bps;   /* 32000..510000 */
    uint8_t       red_depth;     /* 0, 1, or 2 */
    uint8_t       stream_id;     /* 1..4 */
    uint8_t       cfg_epoch;
} mw_encoder_config_t;

typedef struct {
    uint16_t target_buf_ms;
    uint16_t min_buf_ms;
    uint16_t max_buf_ms;
    uint8_t  adaptive;           /* 0=fixed, 1=adaptive */
    float    gain_db;
    uint8_t  limiter_enabled;
} mw_receiver_config_t;

typedef struct {
    uint8_t  ver_type;
    uint8_t  flags;
    uint8_t  stream_id;
    uint8_t  cfg_epoch;
    uint32_t seq;
    uint32_t ts_samples;
    uint16_t payload_len;
    uint16_t aux;
} mw_frame_header_t;

typedef struct {
    float    target_buf_ms;
    float    actual_buf_ms;
    float    jitter_ms;
    float    drift_ppm;
    double   resample_ratio;
    uint64_t rx_packets;
    uint64_t rx_late_packets;
    uint64_t rx_lost_packets;
    uint64_t red_recovered;
    uint64_t plc_frames;
    uint64_t underruns;
    uint64_t overruns;
    float    peak_l;
    float    peak_r;
} mw_receiver_stats_t;

/* Header wire serialization (16 bytes LE) */
MW_API int32_t mw_header_encode(const mw_frame_header_t* hdr, uint8_t out_16[16]);
MW_API int32_t mw_header_decode(const uint8_t in_16[16], mw_frame_header_t* out_hdr);

/* Encoder lifecycle & hot path (zero heap alloc during encode) */
MW_API mw_encoder_t* mw_encoder_create(const mw_encoder_config_t* cfg);
MW_API void          mw_encoder_destroy(mw_encoder_t* enc);
MW_API void          mw_encoder_reset(mw_encoder_t* enc);
MW_API int32_t       mw_encoder_update_bitrate(mw_encoder_t* enc, uint32_t bitrate_bps);
MW_API int32_t       mw_encoder_update_opus_app(mw_encoder_t* enc, mw_opus_app_t app);
MW_API int32_t       mw_encoder_encode(
    mw_encoder_t* enc,
    const float* interleaved_48k_stereo,
    uint32_t frame_count,
    uint64_t ts_samples,
    uint32_t seq,
    mw_frame_header_t* out_hdr,
    uint8_t* out_payload,
    uint32_t out_payload_cap);

/* Receiver (Jitter + RED + Opus/PCM Decode + Drift Resampler + Limiter) */
MW_API mw_receiver_t* mw_receiver_create(const mw_receiver_config_t* cfg);
MW_API void           mw_receiver_destroy(mw_receiver_t* rx);
MW_API void           mw_receiver_reset(mw_receiver_t* rx);
MW_API int32_t        mw_receiver_update_config(mw_receiver_t* rx, const mw_receiver_config_t* cfg);
MW_API int32_t        mw_receiver_push_packet(
    mw_receiver_t* rx,
    const mw_frame_header_t* hdr,
    const uint8_t* payload,
    uint32_t payload_len,
    uint64_t arrival_time_us);
MW_API int32_t        mw_receiver_process(mw_receiver_t* rx, uint64_t now_us);
MW_API int32_t        mw_receiver_pull_audio(
    mw_receiver_t* rx,
    float* out_interleaved_48k_stereo,
    uint32_t frame_count,
    uint64_t render_clock_samples,
    uint64_t now_us);
MW_API void           mw_receiver_get_stats(const mw_receiver_t* rx, mw_receiver_stats_t* out_stats);

#ifdef __cplusplus
}
#endif
```

### ABI results and ownership

Use the platform C calling convention, natural alignment and 32-bit enums on both targets. Define `MW_BUILDING_CORE` only when building the DLL. Header structs contain host-order fields. Only the explicit LE serializer yields the 16 bytes used as AAD.

| Entry points | Success | Failure |
|---|---|---|
| create | New owned handle; configuration copied | NULL for invalid configuration or initialization/allocation failure |
| header encode/decode | MW_OK | MW_INVALID_ARGUMENT for null pointers, MW_INVALID_FRAME for a header violating spec 02's link-independent rules |
| encoder updates, receiver update_config | MW_OK | MW_INVALID_ARGUMENT for null/invalid settings or Opus updates on PCM, MW_CODEC_ERROR for a codec failure |
| encode | MW_OK; byte count in out_hdr->payload_len | MW_INVALID_ARGUMENT for null/invalid inputs, MW_BUFFER_TOO_SMALL if the primary cannot fit, MW_CODEC_ERROR on codec failure |
| push_packet | MW_OK, including a late jitter-buffer discard | MW_INVALID_ARGUMENT for null pointers, MW_INVALID_FRAME for malformed media or length mismatch |
| process | MW_OK | MW_INVALID_ARGUMENT for null handle, MW_CODEC_ERROR on decoder/resampler failure |
| pull_audio | MW_OK; always fills frame_count stereo frames, zero-filling shortages and counting underruns | MW_INVALID_ARGUMENT for null pointers or zero frame_count |

On failure, discard output and retain the last valid configuration. No integer result returns a byte or frame count. Destroy accepts NULL. Reset and get_stats require valid pointers. All caller buffers are borrowed only for the duration of a call.

- **Encoder**: One DSP worker owns the handle. Pass a sequence reserved by the session to each encode and copy it unchanged to the header. Pass a payload capacity bounded by the current link limit. Audio timestamp is truncated to its low 32 bits. The input frame_count selects the configured initial or next supported Opus duration (240/480/960); on UDP chunk PCM to at most 240 frames. Reduce RED depth to fit the remaining capacity. On restart or config generation change reset codec state and clear RED history. Recreate with the new configuration when immutable fields (including cfg_epoch) change. Attach only the contiguous suffix of previous successful primary packets in the same epoch: for depth k require all k predecessors, modulo 2^32. A gap discards older history. Neither reset nor recreation changes session counters.
- **Receiver producer**: One Network/DSP worker per receiver serializes push_packet, process, update_config and reset. Push only decrypted, authenticated, replay-checked media for the receiver's stream. The worker calls process at playout deadlines even during packet loss, running jitter/RED/PLC, drift correction and limiting into a preallocated internal SPSC PCM ring. Use the same monotonic microsecond clock for arrival, process and render times.
- **Receiver consumer**: Exactly one real-time render thread calls pull_audio concurrently with the worker. It reads the SPSC ring and publishes its hardware frame position and time through lock-free atomics. It never runs the decoder, allocates or takes a lock. The caller needs no mutex between push and pull. Reset or replace ring/config state only while the consumer is quiescent or through a lock-free handoff acknowledged by the consumer. Stop prevents new handle access, then waits for in-flight calls off the callback thread before destruction.
- **Stats**: Any thread with a live handle may call get_stats. Fields are independent relaxed atomic observations and may span several instants. Peak values are linear amplitudes; the telemetry adapter converts to finite dBFS for JSONL.

## 3. Optional Root & ADB Shell Extensions (Moto edge s XT2125-4 & OnePlus 13T)
Because both user devices have Root (`su`), MimiWire cleanly layers privileged capture behind the same `IAudioSource` interface while keeping Standard Non-Root mode 100% intact:

| Capture Mode | Requirement | UX & Technical Advantages | Delivery Phase |
|---|---|---|---|
| **Mode 1: Standard App (`MediaProjection`)** | Non-Root, zero USB/ADB | Works out-of-the-box on any Android 11–17 phone over Wi-Fi/BT/USB | **Phase 1 (MVP)** |
| **Mode 2: Root Direct Daemon (`su`)** | Rooted Android (Moto edge s / OnePlus 13T) | Wireless zero-popup start! Uses `su` to launch MimiWire's own APK class (`app_process`) with `CAPTURE_AUDIO_OUTPUT` / `REMOTE_SUBMIX`: automatic phone speaker mute, survives lock screen & ColorOS background kill, works over Wi-Fi & Bluetooth with NO PC ADB cable needed! | **Phase 4** (probed in **Phase 0 S1**!) |
| **Mode 3: ADB Shell Pro Mode** | Non-Root + USB/Wireless ADB | Same helper class launched via `adb shell app_process` for non-root devices | **Phase 4** |
| **Mode 4 (Experimental): Root Virtual Mic / Audio HAL** | Rooted Android | Investigated in Phase 0 S1 (inspect Moto edge s Audio HAL / ALSA / `tinymix`) to evaluate whether PC Mic → Phone system mic injection is cleanly feasible on rooted Android 17 | **Phase 5 (Optional)** |
