package com.mimiwire.app.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.os.Handler
import android.os.Process

internal class MediaProjectionAudioSource(
    private val projection: MediaProjection,
    excludeSelf: Boolean = true,
    stream2Active: Boolean,
    main: Handler,
    private val startRecording: (() -> Unit) -> Boolean,
    onProjectionStopped: () -> Unit,
) : IAudioSource {
    private var recorder: AudioRecord? = null
    val excludeAppUid = excludeSelf || stream2Active
    private var detached = false
    private val callback = object : MediaProjection.Callback() {
        override fun onStop() {
            if (detached) return
            detach(stopProjection = false)
            onProjectionStopped()
        }
    }

    init { projection.registerCallback(callback, main) }

    override fun open() {
        val channels = AudioFormat.CHANNEL_IN_STEREO
        val encoding = AudioFormat.ENCODING_PCM_FLOAT
        val minimum = AudioRecord.getMinBufferSize(SAMPLE_RATE, channels, encoding)
        check(minimum > 0) { "Playback capture buffer unavailable: $minimum" }
        val format = AudioFormat.Builder().setSampleRate(SAMPLE_RATE)
            .setChannelMask(channels).setEncoding(encoding).build()
        val config = AudioPlaybackCaptureConfiguration.Builder(projection)
            .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
            .addMatchingUsage(AudioAttributes.USAGE_GAME)
            .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
            .apply { if (excludeAppUid) excludeUid(Process.myUid()) }
            .build()
        val record = AudioRecord.Builder().setAudioFormat(format)
            .setAudioPlaybackCaptureConfig(config)
            .setBufferSizeInBytes(maxOf(minimum, BLOCK_SAMPLES * Float.SIZE_BYTES * 4))
            .build()
        recorder = record
        check(record.state == AudioRecord.STATE_INITIALIZED &&
            record.sampleRate == SAMPLE_RATE && record.channelCount == 2 && record.audioFormat == encoding)
        check(startRecording(record::startRecording)) { "授权对应的连接已结束" }
        check(record.recordingState == AudioRecord.RECORDSTATE_RECORDING)
    }

    override fun read(destination: FloatArray, offset: Int, count: Int): Int {
        val read = checkNotNull(recorder).read(destination, offset, count, AudioRecord.READ_NON_BLOCKING)
        check(read >= 0 && read % 2 == 0) { "Invalid stereo capture read: $read" }
        return read
    }

    /** Main-thread projection ownership. The capture worker releases AudioRecord. */
    fun detach(stopProjection: Boolean = true) {
        if (detached) return
        detached = true
        projection.unregisterCallback(callback)
        if (stopProjection) projection.stop()
    }

    override fun close() {
        recorder?.let { record ->
            try {
                if (record.recordingState == AudioRecord.RECORDSTATE_RECORDING) record.stop()
            } finally {
                record.release()
            }
        }
        recorder = null
    }
}
