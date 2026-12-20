#include "mimiwire_core.h"
#include "mw_chaos_link.h"

#include <math.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
static void yield_thread(void) { SwitchToThread(); }
#else
#include <pthread.h>
#include <sched.h>
static void yield_thread(void) { sched_yield(); }
#endif

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #condition); \
        exit(EXIT_FAILURE); \
    } \
} while (0)

static const mw_encoder_config_t opus_cfg = {
    MW_CODEC_OPUS, MW_OPUS_AUDIO, 10, 160000, 2, 2, 7
};

static mw_receiver_config_t receiver_config(uint16_t target)
{
    return (mw_receiver_config_t){target, 20, 120, 0, 0.0f, 1};
}

static void make_tone(float pcm[MW_BLOCK * MW_CHANNELS])
{
    for (unsigned i = 0; i < MW_BLOCK; ++i) {
        double phase = (6.283185307179586 / MW_RATE) * i;
        pcm[2 * i] = (float)(0.4 * sin(phase * 1000) + 0.12 * sin(phase * 300));
        pcm[2 * i + 1] = (float)(0.3 * sin(phase * 1000) + 0.15 * sin(phase * 400));
    }
}

static void check_encoder(void)
{
    mw_encoder_t *enc = mw_encoder_create(&opus_cfg);
    CHECK(enc);
    float pcm[2 * 960] = {0};
    make_tone(pcm);
    uint8_t bytes[MW_MAX_PAYLOAD], plain[MW_MAX_PAYLOAD], prior[MW_MAX_PAYLOAD];
    mw_frame_header_t h;

    CHECK(mw_encoder_encode(enc, pcm, 480, UINT64_C(0x123456789), UINT32_MAX - 1,
                            &h, bytes, sizeof(bytes)) == MW_OK);
    CHECK(h.ts_samples == 0x23456789 && h.flags == MW_FLAG_SYNC && h.aux == 0);
    uint16_t first = h.payload_len;
    memcpy(prior, bytes, first);
    CHECK(mw_encoder_encode(enc, pcm, 480, 480, UINT32_MAX, &h, bytes, sizeof(bytes)) == MW_OK);
    CHECK(h.flags == MW_FLAG_RED && bytes[h.aux] == 1);
    CHECK(mw_read_le16(bytes + h.aux + 1) == first);
    CHECK(memcmp(prior, bytes + h.aux + 3, first) == 0);
    uint16_t second = h.aux;
    memcpy(plain, bytes, second);
    CHECK(mw_encoder_encode(enc, pcm, 480, 960, 0, &h, bytes, sizeof(bytes)) == MW_OK);
    CHECK(h.flags == MW_FLAG_RED && bytes[h.aux] == 2);
    CHECK(mw_read_le16(bytes + h.aux + 1) == second);
    CHECK(memcmp(plain, bytes + h.aux + 3, second) == 0);
    CHECK(mw_read_le16(bytes + h.aux + 3 + second) == first);
    CHECK(memcmp(prior, bytes + h.aux + 5 + second, first) == 0);

    CHECK(mw_encoder_encode(enc, pcm, 480, 1440, 1, &h, bytes, 1) == MW_BUFFER_TOO_SMALL);
    CHECK(mw_encoder_encode(enc, pcm, 480, 1920, 2, &h, bytes, sizeof(bytes)) == MW_OK);
    CHECK(!(h.flags & MW_FLAG_RED));
    CHECK(mw_encoder_update_opus_app(enc, MW_OPUS_AUDIO) == MW_OK);
    CHECK(mw_encoder_encode(enc, pcm, 240, 2400, 3, &h, bytes, sizeof(bytes)) == MW_OK);
    CHECK(h.flags == MW_FLAG_RED && bytes[h.aux] == 1);
    CHECK(mw_encoder_update_bitrate(enc, 128000) == MW_OK);
    CHECK(mw_encoder_update_opus_app(enc, MW_OPUS_LOWDELAY) == MW_OK);
    CHECK(mw_encoder_encode(enc, pcm, 960, 2640, 4, &h, bytes, sizeof(bytes)) == MW_OK);
    CHECK(h.seq == 4 && !(h.flags & MW_FLAG_RED));
    CHECK(mw_encoder_update_opus_app(enc, (mw_opus_app_t)2) == MW_INVALID_ARGUMENT);
    mw_encoder_reset(enc);
    CHECK(mw_encoder_encode(enc, pcm, 480, 3600, 5, &h, bytes, sizeof(bytes)) == MW_OK);
    CHECK(!(h.flags & MW_FLAG_RED));
    mw_encoder_destroy(enc);

    /* Identical encoder histories let the test set exact RED byte boundaries. */
    enc = mw_encoder_create(&opus_cfg);
    mw_encoder_t *reference = mw_encoder_create(&opus_cfg);
    CHECK(enc && reference);
    mw_frame_header_t ref;
    for (uint32_t seq = 0; seq < 4; ++seq) {
        CHECK(mw_encoder_encode(reference, pcm, 480, seq * 480, seq, &ref, plain, sizeof(plain)) == MW_OK);
        unsigned cap = sizeof(bytes);
        if (seq == 2)
            cap = ref.aux + 3u + mw_read_le16(plain + ref.aux + 1);
        if (seq == 3)
            cap = ref.aux;
        CHECK(mw_encoder_encode(enc, pcm, 480, seq * 480, seq, &h, bytes, cap) == MW_OK);
        CHECK(h.payload_len == (seq < 2 ? ref.payload_len : cap));
        CHECK(memcmp(bytes, plain, seq == 2 ? ref.aux : h.payload_len) == 0);
        if (seq == 2) {
            CHECK(ref.flags & MW_FLAG_RED);
            CHECK(plain[ref.aux] == 2 && bytes[h.aux] == 1);
            CHECK(memcmp(bytes + h.aux + 1, plain + ref.aux + 1, cap - h.aux - 1) == 0);
        }
        if (seq == 3)
            CHECK(!(h.flags & MW_FLAG_RED) && h.aux == 0);
    }
    mw_encoder_destroy(reference);
    mw_encoder_destroy(enc);

    mw_encoder_config_t pcm_cfg = {MW_CODEC_PCM16, MW_OPUS_AUDIO, 5, 160000, 0, 3, 1};
    enc = mw_encoder_create(&pcm_cfg);
    CHECK(enc);
    const float edge[] = {-2, 2, -0.5f, 0.5f};
    CHECK(mw_encoder_encode(enc, edge, 2, 3, 1, &h, bytes, sizeof(bytes)) == MW_OK);
    const uint8_t expected[] = {0x00, 0x80, 0xff, 0x7f, 0x00, 0xc0, 0x00, 0x40};
    CHECK(h.aux == 2 && h.payload_len == sizeof(expected));
    CHECK(memcmp(bytes, expected, sizeof(expected)) == 0);
    CHECK(mw_encoder_update_bitrate(enc, 128000) == MW_INVALID_ARGUMENT);
    CHECK(mw_encoder_update_opus_app(enc, MW_OPUS_LOWDELAY) == MW_INVALID_ARGUMENT);
    mw_encoder_destroy(enc);
}

