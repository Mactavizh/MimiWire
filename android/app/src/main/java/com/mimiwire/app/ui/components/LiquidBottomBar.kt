package com.mimiwire.app.ui.components

import android.graphics.RenderEffect as AndroidRenderEffect
import android.graphics.RuntimeShader
import android.os.Build
import android.os.SystemClock
import androidx.annotation.RequiresApi
import androidx.compose.animation.core.EaseOut
import androidx.compose.animation.core.animate
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.spring
import androidx.compose.foundation.MutatePriority
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.awaitHorizontalTouchSlopOrCancellation
import androidx.compose.foundation.gestures.horizontalDrag
import androidx.compose.foundation.interaction.collectIsDraggedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.pager.PagerState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.State
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.RoundRect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.ClipOp
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.RenderEffect
import androidx.compose.ui.graphics.asComposeRenderEffect
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.clipPath
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.layer.drawLayer
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.graphics.rememberGraphicsLayer
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.input.pointer.util.VelocityTracker
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.hideFromAccessibility
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.util.lerp
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import kotlin.math.abs
import kotlin.math.roundToInt
import kotlin.math.sign

internal data class BottomBarTab(val label: String, val icon: Symbol, val dot: Color?) {
    val accessibilityLabel: String get() = if (dot == null) label else "$label，有待处理项"
}

private val tabHeight = 56.dp
private const val heldScale = 1.20f
private const val flightScale = 1.07f
private val valueSpring = spring<Float>(dampingRatio = .95f, stiffness = 900f)
private val velocitySpring = spring<Float>(dampingRatio = .65f, stiffness = 360f)
private val pressSpring = spring<Float>(dampingRatio = .85f, stiffness = 620f)
private val scaleXSpring = spring<Float>(dampingRatio = .68f, stiffness = 340f)
private val scaleYSpring = spring<Float>(dampingRatio = .72f, stiffness = 340f)
private val panelSpring = spring<Float>(dampingRatio = .9f, stiffness = 360f)

private class DampedDragState(private val pager: PagerState) {
    private data class Flight(val page: Int, val arrivalDistance: Float)

    private val tracker = VelocityTracker()
    private var lastSample = -1L
    private var flight by mutableStateOf<Flight?>(null)
    private var flightJob: Job? = null
    var held by mutableStateOf(false)
        private set
    var panelFraction by mutableFloatStateOf(0f)
        private set
    var speed by mutableFloatStateOf(0f)
        private set
    val value: Float get() = pager.currentPage + pager.currentPageOffsetFraction

    fun press() { held = true }

    fun release() {
        held = false
        panelFraction = 0f
    }

    fun dragPanel(fraction: Float) {
        panelFraction = sign(fraction) * EaseOut.transform(abs(fraction).coerceIn(0f, 1f))
    }

    fun isRaised(pageDragged: Boolean): Boolean {
        if (held || pageDragged) return true
        val currentFlight = flight
        if (currentFlight != null) return abs(value - currentFlight.page) > currentFlight.arrivalDistance
        return pager.isScrollInProgress && abs(value - pager.targetPage) > .025f
    }

    fun trackVelocity(position: Float) {
        val now = SystemClock.uptimeMillis()
        if (now == lastSample) return
        tracker.addPosition(now, Offset(position, 0f))
        lastSample = now
        speed = abs(tracker.calculateVelocity().x)
    }

    fun resetVelocity() {
        tracker.resetTracking()
        lastSample = -1L
        speed = 0f
    }

    fun cancelFlight() {
        flightJob?.cancel()
        flightJob = null
        flight = null
    }

    fun flyTo(scope: CoroutineScope, page: Int, liftFirst: Boolean) {
        cancelFlight()
        val distance = abs(value - page)
        if (distance < .001f) return
        val newFlight = Flight(page, maxOf(.001f, distance * .025f))
        flight = newFlight
        flightJob = scope.launch {
            try {
                pager.scroll {
                    val stride = pager.layoutInfo.pageSize + pager.layoutInfo.pageSpacing
                    with(pager) {
                        updateTargetPage(page)
                        animate(value, page.toFloat(), animationSpec = valueSpring) { position, _ ->
                            scrollBy((position - value) * stride)
                        }
                        updateCurrentPage(page, 0f)
                    }
                }
            } finally {
                if (flight === newFlight) flight = null
            }
        }
    }

    suspend fun dragPages(positions: Channel<Float>) {
        pager.scroll(MutatePriority.UserInput) {
            val stride = pager.layoutInfo.pageSize + pager.layoutInfo.pageSpacing
            for (position in positions) scrollBy((position - value) * stride)
        }
    }
}

