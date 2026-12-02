package com.mimiwire.app

import com.mimiwire.app.audio.StreamAudioConfig
import com.mimiwire.app.crypto.LinkFraming
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class BluetoothAudioConfigTest {
    @Test fun bluetoothDefaultsToOpusAudioWithTwentyMillisecondFramesAndNoRedundancy() {
        val config = StreamAudioConfig.BLUETOOTH_DEFAULT
        assertEquals(StreamAudioConfig("opus", "audio", 20, 112, 0), config)
        assertTrue(config.supportedOn(LinkFraming.STREAM, bluetooth = true))
    }

    @Test fun bluetoothRejectsPcmAndRedundancy() {
        val config = StreamAudioConfig.BLUETOOTH_DEFAULT
        assertFalse(config.copy(codec = "pcm16", frameMs = 5).supportedOn(LinkFraming.STREAM, bluetooth = true))
        for (depth in 1..2) {
            assertFalse(config.copy(redDepth = depth).supportedOn(LinkFraming.STREAM, bluetooth = true))
        }
    }
}
