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
