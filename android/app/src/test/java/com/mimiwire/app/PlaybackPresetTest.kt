package com.mimiwire.app

import com.mimiwire.app.audio.ReceiverBuffer
import com.mimiwire.app.audio.ReceiverBufferUpdates
import com.mimiwire.app.audio.StreamAudioConfig
import com.mimiwire.app.crypto.LinkFraming
import com.mimiwire.app.net.PlaybackPresets
import com.mimiwire.app.service.AudioPresetId
import com.mimiwire.app.service.UiPreferenceStore
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import org.junit.Assert.*
import org.junit.Test

class PlaybackPresetTest {
    private val store = UiPreferenceStore(MemoryPreferences(), 36)
    private val peer = StreamAudioConfig.DEFAULT
    private val hiFi = AudioPresetId.HIGH_FIDELITY.config(LinkFraming.UDP, false)
    private fun session() = PlaybackPresets(LinkFraming.UDP, false, store::readPreset)

    @Test fun savedPresetOnlySetsLocalBufferAndDoesNotProposeOnStartOrReconnect() {
        store.writePreset(AudioPresetId.HIGH_FIDELITY)
        val presets = session()
        assertEquals(20, hiFi.frameMs)
        assertEquals(ReceiverBuffer(60, 20, 160, true), presets.buffer())
        for (id in listOf(2, 4)) assertNull(presets.opened(id, peer))
        presets.select({ false }) { _, _, _ -> fail("inactive stream") }
        val fresh = session()
        for (id in listOf(2, 4)) assertNull(fresh.opened(id, peer))
        assertEquals(AudioPresetId.HIGH_FIDELITY, store.readPreset())
    }

    @Test fun connectedSelectionUpdatesActivePlaybackAndIsConsumedOncePerUnopenedStream() {
        val presets = session()
        assertNull(presets.opened(2, peer))
        val changes = mutableListOf<Triple<Int, StreamAudioConfig, ReceiverBuffer>>()
        store.writePreset(AudioPresetId.HIGH_FIDELITY)
        presets.select({ it == 2 }) { id, config, buffer -> changes.add(Triple(id, config, buffer)) }
        assertEquals(listOf(Triple(2, hiFi, ReceiverBuffer(60, 20, 160, true))), changes)
        assertNull(presets.opened(2, peer))
        assertEquals(hiFi, presets.opened(4, peer))
        assertNull(presets.opened(4, peer))
        presets.select({ false }) { _, _, _ -> fail() }
        assertNull(presets.opened(4, hiFi))
        assertNull(presets.opened(4, peer))
        assertEquals(hiFi, presets.opened(2, peer))
        assertEquals(AudioPresetId.HIGH_FIDELITY, store.readPreset())
    }

    @Test fun localBuffersFollowPresetAndTransportWithoutChangingTheSelectedCodec() {
        val presets = session()
        assertEquals(ReceiverBuffer(40, 20, 120, true), presets.buffer())
        val bt = PlaybackPresets(LinkFraming.STREAM, true, store::readPreset)
        for ((id, expected) in mapOf(
            AudioPresetId.LOW_LATENCY to ReceiverBuffer(20, 20, 60, true),
            AudioPresetId.BALANCED to ReceiverBuffer(40, 20, 120, true),
            AudioPresetId.PCM to ReceiverBuffer(30, 20, 80, true),
            AudioPresetId.HIGH_FIDELITY to ReceiverBuffer(60, 20, 160, true),
            AudioPresetId.BLUETOOTH to ReceiverBuffer(140, 100, 240, true),
        )) {
            store.writePreset(id)
            assertEquals(expected, presets.buffer())
            assertEquals(ReceiverBuffer(140, 100, 240, true), bt.buffer())
            assertEquals(id, store.readPreset())
        }
        assertEquals(ReceiverBuffer(300, 300, 300, false),
            ReceiverBuffer(300, 400, 10, false).forTransport(true))
        assertEquals(ReceiverBuffer(30, 30, 30, false),
            ReceiverBuffer(30, 40, 10, false).forTransport(false))
    }

    @Test fun onlyTheDspConsumerAppliesTheLatestBufferChange() {
        val initial = ReceiverBuffer(40, 20, 120, true)
        val fixed = ReceiverBuffer(55, 55, 100, false)
        val calls = mutableListOf<Pair<Thread, ReceiverBuffer>>()
        val updates = ReceiverBufferUpdates(initial) { calls.add(Thread.currentThread() to it) }
        val dsp = Executors.newSingleThreadExecutor()
        try {
            fun tick() = dsp.submit<Thread> { updates.applyPending(); Thread.currentThread() }.get(2, TimeUnit.SECONDS)
            val owner = tick()
            assertNotSame(Thread.currentThread(), owner)
            updates.request(initial.copy(targetBufMs = 45))
            updates.request(fixed)
            assertTrue(calls.isEmpty())
            tick()
            updates.request(fixed)
            tick()
            assertEquals(listOf(owner to fixed), calls)
            updates.request(initial)
            tick()
            assertEquals(listOf(owner to fixed, owner to initial), calls)
        } finally {
            dsp.shutdownNow()
        }
    }
}
