package com.mimiwire.app.ui.screens

import android.os.SystemClock
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.clipRect
import androidx.compose.ui.semantics.Role
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.mimiwire.app.audio.ReceiverStats
import com.mimiwire.app.audio.StreamAudioConfig
import com.mimiwire.app.net.ConfigProposalState
import com.mimiwire.app.net.LinkChannel
import com.mimiwire.app.service.AudioPresetId
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.ui.*
import com.mimiwire.app.ui.components.*
import com.mimiwire.app.ui.theme.LocalMotionStyle
import com.mimiwire.app.ui.theme.cardBorder
import com.mimiwire.app.ui.theme.cardShape
import com.mimiwire.app.ui.theme.mimiColor
import com.mimiwire.app.ui.theme.tabular
import kotlinx.coroutines.delay
import java.util.Locale

private val presets = listOf(
    AudioPresetId.BALANCED to 35, AudioPresetId.LOW_LATENCY to 20, AudioPresetId.HIGH_FIDELITY to 50,
    AudioPresetId.PCM to 18, AudioPresetId.BLUETOOTH to 170,
)

@Composable
internal fun QualityScreen(state: Dashboard, activity: MainActivity) {
    var counters by rememberSaveable { mutableStateOf(false) }
    var configs by rememberSaveable { mutableStateOf(false) }
    val bluetooth = state.connected && state.currentChannel == LinkChannel.BLUETOOTH
    val rtt = state.stats?.rttUs?.takeIf { it >= 0L }?.div(1000.0)
    val receivers = listOfNotNull(state.stream2Stats?.takeIf { state.stream2Flow.active }?.let { 2 to it },
        state.stream4Stats?.takeIf { state.stream4Flow.active }?.let { 4 to it })
    Section("音质预设")
    Column(Modifier.selectableGroup(), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        PresetTile(presets[0], state, bluetooth, activity::selectPreset, Modifier.fillMaxWidth())
        for (row in presets.drop(1).chunked(2)) {
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                for (preset in row) PresetTile(preset, state, bluetooth, activity::selectPreset, Modifier.weight(1f))
            }
        }
    }
    val entries = state.streamConfigs.toSortedMap().filterValues {
        it.activeConfig != null || it.proposalState != ConfigProposalState.IDLE
    }
    val effective = entries.mapNotNull { (stream, config) -> config.activeConfig?.let { stream to it } }
    val activeAudio = state.connected && state.activeCount > 0
    val haveMetrics = activeAudio && (rtt != null || receivers.isNotEmpty())
    if (!haveMetrics) Panel {
        Text("链路与技术详情", style = MaterialTheme.typography.titleSmall)
        Note(when {
            !state.connected -> "连接电脑并开始传输后显示实时数据"
            !activeAudio -> "开始传输后显示实时数据"
            else -> "正在等待链路数据"
        })
    }
    if (activeAudio && entries.isNotEmpty()) Panel {
        Text("音频配置", style = MaterialTheme.typography.titleSmall)
        for ((stream, config) in entries) {
            HorizontalDivider()
            val result = when (config.proposalState) {
                ConfigProposalState.PENDING -> "等待确认"
                ConfigProposalState.REJECTED -> "未应用"
                ConfigProposalState.IDLE -> null
            }
            val summary = config.activeConfig?.let(::configSummary) ?: "等待音频开启"
            ValueRow(streamName(stream), summary)
            if (result != null) Note(listOfNotNull(result, config.requestedConfig?.let(::configSummary)).joinToString(" · "))
        }
    }
    MimiReveal(haveMetrics) {
        Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Section("实时链路")
            Panel {
                if (rtt != null) {
                    ValueRow("网络往返", ms(rtt))
                    RttHistory(state.link.sessionGeneration, rtt, haveMetrics)
                }
                val estimate = state.latency()
                estimate?.streamId?.let { ValueRow("${streamName(it)} · 网络与缓冲估算", estimate.text) }
                for ((stream, info) in receivers) {
                    if (rtt != null || stream != receivers.first().first) HorizontalDivider()
                    Text(streamName(stream), style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                    ValueRow("当前 / 目标缓冲", "${ms(info.actualBufMs)} / ${ms(info.targetBufMs)}")
                    ValueRow("丢包 / 补偿帧", "${info.rxLostPackets} / ${info.plcFrames}")
                }
            }
            Disclosure("详细计数器", counters, { counters = !counters }) {
                state.stats?.let {
                    ValueRow("已发送音频帧", it.sent.toString())
                    ValueRow("过期丢帧", it.expired.toString())
                    ValueRow("发送队列丢帧", it.queueDrops.toString())
                }
                for ((stream, info) in receivers) {
                    if (state.stats != null || stream != receivers.first().first) HorizontalDivider()
                    Text(streamName(stream), fontWeight = FontWeight.SemiBold)
                    ReceiverCounters(info)
                }
            }
        }
    }
    if (activeAudio && effective.isNotEmpty()) Disclosure("技术参数详情", configs, { configs = !configs }) {
        for ((stream, config) in effective) {
            Text(streamName(stream), fontWeight = FontWeight.SemiBold)
            ValueRow("编码与帧时长", configSummary(config))
            ValueRow("冗余级别", config.redDepth.toString())
        }
    }
}

