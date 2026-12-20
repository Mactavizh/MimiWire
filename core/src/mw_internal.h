#pragma once

#include "mimiwire_core.h"

#include <stdbool.h>

enum {
    MW_RATE = 48000,
    MW_CHANNELS = 2,
    MW_BLOCK = 480,
    MW_MAX_UDP_PAYLOAD = 1200,
    MW_MAX_PAYLOAD = 4096,
    MW_MAX_PCM_FRAMES = MW_MAX_PAYLOAD / 4,
    MW_TYPE_JSON = 0x10,
    MW_TYPE_OPUS = 0x11,
    MW_TYPE_PCM = 0x12,
    MW_TYPE_PING = 0x13,
    MW_TYPE_PONG = 0x14,
    MW_FLAG_RED = 1,
    MW_FLAG_SYNC = 2,
    MW_FLAG_SILENCE = 4,
    MW_FLAG_EOS = 8
};

typedef struct {
    const uint8_t *bytes;
    uint16_t size;
} mw_payload_view;

static inline uint16_t mw_read_le16(const uint8_t *p)
{
    return (uint16_t)(p[0] | (uint16_t)p[1] << 8);
}

static inline void mw_write_le16(uint8_t *p, uint16_t value)
{
    p[0] = (uint8_t)value;
    p[1] = (uint8_t)(value >> 8);
}

static inline int64_t mw_seq_delta(uint32_t a, uint32_t b)
{
    uint32_t delta = a - b;
    return delta < 0x80000000u ? delta : (int64_t)delta - 0x100000000LL;
}

static inline bool mw_opus_frame_count(uint32_t frames)
{
    return frames == 240 || frames == 480 || frames == 960;
}

bool mw_header_valid(const mw_frame_header_t *hdr);
bool mw_parse_media(const mw_frame_header_t *hdr, const uint8_t *payload,
                    uint32_t size, mw_payload_view views[3], unsigned *count);
