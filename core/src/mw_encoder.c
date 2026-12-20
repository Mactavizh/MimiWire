#include "mw_internal.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#include "opus.h"

enum { OPUS_COMPLEXITY = 10 };

struct mw_encoder {
    mw_encoder_config_t cfg;
    OpusEncoder *opus;
    void *opus_backup;
    size_t opus_size;
    unsigned history_count;
    uint32_t last_seq;
    bool sync_pending;
    uint16_t lengths[2];
    uint8_t history[2][MW_MAX_PAYLOAD];
    uint8_t primary[MW_MAX_PAYLOAD];
};

static bool app_valid(mw_opus_app_t app)
{
    return app == MW_OPUS_AUDIO || app == MW_OPUS_LOWDELAY;
}

static bool bitrate_valid(uint32_t bps)
{
    return bps >= 32000 && bps <= 510000;
}

static int init_opus(mw_encoder_t *enc, mw_opus_app_t app)
{
    const int application = app == MW_OPUS_AUDIO ? OPUS_APPLICATION_AUDIO :
                                                 OPUS_APPLICATION_RESTRICTED_LOWDELAY;
    if (opus_encoder_init(enc->opus, MW_RATE, MW_CHANNELS, application) != OPUS_OK ||
        opus_encoder_ctl(enc->opus, OPUS_SET_BITRATE((int)enc->cfg.bitrate_bps)) != OPUS_OK ||
        opus_encoder_ctl(enc->opus, OPUS_SET_DTX(0)) != OPUS_OK ||
        opus_encoder_ctl(enc->opus, OPUS_SET_COMPLEXITY(OPUS_COMPLEXITY)) != OPUS_OK)
        return MW_CODEC_ERROR;
    return MW_OK;
}

mw_encoder_t *mw_encoder_create(const mw_encoder_config_t *cfg)
{
    if (!cfg || !mw_opus_frame_count((uint32_t)cfg->frame_ms * 48) ||
        cfg->stream_id < 1 || cfg->stream_id > 4 || cfg->red_depth > 2 ||
        !app_valid(cfg->opus_app) || !bitrate_valid(cfg->bitrate_bps) ||
        (cfg->codec != MW_CODEC_OPUS && cfg->codec != MW_CODEC_PCM16) ||
        (cfg->codec == MW_CODEC_PCM16 && cfg->red_depth))
        return NULL;

    mw_encoder_t *enc = calloc(1, sizeof(*enc));
    if (!enc)
        return NULL;
    enc->cfg = *cfg;
    enc->sync_pending = true;
    if (cfg->codec == MW_CODEC_OPUS) {
        enc->opus_size = (size_t)opus_encoder_get_size(MW_CHANNELS);
        enc->opus = malloc(enc->opus_size);
        enc->opus_backup = malloc(enc->opus_size);
        if (!enc->opus || !enc->opus_backup || init_opus(enc, cfg->opus_app) != MW_OK) {
            mw_encoder_destroy(enc);
            return NULL;
        }
    }
    return enc;
}

void mw_encoder_destroy(mw_encoder_t *enc)
{
    if (enc) {
        free(enc->opus_backup);
        free(enc->opus);
        free(enc);
    }
}

void mw_encoder_reset(mw_encoder_t *enc)
{
    if (enc) {
        enc->history_count = 0;
        if (enc->opus)
            opus_encoder_ctl(enc->opus, OPUS_RESET_STATE);
    }
}

int32_t mw_encoder_update_bitrate(mw_encoder_t *enc, uint32_t bitrate_bps)
{
    if (!enc || enc->cfg.codec != MW_CODEC_OPUS || !bitrate_valid(bitrate_bps))
        return MW_INVALID_ARGUMENT;
    if (opus_encoder_ctl(enc->opus, OPUS_SET_BITRATE((int)bitrate_bps)) != OPUS_OK)
        return MW_CODEC_ERROR;
    enc->cfg.bitrate_bps = bitrate_bps;
    return MW_OK;
}

int32_t mw_encoder_update_opus_app(mw_encoder_t *enc, mw_opus_app_t app)
{
    if (!enc || enc->cfg.codec != MW_CODEC_OPUS || !app_valid(app))
        return MW_INVALID_ARGUMENT;
    if (enc->cfg.opus_app == app)
        return MW_OK;

    memcpy(enc->opus_backup, enc->opus, enc->opus_size);
    int status = init_opus(enc, app);
    if (status != MW_OK) {
        memcpy(enc->opus, enc->opus_backup, enc->opus_size);
        return status;
    }
    enc->cfg.opus_app = app;
    enc->history_count = 0;
    return MW_OK;
}

