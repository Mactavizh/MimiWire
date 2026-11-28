package com.mimiwire.app.audio

import java.util.concurrent.locks.LockSupport
import kotlin.math.PI
import kotlin.math.sin

internal class SyntheticToneAudioSource : IAudioSource {
    private var index = 0
    private var nextBlock = 0L

    override fun open() { nextBlock = System.nanoTime() + BLOCK_NS }

    override fun read(destination: FloatArray, offset: Int, count: Int): Int {
        val now = System.nanoTime()
        if (now < nextBlock) {
            LockSupport.parkNanos(nextBlock - now)
            return 0
        }
        nextBlock = if (now - nextBlock > BLOCK_NS) now + BLOCK_NS else nextBlock + BLOCK_NS
        for (sample in offset until offset + count step 2) {
            val value = ToneSamples.wave[index]
            destination[sample] = value
            destination[sample + 1] = value
            index = (index + 1) % ToneSamples.wave.size
        }
        return count
    }

    override fun close() = Unit

    private companion object { const val BLOCK_NS = 10_000_000L }
}

internal object ToneSamples {
    // 1200 frames is exactly 11 periods at 440 Hz and 48 kHz.
    val wave = FloatArray(1200) { (0.24 * sin(2 * PI * 440 * it / SAMPLE_RATE)).toFloat() }
}
