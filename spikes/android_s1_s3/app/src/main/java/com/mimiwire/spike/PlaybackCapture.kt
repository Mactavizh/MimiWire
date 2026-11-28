package com.mimiwire.spike

import android.app.KeyguardManager
import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.os.Handler
import android.os.PowerManager
import android.os.Process
import android.os.SystemClock
import org.json.JSONObject
import kotlin.concurrent.thread
import kotlin.math.max

internal class PlaybackCapture(
    private val context: Context,
    private val projection: MediaProjection,
    private val excludeSelf: Boolean,
    private val main: Handler,
    private val finished: (PlaybackCapture, String) -> Unit,
) {
    @Volatile private var stopping = false
    private val callback = object : MediaProjection.Callback() {
        override fun onStop() {
            stopping = true
            context.captureLog(event("projection_on_stop"))
            projection.unregisterCallback(this)
        }
    }

    fun start() {
        projection.registerCallback(callback, main)
        thread(name = "mw-playback-capture") {
            var result = "Stopped"
            try {
                capture()
            } catch (error: Exception) {
                if (!stopping) {
                    result = "Error: ${error.message}"
                    context.captureLog(event("capture_error").put("message", error.toString()))
                }
            } finally {
                main.post {
                    stop()
                    finished(this, result)
                }
            }
        }
    }

    fun stop() {
        if (stopping) return
        stopping = true
        runCatching { projection.stop() }.onFailure {
            context.captureLog(event("projection_stop_error").put("message", it.toString()))
            projection.unregisterCallback(callback)
        }
    }

    private fun capture() {
        val rate = 48_000
        val channels = AudioFormat.CHANNEL_IN_STEREO
        val encoding = AudioFormat.ENCODING_PCM_FLOAT
        val format = AudioFormat.Builder().setSampleRate(rate).setChannelMask(channels).setEncoding(encoding).build()
        val minBytes = AudioRecord.getMinBufferSize(rate, channels, encoding)
        check(minBytes > 0) { "AudioRecord.getMinBufferSize returned $minBytes" }
        val config = AudioPlaybackCaptureConfiguration.Builder(projection)
            .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
            .addMatchingUsage(AudioAttributes.USAGE_GAME)
            .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
            .apply { if (excludeSelf) excludeUid(Process.myUid()) }
            .build()
        if (stopping) return
        val record = AudioRecord.Builder().setAudioFormat(format)
            .setAudioPlaybackCaptureConfig(config)
            .setBufferSizeInBytes(max(minBytes, rate * 2 * Float.SIZE_BYTES / 10))
            .build()
        try {
            if (stopping) return
            record.startRecording()
            check(record.recordingState == AudioRecord.RECORDSTATE_RECORDING) { "AudioRecord did not start" }
            context.captureLog(event("capture_start").put("exclude_self", excludeSelf)
                .put("sample_rate_hz", record.sampleRate).put("channels", record.channelCount)
                .put("encoding", "PCM_FLOAT"))
            readWindows(record)
        } finally {
            record.release()
        }
    }

    private fun readWindows(record: AudioRecord) {
        val audio = context.getSystemService(AudioManager::class.java)
        val power = context.getSystemService(PowerManager::class.java)
        val keyguard = context.getSystemService(KeyguardManager::class.java)
        val samples = FloatArray(1_920)
        var windowStart = SystemClock.elapsedRealtime()
        var frames = 0L
        var nonZero = 0L
        var squares = 0.0

        while (!stopping) {
            val count = record.read(samples, 0, samples.size, AudioRecord.READ_NON_BLOCKING)
            check(count >= 0 && count % 2 == 0) { "Invalid stereo AudioRecord read: $count" }
            for (i in 0 until count step 2) {
                val left = samples[i].toDouble()
                val right = samples[i + 1].toDouble()
                squares += left * left + right * right
                if (left != 0.0 || right != 0.0) nonZero++
            }
            frames += count / 2

            val now = SystemClock.elapsedRealtime()
            if (now - windowStart >= 1_000) {
                val rms = rmsDbfs(squares, frames * 2)
                context.captureLog(event("capture_sample")
                    .put("window_ms", now - windowStart)
                    .put("frames_read", frames)
                    .put("non_zero_frames", nonZero)
                    .put("rms_dbfs", rms ?: JSONObject.NULL)
                    .put("screen_on", power.isInteractive)
                    .put("locked", keyguard.isKeyguardLocked)
                    .put("stream_music_volume", audio.getStreamVolume(AudioManager.STREAM_MUSIC)))
                if (!stopping) {
                    val level = rms?.let { String.format(java.util.Locale.US, "%.1f dBFS", it) } ?: "Silence"
                    SpikeState.capture.value = "$level · $nonZero / $frames non-zero frames"
                }
                windowStart = now
                frames = 0
                nonZero = 0
                squares = 0.0
            }
            if (count == 0) SystemClock.sleep(5)
        }
    }
}
