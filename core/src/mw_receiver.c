#include "mw_drift.h"
#include "mw_internal.h"

#include <math.h>
#include <stdatomic.h>
#include <stdlib.h>
#include <string.h>

#include "opus.h"
#include "speex/speex_resampler.h"

enum {
    JITTER_SLOTS = 1024,
    FIFO_FRAMES = 1 << 18, /* 262,144 frames (~5.46s @ 48 kHz, ~2 MB per receiver). */
    DESYNC_MS = 60,
    MAX_LATE_GAP_MS = 200,
    BATCH_MS = 80,
    BATCH_GAP_US = 2000, /* Closely spaced reads, below the shortest 5 ms Opus frame. */
    FADE_FRAMES = 240,
    RATE_SCALE = 60000,
    RESAMPLED_CAP = MW_BLOCK + 8
};

_Static_assert(ATOMIC_INT_LOCK_FREE == 2 && ATOMIC_LLONG_LOCK_FREE == 2,
               "MimiWire requires lock-free 32-bit and 64-bit atomics");

typedef struct {
    uint32_t seq;
    int64_t ts;
    uint16_t frames;
    uint16_t size;
    uint8_t flags;
    bool primary;
    uint8_t bytes[MW_MAX_PAYLOAD];
} media_packet;

typedef struct {
    _Atomic float target_ms, actual_ms, jitter_ms, drift_ppm, peak_l, peak_r;
    _Atomic double ratio;
    _Atomic uint64_t packets, late, lost, red, plc, underruns, overruns;
} receiver_metrics;

typedef struct {
    uint64_t first_us, last_us;
    uint32_t seq, first_ts, last_ts;
    unsigned arrivals, packets;
    uint64_t pending_us;
    uint32_t pending_seq;
    unsigned pending_count;
} late_run;

struct mw_receiver {
    mw_receiver_config_t cfg;
    OpusDecoder *opus;
    SpeexResamplerState *resampler;
    media_packet *packets;
    float *fifo;
    float fade[FADE_FRAMES];
    receiver_metrics metrics;

    /* The producer owns write/flush, the consumer owns read/clock publication. */
    _Atomic uint64_t write, flush_to, flush_generation;
    _Atomic bool ready;
    _Atomic uint64_t read;
    _Atomic uint64_t clock_version, clock_frames, clock_us, clock_read;
    _Atomic uint32_t render_quantum;
    uint64_t seen_flush_generation;
    unsigned fade_pos;
    float fade_from[MW_CHANNELS];
    float render_tail[MW_CHANNELS];

    mw_drift drift;
    uint64_t seen_clock_version, seen_underruns;
    uint64_t last_render_us, last_render_read;
    uint32_t last_render_quantum;
    uint64_t first_arrival_us, newest_arrival_us, pressure_us, last_pressure_us;
    uint64_t last_target_change_us;
    unsigned pressure_count;
    unsigned pending_padding;
    unsigned padding_fade;
    unsigned output_offset, output_pending;
    uint64_t output_due_us;
    uint32_t next_seq, newest_seq;
    late_run late;
    uint64_t plc_samples;
    int64_t next_ts, newest_ts;
    uint16_t last_frames, target_ms;
    uint8_t stream_id, epoch, type;
    bool have_stream, started, primed, eos, recovering;
    uint32_t rate_den;
    float gain;
    float jitter_us;
    float output_tail[2];
    float decoded[MW_MAX_PCM_FRAMES * MW_CHANNELS];
    float staged[MW_BLOCK * MW_CHANNELS];
    float resampled[RESAMPLED_CAP * MW_CHANNELS];
    unsigned staged_frames;
};

#define OBSERVE(rx, member) atomic_load_explicit(&(rx)->metrics.member, memory_order_relaxed)
#define PUBLISH(rx, member, value) \
    atomic_store_explicit(&(rx)->metrics.member, (value), memory_order_relaxed)
#define COUNT(rx, member) atomic_fetch_add_explicit(&(rx)->metrics.member, 1, memory_order_relaxed)

static bool config_gain(const mw_receiver_config_t *cfg, float *gain)
{
    if (!cfg || !cfg->target_buf_ms || cfg->min_buf_ms > cfg->target_buf_ms ||
        cfg->target_buf_ms > cfg->max_buf_ms || cfg->max_buf_ms > 4000 ||
        cfg->adaptive > 1 || cfg->limiter_enabled > 1 || !isfinite(cfg->gain_db))
        return false;
    *gain = powf(10.0f, cfg->gain_db / 20.0f);
    return isfinite(*gain);
}

static void set_target(mw_receiver_t *rx, uint16_t target, uint64_t now_us)
{
    rx->target_ms = target;
    rx->last_target_change_us = now_us;
    mw_drift_reset_feedback(&rx->drift);
    PUBLISH(rx, target_ms, (float)target);
}

static void reset_metrics(mw_receiver_t *rx)
{
    PUBLISH(rx, actual_ms, 0);
    PUBLISH(rx, jitter_ms, 0);
    PUBLISH(rx, drift_ppm, 0);
    PUBLISH(rx, peak_l, 0);
    PUBLISH(rx, peak_r, 0);
    PUBLISH(rx, ratio, 1);
    PUBLISH(rx, packets, 0);
    PUBLISH(rx, late, 0);
    PUBLISH(rx, lost, 0);
    PUBLISH(rx, red, 0);
    PUBLISH(rx, plc, 0);
    PUBLISH(rx, underruns, 0);
    PUBLISH(rx, overruns, 0);
}

