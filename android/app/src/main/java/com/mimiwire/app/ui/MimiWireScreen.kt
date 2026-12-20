package com.mimiwire.app.ui

import androidx.activity.BackEventCompat
import androidx.activity.compose.BackHandler
import androidx.activity.compose.PredictiveBackHandler
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.LinearOutSlowInEasing
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.LocalOverscrollFactory
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.PagerDefaults
import androidx.compose.foundation.pager.PagerState
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.ui.Alignment
import androidx.compose.ui.BiasAlignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.composed
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.nestedscroll.NestedScrollConnection
import androidx.compose.ui.input.nestedscroll.NestedScrollSource
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.hideFromAccessibility
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.Velocity
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.MimiWireRuntime
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.ui.components.*
import com.mimiwire.app.ui.screens.*
import com.mimiwire.app.ui.theme.LocalMotionStyle
import com.mimiwire.app.ui.theme.mimiColor
import com.mimiwire.app.ui.theme.pageTitle
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlin.math.abs

private val diagnosticText = Regex(
    """(?:java|javax|kotlin|android)\.|(?:Exception|Error|Throwable)(?:\s|[:：]|$)|(?:^|\s)at\s|caused by:|failed:|[\r\n]""",
    RegexOption.IGNORE_CASE,
)

internal fun sanitizeUserNotice(raw: String?): String? {
    val text = raw?.trim()?.takeIf { it.isNotEmpty() } ?: return null
    return if (text.any { it in '\u4e00'..'\u9fff' } && !diagnosticText.containsMatchIn(text)) text
        else "操作未完成，请重试"
}

private enum class Tab(val label: String, val icon: Symbol, val title: String = label) {
    HOME("首页", Symbol.HOME, "MimiWire"), CONNECTION("连接", Symbol.LINK),
    QUALITY("音质", Symbol.AUDIO), SETTINGS("设置", Symbol.SETTINGS),
}
private enum class Detail { HEALTH, ABOUT, ONBOARDING }
private val expandedHeadingHeight = 108.dp
private val pageTurn = tween<Float>(300, easing = FastOutSlowInEasing)

