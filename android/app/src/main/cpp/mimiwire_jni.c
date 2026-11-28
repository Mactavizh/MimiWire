#include <jni.h>
#include <math.h>
#include <stdint.h>
#include "mimiwire_core.h"

#define JNI_METHOD(name) Java_com_mimiwire_app_audio_NativeCore_##name
#define ENCODER(handle) ((mw_encoder_t *)(uintptr_t)(handle))
#define RECEIVER(handle) ((mw_receiver_t *)(uintptr_t)(handle))

JNIEXPORT jlong JNICALL JNI_METHOD(encoderCreate)(
    JNIEnv *env, jobject self, jint codec, jint app, jint frame_ms, jint bitrate,
    jint red_depth, jint stream, jint cfg_epoch)
{
    (void)env;
    (void)self;
    if (frame_ms < 0 || frame_ms > UINT16_MAX || red_depth < 0 || red_depth > 2 ||
        stream < 1 || stream > 4 || cfg_epoch < 0 || cfg_epoch > UINT8_MAX)
        return 0;
    const mw_encoder_config_t config = {
        .codec = codec, .opus_app = app, .frame_ms = (uint16_t)frame_ms,
        .bitrate_bps = (uint32_t)bitrate, .red_depth = (uint8_t)red_depth,
        .stream_id = (uint8_t)stream, .cfg_epoch = (uint8_t)cfg_epoch
    };
    return (jlong)(uintptr_t)mw_encoder_create(&config);
}

JNIEXPORT void JNICALL JNI_METHOD(encoderDestroy)(JNIEnv *env, jobject self, jlong handle)
{
    (void)env;
    (void)self;
    if (handle) mw_encoder_destroy(ENCODER(handle));
}

JNIEXPORT void JNICALL JNI_METHOD(encoderReset)(JNIEnv *env, jobject self, jlong handle)
{
    (void)env;
    (void)self;
    if (handle) mw_encoder_reset(ENCODER(handle));
}

JNIEXPORT jint JNICALL JNI_METHOD(encoderUpdateBitrate)(
    JNIEnv *env, jobject self, jlong handle, jint bitrate)
{
    (void)env;
    (void)self;
    if (!handle) return MW_INVALID_ARGUMENT;
    return mw_encoder_update_bitrate(ENCODER(handle), (uint32_t)bitrate);
}

JNIEXPORT jint JNICALL JNI_METHOD(encoderUpdateOpusApp)(
    JNIEnv *env, jobject self, jlong handle, jint app)
{
    (void)env;
    (void)self;
    if (!handle) return MW_INVALID_ARGUMENT;
    return mw_encoder_update_opus_app(ENCODER(handle), app);
}

JNIEXPORT jint JNICALL JNI_METHOD(encoderEncode)(
    JNIEnv *env, jobject self, jlong handle, jfloatArray samples, jint frames,
    jlong timestamp, jint seq, jbyteArray header, jbyteArray payload, jint capacity)
{
    (void)self;
    if (!handle || !samples || !header || !payload || frames <= 0 || frames > 960 ||
        capacity <= 0 || capacity > 4096 || (*env)->GetArrayLength(env, samples) < frames * 2 ||
        (*env)->GetArrayLength(env, header) < 16 || (*env)->GetArrayLength(env, payload) < capacity)
        return MW_INVALID_ARGUMENT;

    float pcm[960 * 2];
    uint8_t encoded[4096];
    uint8_t wire_header[16];
    mw_frame_header_t fields;
    (*env)->GetFloatArrayRegion(env, samples, 0, frames * 2, pcm);
    int32_t result = mw_encoder_encode(ENCODER(handle), pcm, (uint32_t)frames,
        (uint64_t)timestamp, (uint32_t)seq, &fields, encoded, (uint32_t)capacity);
    if (result != MW_OK) return result;
    if (fields.payload_len > (uint32_t)capacity) return MW_BUFFER_TOO_SMALL;
    result = mw_header_encode(&fields, wire_header);
    if (result != MW_OK) return result;
    (*env)->SetByteArrayRegion(env, header, 0, 16, (const jbyte *)wire_header);
    (*env)->SetByteArrayRegion(env, payload, 0, fields.payload_len, (const jbyte *)encoded);
    return MW_OK;
}