mw_receiver_t *mw_receiver_create(const mw_receiver_config_t *cfg)
{
    float gain;
    if (!config_gain(cfg, &gain))
        return NULL;

    mw_receiver_t *rx = calloc(1, sizeof(*rx));
    if (!rx)
        return NULL;
    rx->cfg = *cfg;
    rx->gain = gain;
    rx->packets = calloc(JITTER_SLOTS, sizeof(*rx->packets));
    rx->fifo = malloc((size_t)FIFO_FRAMES * MW_CHANNELS * sizeof(*rx->fifo));
    int opus_status, resampler_status;
    rx->opus = opus_decoder_create(MW_RATE, MW_CHANNELS, &opus_status);
    /* Start at the extreme interpolated filter to reserve all Speex storage here. */
    rx->resampler = speex_resampler_init_frac(MW_CHANNELS, RATE_SCALE, RATE_SCALE - 59,
                                            MW_RATE, MW_RATE, 4, &resampler_status);
    if (!rx->packets || !rx->fifo || !rx->opus || opus_status != OPUS_OK || !rx->resampler ||
        resampler_status != RESAMPLER_ERR_SUCCESS ||
        speex_resampler_set_rate_frac(rx->resampler, RATE_SCALE, RATE_SCALE,
                                    MW_RATE, MW_RATE) != RESAMPLER_ERR_SUCCESS) {
        mw_receiver_destroy(rx);
        return NULL;
    }
    rx->rate_den = RATE_SCALE;
    rx->padding_fade = FADE_FRAMES;
    for (unsigned i = 0; i < FADE_FRAMES; ++i)
        rx->fade[i] = (float)(0.5 - 0.5 * cos(3.141592653589793 * i / (FADE_FRAMES - 1)));
    atomic_init(&rx->write, 0);
    atomic_init(&rx->read, 0);
    atomic_init(&rx->flush_to, 0);
    atomic_init(&rx->flush_generation, 0);
    atomic_init(&rx->ready, false);
    atomic_init(&rx->clock_version, 0);
    atomic_init(&rx->clock_frames, 0);
    atomic_init(&rx->clock_us, 0);
    atomic_init(&rx->clock_read, 0);
    atomic_init(&rx->render_quantum, 0);
#define INIT(member) atomic_init(&rx->metrics.member, 0)
    INIT(target_ms); INIT(actual_ms); INIT(jitter_ms); INIT(drift_ppm); INIT(peak_l); INIT(peak_r);
    INIT(ratio); INIT(packets); INIT(late); INIT(lost); INIT(red); INIT(plc); INIT(underruns); INIT(overruns);
#undef INIT
    reset_metrics(rx);
    set_target(rx, cfg->target_buf_ms, 0);
    return rx;
}

void mw_receiver_destroy(mw_receiver_t *rx)
{
    if (!rx)
        return;
    if (rx->opus)
        opus_decoder_destroy(rx->opus);
    if (rx->resampler)
        speex_resampler_destroy(rx->resampler);
    free(rx->fifo);
    free(rx->packets);
    free(rx);
}

static void flush_pcm(mw_receiver_t *rx)
{
    atomic_store_explicit(&rx->ready, false, memory_order_release);
    uint64_t end = atomic_load_explicit(&rx->write, memory_order_relaxed);
    atomic_store_explicit(&rx->flush_to, end, memory_order_release);
    atomic_fetch_add_explicit(&rx->flush_generation, 1, memory_order_release);
    rx->primed = false;
    rx->staged_frames = 0;
    rx->pending_padding = 0;
    rx->padding_fade = FADE_FRAMES;
    rx->output_pending = 0;
    rx->output_tail[0] = rx->output_tail[1] = 0;
    PUBLISH(rx, actual_ms, 0);
    PUBLISH(rx, peak_l, 0);
    PUBLISH(rx, peak_r, 0);
}

static void reset_playout(mw_receiver_t *rx, uint64_t now_us, uint16_t target_ms)
{
    rx->started = rx->eos = rx->recovering = false;
    rx->late = (late_run){0};
    rx->plc_samples = 0;
    rx->jitter_us = 0;
    rx->pressure_us = rx->last_pressure_us = now_us;
    rx->pressure_count = 0;
    rx->drift = (mw_drift){0};
    rx->last_render_quantum = 0;
    rx->seen_clock_version = atomic_load_explicit(&rx->clock_version, memory_order_seq_cst);
    rx->seen_underruns = OBSERVE(rx, underruns);
    flush_pcm(rx);
    opus_decoder_ctl(rx->opus, OPUS_RESET_STATE);
    speex_resampler_reset_mem(rx->resampler);
    speex_resampler_set_rate_frac(rx->resampler, RATE_SCALE, RATE_SCALE, MW_RATE, MW_RATE);
    rx->rate_den = RATE_SCALE;
    set_target(rx, target_ms, now_us);
    PUBLISH(rx, jitter_ms, 0);
    PUBLISH(rx, drift_ppm, 0);
    PUBLISH(rx, ratio, 1);
}

static void reset_stream(mw_receiver_t *rx, uint64_t now_us, uint16_t target_ms)
{
    for (unsigned i = 0; i < JITTER_SLOTS; ++i)
        rx->packets[i].size = 0;
    rx->have_stream = false;
    reset_playout(rx, now_us, target_ms);
}