@Composable
internal fun MimiWireScreen(state: Dashboard, activity: MainActivity) {
    val pager = rememberPagerState { Tab.entries.size }
    var detail by rememberSaveable {
        mutableStateOf(if (state.uiPreferences.onboardingCompleted) null else Detail.ONBOARDING)
    }
    var scanner by rememberSaveable { mutableStateOf(false) }
    var switchChannel by rememberSaveable { mutableStateOf(false) }
    var disconnectToScan by rememberSaveable { mutableStateOf(false) }
    var scanAfterDisconnect by rememberSaveable { mutableStateOf(false) }
    val permissions = rememberHealth(activity, state)
    val colors = MaterialTheme.colorScheme
    val pages = rememberSaveableStateHolder()
    val snackbar = remember { SnackbarHostState() }
    val motionStyle = LocalMotionStyle.current
    val motion = motionStyle != MotionStyle.OFF
    val playful = motionStyle == MotionStyle.PLAYFUL
    val surface by mimiColor(colors.surface, "page background")
    var presentedDetail by remember { mutableStateOf(detail) }
    val detailReveal = remember { Animatable(if (detail == null) 0f else 1f) }
    val showNav = detail == null && (!motion || presentedDetail == null)
    val canCloseDetail = detail != null && (detail != Detail.ONBOARDING || state.uiPreferences.onboardingCompleted)
    val scope = rememberCoroutineScope()
    fun selectTab(next: Tab, showChannelHint: Boolean = false) {
        if (showChannelHint || next.ordinal != pager.settledPage) switchChannel = showChannelHint
        scope.launch {
            if (motion) pager.animateScrollToPage(next.ordinal, animationSpec = pageTurn)
            else pager.scrollToPage(next.ordinal)
        }
    }
    LaunchedEffect(pager) {
        var previous = pager.settledPage
        snapshotFlow { pager.settledPage }.collect { page ->
            if (previous == Tab.CONNECTION.ordinal && page != previous) switchChannel = false
            previous = page
        }
    }
    LaunchedEffect(detail, motion) {
        val route = detail
        if (route != null) presentedDetail = route
        val target = if (route == null) 0f else 1f
        if (motion) detailReveal.animateTo(target, pageTurn) else detailReveal.snapTo(target)
        if (route == null) presentedDetail = null
    }
    val latestMessage = state.message
    val notice = remember { mutableStateOf<String?>(null) }
    LaunchedEffect(latestMessage) {
        if (!latestMessage.isNullOrBlank()) {
            notice.value = sanitizeUserNotice(latestMessage)
            MimiWireRuntime.state.update { if (it.message == latestMessage) it.copy(message = null) else it }
        }
    }
    LaunchedEffect(notice.value) {
        val message = notice.value ?: return@LaunchedEffect
        snackbar.showSnackbar(message)
        notice.value = null
    }
    LaunchedEffect(state.micPeerNotice) {
        state.micPeerNotice?.let { snackbar.showSnackbar(it) }
    }

    fun openQr() {
        if (state.connected) disconnectToScan = true else scanner = true
    }
    LaunchedEffect(scanAfterDisconnect, state.connected, state.listening) {
        if (scanAfterDisconnect && !state.connected && !state.listening) {
            scanAfterDisconnect = false
            scanner = true
        }
    }
    LaunchedEffect(state.sasAttemptId) {
        if (state.sasAttemptId != null) scanner = false
    }
    BackHandler(canCloseDetail && !motion) { detail = null }
    PredictiveBackHandler(canCloseDetail && motion) { events ->
        collectDetailPredictiveBack(
            events = events,
            currentDetail = { detail },
            initialReveal = { detailReveal.value },
            snapReveal = { value -> detailReveal.snapTo(value) },
            onCommitClose = { detail = null },
            onCancelRestore = { scope.launch { detailReveal.animateTo(1f, pageTurn) } },
        )
    }

    Scaffold(
        containerColor = surface,
        contentWindowInsets = WindowInsets.safeDrawing,
    ) { insets ->
        Box(Modifier.fillMaxSize().padding(insets).consumeWindowInsets(insets)) {
            BoxWithConstraints(Modifier.fillMaxSize().clipToBounds()) {
                val side = if (maxWidth >= 600.dp) 24.dp else 16.dp
                val detailParallax = if (motion && !showNav) Modifier.graphicsLayer {
                    translationX = -size.width * .26f * detailReveal.value
                } else Modifier
                Box(Modifier.fillMaxSize().then(detailParallax)
                    .then(if (showNav) Modifier else Modifier.clearAndSetSemantics { hideFromAccessibility() })) {
                    HorizontalPager(
                        state = pager,
                        modifier = Modifier.fillMaxSize().clipToBounds(),
                        userScrollEnabled = showNav,
                        flingBehavior = PagerDefaults.flingBehavior(pager, snapAnimationSpec = if (motion) pageTurn else snap()),
                        key = { Tab.entries[it].name },
                    ) { index ->
                        val page = Tab.entries[index]
                        pages.SaveableStateProvider(page.name) {
                            val scroll = rememberScrollState()
                            Box(Modifier.fillMaxSize().clipToBounds(), contentAlignment = Alignment.TopCenter) {
                                CompositionLocalProvider(LocalOverscrollFactory provides null) {
                                    Column(
                                        Modifier.widthIn(max = 840.dp).fillMaxWidth()
                                            .springOverscroll(enabled = motion)
                                            .verticalScroll(scroll)
                                            .padding(horizontal = side).padding(top = expandedHeadingHeight, bottom = 148.dp),
                                        verticalArrangement = Arrangement.spacedBy(12.dp),
                                    ) {
                                        CompositionLocalProvider(LocalPageVisible provides (showNav && index == pager.currentPage)) {
                                            when (page) {
                                                Tab.HOME -> HomeScreen(state, activity, permissions, ::openQr,
                                                    onQuality = { selectTab(Tab.QUALITY) },
                                                    onChangeChannel = { selectTab(Tab.CONNECTION, showChannelHint = true) })
                                                Tab.CONNECTION -> ConnectionScreen(state, activity, permissions, switchChannel, ::openQr)
                                                Tab.QUALITY -> QualityScreen(state, activity)
                                                Tab.SETTINGS -> SettingsScreen(state, activity, permissions,
                                                    onHealth = { detail = Detail.HEALTH },
                                                    onAbout = { detail = Detail.ABOUT },
                                                    onOnboarding = {
                                                        pages.removeState(Detail.ONBOARDING.name)
                                                        detail = Detail.ONBOARDING
                                                    })
                                            }
                                        }
                                    }
                                }
                                val collapsePx = with(LocalDensity.current) { (expandedHeadingHeight - 56.dp).toPx() }
                                val collapse by remember(scroll, collapsePx) {
                                    derivedStateOf { (scroll.value / collapsePx).coerceIn(0f, 1f) }
                                }
                                CollapsingHeading(page.title, collapse, side, surface) {
                                    if (page == Tab.HOME) HomeHeadingActions(state, activity, permissions) { detail = Detail.HEALTH }
                                }
                            }
                        }
                    }
                    if (!playful) Canvas(Modifier.align(Alignment.BottomCenter).fillMaxWidth().height(28.dp)) {
                        drawRect(Brush.verticalGradient(listOf(Color.Transparent, surface)))
                    }
                    val navSide = if (playful) side + 12.dp else side
                    Box(Modifier.align(Alignment.BottomCenter).widthIn(max = if (playful) 476.dp else 600.dp)
                        .fillMaxWidth().padding(horizontal = navSide).padding(bottom = 26.dp)) {
                        val tabs = bottomBarTabs(permissions, state)
                        if (playful) {
                            LiquidBottomBar(pager, tabs, enabled = showNav) { next ->
                                if (next != pager.settledPage) switchChannel = false
                            }
                        } else {
                            BottomNav(pager, tabs, enabled = showNav) { selectTab(Tab.entries[it]) }
                        }
                    }
                    if (!showNav && motion) Canvas(Modifier.matchParentSize()) {
                        drawRect(Color.Black.copy(alpha = .14f * detailReveal.value))
                    }
                }
                if (!showNav) Box(Modifier.matchParentSize()
                    .pointerInput(Unit) { awaitPointerEventScope { while (true) awaitPointerEvent() } })
                val page = if (motion) presentedDetail else detail
                if (page != null) pages.SaveableStateProvider(page.name) {
                    val edgeShadow = if (motion) Modifier.drawWithContent {
                        val width = 22.dp.toPx()
                        val edge = Offset(-width, 0f)
                        drawRect(Brush.horizontalGradient(listOf(Color.Transparent, Color.Black.copy(alpha = .20f * detailReveal.value)),
                            startX = edge.x, endX = 0f), topLeft = edge, size = Size(width, size.height))
                        drawContent()
                    } else Modifier
                    Box(
                        Modifier.fillMaxSize()
                            .graphicsLayer { translationX = if (motion) size.width * (1f - detailReveal.value) else 0f }
                            .then(edgeShadow).background(surface)
                            .then(if (detail == page) Modifier else Modifier.clearAndSetSemantics { hideFromAccessibility() }),
                        contentAlignment = Alignment.TopCenter,
                    ) {
                        if (page == Detail.ONBOARDING) {
                            OnboardingScreen(onFinish = {
                                if (!state.uiPreferences.onboardingCompleted) {
                                    MimiWireRuntime.updateUiPreferences(activity) { it.copy(onboardingCompleted = true) }
                                }
                                detail = null
                            })
                        } else CompositionLocalProvider(LocalOverscrollFactory provides null) {
                            Column(
                                Modifier.widthIn(max = 840.dp).fillMaxWidth()
                                    .springOverscroll(enabled = motion)
                                    .verticalScroll(rememberScrollState())
                                    .padding(horizontal = side).padding(top = 16.dp, bottom = 24.dp),
                                verticalArrangement = Arrangement.spacedBy(12.dp),
                            ) {
                                CompositionLocalProvider(LocalPageVisible provides (page == detail)) {
                                    when (page) {
                                        Detail.HEALTH -> HealthScreen(permissions, state.uiPreferences.hideBackgroundGuide,
                                            activity) { detail = null }
                                        Detail.ABOUT -> AboutScreen(activity) { detail = null }
                                        Detail.ONBOARDING -> Unit
                                    }
                                }
                            }
                        }
                    }
                }
            }
            SnackbarHost(snackbar, Modifier.align(Alignment.BottomCenter).padding(bottom = if (showNav) 98.dp else 8.dp))
        }
    }
    if (scanner && !state.connected && state.sas == null) {
        QrPairingSheet(
            onDismiss = { scanner = false },
            onQr = activity::armQr,
            onRead = {
                scanner = false
                detail = null
                selectTab(Tab.CONNECTION)
            },
            cameraPermission = permissions.camera,
        )
    }
    if (disconnectToScan) {
        AlertDialog(
            onDismissRequest = { disconnectToScan = false },
            title = { Text("断开后扫码配对？") },
            text = { Text("当前音频会停止。") },
            confirmButton = { TextButton(onClick = {
                disconnectToScan = false
                scanAfterDisconnect = true
                activity.listen(false)
            }) { Text("断开并扫码") } },
            dismissButton = { TextButton(onClick = { disconnectToScan = false }) { Text("取消") } },
        )
    }
    SasDialog(state, activity::decideSas)
}

