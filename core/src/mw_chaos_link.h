#pragma once

#include "mw_internal.h"

typedef struct mw_chaos_link mw_chaos_link;

typedef struct {
    uint64_t seed;
    uint32_t rtt_us;
    double gaussian_jitter_us;
    uint32_t spike_us;
    uint32_t spike_period_packets;
    uint32_t spike_width_packets;
    double enter_bad;
    double leave_bad;
    double loss_good;
    double loss_bad;
    double reorder_probability;
    uint32_t reorder_delay_us;
    double sender_ppm;
    double receiver_ppm;
} mw_chaos_config;

typedef struct {
    mw_frame_header_t header;
    uint8_t payload[MW_MAX_PAYLOAD];
    uint64_t arrival_us;
    uint64_t ordinal;
} mw_chaos_packet;

mw_chaos_link *mw_chaos_create(const mw_chaos_config *config);
void mw_chaos_destroy(mw_chaos_link *link);
int mw_chaos_send(mw_chaos_link *link, uint64_t now_us, const mw_frame_header_t *header,
                  const uint8_t *payload);
bool mw_chaos_receive(mw_chaos_link *link, uint64_t now_us, mw_chaos_packet *packet);
uint64_t mw_chaos_clock_time(const mw_chaos_link *link, uint64_t frames, bool receiver);
uint64_t mw_chaos_dropped(const mw_chaos_link *link);
uint64_t mw_chaos_next_arrival(const mw_chaos_link *link);
