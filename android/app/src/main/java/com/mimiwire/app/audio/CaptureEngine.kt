package com.mimiwire.app.audio

import android.os.Process
import com.mimiwire.app.crypto.LinkFraming
import com.mimiwire.app.crypto.WireHeader
import com.mimiwire.app.net.MimiWireServer
import com.mimiwire.app.net.monotonicUs
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.locks.LockSupport
import kotlin.concurrent.thread
import kotlin.math.abs
import kotlin.math.sqrt

internal class CaptureMeter {
    @Volatile var peakLeft = 0f
    @Volatile var peakRight = 0f
    @Volatile var rms = 0f
    @Volatile var silent = false
    private var lastAudibleUs = monotonicUs()

    fun measure(pcm: FloatArray, size: Int, nowUs: Long): Boolean {
        var left = 0f
        var right = 0f
        var squares = 0.0
        for (i in 0 until size step 2) {
            val l = pcm[i]
            val r = pcm[i + 1]
            left = maxOf(left, abs(l))
            right = maxOf(right, abs(r))
            squares += l.toDouble() * l + r.toDouble() * r
        }
        peakLeft = left
        peakRight = right
        rms = sqrt(squares / size).toFloat()
        val quiet = rms < 0.0002511886f
        if (!quiet) lastAudibleUs = nowUs
        silent = nowUs - lastAudibleUs >= 2_000_000
        return quiet
    }
}

