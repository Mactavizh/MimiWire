#include <jni.h>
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

JNIEXPORT jlong JNICALL JNI_METHOD(receiverCreate)(JNIEnv *env, jobject self)
{
    (void)env;
    (void)self;
    const mw_receiver_config_t config = {
        .target_buf_ms = 40, .min_buf_ms = 20, .max_buf_ms = 120,
        .adaptive = 1, .gain_db = 0.0f, .limiter_enabled = 1
    };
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
