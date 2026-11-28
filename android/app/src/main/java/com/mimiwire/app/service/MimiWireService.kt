package com.mimiwire.app.service

import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.AudioManager
import android.media.projection.MediaProjectionManager
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import com.mimiwire.app.BuildConfig
import com.mimiwire.app.R
import com.mimiwire.app.audio.CaptureEngine
import com.mimiwire.app.audio.CaptureMeter
import com.mimiwire.app.audio.IAudioSource
import com.mimiwire.app.audio.MediaProjectionAudioSource
import com.mimiwire.app.audio.SyntheticToneAudioSource
import com.mimiwire.app.audio.ToneGenerator
import com.mimiwire.app.crypto.FileIdentityStore
import com.mimiwire.app.crypto.QrPairing
import com.mimiwire.app.crypto.SasChallenge
import com.mimiwire.app.net.LinkInfo
import com.mimiwire.app.net.LinkStats
import com.mimiwire.app.net.MimiWireServer
import com.mimiwire.app.net.ShareStatus
import com.mimiwire.app.telemetry.JsonlTelemetryWriter
import com.mimiwire.app.ui.MainActivity
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import java.net.Inet4Address
import java.net.NetworkInterface
import java.security.SecureRandom
import java.util.Base64

internal enum class CaptureAuth { NotRequested, AwaitingUserConsent, Authorized, RevokedBySystem, Denied }
internal enum class StreamFlow { Off, WaitingAuth, Starting, ActiveSilent, ActiveAudible, ErrorRecoverable }
internal enum class CaptureMode { Media, SyntheticTone }

internal data class Dashboard(
    val listening: Boolean = false,
    val link: LinkInfo = LinkInfo(),
    val address: String = "127.0.0.1",
    val auth: CaptureAuth = CaptureAuth.NotRequested,
    val flow: StreamFlow = StreamFlow.Off,
    val mode: CaptureMode? = null,
    val meter: CaptureMeter? = null,
    val tone: Boolean = false,
    val mute: Boolean = false,
    val excludeSelf: Boolean = true,
    val sas: SasChallenge? = null,
    val stats: LinkStats? = null,
    val message: String? = null,
)

internal object MimiWireRuntime {
    private const val PENDING_RESTORE_VOLUME = "pending_restore_volume"
    private val tokenGuard = Any()
    private val tokenRandom = SecureRandom()
    private val debugTokens = ArrayDeque<String>(16)
    val state = MutableStateFlow(Dashboard())
    val qr = QrPairing()
    var autoSas = false
    // Stream 2 playback enters here when the Phase 2 render pipeline is added.
    val stream2Active: Boolean get() = false

    private fun prefs(context: Context) = context.getSharedPreferences("mimiwire_settings", Context.MODE_PRIVATE)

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
        if (!MimiWireService.isRunning()) reconcilePendingVolume(context)
        state.update { it.copy(mute = prefs(context).getBoolean(Commands.MUTE_PHONE, false)) }
    }

    fun savePendingVolume(context: Context, volume: Int) {
        prefs(context).edit().putInt(PENDING_RESTORE_VOLUME, volume).commit()
    }

    fun clearPendingVolume(context: Context) {
        prefs(context).edit().remove(PENDING_RESTORE_VOLUME).commit()
    }

    fun reconcilePendingVolume(context: Context) {
        val preferences = prefs(context)
        val pending = preferences.getInt(PENDING_RESTORE_VOLUME, -1)
        if (pending < 0) return
        val audioManager = context.getSystemService(AudioManager::class.java)
        runCatching {
            val max = audioManager.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
            audioManager.setStreamVolume(AudioManager.STREAM_MUSIC, pending.coerceIn(0, max), 0)
        }
        preferences.edit().remove(PENDING_RESTORE_VOLUME).commit()
    }

    fun setMute(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(Commands.MUTE_PHONE, enabled).apply()
        state.update { it.copy(mute = enabled) }
    }

    fun error(message: String) { state.update { it.copy(message = message) } }
}