static void write_pcm(const float *audio, uint32_t samples, uint8_t *out)
{
    for (uint32_t i = 0; i < samples; ++i) {
        float value = fminf(fmaxf(audio[i], -1.0f), 1.0f);
        long pcm = lroundf(value * 32768.0f);
        mw_write_le16(out + 2 * i, (uint16_t)(pcm > 32767 ? 32767 : pcm));
    }
}

static int write_opus(mw_encoder_t *enc, const float *audio, uint32_t frames,
                      mw_frame_header_t *h, uint8_t *out, uint32_t cap)
{
    /* A failed encode must not advance the predictive state for an unsent packet. */
    memcpy(enc->opus_backup, enc->opus, enc->opus_size);
    int size = opus_encode_float(enc->opus, audio, (int)frames, enc->primary, MW_MAX_PAYLOAD);
    /* Preserve a fitting primary byte for byte. Only retry for a link-sized buffer. */
    if (size >= 1 && (uint32_t)size > cap && cap >= MW_MAX_UDP_PAYLOAD) {
        memcpy(enc->opus, enc->opus_backup, enc->opus_size);
        size = opus_encode_float(enc->opus, audio, (int)frames, enc->primary, (opus_int32)cap);
    }
    if (size < 1 || (uint32_t)size > cap) {
        memcpy(enc->opus, enc->opus_backup, enc->opus_size);
        return size < 1 ? MW_CODEC_ERROR : MW_BUFFER_TOO_SMALL;
    }

    if (h->seq != enc->last_seq + 1u)
        enc->history_count = 0;
    memcpy(out, enc->primary, (size_t)size);
    unsigned pos = (unsigned)size;
    unsigned depth = 0;
    unsigned red_end = pos + 1;
    while (depth < enc->history_count && red_end + 2u + enc->lengths[depth] <= cap) {
        red_end += 2u + enc->lengths[depth];
        ++depth;
    }
    if (depth) {
        h->flags |= MW_FLAG_RED;
        h->aux = (uint16_t)size;
        out[pos++] = (uint8_t)depth;
        for (unsigned i = 0; i < depth; ++i) {
            uint16_t length = enc->lengths[i];
            mw_write_le16(out + pos, length);
            memcpy(out + pos + 2, enc->history[i], length);
            pos += 2u + length;
        }
    }

    if (enc->cfg.red_depth) {
        if (enc->history_count && enc->cfg.red_depth == 2) {
            enc->lengths[1] = enc->lengths[0];
            memcpy(enc->history[1], enc->history[0], enc->lengths[1]);
        }
        enc->lengths[0] = (uint16_t)size;
        memcpy(enc->history[0], enc->primary, (size_t)size);
        if (enc->history_count < enc->cfg.red_depth)
            ++enc->history_count;
    }
    enc->last_seq = h->seq;
    h->payload_len = (uint16_t)pos;
    return MW_OK;
}

int32_t mw_encoder_encode(mw_encoder_t *enc, const float *audio, uint32_t frames,
                          uint64_t ts, uint32_t seq, mw_frame_header_t *out_hdr,
                          uint8_t *out, uint32_t cap)
{
    if (!enc || !audio || !out_hdr || !out || !frames || frames > MW_MAX_PCM_FRAMES ||
        (enc->opus && !mw_opus_frame_count(frames)))
        return MW_INVALID_ARGUMENT;
    bool silence = true;
    for (uint32_t i = 0; i < frames * MW_CHANNELS; ++i) {
        if (!isfinite(audio[i]) || (enc->opus && fabsf(audio[i]) > 1.0f))
            return MW_INVALID_ARGUMENT;
        silence &= audio[i] == 0.0f;
    }
    if (cap > MW_MAX_PAYLOAD)
        cap = MW_MAX_PAYLOAD;
    mw_frame_header_t h = {
        .ver_type = enc->opus ? MW_TYPE_OPUS : MW_TYPE_PCM,
        .flags = (uint8_t)((silence ? MW_FLAG_SILENCE : 0) |
                           (enc->sync_pending ? MW_FLAG_SYNC : 0)),
        .stream_id = enc->cfg.stream_id,
        .cfg_epoch = enc->cfg.cfg_epoch,
        .seq = seq,
        .ts_samples = (uint32_t)ts
    };
    if (enc->opus) {
        int status = write_opus(enc, audio, frames, &h, out, cap);
        if (status != MW_OK)
            return status;
    } else {
        if (frames * 4 > cap)
            return MW_BUFFER_TOO_SMALL;
        write_pcm(audio, frames * MW_CHANNELS, out);
        h.aux = (uint16_t)frames;
        h.payload_len = (uint16_t)(frames * 4);
    }
    enc->sync_pending = false;
    *out_hdr = h;
    return MW_OK;
}