/* Spec 02: a datagram carries at most 1200 payload bytes. */
enum { UDP_BUDGET = 1200, OPUS_FRAMES = 960, PACKETS = 25 };
enum signal_kind { TONE, SPEECH, MUSIC, TRANSITION };
static const char *const signals[] = {"tone", "speech", "music", "silence-to-tone"};

static void make_signal(float *pcm, unsigned frames, enum signal_kind kind)
{
    uint32_t noise = 42;
    for (unsigned i = 0; i < frames; ++i) {
        double t = (6.283185307179586 / MW_RATE) * i;
        for (unsigned ch = 0; ch < MW_CHANNELS; ++ch) {
            double value = 0.4 * sin(440 * t + ch * 0.4);
            if (kind == TRANSITION && i < 5 * OPUS_FRAMES) {
                value = 0;
            } else if (kind == SPEECH) {
                double pitch = 165 * t + 2 * sin(4 * t) + ch * 0.1;
                value = (0.32 + 0.16 * sin(6 * t)) *
                        (sin(pitch) + 0.45 * sin(3 * pitch) + 0.25 * sin(7 * pitch));
            } else if (kind == MUSIC) {
                noise = noise * 1664525u + 1013904223u;
                value += 0.2 * sin((660 + 220 * ch) * t) + 0.12 * (2.0 * noise / UINT32_MAX - 1);
                if (i < MW_RATE / 200) /* Transient attack 5 ms into the first packet. */
                    value = 0;
            }
            pcm[i * MW_CHANNELS + ch] = (float)value;
        }
    }
}

