package com.mimiwire.app.audio

import java.util.concurrent.locks.LockSupport
import kotlin.math.PI
import kotlin.math.sin

internal class SyntheticToneAudioSource : IAudioSource {
    private var index = 0
    private var nextBlock = 0L

    override fun open() { nextBlock = System.nanoTime() }

    override fun read(destination: FloatArray, offset: Int, count: Int): Int {
        val now = System.nanoTime()
        if (now < nextBlock) {
            LockSupport.parkNanos(nextBlock - now)
            return 0
        }
        val duration = (count / 2) * 1_000_000_000L / SAMPLE_RATE
        nextBlock = if (now - nextBlock > duration) now + duration else nextBlock + duration
        for (sample in offset until offset + count step 2) {
            val value = ToneSamples.wave[index]
            destination[sample] = value
            destination[sample + 1] = value
            index = (index + 1) % ToneSamples.wave.size
        }
        return count
    }

    override fun close() = Unit

}

internal object ToneSamples {
    // 1200 frames is exactly 11 periods at 440 Hz and 48 kHz.
    val wave = FloatArray(1200) { (0.24 * sin(2 * PI * 440 * it / SAMPLE_RATE)).toFloat() }
}
