package com.mimiwire.app.audio

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder

internal class MicAudioSource(private val processing: String) : IAudioSource {
    private var recorder: AudioRecord? = null
    private val mono = FloatArray(BLOCK_FRAMES * 2)

    @SuppressLint("MissingPermission")
    override fun open() {
        require(processing == "voice" || processing == "raw")
        val sources = if (processing == "voice") intArrayOf(MediaRecorder.AudioSource.VOICE_COMMUNICATION)
        else intArrayOf(MediaRecorder.AudioSource.UNPROCESSED, MediaRecorder.AudioSource.MIC)
        for (input in sources) {
            for (channels in intArrayOf(AudioFormat.CHANNEL_IN_STEREO, AudioFormat.CHANNEL_IN_MONO)) {
                val record = tryOpen(input, channels) ?: continue
                recorder = record
                return
            }
        }
        error("Could not open a 48 kHz float microphone")
    }

    @SuppressLint("MissingPermission")
    private fun tryOpen(input: Int, channels: Int): AudioRecord? {
        val encoding = AudioFormat.ENCODING_PCM_FLOAT
        val minimum = AudioRecord.getMinBufferSize(SAMPLE_RATE, channels, encoding)
        if (minimum <= 0) return null
        var record: AudioRecord? = null
        try {
            val format = AudioFormat.Builder().setSampleRate(SAMPLE_RATE)
                .setEncoding(encoding).setChannelMask(channels).build()
            val candidate = AudioRecord.Builder().setAudioSource(input).setAudioFormat(format)
                .setBufferSizeInBytes(maxOf(minimum, BLOCK_SAMPLES * Float.SIZE_BYTES * 4)).build()
            record = candidate
            val channelCount = if (channels == AudioFormat.CHANNEL_IN_STEREO) 2 else 1
            if (candidate.state != AudioRecord.STATE_INITIALIZED || candidate.sampleRate != SAMPLE_RATE ||
                candidate.audioFormat != encoding || candidate.channelCount != channelCount) return null
            candidate.startRecording()
            if (candidate.recordingState != AudioRecord.RECORDSTATE_RECORDING) return null
            record = null
            return candidate
        } catch (_: IllegalArgumentException) {
            return null
        } catch (_: IllegalStateException) {
            return null
        } catch (_: UnsupportedOperationException) {
            return null
        } finally {
            record?.release()
        }
    }

    override fun read(destination: FloatArray, offset: Int, count: Int): Int {
        val record = checkNotNull(recorder)
        if (record.channelCount == 2) {
            val read = record.read(destination, offset, count, AudioRecord.READ_NON_BLOCKING)
            check(read >= 0 && read % 2 == 0) { "Invalid stereo mic read: $read" }
            return read
        }
        val read = record.read(mono, 0, minOf(count / 2, mono.size), AudioRecord.READ_NON_BLOCKING)
        check(read >= 0) { "Invalid mono mic read: $read" }
        for (i in 0 until read) {
            destination[offset + i * 2] = mono[i]
            destination[offset + i * 2 + 1] = mono[i]
        }
        return read * 2
    }

    override fun close() {
        val record = recorder ?: return
        recorder = null
        try {
            if (record.recordingState == AudioRecord.RECORDSTATE_RECORDING) record.stop()
        } finally {
            record.release()
        }
    }
}