void mw_receiver_reset(mw_receiver_t *rx)
{
    if (rx) {
        reset_metrics(rx);
        reset_stream(rx, 0, rx->cfg.target_buf_ms);
    }
}

int32_t mw_receiver_update_config(mw_receiver_t *rx, const mw_receiver_config_t *cfg)
{
    float gain;
    if (!rx || !config_gain(cfg, &gain))
        return MW_INVALID_ARGUMENT;
    bool target_changed = cfg->target_buf_ms != rx->cfg.target_buf_ms ||
                          cfg->adaptive != rx->cfg.adaptive ||
                          rx->target_ms < cfg->min_buf_ms || rx->target_ms > cfg->max_buf_ms;
    rx->cfg = *cfg;
    rx->gain = gain;
    if (target_changed) {
        rx->pending_padding = 0;
        rx->pressure_count = 0;
        set_target(rx, cfg->target_buf_ms, rx->newest_arrival_us);
    }
    return MW_OK;
}

static uint64_t fifo_depth(const mw_receiver_t *rx)
{
    uint64_t head = atomic_load_explicit(&rx->write, memory_order_relaxed);
    uint64_t tail = atomic_load_explicit(&rx->read, memory_order_acquire);
    uint64_t flush = atomic_load_explicit(&rx->flush_to, memory_order_relaxed);
    return head - (tail > flush ? tail : flush);
}

static uint64_t fifo_free(const mw_receiver_t *rx)
{
    uint64_t head = atomic_load_explicit(&rx->write, memory_order_relaxed);
    uint64_t tail = atomic_load_explicit(&rx->read, memory_order_acquire);
    return FIFO_FRAMES - (head - tail);
}

static media_packet *packet_at(mw_receiver_t *rx, uint32_t seq)
{
    media_packet *p = &rx->packets[seq & (JITTER_SLOTS - 1)];
    return p->size && p->seq == seq ? p : NULL;
}

static void put_packet(mw_receiver_t *rx, uint32_t seq, int64_t ts, unsigned frames,
                       mw_payload_view data, uint8_t flags, bool primary)
{
    media_packet *p = &rx->packets[seq & (JITTER_SLOTS - 1)];
    if (p->size && p->seq == seq && (p->primary || !primary))
        return;
    p->seq = seq;
    p->ts = ts;
    p->frames = (uint16_t)frames;
    p->flags = flags;
    p->primary = primary;
    memcpy(p->bytes, data.bytes, data.size);
    p->size = data.size;
}

static void record_late_pressure(mw_receiver_t *rx, uint64_t now_us)
{
    rx->last_pressure_us = now_us;
    if (!rx->cfg.adaptive || rx->target_ms >= rx->cfg.max_buf_ms)
        return;
    if (now_us - rx->pressure_us >= 100000) {
        rx->pressure_us = now_us;
        rx->pressure_count = 0;
    }
    if (++rx->pressure_count < 2 || !rx->primed)
        return;
    unsigned target = (unsigned)rx->target_ms + 10;
    if (target > rx->cfg.max_buf_ms)
        target = rx->cfg.max_buf_ms;
    rx->pending_padding += (target - rx->target_ms) * 48;
    rx->pressure_count = 0;
    set_target(rx, (uint16_t)target, now_us);
}

static void cancel_resync(mw_receiver_t *rx)
{
    late_run *run = &rx->late;
    if (!run->pending_count)
        return;
    uint32_t span = run->seq - run->pending_seq;
    for (uint32_t i = 0; i <= span; ++i) {
        media_packet *p = packet_at(rx, run->pending_seq + i);
        if (p)
            p->size = 0;
    }
    atomic_fetch_add_explicit(&rx->metrics.late, run->pending_count, memory_order_relaxed);
    run->pending_count = 0;
}

/* Compare the leading edges of batches with one block of clock tolerance.
   Within a batch allow the remaining 60 ms of a 4 x 20 ms delivery. */
static bool sustained_late(mw_receiver_t *rx, const mw_frame_header_t *h, uint64_t now_us)
{
    late_run *run = &rx->late;
    if (run->arrivals && mw_seq_delta(h->seq, run->seq) <= 0)
        return false;
    int64_t samples = mw_seq_delta(h->ts_samples, run->first_ts);
    uint64_t elapsed = now_us - run->first_us;
    bool same_batch = now_us - run->last_us < BATCH_GAP_US;
    int lead = MW_BLOCK + (same_batch ? (BATCH_MS - 20) * 48 : 0);
    if (!run->arrivals || now_us < run->last_us || now_us - run->last_us > MAX_LATE_GAP_MS * 1000 ||
        samples <= 0 || mw_seq_delta(h->ts_samples, run->last_ts) <= 0 ||
        samples > lead + (int64_t)(elapsed / 1000) * 48 ||
        (run->pending_count && (uint32_t)(h->seq - run->pending_seq) >= JITTER_SLOTS)) {
        cancel_resync(rx);
        *run = (late_run){.first_us = now_us, .last_us = now_us, .seq = h->seq,
                          .first_ts = h->ts_samples, .last_ts = h->ts_samples,
                          .arrivals = 1, .packets = 1};
        return false;
    }
    if (!same_batch)
        ++run->arrivals;
    ++run->packets;
    run->last_us = now_us;
    run->seq = h->seq;
    run->last_ts = h->ts_samples;
    bool steady = run->arrivals >= 4 && elapsed >= DESYNC_MS * 1000 && samples >= DESYNC_MS * 48;
    /* Four packets in the first batch plus the leading packet of the next. */
    bool batched = run->arrivals >= 2 && run->packets >= 5 &&
                   elapsed >= BATCH_MS * 1000 && samples >= BATCH_MS * 48;
    return (steady || batched) && rx->plc_samples >= DESYNC_MS * 48;
}

