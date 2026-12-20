package com.mimiwire.app.ui.screens

import androidx.compose.animation.animateContentSize
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.mimiwire.app.audio.WavRecordingState
import com.mimiwire.app.crypto.LinkFraming
import com.mimiwire.app.net.LinkChannel
import com.mimiwire.app.service.CaptureMode
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.MicBlockReason
import com.mimiwire.app.service.S1CaptureMode
import com.mimiwire.app.service.S1PauseReason
import com.mimiwire.app.service.StreamFlow
import com.mimiwire.app.ui.*
import com.mimiwire.app.ui.components.*
import com.mimiwire.app.ui.theme.LocalMimiDark
import com.mimiwire.app.ui.theme.cardBorder
import com.mimiwire.app.ui.theme.cardShape
import com.mimiwire.app.ui.theme.groupedCardShape
import com.mimiwire.app.ui.theme.mimiColor
import com.mimiwire.app.ui.theme.mimiSpring
import com.mimiwire.app.ui.theme.tabular
import kotlinx.coroutines.launch

private val streamIcons = listOf(Symbol.PHONE, Symbol.COMPUTER, Symbol.MIC, Symbol.HEADPHONES)
private var rootMuteNoticeDismissed by mutableStateOf(false)

@Composable
internal fun HomeScreen(
    state: Dashboard, activity: MainActivity, health: HealthStatus, onQr: () -> Unit,
    onQuality: () -> Unit, onChangeChannel: () -> Unit,
) {
    val colors = MaterialTheme.colorScheme
    val started = isStarted() && LocalPageVisible.current
    val haptic = LocalHapticFeedback.current
    val flows = listOf(state.flow, state.stream2Flow, state.micFlow, state.stream4Flow)
    val activeIds = flows.mapIndexedNotNull { index, flow -> (index + 1).takeIf { flow.active } }
    val activeMask = activeIds.fold(0) { bits, stream -> bits or (1 shl stream) }
    var lastMask by rememberSaveable { mutableIntStateOf(0) }
    var focus by rememberSaveable { mutableIntStateOf(0) }
    var brandTwitch by remember { mutableIntStateOf(0) }
    var lastPreset by rememberSaveable { mutableStateOf(state.selectedPresetId) }
    var processing by rememberSaveable { mutableStateOf(state.micProcessing) }
    val anchors = remember { List(4) { BringIntoViewRequester() } }
    val streamSection = remember { BringIntoViewRequester() }
    val scope = rememberCoroutineScope()
    val visibleFocus = if (state.s1PauseReason != null && focus == 0 && activeIds.isEmpty()) 1 else focus
    val samples = rememberMeters(listOf(state.meter, state.stream2Meter, state.micMeter, state.stream4Meter),
        enabled = started && state.connected && activeMask != 0)
    LaunchedEffect(activeMask, state.link.sessionGeneration, started) {
        if (!started) return@LaunchedEffect
        if (activeMask and lastMask.inv() != 0) brandTwitch++
        val incoming = listOf(4, 2).firstOrNull { activeMask and (1 shl it) != 0 && lastMask and (1 shl it) == 0 }
        if (incoming != null) {
            focus = incoming
            lastMask = activeMask
            haptic.performHapticFeedback(HapticFeedbackType.SegmentTick)
            withFrameNanos { }
            anchors[incoming - 1].bringIntoView()
        } else {
            if (activeMask != lastMask && (focus !in activeIds || lastMask == 0)) focus = activeIds.firstOrNull() ?: 0
            lastMask = activeMask
        }
    }
    LaunchedEffect(state.selectedPresetId, started) {
        if (started && lastPreset != state.selectedPresetId) {
            lastPreset = state.selectedPresetId
            brandTwitch++
        }
    }
    ConnectionHero(state, started, brandTwitch) { samples.maxOf { it.value.energy } }
    if (state.connected && state.stats?.degraded == true) {
        FilledTonalButton(onClick = onChangeChannel) { Text("切换通道") }
    }
    Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        if (state.connected) {
            Bento(state.activeCount.toString(), "路音频进行中", Modifier.weight(1f), number = true) {
                scope.launch { streamSection.bringIntoView() }
            }
            val framing = if (state.link.telemetry == "lan_udp") LinkFraming.UDP else LinkFraming.STREAM
            val bluetooth = state.currentChannel == LinkChannel.BLUETOOTH
            val presetConfig = if (state.activeCount > 0) state.activeConfig
                else state.selectedPresetId.config(framing, bluetooth)
            val summary = if (presetConfig.codec == "pcm16") "PCM · 48 kHz"
                else "Opus · ${presetConfig.bitrateKbps} kbps"
            Bento(state.selectedPresetId.label, summary, Modifier.weight(1f), onClick = onQuality)
        } else {
            val last = state.pairedPeers.maxByOrNull { it.lastConnectedEpochMs }?.let {
                it.displayName?.takeIf(String::isNotBlank) ?: "已配对电脑"
            }
            val title = when {
                state.listening -> "等待电脑连接"
                last != null -> "上次连接"
                else -> "启动监听"
            }
            val label = when {
                state.listening -> "点击停止监听"
                last != null -> "$last · 点击开启监听"
                else -> "等待已配对电脑"
            }
            Bento(title, label, Modifier.weight(1f)) { activity.listen(!state.listening) }
            Bento("扫码配对", "添加电脑", Modifier.weight(1f), onClick = onQr)
        }
    }
    MuteBanners(state, activity)
    if (!state.connected) {
        Panel {
            Column(Modifier.fillMaxWidth(), horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Note("连接电脑后可使用 4 路音频")
                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    for (symbol in streamIcons) IconTile(symbol, size = 30.dp)
                }
            }
        }
        if (state.wavRecordingState in listOf(WavRecordingState.SAVING, WavRecordingState.SAVED, WavRecordingState.FAILED)) {
            Panel { RecordingStatus(state) }
        }
        return
    }
    Section("音频")
    Group(4) { index ->
        val id = index + 1
        val flow = flows[index]
        val active = flow.active
        val expanded = when (id) {
            1 -> focus == 1 && (active || state.s1PauseReason != null) || state.s1PauseReason != null && visibleFocus == 1
            3 -> if (active) focus == 3 else focus == 3 || flow == StreamFlow.Starting
            else -> active && focus == id
        }
        val canExpand = active || id == 3 || (id == 1 && state.s1PauseReason != null)
        val background by mimiColor(
            if (active) lerp(colors.surfaceContainerLow, colors.primaryContainer, .45f) else colors.surfaceContainerLow, "stream card",
        )
        val rootOn = id == 1 && flow.running && state.mode == CaptureMode.RootSubmix
        val mode = if (flow.running && id == 1) when (state.s1CaptureMode) {
            S1CaptureMode.STANDARD -> " · 标准模式"
            S1CaptureMode.ROOT -> " · Root 模式"
            S1CaptureMode.NONE -> ""
        } else ""
        var subtitle = when (id) {
            1 -> "在电脑上播放$mode"
            2 -> "在手机上播放"
            3 -> "作为电脑麦克风"
            else -> "在手机上监听或录音"
        }
        if (flow == StreamFlow.ErrorRecoverable) subtitle += " · 音频中断"
        Surface(
            shape = groupedCardShape(index, 4), color = background, border = cardBorder(highlighted = active),
            modifier = Modifier.fillMaxWidth().animateContentSize(mimiSpring()),
        ) {
            Column {
                val expandable = if (canExpand) Modifier
                    .semantics { stateDescription = if (expanded) "已展开" else "已收起" }
                    .clickable(onClickLabel = if (expanded) "收起音频详情" else "展开音频详情") {
                        focus = if (focus == id) 0 else id
                    } else Modifier
                val sectionAnchor = if (id == 1) Modifier.bringIntoViewRequester(streamSection) else Modifier
                Row(
                    Modifier.fillMaxWidth().then(sectionAnchor).then(expandable)
                        .heightIn(min = 72.dp).padding(horizontal = 12.dp, vertical = 8.dp),
                    verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    IconTile(streamIcons[index], active, 40.dp)
                    Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(3.dp)) {
                        Text(streamName(id), style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                        Note(subtitle)
                        if (active && !expanded) AudioMeter(samples[index], compact = true)
                    }
                    when (id) {
                        1 -> Switch(
                            checked = flow.running || flow == StreamFlow.WaitingAuth,
                            onCheckedChange = activity::capture,
                            modifier = Modifier.semantics { contentDescription = "共享手机声音" },
                        )
                        3 -> when {
                            state.micBlockReason == MicBlockReason.RECORD_AUDIO || !health.mic.ok ->
                                TextButton(onClick = health.mic.action, contentPadding = PaddingValues(horizontal = 6.dp)) { Text(health.mic.actionLabel) }
                            state.micBlockReason == MicBlockReason.FOREGROUND_REQUIRED ->
                                Note("请在手机前台继续", Modifier.widthIn(max = 95.dp))
                            else -> Switch(checked = flow.running, onCheckedChange = { activity.mic(it, processing) },
                                modifier = Modifier.semantics { contentDescription = "共享手机麦克风" })
                        }
                        else -> if (flow.running) {
                            val muted = if (id == 2) state.stream2Muted else state.stream4Muted
                            Pill(if (muted) "静音" else if (active) "传输中" else "正在启动")
                        }
                    }
                }
                val recordingVisible = id == 4 && state.wavRecordingState != WavRecordingState.IDLE
                val showPause = id == 1 && state.s1PauseReason != null
                MimiReveal(expanded || recordingVisible || showPause) {
                    Column(Modifier.fillMaxWidth().padding(start = 14.dp, end = 14.dp, bottom = if (rootOn) 6.dp else 12.dp),
                        verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        if (active && expanded) AudioMeter(samples[index], compact = false)
                        if (showPause) Row(verticalAlignment = Alignment.CenterVertically) {
                            Note(if (state.s1PauseReason == S1PauseReason.PC_PLAYBACK) "电脑声音正在播放，手机声音已暂停"
                                else "手机声音已暂停，等待授权", Modifier.weight(1f))
                            TextButton(onClick = activity::continueCapture, enabled = state.projectionRequest == null) { Text("继续") }
                        }
                        if (expanded) when (id) {
                            1 -> {
                                if (flow.running && !rootOn) {
                                    Row(verticalAlignment = Alignment.CenterVertically) {
                                        Text("推送时手机静音", Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
                                        Switch(state.mute, activity::sourceMute, modifier = Modifier.semantics { contentDescription = "推送时手机静音" })
                                    }
                                    if (state.mute && !state.sourceMuteInfoHint.isNullOrBlank()) {
                                        Surface(color = colors.surfaceContainerHigh, shape = cardShape(.6f), border = cardBorder()) {
                                            Column(Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(3.dp)) {
                                                Note("已开启 · 本次未生效")
                                                Note(state.sourceMuteInfoHint)
                                            }
                                        }
                                    }
                                    Note("音量在电脑上调节")
                                }
                            }
                            3 -> {
                                MicProcessing(flow.running, if (flow.running) state.micProcessing else processing) { processing = it }
                                if (flow.running) Note("音量在电脑上调节")
                            }
                            else -> Column(Modifier.bringIntoViewRequester(anchors[index])) {
                                val gain = if (id == 2) state.stream2Volume else state.stream4Volume
                                val muted = if (id == 2) state.stream2Muted else state.stream4Muted
                                PlaybackVolume(gain, muted, { activity.playbackVolume(id, it) }, { activity.persistVolume(id) },
                                    { activity.playbackMute(id, !muted) })
                                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                    if (id == 4) {
                                        val recording = state.wavRecordingState == WavRecordingState.RECORDING
                                        FilledTonalButton(onClick = { activity.record(!recording) },
                                            enabled = state.wavRecordingState != WavRecordingState.SAVING) {
                                            Text(if (recording) "停止录制" else if (state.wavRecordingState == WavRecordingState.SAVING) "保存中" else "录制 WAV")
                                        }
                                    }
                                    TextButton(onClick = { activity.stopPlayback(id) }) { Text(if (id == 2) "停止接收" else "停止监听") }
                                }
                                if (id == 4) Note("仅支持在本机监听和录音")
                            }
                        }
                        if (recordingVisible) {
                            RecordingStatus(state)
                            if (!expanded && state.wavRecordingState == WavRecordingState.RECORDING) {
                                TextButton(onClick = { activity.record(false) }) { Text("停止录制") }
                            }
                        }
                    }
                }
                if (rootOn && !rootMuteNoticeDismissed) {
                    Surface(Modifier.fillMaxWidth().padding(start = 12.dp, end = 12.dp, bottom = 12.dp),
                        shape = cardShape(.6f), color = colors.primaryContainer, border = cardBorder()) {
                        Row(Modifier.padding(start = 10.dp), verticalAlignment = Alignment.CenterVertically) {
                            Note("Root 模式下手机外放已静音，请在电脑上调节音量",
                                Modifier.weight(1f).padding(vertical = 8.dp), color = colors.onPrimaryContainer)
                            IconButton(onClick = { rootMuteNoticeDismissed = true },
                                modifier = Modifier.semantics { contentDescription = "关闭提示" }) {
                                Text("×", color = colors.onPrimaryContainer, style = MaterialTheme.typography.titleLarge,
                                    modifier = Modifier.clearAndSetSemantics {})
                            }
                        }
                    }
                }
                if (id == 3) state.micPeerNotice?.let { notice ->
                    Surface(Modifier.fillMaxWidth().padding(start = 12.dp, end = 12.dp, bottom = 12.dp),
                        shape = cardShape(.6f), color = colors.tertiaryContainer, border = cardBorder()) {
                        Note(notice, Modifier.padding(10.dp), color = colors.onTertiaryContainer)
                    }
                }
            }
        }
    }
}

