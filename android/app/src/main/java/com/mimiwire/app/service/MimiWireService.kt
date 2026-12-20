package com.mimiwire.app.service

import android.Manifest
import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.bluetooth.BluetoothAdapter
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.media.projection.MediaProjectionManager
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.service.quicksettings.TileService
import com.mimiwire.app.BuildConfig
import com.mimiwire.app.R
import com.mimiwire.app.audio.CaptureEngine
import com.mimiwire.app.audio.CaptureMeter
import com.mimiwire.app.audio.IAudioSource
import com.mimiwire.app.audio.MediaProjectionAudioSource
import com.mimiwire.app.audio.MicAudioSource
import com.mimiwire.app.audio.PlaybackEngine
import com.mimiwire.app.audio.ReceiverStats
import com.mimiwire.app.audio.RootCheckReason
import com.mimiwire.app.audio.RootCheckResult
import com.mimiwire.app.audio.RootSubmixAudioSource
import com.mimiwire.app.audio.StreamAudioConfig
import com.mimiwire.app.audio.SyntheticToneAudioSource
import com.mimiwire.app.audio.ToneGenerator
import com.mimiwire.app.audio.WavRecorder
import com.mimiwire.app.audio.WavRecordingResult
import com.mimiwire.app.audio.WavRecordingState
import com.mimiwire.app.audio.WavRecordingStatus
import com.mimiwire.app.crypto.FileIdentityStore
import com.mimiwire.app.crypto.PeerRecord
import com.mimiwire.app.crypto.QrPairing
import com.mimiwire.app.crypto.SasAuthorization
import com.mimiwire.app.crypto.SasChallenge
import com.mimiwire.app.net.LinkInfo
import com.mimiwire.app.net.LinkStats
import com.mimiwire.app.net.MimiWireServer
import com.mimiwire.app.net.ShareStatus
import com.mimiwire.app.net.StreamConfigState
import com.mimiwire.app.net.authenticatedDeviceModel
import com.mimiwire.app.net.discoveryDeviceModel
import com.mimiwire.app.telemetry.JsonlTelemetryWriter
import com.mimiwire.app.ui.MainActivity
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import java.io.File
import java.security.SecureRandom
import java.util.Base64
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import kotlin.concurrent.thread

internal enum class CaptureAuth {
    NotRequested, AwaitingUserConsent, Authorized, RevokedBySystem, Denied,
    AuthorizedPersistent, RootUnavailable, ShellDaemonStarting,
}
internal enum class StreamFlow { Off, WaitingAuth, Starting, ActiveSilent, ActiveAudible, ErrorRecoverable }
internal enum class CaptureMode { Media, SyntheticTone, RootSubmix }

internal data class Dashboard(
    val listening: Boolean = false,
    val link: LinkInfo = LinkInfo(),
    val address: String = "127.0.0.1",
    val addresses: List<LocalEndpointAddress> = emptyList(),
    val auth: CaptureAuth = CaptureAuth.NotRequested,
    val flow: StreamFlow = StreamFlow.Off,
    val mode: CaptureMode? = null,
    val meter: CaptureMeter? = null,
    val tone: Boolean = false,
    val mute: Boolean = false,
    val sourceMuteActive: Boolean = false,
    val sourceMuteRestorePending: Boolean = false,
    val sourceMuteCleanupPending: Boolean = false,
    val legacyRestoreVolume: Int? = null,
    val legacyActionError: String? = null,
    val sourceMuteInfoHint: String? = null,
    val sourceMuteHint: String? = null,
    val hasLegacyVolumeRecord: Boolean = false,
    val excludeSelf: Boolean = true,
    val sas: SasChallenge? = null,
    val sasAuthWindowExpiresAtElapsedMs: Long? = null,
    val qrOfferExpiresAtElapsedMs: Long? = null,
    val sasLocallyConfirmed: Boolean = false,
    val pairedPeers: List<PeerRecord> = emptyList(),
    val stats: LinkStats? = null,
    val message: String? = null,
    val stream2Flow: StreamFlow = StreamFlow.Off,
    val stream2Meter: CaptureMeter? = null,
    val stream2Stats: ReceiverStats? = null,
    val stream2Muted: Boolean = false,
    val stream2Volume: Float = 1f,
    val stream4Flow: StreamFlow = StreamFlow.Off,
    val stream4Meter: CaptureMeter? = null,
    val stream4Stats: ReceiverStats? = null,
    val stream4Muted: Boolean = false,
    val stream4Volume: Float = 1f,
    val wavRecording: WavRecordingStatus = WavRecordingStatus(),
    val micAuth: CaptureAuth = CaptureAuth.NotRequested,
    val micFlow: StreamFlow = StreamFlow.Off,
    val micMeter: CaptureMeter? = null,
    val micPeerNotice: String? = null,
    val micProcessing: String = "voice",
    val micPermissionGranted: Boolean? = null,
    val canRequestMicPermission: Boolean? = null,
    val micForegroundRequired: Boolean = false,
    val activeConfig: StreamAudioConfig = StreamAudioConfig.DEFAULT,
    val selectedPresetId: AudioPresetId = AudioPresetId.BALANCED,
    val hasSavedPreset: Boolean = false,
    val streamConfigs: Map<Int, StreamConfigState> = emptyMap(),
    val bluetoothListening: Boolean = false,
    val uiPreferences: UiPreferences = UiPreferences(),
    val rootStatus: RootStatus = RootStatus.UNKNOWN,
    val rootCheckReason: RootCheckReason? = null,
    val rootCheckDetail: String? = null,
    val s1CaptureMode: S1CaptureMode = S1CaptureMode.NONE,
    val s1PauseReason: S1PauseReason? = null,
    val projectionRequest: ProjectionRequest? = null,
) {
    val sasAttemptId: String? get() = sas?.attemptId
    val sasAttemptExpiresAtElapsedMs: Long? get() = sas?.expiresAtElapsedMs
    val preferRootCapture: Boolean get() = uiPreferences.preferRootCapture
    val recordingId: Long get() = wavRecording.recordingId
    val recordingStartedElapsedMs: Long? get() = wavRecording.recordingStartedElapsedMs
    val wavRecordingState: WavRecordingState get() = wavRecording.state
    val stream4RecordingPath: String? get() = wavRecording.path
    val stream4RecordingError: String? get() = wavRecording.error
    val micBlockReason: MicBlockReason? get() = when {
        micPermissionGranted == false -> MicBlockReason.RECORD_AUDIO
        micForegroundRequired -> MicBlockReason.FOREGROUND_REQUIRED
        else -> null
    }

    fun withMicStopped(reason: String, peerStopped: Boolean) = copy(
        micMeter = null,
        micForegroundRequired = false,
        micPeerNotice = if (peerStopped && reason == "endpoint_lost")
            "电脑端未选择虚拟声卡或设备不可用，请先在电脑端设置" else micPeerNotice,
    )
}

internal fun Dashboard.recheckPreferredRootOnStartup(recheck: () -> Unit) {
    if (preferRootCapture && rootStatus == RootStatus.UNKNOWN) recheck()
}

internal object MimiWireRuntime {
    private const val PENDING_UNMUTE_MUSIC = "pending_unmute_music"
    private const val PENDING_UNMUTE_CLEANUP = "pending_unmute_cleanup_only"
    private const val LEGACY_PENDING_RESTORE_VOLUME = "pending_restore_volume"
    private const val LEGACY_PENDING_RESTORE_ROUTE = "pending_restore_route"
    private val tokenGuard = Any()
    private val tokenRandom = SecureRandom()
    private val debugTokens = ArrayDeque<String>(16)
    val state = MutableStateFlow(Dashboard())
    val qr = QrPairing(SystemClock::elapsedRealtime) { deadline ->
        state.update { it.copy(qrOfferExpiresAtElapsedMs = deadline) }
    }
    private val rootChecking = AtomicBoolean()
    private var identity: FileIdentityStore? = null
    private var inactiveMuteCoordinator: SourceMuteCoordinator? = null
    @Volatile var autoSas = false
    @Volatile var stream2Active = false

    private fun prefs(context: Context) = context.getSharedPreferences("mimiwire_settings", Context.MODE_PRIVATE)

    private fun uiPreferences(settings: SharedPreferences) =
        UiPreferenceStore(settings, Build.VERSION.SDK_INT, Build.MANUFACTURER, Build.BRAND, Build.DISPLAY, Build.FINGERPRINT)

    @Synchronized
    fun identityStore(context: Context): FileIdentityStore =
        identity ?: FileIdentityStore(context.filesDir.toPath()).also { identity = it }