JNIEXPORT jint JNICALL JNI_METHOD(headerEncode)(
    JNIEnv *env, jobject self, jintArray fields, jbyteArray header)
{
    (void)self;
    if (!fields || !header || (*env)->GetArrayLength(env, fields) < 8 ||
        (*env)->GetArrayLength(env, header) < 16) return MW_INVALID_ARGUMENT;
    jint v[8];
    (*env)->GetIntArrayRegion(env, fields, 0, 8, v);
    for (int i = 0; i < 4; ++i)
        if (v[i] < 0 || v[i] > UINT8_MAX) return MW_INVALID_ARGUMENT;
    if (v[6] < 0 || v[6] > UINT16_MAX || v[7] < 0 || v[7] > UINT16_MAX)
        return MW_INVALID_ARGUMENT;
    const mw_frame_header_t h = {
        (uint8_t)v[0], (uint8_t)v[1], (uint8_t)v[2], (uint8_t)v[3],
        (uint32_t)v[4], (uint32_t)v[5], (uint16_t)v[6], (uint16_t)v[7]
    };
    uint8_t buffer[16];
    int32_t result = mw_header_encode(&h, buffer);
    if (result == MW_OK) (*env)->SetByteArrayRegion(env, header, 0, 16, (const jbyte *)buffer);
    return result;
}

JNIEXPORT jint JNICALL JNI_METHOD(headerDecode)(
    JNIEnv *env, jobject self, jbyteArray header, jintArray fields)
{
    (void)self;
    if (!fields || !header || (*env)->GetArrayLength(env, fields) < 8 ||
        (*env)->GetArrayLength(env, header) < 16) return MW_INVALID_ARGUMENT;
    uint8_t buffer[16];
    (*env)->GetByteArrayRegion(env, header, 0, 16, (jbyte *)buffer);
    mw_frame_header_t h;
    int32_t result = mw_header_decode(buffer, &h);
    if (result != MW_OK) return result;
    const jint values[8] = {
        h.ver_type, h.flags, h.stream_id, h.cfg_epoch, (jint)h.seq,
        (jint)h.ts_samples, h.payload_len, h.aux
    };
    (*env)->SetIntArrayRegion(env, fields, 0, 8, values);
    return MW_OK;
}

static int receiver_config(mw_receiver_config_t *config, jint target, jint min, jint max,
                           jint adaptive, jfloat gain, jint limiter)
{
    if (min < 0 || min > target || target > max || max > UINT16_MAX ||
        (adaptive != 0 && adaptive != 1) || (limiter != 0 && limiter != 1) || !isfinite(gain))
        return MW_INVALID_ARGUMENT;
    *config = (mw_receiver_config_t){
        .target_buf_ms = (uint16_t)target, .min_buf_ms = (uint16_t)min, .max_buf_ms = (uint16_t)max,
        .adaptive = (uint8_t)adaptive, .gain_db = gain, .limiter_enabled = (uint8_t)limiter
    };
    return MW_OK;
}

JNIEXPORT jlong JNICALL JNI_METHOD(receiverCreate)(
    JNIEnv *env, jobject self, jint target, jint min, jint max, jint adaptive, jfloat gain, jint limiter)
{
    (void)env;
    (void)self;
    mw_receiver_config_t config;
    if (receiver_config(&config, target, min, max, adaptive, gain, limiter) != MW_OK) return 0;
    return (jlong)(uintptr_t)mw_receiver_create(&config);
}

JNIEXPORT void JNICALL JNI_METHOD(receiverDestroy)(JNIEnv *env, jobject self, jlong handle)
{
    (void)env;
    (void)self;
    if (handle) mw_receiver_destroy(RECEIVER(handle));
}