@Composable
private fun CollapsingHeading(
    title: String, fraction: Float, side: Dp, surface: Color, actions: @Composable RowScope.() -> Unit,
) {
    val colors = MaterialTheme.colorScheme
    val height = 56.dp + (expandedHeadingHeight - 56.dp) * (1f - fraction)
    val fill = lerp(surface, colors.surfaceContainer, fraction)
    Box(Modifier.fillMaxWidth().height(height).background(fill), contentAlignment = Alignment.TopCenter) {
        Box(Modifier.widthIn(max = 840.dp).fillMaxSize().padding(horizontal = side)) {
            val style = pageTitle.copy(fontSize = (34f - 13f * fraction).sp, lineHeight = (42f - 14f * fraction).sp)
            Text(title, modifier = Modifier.align(BiasAlignment(fraction - 1f, 1f - fraction))
                .padding(bottom = 7.dp * (1f - fraction)).semantics { heading() },
                style = style, maxLines = 1, overflow = TextOverflow.Ellipsis)
            Row(Modifier.align(Alignment.TopEnd).height(56.dp), verticalAlignment = Alignment.CenterVertically, content = actions)
        }
    }
}

@Composable
private fun bottomBarTabs(health: HealthStatus, state: Dashboard): List<BottomBarTab> {
    val colors = MaterialTheme.colorScheme
    return Tab.entries.map { tab ->
        val dot = when (tab) {
            Tab.CONNECTION -> if (state.pairedPeers.isEmpty() || !health.bluetooth.ok) colors.tertiary else null
            Tab.SETTINGS -> when {
                health.critical -> colors.error
                health.passed < health.total || state.hasLegacyVolumeRecord || state.sourceMuteRestorePending ||
                    state.sourceMuteCleanupPending -> colors.tertiary
                else -> null
            }
            else -> null
        }
        BottomBarTab(tab.label, tab.icon, dot)
    }
}