@Composable
internal fun LiquidBottomBar(pager: PagerState, tabs: List<BottomBarTab>, enabled: Boolean, onSelect: (Int) -> Unit) {
    val colors = MaterialTheme.colorScheme
    val scope = rememberCoroutineScope()
    val onSelectLatest by rememberUpdatedState(onSelect)
    val drag = remember(pager) { DampedDragState(pager) }
    val pageDragged = pager.interactionSource.collectIsDraggedAsState()
    val glassActive by remember(drag) { derivedStateOf { drag.held } }
    val raised by remember(drag, pageDragged) { derivedStateOf { drag.isRaised(pageDragged.value) } }
    val press = animateFloatAsState(if (glassActive) 1f else if (raised) .35f else 0f, pressSpring, label = "liquid lift")
    val targetScale = when {
        glassActive -> heldScale
        raised -> flightScale
        else -> 1f
    }
    val baseScaleX = animateFloatAsState(targetScale, scaleXSpring, label = "liquid width")
    val baseScaleY = animateFloatAsState(targetScale, scaleYSpring, label = "liquid height")
    val velocity = animateFloatAsState(drag.speed, velocitySpring, label = "liquid velocity")
    val panelOffset = animateFloatAsState(drag.panelFraction, if (drag.held) snap() else panelSpring, label = "liquid panel")
    val rtl = LocalLayoutDirection.current == LayoutDirection.Rtl
    val lens = remember(drag, tabs.size, rtl, press, baseScaleX, baseScaleY, velocity) {
        LiquidLens(drag, tabs.size, rtl, press, baseScaleX, baseScaleY, velocity)
    }
    val panelFill = remember(colors) {
        val isDark = colors.surface.red * .299f + colors.surface.green * .587f + colors.surface.blue * .114f < .5f
        val baseAlpha = if (isDark) .90f else .95f
        Brush.verticalGradient(listOf(
            lerp(colors.surfaceBright, colors.primaryContainer, .08f).copy(alpha = (baseAlpha + .03f).coerceAtMost(.98f)),
            colors.surfaceContainerHigh.copy(alpha = baseAlpha),
            colors.surfaceContainerHighest.copy(alpha = (baseAlpha + .02f).coerceAtMost(.98f)),
        ))
    }
    val panelRim = remember(colors) {
        Brush.verticalGradient(listOf(
            colors.surfaceBright.copy(alpha = .98f),
            colors.outlineVariant.copy(alpha = .44f),
            colors.outlineVariant.copy(alpha = .72f),
        ))
    }

    LaunchedEffect(drag) {
        snapshotFlow { drag.value }.collectLatest { position ->
            drag.trackVelocity(position)
            delay(64)
            drag.resetVelocity()
        }
    }
    LaunchedEffect(drag, enabled) {
        if (!enabled) drag.cancelFlight()
    }
    val gestures = if (enabled) Modifier.pointerInput(drag, rtl, tabs.size) {
        coroutineScope {
            awaitEachGesture {
                val down = awaitFirstDown(requireUnconsumed = false, pass = PointerEventPass.Initial)
                drag.press()
                try {
                    val start = awaitHorizontalTouchSlopOrCancellation(down.id) { change, _ -> change.consume() }
                        ?: return@awaitEachGesture
                    val cell = size.width.toFloat() / tabs.size
                    if (cell <= 0f) return@awaitEachGesture
                    drag.cancelFlight()
                    val updates = Channel<Float>(Channel.CONFLATED)
                    var target = pager.currentPage
                    fun update(x: Float) {
                        val along = if (rtl) size.width - x else x
                        val position = (along / cell - .5f).coerceIn(0f, tabs.lastIndex.toFloat())
                        target = position.roundToInt()
                        drag.dragPanel((x - down.position.x) / cell)
                        updates.trySend(position)
                    }
                    launch {
                        drag.dragPages(updates)
                        onSelectLatest(target)
                        drag.flyTo(scope, target, liftFirst = false)
                    }
                    try {
                        update(start.position.x)
                        horizontalDrag(start.id) { change ->
                            update(change.position.x)
                            change.consume()
                        }
                    } finally {
                        updates.close()
                    }
                } finally {
                    drag.release()
                }
            }
        }
    } else Modifier

    BoxWithConstraints(Modifier.fillMaxWidth().height(64.dp).then(gestures), contentAlignment = Alignment.Center) {
        val cell = maxWidth / tabs.size
        Box(Modifier.matchParentSize().graphicsLayer {
            val scale = lerp(1f, 1f + 8.dp.toPx() / size.width.coerceAtLeast(1f), press.value)
            scaleX = scale
            scaleY = scale
            translationX = 3.5.dp.toPx() * panelOffset.value
        }, contentAlignment = Alignment.Center) {
            Box(Modifier.matchParentSize().shadow(8.dp, CircleShape)
                .background(panelFill, CircleShape).border(1.dp, panelRim, CircleShape))
            LiquidTabArt(tabs, colors.onSurfaceVariant, lens.withoutSelection())
            LiquidGlass(lens, Modifier.align(Alignment.CenterStart).width(cell).height(tabHeight))
            LiquidTabArt(tabs, colors.primary, lens.selection(), press)
        }
        Row(Modifier.matchParentSize().selectableGroup()) {
            tabs.forEachIndexed { index, tab ->
                Box(Modifier.weight(1f).fillMaxHeight().selectable(
                    selected = pager.currentPage == index,
                    enabled = enabled,
                    role = Role.Tab,
                    interactionSource = null,
                    indication = null,
                    onClick = {
                        onSelectLatest(index)
                        drag.flyTo(scope, index, liftFirst = true)
                    },
                ).semantics { contentDescription = tab.accessibilityLabel })
            }
        }
    }
}