static void check_opus_rollback(void)
{
    const mw_encoder_config_t cfg = {MW_CODEC_OPUS, MW_OPUS_AUDIO, 20, 320000, 1, 2, 0};
    mw_encoder_t *enc = mw_encoder_create(&cfg), *reference = mw_encoder_create(&cfg);
    CHECK(enc && reference);
    float pcm[OPUS_FRAMES * MW_CHANNELS];
    make_signal(pcm, OPUS_FRAMES, TONE);
    uint8_t bytes[MW_MAX_PAYLOAD], plain[MW_MAX_PAYLOAD];
    mw_frame_header_t h, ref;
    for (unsigned seq = 0; seq < 3; ++seq) {
        unsigned ts = seq * OPUS_FRAMES;
        CHECK(mw_encoder_encode(reference, pcm, OPUS_FRAMES, ts, seq, &ref, plain, sizeof(plain)) == MW_OK);
        unsigned primary = ref.aux ? ref.aux : ref.payload_len;
        CHECK(primary > 2);
        unsigned short_cap = primary >= UDP_BUDGET ? UDP_BUDGET - 1 : primary - 1;
        CHECK(mw_encoder_encode(enc, pcm, OPUS_FRAMES, ts, seq, &h, bytes, 1) == MW_BUFFER_TOO_SMALL);
        CHECK(mw_encoder_encode(enc, pcm, OPUS_FRAMES, ts, seq, &h, bytes, short_cap) == MW_BUFFER_TOO_SMALL);
        CHECK(mw_encoder_encode(enc, pcm, OPUS_FRAMES, ts, seq, &h, bytes, sizeof(bytes)) == MW_OK);
        CHECK(h.flags == ref.flags && h.aux == ref.aux && h.payload_len == ref.payload_len);
        CHECK(memcmp(bytes, plain, h.payload_len) == 0);
    }
    mw_encoder_destroy(reference);
    mw_encoder_destroy(enc);
}