@Composable
private fun BottomNav(pager: PagerState, tabs: List<BottomBarTab>, enabled: Boolean, onSelect: (Int) -> Unit) {
    val colors = MaterialTheme.colorScheme
    val shape = CircleShape
    val rtl = LocalLayoutDirection.current == LayoutDirection.Rtl
    val fill by mimiColor(colors.surfaceContainer.copy(alpha = .96f), "nav surface")
    val selectedFill by mimiColor(colors.secondaryContainer, "nav selection")
    BoxWithConstraints(Modifier.fillMaxWidth().height(64.dp).shadow(5.dp, shape)
        .clip(shape).border(1.dp, colors.outlineVariant.copy(alpha = .68f), shape)) {
        val cell = maxWidth / tabs.size
        val pillWidth = minOf(76.dp, cell - 6.dp)
        Box(Modifier.matchParentSize().background(fill))
        Box(Modifier.align(Alignment.CenterStart).width(pillWidth).height(48.dp).graphicsLayer {
            val page = pager.currentPage + pager.currentPageOffsetFraction
            val x = (cell * page + (cell - pillWidth) / 2).toPx()
            translationX = if (rtl) -x else x
        }.background(selectedFill, shape))
        Row(Modifier.fillMaxSize().selectableGroup(), verticalAlignment = Alignment.CenterVertically) {
            tabs.forEachIndexed { index, tab ->
                val active = pager.currentPage == index
                val tint by mimiColor(if (active) colors.onSecondaryContainer else colors.onSurfaceVariant, "tab content")
                Box(Modifier.weight(1f).fillMaxHeight()
                    .selectable(active, enabled = enabled, role = Role.Tab, onClick = { onSelect(index) })
                    .semantics { if (tab.dot != null) contentDescription = tab.accessibilityLabel },
                    contentAlignment = Alignment.Center) {
                    Box(Modifier.width(pillWidth).height(48.dp), contentAlignment = Alignment.Center) {
                        Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Glyph(tab.icon, tint = tint, size = 20.dp)
                            Text(tab.label, fontSize = 11.sp, lineHeight = 13.sp, color = tint)
                        }
                        if (tab.dot != null) Box(Modifier.align(Alignment.TopEnd).padding(top = 5.dp, end = 8.dp)
                            .size(7.dp).background(tab.dot, CircleShape))
                    }
                }
            }
        }
    }
}

