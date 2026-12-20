package com.mimiwire.app.service

internal object Commands {
    const val ACTION_CMD = "com.mimiwire.app.ACTION_CMD"
    const val ACTION = "action"
    const val START_SERVER = "start_server"
    const val ALLOW_ONE_SAS = "allow_one_sas"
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
    const val STOP_MIC = MIC_STOP
    const val STREAM2_STOP = "stream2_stop"
    const val STREAM4_STOP = "stream4_stop"
    const val STREAM2_VOLUME = "stream2_volume"
    const val STREAM4_VOLUME = "stream4_volume"
    const val VOLUME = "volume"
    const val STREAM4_RECORD_START = "stream4_record_start"
    const val STREAM4_RECORD_STOP = "stream4_record_stop"
    const val CONFIG_PROPOSE = "config_propose"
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
    val adb = setOf(START_SERVER, ALLOW_ONE_SAS, STOP_SERVER, CAPTURE_START, ROOT_CAPTURE_START, CAPTURE_STOP, TONE_START, TONE_STOP,
        AUTO_SAS, ARM_QR, MIC_START, MIC_STOP, STREAM2_STOP, STREAM4_STOP, STREAM2_VOLUME, STREAM4_VOLUME,
        STREAM4_RECORD_START, STREAM4_RECORD_STOP)

    fun opensSasWindow(action: String) = action == ALLOW_ONE_SAS
}