private class LiquidLens(
    private val drag: DampedDragState,
    private val tabCount: Int,
    private val rtl: Boolean,
    val press: State<Float>,
    private val baseScaleX: State<Float>,
    private val baseScaleY: State<Float>,
    private val velocity: State<Float>,
) {
    val scaleX: Float get() = baseScaleX.value / (1f - (velocity.value / 14f * .35f).coerceIn(-.06f, .06f))
    val scaleY: Float get() = baseScaleY.value * (1f - (velocity.value / 14f * .16f).coerceIn(-.05f, .05f))

    fun offset(cellWidth: Float) = cellWidth * drag.value * if (rtl) -1f else 1f
    fun tabWidth(width: Float) = width / tabCount

    fun center(size: Size): Offset {
        val tabCenter = tabWidth(size.width) * (drag.value + .5f)
        return Offset(if (rtl) size.width - tabCenter else tabCenter, size.height * .5f)
    }

    private fun outline(path: Path, size: Size) {
        val center = center(size)
        val width = tabWidth(size.width)
        val halfWidth = width * scaleX * .5f
        val halfHeight = size.height * scaleY * .5f
        val radius = minOf(width, size.height) * .5f
        val bounds = Rect(center.x - halfWidth, center.y - halfHeight, center.x + halfWidth, center.y + halfHeight)
        path.rewind()
        path.addRoundRect(RoundRect(bounds, CornerRadius(radius * scaleX, radius * scaleY)))
    }

    fun withoutSelection() = Modifier.drawWithCache {
        val path = Path()
        onDrawWithContent {
            outline(path, size)
            clipPath(path, ClipOp.Difference) { this@onDrawWithContent.drawContent() }
        }
    }

    @Composable
    fun selection(): Modifier {
        val tabsBackdrop = rememberGraphicsLayer()
        val shader = if (Build.VERSION.SDK_INT >= 33) remember { LiquidRefraction() } else null
        return Modifier.drawWithCache {
            val path = Path()
            val refractionHeight = 4.5.dp.toPx()
            val refractionAmount = 3.0.dp.toPx()
            onDrawWithContent {
                val progress = press.value
                if (Build.VERSION.SDK_INT >= 33 && shader != null && progress > .45f) {
                    val strength = ((progress - .45f) / .55f).coerceIn(0f, 1f)
                    tabsBackdrop.record { this@onDrawWithContent.drawContent() }
                    tabsBackdrop.renderEffect = shader.effect(
                        center = center(size),
                        halfSize = Size(tabWidth(size.width) * .5f, size.height * .5f),
                        scale = Size(scaleX, scaleY),
                        height = refractionHeight * strength,
                        amount = refractionAmount * strength,
                    )
                    drawLayer(tabsBackdrop)
                } else {
                    outline(path, size)
                    clipPath(path) { this@onDrawWithContent.drawContent() }
                }
            }
        }
    }
}

@Composable
private fun LiquidTabArt(tabs: List<BottomBarTab>, color: Color, overlay: Modifier, press: State<Float>? = null) {
    Row(Modifier.fillMaxWidth().height(tabHeight).clearAndSetSemantics { hideFromAccessibility() }.then(overlay),
        verticalAlignment = Alignment.CenterVertically) {
        for (tab in tabs) {
            Box(Modifier.weight(1f).fillMaxHeight(), contentAlignment = Alignment.Center) {
                Column(
                    Modifier.graphicsLayer {
                        val scale = lerp(1f, 1.12f, press?.value ?: 0f)
                        scaleX = scale
                        scaleY = scale
                    },
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(2.dp),
                ) {
                    Glyph(tab.icon, tint = color, size = 20.dp)
                    Text(tab.label, fontSize = 11.sp, lineHeight = 13.sp, color = color)
                }
                if (tab.dot != null) Box(Modifier.align(Alignment.TopEnd).padding(top = 8.dp, end = 10.dp)
                    .size(7.dp).background(tab.dot, CircleShape))
            }
        }
    }
}

