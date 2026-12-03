package com.mimiwire.app.ui

import android.Manifest
import android.app.Activity
import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.os.bundleOf
import com.mimiwire.app.BuildConfig
import com.mimiwire.app.service.Commands
import com.mimiwire.app.service.MimiWireRuntime
import com.mimiwire.app.service.MimiWireService
import java.util.UUID

class MainActivity : ComponentActivity() {
    private data class CaptureRequest(val id: String, val excludeSelf: Boolean, val mute: Boolean)

    private var pending: CaptureRequest? = null
    private val notificationPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) {}
    private val bluetoothPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) send(Commands.REFRESH_BT)
    }
    private val microphonePermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) launchProjection() else cancelProjection()
    }
    private var pendingMic: String? = null
    private val micStartPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        val processing = pendingMic
        pendingMic = null
        if (allowed && processing != null) startMic(processing)
        else if (!allowed) MimiWireRuntime.error("麦克风权限未授予，请在系统设置中开启")
    }
    private val projectionConsent = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        val capture = pending ?: return@registerForActivityResult
        val grant = result.data
        if (result.resultCode != Activity.RESULT_OK || grant == null) {
            cancelProjection()
        } else {
            pending = null
            if (!MimiWireService.hasPendingRequest(capture.id)) {
                MimiWireRuntime.error("授权期间服务已重置，请重新点击开始音频共享")
                return@registerForActivityResult
            }
            send(Commands.PROJECTION_GRANTED, bundleOf(Commands.REQUEST to capture.id,
                Commands.RESULT to result.resultCode, Commands.GRANT to grant,
                Commands.EXCLUDE_SELF to capture.excludeSelf, Commands.MUTE_PHONE to capture.mute))
            if (!BuildConfig.DEBUG || intent.getStringExtra(Commands.ACTION) == null) askForNotifications()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        savedInstanceState?.getString(Commands.REQUEST)?.let {
            pending = CaptureRequest(it, savedInstanceState.getBoolean(Commands.EXCLUDE_SELF, true),
                savedInstanceState.getBoolean(Commands.MUTE_PHONE))
        }
        pendingMic = savedInstanceState?.getString(Commands.MIC_PROCESSING)
        MimiWireRuntime.readPreferences(this)
        setContent {
            MimiWireTheme {
                MimiWireScreen(
                    runtime = MimiWireRuntime.state,
                    onListen = { enabled ->
                        send(if (enabled) Commands.START_SERVER else Commands.STOP_SERVER)
                        if (enabled) askForNotifications()
                    },
                    onCapture = { enabled ->
                        val state = MimiWireRuntime.state.value
                        if (enabled) requestProjection(state.excludeSelf, state.mute)
                        else {
                            pending = null
                            send(Commands.CAPTURE_STOP)
                        }
                    },
                    onRootCapture = { enabled ->
                        if (enabled) {
                            send(Commands.ROOT_CAPTURE_START)
                            askForNotifications()
                        } else {
                            pending = null
                            send(Commands.CAPTURE_STOP)
                        }
                    },
                    onRecheckRoot = { send(Commands.RECHECK_ROOT) },
                    onBluetoothPermission = {
                        if (Build.VERSION.SDK_INT >= 31 &&
                            checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED) {
                            bluetoothPermission.launch(Manifest.permission.BLUETOOTH_CONNECT)
                        } else {
                            send(Commands.REFRESH_BT)
                        }
                    },
                    onMute = { enabled ->
                        MimiWireRuntime.setMute(this, enabled)
                        send(Commands.SETTINGS_CHANGED)
                    },
                    onRestoreLegacyVolume = { MimiWireRuntime.confirmRestoreLegacyVolumeRecord(this) },
                    onDismissLegacyVolume = { MimiWireRuntime.dismissLegacyVolumeRecord(this) },
                    onTone = { enabled ->
                        send(if (enabled) Commands.TONE_START else Commands.TONE_STOP)
                        if (enabled) askForNotifications()
                    },
                    onDiagnostic = { enabled ->
                        MimiWireRuntime.state.value = MimiWireRuntime.state.value.copy(excludeSelf = !enabled)
                    },
                    onQr = ::armQr,
                    onMic = { enabled, processing ->
                        if (!enabled) send(Commands.MIC_STOP)
                        else if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) startMic(processing)
                        else { pendingMic = processing; micStartPermission.launch(Manifest.permission.RECORD_AUDIO) }
                    },
                    onStream2Mute = MimiWireRuntime::setStream2Muted,
                    onStream2Volume = MimiWireRuntime::setStream2VolumeLive,
                    onStream2VolumeFinished = { MimiWireRuntime.persistStream2Volume(this) },
                    onStream2Stop = { send(Commands.STREAM2_STOP) },
                    onStream4Mute = MimiWireRuntime::setStream4Muted,
                    onStream4Volume = MimiWireRuntime::setStream4VolumeLive,
                    onStream4VolumeFinished = { MimiWireRuntime.persistStream4Volume(this) },
                    onStream4Stop = { send(Commands.STREAM4_STOP) },
                    onStream4Record = { enabled -> send(if (enabled) Commands.STREAM4_RECORD_START else Commands.STREAM4_RECORD_STOP) },
                    onPreset = { id, config -> send(Commands.CONFIG_PROPOSE, bundleOf(
                        "stream_id" to id, "codec" to config.codec, "mode" to config.opusApp,
                        "frame_ms" to config.frameMs, "bitrate_kbps" to config.bitrateKbps, "red_depth" to config.redDepth)) },
                    onForgetPeers = { send(Commands.FORGET_PEERS) },
                )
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
        MimiWireRuntime.reconcilePendingVolumeIfNotMuted(this)
        MimiWireRuntime.refreshLocalAddresses()
        // The private alias is required because external apps can launch MainActivity itself.
        if (intent.`package` == packageName && intent.component == ComponentName(packageName, TILE_START_COMPONENT) &&
            intent.getBooleanExtra(EXTRA_TILE_START, false)) {
            intent.removeExtra(EXTRA_TILE_START)
            send(Commands.START_SERVER)
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        pending?.let {
            outState.putString(Commands.REQUEST, it.id)
            outState.putBoolean(Commands.EXCLUDE_SELF, it.excludeSelf)
            outState.putBoolean(Commands.MUTE_PHONE, it.mute)
        }
        pendingMic?.let { outState.putString(Commands.MIC_PROCESSING, it) }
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
            action == Commands.CAPTURE_STOP || action == Commands.STOP_SERVER -> {
                pending = null
                send(action, intent.extras)
            }
            else -> send(action, intent.extras)
        }
    }

    private fun requestProjection(excludeSelf: Boolean, mute: Boolean) {
        if (pending != null) return
        val capture = CaptureRequest(UUID.randomUUID().toString(), excludeSelf, mute)
        pending = capture
        if (!send(Commands.CAPTURE_WAITING, bundleOf(Commands.REQUEST to capture.id))) {
            pending = null
            return
        }
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED)
            launchProjection()
        else microphonePermission.launch(Manifest.permission.RECORD_AUDIO)
    }

    private fun launchProjection() {
        if (pending == null) return
        val manager = getSystemService(MediaProjectionManager::class.java)
        projectionConsent.launch(manager.createScreenCaptureIntent())
    }

    private fun cancelProjection() {
        val capture = pending ?: return
        pending = null
        send(Commands.CAPTURE_CANCELLED, bundleOf(Commands.REQUEST to capture.id))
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

    private fun armQr(text: String) = send(Commands.ARM_QR, bundleOf(Commands.QR_JSON to text))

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