static bool check_opus_budget(mw_encoder_config_t cfg, unsigned cap, enum signal_kind kind)
{
    /* Match the 40 ms prefill and drain the last two packets after EOS. */
    const mw_receiver_config_t rx_cfg = receiver_config(40);
    mw_receiver_t *rx = mw_receiver_create(&rx_cfg);
    mw_encoder_t *enc = mw_encoder_create(&cfg);
    CHECK(rx && enc);
    enum { SAMPLES = OPUS_FRAMES * MW_CHANNELS, DELAY = (312 + 32) * MW_CHANNELS };
    float pcm[PACKETS * SAMPLES], output[SAMPLES];
    make_signal(pcm, PACKETS * OPUS_FRAMES, kind);
    unsigned primary_bytes = 0, red = 0, previous = 0;
    uint8_t bytes[MW_MAX_PAYLOAD], prior[MW_MAX_PAYLOAD];
    double signal = 0, error = 0;
    for (unsigned i = 0; i < PACKETS + 2; ++i) {
        uint64_t now = i * 20000u;
        if (i < PACKETS) {
            mw_frame_header_t h;
            int status = mw_encoder_encode(enc, pcm + i * SAMPLES, OPUS_FRAMES, i * OPUS_FRAMES,
                                           i, &h, bytes, cap);
            if (status != MW_OK) {
                fprintf(stderr, "A01 %s %u kbps RED=%u cap=%u frame=%u status=%d\n",
                        signals[kind], cfg.bitrate_bps / 1000, (unsigned)cfg.red_depth, cap, i, status);
                mw_receiver_destroy(rx);
                mw_encoder_destroy(enc);
                return false;
            }
            CHECK(h.seq == i && h.payload_len > 0 && h.payload_len <= cap);
            unsigned primary = h.aux ? h.aux : h.payload_len;
            bool fits = cfg.red_depth && previous && primary + 3 + previous <= cap;
            CHECK(!!(h.flags & MW_FLAG_RED) == fits);
            if (fits) {
                CHECK(h.aux && h.payload_len == primary + 3 + previous && bytes[primary] == 1);
                CHECK(mw_read_le16(bytes + primary + 1) == previous);
                CHECK(memcmp(bytes + primary + 3, prior, previous) == 0);
                ++red;
            } else {
                CHECK(h.aux == 0);
            }
            memcpy(prior, bytes, primary);
            previous = primary;
            primary_bytes += primary;
            if (i == PACKETS - 1)
                h.flags |= MW_FLAG_EOS;
            CHECK(mw_receiver_push_packet(rx, &h, bytes, h.payload_len, now) == MW_OK);
        }
        CHECK(mw_receiver_process(rx, now) == MW_OK);
        if (i < 2)
            continue;
        unsigned packet = i - 2;
        CHECK(mw_receiver_pull_audio(rx, output, OPUS_FRAMES, packet * OPUS_FRAMES, now) == MW_OK);
        double energy = 0;
        for (unsigned j = 0; j < SAMPLES; ++j) {
            CHECK(isfinite(output[j]));
            energy += output[j] * output[j];
            /* Align Opus AUDIO lookahead and the unity-rate Speex filter. */
            unsigned pos = packet * SAMPLES + j;
            if (pos >= DELAY) {
                double sample = pcm[pos - DELAY];
                double delta = output[j] - sample;
                signal += sample * sample;
                error += delta * delta;
            }
        }
        if (kind == TRANSITION && packet < 5)
            CHECK(energy < 1e-5);
        else
            CHECK(energy / SAMPLES > 0.001);
    }
    mw_receiver_stats_t st;
    mw_receiver_get_stats(rx, &st);
    CHECK(st.rx_packets == PACKETS && !st.rx_lost_packets && !st.rx_late_packets);
    CHECK(!st.plc_frames && !st.underruns && !st.overruns && !st.red_recovered);
    double snr = 10 * log10(signal / error);
    printf("A01 %s %u kbps depth=%u cap=%u: %u primaries, RED %.1f%%, %.1f kbps primary, "
           "%.1f dB SNR, 0 drops\n", signals[kind], cfg.bitrate_bps / 1000, (unsigned)cfg.red_depth,
           cap, PACKETS, 100.0 * red / PACKETS, 8.0 * primary_bytes / (20 * PACKETS), snr);
    CHECK(snr > (kind == MUSIC ? 12 : 20));
    mw_receiver_destroy(rx);
    mw_encoder_destroy(enc);
    return true;
}

static void check_opus_budgets(void)
{
    const mw_encoder_config_t configs[] = {
        {MW_CODEC_OPUS, MW_OPUS_AUDIO, 20, 320000, 1, 2, 0},
        {MW_CODEC_OPUS, MW_OPUS_AUDIO, 20, 510000, 0, 2, 0},
        {MW_CODEC_OPUS, MW_OPUS_AUDIO, 20, 510000, 1, 2, 0}
    };
    bool passed = true;
    for (unsigned c = 0; c < sizeof(configs) / sizeof(configs[0]); ++c) {
        for (enum signal_kind kind = TONE; kind <= TRANSITION; ++kind) {
            passed &= check_opus_budget(configs[c], UDP_BUDGET, kind);
            passed &= check_opus_budget(configs[c], MW_MAX_PAYLOAD, kind);
        }
    }
    CHECK(passed);
}