@Composable
internal fun HomeHeadingActions(state: Dashboard, activity: MainActivity, health: HealthStatus, onHealth: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    var powerMenu by remember { mutableStateOf(false) }
    Box {
        RoundAction(Symbol.HEALTH, "健康检查", onHealth)
        if (health.passed < health.total || state.hasLegacyVolumeRecord || state.sourceMuteRestorePending || state.sourceMuteCleanupPending) {
            Box(Modifier.align(Alignment.TopEnd).padding(top = 6.dp, end = 5.dp).size(8.dp)
                .background(if (health.critical) colors.error else colors.tertiary, CircleShape))
        }
    }
    Box {
        RoundAction(Symbol.POWER, if (state.listening) "监听选项" else "启动监听", {
            if (state.audioBusy) powerMenu = true else activity.listen(!state.listening)
        }, tint = if (state.listening) colors.primary else colors.onSurface)
        DropdownMenu(powerMenu, { powerMenu = false }) {
            DropdownMenuItem(text = { Text("停止全部音频") }, onClick = { powerMenu = false; activity.stopAudio() })
            DropdownMenuItem(text = { Text("断开并停止监听") }, onClick = { powerMenu = false; activity.listen(false) })
        }
    }
}

@Composable
private fun ConnectionHero(state: Dashboard, started: Boolean, twitch: Int, energy: () -> Float) {
    val animateBrand = isResumed() && started
    val colors = MaterialTheme.colorScheme
    val dark = LocalMimiDark.current
    val pose = when {
        state.connected && state.stats?.degraded == true -> BrandPose.DEGRADED
        state.connected -> BrandPose.CONNECTED
        state.listening -> BrandPose.WAITING
        else -> BrandPose.OFF
    }
    val (title, target, foreground) = when (pose) {
        BrandPose.CONNECTED -> Triple("已连接", if (dark) lerp(colors.surfaceContainerHigh, colors.primaryContainer, .60f)
            else colors.primaryContainer, colors.onPrimaryContainer)
        BrandPose.WAITING -> Triple("等待连接", colors.secondaryContainer, colors.onSecondaryContainer)
        BrandPose.DEGRADED -> Triple("信号不稳", colors.tertiaryContainer, colors.onTertiaryContainer)
        BrandPose.OFF -> Triple("未连接", colors.surfaceContainerHigh, colors.onSurface)
    }
    val background by mimiColor(target, "connection hero")
    val ink by mimiColor(foreground, "connection hero content")
    val latency = rememberHeroLatency(state, started)
    val recording = state.connected && state.wavRecordingState == WavRecordingState.RECORDING
    Surface(color = background, contentColor = ink, shape = cardShape(), border = cardBorder(), modifier = Modifier.fillMaxWidth()) {
        Box(Modifier.fillMaxWidth().heightIn(min = 184.dp)) {
            if (state.uiPreferences.showBrandDecoration) MimiBrand(
                pose, ink, Modifier.align(Alignment.TopEnd).padding(12.dp).size(112.dp), moving = animateBrand, twitch = twitch, energy = energy,
                mediaPlaying = state.connected && state.stream2Flow == StreamFlow.ActiveAudible && !state.stream2Muted,
                micReceiving = state.connected && (recording || state.stream4Flow.active && !state.stream4Muted),
                micRecording = recording,
            )
            if (state.connected) state.currentChannel?.let {
                Box(Modifier.align(Alignment.TopStart).padding(16.dp)) {
                    Pill(it.label, color = ink.copy(alpha = .10f), foreground = ink)
                }
            }
            Column(Modifier.align(Alignment.BottomStart).fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(3.dp)) {
                Text(title, fontSize = 42.sp, lineHeight = 49.sp, fontWeight = FontWeight.SemiBold)
                if (state.connected) {
                    val summary = listOfNotNull(state.peerName, latency?.text).joinToString(" · ")
                    val description = latency?.streamId?.let { "$summary，${streamName(it)}网络与缓冲估算" }
                    Text(
                        summary, modifier = if (description == null) Modifier else Modifier.semantics { contentDescription = description },
                        color = ink.copy(alpha = .8f), maxLines = 1, overflow = TextOverflow.Ellipsis,
                        style = MaterialTheme.typography.bodyMedium.tabular,
                    )
                } else if (state.listening && state.bluetoothListening) {
                    Note("蓝牙就绪", color = ink.copy(alpha = .8f))
                }
            }
        }
    }
}