static void apply_resync(mw_receiver_t *rx)
{
    late_run run = rx->late;
    media_packet *first = packet_at(rx, run.pending_seq);
    media_packet *last = packet_at(rx, run.seq);
    reset_playout(rx, run.pending_us, rx->target_ms);
    /* Warm Opus with surplus RED without adding it to the playback backlog.
       Retain enough history in the queue to prime shorter batches. */
    int64_t latest_start = last->ts + last->frames - rx->target_ms * 48;
    while (!first->primary && first->ts + first->frames <= latest_start) {
        if (opus_decode_float(rx->opus, first->bytes, first->size, rx->decoded, first->frames, 0)
                != first->frames)
            opus_decoder_ctl(rx->opus, OPUS_RESET_STATE);
        first->size = 0;
        first = packet_at(rx, first->seq + 1);
    }
    rx->recovering = true;
    rx->first_arrival_us = run.pending_us;
    rx->newest_arrival_us = run.last_us;
    rx->next_seq = first->seq;
    rx->next_ts = first->ts;
    rx->last_frames = first->frames;
    rx->newest_seq = last->seq;
    rx->newest_ts = last->ts;
    mw_drift_source(&rx->drift, run.last_us, last->ts);
}

static int opus_frames(mw_payload_view packet)
{
    const unsigned char *frames[48];
    opus_int16 lengths[48];
    int count = opus_packet_parse(packet.bytes, packet.size, NULL, frames, lengths, NULL);
    return count < 1 ? 0 : count * opus_packet_get_samples_per_frame(packet.bytes, MW_RATE);
}

int32_t mw_receiver_push_packet(mw_receiver_t *rx, const mw_frame_header_t *h,
                               const uint8_t *payload, uint32_t size, uint64_t now_us)
{
    if (!rx || !h || !payload)
        return MW_INVALID_ARGUMENT;
    mw_payload_view data[3];
    unsigned frames[3];
    unsigned count;
    if (!mw_parse_media(h, payload, size, data, &count))
        return MW_INVALID_FRAME;
    for (unsigned i = 0; i < count; ++i) {
        frames[i] = h->ver_type == MW_TYPE_PCM ? h->aux : (unsigned)opus_frames(data[i]);
        if (h->ver_type == MW_TYPE_OPUS && !mw_opus_frame_count(frames[i]))
            return MW_INVALID_FRAME;
    }

    int64_t ts = (int64_t)h->ts_samples + INT64_C(0x100000000);
    int64_t seq_delta = 0;
    if (rx->have_stream) {
        if (h->stream_id != rx->stream_id)
            return MW_INVALID_FRAME;
        seq_delta = mw_seq_delta(h->seq, rx->newest_seq);
        uint8_t epoch_delta = (uint8_t)(h->cfg_epoch - rx->epoch);
        if (epoch_delta || rx->eos) {
            /* Generations wrap at 256. A stopped stream needs a fresh generation
               or an explicit encoder restart, never just a later sequence. */
            if (seq_delta <= 0 || epoch_delta >= 128 || (!epoch_delta && !(h->flags & MW_FLAG_SYNC))) {
                COUNT(rx, packets);
                COUNT(rx, late);
                return MW_OK;
            }
            cancel_resync(rx);
            reset_stream(rx, now_us, rx->cfg.target_buf_ms);
        } else if (h->ver_type != rx->type) {
            return MW_INVALID_FRAME;
        } else {
            /* An adjacent unsignalled packet cannot precede a reordered SYNC.
               Reject it even if its timestamp would otherwise force a reset. */
            if (seq_delta == 1 && !(h->flags & MW_FLAG_SYNC)) {
                media_packet *previous = packet_at(rx, rx->newest_seq);
                if (previous && (previous->flags & MW_FLAG_EOS)) {
                    COUNT(rx, packets);
                    COUNT(rx, late);
                    return MW_OK;
                }
            }
            ts = rx->newest_ts + mw_seq_delta(h->ts_samples, (uint32_t)rx->newest_ts);
            int64_t ahead = mw_seq_delta(h->seq, rx->next_seq);
            if ((rx->started && ahead < 0) || seq_delta <= -JITTER_SLOTS) {
                if (seq_delta <= 0 || !sustained_late(rx, h, now_us)) {
                    COUNT(rx, packets);
                    COUNT(rx, late);
                    record_late_pressure(rx, now_us);
                    return MW_OK;
                }
                /* newest_seq < seq < next_seq: the active jitter queue is empty.
                   Stage owned primary/RED copies there, leaving playout intact
                   until process sees whether this batch caught up. */
                if (!rx->late.pending_count) {
                    rx->late.pending_us = now_us;
                    rx->late.pending_seq = h->seq - (count - 1);
                }
                ++rx->late.pending_count;
            } else {
                cancel_resync(rx);
                rx->late = (late_run){0};
                int64_t backlog = ts - rx->next_ts + (int64_t)fifo_depth(rx) + rx->output_pending;
                if (ahead >= JITTER_SLOTS ||
                    (seq_delta > 0 && (backlog > (rx->target_ms + 80) * 48 ||
                                       ts < rx->newest_ts))) {
                    COUNT(rx, overruns);
                    reset_stream(rx, now_us, rx->cfg.target_buf_ms);
                }
            }
        }
    }

    if (!rx->have_stream) {
        rx->have_stream = true;
        rx->stream_id = h->stream_id;
        rx->epoch = h->cfg_epoch;
        rx->type = h->ver_type;
        rx->first_arrival_us = rx->newest_arrival_us = now_us;
        rx->newest_ts = rx->next_ts = ts;
        rx->newest_seq = rx->next_seq = h->seq;
        rx->last_frames = (uint16_t)frames[0];
        rx->last_pressure_us = now_us;
        mw_drift_source(&rx->drift, now_us, ts);
    } else if (seq_delta > 0 && !rx->late.pending_count) {
        double elapsed_us = (double)(now_us - rx->newest_arrival_us);
        double source_us = (double)(ts - rx->newest_ts) * (1000.0 / 48.0);
        rx->jitter_us += ((float)fabs(elapsed_us - source_us) - rx->jitter_us) / 16.0f;
        PUBLISH(rx, jitter_ms, rx->jitter_us / 1000.0f);
        rx->newest_seq = h->seq;
        rx->newest_ts = ts;
        rx->newest_arrival_us = now_us;
        mw_drift_source(&rx->drift, now_us, ts);
    }

    COUNT(rx, packets);
    put_packet(rx, h->seq, ts, frames[0], data[0], h->flags, true);
    if (!rx->started && mw_seq_delta(h->seq, rx->next_seq) < 0) {
        rx->next_seq = h->seq;
        rx->next_ts = ts;
    }
    uint32_t floor_seq = rx->late.pending_count ? rx->late.pending_seq : rx->next_seq;
    for (unsigned i = 1; i < count; ++i) {
        uint32_t seq = h->seq - i;
        ts -= frames[i];
        int64_t offset = mw_seq_delta(seq, floor_seq);
        if (offset >= 0 && offset < JITTER_SLOTS)
            put_packet(rx, seq, ts, frames[i], data[i], 0, false);
    }
    return MW_OK;
}