    fun refreshPairedPeers(context: Context) {
        runCatching { identityStore(context).pairedPeers() }
            .onSuccess { peers -> state.update { it.copy(pairedPeers = peers) } }
            .onFailure { error(it.message ?: "无法读取已配对电脑") }
    }

    fun issueDebugToken(): String {
        val raw = ByteArray(16).also(tokenRandom::nextBytes)
        val encoded = Base64.getEncoder().encodeToString(raw)
        synchronized(tokenGuard) {
            if (debugTokens.size >= 16) debugTokens.removeFirst()
            debugTokens.addLast(encoded)
        }
        return encoded
    }

    fun consumeDebugToken(candidate: String?): Boolean {
        if (candidate.isNullOrEmpty()) return false
        synchronized(tokenGuard) {
            return debugTokens.remove(candidate)
        }
    }

    fun readPreferences(context: Context) {
        refreshPairedPeers(context)
        val settings = prefs(context)
        val ui = uiPreferences(settings)
        val preset = ui.readPreset()
        val preferences = ui.read(hasPairedPeers = state.value.pairedPeers.isNotEmpty())
        state.update {
            it.copy(mute = settings.getBoolean(Commands.MUTE_PHONE, false),
                stream2Volume = sanitizeVolume(settings.getFloat(Commands.STREAM2_VOLUME, 1f)),
                stream4Volume = sanitizeVolume(settings.getFloat(Commands.STREAM4_VOLUME, 1f)),
                uiPreferences = preferences, selectedPresetId = preset ?: AudioPresetId.BALANCED, hasSavedPreset = preset != null)
        }
        state.value.recheckPreferredRootOnStartup(::recheckRoot)
        refreshMicPermission(context)
    }

    fun updateUiPreferences(context: Context, update: (UiPreferences) -> UiPreferences) {
        val store = uiPreferences(prefs(context))
        val before = store.read(hasPairedPeers = state.value.pairedPeers.isNotEmpty())
        val after = update(before)
        store.write(after)
        state.update { it.copy(uiPreferences = after) }
        if (before.preferRootCapture != after.preferRootCapture) {
            if (after.preferRootCapture) recheckRoot()
            else MimiWireService.activeService?.cancelRootRecovery()
        }
    }

    fun setPreferRootCapture(context: Context, value: Boolean) =
        updateUiPreferences(context) { it.copy(preferRootCapture = value) }

    fun recheckRoot() {
        if (!rootChecking.compareAndSet(false, true)) return
        state.update { it.copy(rootStatus = RootStatus.CHECKING, rootCheckReason = null, rootCheckDetail = null) }
        val main = Handler(Looper.getMainLooper())
        thread(name = "mw-root-check", isDaemon = true) {
            val result = runCatching { RootSubmixAudioSource.checkRootAvailability() }.getOrElse {
                RootCheckResult(false, RootCheckReason.ERROR, it.message)
            }
            main.post {
                state.update { it.copy(
                    rootStatus = if (result.granted) RootStatus.GRANTED else RootStatus.UNAVAILABLE_OR_DENIED,
                    rootCheckReason = result.reason,
                    rootCheckDetail = result.detail,
                ) }
                rootChecking.set(false)
                MimiWireService.activeService?.onRootCheckFinished()
            }
        }
    }

    fun selectPreset(context: Context, preset: AudioPresetId) {
        uiPreferences(prefs(context)).writePreset(preset)
        state.update { it.copy(selectedPresetId = preset, hasSavedPreset = true) }
        MimiWireService.activeService?.applySelectedPreset()
    }

    fun refreshMicPermission(context: Context, canRequest: Boolean? = null, resumed: Boolean = false) {
        val granted = context.checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
        state.update { it.copy(micPermissionGranted = granted,
            canRequestMicPermission = canRequest ?: it.canRequestMicPermission,
            micForegroundRequired = it.micForegroundRequired && !resumed && granted) }
    }

    fun refreshLocalAddresses() {
        val addresses = localEndpointAddresses()
        state.update { it.copy(address = addresses.firstOrNull()?.address ?: "127.0.0.1", addresses = addresses) }
    }

    fun volumeBackend(context: Context, onPlaybackIsolation: (Boolean) -> Boolean = { true }): VolumeBackend {
        val audio = context.getSystemService(AudioManager::class.java)
        val preferences = prefs(context)
        return object : VolumeBackend {
            override fun getMusicVolume(): Int = audio.getStreamVolume(AudioManager.STREAM_MUSIC)
            override fun getMusicMaxVolume(): Int = audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
            override fun isMusicMuted(): Boolean = audio.isStreamMute(AudioManager.STREAM_MUSIC)
            override fun muteMusic() = audio.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_MUTE, 0)
            override fun unmuteMusic() = audio.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
            override fun restoreLegacyMusicVolume(index: Int) = audio.setStreamVolume(AudioManager.STREAM_MUSIC, index, 0)
            override fun supportsIsolation(): Boolean =
                runCatching { PlaybackEngine.supportsMusicMuteIsolation() }.getOrDefault(false)
            override fun getIsolatedVolume(): Int =
                runCatching { audio.getStreamVolume(PlaybackEngine.isolatedVolumeStream()) }.getOrDefault(-1)
            override fun isIsolatedMuted(): Boolean =
                runCatching { audio.isStreamMute(PlaybackEngine.isolatedVolumeStream()) }.getOrDefault(false)
            override fun setPlaybackIsolation(isolated: Boolean): Boolean = onPlaybackIsolation(isolated)
            override fun savePendingUnmute() {
                check(preferences.edit().putBoolean(PENDING_UNMUTE_MUSIC, true).remove(PENDING_UNMUTE_CLEANUP).commit())
            }
            override fun clearPendingUnmute(): Boolean {
                val removed = preferences.edit().remove(PENDING_UNMUTE_MUSIC).remove(PENDING_UNMUTE_CLEANUP).commit()
                if (removed) return true
                val cleared = preferences.edit().putBoolean(PENDING_UNMUTE_MUSIC, false).remove(PENDING_UNMUTE_CLEANUP).commit()
                if (!cleared) preferences.edit().putBoolean(PENDING_UNMUTE_MUSIC, true)
                    .putBoolean(PENDING_UNMUTE_CLEANUP, true).apply()
                return cleared
            }
            override fun hasPendingUnmute(): Boolean = preferences.getBoolean(PENDING_UNMUTE_MUSIC, false)
            override fun isUnmuteCleanupOnly(): Boolean = preferences.getBoolean(PENDING_UNMUTE_CLEANUP, false)
            override fun markUnmuteCleanupOnly() {
                preferences.edit().putBoolean(PENDING_UNMUTE_CLEANUP, true).commit()
            }
            override fun getLegacyPendingVolume(): Int = preferences.getInt(LEGACY_PENDING_RESTORE_VOLUME, -1)
            override fun clearLegacyPendingVolume(): Boolean {
                val current = getLegacyPendingVolume()
                val route = preferences.all[LEGACY_PENDING_RESTORE_ROUTE]
                val removed = preferences.edit()
                    .remove(LEGACY_PENDING_RESTORE_VOLUME)
                    .remove(LEGACY_PENDING_RESTORE_ROUTE)
                    .commit()
                if (removed) return true
                val cleared = preferences.edit()
                    .putInt(LEGACY_PENDING_RESTORE_VOLUME, -1)
                    .remove(LEGACY_PENDING_RESTORE_ROUTE)
                    .commit()
                if (!cleared && current >= 0) {
                    val edit = preferences.edit().putInt(LEGACY_PENDING_RESTORE_VOLUME, current)
                    if (route is String) edit.putString(LEGACY_PENDING_RESTORE_ROUTE, route)
                    edit.apply()
                }
                return cleared
            }
        }
    }

    fun reconcileSourceMute(context: Context) {
        val service = MimiWireService.activeService
        if (service != null) {
            service.reconcilePendingVolume()
            return
        }
        val coordinator = inactiveMute(context)
        coordinator.reconcilePending()
        state.update(coordinator::dashboard)
    }

    fun confirmRestorePendingUnmute(context: Context) =
        updatePendingMute(context, SourceMuteCoordinator::confirmRestorePendingUnmute)

    fun dismissPendingUnmute(context: Context) =
        updatePendingMute(context, SourceMuteCoordinator::dismissPendingUnmute)

    private fun updatePendingMute(context: Context, action: (SourceMuteCoordinator) -> Boolean) {
        val coordinator = MimiWireService.activeService?.muteCoordinator ?: inactiveMute(context)
        action(coordinator)
        state.update(coordinator::dashboard)
    }

    fun confirmRestoreLegacyVolumeRecord(context: Context) {
        val service = MimiWireService.activeService
        if (service != null) {
            service.confirmRestoreLegacyVolumeRecord()
            return
        }
        val coordinator = inactiveMute(context)
        coordinator.confirmRestoreLegacyPending()
        state.update(coordinator::dashboard)
    }

    fun dismissLegacyVolumeRecord(context: Context) {
        val service = MimiWireService.activeService
        if (service != null) {
            service.dismissLegacyVolumeRecord()
            return
        }
        val coordinator = inactiveMute(context)
        coordinator.dismissLegacyPending()
        state.update(coordinator::dashboard)
    }

    private fun inactiveMute(context: Context): SourceMuteCoordinator =
        inactiveMuteCoordinator ?: SourceMuteCoordinator(volumeBackend(context.applicationContext))
            .also { inactiveMuteCoordinator = it }

    fun clearInactiveMute() { inactiveMuteCoordinator = null }

    fun setMute(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(Commands.MUTE_PHONE, enabled).apply()
        state.update { it.copy(mute = enabled) }
    }

    fun setStream2Muted(enabled: Boolean) {
        state.update { it.copy(stream2Muted = enabled) }
        MimiWireService.activeService?.setPlaybackMuted(2, enabled)
    }

    fun setStream4Muted(enabled: Boolean) {
        state.update { it.copy(stream4Muted = enabled) }
        MimiWireService.activeService?.setPlaybackMuted(4, enabled)
    }

    fun setStream2VolumeLive(gain: Float) {
        val volume = sanitizeVolume(gain)
        state.update { it.copy(stream2Volume = volume) }
        MimiWireService.activeService?.setPlaybackGain(2, volume)
    }

    fun persistStream2Volume(context: Context) {
        prefs(context).edit().putFloat(Commands.STREAM2_VOLUME, state.value.stream2Volume).apply()
    }

    fun setStream2Volume(context: Context, gain: Float) {
        setStream2VolumeLive(gain)
        persistStream2Volume(context)
    }

    fun setStream4VolumeLive(gain: Float) {
        val volume = sanitizeVolume(gain)
        state.update { it.copy(stream4Volume = volume) }
        MimiWireService.activeService?.setPlaybackGain(4, volume)
    }

    fun persistStream4Volume(context: Context) {
        prefs(context).edit().putFloat(Commands.STREAM4_VOLUME, state.value.stream4Volume).apply()
    }

    fun setStream4Volume(context: Context, gain: Float) {
        setStream4VolumeLive(gain)
        persistStream4Volume(context)
    }

    private fun sanitizeVolume(gain: Float) = if (gain.isFinite()) gain.coerceIn(0f, 2f) else 1f

    fun error(message: String) { state.update { it.copy(message = message) } }
}

