package com.mimiwire.app.audio

import com.mimiwire.app.crypto.WireHeader
import com.mimiwire.app.crypto.le16
import com.mimiwire.app.crypto.put16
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
    external fun receiverCreate(targetBufMs: Int, minBufMs: Int, maxBufMs: Int, adaptive: Int, gainDb: Float, limiter: Int): Long
    external fun receiverDestroy(handle: Long)
    external fun receiverReset(handle: Long)
    external fun receiverUpdateConfig(
        handle: Long, targetBufMs: Int, minBufMs: Int, maxBufMs: Int, adaptive: Int, gainDb: Float, limiter: Int,
    ): Int
    external fun receiverPushPacket(handle: Long, header16: ByteArray, payload: ByteArray, payloadLen: Int, arrivalUs: Long): Int
    external fun receiverProcess(handle: Long, nowUs: Long): Int
    external fun receiverPullAudio(handle: Long, outPcm: FloatArray, frames: Int, renderClockSamples: Long, nowUs: Long): Int
    external fun receiverGetStats(handle: Long, outDoubles14: DoubleArray): Int
}

/** Owned exclusively by the DSP worker. The caller supplies reusable output arrays. */
internal class CoreEncoder(
    private val capacity: Int,
    private val codec: Int = 1,
    app: Int = 0,
    frameMs: Int = 10,
    bitrate: Int = 160_000,
    stream: Int = 1,
    epoch: Int = 0,
) : AutoCloseable {
    private val handle = AtomicLong(
        NativeCore.encoderCreate(codec, app, frameMs, bitrate, 0, stream, epoch)
            .also { check(it != 0L) { "Could not create MimiWire encoder" } },
    )
    // Keep primary history here so changing RED depth does not recreate the Opus encoder.
    private var newest = ByteArray(capacity)
    private var older = ByteArray(capacity)
    private var newestLength = 0
    private var olderLength = 0
    private var previousSequence = 0

    @Synchronized
    fun reset() {
        val ptr = handle.get()
        if (ptr != 0L) NativeCore.encoderReset(ptr)
        newestLength = 0
        olderLength = 0
    }

    @Synchronized
    fun updateBitrate(bitrate: Int): Int {
        val ptr = handle.get()
        return if (ptr == 0L) -1 else NativeCore.encoderUpdateBitrate(ptr, bitrate)
    }

    @Synchronized
    fun updateOpusApp(app: Int): Int {
        val ptr = handle.get()
        if (ptr == 0L) return -1
        val result = NativeCore.encoderUpdateOpusApp(ptr, app)
        if (result == 0) {
            newestLength = 0
            olderLength = 0
        }
        return result
    }

    @Synchronized
    fun encode(
        pcm: FloatArray, frames: Int, timestamp: Long, sequence: Int,
        header: ByteArray, payload: ByteArray, redDepth: Int,
    ): Int {
        val ptr = handle.get()
        if (ptr == 0L) return -1
        val result = NativeCore.encoderEncode(ptr, pcm, frames, timestamp, sequence, header, payload, capacity)
        if (result != 0 || codec != 1) return result
        if (sequence != previousSequence + 1) {
            newestLength = 0
            olderLength = 0
        }
        val primaryLength = header.le16(12)
        var end = primaryLength
        if (redDepth > 0 && newestLength > 0 && primaryLength + 3 + newestLength <= capacity) {
            end = primaryLength + 1
            payload.put16(end, newestLength)
            newest.copyInto(payload, end + 2, 0, newestLength)
            end += 2 + newestLength
            var count = 1
            if (redDepth == 2 && olderLength > 0 && end + 2 + olderLength <= capacity) {
                payload.put16(end, olderLength)
                older.copyInto(payload, end + 2, 0, olderLength)
                end += 2 + olderLength
                count++
            }
            payload[primaryLength] = count.toByte()
            header[1] = (header[1].toInt() or WireHeader.FLAG_HAS_RED).toByte()
            header.put16(12, end)
            header.put16(14, primaryLength)
        }
        val scratch = older
        older = newest
        olderLength = newestLength
        newest = scratch
        payload.copyInto(newest, endIndex = primaryLength)
        newestLength = primaryLength
        previousSequence = sequence
        return 0
    }

    @Synchronized
    override fun close() {
        val ptr = handle.getAndSet(0L)
        if (ptr != 0L) NativeCore.encoderDestroy(ptr)
    }
}

internal data class ReceiverStats(
    val targetBufMs: Double,
    val actualBufMs: Double,
    val jitterMs: Double,
    val driftPpm: Double,
    val resampleRatio: Double,
    val rxPackets: Long,
    val rxLatePackets: Long,
    val rxLostPackets: Long,
    val redRecovered: Long,
    val plcFrames: Long,
    val underruns: Long,
    val overruns: Long,
    val peakL: Double,
    val peakR: Double,
)

/** DSP owns push/process/reset/config/stats. Join DSP and render before closing this handle. */
internal class CoreReceiver(targetBufMs: Int = 40, minBufMs: Int = 20, maxBufMs: Int = 120) : AutoCloseable {
    private val handle = AtomicLong(
        NativeCore.receiverCreate(targetBufMs, minBufMs, maxBufMs, 1, 0f, 1)
            .also { check(it != 0L) { "Could not create MimiWire receiver" } },
    )
    private val statsBuffer = DoubleArray(14)

    fun updateConfig(target: Int, min: Int, max: Int, adaptive: Boolean, gainDb: Float, limiter: Boolean) =
        NativeCore.receiverUpdateConfig(handle.get(), target, min, max,
            if (adaptive) 1 else 0, gainDb, if (limiter) 1 else 0)

    fun reset() {
        val ptr = handle.get()
        if (ptr != 0L) NativeCore.receiverReset(ptr)
    }

    fun pushPacket(header: ByteArray, payload: ByteArray, arrivalUs: Long) =
        NativeCore.receiverPushPacket(handle.get(), header, payload, payload.size, arrivalUs)

    fun process(nowUs: Long) = NativeCore.receiverProcess(handle.get(), nowUs)

    fun pullAudio(pcm: FloatArray, frames: Int, renderClockSamples: Long, nowUs: Long) =
        NativeCore.receiverPullAudio(handle.get(), pcm, frames, renderClockSamples, nowUs)

    fun stats(): ReceiverStats? = statsBuffer.takeIf { NativeCore.receiverGetStats(handle.get(), it) == 0 }?.let {
        ReceiverStats(it[0], it[1], it[2], it[3], it[4], it[5].toLong(), it[6].toLong(), it[7].toLong(),
            it[8].toLong(), it[9].toLong(), it[10].toLong(), it[11].toLong(), it[12], it[13])
    }

    @Synchronized
    override fun close() {
        val ptr = handle.getAndSet(0L)
        if (ptr != 0L) NativeCore.receiverDestroy(ptr)
    }
}
