package com.mimiwire.app.ui.components

import androidx.compose.animation.core.*
import androidx.compose.foundation.Canvas
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.PathEffect
import androidx.compose.ui.graphics.PathMeasure
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.rotate
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.graphics.vector.PathParser
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.ui.theme.LocalMimiDark
import com.mimiwire.app.ui.theme.LocalMotionStyle
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlin.math.sin

internal enum class BrandPose(val left: Float, val right: Float, val tilt: Float, val line: Float, val fill: Float, val blush: Float) {
    CONNECTED(0f, 0f, 0f, .22f, .10f, .28f),
    WAITING(0f, 10f, 0f, .18f, .09f, .26f),
    DEGRADED(0f, 24f, 0f, .22f, .10f, .20f),
    OFF(-16f, 16f, -6f, .14f, .06f, .14f),
}

private fun path(data: String) = PathParser().parsePathString(data).toPath()
private val leftEar = "M33.6 42 C31.2 34 30 27 31 21.5 C31.8 17.6 35 17 38 18.8 C43 21.8 47.4 25.8 50.6 30.4"
private val rightEar = "M86.4 42 C88.8 34 90 27 89 21.5 C88.2 17.6 85 17 82 18.8 C77 21.8 72.6 25.8 69.4 30.4"
private val earLines = listOf(path(leftEar), path(rightEar))
private val earFills = listOf(path("$leftEar Q41 34 33.6 42Z"), path("$rightEar Q79 34 86.4 42Z"))
private val earBlush = listOf(
    path("M36.2 36 C35.2 31 35.2 26.6 36.2 23.6 C39.6 25.2 42.6 27.6 45 30.4 C41.6 31.6 38.6 33.6 36.2 36Z"),
    path("M83.8 36 C84.8 31 84.8 26.6 83.8 23.6 C80.4 25.2 77.4 27.6 75 30.4 C78.4 31.6 81.4 33.6 83.8 36Z"),
)
private val band = path("M27 62 C27 43.8 41.8 29 60 29 C78.2 29 93 43.8 93 62")
private val pads = path("M32.5 69 V83 M87.5 69 V83")
private val straight = path("M93 90 C93 101 99 106 110 106")
private val waiting = path("M93 90 C93 100 98 104 106 104")
private val coiled = path("M93 90 C93 103 80 108 68 104 C60 101 60 94 66 93")
private val plugWaiting = path("M106 104 H112 M112 101 V107 M112 104 H116")
private val plugOff = path("M66 93 L71 92 M71 90 L72 94 M72 92 L75 91")
private val wave = path("M98 21 Q108 29 98 37")
private val sleep = path("M99 30 H106 L99 38 H106")
private val musicNote = path("M5 1 V10 C3 9 0 10 0 12 C0 14 6 14 6.5 11 V4 Q11 5 10 8 Q14 4 5 1Z")
private val brandEasing = CubicBezierEasing(.2f, 0f, 0f, 1f)

