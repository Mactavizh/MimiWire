package com.mimiwire.app.service

import android.media.AudioDeviceInfo
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update

internal data class NotificationUi(val contentText: String, val actions: List<Pair<String, String>>)

internal fun computeNotificationUi(dashboard: Dashboard, speakerMuted: Boolean): NotificationUi {
    val micActive = dashboard.micMeter != null || dashboard.micFlow == StreamFlow.ActiveSilent ||
        dashboard.micFlow == StreamFlow.ActiveAudible
    val detail = when {
        micActive -> when (dashboard.mode) {
            CaptureMode.Media -> "媒体与手机麦克风共享中"
            CaptureMode.RootSubmix -> "Root 媒体与手机麦克风共享中"
            CaptureMode.SyntheticTone -> "测试音与手机麦克风共享中"
            null -> if (dashboard.flow == StreamFlow.WaitingAuth) "手机麦克风共享中 · 媒体等待授权" else "手机麦克风共享中"
        }
        dashboard.flow == StreamFlow.WaitingAuth -> "等待授权"
        dashboard.mode == CaptureMode.SyntheticTone -> "440 Hz 合成测试音共享"
        dashboard.mode == CaptureMode.RootSubmix -> "Root 媒体音频共享"
        dashboard.mode == CaptureMode.Media ->
            when (dashboard.link.telemetry) {
                "bt_rfcomm" -> "蓝牙"
                "usb_adb" -> "USB · ADB"
                "lan_udp" -> "局域网"
                else -> "等待电脑连接"
            } + " · 媒体音频共享"
        dashboard.tone -> "440 Hz 本机测试音"
        dashboard.stream4Meter != null && dashboard.stream2Meter != null -> "正在播放电脑音频并监听电脑麦克风"
        dashboard.stream4Meter != null -> "正在监听电脑麦克风"
        dashboard.stream2Meter != null -> "正在播放电脑音频"
        dashboard.link.peer != null -> "已连接 ${dashboard.link.peer}"
        else -> "等待电脑连接"
    }
    val actions = buildList {
        if (micActive) add("停止麦克风" to Commands.STOP_MIC)
        add((if (speakerMuted) "取消手机静音" else "静音手机") to Commands.TOGGLE_MUTE)
        add("停止" to Commands.STOP_SERVER)
        if (!micActive) {
            if (dashboard.stream2Meter != null) add("停止电脑播放" to Commands.STREAM2_STOP)
            else if (dashboard.stream4Meter != null) add("停止电脑麦克风监听" to Commands.STREAM4_STOP)
        }
    }
    return NotificationUi(detail, actions)
}

internal fun isRemovedListeningOutput(removed: Boolean, isSink: Boolean, type: Int): Boolean =
    removed && isSink && when (type) {
        AudioDeviceInfo.TYPE_WIRED_HEADPHONES, AudioDeviceInfo.TYPE_WIRED_HEADSET,
        AudioDeviceInfo.TYPE_USB_HEADSET, AudioDeviceInfo.TYPE_USB_DEVICE,
        AudioDeviceInfo.TYPE_BLUETOOTH_A2DP, AudioDeviceInfo.TYPE_BLUETOOTH_SCO,
        AudioDeviceInfo.TYPE_BLE_HEADSET, AudioDeviceInfo.TYPE_HEARING_AID -> true
        else -> false
    }

internal fun handleNoisyOutput(
    state: MutableStateFlow<Dashboard>,
    stream2Active: Boolean,
    stream4Active: Boolean,
    setPlaybackMuted: (Int, Boolean) -> Unit,
) {
    if (!stream2Active && !stream4Active) return
    state.update {
        it.copy(stream2Muted = it.stream2Muted || stream2Active, stream4Muted = it.stream4Muted || stream4Active,
            message = "音频输出设备已断开，已自动静音电脑回放")
    }
    if (stream2Active) setPlaybackMuted(2, true)
    if (stream4Active) setPlaybackMuted(4, true)
}
