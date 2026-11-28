package com.mimiwire.app.audio

import java.util.concurrent.atomic.AtomicLong

internal object NativeCore {
    init { System.loadLibrary("mimiwire_jni") }

    external fun encoderCreate(codec: Int, app: Int, frameMs: Int, bitrate: Int, red: Int, stream: Int, epoch: Int): Long
    external fun encoderDestroy(handle: Long)
    external fun encoderReset(handle: Long)
    external fun encoderUpdateBitrate(handle: Long, bitrate: Int): Int
    external fun encoderUpdateOpusApp(handle: Long, app: Int): Int
    external fun encoderEncode(
        handle: Long, pcm: FloatArray, frames: Int, timestamp: Long, sequence: Int,
        header: ByteArray, payload: ByteArray, capacity: Int,
    ): Int

    // Fields use the wire order. Sequence and timestamp use the raw unsigned bits.
    external fun headerEncode(fields: IntArray, header: ByteArray): Int
    external fun headerDecode(header: ByteArray, fields: IntArray): Int
    external fun receiverCreate(): Long
    external fun receiverDestroy(handle: Long)
    external fun receiverReset(handle: Long)
}

/** Owned exclusively by the DSP worker. The caller supplies reusable output arrays. */
internal class CoreEncoder(
    private val capacity: Int,
    codec: Int = 1,
    app: Int = 0,
    frameMs: Int = 10,
    bitrate: Int = 160_000,
    red: Int = 1,
    stream: Int = 1,
    epoch: Int = 0,
) : AutoCloseable {
    private val handle = AtomicLong(
        NativeCore.encoderCreate(codec, app, frameMs, bitrate, red, stream, epoch)
            .also { check(it != 0L) { "Could not create MimiWire encoder" } },
    )

    @Synchronized
    fun reset() {
        val ptr = handle.get()
        if (ptr != 0L) NativeCore.encoderReset(ptr)
    }

    @Synchronized
    fun updateBitrate(bitrate: Int): Int {
        val ptr = handle.get()
        return if (ptr == 0L) -1 else NativeCore.encoderUpdateBitrate(ptr, bitrate)
    }

    @Synchronized
    fun updateOpusApp(app: Int): Int {
        val ptr = handle.get()
        return if (ptr == 0L) -1 else NativeCore.encoderUpdateOpusApp(ptr, app)
    }

    @Synchronized
    fun encode(pcm: FloatArray, frames: Int, timestamp: Long, sequence: Int, header: ByteArray, payload: ByteArray): Int {
        val ptr = handle.get()
        return if (ptr == 0L) -1 else NativeCore.encoderEncode(ptr, pcm, frames, timestamp, sequence, header, payload, capacity)
    }

    @Synchronized
    override fun close() {
        val ptr = handle.getAndSet(0L)
        if (ptr != 0L) NativeCore.encoderDestroy(ptr)
    }
}

/** Phase 2 lifecycle scaffold. The render and network threads will own separate entry points. */
internal class CoreReceiver : AutoCloseable {
    private val handle = AtomicLong(NativeCore.receiverCreate().also { check(it != 0L) })

    @Synchronized
    fun reset() {
        val ptr = handle.get()
        if (ptr != 0L) NativeCore.receiverReset(ptr)
    }

    @Synchronized
    override fun close() {
        val ptr = handle.getAndSet(0L)
        if (ptr != 0L) NativeCore.receiverDestroy(ptr)
    }
}