@Composable
internal fun MimiBrand(
    pose: BrandPose, tint: Color, modifier: Modifier = Modifier, moving: Boolean = false,
    badge: Boolean = false, twitch: Int = 0, energy: () -> Float = { 0f },
    mediaPlaying: Boolean = false, micReceiving: Boolean = false, micRecording: Boolean = false,
) {
    val dark = LocalMimiDark.current
    val colors = MaterialTheme.colorScheme
    val micAccent = if (dark) Color(0xFF82D5E6) else Color(0xFF3A718D)
    val animate = moving && LocalMotionStyle.current == MotionStyle.PLAYFUL
    val effectFade = if (animate) tween<Float>(180) else snap()
    val mediaOpacity = animateFloatAsState(if (animate && mediaPlaying) 1f else 0f, effectFade, label = "notes opacity")
    val micOpacity = animateFloatAsState(if (animate && micReceiving) 1f else 0f, effectFade, label = "mic opacity")
    val recordingOpacity = animateFloatAsState(if (animate && micRecording) 1f else 0f, effectFade, label = "recording opacity")
    val fading by remember { derivedStateOf { mediaOpacity.value > 0f || micOpacity.value > 0f || recordingOpacity.value > 0f } }
    val receiverPhase = if (animate && (mediaPlaying || micReceiving || micRecording || fading)) {
        rememberInfiniteTransition(label = "receiving audio").animateFloat(
            0f, 1f, infiniteRepeatable(tween(2_800, easing = LinearEasing)), label = "receiver phase",
        )
    } else null
    val listening = if (animate && pose == BrandPose.WAITING) {
        rememberInfiniteTransition(label = "listening ears").animateFloat(
            0f, 1f, infiniteRepeatable(tween(2_600, easing = LinearEasing)), label = "wave phase",
        )
    } else null
    val sleeping = animate && pose == BrandPose.OFF
    var sleepFrame by remember(sleeping) { mutableIntStateOf(0) }
    LaunchedEffect(sleeping) {
        if (!sleeping) return@LaunchedEffect
        while (true) {
            delay(80)
            sleepFrame = (sleepFrame + 1) % 28
        }
    }
    val motion = if (animate) tween<Float>(280, easing = brandEasing) else snap()
    val left by animateFloatAsState(pose.left, motion, label = "left ear")
    val right by animateFloatAsState(pose.right, motion, label = "right ear")
    val head by animateFloatAsState(pose.tilt, motion, label = "head")
    val lift = remember { Animatable(0f) }
    val wiggle = remember { Animatable(0f) }
    val cordLight = remember { Animatable(1f) }
    val connected = pose == BrandPose.CONNECTED || pose == BrandPose.DEGRADED
    var wasConnected by remember { mutableStateOf(connected) }
    var lastTwitch by remember { mutableIntStateOf(twitch) }
    LaunchedEffect(connected, twitch, animate) {
        val celebrate = (connected && !wasConnected) || (badge && twitch != lastTwitch)
        val nudge = !badge && twitch != lastTwitch
        wasConnected = connected
        lastTwitch = twitch
        if (!animate) {
            lift.snapTo(0f)
            wiggle.snapTo(0f)
            cordLight.snapTo(1f)
            return@LaunchedEffect
        }
        if (celebrate) {
            launch {
                lift.animateTo(1f, tween(65, easing = brandEasing))
                lift.animateTo(0f, spring(dampingRatio = .55f, stiffness = 820f))
            }
            if (!badge) launch {
                cordLight.snapTo(0f)
                cordLight.animateTo(1f, tween(310, easing = LinearEasing))
            }
        } else lift.snapTo(0f)
        if (nudge) {
            wiggle.animateTo(1f, tween(55))
            wiggle.animateTo(0f, spring(dampingRatio = .62f, stiffness = 1000f))
        } else wiggle.snapTo(0f)
    }
    val measure = remember { PathMeasure().apply { setPath(straight, false) } }
    val width = if (badge) 4.5f else 4f
    val line = when {
        badge -> 1f
        dark -> pose.line + if (pose == BrandPose.OFF) .04f else .06f
        pose == BrandPose.OFF -> .25f
        else -> pose.line
    }
    val fill = when {
        badge -> .16f
        !dark && pose == BrandPose.OFF -> .13f
        else -> pose.fill + if (dark) .02f else 0f
    }
    val blush = when {
        badge -> .45f
        !dark && pose == BrandPose.OFF -> .27f
        else -> pose.blush + if (dark) .04f else 0f
    }
    val strokeColor = if (pose == BrandPose.DEGRADED) colors.onTertiaryContainer else tint
    Canvas(modifier) {
        val edge = minOf(size.width, size.height)
        scale(edge / 120f, edge / 120f, pivot = Offset.Zero) {
            val bounce = if (animate) lift.value else 0f
            val nudge = if (animate) wiggle.value else 0f
            val phase = listening?.value
            val pulse = if (animate && connected) energy() * .018f else 0f
            rotate(head + if (badge) bounce * 6f else 0f, Offset(60f, 76f)) {
                val stroke = Stroke(width, cap = StrokeCap.Round, join = StrokeJoin.Round)
                for (x in listOf(17f, 83f)) {
                    val position = Offset(x, 62f)
                    drawRoundRect(tint.copy(alpha = fill), position, Size(20f, 28f), CornerRadius(10f))
                    drawRoundRect(strokeColor.copy(alpha = line), position, Size(20f, 28f), CornerRadius(10f), style = stroke)
                }
                drawPath(band, strokeColor.copy(alpha = line), style = stroke)
                for (ear in 0..1) {
                    val anchor = Offset(if (ear == 0) 42f else 78f, 36f)
                    val direction = if (ear == 0) -1 else 1
                    val tilt = if (ear == 0) left else if (phase != null) 11f + 3f * sin(phase * 6.283185f) else right
                    rotate(tilt + direction * (nudge * 8f - bounce * 10f), anchor) {
                        scale(1f + pulse, 1f + pulse + .22f * bounce, pivot = anchor) {
                            drawPath(earFills[ear], tint.copy(alpha = fill))
                            drawPath(earBlush[ear], colors.tertiary.copy(alpha = (blush + bounce * .27f).coerceIn(0f, 1f)))
                            drawPath(earLines[ear], strokeColor.copy(alpha = line), style = stroke)
                        }
                    }
                }
                drawPath(pads, strokeColor.copy(alpha = line * .55f), style = Stroke(2.5f, cap = StrokeCap.Round))
                val cord = when (pose) {
                    BrandPose.WAITING -> waiting
                    BrandPose.OFF -> coiled
                    else -> straight
                }
                val cordStyle = if (pose == BrandPose.DEGRADED) Stroke(width, cap = StrokeCap.Round,
                    pathEffect = PathEffect.dashPathEffect(floatArrayOf(9f, 7f))) else stroke
                drawPath(cord, strokeColor.copy(alpha = line), style = cordStyle)
                if (pose == BrandPose.CONNECTED && animate && !badge && cordLight.value < 1f) {
                    val travel = cordLight.value
                    drawCircle(tint.copy(alpha = .62f * (1f - travel * .65f)), 2.5f, measure.getPosition(measure.length * travel))
                }
                if (pose == BrandPose.WAITING) drawPath(plugWaiting, tint.copy(alpha = line), style = stroke)
                if (pose == BrandPose.OFF) drawPath(plugOff, tint.copy(alpha = line), style = stroke)
            }
            if (pose == BrandPose.WAITING) {
                for (ring in 0..1) {
                    val progress = if (phase == null) .12f + ring * .48f else (phase + ring * .5f) % 1f
                    val spread = .7f + progress * .85f
                    translate(left = progress * 8f) {
                        scale(spread, spread, pivot = Offset(98f, 29f)) {
                            drawPath(wave, tint.copy(alpha = .29f * (1f - progress)), style = Stroke(2.5f, cap = StrokeCap.Round))
                        }
                    }
                }
            }
            if (pose == BrandPose.OFF) {
                val progress = if (sleeping) sleepFrame / 28f else 0f
                val opacity = if (sleeping) sin(progress * 3.141593f) else .60f
                translate(left = progress * 5f, top = -progress * 15f) {
                    drawPath(sleep, tint.copy(alpha = line * opacity), style = Stroke(2.5f, cap = StrokeCap.Round))
                }
            }
            receiverPhase?.value?.let { phase ->
                if (mediaOpacity.value > 0f) for (note in 0..1) {
                    val travel = (phase + note * .5f) % 1f
                    val opacity = .64f * mediaOpacity.value * sin(travel * Math.PI).toFloat()
                    val x = if (note == 0) 54f - 4f * travel else 88f + 3f * travel
                    // Give the right note extra clearance when the ear rises or the head tilts.
                    val earLift = if (note == 0) 0f else 7f * bounce.coerceAtLeast(0f) - .7f * head
                    val startY = if (note == 0) 10.5f else 9f
                    val y = (startY + (3.5f - startY) * travel - earLift).coerceAtLeast(3.5f)
                    val noteScale = if (note == 0) .60f else .46f
                    translate(x, y) {
                        scale(noteScale, noteScale, pivot = Offset.Zero) {
                            drawPath(musicNote, colors.primary.copy(alpha = opacity))
                        }
                    }
                }
                if (micOpacity.value > 0f) for (ring in 0..1) {
                    val travel = (phase * 2f + ring * .5f) % 1f
                    val radius = 12f + 8f * travel
                    val opacity = .62f * micOpacity.value * sin(travel * Math.PI).toFloat()
                    drawArc(micAccent.copy(alpha = opacity), -30f, 60f, useCenter = false,
                        topLeft = Offset(92f - radius, 30f - radius), size = Size(radius * 2, radius * 2),
                        style = Stroke(2.3f, cap = StrokeCap.Round))
                }
                if (recordingOpacity.value > 0f) {
                    val pulse = .5f + .5f * sin(phase * 6.283185f)
                    drawCircle(Color(0xFFF27970).copy(alpha = (.46f + .42f * pulse) * recordingOpacity.value),
                        1.8f + .55f * pulse, Offset(110f, 44f))
                }
            }
        }
    }
}