internal suspend fun <T : Any> collectDetailPredictiveBack(
    events: kotlinx.coroutines.flow.Flow<BackEventCompat>,
    currentDetail: () -> T?,
    initialReveal: () -> Float,
    snapReveal: suspend (Float) -> Unit,
    onCommitClose: (T) -> Unit,
    onCancelRestore: (T) -> Unit,
) {
    val openDetail = currentDetail()
    val initial = if (openDetail != null) initialReveal() else 0f
    try {
        events.collect { event ->
            if (openDetail != null && currentDetail() == openDetail) {
                snapReveal(initial * (1f - event.progress.coerceIn(0f, 1f)))
            }
        }
        if (openDetail != null && currentDetail() == openDetail) {
            onCommitClose(openDetail)
        }
    } catch (cancelled: CancellationException) {
        if (openDetail != null && currentDetail() == openDetail) {
            onCancelRestore(openDetail)
        }
        throw cancelled
    }
}

private fun Modifier.springOverscroll(enabled: Boolean): Modifier = composed {
    if (!enabled) return@composed this
    val scope = rememberCoroutineScope()
    val overscroll = remember { Animatable(0f) }
    val maxPullPx = with(LocalDensity.current) { 48.dp.toPx() }
    val maxImpulsePx = with(LocalDensity.current) { 28.dp.toPx() }
    val rebound = remember { spring<Float>(dampingRatio = 0.86f, stiffness = 480f) }
    val flingRebound = remember { spring<Float>(dampingRatio = 0.82f, stiffness = 420f) }
    val compression = remember { tween<Float>(90, easing = LinearOutSlowInEasing) }
    val connection = remember(scope, maxPullPx, maxImpulsePx) {
        object : NestedScrollConnection {
            private var reboundJob: Job? = null
            private var touchId = 0L
            private var flingTouchId = 0L

            fun interruptRebound() {
                touchId++
                if (reboundJob?.isActive == true) {
                    reboundJob?.cancel()
                    snapPull(0f)
                }
            }

            private fun snapPull(value: Float) {
                scope.launch(start = CoroutineStart.UNDISPATCHED) { overscroll.snapTo(value) }
            }

            private fun damped(delta: Float): Float {
                val cur = overscroll.value
                val ratio = (abs(cur) / maxPullPx).coerceIn(0f, 1f)
                val resistance = (1f - ratio) * (1f - ratio) * 0.42f
                return (cur + delta * resistance).coerceIn(-maxPullPx, maxPullPx)
            }

            override fun onPreScroll(available: Offset, source: NestedScrollSource): Offset {
                if (source != NestedScrollSource.UserInput || available.y == 0f) return Offset.Zero
                val cur = overscroll.value
                if ((cur > 0f && available.y < 0f) || (cur < 0f && available.y > 0f)) {
                    val next = if (cur > 0f) (cur + available.y).coerceAtLeast(0f)
                        else (cur + available.y).coerceAtMost(0f)
                    val consumed = next - cur
                    snapPull(next)
                    return Offset(0f, consumed)
                }
                return Offset.Zero
            }

            override fun onPostScroll(consumed: Offset, available: Offset, source: NestedScrollSource): Offset {
                if (source == NestedScrollSource.UserInput && available.y != 0f) {
                    val next = damped(available.y)
                    snapPull(next)
                    return Offset(0f, available.y)
                }
                return Offset.Zero
            }

            override suspend fun onPreFling(available: Velocity): Velocity {
                flingTouchId = touchId
                if (abs(overscroll.value) > 0.5f) {
                    reboundJob = scope.launch(start = CoroutineStart.UNDISPATCHED) { overscroll.animateTo(0f, rebound) }
                    return Velocity(0f, available.y)
                }
                return Velocity.Zero
            }

            override suspend fun onPostFling(consumed: Velocity, available: Velocity): Velocity {
                if (flingTouchId != touchId || reboundJob?.isActive == true) return Velocity.Zero
                if (abs(available.y) > 80f) {
                    val impulse = (available.y / 65f).coerceIn(-maxImpulsePx, maxImpulsePx)
                    reboundJob = scope.launch(start = CoroutineStart.UNDISPATCHED) {
                        overscroll.animateTo(impulse, compression)
                        overscroll.animateTo(0f, flingRebound)
                    }
                    return Velocity(0f, available.y)
                }
                if (overscroll.value != 0f) {
                    reboundJob = scope.launch(start = CoroutineStart.UNDISPATCHED) { overscroll.animateTo(0f, rebound) }
                }
                return Velocity.Zero
            }
        }
    }
    this.pointerInput(connection) {
        awaitEachGesture {
            awaitFirstDown(requireUnconsumed = false, pass = PointerEventPass.Initial)
            connection.interruptRebound()
        }
    }.nestedScroll(connection).graphicsLayer { translationY = overscroll.value }
}
