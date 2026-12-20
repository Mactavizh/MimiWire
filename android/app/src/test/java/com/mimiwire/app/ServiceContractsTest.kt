package com.mimiwire.app

import android.content.SharedPreferences
import com.mimiwire.app.crypto.LinkFraming
import com.mimiwire.app.crypto.SasAuthorization
import com.mimiwire.app.crypto.SasChallenge
import com.mimiwire.app.net.PlaybackArbitration
import com.mimiwire.app.net.PlaybackReleases
import com.mimiwire.app.service.AudioPresetId
import com.mimiwire.app.service.CaptureIntents
import com.mimiwire.app.service.CaptureSession
import com.mimiwire.app.service.Commands
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.MicBlockReason
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.service.RootStatus
import com.mimiwire.app.service.SeedPalette
import com.mimiwire.app.service.ThemeMode
import com.mimiwire.app.service.UiPreferenceStore
import com.mimiwire.app.service.CardCornerStyle
import com.mimiwire.app.service.UiPreferences
import com.mimiwire.app.service.defaultUseDynamicColor
import com.mimiwire.app.service.recheckPreferredRootOnStartup
import java.util.concurrent.Callable
import java.util.concurrent.Executors
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ServiceContractsTest {
    @Test fun micEndpointLostFromPeerPublishesComputerSetupNotice() {
        val dashboard = Dashboard()
        assertNull(dashboard.withMicStopped("endpoint_lost", peerStopped = false).micPeerNotice)
        assertNull(dashboard.withMicStopped("user_stop", peerStopped = true).micPeerNotice)
        val stopped = dashboard.withMicStopped("endpoint_lost", peerStopped = true)
        assertEquals("电脑端未选择虚拟声卡或设备不可用，请先在电脑端设置", stopped.micPeerNotice)
        assertEquals(stopped.micPeerNotice, stopped.withMicStopped("user_stop", peerStopped = false).micPeerNotice)
    }

    @Test fun listenerActionsDoNotOpenOrRefreshSasAndOnlyOneHandshakeConsumesIt() {
        var now = 2_000L
        val sas = SasAuthorization { now }
        fun listen(action: String) {
            if (Commands.opensSasWindow(action)) sas.open()
        }
        listen(Commands.START_SERVER)
        listen(Commands.QR_LISTEN)
        assertNull(sas.expiresAtElapsedMs)
        assertFalse(sas.consume())

        listen(Commands.ALLOW_ONE_SAS)
        assertEquals(122_000L, sas.expiresAtElapsedMs)
        now += 500
        listen(Commands.START_SERVER)
        listen(Commands.QR_LISTEN)
        assertEquals(122_000L, sas.expiresAtElapsedMs)
        val workers = Executors.newFixedThreadPool(2)
        try {
            val attempts = workers.invokeAll(List(2) { Callable { sas.consume() } })
            assertEquals(1, attempts.count { it.get() })
        } finally {
            workers.shutdownNow()
        }
        assertNull(sas.expiresAtElapsedMs)

        listen(Commands.ALLOW_ONE_SAS)
        now += 120_000
        assertFalse(sas.consume())
    }

    @Test fun sasAttemptUsesItsOwnDeadlineAndLocalDecision() {
        var now = 12_000L
        val sas = SasAuthorization { now }
        sas.open()
        now += 119_000L
        assertTrue(sas.consume())
        val challenge = SasChallenge("123456", { now })
        val other = SasChallenge("123456", { now })
        assertNotEquals(challenge.attemptId, other.attemptId)
        assertEquals(251_000L, challenge.expiresAtElapsedMs)
        now += 119_999L
        challenge.resolve(true)
        assertTrue(challenge.locallyConfirmed)
        assertTrue(challenge.await(1))
        assertFalse(other.locallyConfirmed)
        now++
        assertFalse(challenge.await(1))
        other.resolve(true)
        assertFalse(other.locallyConfirmed)
    }

    @Test fun pendingPlaybackWaitsForRootAndIsRecheckedPerStreamAndSession() {
        val arb = PlaybackArbitration<String>(7) { 1_000L }
        arb.enqueue(2, "old S2")
        arb.enqueue(2, "new S2")
        arb.enqueue(4, "S4")
        assertTrue(arb.takePending(7, rootCaptureActive = true).isEmpty())
        assertTrue(arb.takePending(8, rootCaptureActive = false).isEmpty())
        assertTrue(arb.cancel(4))
        assertEquals(listOf(2 to "new S2"), arb.takePending(7, rootCaptureActive = false))
        assertFalse(arb.hasPending)
        assertTrue(arb.takePending(7, rootCaptureActive = false).isEmpty())
    }

    @Test fun rootRecoveryCountsFromLastPhysicalReleaseAndRestartsAfterNewPlayback() {
        var now = 1_000L
        val arb = PlaybackArbitration<String>(7) { now }
        val releases = PlaybackReleases { now }
        arb.rootRecoveryArmed = true
        fun due(active: Boolean = false) = arb.recoveryDue(active, releases.snapshot())
        arb.enqueue(2, "S2")
        arb.enqueue(4, "S4")
        assertFalse(due())
        arb.takePending(7, rootCaptureActive = false)
        arb.update(active = true)
        releases.begin()
        assertFalse(due(active = true))
        releases.begin()
        arb.update(active = false)

        now = 4_100L
        releases.complete()
        assertFalse(due())
        now = 7_200L
        releases.complete()
        now = 10_199L
        assertFalse(due())
        now++
        assertTrue(due())

        arb.enqueue(4, "new S4")
        assertFalse(due())
        assertTrue(arb.cancel(4))
        arb.update(active = false)
        now += 2_999L
        assertFalse(due())
        now++
        assertTrue(due())
    }

    @Test fun rootRecoveryRequiresOriginalIntentRootPreferenceAndGrantedStatus() {
        val intents = CaptureIntents()
        val session = CaptureSession(7, 0)
        intents.start(session)
        intents.armRootRecovery()
        assertEquals(session, intents.rootRecoverySession(session, true, RootStatus.GRANTED))
        assertNull(intents.rootRecoverySession(session, false, RootStatus.GRANTED))
        assertNull(intents.rootRecoverySession(session, true, RootStatus.CHECKING))
        assertNull(intents.rootRecoverySession(null, true, RootStatus.GRANTED))
        assertNull(intents.rootRecoverySession(CaptureSession(8, 0), true, RootStatus.GRANTED))
        assertNull(intents.rootRecoverySession(CaptureSession(7, 1), true, RootStatus.GRANTED))
        intents.cancelRootRecovery()
        assertNull(intents.rootRecoverySession(session, true, RootStatus.GRANTED))
        intents.armRootRecovery()
        intents.clear()
        assertNull(intents.rootRecoverySession(session, true, RootStatus.GRANTED))
    }

    @Test fun oldProjectionConsentCannotStartAnotherSessionOrAnIntentAfterStop() {
        val intents = CaptureIntents()
        val first = CaptureSession(11, 0)
        val second = CaptureSession(12, 0)
        intents.start(first)
        val old = checkNotNull(intents.requestConsent())
        assertNull(intents.requestConsent())
        assertNull(intents.accept(old.requestId, null))
        assertNull(intents.accept(old.requestId, second))
        assertNull(intents.accept(old.requestId, CaptureSession(11, 1)))

        intents.clear()
        assertNull(intents.request)
        assertNull(intents.accept(old.requestId, first))
        intents.start(second)
        val current = checkNotNull(intents.requestConsent())
        assertEquals(12L, current.sessionGeneration)
        assertNotEquals(old.intent, current.intent)
        assertNull(intents.accept(old.requestId, second))
        assertEquals(current, intents.accept(current.requestId, second))
        assertNull(intents.accept(current.requestId, second))
        assertTrue(intents.canStartProjection(current))
        intents.clear()
        assertFalse(intents.canStartProjection(current))
    }

    @Test fun denyingCurrentProjectionConsentTerminatesWaitingAuthOnThatSession() {
        val intents = CaptureIntents()
        val session = CaptureSession(11, 0)
        intents.start(session)
        intents.armRootRecovery()
        val request = checkNotNull(intents.requestConsent())
        assertNull(intents.reject(request.requestId, CaptureSession(12, 0)))
        val rejection = checkNotNull(intents.reject(request.requestId, session))
        assertEquals(session, rejection.session)
        assertEquals("stopped", rejection.status.state)
        assertEquals("consent_denied", rejection.status.detail)
        assertNull(intents.current)
        assertNull(intents.request)
        assertNull(intents.rootRecoverySession(session, true, RootStatus.GRANTED))
    }

    @Test fun uiPreferencesRoundTripAndBluetoothFallbackDoesNotOverwriteSelectedPcm() {
        val prefs = MemoryPreferences()
        assertEquals(UiPreferences(), UiPreferenceStore(prefs, 30).read())
        val store = UiPreferenceStore(prefs, 31)
        assertEquals(UiPreferences(useDynamicColor = true), store.read())
        assertNull(store.readPreset())

        val chosen = UiPreferences(ThemeMode.DARK, false, SeedPalette.CORAL, false, true, MotionStyle.STANDARD)
        store.write(chosen)
        store.writePreset(AudioPresetId.PCM)
        val recreated = UiPreferenceStore(prefs, 36)
        assertEquals(chosen, recreated.read())
        val selected = checkNotNull(recreated.readPreset())
        assertEquals(AudioPresetId.PCM, selected)
        assertEquals("opus", selected.config(LinkFraming.STREAM, bluetooth = true).codec)
        assertEquals("pcm16", selected.config(LinkFraming.UDP, bluetooth = false).codec)
        assertEquals("pcm16", selected.config(LinkFraming.STREAM, bluetooth = false).codec)
        assertEquals(AudioPresetId.PCM, recreated.readPreset())
        prefs.edit().putString("theme_mode", "unknown").putString("motion_style", "unknown").apply()
        assertEquals(ThemeMode.SYSTEM, recreated.read().themeMode)
        assertEquals(MotionStyle.PLAYFUL, recreated.read().motionStyle)
        assertEquals(SeedPalette.CORAL, recreated.read().seedPalette)
    }

    @Test fun newInstallationStartsWithOnboardingIncomplete() {
        val prefs = MemoryPreferences()
        assertFalse(UiPreferenceStore(prefs, 36).read().onboardingCompleted)
        assertTrue(prefs.all.isEmpty())
    }

    @Test fun completingOrSkippingOnboardingSurvivesReopeningTheStore() {
        val prefs = MemoryPreferences()
        val store = UiPreferenceStore(prefs, 36)
        store.write(store.read().copy(onboardingCompleted = true))
        assertEquals(mapOf("onboarding_completed" to true),
            prefs.all.filterKeys { it == "onboarding_completed" })
        assertTrue(UiPreferenceStore(prefs, 36).read().onboardingCompleted)
    }

    @Test fun anyLegacySettingMarksOnboardingCompleted() {
        val prefs = MemoryPreferences()
        prefs.edit().putBoolean("asked_mic", false).apply()
        assertTrue(UiPreferenceStore(prefs, 36).read().onboardingCompleted)
        prefs.edit().remove("asked_mic").apply()
        assertTrue(UiPreferenceStore(prefs, 36).read().onboardingCompleted)
    }

    @Test fun pairedPeersMarkOnboardingCompletedWithoutLegacySettings() {
        val prefs = MemoryPreferences()
        val store = UiPreferenceStore(prefs, 36)
        assertTrue(store.read(hasPairedPeers = true).onboardingCompleted)
        assertTrue(UiPreferenceStore(prefs, 36).read().onboardingCompleted)
    }

    @Test fun rootPreferenceTriggersColdStartupCheckOnlyWhileUnknown() {
        val prefs = MemoryPreferences()
        prefs.edit().putBoolean("prefer_root_capture", true).apply()
        val dashboard = Dashboard(uiPreferences = UiPreferenceStore(prefs, 36).read())
        var checks = 0
        dashboard.recheckPreferredRootOnStartup { checks++ }
        dashboard.copy(rootStatus = RootStatus.CHECKING).recheckPreferredRootOnStartup { checks++ }
        dashboard.copy(rootStatus = RootStatus.GRANTED).recheckPreferredRootOnStartup { checks++ }
        dashboard.copy(rootStatus = RootStatus.UNAVAILABLE_OR_DENIED).recheckPreferredRootOnStartup { checks++ }
        assertEquals(1, checks)
    }

    @Test fun coldStartupDoesNotCheckRootWithoutOptIn() {
        val prefs = MemoryPreferences()
        val store = UiPreferenceStore(prefs, 36)
        Dashboard(uiPreferences = store.read()).recheckPreferredRootOnStartup {
            throw AssertionError("Root must not be checked without opt-in")
        }
        prefs.edit().putBoolean("prefer_root_capture", false).apply()
        Dashboard(uiPreferences = store.read()).recheckPreferredRootOnStartup {
            throw AssertionError("Root must not be checked when disabled")
        }
    }

    @Test fun rootCheckKeepsConsentBoundToTheOriginalCapture() {
        val captures = CaptureIntents()
        val session = CaptureSession(7, 0)
        val original = captures.start(session)
        captures.waitForRootCheck()
        assertNull(captures.requestConsent())
        assertEquals(original, captures.finishRootCheck(session))
        assertEquals(original, captures.requestConsent()?.intent)
        assertNull(captures.finishRootCheck(session))

        captures.start(session)
        captures.waitForRootCheck()
        assertNull(captures.finishRootCheck(session.copy(stopRevision = 1)))

        captures.start(session)
        captures.waitForRootCheck()
        captures.clear()
        captures.start(session)
        assertNull(captures.finishRootCheck(session))
    }

    @Test fun domesticOemsDefaultToIrisUnlessRunningAStockLikeRom() {
        for (oem in listOf("OnePlus", "Xiaomi", "vivo", "OPPO")) {
            assertFalse(oem, defaultUseDynamicColor(36, oem, "", "Retail", "release-keys"))
            assertFalse(oem, defaultUseDynamicColor(36, "", oem, "Retail", "release-keys"))
        }
        assertTrue(defaultUseDynamicColor(36, "Google", "Pixel", "", ""))
        assertTrue(defaultUseDynamicColor(36, "Motorola", "", "", ""))
        assertTrue(defaultUseDynamicColor(36, "OnePlus", "", "LineageOS", ""))
        assertTrue(defaultUseDynamicColor(36, "Xiaomi", "", "", "xiaomi/lineage_mi/"))
        assertFalse(defaultUseDynamicColor(30, "Google", "Pixel", "", ""))
    }

    @Test fun savedDynamicColorOverridesDeviceDefaultIncludingLegacyKey() {
        val prefs = MemoryPreferences()
        val onePlus = UiPreferenceStore(prefs, 36, manufacturer = "OnePlus")
        val pixel = UiPreferenceStore(prefs, 36, manufacturer = "Google")
        assertFalse(onePlus.read().useDynamicColor)
        assertTrue(pixel.read().useDynamicColor)

        prefs.edit().putBoolean("dynamic_color", true).apply()
        assertTrue(onePlus.read().useDynamicColor)
        prefs.edit().putBoolean("use_dynamic_color", false).apply()
        assertFalse(pixel.read().useDynamicColor)
        onePlus.write(onePlus.read().copy(useDynamicColor = true, hideBackgroundGuide = true))
        assertTrue(onePlus.read().useDynamicColor)
        assertTrue(pixel.read().hideBackgroundGuide)
        pixel.write(pixel.read().copy(hideBackgroundGuide = false))
        assertFalse(onePlus.read().hideBackgroundGuide)
    }

    @Test fun cardPreferencesDefaultForLegacyStoresAndRoundTripAllStyles() {
        val prefs = MemoryPreferences()
        prefs.edit().putString("theme_mode", ThemeMode.DARK.name).apply()
        val legacy = UiPreferenceStore(prefs, 30).read()
        assertEquals(ThemeMode.DARK, legacy.themeMode)
        assertEquals(true, legacy.showCardBorder)
        assertEquals(CardCornerStyle.ROUNDED, legacy.cardCornerStyle)

        val store = UiPreferenceStore(prefs, 30)
        for (style in CardCornerStyle.entries) {
            val selected = legacy.copy(showCardBorder = false, cardCornerStyle = style)
            store.write(selected)
            assertEquals(selected, UiPreferenceStore(prefs, 30).read())
        }
        prefs.edit().putString("card_corner_style", "future-style").apply()
        assertEquals(legacy.copy(showCardBorder = false), store.read())
        store.write(legacy)
        assertEquals(legacy, UiPreferenceStore(prefs, 30).read())
    }

    @Test fun micPermissionAndForegroundRestrictionAreIndependent() {
        val missing = Dashboard(micPermissionGranted = false, canRequestMicPermission = false)
        assertEquals(MicBlockReason.RECORD_AUDIO, missing.micBlockReason)
        val background = missing.copy(micPermissionGranted = true, micForegroundRequired = true)
        assertEquals(MicBlockReason.FOREGROUND_REQUIRED, background.micBlockReason)
        assertNull(background.copy(micForegroundRequired = false).micBlockReason)
    }

    @Test fun predictiveBackAlwaysCollectsEvenAfterInPageBackClearedDetail() {
        var collected = false
        var snapped = false
        var closed = false
        var restored = false
        var current: String? = null
        val events = kotlinx.coroutines.flow.flow {
            collected = true
            emit(androidx.activity.BackEventCompat(0f, 0f, 0.5f, androidx.activity.BackEventCompat.EDGE_LEFT))
        }
        kotlinx.coroutines.runBlocking {
            com.mimiwire.app.ui.collectDetailPredictiveBack(
                events = events,
                currentDetail = { current },
                initialReveal = { 1f },
                snapReveal = { snapped = true },
                onCommitClose = { closed = true },
                onCancelRestore = { restored = true },
            )
        }
        assertTrue(collected)
        assertFalse(snapped)
        assertFalse(closed)
        assertFalse(restored)

        // When detail is still open, progress updates and commits close cleanly.
        current = "ABOUT"
        val progressValues = mutableListOf<Float>()
        var committed: String? = null
        val activeEvents = kotlinx.coroutines.flow.flow {
            emit(androidx.activity.BackEventCompat(0f, 0f, 0.25f, androidx.activity.BackEventCompat.EDGE_LEFT))
            emit(androidx.activity.BackEventCompat(0f, 0f, 0.75f, androidx.activity.BackEventCompat.EDGE_LEFT))
        }
        kotlinx.coroutines.runBlocking {
            com.mimiwire.app.ui.collectDetailPredictiveBack(
                events = activeEvents,
                currentDetail = { current },
                initialReveal = { 1f },
                snapReveal = { progressValues.add(it) },
                onCommitClose = { committed = it; current = null },
                onCancelRestore = { restored = true },
            )
        }
        assertEquals(listOf(0.75f, 0.25f), progressValues)
        assertEquals("ABOUT", committed)
        assertNull(current)
    }
}