@Composable
private fun Bento(title: String, label: String, modifier: Modifier, number: Boolean = false, onClick: () -> Unit) {
    Surface(onClick, modifier.heightIn(min = 84.dp), shape = cardShape(), color = MaterialTheme.colorScheme.surfaceContainerLow,
        border = cardBorder()) {
        Column(Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 12.dp), verticalArrangement = Arrangement.Center) {
            Text(title, style = (if (number) MaterialTheme.typography.headlineSmall.copy(fontSize = 28.sp)
                else MaterialTheme.typography.titleMedium).tabular, fontWeight = FontWeight.SemiBold)
            Note(label, Modifier.padding(top = 3.dp))
        }
    }
}

@Composable
private fun MuteBanners(state: Dashboard, activity: MainActivity) {
    val colors = MaterialTheme.colorScheme
    if (state.hasLegacyVolumeRecord) Panel(color = colors.tertiaryContainer) {
        val original = state.legacyRestoreVolume?.let { "（原音量 $it）" }.orEmpty()
        Text("检测到旧版 MimiWire 音量恢复记录$original", color = colors.onTertiaryContainer, fontWeight = FontWeight.SemiBold)
        state.legacyActionError?.let { Note(it, color = colors.onTertiaryContainer) }
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Button(onClick = activity::restoreLegacyVolume) { Text("恢复当前设备音量") }
            TextButton(onClick = activity::dismissLegacyVolume) { Text("清除旧记录") }
        }
    }
    if (state.sourceMuteRestorePending || state.sourceMuteCleanupPending) {
        Panel(color = colors.tertiaryContainer) {
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                Glyph(Symbol.ALERT, tint = colors.onTertiaryContainer)
                Text(if (state.sourceMuteRestorePending) "手机媒体仍处于静音状态" else "静音记录待清理",
                    color = colors.onTertiaryContainer, style = MaterialTheme.typography.titleSmall)
            }
            state.sourceMuteHint?.let { Note(it, color = colors.onTertiaryContainer) }
            if (state.sourceMuteRestorePending) {
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(onClick = activity::confirmRestorePendingUnmute) { Text("恢复媒体声音") }
                    TextButton(onClick = activity::dismissPendingUnmute) { Text("保持静音并清除记录") }
                }
            }
        }
    }
}