static void ring_write(mw_receiver_t *rx, const float *pcm, unsigned frames)
{
    uint64_t head = atomic_load_explicit(&rx->write, memory_order_relaxed);
    unsigned start = (unsigned)(head & (FIFO_FRAMES - 1));
    unsigned first = FIFO_FRAMES - start;
    if (first > frames)
        first = frames;
    memcpy(rx->fifo + start * MW_CHANNELS, pcm, first * MW_CHANNELS * sizeof(float));
    memcpy(rx->fifo, pcm + first * MW_CHANNELS, (frames - first) * MW_CHANNELS * sizeof(float));
    atomic_store_explicit(&rx->write, head + frames, memory_order_release);
}

static float shape_sample(float sample, float gain, bool limiter)
{
    const float knee = 0.944060876f; /* -0.5 dBFS */
    float scaled = sample * gain;
    float magnitude = fabsf(scaled);
    if (limiter && magnitude > knee)
        magnitude = knee + (1.0f - knee) * tanhf((magnitude - knee) / (1.0f - knee));
    return copysignf(fminf(magnitude, 1.0f), scaled);
}

static void publish_pending(mw_receiver_t *rx)
{
    if (rx->output_pending) {
        ring_write(rx, rx->resampled + rx->output_offset * MW_CHANNELS, rx->output_pending);
        rx->output_pending = 0;
    }
}

static bool pace_output(const mw_receiver_t *rx)
{
    return rx->target_ms >= 30 && rx->last_frames <= MW_BLOCK;
}

static int publish_block(mw_receiver_t *rx, unsigned frames, uint64_t now_us)
{
    publish_pending(rx);
    float *output = rx->resampled;
    spx_uint32_t in = frames, out = RESAMPLED_CAP;
    if (speex_resampler_process_interleaved_float(rx->resampler, rx->staged, &in, output, &out)
            != RESAMPLER_ERR_SUCCESS || in != frames)
        return MW_CODEC_ERROR;
    float peaks[MW_CHANNELS] = {0};
    for (unsigned f = 0; f < out; ++f) {
        float fade = rx->padding_fade < FADE_FRAMES ? rx->fade[rx->padding_fade++] : 1.0f;
        for (unsigned ch = 0; ch < MW_CHANNELS; ++ch) {
            float *sample = &output[f * MW_CHANNELS + ch];
            *sample = fade * shape_sample(*sample, rx->gain, rx->cfg.limiter_enabled != 0);
            peaks[ch] = fmaxf(peaks[ch], fabsf(*sample));
        }
    }
    if (out) {
        for (unsigned ch = 0; ch < MW_CHANNELS; ++ch)
            rx->output_tail[ch] = output[(out - 1) * MW_CHANNELS + ch];
        if (rx->primed && !rx->eos && frames == MW_BLOCK && out > FADE_FRAMES &&
            pace_output(rx) && fifo_depth(rx) >= 2 * MW_BLOCK) {
            /* Pace the two halves of a ready 10 ms block into the playback FIFO. */
            ring_write(rx, output, FADE_FRAMES);
            rx->output_offset = FADE_FRAMES;
            rx->output_pending = out - FADE_FRAMES;
            rx->output_due_us = now_us + 5000;
        } else {
            ring_write(rx, output, out);
        }
    }
    PUBLISH(rx, peak_l, peaks[0]);
    PUBLISH(rx, peak_r, peaks[1]);
    return MW_OK;
}

