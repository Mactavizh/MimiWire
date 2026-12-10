package com.mimiwire.app.ui

import android.os.SystemClock
import androidx.compose.runtime.*
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.mimiwire.app.net.LinkChannel
import com.mimiwire.app.service.AudioPresetId
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.StreamFlow
import kotlinx.coroutines.delay
import kotlin.math.roundToInt

internal val Dashboard.connected get() = link.state == "Connected"
internal val Dashboard.peerName get() = link.peerFingerprint?.let { fingerprint ->
    pairedPeers.firstOrNull { it.fingerprint == fingerprint }?.displayName
}?.takeIf(String::isNotBlank) ?: link.peer?.takeIf(String::isNotBlank) ?: "电脑"
internal val Dashboard.currentChannel get() = link.channel ?: when (link.telemetry) {
    "usb_adb" -> LinkChannel.USB
    "bt_rfcomm" -> LinkChannel.BLUETOOTH
    "lan_udp" -> LinkChannel.NETWORK
    else -> null
}
internal val LinkChannel.label get() = when (this) {
    LinkChannel.USB -> "USB"
    LinkChannel.LAN -> "局域网"
    LinkChannel.BLUETOOTH -> "蓝牙"
    LinkChannel.USB_TETHER -> "USB 共享"
    LinkChannel.NETWORK -> "网络连接"
}
internal val StreamFlow.active get() = this == StreamFlow.ActiveSilent || this == StreamFlow.ActiveAudible
internal val StreamFlow.running get() = active || this == StreamFlow.Starting
internal val Dashboard.activeCount get() = listOf(flow, stream2Flow, micFlow, stream4Flow).count { it.active }
internal val Dashboard.audioBusy get() =
    listOf(flow, stream2Flow, micFlow, stream4Flow).any { it.running || it == StreamFlow.WaitingAuth } || tone

internal fun streamName(id: Int) = when (id) {
    1 -> "手机声音"
    2 -> "电脑声音"
    3 -> "手机麦克风"
    else -> "电脑麦克风"
}

internal val AudioPresetId.label get() = when (this) {
    AudioPresetId.BALANCED -> "均衡"
    AudioPresetId.LOW_LATENCY -> "超低延迟"
    AudioPresetId.HIGH_FIDELITY -> "高保真"
    AudioPresetId.PCM -> "PCM"
    AudioPresetId.BLUETOOTH -> "蓝牙抗卡顿"
}

internal val LocalPageVisible = staticCompositionLocalOf { true }

internal data class Latency(val ms: Double, val streamId: Int? = null) {
    val text get() = if (streamId == null) "网络 ${ms.roundToInt()} ms" else "≈ ${ms.roundToInt()} ms"
}

internal fun Dashboard.latency(): Latency? {
    if (!connected) return null
    val rtt = stats?.rttUs?.takeIf { it >= 0 }?.div(1000.0) ?: return null
    val receiver = when {
        stream2Flow.active && stream2Stats != null -> 2 to stream2Stats
        stream4Flow.active && stream4Stats != null -> 4 to stream4Stats
        else -> null
    }
    val buffer = receiver?.second?.actualBufMs?.takeIf { it.isFinite() && it >= 0 }
    return if (buffer == null) Latency(rtt) else Latency(rtt + buffer, receiver.first)
}

@Composable
internal fun rememberHeroLatency(state: Dashboard, visible: Boolean): Latency? {
    val reading = state.latency()
    val latest by rememberUpdatedState(reading)
    val generation = state.link.sessionGeneration
    val stream = reading?.streamId
    val hasReading = reading != null
    var displayed by remember(generation, stream, hasReading) { mutableStateOf(reading) }
    LaunchedEffect(generation, stream, hasReading, visible) {
        if (!visible || !hasReading) return@LaunchedEffect
        while (true) {
            delay(500)
            val sample = latest ?: continue
            val previous = displayed?.ms ?: sample.ms
            displayed = sample.copy(ms = previous + .25 * (sample.ms - previous))
        }
    }
    return displayed
}

@Composable
internal fun isStarted() = isAtLeast(Lifecycle.State.STARTED)

@Composable
internal fun isResumed() = isAtLeast(Lifecycle.State.RESUMED)

@Composable
private fun isAtLeast(minimum: Lifecycle.State): Boolean {
    val state by LocalLifecycleOwner.current.lifecycle.currentStateFlow.collectAsState()
    return state.isAtLeast(minimum)
}

@Composable
internal fun elapsedClock(key: Any?, periodMs: Long = 250L): Long {
    val started = isStarted()
    var now by remember(key, started) { mutableLongStateOf(SystemClock.elapsedRealtime()) }
    LaunchedEffect(key, started, periodMs) {
        if (key == null || !started) return@LaunchedEffect
        while (true) {
            now = SystemClock.elapsedRealtime()
            delay(periodMs)
        }
    }
    return now
}
