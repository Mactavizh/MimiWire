package com.mimiwire.app.ui.components

import android.os.SystemClock
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.mimiwire.app.audio.CaptureMeter
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.ui.theme.LocalMotionStyle
import com.mimiwire.app.ui.theme.tabular
import kotlinx.coroutines.delay
import kotlin.math.ceil
import kotlin.math.log10
import kotlin.math.roundToInt

internal data class MeterReading(val left: Float = 0f, val right: Float = 0f,
                                 val heldLeft: Float = 0f, val heldRight: Float = 0f, val energy: Float = 0f)

private class PeakHold {
    private var value = 0f
    private var since = 0L
    fun update(sample: Float, now: Long): Float {
        if (sample >= value || now - since >= 1200) {
            value = sample
            since = now
        }
        return value
    }
}

@Composable
internal fun rememberMeters(sourceMeters: List<CaptureMeter?>, enabled: Boolean): List<State<MeterReading>> {
    val smooth = LocalMotionStyle.current != MotionStyle.OFF
    val samples = remember(sourceMeters, enabled, smooth) { List(sourceMeters.size) { mutableStateOf(MeterReading()) } }
    LaunchedEffect(samples) {
        if (!enabled || sourceMeters.none { it != null }) return@LaunchedEffect
        val leftHolds = List(sourceMeters.size) { PeakHold() }
        val rightHolds = List(sourceMeters.size) { PeakHold() }
        while (true) {
            val now = SystemClock.elapsedRealtime()
            sourceMeters.forEachIndexed { index, meter ->
                if (meter != null) {
                    val left = meter.peakLeft
                    val right = meter.peakRight
                    val previous = samples[index].value
                    samples[index].value = MeterReading(
                        if (smooth) smoothPeak(previous.left, left) else left,
                        if (smooth) smoothPeak(previous.right, right) else right,
                        leftHolds[index].update(left, now),
                        rightHolds[index].update(right, now),
                        (meter.rms * 3f).coerceIn(0f, 1f),
                    )
                }
            }
            delay(33)
        }
    }
    return samples
}

private fun smoothPeak(previous: Float, sample: Float): Float {
    val value = previous + (sample - previous) * if (sample >= previous) .72f else .22f
    return if (value < .0007f) 0f else value
}

private fun db(sample: Float) = if (sample > 0f) 20f * log10(sample) else -72f
private fun levelText(sample: Float) = if (sample > 0f) "${db(sample).roundToInt()} dBFS" else "静音"
private fun litSegments(sample: Float, count: Int): Float {
    if (sample <= 0f) return 0f
    val level = db(sample)
    if (count == 12) return if (level > -1f) 12f else ((level + 60f) / 59f).coerceIn(0f, 1f) * 11
    return ((level + 60f) / 60f).coerceIn(0f, 1f) * count
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun AudioMeter(sample: State<MeterReading>, compact: Boolean) {
    val colors = MaterialTheme.colorScheme
    val count = if (compact) 8 else 12
    val height = if (compact) 6.dp else 23.dp
    val meter: @Composable () -> Unit = {
        val width = if (compact) Modifier.width(64.dp) else Modifier.fillMaxWidth()
        Spacer(width.height(height).drawWithCache {
            val gap = if (compact) 2.dp.toPx() else 3.dp.toPx()
            val segment = (size.width - gap * (count - 1)) / count
            val line = if (compact) 6.dp.toPx() else 9.dp.toPx()
            onDrawBehind {
                val reading = sample.value
                val laneCount = if (compact) 1 else 2
                for (lane in 0 until laneCount) {
                    val amplitude = when {
                        compact -> maxOf(reading.left, reading.right)
                        lane == 0 -> reading.left
                        else -> reading.right
                    }
                    val peak = when {
                        compact -> maxOf(reading.heldLeft, reading.heldRight)
                        lane == 0 -> reading.heldLeft
                        else -> reading.heldRight
                    }
                    val lit = litSegments(amplitude, count)
                    val marker = ceil(litSegments(peak, count)).toInt() - 1
                    for (index in 0 until count) {
                        val empty = colors.outlineVariant.copy(alpha = .65f)
                        val full = if (index == 11) colors.error else colors.primary
                        val fraction = (lit - index).coerceIn(0f, 1f)
                        val color = lerp(empty, full, if (index == marker) maxOf(.55f, fraction) else fraction)
                        drawRoundRect(color, Offset(index * (segment + gap), lane * (size.height - line)),
                            Size(segment, line), CornerRadius(line / 2))
                    }
                }
            }
        })
    }
    if (compact) meter() else TooltipBox(
        positionProvider = TooltipDefaults.rememberTooltipPositionProvider(TooltipAnchorPosition.Above),
        tooltip = {
            val value = sample.value
            PlainTooltip { Text("L ${levelText(value.left)} · R ${levelText(value.right)}") }
        },
        state = rememberTooltipState(),
        content = meter,
    )
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun PlaybackVolume(gain: Float, muted: Boolean, onGain: (Float) -> Unit, onFinish: () -> Unit, onMute: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        val tick = colors.onSurfaceVariant.copy(alpha = .5f)
        Slider(
            value = gain,
            onValueChange = { value -> onGain(if (value in .96f..1.04f) 1f else value) },
            valueRange = 0f..2f,
            onValueChangeFinished = onFinish,
            modifier = Modifier.weight(1f).semantics { contentDescription = "播放音量" },
            track = { slider ->
                Box(contentAlignment = Alignment.Center) {
                    SliderDefaults.Track(sliderState = slider)
                    Canvas(Modifier.matchParentSize()) {
                        drawLine(tick, Offset(center.x, center.y - 7.dp.toPx()), Offset(center.x, center.y + 7.dp.toPx()),
                            strokeWidth = 1.dp.toPx())
                    }
                }
            },
        )
        Text("${(gain * 100).roundToInt()}%", style = MaterialTheme.typography.labelLarge.tabular,
            fontWeight = FontWeight.SemiBold, modifier = Modifier.widthIn(min = 43.dp))
        RoundAction(if (muted) Symbol.MUTED else Symbol.VOLUME, if (muted) "取消静音" else "静音", onMute,
            tint = if (muted) colors.error else colors.onSurface)
    }
}