class MimiWireService : Service() {
    private val main = Handler(Looper.getMainLooper())
    private val state = MimiWireRuntime.state
    private val tone = ToneGenerator()
    private val identity by lazy { FileIdentityStore(filesDir.toPath()) }
    private val audio by lazy { getSystemService(AudioManager::class.java) }
    private val wifi by lazy { applicationContext.getSystemService(WifiManager::class.java) }
    private var wifiLock: WifiManager.WifiLock? = null
    private var discoveryLock: WifiManager.MulticastLock? = null
    private var telemetry: JsonlTelemetryWriter? = null
    private var server: MimiWireServer? = null
    private var source: MediaProjectionAudioSource? = null
    private var engine: CaptureEngine? = null
    private var request: String? = null
    private var nextGeneration = 0L
    private var captureMute = false
    private var savedVolume: Int? = null
    private var foreground = false
    private var ticks = 0

    private val poll = object : Runnable {
        override fun run() {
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
            if (++ticks % 10 == 0) {
                server?.keepalive()
                val stats = server?.stats()
                state.update { it.copy(stats = stats, address = localAddress()) }
                if (stats != null && capture != null && server?.streamTarget?.generation == capture.generation)
                    telemetry?.metrics(stats, capture.meter)
            }
            main.postDelayed(this, 100)
        }
    }