internal class MemoryPreferences : SharedPreferences {
    private val values = mutableMapOf<String, Any?>()
    override fun getAll() = values.toMutableMap()
    override fun contains(key: String) = values.containsKey(key)
    override fun getBoolean(key: String, defValue: Boolean) = values[key] as? Boolean ?: defValue
    override fun getString(key: String, defValue: String?) = values[key] as? String ?: defValue
    override fun getInt(key: String, defValue: Int) = error("Unused")
    override fun getLong(key: String, defValue: Long) = error("Unused")
    override fun getFloat(key: String, defValue: Float) = error("Unused")
    override fun getStringSet(key: String, defValues: MutableSet<String>?) = error("Unused")
    override fun registerOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) = Unit
    override fun unregisterOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) = Unit

    override fun edit(): SharedPreferences.Editor = object : SharedPreferences.Editor {
        private val pending = mutableMapOf<String, Any?>()
        override fun putBoolean(key: String, value: Boolean) = apply { pending[key] = value }
        override fun putString(key: String, value: String?) = apply { pending[key] = value }
        override fun putInt(key: String, value: Int) = error("Unused")
        override fun putLong(key: String, value: Long) = error("Unused")
        override fun putFloat(key: String, value: Float) = error("Unused")
        override fun putStringSet(key: String, values: MutableSet<String>?) = error("Unused")
        override fun remove(key: String) = apply { pending[key] = null }
        override fun clear() = error("Unused")
        override fun apply() { commit() }
        override fun commit(): Boolean {
            pending.forEach { (key, value) -> if (value == null) values.remove(key) else values[key] = value }
            return true
        }
    }
}