@Composable
private fun PresetTile(preset: Pair<AudioPresetId, Int>, state: Dashboard, bluetooth: Boolean, onPreset: (AudioPresetId) -> Unit, modifier: Modifier) {
    val colors = MaterialTheme.colorScheme
    val (id, estimate) = preset
    val picked = id == state.selectedPresetId
    val fallback = bluetooth && id == AudioPresetId.PCM
    val shape = cardShape()
    val foreground by mimiColor(if (picked) colors.onPrimaryContainer else colors.onSurface, "preset content")
    val fill by mimiColor(if (picked) colors.primaryContainer else colors.surfaceContainerLow, "preset card")
    Surface(
        modifier.clip(shape).selectable(picked, enabled = state.connected && !fallback, role = Role.RadioButton, onClick = { onPreset(id) }),
        color = fill, shape = shape, contentColor = foreground, border = cardBorder(highlighted = picked),
    ) {
        Column(Modifier.heightIn(min = 82.dp).padding(horizontal = 14.dp, vertical = 12.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                Text(id.label, Modifier.weight(1f), style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                if (picked) Glyph(Symbol.CHECK, size = 15.dp)
            }
            Note("≈ $estimate ms", color = if (picked) foreground.copy(alpha = .8f) else colors.onSurfaceVariant)
            if (fallback) Note(if (picked) "蓝牙连接暂用 Opus" else "当前蓝牙连接不支持 PCM")
        }
    }
}

private fun configSummary(config: StreamAudioConfig): String {
    val frame = "${config.frameMs} ms"
    return if (config.codec == "pcm16") "PCM · $frame" else "Opus · ${config.bitrateKbps} kbps · $frame"
}

private fun ms(value: Double) = String.format(Locale.ROOT, "%.1f ms", value)

@Composable
private fun ReceiverCounters(info: ReceiverStats) {
    ValueRow("接收包", info.rxPackets.toString())
    ValueRow("迟到包", info.rxLatePackets.toString())
    ValueRow("丢包", info.rxLostPackets.toString())
    ValueRow("冗余恢复", info.redRecovered.toString())
    ValueRow("补偿帧", info.plcFrames.toString())
    ValueRow("缓冲欠载 / 溢出", "${info.underruns} / ${info.overruns}")
    ValueRow("时钟漂移", String.format(Locale.ROOT, "%.1f ppm", info.driftPpm))
}

private const val historySize = 60
private const val samplePeriodMs = 1_000L
private data class RttSample(val value: Double, val atNanos: Long)

@Composable
private fun RttHistory(session: Long?, rtt: Double, connected: Boolean) {
    val visible = LocalPageVisible.current
    val sampling = isStarted() && visible && connected
    val current by rememberUpdatedState(rtt)
    val samples = remember(session) { mutableStateListOf<RttSample>() }
    LaunchedEffect(session, sampling) {
        if (!sampling) return@LaunchedEffect
        while (true) {
            if (samples.size == historySize + 1) samples.removeAt(0)
            samples.add(RttSample(current, SystemClock.elapsedRealtimeNanos()))
            delay(samplePeriodMs)
        }
    }
    val smooth = isResumed() && visible && connected && LocalMotionStyle.current == MotionStyle.PLAYFUL && samples.isNotEmpty()
    var frameNanos by remember(session, smooth) { mutableLongStateOf(0L) }
    LaunchedEffect(session, smooth) {
        if (!smooth) return@LaunchedEffect
        while (true) withFrameNanos { frameNanos = SystemClock.elapsedRealtimeNanos() }
    }
    val primary = MaterialTheme.colorScheme.primary
    val grid = MaterialTheme.colorScheme.outlineVariant
    val gradient = remember(primary) { Brush.verticalGradient(listOf(primary.copy(alpha = .22f), primary.copy(alpha = 0f))) }
    val line = remember { Path() }
    val area = remember { Path() }
    Canvas(Modifier.fillMaxWidth().height(42.dp)) {
        if (samples.isEmpty()) return@Canvas
        val latest = samples.last()
        val lastIndex = samples.lastIndex
        val firstIndex = maxOf(0, samples.size - historySize)
        var lower = Double.POSITIVE_INFINITY
        var upper = Double.NEGATIVE_INFINITY
        for (index in firstIndex..lastIndex) {
            lower = minOf(lower, samples[index].value)
            upper = maxOf(upper, samples[index].value)
        }
        val interpolate = smooth && lastIndex > 0
        val phase = if (interpolate) {
            if (frameNanos == 0L) 1f
            else ((frameNanos - latest.atNanos).toFloat() / (samplePeriodMs * 1_000_000L)).coerceIn(0f, 1f)
        } else 0f
        val eased = FastOutSlowInEasing.transform(phase)
        // Render one sample behind so the right edge can ease between known values.
        val anchor = if (interpolate) lastIndex - 1 else lastIndex
        val first = if (interpolate) maxOf(0, firstIndex - 1) else firstIndex
        if (interpolate) {
            var oldLower = Double.POSITIVE_INFINITY
            var oldUpper = Double.NEGATIVE_INFINITY
            for (index in first..anchor) {
                oldLower = minOf(oldLower, samples[index].value)
                oldUpper = maxOf(oldUpper, samples[index].value)
            }
            lower = oldLower + (lower - oldLower) * eased
            upper = oldUpper + (upper - oldUpper) * eased
        }
        fun y(value: Double) = ((upper + 2 - value) / (upper - lower + 4)).toFloat().coerceIn(0f, 1f) * size.height
        val dx = size.width / (historySize - 1)
        drawLine(grid, Offset(0f, size.height * .5f), Offset(size.width, size.height * .5f))
        if (lastIndex == 0) {
            drawCircle(primary, 2.dp.toPx(), Offset(size.width - 2.dp.toPx(), y(latest.value)))
            return@Canvas
        }
        line.rewind()
        val left = size.width - (anchor - first + phase) * dx
        if (smooth) {
            area.rewind()
            area.moveTo(left, size.height)
        }
        for (index in first..anchor) {
            val x = left + (index - first) * dx
            val height = y(samples[index].value)
            if (index == first) line.moveTo(x, height) else line.lineTo(x, height)
            if (smooth) area.lineTo(x, height)
        }
        if (interpolate) {
            val previous = samples[anchor].value
            val height = y(previous + (latest.value - previous) * eased)
            line.lineTo(size.width, height)
            area.lineTo(size.width, height)
        }
        clipRect {
            if (smooth) {
                area.lineTo(size.width, size.height)
                area.close()
                drawPath(area, gradient)
            }
            drawPath(line, primary, style = Stroke(2.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round))
        }
    }
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
        Note("60 秒前")
        Text("现在", style = MaterialTheme.typography.bodySmall.tabular)
    }
}