@Composable
private fun MicProcessing(locked: Boolean, processing: String, onChange: (String) -> Unit) {
    val colors = MaterialTheme.colorScheme
    val modes = listOf("voice" to "降噪", "raw" to "原始")
    if (locked) {
        Pill(if (processing == "raw") "原始" else "降噪", Symbol.LOCK, colors.secondaryContainer, colors.onSecondaryContainer)
    } else {
        SingleChoiceSegmentedButtonRow {
            modes.forEachIndexed { index, (value, label) ->
                SegmentedButton(selected = processing == value, onClick = { onChange(value) },
                    shape = SegmentedButtonDefaults.itemShape(index, modes.size)) { Text(label) }
            }
        }
    }
}

@Composable
private fun RecordingStatus(state: Dashboard) {
    val colors = MaterialTheme.colorScheme
    when (state.wavRecordingState) {
        WavRecordingState.IDLE -> Unit
        WavRecordingState.RECORDING -> {
            val now = elapsedClock(state.recordingId)
            val seconds = ((now - (state.recordingStartedElapsedMs ?: now)).coerceAtLeast(0) / 1000).toInt()
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                Box(Modifier.size(7.dp).background(colors.error, CircleShape))
                Text("录制中  ${minuteSecond(seconds)}", style = MaterialTheme.typography.labelLarge.tabular)
            }
        }
        WavRecordingState.SAVING -> Note("正在保存 WAV")
        WavRecordingState.SAVED -> state.stream4RecordingPath?.let {
            val warning = state.wavRecording.warning
            if (warning == null) Note("WAV 已保存") else Note(warning, color = colors.error)
            SelectionContainer { Note(it) }
        }
        WavRecordingState.FAILED -> Note("WAV 保存失败${state.stream4RecordingError?.let { "：$it" }.orEmpty()}", color = colors.error)
    }
}
