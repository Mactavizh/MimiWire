package com.mimiwire.app

import com.mimiwire.app.audio.readRootSubmixPcm
import com.mimiwire.app.audio.validateRootSubmixHeader
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.EOFException
import java.io.IOException

class RootSubmixAudioSourceTest {
    private val header = byteArrayOf(0x4d, 0x57, 0x52, 0x53, 1, 0, 0, 0, 0x80.toByte(), 0xbb.toByte(), 0, 0)

    @Test fun headerAndFragmentedPcmDecodeAsExactLittleEndianStereoSamples() {
        val pcm = byteArrayOf(0, 0x80.toByte(), -1, 0x7f, 1, 0, -1, -1, 42)
        val input = object : ByteArrayInputStream(header + pcm) {
            override fun read(buffer: ByteArray, offset: Int, length: Int): Int =
                super.read(buffer, offset, minOf(length, 1))
        }
        validateRootSubmixHeader(input)
        val floats = FloatArray(6) { Float.NaN }
        assertEquals(4, readRootSubmixPcm(input, ByteArray(4), floats, 2, 4))
        assertArrayEquals(floatArrayOf(Float.NaN, Float.NaN, -1f, 32767f / 32768f, 1f / 32768f, -1f / 32768f),
            floats, 0f)
        assertEquals(42, input.read())
    }

    @Test fun headerRejectsBadMagicVersionAndSampleRate() {
        for (byteIndex in listOf(0, 4, 9)) {
            val invalid = header.copyOf().apply { this[byteIndex] = 0 }
            assertThrows(IOException::class.java) { validateRootSubmixHeader(ByteArrayInputStream(invalid)) }
        }
        assertThrows(EOFException::class.java) { validateRootSubmixHeader(ByteArrayInputStream(header.copyOf(11))) }
    }

    @Test fun pcmRejectsIncompleteStereoFrame() {
        assertThrows(EOFException::class.java) {
            readRootSubmixPcm(ByteArrayInputStream(byteArrayOf(0, 1, 2)), ByteArray(4), FloatArray(2), 0, 2)
        }
    }
}