static int stage_audio(mw_receiver_t *rx, const float *pcm, unsigned frames, uint64_t now_us)
{
    while (frames) {
        unsigned count = MW_BLOCK - rx->staged_frames;
        if (count > frames)
            count = frames;
        memcpy(rx->staged + rx->staged_frames * MW_CHANNELS, pcm,
               count * MW_CHANNELS * sizeof(float));
        rx->staged_frames += count;
        pcm += count * MW_CHANNELS;
        frames -= count;
        if (rx->staged_frames == MW_BLOCK) {
            rx->staged_frames = 0;
            if (publish_block(rx, MW_BLOCK, now_us) != MW_OK)
                return MW_CODEC_ERROR;
        }
    }
    if (rx->eos && rx->staged_frames) {
        unsigned count = rx->staged_frames;
        rx->staged_frames = 0;
        return publish_block(rx, count, now_us);
    }
    return MW_OK;
}

static unsigned missing_duration(mw_receiver_t *rx)
{
    for (uint32_t gap = 1; gap <= 3; ++gap) {
        media_packet *next = packet_at(rx, rx->next_seq + gap);
        if (!next)
            continue;
        int64_t elapsed = next->ts - rx->next_ts;
        if (gap == 1 && elapsed > 0 && elapsed <= MW_MAX_PCM_FRAMES &&
            (rx->type == MW_TYPE_PCM || mw_opus_frame_count((unsigned)elapsed)))
            return (unsigned)elapsed;
        break;
    }
    return rx->last_frames;
}

static int decode_packet(mw_receiver_t *rx, const media_packet *p, unsigned frames)
{
    if (rx->type == MW_TYPE_OPUS) {
        int result = opus_decode_float(rx->opus, p ? p->bytes : NULL, p ? p->size : 0,
                                       rx->decoded, (int)frames, 0);
        return result == (int)frames ? MW_OK : MW_CODEC_ERROR;
    }
    for (unsigned i = 0; i < frames * MW_CHANNELS; ++i) {
        int value = p ? mw_read_le16(p->bytes + 2 * i) : 0;
        rx->decoded[i] = (float)(value < 32768 ? value : value - 65536) / 32768.0f;
    }
    return MW_OK;
}

static bool can_trim(const mw_receiver_t *rx, unsigned frames, uint64_t now_us)
{
    if (!rx->cfg.adaptive || rx->target_ms <= rx->cfg.min_buf_ms || frames < FADE_FRAMES ||
        now_us - rx->last_pressure_us < 60000000 || now_us - rx->last_target_change_us < 60000000)
        return false;
    double energy = 0;
    for (unsigned i = 0; i < FADE_FRAMES * MW_CHANNELS; ++i)
        energy += rx->decoded[i] * rx->decoded[i];
    return energy < FADE_FRAMES * MW_CHANNELS * 0.00000316228; /* -55 dBFS RMS */
}

static void read_hardware_clock(mw_receiver_t *rx)
{
    uint64_t version = atomic_load_explicit(&rx->clock_version, memory_order_seq_cst);
    if ((version & 1) || version == rx->seen_clock_version)
        return;
    uint64_t frames = atomic_load_explicit(&rx->clock_frames, memory_order_seq_cst);
    uint64_t time_us = atomic_load_explicit(&rx->clock_us, memory_order_seq_cst);
    uint64_t read = atomic_load_explicit(&rx->clock_read, memory_order_seq_cst);
    uint32_t quantum = atomic_load_explicit(&rx->render_quantum, memory_order_seq_cst);
    if (atomic_load_explicit(&rx->clock_version, memory_order_seq_cst) == version) {
        rx->seen_clock_version = version;
        rx->last_render_us = time_us;
        rx->last_render_read = read;
        rx->last_render_quantum = quantum;
        mw_drift_render(&rx->drift, time_us, (int64_t)frames);
    }
}

static int clock_aligned_depth(const mw_receiver_t *rx, uint64_t now_us, int raw_depth)
{
    uint64_t flush = atomic_load_explicit(&rx->flush_to, memory_order_relaxed);
    if (!rx->last_render_quantum || now_us < rx->last_render_us || rx->last_render_read < flush)
        return raw_depth;
    uint64_t head = atomic_load_explicit(&rx->write, memory_order_relaxed);
    double rate = rx->drift.render.rate ? rx->drift.render.rate : MW_RATE;
    double elapsed_frames = (double)(now_us - rx->last_render_us) * 1e-6 * rate;
    /* A callback claims a whole quantum. Interpolate consumption within that quantum. */
    double playing = fmax(0, rx->last_render_quantum - elapsed_frames);
    return (int)(head - rx->last_render_read) + (int)lround(playing);
}

