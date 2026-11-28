package com.mimiwire.app.audio

import android.os.Process
import com.mimiwire.app.crypto.LinkFraming
import com.mimiwire.app.net.BITRATE_KBPS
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
    @Volatile var silent = false
}

internal class CaptureEngine(
    val generation: Long,
    private val source: IAudioSource,
    private val server: MimiWireServer,
    val meter: CaptureMeter,
    private val onStarted: () -> Unit,
    private val onError: (String) -> Unit,
) : AutoCloseable {
    private val active = AtomicBoolean(true)
    private val ring = PcmRing()
    private lateinit var producer: Thread
    private lateinit var processor: Thread

    fun start() {
        processor = thread(name = "mw-audio-dsp", isDaemon = true, start = false) { process() }
        producer = thread(name = "mw-audio-source", isDaemon = true, start = false) { capture() }
        processor.start()
        producer.start()
    }

    private fun capture() {
        val buffer = FloatArray(BLOCK_SAMPLES)
        var position = 0
        var timestamp = 0L
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO)
            if (!active.get()) return
            source.open()
            if (active.get()) onStarted()
            while (active.get()) {
                val read = source.read(buffer, position, buffer.size - position)
                if (read == 0) {
                    LockSupport.parkNanos(1_000_000)
                    continue
                }
                position += read
                if (position == buffer.size) {
                    if (active.get() && ring.offer(buffer, timestamp, monotonicUs())) LockSupport.unpark(processor)
                    timestamp += BLOCK_FRAMES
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
        var encodedFor: MimiWireServer.StreamTarget? = null
        val header = ByteArray(16)
        val payload = ByteArray(LinkFraming.STREAM.maxPayload)
        var lastAudibleUs = monotonicUs()
        try {
            while (active.get()) {
                val block = ring.peek()
                if (block == null) {
                    LockSupport.park()
                    continue
                }
                val pcm = block.pcm
                var peakLeft = 0f
                var peakRight = 0f
                var squares = 0.0
                for (i in pcm.indices step 2) {
                    val left = clean(pcm[i])
                    val right = clean(pcm[i + 1])
                    pcm[i] = left
                    pcm[i + 1] = right
                    peakLeft = maxOf(peakLeft, abs(left))
                    peakRight = maxOf(peakRight, abs(right))
                    squares += left * left + right * right
                }
                meter.peakLeft = peakLeft
                meter.peakRight = peakRight
                if (sqrt(squares / pcm.size) >= 0.0002511886) lastAudibleUs = block.capturedUs
                meter.silent = block.capturedUs - lastAudibleUs >= 2_000_000L

                val target = server.streamTarget?.takeIf { it.generation == generation }
                if (target !== encodedFor) {
                    encoder?.close()
                    encoder = target?.let {
                        CoreEncoder(it.link.maxPayload, bitrate = BITRATE_KBPS * 1000,
                            red = if (it.link == LinkFraming.UDP) 1 else 0, epoch = it.epoch)
                    }
                    encodedFor = target
                }
                if (target != null && encoder != null && active.get()) {
                    val sequence = target.reserveSequence()
                    if (encoder.encode(pcm, BLOCK_FRAMES, block.timestamp, sequence.toInt(), header, payload) == 0)
                        target.send(sequence, header, payload, block.capturedUs)
                }
                ring.release()
            }
        } catch (error: Exception) {
            fail(error)
        } catch (error: LinkageError) {
            fail(error)
        } finally {
            encoder?.close()
        }
    }

    private fun clean(sample: Float) = if (sample.isFinite()) sample.coerceIn(-1f, 1f) else 0f

    private fun fail(error: Throwable) {
        if (active.compareAndSet(true, false)) {
            LockSupport.unpark(processor)
            LockSupport.unpark(producer)
            onError(error.message ?: "音频设备异常")
        }
    }

    override fun close() {
        active.set(false)
        LockSupport.unpark(processor)
        LockSupport.unpark(producer)
    }
}

private class PcmRing {
    class Block {
        val pcm = FloatArray(BLOCK_SAMPLES)
        var timestamp = 0L
        var capturedUs = 0L
    }

    private val blocks = Array(8) { Block() }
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