@Composable
private fun LiquidGlass(lens: LiquidLens, modifier: Modifier) {
    val colors = MaterialTheme.colorScheme
    Box(modifier.graphicsLayer {
        translationX = lens.offset(size.width)
        scaleX = lens.scaleX
        scaleY = lens.scaleY
        shape = CircleShape
        shadowElevation = lerp(2.dp.toPx(), 7.dp.toPx(), lens.press.value)
        clip = false
    }.drawWithCache {
        val fill = Brush.verticalGradient(listOf(
            lerp(colors.surfaceBright, colors.primaryContainer, .18f),
            lerp(colors.surfaceContainerHigh, colors.primaryContainer, .43f),
            colors.primaryContainer,
        ))
        val rim = Brush.verticalGradient(colorStops = arrayOf(
            0f to Color.White.copy(alpha = .82f),
            .32f to colors.surfaceBright.copy(alpha = .32f),
            .62f to colors.primary.copy(alpha = .16f),
            1f to colors.surfaceBright.copy(alpha = .84f),
        ))
        val innerShadow = Brush.verticalGradient(listOf(
            colors.onSurface.copy(alpha = .15f), Color.Transparent, colors.onSurface.copy(alpha = .13f),
        ))
        val radius = size.minDimension * .5f
        val stroke = 1.25.dp.toPx()
        val rimSize = Size((size.width - stroke).coerceAtLeast(0f), (size.height - stroke).coerceAtLeast(0f))
        val shadowSize = Size((size.width - stroke * 4f).coerceAtLeast(0f), (size.height - stroke * 4f).coerceAtLeast(0f))
        onDrawBehind {
            val p = lens.press.value
            drawRoundRect(fill, cornerRadius = CornerRadius(radius), alpha = lerp(.88f, .16f, p))
            if (p > .02f) {
                drawRoundRect(
                    Brush.verticalGradient(listOf(Color.White.copy(alpha = .42f * p), Color.Transparent, Color.White.copy(alpha = .18f * p))),
                    cornerRadius = CornerRadius(radius),
                )
            }
            drawRoundRect(innerShadow, topLeft = Offset(stroke * 2f, stroke * 2f), size = shadowSize,
                cornerRadius = CornerRadius((radius - stroke * 2f).coerceAtLeast(0f)), style = Stroke(stroke * 2f), alpha = lerp(.35f, 1f, p))
            drawRoundRect(rim, topLeft = Offset(stroke * .5f, stroke * .5f), size = rimSize,
                cornerRadius = CornerRadius((radius - stroke * .5f).coerceAtLeast(0f)), style = Stroke(stroke))
        }
    })
}

@RequiresApi(33)
private class LiquidRefraction {
    private val shader = RuntimeShader(
        """
        uniform shader content;
        uniform float2 center;
        uniform float2 halfSize;
        uniform float2 lensScale;
        uniform float refractionHeight;
        uniform float refractionAmount;
        uniform float chromaticAberration;

        half4 main(float2 p) {
            float radius = min(halfSize.x, halfSize.y);
            float2 relative = (p - center) / lensScale;
            float2 core = halfSize - radius;
            float2 q = abs(relative) - core;
            float distanceToEdge = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - radius;
            if (distanceToEdge >= 0.5) return half4(0.0);

            float2 normal = relative - clamp(relative, -core, core);
            normal /= max(length(normal), 0.001);
            float edge = 1.0 - smoothstep(0.0, refractionHeight, -distanceToEdge);
            float2 displacement = normal * (edge * refractionAmount);
            float2 spread = displacement * chromaticAberration;
            float2 samplePoint = p - displacement;
            half4 red = content.eval(samplePoint + spread);
            half4 green = content.eval(samplePoint);
            half4 blue = content.eval(samplePoint - spread);
            half alpha = max(max(red.a, green.a), blue.a);
            return half4(red.r, green.g, blue.b, alpha) * half(1.0 - smoothstep(-0.5, 0.5, distanceToEdge));
        }
        """.trimIndent(),
    )

    fun effect(center: Offset, halfSize: Size, scale: Size, height: Float, amount: Float): RenderEffect {
        shader.setFloatUniform("center", center.x, center.y)
        shader.setFloatUniform("halfSize", halfSize.width, halfSize.height)
        shader.setFloatUniform("lensScale", scale.width, scale.height)
        shader.setFloatUniform("refractionHeight", height)
        shader.setFloatUniform("refractionAmount", amount)
        shader.setFloatUniform("chromaticAberration", .14f)
        return AndroidRenderEffect.createRuntimeShaderEffect(shader, "content").asComposeRenderEffect()
    }
}
