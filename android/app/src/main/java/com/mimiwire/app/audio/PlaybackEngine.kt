package com.mimiwire.app.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTimestamp
import android.media.AudioTrack
import android.os.Process
import com.mimiwire.app.crypto.WireHeader
import com.mimiwire.app.net.monotonicUs
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.locks.LockSupport
import kotlin.concurrent.thread
import kotlin.math.abs
import kotlin.math.tanh
import kotlin.math.withSign

internal fun softClip(sample: Float): Float {
    if (!sample.isFinite()) return 0f
    val magnitude = abs(sample)
    if (magnitude <= 0.85f) return sample
    val compressed = 0.85f + 0.15f * tanh(((magnitude - 0.85f) / 0.15f).toDouble()).toFloat()
    return compressed.withSign(sample).coerceIn(-1f, 1f)
}

internal class PlaybackEngine(
    initial: StreamFormat,
    initialBuffer: ReceiverBuffer,
    private val streamId: Int = 2,
    initialMuted: Boolean = false,
    initialGain: Float = 1f,
    initialIsolateFromMusic: Boolean = false,
) : AutoCloseable {
    private data class Binding(val format: StreamFormat, val generation: Long)
    private data class Packet(val generation: Long, val header: ByteArray, val payload: ByteArray, val arrivalUs: Long)

    private val active = AtomicBoolean(true)
    private val closed = AtomicBoolean()
    private val packets = ArrayBlockingQueue<Packet>(64)
    private val receiver = CoreReceiver(initialBuffer)
    private val buffers = ReceiverBufferUpdates(initialBuffer) { check(receiver.updateConfig(it) == 0) }
    private val trackLock = Any()
    private val swapMonitor = Object()
    private var track = try {
        checkNotNull(openTrack(initialIsolateFromMusic)) {
            "Could not open a 48 kHz stereo float AudioTrack"
        }
    } catch (error: Throwable) {
        receiver.close()
        throw error
    }
    @Volatile private var binding = Binding(initial, 0)
    @Volatile private var dspGeneration = 0L
    @Volatile var muted = initialMuted
    @Volatile var isolateFromMusic = initialIsolateFromMusic
    @Volatile private var activeIsolated = initialIsolateFromMusic
    @Volatile private var swapFailedFor: Boolean? = null
    val isIsolated: Boolean get() = activeIsolated
    @Volatile var recorder: WavRecorder? = null
    @Volatile var linearGain = sanitizeGain(initialGain)
        set(value) { field = sanitizeGain(value) }
    @Volatile var stats: ReceiverStats? = null
        private set
    @Volatile var failure: String? = null
        private set
    val meter = CaptureMeter()
    val format: StreamFormat get() = binding.format
    private val dsp = thread(isDaemon = true, name = "mw-rx-dsp", start = false) { process() }
    private val render = thread(isDaemon = true, name = "mw-rx-render", start = false) { render(initialIsolateFromMusic) }

    fun start() = synchronized(trackLock) {
        check(active.get())
        track.play()
        dsp.start()
        render.start()
    }

    fun requestBuffer(buffer: ReceiverBuffer) {
        buffers.request(buffer)
        LockSupport.unpark(dsp)
    }

    fun bind(format: StreamFormat) {
        val previous = binding
        val generation = if (previous.format.epoch == format.epoch) previous.generation else previous.generation + 1
        binding = Binding(format, generation)
        LockSupport.unpark(dsp)
    }

    fun offer(header: WireHeader, wire: ByteArray, payload: ByteArray, arrivalUs: Long) {
        val expected = binding
        if (!active.get() || header.epoch != expected.format.epoch || header.type != expected.format.config.wireType) return
        if (packets.offer(Packet(expected.generation, wire.copyOfRange(0, 16), payload, arrivalUs))) LockSupport.unpark(dsp)
    }

    private fun process() = worker {
        var nextStatsUs = 0L
        while (active.get()) {
            buffers.applyPending()
            updateDspBinding()
            for (i in 0 until 64) {
                val packet = packets.poll() ?: break
                updateDspBinding()
                if (packet.generation == dspGeneration) receiver.pushPacket(packet.header, packet.payload, packet.arrivalUs)
            }
            val now = monotonicUs()
            check(receiver.process(now) == 0)
            if (now >= nextStatsUs) {
                stats = receiver.stats()
                nextStatsUs = now + 100_000
            }
            if (packets.isEmpty()) LockSupport.parkNanos(4_000_000)
        }
    }

    private fun updateDspBinding() {
        val expected = binding.generation
        if (dspGeneration != expected) {
            receiver.reset()
            dspGeneration = expected
        }
    }

    fun setIsolateFromMusicSync(isolated: Boolean, timeoutMs: Long = 350L): Boolean {
        synchronized(swapMonitor) {
            if (swapFailedFor == isolated) swapFailedFor = null
            isolateFromMusic = isolated
            if (activeIsolated == isolated) return true
            if (!active.get()) return false
            val deadlineNs = System.nanoTime() + timeoutMs * 1_000_000L
            while (active.get() && activeIsolated != isolated && swapFailedFor != isolated) {
                val remainMs = (deadlineNs - System.nanoTime()) / 1_000_000L
                if (remainMs <= 0) break
                try {
                    swapMonitor.wait(remainMs)
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    break
                }
            }
            return activeIsolated == isolated
        }
    }

    private fun render(initialIsolateFromMusic: Boolean) = worker {
        Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO)
        val pcm = FloatArray(BLOCK_SAMPLES)
        val timestamp = AudioTimestamp()
        var origin = System.nanoTime()
        var generation = 0L
        var written = 0L
        var played = 0L
        var currentIsolated = initialIsolateFromMusic
        var renderTrack = synchronized(trackLock) { track }
        while (active.get()) {
            val desired = isolateFromMusic
            if (desired != currentIsolated && swapFailedFor != desired) {
                val replacement = openTrack(desired)
                if (replacement != null) {
                    if (!replaceTrack(replacement)) break
                    renderTrack = replacement
                    written = 0
                    played = 0
                    origin = System.nanoTime()
                    currentIsolated = desired
                    synchronized(swapMonitor) {
                        activeIsolated = desired
                        swapFailedFor = null
                        swapMonitor.notifyAll()
                    }
                } else {
                    synchronized(swapMonitor) {
                        swapFailedFor = desired
                        swapMonitor.notifyAll()
                    }
                }
            }
            val expected = binding.generation
            if (expected != generation) {
                val restarted = synchronized(trackLock) {
                    if (!active.get()) false else {
                        renderTrack.pause()
                        renderTrack.flush()
                        renderTrack.play()
                        true
                    }
                }
                if (!restarted) break
                written = 0
                played = 0
                origin = System.nanoTime()
                generation = expected
            }
            val now = System.nanoTime()
            val estimate = if (renderTrack.getTimestamp(timestamp) && timestamp.nanoTime >= origin) {
                timestamp.framePosition + elapsedFrames(now - timestamp.nanoTime)
            } else {
                elapsedFrames(now - origin)
            }
            played = estimate.coerceIn(played, written)
            val us = now / 1_000
            if (dspGeneration != generation) pcm.fill(0f)
            else check(receiver.pullAudio(pcm, BLOCK_FRAMES, played, us) == 0)
            if (binding.generation != generation) continue
            // Record the decoded signal before speaker gain or mute.
            recorder?.offerPcmFloat(pcm, pcm.size)
            val gain = if (muted) 0f else linearGain
            for (i in pcm.indices) {
                pcm[i] = softClip(pcm[i] * gain)
            }
            meter.measure(pcm, pcm.size, us)
            var offset = 0
            while (offset < pcm.size && active.get() && binding.generation == generation) {
                val count = renderTrack.write(pcm, offset, pcm.size - offset, AudioTrack.WRITE_BLOCKING)
                if (!active.get()) break
                check(count > 0 && count % 2 == 0) { "AudioTrack write failed: $count" }
                offset += count
                written += count / 2
            }
        }
    }

    private fun replaceTrack(replacement: AudioTrack): Boolean {
        var installed = false
        try {
            val previous = synchronized(trackLock) {
                if (!active.get()) return false
                replacement.play()
                val previous = track
                track = replacement
                installed = true
                previous
            }
            try {
                previous.stop()
            } finally {
                previous.release()
            }
            return true
        } finally {
            if (!installed) replacement.release()
        }
    }

    private inline fun worker(run: () -> Unit) {
        try {
            run()
        } catch (error: Exception) {
            if (active.compareAndSet(true, false)) {
                failure = error.message ?: "Stream $streamId playback failed"
                synchronized(swapMonitor) { swapMonitor.notifyAll() }
                LockSupport.unpark(dsp)
                synchronized(trackLock) { runCatching { track.pause() } }
            }
        }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        val finalTrack = synchronized(trackLock) {
            active.set(false)
            track.also {
                runCatching { it.pause() }
                runCatching { it.flush() }
                runCatching { it.stop() }
            }
        }
        synchronized(swapMonitor) { swapMonitor.notifyAll() }
        LockSupport.unpark(dsp)
        joinWorkers(dsp, render)
        try {
            finalTrack.release()
        } finally {
            receiver.close()
        }
        packets.clear()
    }

    companion object {
        private fun elapsedFrames(nanos: Long) = nanos.coerceAtLeast(0) / 1_000 * SAMPLE_RATE / 1_000_000

        private fun sanitizeGain(gain: Float) = if (gain.isFinite()) gain.coerceIn(0f, 4f) else 1f

        fun isolatedVolumeStream(): Int = playbackAttributes(isolateFromMusic = true).volumeControlStream

        fun supportsMusicMuteIsolation(): Boolean = isolatedVolumeStream().let {
            it != AudioManager.STREAM_MUSIC && it != AudioManager.USE_DEFAULT_STREAM_TYPE
        }

        private fun playbackAttributes(isolateFromMusic: Boolean): AudioAttributes = AudioAttributes.Builder()
            .setUsage(if (isolateFromMusic) AudioAttributes.USAGE_ASSISTANT else AudioAttributes.USAGE_MEDIA)
            .setContentType(if (isolateFromMusic) AudioAttributes.CONTENT_TYPE_UNKNOWN else AudioAttributes.CONTENT_TYPE_MUSIC)
            .setAllowedCapturePolicy(AudioAttributes.ALLOW_CAPTURE_BY_NONE)
            .build()

        private fun openTrack(isolateFromMusic: Boolean): AudioTrack? =
            openTrack(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY, isolateFromMusic)
                ?: openTrack(AudioTrack.PERFORMANCE_MODE_NONE, isolateFromMusic)

        private fun openTrack(performance: Int, isolateFromMusic: Boolean): AudioTrack? {
            val channels = AudioFormat.CHANNEL_OUT_STEREO
            val encoding = AudioFormat.ENCODING_PCM_FLOAT
            val minimum = AudioTrack.getMinBufferSize(SAMPLE_RATE, channels, encoding)
            if (minimum <= 0) return null
            val track = runCatching {
                val attributes = playbackAttributes(isolateFromMusic)
                val format = AudioFormat.Builder().setSampleRate(SAMPLE_RATE)
                    .setChannelMask(channels).setEncoding(encoding).build()
                AudioTrack.Builder().setAudioAttributes(attributes).setAudioFormat(format)
                    .setPerformanceMode(performance).setTransferMode(AudioTrack.MODE_STREAM)
                    .setBufferSizeInBytes(maxOf(minimum, BLOCK_SAMPLES * Float.SIZE_BYTES * 2)).build()
            }.getOrNull() ?: return null
            if (track.state == AudioTrack.STATE_INITIALIZED) return track
            track.release()
            return null
        }
    }
}

// Keep the native/audio handles alive through shutdown even if the closing thread is interrupted.
internal fun joinWorkers(vararg workers: Thread) {
    var interrupted = false
    for (worker in workers) {
        while (worker.isAlive) {
            try {
                worker.join()
            } catch (_: InterruptedException) {
                interrupted = true
            }
        }
    }
    if (interrupted) Thread.currentThread().interrupt()
}
