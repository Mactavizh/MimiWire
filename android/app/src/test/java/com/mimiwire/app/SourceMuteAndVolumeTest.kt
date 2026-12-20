package com.mimiwire.app

import com.mimiwire.app.audio.softClip
import com.mimiwire.app.net.PlaybackArbitration
import com.mimiwire.app.net.PlaybackReleases
import com.mimiwire.app.service.CaptureIntents
import com.mimiwire.app.service.CaptureMode
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.RootStatus
import com.mimiwire.app.service.SourceMuteCoordinator
import com.mimiwire.app.service.VolumeBackend
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SourceMuteAndVolumeTest {
    @Test
    fun rootStartAndSettingChangesNeverMuteMusicAndReleaseStandardMute() {
        val volume = FakeVolumeBackend()
        val mute = SourceMuteCoordinator(volume)
        fun apply(mode: CaptureMode, enabled: Boolean) = mute.applyForCapture(mode, enabled, playbackActive = false)

        apply(CaptureMode.RootSubmix, true)
        apply(CaptureMode.RootSubmix, false)
        apply(CaptureMode.RootSubmix, true)
        assertFalse(volume.events.contains("mute"))
        assertFalse(volume.streamMuted)

        apply(CaptureMode.Media, true)
        assertTrue(volume.streamMuted)
        apply(CaptureMode.RootSubmix, true)
        assertFalse(volume.streamMuted)
        assertEquals(listOf("mute", "unmute"), volume.events.filter { it == "mute" || it == "unmute" })

        apply(CaptureMode.Media, true)
        assertTrue(volume.streamMuted)
    }

    @Test
    fun pcStopWhileRootIsPausedCancelsConsentAndNeverRestartsCaptureOrMute() {
        var now = 1_000L
        val playback = PlaybackArbitration<String>(7) { now }
        val intents = CaptureIntents()
        val releases = PlaybackReleases { now }
        val volume = FakeVolumeBackend()
        val mute = SourceMuteCoordinator(volume)
        var captureStarts = 0
        var capturing = false
        fun startRoot() {
            captureStarts++
            capturing = true
            mute.applyForCapture(CaptureMode.RootSubmix, wantMute = true, playbackActive = false)
        }
        fun checkRecovery() {
            if (intents.rootRecoverySession(playback.captureSession, true, RootStatus.GRANTED) != null &&
                playback.recoveryDue(active = false, releases.snapshot())) startRoot()
        }

        val oldSession = playback.captureSession
        intents.start(oldSession)
        startRoot()
        assertFalse(volume.streamMuted)
        playback.enqueue(2, "S2")
        capturing = false
        mute.apply(wantMute = false, playbackActive = true)
        playback.rootRecoveryArmed = true
        intents.armRootRecovery()
        val request = checkNotNull(intents.requestConsent())
        assertEquals(listOf(2 to "S2"), playback.takePending(oldSession.generation, rootCaptureActive = false))
        playback.update(active = true)

        releases.begin()
        playback.update(active = false)
        playback.stopS1()
        assertEquals(oldSession, intents.stopForPeer(playback.captureSession))
        playback.stopS1()
        val session = playback.captureSession
        assertNull(intents.stopForPeer(session)) // Idempotent S1 stop.
        assertNull(intents.accept(request.requestId, session))
        now += 500
        releases.complete()
        now += 3_001
        assertFalse(playback.rootRecoveryArmed)
        assertFalse(playback.recoveryDue(active = false, releases.snapshot()))
        checkRecovery()

        assertEquals(1, captureStarts)
        assertFalse(capturing)
        assertFalse(mute.isMuted)
        assertFalse(volume.streamMuted)
        assertEquals(0, volume.events.count { it == "mute" })
        assertNull(intents.current)
        assertNull(intents.request)
        assertNull(intents.rootRecoverySession(session, true, RootStatus.GRANTED))
        assertNull(intents.rootRecoverySession(oldSession, true, RootStatus.GRANTED))
        val fresh = intents.start(session)
        assertNull(intents.stopForPeer(session))
        assertEquals(fresh, intents.current)
    }

    @Test
    fun softClipPreservesSamplesThroughTheKneeBitForBit() {
        for (sample in listOf(-0.85f, -0.5f, -0f, 0f, Float.MIN_VALUE, 0.5f, 0.85f)) {
            assertEquals(sample.toRawBits(), softClip(sample).toRawBits())
        }
        assertEquals(0.851f, softClip(0.851f), 0.000001f)
    }

    @Test
    fun softClipCompressesMonotonicallyAndRejectsNonFiniteInputs() {
        val samples = listOf(0.85f, 0.9f, 1.2f, 2f, 3f, Float.MAX_VALUE)
        val outputs = samples.map(::softClip)
        assertTrue(outputs.zipWithNext().all { (lower, upper) -> lower <= upper })
        assertTrue(outputs.all { it in 0.85f..1f })
        assertTrue(softClip(1.2f) < softClip(2f))
        assertEquals(-softClip(3f), softClip(-3f), 0f)
        for (sample in listOf(Float.NaN, Float.POSITIVE_INFINITY, Float.NEGATIVE_INFINITY)) {
            assertEquals(0f.toRawBits(), softClip(sample).toRawBits())
        }
    }

    @Test
    fun unidirectionalMutePersistsPendingUnmuteAndPreservesPerDeviceIndices() {
        val backend = FakeVolumeBackend()
        val coordinator = SourceMuteCoordinator(backend)

        coordinator.apply(wantMute = true, playbackActive = false)
        assertTrue(coordinator.isMuted)
        assertTrue(backend.streamMuted)
        assertEquals(4, backend.musicByRoute["speaker"])
        assertTrue(backend.pendingUnmute)
        assertTrue(backend.events.indexOf("save") < backend.events.indexOf("mute"))

        backend.events.clear()
        coordinator.apply(wantMute = false, playbackActive = false)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.streamMuted)
        assertEquals(4, backend.musicByRoute["speaker"])
        assertFalse(backend.pendingUnmute)
        assertNull(coordinator.lastHint)
        assertEquals(listOf("isolate:false", "unmute", "clear"), backend.events)
    }

    @Test
    fun routeSwitchToSilentHeadsetDoesNotUnmuteHeadsetOrLoseSpeakerVolume() {
        val backend = FakeVolumeBackend()
        backend.musicByRoute["speaker"] = 6
        backend.musicByRoute["bt_headset"] = 0 // user had headset volume at 0
        val coordinator = SourceMuteCoordinator(backend)

        coordinator.apply(wantMute = true, playbackActive = false)
        assertTrue(backend.streamMuted)
        assertEquals(6, backend.musicByRoute["speaker"])

        // Switch to silent headset before unmuting: ADJUST_UNMUTE clears stream mute flag only,
        // keeping headset at 0 AND speaker at 6!
        backend.activeRoute = "bt_headset"
        coordinator.apply(wantMute = false, playbackActive = false)
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
        assertEquals(0, backend.musicByRoute["bt_headset"])
        assertEquals(6, backend.musicByRoute["speaker"])
    }

    @Test
    fun bidirectionalMuteEnablesIsolationBeforeMuteAndDisablesItOnRestore() {
        val backend = FakeVolumeBackend()
        val coordinator = SourceMuteCoordinator(backend)

        coordinator.apply(wantMute = true, playbackActive = true)
        assertTrue(coordinator.isMuted)
        assertTrue(backend.isolated)
        assertTrue(backend.streamMuted)
        assertEquals(5, backend.getIsolatedVolume())
        assertNull(coordinator.lastHint)
        assertTrue(backend.events.indexOf("isolate:true") < backend.events.indexOf("mute"))

        backend.events.clear()
        coordinator.apply(wantMute = false, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.isolated)
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
    }

    @Test
    fun playbackTransitionsToggleIsolationWhileKeepingMusicMuted() {
        val backend = FakeVolumeBackend()
        val coordinator = SourceMuteCoordinator(backend)
        coordinator.apply(wantMute = true, playbackActive = false)

        backend.events.clear()
        coordinator.apply(wantMute = true, playbackActive = true)
        assertTrue(coordinator.isMuted)
        assertTrue(backend.streamMuted)
        assertTrue(backend.isolated)
        assertEquals(listOf("isolate:true"), backend.events)

        backend.events.clear()
        coordinator.apply(wantMute = true, playbackActive = false)
        assertTrue(coordinator.isMuted)
        assertTrue(backend.streamMuted)
        assertFalse(backend.isolated)
        assertTrue(backend.pendingUnmute)
        assertEquals(listOf("isolate:false"), backend.events)
    }

    @Test
    fun oemAliasDetectedBothImmediatelyAndWhenPlaybackStartsLater() {
        val backend = FakeVolumeBackend().apply { aliasesMusic = true }
        val coordinator = SourceMuteCoordinator(backend)

        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.isolated)
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
        assertTrue(coordinator.lastHint.orEmpty().contains("媒体音量联动"))

        // Start muted unidirectionally, then start playback later -> rolls back!
        coordinator.apply(wantMute = true, playbackActive = false)
        assertTrue(coordinator.isMuted)
        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.isolated)
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
        assertTrue(coordinator.lastHint.orEmpty().contains("媒体音量联动"))
    }

    @Test
    fun failedIsolationSwapAbortsMuteAndRollsBackActiveMute() {
        val backend = FakeVolumeBackend().apply { failIsolation = true }
        val coordinator = SourceMuteCoordinator(backend)

        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
        assertTrue(coordinator.lastHint.orEmpty().contains("无法切换独立播放通道"))

        coordinator.apply(wantMute = true, playbackActive = false)
        assertTrue(coordinator.isMuted)
        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
    }

    @Test
    fun unsupportedIsolationRefusesNewMuteAndRestoresExistingMute() {
        val backend = FakeVolumeBackend().apply { supportsIsolation = false }
        val coordinator = SourceMuteCoordinator(backend)

        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.streamMuted)
        assertNotNull(coordinator.lastHint)

        coordinator.apply(wantMute = true, playbackActive = false)
        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
    }

    @Test
    fun android17SilentDropAndThrowModeHandledOnMuteAndRestore() {
        val backend = FakeVolumeBackend().apply { ignoreWrites = true }
        val coordinator = SourceMuteCoordinator(backend)

        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.isolated)
        assertFalse(backend.pendingUnmute)
        assertTrue(coordinator.lastHint.orEmpty().contains("Android 17"))

        backend.ignoreWrites = false
        backend.throwIllegalState = true
        coordinator.apply(wantMute = true, playbackActive = false)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.pendingUnmute)
        assertTrue(coordinator.lastHint.orEmpty().contains("Android 17"))

        backend.throwIllegalState = false
        coordinator.apply(wantMute = true, playbackActive = false)
        assertTrue(coordinator.isMuted)

        backend.throwIllegalState = true
        coordinator.apply(wantMute = false, playbackActive = false)
        assertFalse(coordinator.isMuted)
        assertTrue(backend.streamMuted)
        assertTrue(backend.pendingUnmute)

        coordinator.reconcilePending()
        assertTrue(backend.pendingUnmute)

        backend.throwIllegalState = false
        coordinator.reconcilePending()
        assertTrue(backend.streamMuted)
        assertTrue(coordinator.confirmRestorePendingUnmute())
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
        assertNull(coordinator.lastHint)
    }

    @Test
    fun alreadyMutedOrZeroVolumeStreamIsNotOwned() {
        val backend = FakeVolumeBackend().apply { music = 0 }
        val coordinator = SourceMuteCoordinator(backend)
        coordinator.apply(wantMute = true, playbackActive = false)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.pendingUnmute)

        val mutedBackend = FakeVolumeBackend().apply { streamMuted = true }
        val mutedCoordinator = SourceMuteCoordinator(mutedBackend)
        mutedCoordinator.apply(wantMute = true, playbackActive = false)
        assertFalse(mutedCoordinator.isMuted)
        assertFalse(mutedBackend.pendingUnmute)
        mutedCoordinator.apply(wantMute = false, playbackActive = false)
        assertTrue(mutedBackend.streamMuted)
    }

    @Test
    fun failedClearGatesSubsequentMuteUntilCleanupSucceeds() {
        val backend = FakeVolumeBackend()
        val coordinator = SourceMuteCoordinator(backend)
        coordinator.apply(wantMute = true, playbackActive = false)

        backend.failClear = true
        coordinator.apply(wantMute = false, playbackActive = false)
        assertFalse(backend.streamMuted)
        assertTrue(backend.pendingUnmute)

        coordinator.apply(wantMute = true, playbackActive = false)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.streamMuted)
        assertTrue(coordinator.lastHint.orEmpty().contains("清理完成"))

        backend.failClear = false
        coordinator.reconcilePending()
        assertFalse(backend.pendingUnmute)
    }

    @Test
    fun securityExceptionHandledCleanlyOnMuteAndRestore() {
        val backend = FakeVolumeBackend().apply { denyWrites = true }
        val coordinator = SourceMuteCoordinator(backend)

        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(coordinator.isMuted)
        assertFalse(backend.isolated)
        assertFalse(backend.pendingUnmute)
        assertEquals("Android 未允许调整媒体音量", coordinator.lastHint)

        backend.denyWrites = false
        coordinator.apply(wantMute = true, playbackActive = false)
        backend.denyWrites = true
        coordinator.apply(wantMute = false, playbackActive = false)
        assertTrue(backend.streamMuted)
        assertTrue(backend.pendingUnmute)

        backend.denyWrites = false
        coordinator.reconcilePending()
        assertTrue(backend.streamMuted)
        assertTrue(coordinator.confirmRestorePendingUnmute())
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
    }

    @Test
    fun upgradeFromLegacyPendingVolumeRequiresExplicitConfirmationEvenOnSilentHeadset() {
        val backend = FakeVolumeBackend().apply {
            musicByRoute["speaker"] = 0
            musicByRoute["bt_headset"] = 0 // user silenced headset before upgrade
            activeRoute = "bt_headset"
            legacyPending = 5
        }
        val coordinator = SourceMuteCoordinator(backend)

        // Automatic reconcile must NEVER write speaker's saved 5 onto a silent headset!
        coordinator.reconcilePending()
        assertEquals(0, backend.musicByRoute["bt_headset"])
        assertEquals(0, backend.musicByRoute["speaker"])
        assertEquals(5, backend.legacyPending)
        assertTrue(coordinator.hasLegacyPending)
        assertTrue(coordinator.lastHint.orEmpty().contains("原音量 5"))

        // New mutes stay gated while unresolved legacy record exists.
        coordinator.apply(wantMute = true, playbackActive = false)
        assertFalse(coordinator.isMuted)
        assertEquals(5, backend.legacyPending)

        // Denied write on explicit restore preserves legacy record until retry succeeds.
        backend.activeRoute = "speaker"
        backend.throwIllegalState = true
        assertFalse(coordinator.confirmRestoreLegacyPending())
        assertEquals(0, backend.musicByRoute["speaker"])
        assertEquals(5, backend.legacyPending)

        // User confirms on speaker with write allowed -> restores speaker to 5 and clears legacy record!
        backend.throwIllegalState = false
        assertTrue(coordinator.confirmRestoreLegacyPending())
        assertEquals(5, backend.musicByRoute["speaker"])
        assertEquals(-1, backend.legacyPending)
        assertFalse(coordinator.hasLegacyPending)
        assertNull(coordinator.lastHint)

        // Explicit dismissal clears legacy record without altering volume.
        backend.legacyPending = 5
        backend.activeRoute = "bt_headset"
        backend.musicByRoute["bt_headset"] = 9
        coordinator.reconcilePending()
        assertTrue(coordinator.hasLegacyPending)
        assertTrue(coordinator.dismissLegacyPending())
        assertEquals(9, backend.musicByRoute["bt_headset"])
        assertEquals(-1, backend.legacyPending)
        assertFalse(coordinator.hasLegacyPending)
    }

    @Test
    fun ordinaryIsolationHintCannotOverwriteFailedRestoreOrLegacyRecord() {
        val backend = FakeVolumeBackend()
        val muted = SourceMuteCoordinator(backend)
        muted.apply(wantMute = true, playbackActive = false)
        assertTrue(muted.sourceMuteActive)

        backend.aliasesMusic = true
        backend.denyWrites = true
        backend.legacyPending = 5
        muted.apply(wantMute = true, playbackActive = true)
        val afterRollback = muted.dashboard(Dashboard())
        assertFalse(afterRollback.sourceMuteActive)
        assertTrue(afterRollback.sourceMuteRestorePending)
        assertFalse(afterRollback.sourceMuteCleanupPending)
        assertTrue(afterRollback.sourceMuteInfoHint.orEmpty().contains("联动"))
        assertTrue(afterRollback.hasLegacyVolumeRecord)
        assertEquals(5, afterRollback.legacyRestoreVolume)

        val restoredDashboard = SourceMuteCoordinator(backend).dashboard(Dashboard())
        assertTrue(restoredDashboard.sourceMuteRestorePending)
        assertEquals(5, restoredDashboard.legacyRestoreVolume)
        assertFalse(muted.confirmRestoreLegacyPending())
        val failedLegacy = muted.dashboard(Dashboard())
        assertNotNull(failedLegacy.legacyActionError)
        assertTrue(failedLegacy.hasLegacyVolumeRecord)
        assertTrue(failedLegacy.sourceMuteRestorePending)
    }

    @Test
    fun failedCleanupStaysSeparateAfterRecreateAndDoesNotUnmuteLaterUserMute() {
        val backend = FakeVolumeBackend()
        val coordinator = SourceMuteCoordinator(backend)
        coordinator.apply(wantMute = true, playbackActive = false)
        backend.failClear = true
        coordinator.apply(wantMute = false, playbackActive = false)
        assertFalse(backend.streamMuted)
        assertFalse(coordinator.sourceMuteRestorePending)
        assertTrue(coordinator.sourceMuteCleanupPending)
        backend.streamMuted = true
        val recreated = SourceMuteCoordinator(backend)
        assertFalse(recreated.sourceMuteRestorePending)
        assertTrue(recreated.sourceMuteCleanupPending)
        backend.failClear = false
        recreated.reconcilePending()
        assertTrue(backend.streamMuted)
        assertFalse(recreated.sourceMuteCleanupPending)
    }

    @Test
    fun zeroIsolatedVolumeDoesNotTakeSourceMuteOwnership() {
        val backend = FakeVolumeBackend().apply { assistantVolume = 0 }
        val coordinator = SourceMuteCoordinator(backend)
        coordinator.apply(wantMute = true, playbackActive = true)
        assertFalse(backend.streamMuted)
        assertFalse(coordinator.sourceMuteActive)
        assertFalse(coordinator.sourceMuteRestorePending)
        assertTrue(coordinator.sourceMuteInfoHint.orEmpty().contains("音量为 0"))
    }

    @Test
    fun legacyZeroVolumeIsKeptForAnExplicitLegacyAction() {
        val backend = FakeVolumeBackend().apply { legacyPending = 0 }
        val coordinator = SourceMuteCoordinator(backend)
        coordinator.reconcilePending()
        assertTrue(coordinator.hasLegacyPending)
        assertEquals(0, coordinator.legacyRestoreVolume)
        assertTrue(coordinator.confirmRestoreLegacyPending())
        assertEquals(0, backend.music)
        assertFalse(coordinator.hasLegacyPending)
    }

    @Test fun crashRecoveryNeverTakesOwnershipOrUnmutesAManualRemute() {
        for (operation in listOf("reconcile", "stop", "start", "root")) {
            val backend = FakeVolumeBackend()
            SourceMuteCoordinator(backend).apply(true, false)
            backend.streamMuted = false
            backend.streamMuted = true
            backend.events.clear()
            val recovered = SourceMuteCoordinator(backend)
            when (operation) {
                "reconcile" -> recovered.reconcilePending()
                "stop" -> recovered.apply(false, false)
                "start" -> recovered.apply(true, true)
                "root" -> recovered.applyForCapture(CaptureMode.RootSubmix, true, false)
            }
            assertFalse(operation, "unmute" in backend.events || "mute" in backend.events)
            assertTrue(backend.streamMuted && backend.pendingUnmute)
            assertFalse(recovered.isMuted)
            val state = recovered.dashboard(Dashboard())
            assertTrue(state.sourceMuteRestorePending)
            assertTrue(state.sourceMuteHint.orEmpty().contains("确认"))
        }
    }

    @Test fun explicitRestoreClearsOnlyRecoveredMuteAndIgnoresStaleActions() {
        val backend = FakeVolumeBackend().apply { streamMuted = true; pendingUnmute = true }
        val recovered = SourceMuteCoordinator(backend)
        assertTrue(recovered.confirmRestorePendingUnmute())
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
        assertNull(recovered.lastHint)
        recovered.apply(true, false)
        recovered.dismissPendingUnmute()
        recovered.confirmRestorePendingUnmute()
        assertTrue(backend.streamMuted && backend.pendingUnmute && recovered.isMuted)
        recovered.apply(false, false)
        assertFalse(backend.streamMuted)
        assertFalse(backend.pendingUnmute)
        assertEquals(2, backend.events.count { it == "unmute" })
    }

    @Test fun explicitDismissKeepsManualMuteEvenIfCleanupMustRetry() {
        for (fail in listOf(false, true)) {
            val backend = FakeVolumeBackend().apply { streamMuted = true; pendingUnmute = true; failClear = fail }
            val recovered = SourceMuteCoordinator(backend)
            assertEquals(!fail, recovered.dismissPendingUnmute())
            assertEquals(fail, backend.pendingUnmute)
            assertFalse(recovered.sourceMuteRestorePending)
            backend.failClear = false
            SourceMuteCoordinator(backend).reconcilePending()
            assertTrue(backend.streamMuted)
            assertFalse(backend.pendingUnmute)
            assertFalse("unmute" in backend.events)
        }
    }

    @Test fun staleUnmuteRecordIsClearedQuietly() {
        val backend = FakeVolumeBackend().apply { pendingUnmute = true }
        val recovered = SourceMuteCoordinator(backend)
        recovered.reconcilePending()
        assertEquals(listOf("clear"), backend.events)
        assertFalse(backend.pendingUnmute)
        assertNull(recovered.lastHint)
        backend.streamMuted = true
        recovered.confirmRestorePendingUnmute()
        assertTrue(backend.streamMuted)
    }

    private class FakeVolumeBackend : VolumeBackend {
        val events = mutableListOf<String>()
        val musicByRoute = mutableMapOf("speaker" to 4)
        var activeRoute = "speaker"
        var music: Int
            get() = musicByRoute.getOrDefault(activeRoute, 4)
            set(value) { musicByRoute[activeRoute] = value }
        var streamMuted = false
        var pendingUnmute = false
        private var cleanupOnly = false
        var legacyPending = -1
        var isolated = false
        var assistantVolume = 5
        var supportsIsolation = true
        var failIsolation = false
        var aliasesMusic = false
        var ignoreWrites = false
        var denyWrites = false
        var throwIllegalState = false
        var failClear = false

        override fun getMusicVolume(): Int = music
        override fun isMusicMuted(): Boolean = streamMuted
        override fun muteMusic() {
            events.add("mute")
            if (denyWrites) throw SecurityException()
            if (throwIllegalState) throw IllegalStateException("HardeningEnforcer")
            if (!ignoreWrites) streamMuted = true
        }
        override fun unmuteMusic() {
            events.add("unmute")
            if (denyWrites) throw SecurityException()
            if (throwIllegalState) throw IllegalStateException("HardeningEnforcer")
            if (!ignoreWrites) streamMuted = false
        }
        override fun restoreLegacyMusicVolume(index: Int) {
            events.add("legacy_set:$index")
            if (denyWrites) throw SecurityException()
            if (throwIllegalState) throw IllegalStateException("HardeningEnforcer")
            if (!ignoreWrites) {
                music = index
                streamMuted = false
            }
        }
        override fun supportsIsolation(): Boolean = supportsIsolation
        override fun getIsolatedVolume(): Int = if (aliasesMusic && streamMuted) 0 else assistantVolume
        override fun isIsolatedMuted(): Boolean = aliasesMusic && streamMuted
        override fun setPlaybackIsolation(isolated: Boolean): Boolean {
            events.add("isolate:$isolated")
            if (isolated && failIsolation) return false
            this.isolated = isolated
            return true
        }
        override fun savePendingUnmute() {
            events.add("save")
            pendingUnmute = true
            cleanupOnly = false
        }
        override fun clearPendingUnmute(): Boolean {
            events.add("clear")
            if (failClear) return false
            pendingUnmute = false
            cleanupOnly = false
            return true
        }
        override fun hasPendingUnmute(): Boolean = pendingUnmute
        override fun isUnmuteCleanupOnly(): Boolean = cleanupOnly
        override fun markUnmuteCleanupOnly() { cleanupOnly = true }
        override fun getLegacyPendingVolume(): Int = legacyPending
        override fun clearLegacyPendingVolume(): Boolean {
            if (failClear) return false
            legacyPending = -1
            return true
        }
    }
}
