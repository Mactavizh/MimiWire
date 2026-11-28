#include "mw_internal.h"

_Static_assert(sizeof(mw_frame_header_t) == 16 && sizeof(mw_status_t) == 4 &&
               sizeof(mw_codec_t) == 4 && sizeof(mw_opus_app_t) == 4,
               "MimiWire ABI requires natural alignment and 32-bit enums");

static uint32_t read_le32(const uint8_t *p)
{
    return (uint32_t)mw_read_le16(p) | (uint32_t)mw_read_le16(p + 2) << 16;
}

static void write_le32(uint8_t *p, uint32_t v)
{
    mw_write_le16(p, (uint16_t)v);
    mw_write_le16(p + 2, (uint16_t)(v >> 16));
}

bool mw_header_valid(const mw_frame_header_t *h)
{
    if (h->ver_type < MW_TYPE_JSON || h->ver_type > MW_TYPE_PONG ||
        (h->flags & 0xf0) || !h->payload_len || h->payload_len > MW_MAX_PAYLOAD)
        return false;

    if (h->ver_type == MW_TYPE_JSON || h->ver_type >= MW_TYPE_PING) {
        if (h->flags || h->stream_id || h->cfg_epoch || h->ts_samples || h->aux)
            return false;
        return h->ver_type == MW_TYPE_JSON ||
               h->payload_len == (h->ver_type == MW_TYPE_PING ? 8 : 16);
    }

    if (h->stream_id < 1 || h->stream_id > 4)
        return false;
    if (h->ver_type == MW_TYPE_PCM)
        return !(h->flags & MW_FLAG_RED) && h->aux &&
               (uint32_t)h->aux * 4 == h->payload_len;
    if (h->flags & MW_FLAG_RED)
        return h->aux && (uint32_t)h->aux + 4 <= h->payload_len;
    return h->aux == 0;
}

int32_t mw_header_encode(const mw_frame_header_t *h, uint8_t out[16])
{
    if (!h || !out)
        return MW_INVALID_ARGUMENT;
    if (!mw_header_valid(h))
        return MW_INVALID_FRAME;
    out[0] = h->ver_type;
    out[1] = h->flags;
    out[2] = h->stream_id;
    out[3] = h->cfg_epoch;
    write_le32(out + 4, h->seq);
    write_le32(out + 8, h->ts_samples);
    mw_write_le16(out + 12, h->payload_len);
    mw_write_le16(out + 14, h->aux);
    return MW_OK;
}

int32_t mw_header_decode(const uint8_t in[16], mw_frame_header_t *out)
{
    if (!in || !out)
        return MW_INVALID_ARGUMENT;
    const mw_frame_header_t h = {
        in[0], in[1], in[2], in[3], read_le32(in + 4), read_le32(in + 8),
        mw_read_le16(in + 12), mw_read_le16(in + 14)
    };
    if (!mw_header_valid(&h))
        return MW_INVALID_FRAME;
    *out = h;
    return MW_OK;
}

bool mw_parse_media(const mw_frame_header_t *h, const uint8_t *payload,
                    uint32_t size, mw_payload_view views[3], unsigned *count)
{
    if (!mw_header_valid(h) || size != h->payload_len ||
        (h->ver_type != MW_TYPE_OPUS && h->ver_type != MW_TYPE_PCM))
        return false;

    *count = 1;
    views[0] = (mw_payload_view){payload, h->payload_len};
    if (!(h->flags & MW_FLAG_RED))
        return true;

    views[0].size = h->aux;
    uint32_t pos = h->aux;
    unsigned red_count = payload[pos++];
    if (red_count < 1 || red_count > 2)
        return false;
    for (unsigned i = 1; i <= red_count; ++i) {
        if (size - pos < 2)
            return false;
        uint16_t length = mw_read_le16(payload + pos);
        pos += 2;
        if (!length || length > size - pos)
            return false;
        views[i] = (mw_payload_view){payload + pos, length};
        pos += length;
    }
    *count += red_count;
    return pos == size;
}
