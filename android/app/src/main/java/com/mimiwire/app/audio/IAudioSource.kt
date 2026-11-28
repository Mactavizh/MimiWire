package com.mimiwire.app.audio

/** A capture worker owns open/read/close. Samples are interleaved 48 kHz stereo float PCM. */
internal interface IAudioSource : AutoCloseable {
    fun open()
    /** Returns the number of samples copied, or zero if audio is not yet available. */
    fun read(destination: FloatArray, offset: Int, count: Int): Int
}

internal const val SAMPLE_RATE = 48_000
internal const val BLOCK_FRAMES = 480
internal const val BLOCK_SAMPLES = BLOCK_FRAMES * 2