class MimiWireService : Service() {
    private val main = Handler(Looper.getMainLooper())
    private val state = MimiWireRuntime.state
    private val tone = ToneGenerator()
    private val identity by lazy { MimiWireRuntime.identityStore(this) }
    private val wifi by lazy { applicationContext.getSystemService(WifiManager::class.java) }
    private var wifiLock: WifiManager.WifiLock? = null
    private var discoveryLock: WifiManager.MulticastLock? = null
    private var telemetry: JsonlTelemetryWriter? = null
    @Volatile private var server: MimiWireServer? = null
    @Volatile private var playbackIsolated = false
    private val audioManager by lazy { getSystemService(AudioManager::class.java) }
    private val noisyReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            if (destroyed || intent.action != AudioManager.ACTION_AUDIO_BECOMING_NOISY) return
            muteDisconnectedOutput()
        }
    }
    private var audioDeviceCallbackRegistered = false
    private val audioDeviceCallback = object : AudioDeviceCallback() {
        override fun onAudioDevicesAdded(addedDevices: Array<out AudioDeviceInfo>?) =
            onRouteChanged(addedDevices, removed = false)
        override fun onAudioDevicesRemoved(removedDevices: Array<out AudioDeviceInfo>?) =
            onRouteChanged(removedDevices, removed = true)

        private fun onRouteChanged(devices: Array<out AudioDeviceInfo>?, removed: Boolean) {
            if (destroyed) return
            // Isolated playback can lose its route without a noisy broadcast.
            if (devices?.any { isRemovedListeningOutput(removed, it.isSink, it.type) } == true)
                muteDisconnectedOutput()
            reconcilePendingVolume()
        }
    }

    private fun muteDisconnectedOutput() {
        val listener = server ?: return
        handleNoisyOutput(state, listener.playbackEngine != null, listener.playbackEngine4 != null, ::setPlaybackMuted)
    }

    private fun ensureAudioDeviceCallback() {
        if (audioDeviceCallbackRegistered || destroyed) return
        runCatching {
            audioManager.registerAudioDeviceCallback(audioDeviceCallback, main)
            audioDeviceCallbackRegistered = true
        }
    }

    private val sourceVolumeBackend by lazy {
        MimiWireRuntime.volumeBackend(this) { isolated ->
            val ok = server?.setPlaybackIsolation(isolated) ?: true
            playbackIsolated = isolated && ok
            ok
        }
    }
    internal val muteCoordinator by lazy { SourceMuteCoordinator(sourceVolumeBackend) }
    private var source: MediaProjectionAudioSource? = null
    private var engine: CaptureEngine? = null
    private var micEngine: CaptureEngine? = null
    private var micSynthetic = false
    private var micProcessingActive = "voice"
    private var playbackWasActive = false
    private var playbackWasGuarded = false
    private var playbackError2 = false
    private var playbackError4 = false
    private var stream4Recording: Pair<PlaybackEngine, WavRecorder>? = null
    private val sasAuthorization = SasAuthorization(SystemClock::elapsedRealtime)
    private var btReceiverRegistered = false
    private val btStateReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            if (intent.action == BluetoothAdapter.ACTION_STATE_CHANGED &&
                intent.getIntExtra(BluetoothAdapter.EXTRA_STATE, BluetoothAdapter.ERROR) == BluetoothAdapter.STATE_ON) {
                server?.enableBluetoothListener(applicationContext)
            }
        }
    }
    private val captureIntents = CaptureIntents()
    private var rootSource: RootSubmixAudioSource? = null
    private var s1ExcludeSelf = true
    private var nextGeneration = 0L
    private var captureMute = false
    private var foreground = false
    private var foregroundTypes = 0
    private var ticks = 0
    private var destroyed = false

    private val poll = object : Runnable {
        override fun run() {
            finishRootRelease()
            updateRootRecovery()
            val before = state.value
            val capture = engine
            if (capture != null && before.flow in setOf(StreamFlow.ActiveAudible, StreamFlow.ActiveSilent)) {
                val silent = capture.meter.silent
                val flow = if (silent) StreamFlow.ActiveSilent else StreamFlow.ActiveAudible
                if (flow != before.flow) {
                    setFlow(flow)
                    sendCaptureState(capture.generation, silent)
                    updateNotification()
                }
            }
            val mic = micEngine
            if (mic != null && before.micFlow in setOf(StreamFlow.ActiveAudible, StreamFlow.ActiveSilent)) {
                val flow = if (mic.meter.silent) StreamFlow.ActiveSilent else StreamFlow.ActiveAudible
                if (flow != before.micFlow) {
                    setMicFlow(flow)
                    sendMicState(mic)
                    updateNotification()
                }
            }
            updatePlayback()
            if (++ticks % 10 == 0) {
                val stats = server?.stats()
                state.update { it.copy(stats = stats) }
                publishSasWindow()
                if (muteCoordinator.isMuted) publishSourceMute()
                MimiWireRuntime.refreshLocalAddresses()
                if (stats != null && capture != null && server?.streamTarget1?.generation == capture.generation)
                    telemetry?.metrics(stats, capture.meter, streamId = 1)
                val playback = server?.playbackEngine
                if (playback != null) server?.stats(2)?.let { telemetry?.metrics(it, playback.meter, 2, playback.stats) }
                val monitor = server?.playbackEngine4
                if (monitor != null) server?.stats(4)?.let { telemetry?.metrics(it, monitor.meter, 4, monitor.stats) }
                if (mic != null && server?.streamTarget3?.generation == mic.generation)
                    server?.stats(3)?.let { telemetry?.metrics(it, mic.meter, 3) }
                if (mic != null && !micSynthetic && !hasMicPermission()) micWaiting("mic_permission_denied", CaptureAuth.Denied)
            }
            main.postDelayed(this, 100)
        }
    }

    override fun onCreate() {
        super.onCreate()
        activeService = this
        MimiWireRuntime.clearInactiveMute()
        MimiWireRuntime.reconcileSourceMute(this)
        MimiWireRuntime.readPreferences(this)
        telemetry = getExternalFilesDir(null)?.let(::JsonlTelemetryWriter)
        getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel(CHANNEL, "MimiWire 音频共享", NotificationManager.IMPORTANCE_LOW))
        runCatching {
            val filter = IntentFilter(BluetoothAdapter.ACTION_STATE_CHANGED)
            if (Build.VERSION.SDK_INT >= 33) registerReceiver(btStateReceiver, filter, RECEIVER_EXPORTED)
            else @Suppress("DEPRECATION") registerReceiver(btStateReceiver, filter)
            btReceiverRegistered = true
        }
        val noisyFilter = IntentFilter(AudioManager.ACTION_AUDIO_BECOMING_NOISY)
        if (Build.VERSION.SDK_INT >= 33) registerReceiver(noisyReceiver, noisyFilter, RECEIVER_NOT_EXPORTED)
        else @Suppress("DEPRECATION") registerReceiver(noisyReceiver, noisyFilter)
        ensureAudioDeviceCallback()
        getExternalFilesDir(Environment.DIRECTORY_MUSIC)?.let { musicDir ->
            val recDir = File(musicDir, "MimiWire")
            thread(name = "mw-wav-recover", isDaemon = true) {
                runCatching { WavRecorder.recoverInterruptedRecordings(recDir) }
            }
        }
        main.postDelayed(poll, 100)
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val action = intent?.action ?: return START_NOT_STICKY
        try {
            when (action) {
                Commands.START_SERVER, Commands.QR_LISTEN, Commands.ALLOW_ONE_SAS -> {
                    if (Commands.opensSasWindow(action)) {
                        sasAuthorization.open()
                        publishSasWindow()
                    }
                    startServer()
                }
                Commands.STOP_SERVER -> {
                    MimiWireRuntime.qr.clear()
                    stopSelf()
                }
                Commands.REFRESH_BT -> server?.enableBluetoothListener(applicationContext)
                Commands.RECHECK_ROOT -> MimiWireRuntime.recheckRoot()
                Commands.PROJECTION_GRANTED -> beginProjection(intent)
                Commands.ROOT_CAPTURE_START -> if (BuildConfig.DEBUG) startS1(
                    state.value.excludeSelf, intent.getBooleanExtra(Commands.MUTE_PHONE, state.value.mute), debugRoot = true)
                Commands.CAPTURE_START -> if (BuildConfig.DEBUG &&
                    intent.getStringExtra(Commands.SOURCE) == Commands.SYNTHETIC_TONE) {
                    startServer()
                    stopCapture()
                    beginCapture(SyntheticToneAudioSource(), CaptureMode.SyntheticTone,
                        intent.getBooleanExtra(Commands.MUTE_PHONE, state.value.mute))
                }
                Commands.CAPTURE_STOP -> stopCapture()
                Commands.MIC_START -> {
                    val input = intent.getStringExtra(Commands.SOURCE) ?: Commands.MIC
                    val processing = intent.getStringExtra(Commands.MIC_PROCESSING) ?: "voice"
                    val synthetic = input == Commands.SYNTHETIC_TONE
                    if ((!synthetic || BuildConfig.DEBUG) &&
                        input in setOf(Commands.MIC, Commands.SYNTHETIC_TONE) && processing in setOf("voice", "raw")) {
                        startServer()
                        beginMic(processing, synthetic = synthetic)
                    }
                }
                Commands.STOP_MIC -> stopMicCapture()
                Commands.STREAM2_VOLUME -> if (BuildConfig.DEBUG && intent.hasExtra(Commands.VOLUME)) {
                    MimiWireRuntime.setStream2Volume(this, intent.getFloatExtra(Commands.VOLUME, 1f))
                }
                Commands.STREAM4_VOLUME -> if (BuildConfig.DEBUG && intent.hasExtra(Commands.VOLUME)) {
                    MimiWireRuntime.setStream4Volume(this, intent.getFloatExtra(Commands.VOLUME, 1f))
                }
                Commands.STREAM2_STOP -> server?.sendStreamStop(2, "user_stop")
                Commands.STREAM4_STOP -> {
                    stopStream4Recording()
                    server?.sendStreamStop(4, "user_stop")
                }
                Commands.STREAM4_RECORD_START -> startStream4Recording()
                Commands.STREAM4_RECORD_STOP -> stopStream4Recording()
                Commands.CONFIG_PROPOSE -> {
                    val config = StreamAudioConfig(
                        codec = intent.getStringExtra("codec").orEmpty(),
                        opusApp = intent.getStringExtra("mode").orEmpty(),
                        frameMs = intent.getIntExtra("frame_ms", 0),
                        bitrateKbps = intent.getIntExtra("bitrate_kbps", 0),
                        redDepth = intent.getIntExtra("red_depth", -1),
                    )
                    val id = intent.getIntExtra("stream_id", -1)
                    if (id in 1..4) server?.proposeStreamConfig(id, config)
                }
                Commands.TONE_START -> {
                    if (MimiWireRuntime.stream2Active && source?.excludeAppUid == false) {
                        MimiWireRuntime.error("电脑声音双向回放进行中，已禁止本机诊断测试音以防止回传")
                    } else {
                        startServer()
                        refreshForeground(tonePlaying = true)
                        tone.start()
                        state.update { it.copy(tone = true) }
                    }
                }
                Commands.TONE_STOP -> {
                    tone.close()
                    state.update { it.copy(tone = false) }
                    if (foreground) refreshForeground()
                }
                Commands.TOGGLE_MUTE -> {
                    MimiWireRuntime.setMute(this, if (engine == null) !state.value.mute else !isSourceMutedByApp())
                    applyMuteSetting()
                }
                Commands.SETTINGS_CHANGED -> applyMuteSetting()
                Commands.FORGET_PEERS -> forgetAllPeers(this)
            }
            updateNotification()
        } catch (error: Exception) {
            MimiWireRuntime.error(error.message ?: "MimiWire 启动失败")
            if (action == Commands.PROJECTION_GRANTED || action == Commands.CAPTURE_START ||
                action == Commands.ROOT_CAPTURE_START)
                stopCapture(error = true)
            if (server == null) stopSelf()
            if (action == Commands.TONE_START && foreground) refreshForeground()
        }
        return START_NOT_STICKY
    }

    private fun startServer() {
        if (server != null) return
        refreshForeground()
        MimiWireRuntime.refreshLocalAddresses()
        state.update { it.copy(listening = true, message = null) }
        lateinit var listener: MimiWireServer
        val model = authenticatedDeviceModel(Build.MODEL, Build.DEVICE, Build.MANUFACTURER)
        listener = MimiWireServer(identity, MimiWireRuntime.qr, model, BuildConfig.VERSION_NAME,
            onLink = { link -> main.post { if (server === listener) linkChanged(link) } },
            onBluetoothListening = { listening -> main.post {
                if (server === listener) state.update { it.copy(bluetoothListening = listening) }
            } },
            onSas = { challenge -> main.post {
                if (server === listener) {
                    if (BuildConfig.DEBUG && MimiWireRuntime.autoSas) challenge?.resolve(true)
                    else state.update { it.copy(sas = challenge, sasLocallyConfirmed = false) }
                }
            } },
            onLanStreaming = { enable -> main.post { if (server === listener) setWifiLock(enable) } },
            onFailure = { reason -> main.post {
                if (server === listener) {
                    MimiWireRuntime.error(reason)
                    stopSelf()
                }
            } },
            onPeerStreamStop = { streamId, reason, scope -> main.post {
                if (server === listener) {
                    if (streamId == 1) {
                        val stopped = captureIntents.stopForPeer(scope)
                        if (stopped != null || state.value.mode == CaptureMode.SyntheticTone)
                            stopCapture(peerStopReason = reason, peerStoppedScope = stopped)
                    }
                    if (streamId == 3 && listener.captureSession()?.generation == scope.generation)
                        stopMicCapture(reason, peerStopped = true)
                    updateNotification()
                }
            } },
            authorizeSas = {
                sasAuthorization.consume().also { main.post {
                    if (server === listener) publishSasWindow()
                } }
            },
            onMicRequest = { enabled, processing, sessionActive -> main.post {
                if (server === listener && sessionActive()) {
                    if (enabled) beginMic(processing)
                    else stopMicCapture(report = true)
                    updateNotification()
                }
            } },
            onPlaybackChanged = {
                MimiWireRuntime.stream2Active = listener.hasActiveOrClosingPlayback()
                main.post {
                    if (server === listener) {
                        updatePlayback()
                        updateNotification()
                    }
                }
            },
            onRootPlaybackRequested = { generation -> main.post {
                if (server === listener) prioritizePcPlayback(listener, generation)
            } },
            selectedPreset = { state.value.takeIf(Dashboard::hasSavedPreset)?.selectedPresetId },
            isStreamMuted = { id ->
                val snap = state.value
                if (id == 4) snap.stream4Muted else snap.stream2Muted
            },
            streamGain = { id ->
                val snap = state.value
                if (id == 4) snap.stream4Volume else snap.stream2Volume
            },
            shouldIsolatePlayback = {
                playbackIsolated || (muteCoordinator.isMuted && sourceVolumeBackend.supportsIsolation())
            },
            discoveryModel = discoveryDeviceModel(Build.MODEL))
        server = listener
        try {
            listener.start(applicationContext)
        } catch (error: Exception) {
            server = null
            throw error
        }
        setDiscoveryLock(true)
        requestTileUpdate()
    }

    private fun publishSasWindow() {
        state.update { it.copy(sasAuthWindowExpiresAtElapsedMs = sasAuthorization.expiresAtElapsedMs) }
    }

    private fun startS1(excludeSelf: Boolean, mute: Boolean, debugRoot: Boolean = false): ProjectionRequest? {
        val listener = server
        val scope = listener?.captureSession()
        if (listener == null || scope == null) {
            MimiWireRuntime.error("请先连接电脑")
            return null
        }
        if (captureIntents.current?.session == scope) {
            return if (engine == null) requestStandardConsent() else null
        }
        stopCapture()
        captureIntents.start(scope)
        s1ExcludeSelf = excludeSelf
        captureMute = mute
        val dashboard = state.value
        if (!debugRoot && dashboard.preferRootCapture &&
            (dashboard.rootStatus == RootStatus.UNKNOWN || dashboard.rootStatus == RootStatus.CHECKING)) {
            captureIntents.waitForRootCheck()
            setFlow(StreamFlow.Starting, "checking_root")
            MimiWireRuntime.recheckRoot()
            return null
        }
        return finishS1Start(listener, scope, debugRoot)
    }

    internal fun onRootCheckFinished() {
        val listener = server ?: return
        val intent = captureIntents.finishRootCheck(listener.captureSession()) ?: return
        finishS1Start(listener, intent.session)
    }

    private fun finishS1Start(listener: MimiWireServer, scope: CaptureSession, debugRoot: Boolean = false): ProjectionRequest? {
        if ((debugRoot || rootPermitted()) && tryStartRoot(listener, scope, afterPlayback = false)) return null
        if (listener.hasActiveOrClosingPlayback()) armRootRecovery(listener, scope)
        if (debugRoot) {
            stopCapture()
            MimiWireRuntime.error("电脑音频正在播放，暂时无法开启 Root 捕获")
            return null
        }
        return requestStandardConsent()
    }

    private fun requestStandardConsent(): ProjectionRequest? {
        val scope = captureIntents.current?.session ?: return null
        if (server?.captureSession() != scope || engine != null) return null
        val request = captureIntents.requestConsent() ?: return null
        waitForStandardAuth(state.value.s1PauseReason ?: S1PauseReason.WAITING_STANDARD_AUTH, "awaiting_consent")
        return request
    }

    private fun waitForStandardAuth(reason: S1PauseReason, detail: String, revoked: Boolean = false) {
        val scope = captureIntents.current?.session ?: return
        state.update { it.copy(s1PauseReason = reason, projectionRequest = captureIntents.request) }
        setAuth(if (revoked) CaptureAuth.RevokedBySystem else CaptureAuth.AwaitingUserConsent, detail)
        setFlow(StreamFlow.WaitingAuth, detail)
        server?.updateShare(ShareStatus(null, "waiting_auth", detail), expectedSession = scope)
        updateNotification()
    }

    private fun cancelProjection(requestId: String) {
        val rejected = captureIntents.reject(requestId, server?.captureSession()) ?: return
        stopCapture(consentRejection = rejected)
        updateNotification()
    }

    private fun beginProjection(intent: Intent) {
        val incoming = intent.getStringExtra(Commands.REQUEST) ?: return
        val listener = server ?: return
        @Suppress("DEPRECATION")
        val grant = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(Commands.GRANT, Intent::class.java)
            else intent.getParcelableExtra(Commands.GRANT)
        val result = intent.getIntExtra(Commands.RESULT, Activity.RESULT_CANCELED)
        if (grant == null || result != Activity.RESULT_OK) {
            cancelProjection(incoming)
            return
        }
        val request = captureIntents.accept(incoming, listener.captureSession()) ?: return
        val scope = request.intent.session
        state.update { it.copy(projectionRequest = null) }
        refreshForeground(projecting = true)
        val manager = getSystemService(MediaProjectionManager::class.java)
        val projection = checkNotNull(manager.getMediaProjection(result, grant))
        val captureSource = try {
            MediaProjectionAudioSource(projection, s1ExcludeSelf, listener.hasActiveOrClosingPlayback(), main,
                startRecording = { start ->
                    listener.withCaptureSession(scope) {
                        if (!captureIntents.canStartProjection(request)) return@withCaptureSession false
                        start()
                        true
                    }
                },
                onProjectionStopped = {
                    if (captureIntents.current == request.intent && source != null) {
                        closeCaptureInput()
                        waitForStandardAuth(S1PauseReason.WAITING_STANDARD_AUTH, "projection_stopped", revoked = true)
                        if (foreground) refreshForeground()
                    }
                })
        } catch (error: Exception) {
            projection.stop()
            throw error
        }
        source = captureSource
        beginCapture(captureSource, CaptureMode.Media, captureMute, scope)
    }

    private fun rootPermitted() = state.value.preferRootCapture && state.value.rootStatus == RootStatus.GRANTED

    private fun tryStartRoot(listener: MimiWireServer, scope: CaptureSession, afterPlayback: Boolean): Boolean {
        val input = listener.tryAcquireRootCapture(scope, afterPlayback) {
            RootSubmixAudioSource(packageCodePath)
        } ?: return false
        captureIntents.cancelRootRecovery()
        captureIntents.cancelConsent()
        try {
            try {
                if (engine != null || source != null) {
                    closeCaptureInput()
                    if (foreground) refreshForeground()
                }
            } finally {
                rootSource = input
            }
            beginCapture(input, CaptureMode.RootSubmix, captureMute, scope)
        } catch (error: Exception) {
            MimiWireRuntime.error(error.message ?: "无法启动 Root 捕获")
            stopCapture(error = true)
        }
        return true
    }

    internal fun cancelRootRecovery() {
        captureIntents.current?.session?.let { server?.setRootRecovery(it, armed = false) }
        captureIntents.cancelRootRecovery()
        state.update {
            if (it.s1PauseReason == S1PauseReason.PC_PLAYBACK) it.copy(s1PauseReason = S1PauseReason.WAITING_STANDARD_AUTH)
            else it
        }
    }

    private fun armRootRecovery(listener: MimiWireServer, scope: CaptureSession) {
        if (state.value.preferRootCapture && listener.setRootRecovery(scope, armed = true))
            captureIntents.armRootRecovery()
    }

    private fun updateRootRecovery() {
        val listener = server ?: return
        val dashboard = state.value
        val scope = captureIntents.rootRecoverySession(listener.captureSession(),
            dashboard.preferRootCapture, dashboard.rootStatus) ?: return
        tryStartRoot(listener, scope, afterPlayback = true)
    }

    private fun prioritizePcPlayback(listener: MimiWireServer, generation: Long) {
        if (!listener.hasRootPlaybackRequest(generation)) return
        val scope = captureIntents.current?.session
        if (scope?.generation == generation && state.value.mode == CaptureMode.RootSubmix) {
            closeCaptureInput()
            if (listener.captureSession() == scope) {
                armRootRecovery(listener, scope)
                waitForStandardAuth(S1PauseReason.PC_PLAYBACK, "awaiting_consent")
            }
        }
        listener.startQueuedPlaybacks(generation)
    }

    private fun finishRootRelease() {
        if (!MimiWireServer.rootCapture.completeRelease()) return
        val listener = server ?: return
        listener.captureSession()?.let { listener.startQueuedPlaybacks(it.generation) }
    }

    private fun releaseRoot(input: RootSubmixAudioSource) {
        MimiWireServer.rootCapture.release(input) {
            main.post {
                val service = activeService
                if (service == null) MimiWireServer.rootCapture.completeRelease() else service.finishRootRelease()
            }
        }
    }

    private fun beginCapture(input: IAudioSource, mode: CaptureMode, mute: Boolean,
                             scope: CaptureSession? = null) {
        check(engine == null)
        val listener = checkNotNull(server)
        val generation = ++nextGeneration
        if (!listener.registerCaptureGeneration(1, generation, scope)) {
            if (input !== rootSource) input.close()
            stopCapture(disconnected = true)
            return
        }
        captureMute = mute
        val meter = CaptureMeter()
        state.update { it.copy(mode = mode, meter = meter, message = null,
            s1PauseReason = null, projectionRequest = null) }
        if (mode == CaptureMode.RootSubmix) applyVolume(false)
        setAuth(when (mode) {
            CaptureMode.Media -> CaptureAuth.Authorized
            CaptureMode.RootSubmix -> CaptureAuth.ShellDaemonStarting
            CaptureMode.SyntheticTone -> CaptureAuth.NotRequested
        })
        setFlow(StreamFlow.Starting)
        lateinit var capture: CaptureEngine
        capture = CaptureEngine(generation, input, listener, meter,
            mayOpen = { scope == null || listener.captureSession() == scope },
            onStarted = { main.post {
                if (engine === capture && (scope == null || listener.captureSession() == scope)) {
                    if (mode == CaptureMode.RootSubmix) {
                        state.update { it.copy(rootStatus = RootStatus.GRANTED, s1CaptureMode = S1CaptureMode.ROOT,
                            rootCheckReason = RootCheckReason.GRANTED, rootCheckDetail = null) }
                        setAuth(CaptureAuth.AuthorizedPersistent)
                    } else if (mode == CaptureMode.Media) {
                        state.update { it.copy(s1CaptureMode = S1CaptureMode.STANDARD) }
                    }
                    if (mode != CaptureMode.RootSubmix) applyVolume(captureMute)
                    setFlow(StreamFlow.ActiveAudible)
                    sendCaptureState(generation, false)
                    updateNotification()
                }
            } },
            onError = { message -> main.post {
                if (engine === capture) {
                    MimiWireRuntime.error(message)
                    val rootFailure = (input as? RootSubmixAudioSource)?.let {
                        it.rootCheckFailure ?: RootCheckResult(false, RootCheckReason.ERROR, message)
                    }
                    stopCapture(error = true, rootFailure = rootFailure)
                }
            } })
        engine = capture
        capture.start()
    }

    private fun sendCaptureState(generation: Long, silent: Boolean) {
        val detail = when (state.value.mode) {
            CaptureMode.RootSubmix -> "root_submix"
            CaptureMode.SyntheticTone -> "synthetic_tone"
            else -> "media_projection"
        }
        server?.updateShare(ShareStatus(generation, if (silent) "capturing_silent" else "active", detail),
            expectedSession = captureIntents.current?.session)
    }

    private fun closeCaptureInput() {
        captureIntents.cancelConsent()
        val capture = engine
        val media = source
        val root = rootSource
        engine = null
        source = null
        rootSource = null
        try {
            if (root == null) capture?.close() else capture?.stop()
            runCatching { media?.detach() }
            applyVolume(false)
        } finally {
            if (root != null) releaseRoot(root)
            state.update { it.copy(mode = null, meter = null, s1CaptureMode = S1CaptureMode.NONE) }
        }
    }

    private fun stopCapture(
        error: Boolean = false,
        rootFailure: RootCheckResult? = null,
        shuttingDown: Boolean = false,
        peerStopReason: String? = null,
        peerStoppedScope: CaptureSession? = null,
        consentRejection: ConsentRejection? = null,
        disconnected: Boolean = false,
    ) {
        val scope = peerStoppedScope ?: consentRejection?.session ?: captureIntents.current?.session
        val root = state.value.mode == CaptureMode.RootSubmix
        if (scope == null && engine == null && source == null && !error) return
        val diagnostic = state.value.mode == CaptureMode.SyntheticTone
        if (scope != null) server?.setRootRecovery(scope, armed = false)
        captureIntents.clear()
        state.update { it.copy(projectionRequest = null, s1PauseReason = null) }
        val detail = when {
            consentRejection != null -> consentRejection.status.detail
            disconnected -> "disconnected"
            error -> "capture_error"
            !peerStopReason.isNullOrBlank() -> peerStopReason
            else -> "user_stop"
        }
        val stopReason = when {
            error -> "error"
            !peerStopReason.isNullOrBlank() -> peerStopReason
            else -> "user_stop"
        }
        if (scope != null || (diagnostic && !disconnected)) {
            val status = consentRejection?.status
                ?: ShareStatus(null, "stopped", detail, stopReason, notifyStop = peerStopReason == null)
            server?.updateShare(status, expectedSession = scope)
        }
        closeCaptureInput()
        state.update {
            it.copy(
                rootStatus = if (error && root) RootStatus.UNAVAILABLE_OR_DENIED else it.rootStatus,
                rootCheckReason = if (error && root) rootFailure?.reason ?: RootCheckReason.ERROR else it.rootCheckReason,
                rootCheckDetail = if (error && root) rootFailure?.detail else it.rootCheckDetail,
                message = if (peerStopReason == "endpoint_lost") "电脑输出设备已断开，共享已停止" else it.message,
            )
        }
        setAuth(when {
            consentRejection != null -> CaptureAuth.Denied
            error && root -> CaptureAuth.RootUnavailable
            else -> CaptureAuth.NotRequested
        }, detail)
        setFlow(when {
            error -> StreamFlow.ErrorRecoverable
            else -> StreamFlow.Off
        }, detail)
        if (!shuttingDown && foreground) refreshForeground()
    }

    private fun hasMicPermission() =
        checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED

    private fun micWaiting(detail: String, auth: CaptureAuth) {
        stopMicCapture(refresh = false, advertise = false)
        state.update { it.copy(micPermissionGranted = detail != "mic_permission_denied",
            micForegroundRequired = detail == "mic_foreground_required") }
        setMicAuth(auth, detail)
        setMicFlow(StreamFlow.WaitingAuth, detail)
        server?.updateShare(ShareStatus(null, "waiting_auth", detail), streamId = 3, force = true)
        if (foreground) refreshForeground()
    }

    private fun beginMic(processing: String, synthetic: Boolean = false) {
        val listener = server ?: return
        state.update { it.copy(micProcessing = processing) }
        if (!synthetic && !hasMicPermission()) {
            micWaiting("mic_permission_denied", CaptureAuth.Denied)
            return
        }
        if (micEngine != null && micSynthetic == synthetic && micProcessingActive == processing) {
            if (state.value.micFlow in setOf(StreamFlow.ActiveSilent, StreamFlow.ActiveAudible))
                sendMicState(checkNotNull(micEngine), force = true)
            return
        }
        stopMicCapture(refresh = false)
        if (!synthetic) state.update { it.copy(micPermissionGranted = true, micForegroundRequired = false) }
        try {
            refreshForeground(microphone = !synthetic)
        } catch (_: SecurityException) {
            val granted = hasMicPermission()
            micWaiting(if (granted) "mic_foreground_required" else "mic_permission_denied",
                if (granted) CaptureAuth.Authorized else CaptureAuth.Denied)
            return
        }
        micSynthetic = synthetic
        micProcessingActive = processing
        val generation = ++nextGeneration
        listener.registerCaptureGeneration(3, generation)
        val meter = CaptureMeter()
        state.update { it.copy(micMeter = meter, message = null) }
        setMicAuth(if (synthetic) CaptureAuth.NotRequested else CaptureAuth.Authorized)
        setMicFlow(StreamFlow.Starting)
        val mic = if (synthetic) SyntheticToneAudioSource() else MicAudioSource(processing)
        lateinit var capture: CaptureEngine
        capture = CaptureEngine(generation, mic, listener, meter, streamId = 3,
            onStarted = { main.post {
                if (micEngine === capture) {
                    state.update { it.copy(micPeerNotice = null) }
                    setMicFlow(StreamFlow.ActiveAudible)
                    sendMicState(capture)
                    updateNotification()
                }
            } },
            onError = { message -> main.post {
                if (micEngine === capture) {
                    if (!synthetic && !hasMicPermission()) {
                        micWaiting("mic_permission_denied", CaptureAuth.Denied)
                    } else {
                        MimiWireRuntime.error(message)
                        stopMicCapture("error")
                    }
                    updateNotification()
                }
            } })
        micEngine = capture
        capture.start()
    }

    private fun sendMicState(capture: CaptureEngine, force: Boolean = false) {
        val detail = if (micSynthetic) "synthetic_tone" else micProcessingActive
        val flow = if (capture.meter.silent) "capturing_silent" else "active"
        server?.updateShare(ShareStatus(capture.generation, flow, detail), streamId = 3, force = force)
    }

    private fun stopMicCapture(
        reason: String = "user_stop",
        peerStopped: Boolean = false,
        report: Boolean = false,
        refresh: Boolean = true,
        advertise: Boolean = true,
    ) {
        val capture = micEngine
        val wasRunning = capture != null || state.value.micFlow != StreamFlow.Off
        if (!wasRunning && !report) {
            if (peerStopped && reason == "endpoint_lost") state.update { it.withMicStopped(reason, peerStopped) }
            return
        }
        micEngine = null
        capture?.close()
        micSynthetic = false
        if (advertise) server?.updateShare(
            ShareStatus(null, "stopped", reason, reason, notifyStop = !peerStopped), streamId = 3, force = report,
        )
        state.update { it.withMicStopped(reason, peerStopped) }
        setMicFlow(if (reason == "error") StreamFlow.ErrorRecoverable else StreamFlow.Off, reason)
        if (refresh && foreground) refreshForeground()
    }

    private fun setMicAuth(auth: CaptureAuth, detail: String = "") {
        val previous = state.value.micAuth
        state.update { it.copy(micAuth = auth) }
        telemetry?.state("mic_auth", previous.name, auth.name, detail)
    }

    private fun setMicFlow(flow: StreamFlow, detail: String = "") {
        val previous = state.value.micFlow
        state.update { it.copy(micFlow = flow) }
        telemetry?.state("stream3_flow", previous.name, flow.name, detail)
        if (flow != previous) requestTileUpdate()
    }

    private fun startStream4Recording() {
        val playback = server?.playbackEngine4
        if (playback == null || playback.failure != null) {
            MimiWireRuntime.error("请先开启电脑麦克风监听")
            return
        }
        val current = stream4Recording
        if (current?.first === playback && current.second.isRecording) return
        stopStream4Recording()
        val id = recordingIds.incrementAndGet()
        val started = SystemClock.elapsedRealtime()
        state.update { it.copy(wavRecording = WavRecordingStatus(id, started, WavRecordingState.RECORDING)) }
        try {
            val music = checkNotNull(getExternalFilesDir(Environment.DIRECTORY_MUSIC)) { "无法访问录音存储目录" }
            val file = File(music, "MimiWire/pc-mic-${System.currentTimeMillis()}-$id.wav")
            val recorder = WavRecorder(file, recordingId = id, recordingStartedElapsedMs = started,
                onSaving = { recordingId -> main.post { publishRecordingSaving(recordingId) } },
                onFinished = { result -> main.post { completeStream4Recording(result) } })
            stream4Recording = playback to recorder
            playback.recorder = recorder
        } catch (error: Exception) {
            completeStream4Recording(WavRecordingResult(id, null, error.message ?: "无法开始录制 WAV"))
        }
    }

    private fun stopStream4Recording() {
        val (playback, recorder) = stream4Recording ?: return
        stream4Recording = null
        playback.recorder = null
        publishRecordingSaving(recorder.recordingId)
        recorder.stop()
    }

    private fun publishRecordingSaving(recordingId: Long) {
        state.update { it.copy(wavRecording = it.wavRecording.saving(recordingId)) }
    }

    private fun completeStream4Recording(result: WavRecordingResult) {
        stream4Recording?.let { (playback, recorder) ->
            if (recorder.recordingId == result.recordingId) {
                playback.recorder = null
                stream4Recording = null
            }
        }
        state.update { it.copy(wavRecording = it.wavRecording.completed(result)) }
    }

    private fun updatePlayback() {
        val listener = server ?: return
        fun workingPlayback(streamId: Int): PlaybackEngine? {
            val playback = listener.playbackEngine(streamId) ?: return null
            val failure = playback.failure
            if (streamId == 2) playbackError2 = failure != null else playbackError4 = failure != null
            if (failure == null) return playback
            MimiWireRuntime.error(failure)
            listener.sendStreamStop(streamId, "error")
            return null
        }

        val playback = workingPlayback(2)
        val monitor = workingPlayback(4)
        stream4Recording?.let { (owner, recorder) ->
            if (owner !== monitor || !recorder.isRecording) stopStream4Recording()
        }
        val active = playback != null || monitor != null
        if (active) ensureAudioDeviceCallback()
        val activeChanged = active != playbackWasActive
        if (activeChanged) {
            playbackWasActive = active
            if (active) {
                if (source?.excludeAppUid == false) {
                    if (state.value.tone) {
                        tone.close()
                        state.update { it.copy(tone = false) }
                    }
                    MimiWireRuntime.error("电脑回放已从手机媒体共享中排除，并已关闭本机测试音以防止回传")
                }
            }
        }
        val guarded = listener.hasActiveOrClosingPlayback()
        MimiWireRuntime.stream2Active = guarded
        if ((activeChanged || guarded != playbackWasGuarded) && engine != null && state.value.flow != StreamFlow.Starting) {
            applyVolume(captureMute)
        }
        playbackWasGuarded = guarded

        val before = state.value
        val state2 = listener.playbackState
        val state4 = listener.playbackState4
        val flow2 = playbackFlow(playback, state2, playbackError2)
        val flow4 = playbackFlow(monitor, state4, playbackError4)
        val configs = listener.streamConfigs()
        val config = listOf(1, 3, 2, 4).firstNotNullOfOrNull { configs[it]?.activeConfig } ?: StreamAudioConfig.DEFAULT
        state.update {
            it.copy(stream2Flow = flow2, stream2Meter = playback?.meter, stream2Stats = playback?.stats,
                stream4Flow = flow4, stream4Meter = monitor?.meter, stream4Stats = monitor?.stats,
                activeConfig = config, streamConfigs = configs)
        }
        if (activeChanged && foreground) refreshForeground()
        telemetry?.state("stream2_flow", before.stream2Flow.name, flow2.name, state2)
        telemetry?.state("stream4_flow", before.stream4Flow.name, flow4.name, state4)
        if (flow2 != before.stream2Flow || flow4 != before.stream4Flow) requestTileUpdate()
    }

    private fun playbackFlow(playback: PlaybackEngine?, playbackState: String, error: Boolean): StreamFlow =
        when {
            error -> StreamFlow.ErrorRecoverable
            playbackState == "waiting_auth" -> StreamFlow.WaitingAuth
            playback == null -> StreamFlow.Off
            playbackState == "capturing_silent" || playback.meter.silent -> StreamFlow.ActiveSilent
            else -> StreamFlow.ActiveAudible
        }

    private fun applyMuteSetting() {
        captureMute = state.value.mute
        if (engine == null) return
        if (state.value.mode == CaptureMode.RootSubmix) applyVolume(false)
        else if (state.value.flow != StreamFlow.Starting) applyVolume(captureMute)
    }

    private fun applyVolume(mute: Boolean) {
        muteCoordinator.applyForCapture(state.value.mode, mute, server?.hasActiveOrClosingPlayback() ?: false)
        publishSourceMute()
    }

    fun isSourceMutedByApp(): Boolean = muteCoordinator.isMuted

    internal fun reconcilePendingVolume() {
        muteCoordinator.reconcilePending()
        publishSourceMute()
        updateNotification()
    }

    internal fun confirmRestoreLegacyVolumeRecord() {
        muteCoordinator.confirmRestoreLegacyPending()
        publishSourceMute()
    }

    internal fun dismissLegacyVolumeRecord() {
        muteCoordinator.dismissLegacyPending()
        publishSourceMute()
    }

    private fun publishSourceMute() = state.update(muteCoordinator::dashboard)

    internal fun applySelectedPreset() {
        state.value.link.sessionGeneration?.let { server?.applySelectedPreset(it) }
        updatePlayback()
    }

    internal fun setPlaybackGain(streamId: Int, gain: Float) {
        server?.setPlaybackGain(streamId, gain)
    }

    internal fun setPlaybackMuted(streamId: Int, muted: Boolean) {
        server?.setPlaybackMuted(streamId, muted)
    }

    private fun linkChanged(link: LinkInfo) {
        val previous = state.value.link
        val changedSession = previous.sessionGeneration != link.sessionGeneration
        state.update { it.copy(link = link, stats = if (changedSession) null else it.stats,
            micPeerNotice = if (changedSession || link.state == "Disconnected") null else it.micPeerNotice) }
        telemetry?.state("link", previous.state, link.state, link.peer.orEmpty())
        setDiscoveryLock(link.state != "Connected")
        val scope = captureIntents.current?.session
        if (scope != null && server?.captureSession()?.generation != scope.generation) stopCapture(disconnected = true)
        if (link.state == "Disconnected") {
            if (state.value.mode == CaptureMode.SyntheticTone) stopCapture(disconnected = true)
            stopMicCapture(advertise = false)
        }
        if (changedSession || link.state == "Disconnected") {
            muteCoordinator.reconcilePending()
            publishSourceMute()
            MimiWireRuntime.refreshPairedPeers(this)
            updatePlayback()
        }
        updateNotification()
        requestTileUpdate()
    }

    private fun setAuth(next: CaptureAuth, detail: String = "") {
        val prior = state.value.auth
        state.update { it.copy(auth = next) }
        telemetry?.state("capture_auth", prior.name, next.name, detail)
    }

    private fun setFlow(next: StreamFlow, detail: String = "") {
        val prior = state.value.flow
        state.update { it.copy(flow = next) }
        telemetry?.state("stream_flow", prior.name, next.name, detail)
        if (next != prior) requestTileUpdate()
    }

    private fun requestTileUpdate() {
        runCatching { TileService.requestListeningState(this, ComponentName(this, MimiWireTileService::class.java)) }
    }

    @Suppress("DEPRECATION")
    private fun setWifiLock(enable: Boolean) {
        if (!enable) {
            wifiLock?.takeIf { it.isHeld }?.release()
            wifiLock = null
        } else if (wifiLock == null) {
            runCatching {
                wifiLock = wifi.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "MimiWire:lan").apply {
                    setReferenceCounted(false)
                    acquire()
                }
            }
        }
    }

    private fun setDiscoveryLock(enable: Boolean) {
        if (!enable) {
            discoveryLock?.takeIf { it.isHeld }?.release()
            discoveryLock = null
        } else if (discoveryLock == null) {
            runCatching {
                discoveryLock = wifi.createMulticastLock("MimiWire:discovery").apply {
                    setReferenceCounted(false)
                    acquire()
                }
            }
        }
    }

    private fun refreshForeground(
        projecting: Boolean = source != null,
        tonePlaying: Boolean = state.value.tone,
        microphone: Boolean = micEngine != null && !micSynthetic,
    ) {
        var types = ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
        if (projecting) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
        if (tonePlaying || playbackWasActive) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
        if (microphone) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
        if (foreground && types == foregroundTypes) return
        startForeground(NOTIFICATION, notification(), types)
        foreground = true
        foregroundTypes = types
    }

    private fun updateNotification() {
        if (foreground) getSystemService(NotificationManager::class.java).notify(NOTIFICATION, notification())
    }

    private fun notification(): Notification {
        val ui = computeNotificationUi(state.value, muteCoordinator.isMuted)
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val builder = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_mimiwire_status).setContentTitle("MimiWire").setContentText(ui.contentText)
            .setContentIntent(open).setOngoing(true).setOnlyAlertOnce(true)
        for ((label, command) in ui.actions) {
            builder.addAction(Notification.Action.Builder(null, label, notificationAction(command)).build())
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            builder.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE)
        }
        return builder.build()
    }

    private fun notificationAction(action: String) = PendingIntent.getService(this, 0,
        Intent(this, MimiWireService::class.java).setAction(action), PendingIntent.FLAG_IMMUTABLE)

    override fun onDestroy() {
        destroyed = true
        activeService = null
        main.removeCallbacks(poll)
        unregisterReceiver(noisyReceiver)
        if (btReceiverRegistered) {
            btReceiverRegistered = false
            runCatching { unregisterReceiver(btStateReceiver) }
        }
        if (audioDeviceCallbackRegistered) {
            audioDeviceCallbackRegistered = false
            runCatching { audioManager.unregisterAudioDeviceCallback(audioDeviceCallback) }
        }
        stopCapture(shuttingDown = true)
        stopMicCapture(refresh = false)
        stopStream4Recording()
        if (muteCoordinator.isMuted) applyVolume(false)
        runCatching { tone.close() }
        state.value.sas?.resolve(false)
        runCatching { server?.close() }
        server = null
        MimiWireRuntime.stream2Active = MimiWireServer.hasGlobalClosingPlayback()
        MimiWireRuntime.qr.clear()
        setWifiLock(false)
        setDiscoveryLock(false)
        telemetry?.close()
        stopForeground(STOP_FOREGROUND_REMOVE)
        state.update { muteCoordinator.dashboard(Dashboard(address = it.address, addresses = it.addresses,
            mute = it.mute, excludeSelf = it.excludeSelf, message = it.message, sourceMuteHint = it.sourceMuteHint,
            stream2Volume = it.stream2Volume, stream4Volume = it.stream4Volume, pairedPeers = it.pairedPeers,
            uiPreferences = it.uiPreferences, selectedPresetId = it.selectedPresetId, hasSavedPreset = it.hasSavedPreset,
            rootStatus = it.rootStatus,
            micPermissionGranted = it.micPermissionGranted, canRequestMicPermission = it.canRequestMicPermission,
            wavRecording = it.wavRecording)) }
        requestTileUpdate()
        super.onDestroy()
    }

    companion object {
        private const val CHANNEL = "mimiwire_share"
        private const val NOTIFICATION = 49160
        @Volatile internal var activeService: MimiWireService? = null
            private set
        private val recordingIds = AtomicLong()

        internal fun hasPendingRequest(id: String): Boolean = activeService?.let {
            it.captureIntents.matches(id, it.server?.captureSession())
        } == true

        internal fun startListening(context: Context) = dispatch(context, Commands.START_SERVER)
        internal fun allowOneSasAttempt(context: Context) = dispatch(context, Commands.ALLOW_ONE_SAS)

        internal fun resolveSasAttempt(attemptId: String, accepted: Boolean) {
            if (activeService?.server?.resolveSasAttempt(attemptId, accepted) != true) return
            MimiWireRuntime.state.update {
                val challenge = it.sas?.takeIf { sas -> sas.attemptId == attemptId }
                when {
                    challenge == null -> it
                    accepted -> it.copy(sasLocallyConfirmed = challenge.locallyConfirmed)
                    else -> it.copy(sas = null, sasLocallyConfirmed = false)
                }
            }
        }

        internal fun startS1Capture(excludeSelf: Boolean, mute: Boolean): ProjectionRequest? {
            val service = activeService
            if (service == null) MimiWireRuntime.error("请先连接电脑")
            return service?.startS1(excludeSelf, mute)
        }

        internal fun continueStandardCapture(): ProjectionRequest? = activeService?.requestStandardConsent()
        internal fun stopS1Capture() { activeService?.stopCapture() }
        internal fun cancelS1Consent(requestId: String) { activeService?.cancelProjection(requestId) }

        internal fun revokePeer(context: Context, fingerprint: String): Boolean = runCatching {
            val server = activeService?.server
            if (server != null) server.revokePeer(fingerprint) else {
                MimiWireRuntime.identityStore(context).revokePeer(fingerprint)
                MimiWireRuntime.qr.cancelFingerprint(fingerprint)
            }
            MimiWireRuntime.refreshPairedPeers(context)
        }.onFailure { MimiWireRuntime.error(it.message ?: "无法撤销配对") }.isSuccess

        internal fun forgetAllPeers(context: Context): Boolean = runCatching {
            val server = activeService?.server
            if (server != null) server.forgetPeers() else {
                MimiWireRuntime.identityStore(context).forgetPeers()
                MimiWireRuntime.qr.clear()
            }
            MimiWireRuntime.refreshPairedPeers(context)
        }.onFailure { MimiWireRuntime.error(it.message ?: "无法删除配对") }.isSuccess

        internal fun dispatch(context: Context, action: String, extras: Bundle? = null): Boolean {
            if (action == Commands.RECHECK_ROOT) {
                MimiWireRuntime.recheckRoot()
                return true
            }
            if (action == Commands.FORGET_PEERS) return forgetAllPeers(context)
            if (action == Commands.ARM_QR) {
                if (activeService?.server?.captureSession() != null) return false
                val qrJson = extras?.getString(Commands.QR_JSON) ?: return false
                val offer = MimiWireRuntime.qr.armJsonReturningOffer(qrJson) ?: return false
                if (!dispatch(context, Commands.QR_LISTEN)) {
                    MimiWireRuntime.qr.cancel(offer)
                    return false
                }
                return true
            }
            if (action == Commands.AUTO_SAS) {
                if (BuildConfig.DEBUG) {
                    MimiWireRuntime.autoSas = extras?.getBoolean("enabled") == true
                    if (MimiWireRuntime.autoSas) {
                        MimiWireRuntime.state.value.sas?.resolve(true)
                        MimiWireRuntime.state.update { it.copy(sas = null) }
                    }
                }
                return true
            }
            val launches = action in setOf(Commands.START_SERVER, Commands.QR_LISTEN, Commands.ALLOW_ONE_SAS,
                Commands.TONE_START, Commands.CAPTURE_START, Commands.MIC_START)
            val running = activeService != null
            if (!running && !launches) return action != Commands.PROJECTION_GRANTED
            val intent = Intent(context, MimiWireService::class.java).setAction(action)
            if (extras != null) intent.putExtras(extras)
            return runCatching {
                val component = if (running) context.startService(intent) else context.startForegroundService(intent)
                component != null
            }.getOrElse { false }
        }
    }
}