static void send_pcm(mw_receiver_t *rx, uint32_t seq, uint32_t ts, uint8_t epoch,
                     uint8_t flags, const uint8_t *wire, uint64_t us)
{
    mw_frame_header_t h = {MW_TYPE_PCM, flags, 2, epoch, seq, ts, 4 * MW_BLOCK, MW_BLOCK};
    CHECK(mw_receiver_push_packet(rx, &h, wire, h.payload_len, us) == MW_OK);
}

static void check_receiver_wrap_and_epoch(void)
{
    const mw_receiver_config_t cfg = receiver_config(20);
    mw_receiver_t *rx = mw_receiver_create(&cfg);
    CHECK(rx);
    uint8_t pcm[4 * MW_BLOCK] = {0};
    for (unsigned i = 0; i < MW_BLOCK; ++i) {
        mw_write_le16(pcm + i * 4, 8192);
        mw_write_le16(pcm + i * 4 + 2, (uint16_t)-8192);
    }
    float audio[MW_BLOCK * 2];
    mw_receiver_stats_t st;
    uint32_t first = 0xfffffff0;
    for (unsigned i = 0; i <= 32; ++i) {
        uint32_t seq = first + i;
        uint32_t ts = 0xffffe200 + i * MW_BLOCK;
        uint64_t us = 10000u * i;
        if (i == 16) {
            send_pcm(rx, seq + 1, ts + MW_BLOCK, 255, 0, pcm, us);
            send_pcm(rx, seq, ts, 255, 0, pcm, us + 500);
            ++i;
            us += 500;
        } else {
            send_pcm(rx, seq, ts, 255, 0, pcm, us);
        }
        CHECK(mw_receiver_process(rx, us) == MW_OK);
        if (i > 1) {
            CHECK(mw_receiver_pull_audio(rx, audio, MW_BLOCK, i * MW_BLOCK, us) == MW_OK);
            CHECK(fabsf(audio[MW_BLOCK] - 0.25f) < 0.002f);
            CHECK(fabsf(audio[MW_BLOCK + 1] + 0.25f) < 0.002f);
        }
    }
    mw_receiver_get_stats(rx, &st);
    CHECK(st.rx_packets == 33 && st.plc_frames == 0 && st.rx_late_packets == 0);
    send_pcm(rx, 17, 10000, 0, 0, pcm, 330000); /* The epoch sync packet can be lost. */
    send_pcm(rx, 16, 9520, 255, 0, pcm, 330500);
    send_pcm(rx, 18, 10480, 0, 0, pcm, 340000);
    CHECK(mw_receiver_process(rx, 340000) == MW_OK);
    CHECK(mw_receiver_pull_audio(rx, audio, MW_BLOCK, 33 * MW_BLOCK, 340000) == MW_OK);
    CHECK(fabsf(audio[0] - 0.25f) < 0.002f && fabsf(audio[MW_BLOCK] - 0.25f) < 0.002f);
    mw_receiver_get_stats(rx, &st);
    CHECK(st.rx_late_packets == 1 && st.plc_frames == 0);
    CHECK(mw_receiver_update_config(rx, &(mw_receiver_config_t){40, 20, 120, 1, 12, 1}) == MW_OK);
    CHECK(mw_receiver_update_config(rx, &(mw_receiver_config_t){40, 50, 120, 1, 0, 1}) == MW_INVALID_ARGUMENT);
    send_pcm(rx, 19, 10960, 0, MW_FLAG_EOS, pcm, 350000);
    CHECK(mw_receiver_process(rx, 350000) == MW_OK);
    CHECK(mw_receiver_pull_audio(rx, audio, MW_BLOCK, 34 * MW_BLOCK, 350000) == MW_OK);
    CHECK(mw_receiver_pull_audio(rx, audio, MW_BLOCK, 35 * MW_BLOCK, 360000) == MW_OK);
    CHECK(audio[MW_BLOCK] > 0.95f && audio[MW_BLOCK] < 1.0f);
    CHECK(mw_receiver_pull_audio(rx, audio, MW_BLOCK, 36 * MW_BLOCK, 370000) == MW_OK);
    for (unsigned i = 0; i < MW_BLOCK * 2; ++i)
        CHECK(audio[i] == 0);
    mw_receiver_get_stats(rx, &st);
    CHECK(st.underruns == 1 && st.plc_frames == 0 && st.target_buf_ms == 40);
    mw_receiver_reset(rx);
    mw_receiver_get_stats(rx, &st);
    CHECK(st.rx_packets == 0 && st.underruns == 0 && st.peak_l == 0 && st.resample_ratio == 1);
    mw_receiver_destroy(rx);
}