    override fun onCreate() {
        super.onCreate()
        MimiWireRuntime.reconcilePendingVolume(this)
        running = true
        pendingRequestId = null
        MimiWireRuntime.readPreferences(this)
        telemetry = getExternalFilesDir(null)?.let(::JsonlTelemetryWriter)
        getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel(CHANNEL, "MimiWire 音频共享", NotificationManager.IMPORTANCE_LOW))
        main.postDelayed(poll, 100)
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val action = intent?.action ?: return START_NOT_STICKY
        try {
            when (action) {
                Commands.START_SERVER -> startServer()
                Commands.STOP_SERVER -> stopSelf()
                Commands.CAPTURE_WAITING -> {
                    startServer()
                    request = intent.getStringExtra(Commands.REQUEST)
                    pendingRequestId = request
                    if (engine == null) {
                        setAuth(CaptureAuth.AwaitingUserConsent)
                        setFlow(StreamFlow.WaitingAuth)
                        server?.updateShare(ShareStatus(null, "waiting_auth", "awaiting_consent"))
                    }
                }
                Commands.CAPTURE_CANCELLED -> if (request == intent.getStringExtra(Commands.REQUEST)) {
                    request = null
                    pendingRequestId = null
                    if (engine == null) {
                        setAuth(CaptureAuth.Denied, "consent_denied")
                        setFlow(StreamFlow.WaitingAuth)
                    }
                }
                Commands.PROJECTION_GRANTED -> beginProjection(intent)
                Commands.CAPTURE_START -> if (BuildConfig.DEBUG &&
                    intent.getStringExtra(Commands.SOURCE) == Commands.SYNTHETIC_TONE) {
                    startServer()
                    beginCapture(SyntheticToneAudioSource(), CaptureMode.SyntheticTone,
                        intent.getBooleanExtra(Commands.MUTE_PHONE, state.value.mute))
                }
                Commands.CAPTURE_STOP -> stopCapture()
                Commands.TONE_START -> {
                    startServer()
                    refreshForeground(tonePlaying = true)
                    tone.start()
                    state.update { it.copy(tone = true) }
                }
                Commands.TONE_STOP -> {
                    tone.close()
                    state.update { it.copy(tone = false) }
                    if (foreground) refreshForeground()
                }
                Commands.TOGGLE_MUTE -> {
                    MimiWireRuntime.setMute(this, if (engine == null) !state.value.mute else !captureMute)
                    applyMuteSetting()
                }
                Commands.SETTINGS_CHANGED -> applyMuteSetting()
                Commands.FORGET_PEERS -> if (server == null) identity.forgetPeers() else server?.forgetPeers()
            }
            updateNotification()
        } catch (error: Exception) {
            MimiWireRuntime.error(error.message ?: "MimiWire 启动失败")
            if (action == Commands.PROJECTION_GRANTED || action == Commands.CAPTURE_START)
                stopCapture(error = true)
            if (server == null) stopSelf()
            if (action == Commands.TONE_START && foreground) refreshForeground()
        }
        return START_NOT_STICKY
    }

    private fun startServer() {
        if (server != null) return
        refreshForeground()
        state.update { it.copy(listening = true, message = null, address = localAddress()) }
        lateinit var listener: MimiWireServer
        listener = MimiWireServer(identity, MimiWireRuntime.qr, Build.MODEL, BuildConfig.VERSION_NAME,
            onLink = { link -> main.post { if (server === listener) linkChanged(link) } },
            onSas = { challenge -> main.post {
                if (server === listener) {
                    if (BuildConfig.DEBUG && MimiWireRuntime.autoSas) challenge?.resolve(true)
                    else state.update { it.copy(sas = challenge) }
                }
            } },
            onLanStreaming = { enable -> main.post { if (server === listener) setWifiLock(enable) } },
            onFailure = { reason -> main.post {
                if (server === listener) {
                    MimiWireRuntime.error(reason)
                    stopSelf()
                }
            } },
            onPeerStreamStop = { streamId, reason -> main.post {
                if (server === listener && streamId == 1) {
                    stopCapture(peerStopReason = reason)
                    updateNotification()
                }
            } })
        listener.start()
        server = listener
        setDiscoveryLock(true)
    }

    private fun beginProjection(intent: Intent) {
        val incoming = intent.getStringExtra(Commands.REQUEST) ?: return
        if (request != incoming) {
            MimiWireRuntime.error("授权已过期，请重新点击开始音频共享")
            return
        }
        @Suppress("DEPRECATION")
        val grant = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(Commands.GRANT, Intent::class.java)
            else intent.getParcelableExtra(Commands.GRANT)
        val result = intent.getIntExtra(Commands.RESULT, Activity.RESULT_CANCELED)
        if (grant == null || result != Activity.RESULT_OK) return
        if (engine != null) stopCapture()
        request = null
        pendingRequestId = null
        refreshForeground(projecting = true)
        val manager = getSystemService(MediaProjectionManager::class.java)
        val projection = checkNotNull(manager.getMediaProjection(result, grant))
        val captureSource = try {
            MediaProjectionAudioSource(projection, intent.getBooleanExtra(Commands.EXCLUDE_SELF, true),
                MimiWireRuntime.stream2Active, main) {
                stopCapture(revoked = true)
            }
        } catch (error: Exception) {
            projection.stop()
            throw error
        }
        source = captureSource
        beginCapture(captureSource, CaptureMode.Media, intent.getBooleanExtra(Commands.MUTE_PHONE, state.value.mute))
    }

    private fun beginCapture(input: IAudioSource, mode: CaptureMode, mute: Boolean) {
        if (engine != null) stopCapture()
        val listener = checkNotNull(server)
        val generation = ++nextGeneration
        captureMute = mute
        val meter = CaptureMeter()
        state.update { it.copy(mode = mode, meter = meter, message = null) }
        if (mode == CaptureMode.Media) setAuth(CaptureAuth.Authorized) else setAuth(CaptureAuth.NotRequested)
        setFlow(StreamFlow.Starting)
        lateinit var capture: CaptureEngine
        capture = CaptureEngine(generation, input, listener, meter,
            onStarted = { main.post {
                if (engine === capture) {
                    applyVolume(captureMute)
                    setFlow(StreamFlow.ActiveAudible)
                    sendCaptureState(generation, false)
                    updateNotification()
                }
            } },
            onError = { message -> main.post {
                if (engine === capture) {
                    MimiWireRuntime.error(message)
                    stopCapture(error = true)
                }
            } })
        engine = capture
        capture.start()
    }

    private fun sendCaptureState(generation: Long, silent: Boolean) {
        val detail = if (state.value.mode == CaptureMode.SyntheticTone) "synthetic_tone" else "media_projection"
        server?.updateShare(ShareStatus(generation, if (silent) "capturing_silent" else "active", detail))
    }

    private fun stopCapture(
        revoked: Boolean = false,
        error: Boolean = false,
        shuttingDown: Boolean = false,
        peerStopReason: String? = null,
    ) {
        val capture = engine
        val media = source
        val waiting = request != null || state.value.flow == StreamFlow.WaitingAuth
        if (capture == null && media == null && !waiting && !error) return
        request = null
        pendingRequestId = null
        engine = null
        source = null
        capture?.close()
        val detail = when {
            revoked -> "projection_stopped"
            error -> "capture_error"
            !peerStopReason.isNullOrBlank() -> peerStopReason
            else -> "user_stop"
        }
        val stopReason = when {
            revoked -> "auth_revoked"
            error -> "error"
            !peerStopReason.isNullOrBlank() -> peerStopReason
            else -> "user_stop"
        }
        val status = if (revoked) ShareStatus(null, "waiting_auth", detail, "auth_revoked")
            else ShareStatus(null, "stopped", detail, stopReason)
        server?.updateShare(status)
        setWifiLock(false)
        runCatching { media?.detach() }
        applyVolume(false)
        state.update {
            it.copy(
                mode = null,
                meter = null,
                message = if (peerStopReason == "endpoint_lost") "电脑输出设备已断开，共享已停止" else it.message,
            )
        }
        setAuth(if (revoked) CaptureAuth.RevokedBySystem else CaptureAuth.NotRequested, detail)
        setFlow(when {
            revoked -> StreamFlow.WaitingAuth
            error -> StreamFlow.ErrorRecoverable
            else -> StreamFlow.Off
        }, detail)
        if (!shuttingDown && foreground) refreshForeground()
    }

    private fun applyMuteSetting() {
        if (engine == null) return
        captureMute = state.value.mute
        if (state.value.flow != StreamFlow.Starting) applyVolume(captureMute)
    }

    private fun applyVolume(mute: Boolean) {
        try {
            if (mute && savedVolume == null) {
                val current = audio.getStreamVolume(AudioManager.STREAM_MUSIC)
                MimiWireRuntime.savePendingVolume(this, current)
                try {
                    audio.setStreamVolume(AudioManager.STREAM_MUSIC, 0, 0)
                    savedVolume = current
                } catch (error: SecurityException) {
                    MimiWireRuntime.clearPendingVolume(this)
                    throw error
                }
            } else if (!mute) {
                val previous = savedVolume ?: return
                val max = audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
                audio.setStreamVolume(AudioManager.STREAM_MUSIC, previous.coerceIn(0, max), 0)
                savedVolume = null
                MimiWireRuntime.clearPendingVolume(this)
            }
        } catch (_: SecurityException) {
            MimiWireRuntime.error("Android 未允许调整媒体音量")
        }
    }

    private fun linkChanged(link: LinkInfo) {
        val previous = state.value.link
        state.update { it.copy(link = link, stats = if (link.state == "Disconnected") null else it.stats) }
        telemetry?.state("link", previous.state, link.state, link.peer.orEmpty())
        setDiscoveryLock(link.state != "Connected")
        if (link.state == "Disconnected" && previous.state == "Connected" && engine != null) stopCapture()
        updateNotification()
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

    private fun refreshForeground(projecting: Boolean = source != null, tonePlaying: Boolean = state.value.tone) {
        var types = ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
        if (projecting) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
        if (tonePlaying) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
        startForeground(NOTIFICATION, notification(), types)
        foreground = true
    }

    private fun updateNotification() {
        if (foreground) getSystemService(NotificationManager::class.java).notify(NOTIFICATION, notification())
    }

    private fun notification(): Notification {
        val dashboard = state.value
        val detail = when {
            dashboard.flow == StreamFlow.WaitingAuth -> "等待授权"
            dashboard.mode == CaptureMode.SyntheticTone -> "440 Hz 合成测试音共享"
            dashboard.mode == CaptureMode.Media ->
                (dashboard.link.mode?.let { if (dashboard.link.udpBound) "局域网" else if (it.telemetry == "usb_adb") "USB · ADB" else "局域网" }
                    ?: "等待电脑连接") + " · 媒体音频共享"
            dashboard.tone -> "440 Hz 本机测试音"
            dashboard.link.peer != null -> "已连接 ${dashboard.link.peer}"
            else -> "等待电脑连接"
        }
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val builder = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_mimiwire).setContentTitle("MimiWire").setContentText(detail)
            .setContentIntent(open).setOngoing(true).setOnlyAlertOnce(true)
            .addAction(Notification.Action.Builder(null, if (savedVolume != null) "取消静音" else "静音",
                notificationAction(1, Commands.TOGGLE_MUTE)).build())
            .addAction(Notification.Action.Builder(null, "停止", notificationAction(2, Commands.STOP_SERVER)).build())
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            builder.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE)
        }
        return builder.build()
    }

    private fun notificationAction(id: Int, action: String) = PendingIntent.getService(this, id,
        Intent(this, MimiWireService::class.java).setAction(action), PendingIntent.FLAG_IMMUTABLE)

    override fun onDestroy() {
        running = false
        pendingRequestId = null
        main.removeCallbacks(poll)
        stopCapture(shuttingDown = true)
        applyVolume(false)
        runCatching { tone.close() }
        state.value.sas?.resolve(false)
        runCatching { server?.close() }
        server = null
        MimiWireRuntime.qr.clear()
        setWifiLock(false)
        setDiscoveryLock(false)
        telemetry?.close()
        stopForeground(STOP_FOREGROUND_REMOVE)
        state.update { Dashboard(mute = it.mute, excludeSelf = it.excludeSelf, message = it.message) }
        super.onDestroy()
    }

    companion object {
        private const val CHANNEL = "mimiwire_share"
        private const val NOTIFICATION = 49160
        @Volatile private var running = false
        @Volatile private var pendingRequestId: String? = null

        internal fun isRunning(): Boolean = running
        internal fun hasPendingRequest(id: String): Boolean = running && pendingRequestId == id

        internal fun dispatch(context: Context, action: String, extras: Bundle? = null): Boolean {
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
            val launches = action in setOf(Commands.START_SERVER, Commands.TONE_START,
                Commands.CAPTURE_WAITING, Commands.CAPTURE_START)
            if (!running && action == Commands.FORGET_PEERS) {
                MimiWireRuntime.qr.clear()
                runCatching { FileIdentityStore(context.filesDir.toPath()).forgetPeers() }
                    .onFailure { MimiWireRuntime.error(it.message ?: "无法删除配对") }
                return true
            }
            if (!running && !launches) return action != Commands.PROJECTION_GRANTED
            val intent = Intent(context, MimiWireService::class.java).setAction(action)
            if (extras != null) intent.putExtras(extras)
            return runCatching {
                if (running) context.startService(intent) else context.startForegroundService(intent)
                true
            }.getOrElse { false }
        }

        private fun localAddress(): String = runCatching {
            NetworkInterface.getNetworkInterfaces().toList().asSequence().filter { it.isUp && !it.isLoopback }
                .flatMap { it.inetAddresses.toList().asSequence() }.filterIsInstance<Inet4Address>()
                .firstOrNull { !it.isLoopbackAddress && !it.isLinkLocalAddress }?.hostAddress
        }.getOrNull() ?: "127.0.0.1"
    }
}
