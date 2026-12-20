package com.mimiwire.app

import com.mimiwire.app.audio.WavRecorder
import com.mimiwire.app.audio.WavRecordingResult
import com.mimiwire.app.audio.WavRecordingStatus
import com.mimiwire.app.service.Commands
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.SourceMuteCoordinator
import java.io.File
import java.io.RandomAccessFile

// Red phase only. Resolve missing contracts at runtime so existing behavior can also be exercised.
internal fun SourceMuteCoordinator.confirmRestorePendingUnmute() =
    javaClass.getMethod("confirmRestorePendingUnmute").invoke(this) as Boolean
internal fun SourceMuteCoordinator.dismissPendingUnmute() =
    javaClass.getMethod("dismissPendingUnmute").invoke(this) as Boolean

internal val Commands.STOP_MIC get() = javaClass.getField("STOP_MIC").get(null) as String
internal data class NotificationUi(val contentText: String, val actions: List<Pair<String, String>>)
private fun safetyMethod(name: String) =
    Class.forName("com.mimiwire.app.service.AudioSafetyKt").methods.single { it.name == name }

@Suppress("UNCHECKED_CAST")
internal fun computeNotificationUi(dashboard: Dashboard, speakerMuted: Boolean): NotificationUi {
    val ui = safetyMethod("computeNotificationUi").invoke(null, dashboard, speakerMuted)
    return NotificationUi(ui.javaClass.getMethod("getContentText").invoke(ui) as String,
        ui.javaClass.getMethod("getActions").invoke(ui) as List<Pair<String, String>>)
}

internal fun handleNoisyOutput(state: Dashboard, s2: Boolean, s4: Boolean, mute: (Int, Boolean) -> Unit) =
    safetyMethod("handleNoisyOutput").invoke(null, state, s2, s4, mute) as Dashboard

internal fun sanitizeUserNotice(raw: String?) = Class.forName("com.mimiwire.app.ui.MimiWireScreenKt")
    .getMethod("sanitizeUserNotice", String::class.java).invoke(null, raw) as String?

internal val WavRecordingResult.droppedChunks get() = javaClass.getMethod("getDroppedChunks").invoke(this) as Long
internal val WavRecordingResult.reachedSizeLimit get() = javaClass.getMethod("getReachedSizeLimit").invoke(this) as Boolean
internal val WavRecordingResult.warning get() = javaClass.getMethod("getWarning").invoke(this) as String?
internal val WavRecordingStatus.droppedChunks get() = javaClass.getMethod("getDroppedChunks").invoke(this) as Long
internal val WavRecordingStatus.reachedSizeLimit get() = javaClass.getMethod("getReachedSizeLimit").invoke(this) as Boolean
internal val WavRecordingStatus.warning get() = javaClass.getMethod("getWarning").invoke(this) as String?

// Exercise the existing writer at the real frame-aligned boundary without writing 2 GiB.
internal fun testRecorder(file: File, maxFileBytes: Long, finished: (WavRecordingResult) -> Unit) =
    WavRecorder(file, onFinished = finished).also {
        val limit = WavRecorder::class.java.getDeclaredField("dataLimit")
        limit.isAccessible = true
        limit.setLong(it, (maxFileBytes - 44) / 4 * 4)
    }

internal fun testRecorder(file: File, openOutput: (File) -> RandomAccessFile, finished: (WavRecordingResult) -> Unit) =
    WavRecorder::class.java.getConstructor(File::class.java, Function1::class.java, Function1::class.java)
        .newInstance(file, openOutput, finished)
