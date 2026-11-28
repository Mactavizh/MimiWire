package com.mimiwire.spike

import android.content.Context
import android.os.SystemClock
import android.util.Log
import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONObject
import java.io.File
import java.time.Instant
import kotlin.math.log10

internal object SpikeState {
    val tone = MutableStateFlow("Stopped")
    val tonePlaying = MutableStateFlow(false)
    val capture = MutableStateFlow("Stopped")
    val bluetooth = MutableStateFlow("Stopped")
    val root = MutableStateFlow("Ready")
    val commandError = MutableStateFlow("")
}

internal object Cmd {
    const val BROADCAST = "com.mimiwire.spike.ACTION_CMD"
    const val ACTION = "action"
    const val SECONDS = "seconds"
    const val EXCLUDE_SELF = "exclude_self"
    const val PROJECTION_DATA = "projection_data"
    const val TONE_START = "tone_start"
    const val TONE_STOP = "tone_stop"
    const val CAPTURE_START = "capture_start"
    const val CAPTURE_STOP = "capture_stop"
    const val BT_START = "bt_start"
    const val BT_STOP = "bt_stop"
    const val ROOT_PROBE = "root_probe"

    fun normalize(action: String?) = action?.lowercase()?.replace('-', '_')
}

internal fun event(name: String) = JSONObject()
    .put("event", name)
    .put("timestamp_utc", Instant.now().toString())
    .put("mono_us", SystemClock.elapsedRealtimeNanos() / 1_000)

internal fun logJson(json: JSONObject) {
    Log.i("MW_SPIKE", json.toString())
}

internal fun Context.captureLog(json: JSONObject) {
    logJson(json)
    try {
        val directory = getExternalFilesDir(null) ?: error("External files directory unavailable")
        synchronized(captureLogLock) {
            File(directory, "s1_capture.jsonl").appendText(json.toString() + "\n")
        }
    } catch (error: Exception) {
        Log.e("MW_SPIKE", "Unable to append s1_capture.jsonl", error)
    }
}

internal fun rmsDbfs(squareSum: Double, samples: Long): Double? =
    if (samples > 0 && squareSum > 0.0) 10.0 * log10(squareSum / samples) else null

private val captureLogLock = Any()