static void check_adaptive_depth_and_rebuffer(void)
{
    const mw_receiver_config_t cfg = {30, 20, 60, 1, 0, 1};
    mw_receiver_t *rx = mw_receiver_create(&cfg);
    CHECK(rx);
    const uint8_t pcm[MW_BLOCK * 4] = {0};
    float playback[MW_BLOCK * 2];
    mw_receiver_stats_t st;
    for (uint32_t i = 0; i <= 6100; ++i) {
        uint64_t t = i * 10000u;
        if (i != 30 && i != 31)
            send_pcm(rx, i, i * MW_BLOCK, 0, MW_FLAG_SILENCE, pcm, t);
        CHECK(mw_receiver_process(rx, t) == MW_OK);
        if (i >= 3)
            CHECK(mw_receiver_pull_audio(rx, playback, MW_BLOCK, i * MW_BLOCK, t) == MW_OK);
        if (i == 40) {
            mw_receiver_get_stats(rx, &st);
            CHECK(st.target_buf_ms == 40 && st.plc_frames == 2);
        }
    }
    mw_receiver_get_stats(rx, &st);
    CHECK(st.target_buf_ms == 35 && st.overruns == 0 && st.underruns == 0);

    for (uint32_t i = 6140; i < 6143; ++i) {
        uint64_t t = i * 10000u;
        send_pcm(rx, i, i * MW_BLOCK, 0, MW_FLAG_SILENCE, pcm, t);
        CHECK(mw_receiver_process(rx, t) == MW_OK);
    }
    CHECK(mw_receiver_pull_audio(rx, playback, MW_BLOCK, 6101 * MW_BLOCK, 61420000) == MW_OK);
    mw_receiver_get_stats(rx, &st);
    CHECK(st.target_buf_ms == 30 && st.overruns == 1 && st.underruns == 0);
    mw_receiver_destroy(rx);
}

enum { SPSC_PACKETS = 10000, SPSC_PREFILL = 5 };

typedef struct {
    mw_receiver_t *rx;
    _Atomic unsigned produced;
    _Atomic unsigned consumed;
} stress_state;

static void consume_spsc(stress_state *state)
{
    float audio[MW_BLOCK * 2];
    for (unsigned i = 0; i < SPSC_PACKETS - SPSC_PREFILL; ++i) {
        unsigned ahead = i + SPSC_PREFILL;
        while (atomic_load_explicit(&state->produced, memory_order_acquire) < ahead)
            yield_thread();
        CHECK(mw_receiver_pull_audio(state->rx, audio, 176, i * MW_BLOCK,
                                     (i + SPSC_PREFILL) * 10000u) == MW_OK);
        CHECK(mw_receiver_pull_audio(state->rx, audio + 176 * 2, MW_BLOCK - 176,
                                     i * MW_BLOCK + 176, (i + SPSC_PREFILL) * 10000u + 3667) == MW_OK);
        for (unsigned f = i == 0 ? MW_RATE / 200 : 0; f < MW_BLOCK; ++f) {
            CHECK(fabsf(audio[2 * f] - 0.25f) < 0.002f);
            CHECK(fabsf(audio[2 * f + 1] + 0.375f) < 0.002f);
        }
        mw_receiver_stats_t st;
        mw_receiver_get_stats(state->rx, &st);
        CHECK(st.underruns == 0);
        atomic_store_explicit(&state->consumed, i + 1, memory_order_release);
    }
}

