package com.mimiwire.app.audio

import com.mimiwire.app.crypto.LinkFraming
import com.mimiwire.app.crypto.WireHeader

internal const val DEFAULT_BITRATE_KBPS = 160

internal data class StreamFormat(val config: StreamAudioConfig, val epoch: Int)

internal data class StreamAudioConfig(
    val codec: String = "opus",
    val opusApp: String = "audio",
    val frameMs: Int = 10,
    val bitrateKbps: Int = DEFAULT_BITRATE_KBPS,
    val redDepth: Int = 1,
) {
    val frames: Int get() = frameMs * (SAMPLE_RATE / 1000)
    val wireType: Int get() = if (codec == "opus") WireHeader.OPUS else WireHeader.PCM
    val nativeApp: Int get() = if (opusApp == "audio") 0 else 1

    fun supportedOn(link: LinkFraming, bluetooth: Boolean = false): Boolean =
        codec in setOf("opus", "pcm16") && opusApp in setOf("audio", "lowdelay") &&
            frameMs in setOf(5, 10, 20) &&
            (if (codec == "pcm16") bitrateKbps > 0 else bitrateKbps in 32..510) &&
            redDepth in 0..2 &&
            (!bluetooth || (link == LinkFraming.STREAM && codec == "opus" && redDepth == 0)) &&
            (codec != "pcm16" || (redDepth == 0 && (link != LinkFraming.UDP || frameMs == 5)))

    companion object {
        val DEFAULT = StreamAudioConfig()
        val BLUETOOTH_DEFAULT = StreamAudioConfig(frameMs = 20, bitrateKbps = 112, redDepth = 0)
        fun forLink(link: LinkFraming) = if (link == LinkFraming.UDP) DEFAULT else DEFAULT.copy(redDepth = 0)
    }
}
