package com.mimiwire.app

import android.media.AudioDeviceInfo
import com.mimiwire.app.audio.CaptureMeter
import com.mimiwire.app.audio.WavRecordingState
import com.mimiwire.app.audio.WavRecordingStatus
import com.mimiwire.app.service.CaptureMode
import com.mimiwire.app.service.Commands
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.StreamFlow
import com.mimiwire.app.service.computeNotificationUi
import com.mimiwire.app.service.handleNoisyOutput
import com.mimiwire.app.service.isRemovedListeningOutput
import com.mimiwire.app.ui.sanitizeUserNotice
import kotlinx.coroutines.flow.MutableStateFlow
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AudioSafetyTest {
    @Test fun activeMicAlwaysHasTextAndDedicatedStopEvenWithAllOtherStreams() {
        for (mode in CaptureMode.entries + null) {
            val dashboard = Dashboard(mode = mode, micMeter = CaptureMeter(),
                stream2Meter = CaptureMeter(), stream4Meter = CaptureMeter())
            val ui = computeNotificationUi(dashboard, speakerMuted = false)
            assertTrue(ui.contentText.contains("手机麦克风"))
            when (mode) {
                CaptureMode.Media -> assertTrue(ui.contentText.contains("媒体"))
                CaptureMode.RootSubmix -> assertTrue(ui.contentText.contains("Root"))
                CaptureMode.SyntheticTone -> assertTrue(ui.contentText.contains("测试音"))
                null -> Unit
            }
            assertTrue(ui.actions.size <= 3)
            assertTrue("停止麦克风" to Commands.STOP_MIC in ui.actions)
            assertTrue("停止" to Commands.STOP_SERVER in ui.actions)
            assertTrue("静音手机" to Commands.TOGGLE_MUTE in ui.actions)
        }
    }

    @Test fun activeFlowWithoutMeterShowsMicEvenDuringConsentAndRemovesItWhenOff() {
        val waiting = Dashboard(flow = StreamFlow.WaitingAuth, stream2Meter = CaptureMeter())
        for (flow in listOf(StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)) {
            val ui = computeNotificationUi(waiting.copy(micFlow = flow), speakerMuted = true)
            assertTrue(ui.contentText.contains("手机麦克风"))
            assertTrue("停止麦克风" to Commands.STOP_MIC in ui.actions)
            assertTrue("取消手机静音" to Commands.TOGGLE_MUTE in ui.actions)
        }
        val idle = computeNotificationUi(waiting, speakerMuted = false)
        assertFalse(idle.contentText.contains("手机麦克风"))
        assertFalse(idle.actions.any { it.second == Commands.STOP_MIC })
        assertTrue(idle.actions.any { it.second == Commands.STREAM2_STOP })
    }

    @Test fun noisyEventMutesOnlyLiveMonitorsWithoutChangingCaptureOrRecording() {
        val before = Dashboard(mode = CaptureMode.Media, flow = StreamFlow.ActiveAudible,
            micFlow = StreamFlow.ActiveSilent, wavRecording = WavRecordingStatus(8, 500, WavRecordingState.RECORDING))
        for (active in listOf(emptyList(), listOf(2), listOf(4), listOf(2, 4))) {
            val calls = mutableListOf<Pair<Int, Boolean>>()
            val state = MutableStateFlow(before)
            handleNoisyOutput(state, 2 in active, 4 in active) { id, muted -> calls.add(id to muted) }
            assertEquals(active.map { it to true }, calls)
            assertEquals(before.copy(stream2Muted = 2 in active, stream4Muted = 4 in active,
                message = if (active.isEmpty()) null else "音频输出设备已断开，已自动静音电脑回放"), state.value)
        }
    }

    @Test fun onlyExternalSinkRemovalMutesMonitorsAndKeepsWavRecording() {
        val recording = WavRecordingStatus(9, 600, WavRecordingState.RECORDING)
        fun checkRoute(type: Int, removed: Boolean, sink: Boolean, shouldMute: Boolean) {
            val before = Dashboard(wavRecording = recording)
            val state = MutableStateFlow(before)
            val muted = mutableListOf<Int>()
            if (isRemovedListeningOutput(removed, sink, type)) {
                handleNoisyOutput(state, true, true) { id, mute -> assertTrue(mute); muted.add(id) }
            }
            assertEquals(if (shouldMute) listOf(2, 4) else emptyList(), muted)
            assertEquals(shouldMute, state.value.stream2Muted)
            assertEquals(shouldMute, state.value.stream4Muted)
            assertEquals(recording, state.value.wavRecording)
            if (!shouldMute) assertEquals(before, state.value)
        }
        for (type in listOf(AudioDeviceInfo.TYPE_WIRED_HEADPHONES, AudioDeviceInfo.TYPE_WIRED_HEADSET,
            AudioDeviceInfo.TYPE_USB_HEADSET, AudioDeviceInfo.TYPE_USB_DEVICE, AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
            AudioDeviceInfo.TYPE_BLUETOOTH_SCO, AudioDeviceInfo.TYPE_BLE_HEADSET, AudioDeviceInfo.TYPE_HEARING_AID)) {
            checkRoute(type, removed = true, sink = true, shouldMute = true)
            checkRoute(type, removed = false, sink = true, shouldMute = false)
            checkRoute(type, removed = true, sink = false, shouldMute = false)
        }
        checkRoute(AudioDeviceInfo.TYPE_BUILTIN_SPEAKER, removed = true, sink = true, shouldMute = false)
        checkRoute(AudioDeviceInfo.TYPE_BUILTIN_MIC, removed = true, sink = false, shouldMute = false)
    }

    @Test fun noticesPreserveChineseWithTechnicalPrefixes() {
        assertNull(sanitizeUserNotice(null))
        assertNull(sanitizeUserNotice("  "))
        for (text in listOf("Root 音频共享失败", "Android 17 限制后台操作", "USB 设备已断开",
            "MimiWire 监听已停止", "无法连接到电脑", "WAV 保存失败", "LAN 连接中断", "QR 码无效",
            "PC 已连接", "S1/S2/S3/S4 音频已停止", "440 Hz 测试音已停止")) {
            assertEquals(text, sanitizeUserNotice(text))
        }
    }

    @Test fun rawErrorsAndStackTracesAreHiddenEvenWithChineseTokens() {
        for (text in listOf("java.io.IOException: failed", "SocketException: 连接重置", "RuntimeException: boom",
            "连接失败：java.io.IOException: 文件", "kotlin.IllegalStateException: 无效", "android.media.音频",
            "WAV Error: 录音", "读取失败\n at com.example.Audio.read(文件.kt:4)", "at com.example.连接",
            "Connection reset", "open failed: 录音.wav (Permission denied)")) {
            assertEquals(text, "操作未完成，请重试", sanitizeUserNotice(text))
        }
    }
}
