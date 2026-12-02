package com.mimiwire.app.service

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.mimiwire.app.BuildConfig
import com.mimiwire.app.ui.MainActivity

internal object Commands {
    const val ACTION_CMD = "com.mimiwire.app.ACTION_CMD"
    const val ACTION = "action"
    const val START_SERVER = "start_server"
    const val STOP_SERVER = "stop_server"
    const val CAPTURE_START = "capture_start"
    const val ROOT_CAPTURE_START = "root_capture_start"
    const val RECHECK_ROOT = "recheck_root"
    const val CAPTURE_STOP = "capture_stop"
    const val REFRESH_BT = "refresh_bt"
    const val TONE_START = "tone_start"
    const val TONE_STOP = "tone_stop"
    const val AUTO_SAS = "auto_sas"
    const val ARM_QR = "arm_qr"
    const val QR_LISTEN = "qr_listen"
    const val MIC_START = "mic_start"
    const val MIC_STOP = "mic_stop"
    const val STREAM2_STOP = "stream2_stop"
    const val STREAM4_STOP = "stream4_stop"
    const val STREAM4_RECORD_START = "stream4_record_start"
    const val STREAM4_RECORD_STOP = "stream4_record_stop"
    const val CONFIG_PROPOSE = "config_propose"
    const val CAPTURE_WAITING = "capture_waiting"
    const val CAPTURE_CANCELLED = "capture_cancelled"
    const val PROJECTION_GRANTED = "projection_granted"
    const val TOGGLE_MUTE = "toggle_mute"
    const val SETTINGS_CHANGED = "settings_changed"
    const val FORGET_PEERS = "forget_peers"
    const val SOURCE = "source"
    const val MEDIA = "media"
    const val MIC = "mic"
    const val MIC_PROCESSING = "processing"
    const val QR_JSON = "qr_json"
    const val SYNTHETIC_TONE = "synthetic_tone"
    const val EXCLUDE_SELF = "exclude_self"
    const val MUTE_PHONE = "mute_phone"
    const val REQUEST = "capture_request"
    const val RESULT = "projection_result"
    const val GRANT = "projection_grant"
    const val DEBUG_TOKEN = "debug_token"
    val adb = setOf(START_SERVER, STOP_SERVER, CAPTURE_START, ROOT_CAPTURE_START, CAPTURE_STOP, TONE_START, TONE_STOP,
        AUTO_SAS, ARM_QR, MIC_START, MIC_STOP, STREAM2_STOP, STREAM4_STOP, STREAM4_RECORD_START, STREAM4_RECORD_STOP)
}

/** Declared only in debug builds and callable by adb shell via the platform DUMP permission. */
class CommandReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (!BuildConfig.DEBUG || intent.action != Commands.ACTION_CMD) return
        val action = intent.getStringExtra(Commands.ACTION) ?: return
        if (action !in Commands.adb) return
        val extras = intent.extras
        val needsActivity = action in setOf(Commands.CAPTURE_START, Commands.MIC_START) &&
            intent.getStringExtra(Commands.SOURCE) != Commands.SYNTHETIC_TONE
        if (needsActivity || !MimiWireService.dispatch(context, action, extras)) {
            if (action == Commands.AUTO_SAS) return
            context.startActivity(Intent(context, MainActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                if (extras != null) putExtras(extras)
                putExtra(Commands.DEBUG_TOKEN, MimiWireRuntime.issueDebugToken())
            })
        }
    }
}