JNIEXPORT void JNICALL JNI_METHOD(receiverReset)(JNIEnv *env, jobject self, jlong handle)
{
    (void)env;
    (void)self;
    if (handle) mw_receiver_reset(RECEIVER(handle));
}

JNIEXPORT jint JNICALL JNI_METHOD(receiverUpdateConfig)(
    JNIEnv *env, jobject self, jlong handle, jint target, jint min, jint max,
    jint adaptive, jfloat gain, jint limiter)
{
    (void)env;
    (void)self;
    mw_receiver_config_t config;
    if (!handle || receiver_config(&config, target, min, max, adaptive, gain, limiter) != MW_OK)
        return MW_INVALID_ARGUMENT;
    return mw_receiver_update_config(RECEIVER(handle), &config);
}

JNIEXPORT jint JNICALL JNI_METHOD(receiverPushPacket)(
    JNIEnv *env, jobject self, jlong handle, jbyteArray header, jbyteArray payload,
    jint payload_len, jlong arrival_us)
{
    (void)self;
    if (!handle || !header || !payload || payload_len <= 0 || payload_len > 4096 ||
        (*env)->GetArrayLength(env, header) < 16 || (*env)->GetArrayLength(env, payload) < payload_len)
        return MW_INVALID_ARGUMENT;
    uint8_t wire[16];
    uint8_t bytes[4096];
    mw_frame_header_t fields;
    (*env)->GetByteArrayRegion(env, header, 0, 16, (jbyte *)wire);
    int32_t result = mw_header_decode(wire, &fields);
    if (result != MW_OK) return result;
    if (fields.payload_len != payload_len) return MW_INVALID_FRAME;
    (*env)->GetByteArrayRegion(env, payload, 0, payload_len, (jbyte *)bytes);
    return mw_receiver_push_packet(RECEIVER(handle), &fields, bytes, (uint32_t)payload_len, (uint64_t)arrival_us);
}

JNIEXPORT jint JNICALL JNI_METHOD(receiverProcess)(JNIEnv *env, jobject self, jlong handle, jlong now_us)
{
    (void)env;
    (void)self;
    return handle ? mw_receiver_process(RECEIVER(handle), (uint64_t)now_us) : MW_INVALID_ARGUMENT;
}

JNIEXPORT jint JNICALL JNI_METHOD(receiverPullAudio)(
    JNIEnv *env, jobject self, jlong handle, jfloatArray output, jint frames, jlong render_clock, jlong now_us)
{
    (void)self;
    if (!handle || !output || frames <= 0 || frames > 960 || (*env)->GetArrayLength(env, output) < frames * 2)
        return MW_INVALID_ARGUMENT;
    float pcm[960 * 2];
    int32_t result = mw_receiver_pull_audio(RECEIVER(handle), pcm, (uint32_t)frames,
        (uint64_t)render_clock, (uint64_t)now_us);
    if (result == MW_OK) (*env)->SetFloatArrayRegion(env, output, 0, frames * 2, pcm);
    return result;
}

JNIEXPORT jint JNICALL JNI_METHOD(receiverGetStats)(
    JNIEnv *env, jobject self, jlong handle, jdoubleArray output)
{
    (void)self;
    if (!handle || !output || (*env)->GetArrayLength(env, output) < 14) return MW_INVALID_ARGUMENT;
    mw_receiver_stats_t stats;
    mw_receiver_get_stats(RECEIVER(handle), &stats);
    const jdouble values[14] = {
        stats.target_buf_ms, stats.actual_buf_ms, stats.jitter_ms, stats.drift_ppm, stats.resample_ratio,
        (jdouble)stats.rx_packets, (jdouble)stats.rx_late_packets, (jdouble)stats.rx_lost_packets,
        (jdouble)stats.red_recovered, (jdouble)stats.plc_frames, (jdouble)stats.underruns,
        (jdouble)stats.overruns, stats.peak_l, stats.peak_r
    };
    (*env)->SetDoubleArrayRegion(env, output, 0, 14, values);
    return MW_OK;
}