#ifdef _WIN32
static DWORD WINAPI render_thread(void *ctx) { consume_spsc(ctx); return 0; }
#else
static void *render_thread(void *ctx) { consume_spsc(ctx); return NULL; }
#endif

static void check_concurrent_spsc(void)
{
    /* 10000 packets force the internal PCM ring to wrap while producer and consumer overlap. */
    const mw_receiver_config_t cfg = receiver_config(50);
    stress_state state = {.rx = mw_receiver_create(&cfg)};
    CHECK(state.rx);
    atomic_init(&state.produced, 0);
    atomic_init(&state.consumed, 0);
#ifdef _WIN32
    HANDLE thread = CreateThread(NULL, 0, render_thread, &state, 0, NULL);
    CHECK(thread);
#else
    pthread_t thread;
    CHECK(pthread_create(&thread, NULL, render_thread, &state) == 0);
#endif
    uint8_t pcm[4 * MW_BLOCK];
    for (unsigned i = 0; i < MW_BLOCK; ++i) {
        mw_write_le16(pcm + i * 4, 8192);
        mw_write_le16(pcm + i * 4 + 2, (uint16_t)-12288);
    }
    for (unsigned i = 0; i < SPSC_PACKETS; ++i) {
        while (i >= atomic_load_explicit(&state.consumed, memory_order_acquire) + SPSC_PREFILL + 2)
            yield_thread();
        uint64_t time_us = i * 10000u;
        send_pcm(state.rx, i, i * MW_BLOCK, 0, (uint8_t)(i + 1 == SPSC_PACKETS ? MW_FLAG_EOS : 0), pcm, time_us);
        CHECK(mw_receiver_process(state.rx, time_us) == MW_OK);
        atomic_store_explicit(&state.produced, i + 1, memory_order_release);
    }
#ifdef _WIN32
    CHECK(WaitForSingleObject(thread, INFINITE) == WAIT_OBJECT_0);
    CHECK(CloseHandle(thread));
#else
    CHECK(pthread_join(thread, NULL) == 0);
#endif
    mw_receiver_stats_t st;
    mw_receiver_get_stats(state.rx, &st);
    CHECK(st.rx_packets == SPSC_PACKETS && st.rx_lost_packets == 0 && st.overruns == 0);
    mw_receiver_destroy(state.rx);
}

static uint64_t earliest(uint64_t a, uint64_t b) { return a < b ? a : b; }

