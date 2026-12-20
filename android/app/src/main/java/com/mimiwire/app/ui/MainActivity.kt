package com.mimiwire.app.ui

import android.Manifest
import android.app.Activity
import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.app.StatusBarManager
import android.graphics.drawable.Icon
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.os.bundleOf
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.core.view.WindowCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import com.mimiwire.app.BuildConfig
import com.mimiwire.app.R
import com.mimiwire.app.service.Commands
import com.mimiwire.app.service.MimiWireRuntime
import com.mimiwire.app.service.MimiWireService
import com.mimiwire.app.service.StreamFlow
import com.mimiwire.app.service.AudioPresetId
import com.mimiwire.app.service.ProjectionRequest
import com.mimiwire.app.service.UiPreferences
import com.mimiwire.app.ui.theme.LocalMimiDark
import com.mimiwire.app.ui.theme.MimiWireTheme
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    private var pending: String? = null
    internal var aboutEasterEggShown = false
    private val notificationPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) {}
    private val microphonePermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        refreshMicPermission()
        if (allowed) launchProjection() else cancelProjection()
    }
    private var pendingMic: String? = null
    private val micStartPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        val processing = pendingMic
        pendingMic = null
        refreshMicPermission()
        if (allowed && processing != null) startMic(processing)
        else if (!allowed) MimiWireRuntime.error("未获得麦克风权限")
    }
    private val projectionConsent = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        val capture = pending ?: return@registerForActivityResult
        val grant = result.data
        if (result.resultCode != Activity.RESULT_OK || grant == null) {
            cancelProjection()
        } else {
            pending = null
            if (!MimiWireService.hasPendingRequest(capture)) return@registerForActivityResult
            if (!send(Commands.PROJECTION_GRANTED, bundleOf(Commands.REQUEST to capture,
                    Commands.RESULT to result.resultCode, Commands.GRANT to grant))) {
                MimiWireService.cancelS1Consent(capture)
            }
            if (!BuildConfig.DEBUG || intent.getStringExtra(Commands.ACTION) == null) askForNotifications()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        pending = savedInstanceState?.getString(Commands.REQUEST)
        pendingMic = savedInstanceState?.getString(Commands.MIC_PROCESSING)
        aboutEasterEggShown = savedInstanceState?.getBoolean("about_egg") == true
        MimiWireRuntime.readPreferences(this)
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.RESUMED) {
                MimiWireRuntime.state.map { it.projectionRequest }.distinctUntilChanged().collect {
                    it?.let(::requestConsent)
                }
            }
        }
        setContent {
            val state by MimiWireRuntime.state.collectAsState()
            MimiWireTheme(state.uiPreferences) {
                val dark = LocalMimiDark.current
                SideEffect {
                    WindowCompat.getInsetsController(window, window.decorView).apply {
                        isAppearanceLightStatusBars = !dark
                        isAppearanceLightNavigationBars = !dark
                    }
                }
                MimiWireScreen(state, this)
            }
        }
        if (savedInstanceState == null) handleAdb(intent) else intent.removeExtra(EXTRA_TILE_START)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleAdb(intent)
    }

    override fun onPostResume() {
        super.onPostResume()
        refreshMicPermission(resumed = true)
        MimiWireRuntime.reconcileSourceMute(this)
        MimiWireRuntime.refreshLocalAddresses()
        // The private alias is required because external apps can launch MainActivity itself.
        if (intent.`package` == packageName && intent.component == ComponentName(packageName, TILE_START_COMPONENT) &&
            intent.getBooleanExtra(EXTRA_TILE_START, false)) {
            intent.removeExtra(EXTRA_TILE_START)
            if (!MimiWireService.startListening(this)) MimiWireRuntime.error("无法启动监听")
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        pending?.let { outState.putString(Commands.REQUEST, it) }
        pendingMic?.let { outState.putString(Commands.MIC_PROCESSING, it) }
        outState.putBoolean("about_egg", aboutEasterEggShown)
        super.onSaveInstanceState(outState)
    }

    private fun handleAdb(intent: Intent) {
        if (!BuildConfig.DEBUG) return
        val action = intent.getStringExtra(Commands.ACTION) ?: return
        if (action == Commands.AUTO_SAS || action !in Commands.adb) return
        if (!MimiWireRuntime.consumeDebugToken(intent.getStringExtra(Commands.DEBUG_TOKEN))) return
        when {
            action == Commands.CAPTURE_START && intent.getStringExtra(Commands.SOURCE) != Commands.SYNTHETIC_TONE ->
                requestProjection(intent.getBooleanExtra(Commands.EXCLUDE_SELF, true),
                    intent.getBooleanExtra(Commands.MUTE_PHONE, MimiWireRuntime.state.value.mute))
            else -> send(action, intent.extras)
        }
    }

    private fun requestProjection(excludeSelf: Boolean, mute: Boolean) {
        if (pending != null) return
        val request = MimiWireService.startS1Capture(excludeSelf, mute)
        if (request == null) {
            val state = MimiWireRuntime.state.value
            if (state.flow == StreamFlow.Starting && state.mode != null) askForNotifications()
            return
        }
        requestConsent(request)
    }

    private fun requestConsent(request: ProjectionRequest) {
        if (pending != null || !MimiWireService.hasPendingRequest(request.requestId)) return
        pending = request.requestId
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED)
            launchProjection()
        else launchMicPermission { microphonePermission.launch(Manifest.permission.RECORD_AUDIO) }
    }

    private fun launchProjection() {
        val id = pending ?: return
        if (!MimiWireService.hasPendingRequest(id)) {
            pending = null
            return
        }
        val manager = getSystemService(MediaProjectionManager::class.java)
        runCatching { projectionConsent.launch(manager.createScreenCaptureIntent()) }.onFailure {
            cancelProjection()
            MimiWireRuntime.error(it.message ?: "无法打开捕获授权窗口")
        }
    }

    private fun cancelProjection() {
        val capture = pending ?: return
        pending = null
        MimiWireService.cancelS1Consent(capture)
    }

    override fun onDestroy() {
        if (isFinishing) cancelProjection()
        super.onDestroy()
    }

    private fun launchMicPermission(launch: () -> Unit) {
        getSharedPreferences("mimiwire_settings", MODE_PRIVATE).edit().putBoolean("asked_mic", true).apply()
        launch()
    }

    private fun refreshMicPermission(resumed: Boolean = false) {
        val asked = getSharedPreferences("mimiwire_settings", MODE_PRIVATE).getBoolean("asked_mic", false)
        MimiWireRuntime.refreshMicPermission(this,
            canRequest = !asked || shouldShowRequestPermissionRationale(Manifest.permission.RECORD_AUDIO), resumed = resumed)
    }

    private fun askForNotifications() {
        if (Build.VERSION.SDK_INT < 33 || pending != null ||
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) return
        val prefs = getSharedPreferences("mimiwire_settings", MODE_PRIVATE)
        if (prefs.getBoolean("asked_notifications", false)) return
        prefs.edit().putBoolean("asked_notifications", true).apply()
        notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
    }

    private fun startMic(processing: String) {
        send(Commands.MIC_START, bundleOf(Commands.SOURCE to Commands.MIC, Commands.MIC_PROCESSING to processing))
        askForNotifications()
    }

    internal fun listen(enabled: Boolean) {
        if (!enabled) send(Commands.STOP_SERVER)
        else if (MimiWireService.startListening(this)) askForNotifications()
        else MimiWireRuntime.error("无法启动监听")
    }

    internal fun allowSas() {
        if (MimiWireService.allowOneSasAttempt(this)) askForNotifications()
        else MimiWireRuntime.error("无法允许核对码")
    }

    internal fun decideSas(id: String, accepted: Boolean) = MimiWireService.resolveSasAttempt(id, accepted)

    internal fun capture(enabled: Boolean) {
        val state = MimiWireRuntime.state.value
        if (enabled) requestProjection(state.excludeSelf, state.mute) else MimiWireService.stopS1Capture()
    }

    internal fun continueCapture() {
        if (pending == null) MimiWireService.continueStandardCapture()?.let(::requestConsent)
    }

    internal fun mic(enabled: Boolean, processing: String) {
        if (!enabled) send(Commands.MIC_STOP)
        else if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) startMic(processing)
        else if (pendingMic == null) {
            pendingMic = processing
            launchMicPermission { micStartPermission.launch(Manifest.permission.RECORD_AUDIO) }
        }
    }

    internal fun refreshPermissionState() {
        refreshMicPermission()
        send(Commands.REFRESH_BT)
    }

    internal fun preferRoot(enabled: Boolean) = MimiWireRuntime.setPreferRootCapture(this, enabled)
    internal fun recheckRoot() = MimiWireRuntime.recheckRoot()
    internal fun updateAppearance(update: (UiPreferences) -> UiPreferences) = MimiWireRuntime.updateUiPreferences(this, update)
    internal fun setBackgroundGuideHidden(hidden: Boolean) =
        MimiWireRuntime.updateUiPreferences(this) { it.copy(hideBackgroundGuide = hidden) }
    internal fun confirmRestorePendingUnmute() = MimiWireRuntime.confirmRestorePendingUnmute(this)
    internal fun dismissPendingUnmute() = MimiWireRuntime.dismissPendingUnmute(this)
    internal fun restoreLegacyVolume() = MimiWireRuntime.confirmRestoreLegacyVolumeRecord(this)
    internal fun dismissLegacyVolume() = MimiWireRuntime.dismissLegacyVolumeRecord(this)
    internal fun sourceMute(enabled: Boolean) {
        MimiWireRuntime.setMute(this, enabled)
        send(Commands.SETTINGS_CHANGED)
    }
    internal fun tone(enabled: Boolean) {
        send(if (enabled) Commands.TONE_START else Commands.TONE_STOP)
        if (enabled) askForNotifications()
    }
    internal fun diagnostic(enabled: Boolean) {
        val state = MimiWireRuntime.state
        state.value = state.value.copy(excludeSelf = !enabled)
    }
    internal fun playbackMute(stream: Int, enabled: Boolean) {
        if (stream == 2) MimiWireRuntime.setStream2Muted(enabled) else MimiWireRuntime.setStream4Muted(enabled)
    }
    internal fun playbackVolume(stream: Int, gain: Float) {
        if (stream == 2) MimiWireRuntime.setStream2VolumeLive(gain) else MimiWireRuntime.setStream4VolumeLive(gain)
    }
    internal fun persistVolume(stream: Int) {
        if (stream == 2) MimiWireRuntime.persistStream2Volume(this) else MimiWireRuntime.persistStream4Volume(this)
    }
    internal fun stopPlayback(stream: Int) { send(if (stream == 2) Commands.STREAM2_STOP else Commands.STREAM4_STOP) }
    internal fun record(enabled: Boolean) { send(if (enabled) Commands.STREAM4_RECORD_START else Commands.STREAM4_RECORD_STOP) }
    internal fun stopAudio() {
        capture(false)
        mic(false, "voice")
        stopPlayback(2)
        stopPlayback(4)
        tone(false)
    }
    internal fun selectPreset(preset: AudioPresetId) { MimiWireRuntime.selectPreset(this, preset) }
    internal fun revokePeer(fingerprint: String) { MimiWireService.revokePeer(this, fingerprint) }
    internal fun forgetPeers() { MimiWireService.forgetAllPeers(this) }
    internal fun armQr(text: String) = MimiWireService.dispatch(this, Commands.ARM_QR, bundleOf(Commands.QR_JSON to text))

    internal fun requestTile() {
        if (Build.VERSION.SDK_INT >= 33) {
            getSystemService(StatusBarManager::class.java).requestAddTileService(
                ComponentName(this, "com.mimiwire.app.service.MimiWireTileService"), "MimiWire",
                Icon.createWithResource(this, R.drawable.ic_mimiwire_status), mainExecutor,
            ) {}
        }
    }

    private fun send(action: String, extras: Bundle? = null): Boolean {
        val started = MimiWireService.dispatch(this, action, extras)
        if (!started) MimiWireRuntime.error("无法启动音频共享服务")
        return started
    }

    companion object {
        internal const val EXTRA_TILE_START = "mimiwire_tile_start"
        internal const val TILE_START_COMPONENT = "com.mimiwire.app.ui.TileStartActivity"
    }
}