internal class CaptureEngine(
    val generation: Long,
    private val source: IAudioSource,
    private val server: MimiWireServer,
    val meter: CaptureMeter,
    private val streamId: Int = 1,
    private val mayOpen: () -> Boolean = { true },
    private val onStarted: () -> Unit,
    private val onError: (String) -> Unit,
) : AutoCloseable {
    private val active = AtomicBoolean(true)
    private val ring = PcmRing()
    private val processor = thread(name = "mw-tx-dsp-$streamId", isDaemon = true, start = false) { process() }
    private val producer = thread(name = "mw-tx-source-$streamId", isDaemon = true, start = false) { capture() }

    fun start() {
        processor.start()
        producer.start()
    }

    private fun capture() {
        val buffer = FloatArray(CHUNK_FRAMES * 2)
        var position = 0
        var timestamp = 0L
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO)
            if (!active.get() || !mayOpen()) return
            source.open()
            if (active.get()) onStarted()
            while (active.get()) {
                val read = source.read(buffer, position, buffer.size - position)
                check(read in 0..(buffer.size - position) && read % 2 == 0) { "Invalid PCM capture read" }
                if (read == 0) {
                    LockSupport.parkNanos(1_000_000)
                    continue
                }
                position += read
                if (position == buffer.size) {
                    if (active.get() && ring.offer(buffer, timestamp, monotonicUs())) LockSupport.unpark(processor)
                    timestamp += CHUNK_FRAMES
                    position = 0
                }
            }
        } catch (error: Exception) {
            fail(error)
        } finally {
            runCatching { source.close() }.onFailure { fail(it) }
        }
    }

    private fun process() {
        var encoder: CoreEncoder? = null
        var target: MimiWireServer.StreamTarget? = null
        var format = StreamFormat(StreamAudioConfig.DEFAULT, 0)
        var syncPending = false
        var position = 0
        var timestamp = 0L
        val pcm = FloatArray(960 * 2)
        val header = ByteArray(16)
        val payload = ByteArray(LinkFraming.STREAM.maxPayload)
        try {
            while (active.get()) {
                val block = ring.peek()
                if (block == null) {
                    LockSupport.park()
                    continue
                }
                val current = server.streamTarget(streamId)?.takeIf { it.generation == generation }
                if (current !== target) {
                    encoder?.close()
                    target = current
                    format = current?.format ?: StreamFormat(StreamAudioConfig.DEFAULT, 0)
                    encoder = current?.let { newEncoder(it, format) }
                    position = 0
                    syncPending = current != null
                }
                if (position > 0 && timestamp + position / 2 != block.timestamp) position = 0
                if (position == 0) {
                    timestamp = block.timestamp
                    val proposed = current?.pollProposal()
                    if (proposed != null && encoder != null) {
                        val previous = format.config
                        if (proposed.codec != previous.codec) {
                            val replacement = StreamFormat(proposed, (format.epoch + 1) and 255)
                            val next = runCatching { newEncoder(current, replacement) }.getOrNull()
                            if (next == null) {
                                current.rejectConfig(proposed)
                            } else {
                                encoder.close()
                                encoder = next
                                format = replacement
                                syncPending = true
                                current.acknowledge(format)
                            }
                        } else if (updateOpus(encoder, previous, proposed)) {
                            format = format.copy(config = proposed)
                            current.acknowledge(format)
                        } else {
                            current.rejectConfig(proposed)
                        }
                    }
                }
                for (i in block.pcm.indices) pcm[position + i] = clean(block.pcm[i])
                val capturedUs = block.capturedUs
                position += block.pcm.size
                ring.release()
                val config = format.config
                if (position < config.frames * 2) continue
                val quiet = meter.measure(pcm, position, capturedUs)
                position = 0
                if (current != null && encoder != null && active.get()) {
                    val sequence = current.reserveSequence()
                    if (encoder.encode(pcm, config.frames, timestamp, sequence.toInt(), header, payload, config.redDepth) == 0) {
                        if (syncPending) header[1] = (header[1].toInt() or WireHeader.FLAG_CFG_EPOCH_SYNC).toByte()
                        if (quiet) header[1] = (header[1].toInt() or WireHeader.FLAG_SILENCE).toByte()
                        current.send(sequence, header, payload, capturedUs)
                        syncPending = false
                    }
                }
            }
        } catch (error: Exception) {
            fail(error)
        } catch (error: LinkageError) {
            fail(error)
        } finally {
            encoder?.close()
        }
    }

    private fun newEncoder(target: MimiWireServer.StreamTarget, format: StreamFormat): CoreEncoder {
        val config = format.config
        val nativeBitrate = if (config.codec == "opus") config.bitrateKbps * 1000 else 160_000
        return CoreEncoder(target.link.maxPayload, config.wireType and 0x0f, config.nativeApp,
            config.frameMs, nativeBitrate, streamId, format.epoch)
    }

    private fun updateOpus(encoder: CoreEncoder, previous: StreamAudioConfig, next: StreamAudioConfig): Boolean {
        if (next.codec != "opus") return true
        val bitrateChanged = previous.bitrateKbps != next.bitrateKbps
        if (bitrateChanged && encoder.updateBitrate(next.bitrateKbps * 1000) != 0) return false
        if (previous.opusApp == next.opusApp || encoder.updateOpusApp(next.nativeApp) == 0) return true
        if (bitrateChanged) check(encoder.updateBitrate(previous.bitrateKbps * 1000) == 0)
        return false
    }

    private fun clean(sample: Float) = if (sample.isFinite()) sample.coerceIn(-1f, 1f) else 0f

    private fun fail(error: Throwable) {
        if (active.compareAndSet(true, false)) {
            LockSupport.unpark(processor)
            LockSupport.unpark(producer)
            onError(error.message ?: "音频设备异常")
        }
    }

    fun stop() {
        active.set(false)
        LockSupport.unpark(processor)
        LockSupport.unpark(producer)
    }

    override fun close() {
        stop()
        runCatching { source.requestStop() }
        joinWorkers(producer, processor)
    }
}

private const val CHUNK_FRAMES = 240

private class PcmRing {
    class Block {
        val pcm = FloatArray(CHUNK_FRAMES * 2)
        var timestamp = 0L
        var capturedUs = 0L
    }

    private val blocks = Array(16) { Block() }
    @Volatile private var written = 0L
    @Volatile private var consumed = 0L

    fun offer(pcm: FloatArray, timestamp: Long, capturedUs: Long): Boolean {
        val next = written
        if (next - consumed == blocks.size.toLong()) return false
        val block = blocks[(next % blocks.size).toInt()]
        pcm.copyInto(block.pcm)
        block.timestamp = timestamp
        block.capturedUs = capturedUs
        written = next + 1
        return true
    }

    fun peek(): Block? {
        val next = consumed
        return if (next == written) null else blocks[(next % blocks.size).toInt()]
    }

    fun release() { consumed++ }
}
