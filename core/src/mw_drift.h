#pragma once

#include <stdint.h>

enum { MW_CLOCK_WINDOW = 45, MW_DEPTH_WINDOW = 20 };

typedef struct {
    uint64_t time_us;
    int64_t frames;
} mw_clock_sample;

typedef struct {
    mw_clock_sample samples[MW_CLOCK_WINDOW];
    unsigned cursor;
    unsigned count;
    double rate;
} mw_clock_fit;

typedef struct {
    mw_clock_fit source;
    mw_clock_fit render;
    mw_clock_sample source_candidate;
    uint64_t source_second;
    uint64_t render_second;
    int depths[MW_DEPTH_WINDOW];
    unsigned depth_cursor;
    unsigned depth_count;
    int interval_min;
    uint64_t next_depth_us;
    uint64_t next_update_us;
    double integral_ppm;
    double drift_ppm;
} mw_drift;

void mw_drift_source(mw_drift *d, uint64_t now_us, int64_t frames);
void mw_drift_render(mw_drift *d, uint64_t now_us, int64_t frames);
void mw_drift_reset_feedback(mw_drift *d);
double mw_drift_ratio(mw_drift *d, uint64_t now_us, int depth, int target_min,
                      double current);