int32_t mw_receiver_process(mw_receiver_t *rx, uint64_t now_us)
{
    if (!rx)
        return MW_INVALID_ARGUMENT;
    if (rx->late.pending_count)
        apply_resync(rx);
    read_hardware_clock(rx);
    uint64_t underruns = OBSERVE(rx, underruns);
    if (rx->seen_underruns != underruns) {
        rx->seen_underruns = underruns;
        mw_drift_reset_feedback(&rx->drift);
    }

    if (rx->output_pending && (now_us >= rx->output_due_us || fifo_depth(rx) <= MW_BLOCK))
        publish_pending(rx);
    int depth = (int)fifo_depth(rx);
    int target = rx->target_ms * 48;
    if (rx->primed && !rx->eos) {
        int release_frames = MW_BLOCK;
        if (pace_output(rx))
            release_frames = FADE_FRAMES;
        else if (rx->last_frames > MW_BLOCK)
            release_frames = rx->last_frames;
        int target_min = target - release_frames / 2;
        if (target_min < 0)
            target_min = 0;
        int aligned = clock_aligned_depth(rx, now_us, depth);
        double ratio = mw_drift_ratio(&rx->drift, now_us, aligned, target_min, OBSERVE(rx, ratio));
        uint32_t den = (uint32_t)lround(ratio * RATE_SCALE);
        if (den != rx->rate_den) {
            if (speex_resampler_set_rate_frac(rx->resampler, RATE_SCALE, den, MW_RATE, MW_RATE)
                    != RESAMPLER_ERR_SUCCESS)
                return MW_CODEC_ERROR;
            rx->rate_den = den;
            PUBLISH(rx, ratio, (double)den / RATE_SCALE);
        }
        PUBLISH(rx, drift_ppm, (float)rx->drift.drift_ppm);
    }

    if (!rx->eos && rx->pending_padding && fifo_free(rx) >= MW_BLOCK + rx->output_pending) {
        publish_pending(rx);
        float padding[MW_BLOCK * MW_CHANNELS] = {0};
        unsigned count = rx->pending_padding > MW_BLOCK ? MW_BLOCK : rx->pending_padding;
        for (unsigned i = 0; i < count && i < FADE_FRAMES; ++i)
            for (unsigned ch = 0; ch < MW_CHANNELS; ++ch)
                padding[i * MW_CHANNELS + ch] = rx->output_tail[ch] * (1.0f - rx->fade[i]);
        ring_write(rx, padding, count);
        rx->output_tail[0] = rx->output_tail[1] = 0;
        rx->pending_padding -= count;
        rx->padding_fade = 0;
        depth = (int)fifo_depth(rx);
    }

    for (unsigned work = 0; work < 128 && rx->have_stream && !rx->eos &&
                            depth < (rx->primed ? target + 80 * 48 : target) &&
                            fifo_free(rx) >= 4 * RESAMPLED_CAP; ++work) {
        /* Before the first decode, allow a short reorder window including packet 0 after wrap. */
        if (!rx->started && mw_seq_delta(rx->newest_seq, rx->next_seq) < 1 &&
            now_us - rx->first_arrival_us < 10000)
            break;
        media_packet *p = packet_at(rx, rx->next_seq);
        if (!p || !p->primary) {
            bool tail_wait = !p && mw_seq_delta(rx->newest_seq, rx->next_seq) < 0;
            int deadline_depth = tail_wait ? MW_BLOCK : target - 30 * 48;
            if (deadline_depth < MW_BLOCK)
                deadline_depth = MW_BLOCK;
            if (rx->primed ? depth > deadline_depth :
                now_us - rx->first_arrival_us < (uint64_t)rx->target_ms * 1000)
                break;
        }
        rx->started = true;
        unsigned frames = p ? p->frames : missing_duration(rx);
        if (!p || !p->primary)
            COUNT(rx, lost);
        if (!p) {
            rx->plc_samples += frames;
            COUNT(rx, plc);
            record_late_pressure(rx, now_us);
        } else if (!p->primary) {
            COUNT(rx, red);
        }

        int status = decode_packet(rx, p, frames);
        if (p) {
            rx->plc_samples = 0;
            rx->late = (late_run){0};
            rx->next_ts = p->ts;
            rx->eos = (p->flags & MW_FLAG_EOS) != 0;
            p->size = 0;
        }
        ++rx->next_seq;
        rx->next_ts += frames;
        rx->last_frames = (uint16_t)frames;
        if (status != MW_OK)
            return status;

        unsigned trim = 0;
        if (p && can_trim(rx, frames, now_us)) {
            unsigned shrink = rx->target_ms - rx->cfg.min_buf_ms;
            if (shrink > 5)
                shrink = 5;
            trim = shrink * 48;
            set_target(rx, (uint16_t)(rx->target_ms - shrink), now_us);
            target = rx->target_ms * 48;
        }
        if (stage_audio(rx, rx->decoded + trim * MW_CHANNELS, frames - trim, now_us) != MW_OK)
            return MW_CODEC_ERROR;
        if (rx->eos) {
            /* A same-epoch restart may already be queued behind the final
               block. Preserve that block and all queued restart packets. */
            media_packet *next = packet_at(rx, rx->next_seq);
            if (next && (next->flags & MW_FLAG_SYNC)) {
                opus_decoder_ctl(rx->opus, OPUS_RESET_STATE);
                rx->eos = false;
            }
        }
        depth = (int)fifo_depth(rx);
    }
    /* After a slip, let a full target interval elapse before exposing the FIFO.
       Otherwise a fast callback can consume the last quantum just before arrival. */
    bool buffered = depth >= target && (!rx->recovering ||
                    now_us - rx->first_arrival_us >= (uint64_t)rx->target_ms * 1000);
    if (!rx->primed && (buffered || (rx->eos && depth > 0))) {
        rx->recovering = false;
        rx->primed = true;
        atomic_store_explicit(&rx->ready, true, memory_order_release);
    }
    PUBLISH(rx, actual_ms, depth / 48.0f);
    return MW_OK;
}

