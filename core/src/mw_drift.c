#include "mw_drift.h"

#include <math.h>
#include <stdlib.h>

static double clamp(double value, double low, double high)
{
    return fmin(fmax(value, low), high);
}

static void add_observation(mw_clock_fit *fit, mw_clock_sample sample)
{
    if (fit->count) {
        unsigned last = (fit->cursor + MW_CLOCK_WINDOW - 1) % MW_CLOCK_WINDOW;
        mw_clock_sample prev = fit->samples[last];
        if (sample.time_us <= prev.time_us || sample.frames <= prev.frames)
            *fit = (mw_clock_fit){0};
    }
    fit->samples[fit->cursor] = sample;
    fit->cursor = (fit->cursor + 1) % MW_CLOCK_WINDOW;
    if (fit->count < MW_CLOCK_WINDOW)
        ++fit->count;
    if (fit->count < 8)
        return;

    unsigned first = (fit->cursor + MW_CLOCK_WINDOW - fit->count) % MW_CLOCK_WINDOW;
    mw_clock_sample origin = fit->samples[first];
    double sum_x = 0, sum_y = 0, sum_xx = 0, sum_xy = 0;
    for (unsigned i = 1; i < fit->count; ++i) {
        mw_clock_sample entry = fit->samples[(first + i) % MW_CLOCK_WINDOW];
        double x = (double)(entry.time_us - origin.time_us) * 1e-6;
        double y = (double)(entry.frames - origin.frames);
        sum_x += x;
        sum_y += y;
        sum_xx += x * x;
        sum_xy += x * y;
    }
    double rate = (fit->count * sum_xy - sum_x * sum_y) /
                  (fit->count * sum_xx - sum_x * sum_x);
    fit->rate = rate > 47000 && rate < 49000 ? rate : 0;
}

void mw_drift_source(mw_drift *d, uint64_t now_us, int64_t frames)
{
    uint64_t second = now_us / 1000000 + 1;
    mw_clock_sample candidate = {now_us, frames};
    if (second != d->source_second) {
        if (d->source_second)
            add_observation(&d->source, d->source_candidate);
        d->source_second = second;
        d->source_candidate = candidate;
    } else {
        /* Keep the least delayed packet of each second to reject queueing jitter. */
        double expected_us = (double)(frames - d->source_candidate.frames) * (1000.0 / 48.0);
        double elapsed_us = (double)(now_us - d->source_candidate.time_us);
        if (elapsed_us <= expected_us)
            d->source_candidate = candidate;
    }
}

void mw_drift_render(mw_drift *d, uint64_t now_us, int64_t frames)
{
    uint64_t second = now_us / 1000000 + 1;
    if (second != d->render_second) {
        d->render_second = second;
        add_observation(&d->render, (mw_clock_sample){now_us, frames});
    }
}

void mw_drift_reset_feedback(mw_drift *d)
{
    d->integral_ppm = 0;
    d->depth_cursor = 0;
    d->depth_count = 0;
    d->next_depth_us = 0;
    d->next_update_us = 0;
}

double mw_drift_ratio(mw_drift *d, uint64_t now_us, int depth, int target_min,
                      double current)
{
    if (!d->next_depth_us) {
        d->interval_min = depth;
        d->next_depth_us = now_us + 100000;
    } else if (now_us >= d->next_depth_us) {
        d->depths[d->depth_cursor] = d->interval_min;
        d->depth_cursor = (d->depth_cursor + 1) % MW_DEPTH_WINDOW;
        if (d->depth_count < MW_DEPTH_WINDOW)
            ++d->depth_count;
        d->interval_min = depth;
        d->next_depth_us = now_us + 100000;
    } else if (depth < d->interval_min) {
        d->interval_min = depth;
    }
    if (d->source.rate && d->render.rate)
        d->drift_ppm = (d->render.rate / d->source.rate - 1) * 1e6;
    if (d->depth_count < 10 || now_us < d->next_update_us)
        return current;
    d->next_update_us = now_us + 1000000;

    int sorted[MW_DEPTH_WINDOW];
    for (unsigned i = 0; i < d->depth_count; ++i) {
        unsigned j = i;
        while (j && sorted[j - 1] > d->depths[i]) {
            sorted[j] = sorted[j - 1];
            --j;
        }
        sorted[j] = d->depths[i];
    }
    double watermark = 0.1 * sorted[0] + 0.9 * sorted[d->depth_count / 2];
    double error_ms = (target_min - watermark) / 48.0;
    double error = copysign(fmax(0, fabs(error_ms) - 0.15), error_ms);
    /* Fast recovery is reserved for transient errors. The ordinary loop stays within 300 ppm. */
    double limit = fabs(error_ms) > 20.0 ? 1000.0 : 300.0;
    double proposed = clamp(d->integral_ppm + error * 0.15, -160, 160);
    double proportional = error * 50;
    double correction = d->drift_ppm + proportional + proposed;
    if ((correction <= limit || error < 0) && (correction >= -limit || error > 0))
        d->integral_ppm = proposed;
    return 1 + clamp(d->drift_ppm + proportional + d->integral_ppm, -limit, limit) * 1e-6;
}
