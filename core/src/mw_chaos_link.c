#include "mw_chaos_link.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

enum { QUEUE_CAP = 256 };

struct mw_chaos_link {
    mw_chaos_config config;
    uint64_t rng;
    uint64_t sent;
    uint64_t dropped;
    bool bad;
    unsigned size;
    unsigned heap[QUEUE_CAP];
    unsigned free_slots[QUEUE_CAP];
    mw_chaos_packet queue[QUEUE_CAP];
};

static double uniform(mw_chaos_link *link)
{
    uint64_t prev = link->rng;
    link->rng = prev * UINT64_C(6364136223846793005) + UINT64_C(1442695040888963407);
    uint32_t bits = (uint32_t)(((prev >> 18) ^ prev) >> 27);
    unsigned rot = (unsigned)(prev >> 59);
    uint32_t value = (bits >> rot) | (bits << ((32u - rot) & 31));
    return (value + 0.5) / 4294967296.0;
}

static bool probability(double value)
{
    return value >= 0 && value <= 1;
}

mw_chaos_link *mw_chaos_create(const mw_chaos_config *cfg)
{
    if (!cfg || !isfinite(cfg->gaussian_jitter_us) || cfg->gaussian_jitter_us < 0 ||
        cfg->spike_width_packets > cfg->spike_period_packets ||
        !probability(cfg->enter_bad) || !probability(cfg->leave_bad) ||
        !probability(cfg->loss_good) || !probability(cfg->loss_bad) ||
        !probability(cfg->reorder_probability) || !(fabs(cfg->sender_ppm) <= 200) ||
        !(fabs(cfg->receiver_ppm) <= 200))
        return NULL;

    mw_chaos_link *link = calloc(1, sizeof(*link));
    if (!link)
        return NULL;
    link->config = *cfg;
    link->rng = cfg->seed + UINT64_C(1442695040888963407);
    uniform(link);
    for (unsigned i = 0; i < QUEUE_CAP; ++i)
        link->free_slots[i] = i;
    return link;
}

void mw_chaos_destroy(mw_chaos_link *link)
{
    free(link);
}

static bool earlier(const mw_chaos_link *link, unsigned a, unsigned b)
{
    const mw_chaos_packet *p = &link->queue[a];
    const mw_chaos_packet *q = &link->queue[b];
    return p->arrival_us == q->arrival_us ? p->ordinal < q->ordinal : p->arrival_us < q->arrival_us;
}

int mw_chaos_send(mw_chaos_link *link, uint64_t now_us, const mw_frame_header_t *h,
                  const uint8_t *payload)
{
    if (!link || !h || !payload || !h->payload_len || h->payload_len > MW_MAX_PAYLOAD)
        return MW_INVALID_ARGUMENT;
    const mw_chaos_config *cfg = &link->config;
    uint64_t ordinal = link->sent++;
    double chance = uniform(link);
    if (link->bad) {
        if (chance < cfg->leave_bad)
            link->bad = false;
    } else if (chance < cfg->enter_bad) {
        link->bad = true;
    }
    if (uniform(link) < (link->bad ? cfg->loss_bad : cfg->loss_good)) {
        ++link->dropped;
        return MW_OK;
    }
    if (link->size == QUEUE_CAP)
        return MW_BUFFER_TOO_SMALL;

    double delay = cfg->rtt_us * 0.5;
    if (cfg->gaussian_jitter_us) {
        double radius = sqrt(-2 * log(uniform(link)));
        delay += cfg->gaussian_jitter_us * radius * cos(6.283185307179586 * uniform(link));
    }
    if (cfg->spike_period_packets && ordinal % cfg->spike_period_packets < cfg->spike_width_packets)
        delay += cfg->spike_us;
    if (uniform(link) < cfg->reorder_probability)
        delay += cfg->reorder_delay_us;
    double bounded = fmin(fmax(delay, 0), UINT32_MAX);
    uint64_t arrival = now_us + (uint64_t)(bounded + 0.5);

    unsigned pos = link->size++;
    unsigned slot = link->free_slots[pos];
    mw_chaos_packet *p = &link->queue[slot];
    p->header = *h;
    p->arrival_us = arrival;
    p->ordinal = ordinal;
    memcpy(p->payload, payload, h->payload_len);
    while (pos && earlier(link, slot, link->heap[(pos - 1) / 2])) {
        unsigned parent = (pos - 1) / 2;
        link->heap[pos] = link->heap[parent];
        pos = parent;
    }
    link->heap[pos] = slot;
    return MW_OK;
}

bool mw_chaos_receive(mw_chaos_link *link, uint64_t now_us, mw_chaos_packet *out)
{
    if (!link->size || link->queue[link->heap[0]].arrival_us > now_us)
        return false;
    unsigned slot = link->heap[0];
    const mw_chaos_packet *p = &link->queue[slot];
    out->header = p->header;
    out->arrival_us = p->arrival_us;
    out->ordinal = p->ordinal;
    memcpy(out->payload, p->payload, p->header.payload_len);

    unsigned replacement = link->heap[--link->size];
    unsigned pos = 0;
    while (2 * pos + 1 < link->size) {
        unsigned child = 2 * pos + 1;
        if (child + 1 < link->size && earlier(link, link->heap[child + 1], link->heap[child]))
            ++child;
        if (!earlier(link, link->heap[child], replacement))
            break;
        link->heap[pos] = link->heap[child];
        pos = child;
    }
    link->heap[pos] = replacement;
    link->free_slots[link->size] = slot;
    return true;
}

uint64_t mw_chaos_clock_time(const mw_chaos_link *link, uint64_t frames, bool receiver)
{
    double ppm = receiver ? link->config.receiver_ppm : link->config.sender_ppm;
    return (uint64_t)(frames * (1000000.0 / (MW_RATE * (1.0 + ppm * 1e-6))) + 0.5);
}

uint64_t mw_chaos_dropped(const mw_chaos_link *link)
{
    return link->dropped;
}

uint64_t mw_chaos_next_arrival(const mw_chaos_link *link)
{
    return link->size ? link->queue[link->heap[0]].arrival_us : UINT64_MAX;
}