static void run_soak(bool impair)
{
    enum { SEND_PACKETS = 180000, RENDER_BLOCK = 240, WARMUP_US = 1000000, STEADY_US = 60000000 };
    mw_chaos_config link_cfg = {.seed = UINT64_C(0x4d696d6957697265), .rtt_us = 4000,
                               .receiver_ppm = impair ? -120 : 150};
    if (impair) {
        link_cfg.gaussian_jitter_us = 850;
        link_cfg.spike_us = 15000;
        link_cfg.spike_period_packets = 103;
        link_cfg.spike_width_packets = 3;
        link_cfg.enter_bad = 0.021;
        link_cfg.leave_bad = 0.82;
        link_cfg.loss_good = 0.0002;
        link_cfg.loss_bad = 0.8;
        link_cfg.reorder_probability = 0.006;
        link_cfg.reorder_delay_us = 12000;
    }
    mw_chaos_link *link = mw_chaos_create(&link_cfg);
    CHECK(link);
    mw_encoder_config_t enc_cfg = opus_cfg;
    enc_cfg.red_depth = impair ? 1 : 0;
    mw_encoder_t *enc = mw_encoder_create(&enc_cfg);
    mw_receiver_config_t rx_cfg = receiver_config(impair ? 60 : 40);
    mw_receiver_t *rx = mw_receiver_create(&rx_cfg);
    CHECK(enc && rx);
    float input[MW_BLOCK * 2], output[RENDER_BLOCK * 2];
    make_tone(input);
    uint32_t sent = 0;
    uint64_t rendered = 0, worker = 0;
    uint64_t underruns_after_warmup = 0;
    float low = INFINITY, high = -INFINITY;
    uint64_t end = mw_chaos_clock_time(link, (uint64_t)SEND_PACKETS * MW_BLOCK, false);
    for (;;) {
        uint64_t send = sent < SEND_PACKETS ? mw_chaos_clock_time(link, sent * MW_BLOCK, false) : UINT64_MAX;
        uint64_t render = mw_chaos_clock_time(link, rendered, true);
        uint64_t now = earliest(earliest(send, render), earliest(worker, mw_chaos_next_arrival(link)));
        if (now >= end)
            break;
        if (now == send) {
            mw_frame_header_t h;
            uint8_t bytes[1200];
            CHECK(mw_encoder_encode(enc, input, MW_BLOCK, sent * MW_BLOCK, sent,
                                    &h, bytes, sizeof(bytes)) == MW_OK);
            CHECK(mw_chaos_send(link, now, &h, bytes) == MW_OK);
            ++sent;
        }
        mw_chaos_packet packet;
        while (mw_chaos_receive(link, now, &packet)) {
            CHECK(mw_receiver_push_packet(rx, &packet.header, packet.payload,
                                          packet.header.payload_len, packet.arrival_us) == MW_OK);
        }
        CHECK(mw_receiver_process(rx, now) == MW_OK);
        if (now == worker)
            worker += 1000;
        if (now == render) {
            mw_receiver_stats_t before, after;
            mw_receiver_get_stats(rx, &before);
            CHECK(mw_receiver_pull_audio(rx, output, RENDER_BLOCK, rendered, now) == MW_OK);
            rendered += RENDER_BLOCK;
            if (now >= WARMUP_US) {
                mw_receiver_get_stats(rx, &after);
                underruns_after_warmup += after.underruns - before.underruns;
            }
            if (now >= STEADY_US) {
                low = fminf(low, before.actual_buf_ms);
                high = fmaxf(high, before.actual_buf_ms);
            }
        }
    }

    mw_receiver_stats_t st;
    mw_receiver_get_stats(rx, &st);
    uint64_t dropped = mw_chaos_dropped(link);
    double plc_percent = st.plc_frames * 100.0 / sent;
    printf("Soak %s: %u packets, %llu dropped, %llu RED, %llu PLC (%.3f%%), "
           "%llu underruns after warm-up, %llu overruns, %.2f ppm, FIFO %.2f..%.2f ms\n",
           impair ? "B" : "A", sent, (unsigned long long)dropped, (unsigned long long)st.red_recovered,
           (unsigned long long)st.plc_frames, plc_percent, (unsigned long long)underruns_after_warmup,
           (unsigned long long)st.overruns, st.drift_ppm, low, high);
    fflush(stdout);
    CHECK(sent == SEND_PACKETS && underruns_after_warmup == 0 && st.overruns == 0);
    if (!impair) {
        CHECK(st.rx_lost_packets == 0 && st.rx_late_packets == 0);
        CHECK(low >= st.target_buf_ms - 5 && high <= st.target_buf_ms + 5);
        CHECK(fabs(st.drift_ppm - 150) <= 20);
    } else {
        CHECK(dropped > sent * 0.018 && dropped < sent * 0.022);
        CHECK(st.red_recovered > dropped * 0.75 && plc_percent < 0.5);
        CHECK(st.rx_lost_packets == st.red_recovered + st.plc_frames);
        CHECK(fabs(st.drift_ppm + 120) <= 20);
    }
    mw_receiver_destroy(rx);
    mw_encoder_destroy(enc);
    mw_chaos_destroy(link);
}

int main(void)
{
    check_encoder();
    check_opus_rollback();
    check_opus_budgets();
    check_receiver_wrap_and_epoch();
    check_adaptive_depth_and_rebuffer();
    check_concurrent_spsc();
    puts("Scenario C passed: wrap, reordering, RED gaps, mode updates, reset, and concurrent FIFO");
    fflush(stdout);
    run_soak(false);
    run_soak(true);
    return 0;
}