int32_t mw_receiver_pull_audio(mw_receiver_t *rx, float *out, uint32_t frames,
                              uint64_t clock_frames, uint64_t now_us)
{
    if (!rx || !out || !frames)
        return MW_INVALID_ARGUMENT;
#if SIZE_MAX < UINT64_MAX
    if (frames > SIZE_MAX / (MW_CHANNELS * sizeof(float)))
        return MW_INVALID_ARGUMENT;
#endif

    uint64_t tail = atomic_load_explicit(&rx->read, memory_order_relaxed);
    uint64_t generation, flush, end;
    bool ready;
    for (;;) {
        generation = atomic_load_explicit(&rx->flush_generation, memory_order_acquire);
        flush = atomic_load_explicit(&rx->flush_to, memory_order_acquire);
        ready = atomic_load_explicit(&rx->ready, memory_order_acquire);
        end = atomic_load_explicit(&rx->write, memory_order_acquire);
        if (atomic_load_explicit(&rx->flush_generation, memory_order_acquire) == generation)
            break;
    }
    if (generation != rx->seen_flush_generation || tail < flush) {
        rx->seen_flush_generation = generation;
        rx->fade_pos = 0;
        memcpy(rx->fade_from, rx->render_tail, sizeof(rx->fade_from));
        if (tail < flush)
            tail = flush;
    }
    uint64_t available = (ready && end >= tail) ? (end - tail) : 0;
    uint32_t take = available < frames ? (uint32_t)available : frames;
    unsigned start = (unsigned)(tail & (FIFO_FRAMES - 1));
    unsigned first = FIFO_FRAMES - start;
    if (first > take)
        first = take;
    memcpy(out, rx->fifo + start * MW_CHANNELS, first * MW_CHANNELS * sizeof(float));
    memcpy(out + first * MW_CHANNELS, rx->fifo, (take - first) * MW_CHANNELS * sizeof(float));
    atomic_store_explicit(&rx->read, tail + take, memory_order_release);

    for (unsigned i = 0; i < take && rx->fade_pos < FADE_FRAMES; ++i) {
        float weight = rx->fade[rx->fade_pos++];
        for (unsigned ch = 0; ch < MW_CHANNELS; ++ch)
            out[i * MW_CHANNELS + ch] = weight * out[i * MW_CHANNELS + ch] +
                                        (1.0f - weight) * rx->fade_from[ch];
    }
    if (take < frames) {
        unsigned fade_out = take < FADE_FRAMES ? take : FADE_FRAMES;
        for (unsigned i = 0; i < fade_out; ++i) {
            unsigned sample = (take - 1 - i) * MW_CHANNELS;
            out[sample] *= rx->fade[i];
            out[sample + 1] *= rx->fade[i];
        }
        memset(out + (size_t)take * MW_CHANNELS, 0, (size_t)(frames - take) * MW_CHANNELS * sizeof(float));
        rx->fade_pos = 0;
        rx->fade_from[0] = rx->fade_from[1] = 0;
        if (ready)
            COUNT(rx, underruns);
    }
    memcpy(rx->render_tail, out + (size_t)(frames - 1) * MW_CHANNELS, sizeof(rx->render_tail));

    uint64_t version = atomic_load_explicit(&rx->clock_version, memory_order_seq_cst);
    atomic_store_explicit(&rx->clock_version, version + 1, memory_order_seq_cst);
    atomic_store_explicit(&rx->clock_frames, clock_frames, memory_order_seq_cst);
    atomic_store_explicit(&rx->clock_us, now_us, memory_order_seq_cst);
    atomic_store_explicit(&rx->clock_read, tail + take, memory_order_seq_cst);
    atomic_store_explicit(&rx->render_quantum, take == frames ? frames : 0, memory_order_seq_cst);
    atomic_store_explicit(&rx->clock_version, version + 2, memory_order_seq_cst);
    return MW_OK;
}

void mw_receiver_get_stats(const mw_receiver_t *rx, mw_receiver_stats_t *out)
{
    if (!rx || !out)
        return;
    *out = (mw_receiver_stats_t){
        .target_buf_ms = OBSERVE(rx, target_ms), .actual_buf_ms = OBSERVE(rx, actual_ms),
        .jitter_ms = OBSERVE(rx, jitter_ms), .drift_ppm = OBSERVE(rx, drift_ppm),
        .resample_ratio = OBSERVE(rx, ratio), .rx_packets = OBSERVE(rx, packets),
        .rx_late_packets = OBSERVE(rx, late), .rx_lost_packets = OBSERVE(rx, lost),
        .red_recovered = OBSERVE(rx, red), .plc_frames = OBSERVE(rx, plc),
        .underruns = OBSERVE(rx, underruns), .overruns = OBSERVE(rx, overruns),
        .peak_l = OBSERVE(rx, peak_l), .peak_r = OBSERVE(rx, peak_r)
    };
}
