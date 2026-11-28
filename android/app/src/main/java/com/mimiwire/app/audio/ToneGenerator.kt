package com.mimiwire.app.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack

/** Local diagnostic audio. Phase 2's incoming audio track uses ALLOW_CAPTURE_BY_NONE. */
internal class ToneGenerator : AutoCloseable {
    private var track: AudioTrack? = null

    fun start() {
        if (track != null) return
        val wave = ToneSamples.wave
        val stereo = ShortArray(wave.size * 2) { (wave[it / 2] * Short.MAX_VALUE).toInt().toShort() }
        val output = AudioTrack.Builder()
            .setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA)
                .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                .setAllowedCapturePolicy(AudioAttributes.ALLOW_CAPTURE_BY_ALL).build())
            .setAudioFormat(AudioFormat.Builder().setSampleRate(SAMPLE_RATE)
                .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build())
            .setTransferMode(AudioTrack.MODE_STATIC)
            .setBufferSizeInBytes(stereo.size * Short.SIZE_BYTES).build()
        try {
            check(output.write(stereo, 0, stereo.size, AudioTrack.WRITE_BLOCKING) == stereo.size)
            check(output.setLoopPoints(0, wave.size, -1) == AudioTrack.SUCCESS)
            output.play()
            check(output.playState == AudioTrack.PLAYSTATE_PLAYING)
            track = output
        } catch (error: Exception) {
            output.release()
            throw error
        }
    }

    override fun close() {
        val output = track ?: return
        track = null
        try {
            output.stop()
        } finally {
            output.release()
        }
    }
}
