package com.mimiwire.app.ui

import android.Manifest
import android.content.pm.PackageManager
import android.os.Build
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.FilterChip
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Slider
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.mimiwire.app.audio.CaptureMeter
import com.mimiwire.app.audio.StreamAudioConfig
import com.mimiwire.app.crypto.TransportMode
import com.mimiwire.app.net.BITRATE_KBPS
import com.mimiwire.app.net.TCP_PORT
import com.mimiwire.app.service.CaptureAuth
import com.mimiwire.app.service.CaptureMode
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.StreamFlow
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.StateFlow
import java.util.Locale
import kotlin.math.log10
import kotlin.math.roundToInt

@Composable
internal fun MimiWireTheme(content: @Composable () -> Unit) {
    val dark = isSystemInDarkTheme()
    val context = LocalContext.current
    val scheme = when {
        Build.VERSION.SDK_INT >= 31 && dark -> dynamicDarkColorScheme(context)
        Build.VERSION.SDK_INT >= 31 -> dynamicLightColorScheme(context)
        dark -> darkColorScheme(primary = Color(0xFF8FD6BE), surface = Color(0xFF101512))
        else -> lightColorScheme(primary = Color(0xFF246B57), surface = Color(0xFFF6FBF7))
    }
    MaterialTheme(colorScheme = scheme, content = content)
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun MimiWireScreen(
    runtime: StateFlow<Dashboard>,
    onListen: (Boolean) -> Unit,
    onCapture: (Boolean) -> Unit,
    onRootCapture: (Boolean) -> Unit,
    onRecheckRoot: () -> Unit,
    onBluetoothPermission: () -> Unit,
    onMute: (Boolean) -> Unit,
    onRestoreLegacyVolume: () -> Unit = {},
    onDismissLegacyVolume: () -> Unit = {},
    onTone: (Boolean) -> Unit,
    onDiagnostic: (Boolean) -> Unit,
    onQr: (String) -> Boolean,
    onMic: (Boolean, String) -> Unit,
    onStream2Mute: (Boolean) -> Unit,
    onStream2Volume: (Float) -> Unit,
    onStream2VolumeFinished: () -> Unit = {},
    onStream2Stop: () -> Unit,
    onStream4Mute: (Boolean) -> Unit,
    onStream4Volume: (Float) -> Unit,
    onStream4VolumeFinished: () -> Unit = {},
    onStream4Stop: () -> Unit,
    onStream4Record: (Boolean) -> Unit,
    onPreset: (Int, StreamAudioConfig) -> Unit,
    onForgetPeers: () -> Unit,
) {
    val state by runtime.collectAsState()
    var settings by rememberSaveable { mutableStateOf(false) }
    var forgetting by rememberSaveable { mutableStateOf(false) }
    var qr by rememberSaveable { mutableStateOf(false) }
    var health by rememberSaveable { mutableStateOf(false) }
    var processing by rememberSaveable { mutableStateOf("voice") }
    var useRoot by rememberSaveable { mutableStateOf(false) }
    val sharing = state.flow in setOf(StreamFlow.Starting, StreamFlow.ActiveSilent, StreamFlow.ActiveAudible) ||
        state.auth == CaptureAuth.AwaitingUserConsent

    Scaffold(topBar = {
        TopAppBar(title = { Text("MimiWire", fontWeight = FontWeight.SemiBold) }, actions = {
            TextButton(onClick = { health = true }) { Text("健康检查") }
            TextButton(onClick = { settings = true }) { Text("设置") }
        })
    }) { padding ->
        Column(
            Modifier.fillMaxSize().padding(padding).verticalScroll(rememberScrollState()).padding(20.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            LinkCard(state, onListen, { qr = true }, onBluetoothPermission)
            Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainer)) {
                Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Text("手机媒体声音 → 电脑扬声器", style = MaterialTheme.typography.titleMedium)
                    Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        FilterChip(selected = !useRoot, onClick = { useRoot = false }, label = { Text("标准捕获 (免 Root)") }, enabled = !sharing)
                        FilterChip(selected = useRoot, onClick = { useRoot = true }, label = { Text("Root 专业捕获 (免弹窗/抗锁屏)") }, enabled = !sharing && state.rootAvailable == true)
                    }
                    if (state.rootAvailable == false) {
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            Text("未检测到 Root 权限，当前仅支持标准捕获。", Modifier.weight(1f), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            TextButton(onClick = onRecheckRoot) { Text("重新检测 Root") }
                        }
                    }
                    Text(captureMessage(state))
                    LevelMeter(state.meter)
                    Button(onClick = {
                        if (sharing && state.mode == CaptureMode.RootSubmix) onRootCapture(false)
                        else if (useRoot && !sharing) onRootCapture(true)
                        else onCapture(!sharing)
                    }, enabled = sharing || !useRoot || state.rootAvailable == true) { Text(if (sharing) "停止媒体共享" else "开始共享手机媒体") }
                    Setting(if (state.sourceMutedActive) "自动静音手机扬声器（已静音）" else "自动静音手机扬声器", state.mute, onMute)
                    val sourceMuteHint = state.sourceMuteHint
                    if (!sourceMuteHint.isNullOrBlank()) {
                        Text(sourceMuteHint, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    if (state.hasLegacyVolumeRecord) {
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            TextButton(onClick = onRestoreLegacyVolume) { Text("恢复当前设备音量") }
                            TextButton(onClick = onDismissLegacyVolume) { Text("清除旧记录") }
                        }
                    }
                    HorizontalDivider()
                    Setting("440 Hz 本机测试音", state.tone, onTone)
                }
            }
            Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainer)) {
                Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text("电脑系统声音 → 手机扬声器", style = MaterialTheme.typography.titleMedium)
                    Text(when (state.stream2Flow) {
                        StreamFlow.Off -> "未开启"
                        StreamFlow.WaitingAuth, StreamFlow.Starting -> "等待电脑推流"
                        StreamFlow.ActiveSilent -> "电脑音频静音中"
                        StreamFlow.ActiveAudible -> "正在播放电脑声音"
                        StreamFlow.ErrorRecoverable -> "播放异常"
                    })
                    LevelMeter(state.stream2Meter)
                    Setting("静音电脑声音", state.stream2Muted, onStream2Mute)
                    VolumeControl("电脑声音音量", state.stream2Volume, onStream2Volume, onStream2VolumeFinished)
                    if (state.stream2Flow != StreamFlow.Off) {
                        TextButton(onClick = onStream2Stop) { Text("停止电脑播放") }
                        state.stream2Stats?.let { Text(String.format(Locale.ROOT, "缓冲水位 %.1f ms · 漂移 %.1f ppm · 欠载 %d · PLC 帧 %d", it.actualBufMs, it.driftPpm, it.underruns, it.plcFrames), style = MaterialTheme.typography.bodySmall) }
                    }
                }
            }
            Card { Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("手机麦克风 → 电脑虚拟麦克风", style = MaterialTheme.typography.titleMedium)
                val micActive = state.micFlow in setOf(StreamFlow.Starting, StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)
                Text(when {
                    state.micAuth == CaptureAuth.Denied -> "需要麦克风权限"
                    state.micFlow == StreamFlow.Starting -> "正在采集麦克风"
                    state.micFlow == StreamFlow.ActiveSilent -> "麦克风无声"
                    state.micFlow == StreamFlow.ActiveAudible -> "麦克风传输中"
                    else -> "麦克风未开启"
                })
                LevelMeter(state.micMeter)
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    FilterChip(selected = processing == "voice", onClick = { processing = "voice" }, label = { Text("语音降噪 (Voice)") }, enabled = !micActive)
                    FilterChip(selected = processing == "raw", onClick = { processing = "raw" }, label = { Text("原始无处理 (Raw)") }, enabled = !micActive)
                }
                Button(onClick = { onMic(!micActive, processing) }) { Text(if (micActive) "停止麦克风" else "开启麦克风") }
                val context = LocalContext.current
                if (context.checkSelfPermission(android.Manifest.permission.RECORD_AUDIO) != android.content.pm.PackageManager.PERMISSION_GRANTED) {
                    TextButton(onClick = { openAppDetails(context) }) { Text("打开系统设置授予麦克风权限") }
                }
            } }
            Card { Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("电脑麦克风 → 手机监听 / 内录", style = MaterialTheme.typography.titleMedium)
                Text("实时监听与本地 WAV 内录（非 Root 安卓无法向微信等第三方 App 注入系统级虚拟麦）",
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                Text(when (state.stream4Flow) {
                    StreamFlow.Off -> "未开启"
                    StreamFlow.WaitingAuth, StreamFlow.Starting -> "等待电脑麦推流"
                    StreamFlow.ActiveSilent -> "电脑麦静音中"
                    StreamFlow.ActiveAudible -> "正在监听电脑麦克风"
                    StreamFlow.ErrorRecoverable -> "监听异常"
                })
                LevelMeter(state.stream4Meter)
                Setting("静音电脑麦监听", state.stream4Muted, onStream4Mute)
                VolumeControl("电脑麦监听音量", state.stream4Volume, onStream4Volume, onStream4VolumeFinished)
                if (state.stream4Flow != StreamFlow.Off) {
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Button(onClick = { onStream4Record(state.stream4RecordingPath == null) }) {
                            Text(if (state.stream4RecordingPath != null) "停止 WAV 录制" else "录制为 WAV")
                        }
                        TextButton(onClick = onStream4Stop) { Text("停止监听") }
                    }
                    state.stream4RecordingPath?.let {
                        Text("录制中：$it", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.primary)
                    }
                    state.stream4Stats?.let { Text(String.format(Locale.ROOT, "缓冲水位 %.1f ms · 漂移 %.1f ppm · 欠载 %d · PLC 帧 %d", it.actualBufMs, it.driftPpm, it.underruns, it.plcFrames), style = MaterialTheme.typography.bodySmall) }
                }
            } }
            Presets(state, onPreset)
            state.message?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium) }
        }
    }
    if (settings) {
        ModalBottomSheet(onDismissRequest = { settings = false }) {
            SettingsSheet(state, onDiagnostic, onQr = { settings = false; qr = true }, onForget = { forgetting = true })
        }
    }
    if (qr) QrPairingSheet(onDismiss = { qr = false }, onQr = onQr)
    if (health) HealthCheckSheet(onDismiss = { health = false })
    if (forgetting) {
        AlertDialog(onDismissRequest = { forgetting = false }, title = { Text("清除已配对电脑？") },
            text = { Text("当前连接将断开，再次连接时需要重新配对。") },
            confirmButton = { TextButton(onClick = { forgetting = false; onForgetPeers() }) { Text("清除") } },
            dismissButton = { TextButton(onClick = { forgetting = false }) { Text("取消") } })
    }
    state.sas?.let { challenge ->
        AlertDialog(
            onDismissRequest = { challenge.resolve(false) },
            title = { Text("与电脑配对") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(14.dp)) {
                    Text("请核对电脑上显示的配对码。")
                    Text(challenge.code, fontFamily = FontFamily.Monospace, letterSpacing = 4.sp,
                        style = MaterialTheme.typography.headlineMedium)
                }
            },
            confirmButton = { Button(onClick = { challenge.resolve(true) }) { Text("配对码一致") } },
            dismissButton = { TextButton(onClick = { challenge.resolve(false) }) { Text("拒绝") } },
        )
    }
}

@Composable
private fun LinkCard(state: Dashboard, onListen: (Boolean) -> Unit, onQr: () -> Unit, onBluetoothPermission: () -> Unit) {
    val context = LocalContext.current
    val status = when {
        state.stats?.degraded == true -> "链路拥塞"
        state.link.state == "Handshaking" -> "正在验证电脑"
        state.link.state == "Connected" -> "电脑已连接"
        state.listening -> "等待电脑连接"
        else -> "监听已停止"
    }
    val mode = when {
        state.link.telemetry == "bt_rfcomm" -> "蓝牙 · RFCOMM"
        state.link.mode == TransportMode.STREAM_MULTIPLEX -> "USB · ADB"
        state.link.mode == TransportMode.LAN_SPLIT_UDP -> if (state.link.udpBound) "局域网 · UDP" else "局域网 · 等待 UDP"
        else -> null
    }
    Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer)) {
        Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically) {
                Text(status, style = MaterialTheme.typography.titleMedium,
                    color = MaterialTheme.colorScheme.onPrimaryContainer)
                if (mode != null) {
                    Surface(shape = MaterialTheme.shapes.small, color = MaterialTheme.colorScheme.surface) {
                        Text(mode, Modifier.padding(horizontal = 8.dp, vertical = 4.dp),
                            style = MaterialTheme.typography.labelMedium)
                    }
                }
            }
            val endpoints = if (state.addresses.isEmpty()) "${state.address}:$TCP_PORT"
            else state.addresses.joinToString(" · ", postfix = " · TCP $TCP_PORT") { "${it.label}: ${it.address}" }
            Text(endpoints, fontFamily = FontFamily.Monospace,
                color = MaterialTheme.colorScheme.onPrimaryContainer)
            state.link.peer?.let { Text(it, color = MaterialTheme.colorScheme.onPrimaryContainer) }
            if (state.listening) {
                Text(if (state.bluetoothListening) "蓝牙 RFCOMM 监听中" else "蓝牙未就绪（需开启蓝牙并授予附近设备权限）", style = MaterialTheme.typography.bodySmall)
                if (!state.bluetoothListening) {
                    val needPerm = Build.VERSION.SDK_INT >= 31 &&
                        context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED
                    TextButton(onClick = onBluetoothPermission) { Text(if (needPerm) "授予蓝牙权限" else "重试蓝牙监听") }
                }
            }
            TextButton(onClick = { onListen(!state.listening) }) {
                Text(if (state.listening) "停止监听" else "启动监听")
            }
            if (state.listening && state.link.state != "Connected") {
                TextButton(onClick = { onListen(true) }) { Text("允许 SAS 配对 (2 分钟)") }
                TextButton(onClick = onQr) { Text("扫码配对") }
            }
        }
    }
}

@Composable
private fun VolumeControl(
    label: String,
    value: Float,
    onChange: (Float) -> Unit,
    onChangeFinished: () -> Unit = {},
) {
    Column {
        Text("$label：${(value * 100f).roundToInt()}%", style = MaterialTheme.typography.bodyMedium)
        Slider(
            value = value.coerceIn(0f, 2f),
            onValueChange = onChange,
            onValueChangeFinished = onChangeFinished,
            valueRange = 0f..2f,
        )
    }
}

@Composable
private fun Setting(label: String, checked: Boolean, change: (Boolean) -> Unit, enabled: Boolean = true) {
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp),
        verticalAlignment = Alignment.CenterVertically) {
        Text(label, Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
        Switch(checked, change, modifier = Modifier.semantics { contentDescription = label }, enabled = enabled)
    }
}

@Composable
private fun LevelMeter(meter: CaptureMeter?) {
    var left by rememberSaveable { mutableFloatStateOf(0f) }
    var right by rememberSaveable { mutableFloatStateOf(0f) }
    LaunchedEffect(meter) {
        if (meter == null) {
            left = 0f
            right = 0f
        } else while (true) {
            left = meter.peakLeft
            right = meter.peakRight
            delay(33)
        }
    }
    Level("左", left)
    Level("右", right)
}

@Composable
private fun Level(label: String, peak: Float) {
    val db = 20 * log10(peak.coerceAtLeast(0.000001f))
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp),
        verticalAlignment = Alignment.CenterVertically) {
        Text(label, style = MaterialTheme.typography.labelMedium)
        LinearProgressIndicator(progress = { ((db + 72) / 72).coerceIn(0f, 1f) }, modifier = Modifier.weight(1f))
        Text(if (db <= -72) "−∞ dBFS" else String.format(Locale.ROOT, "%.0f dBFS", db),
            style = MaterialTheme.typography.labelMedium, fontFamily = FontFamily.Monospace)
    }
}

@Composable
private fun Diagnostics(state: Dashboard) {
    val stats = state.stats
    val rtt = stats?.rttUs?.takeIf { it >= 0 }?.let { String.format(Locale.ROOT, "%.1f ms", it / 1000.0) } ?: "—"
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
        Metric("RTT", rtt)
        Metric("已发送", stats?.sent?.toString() ?: "—")
        Metric("过期丢帧", stats?.expired?.toString() ?: "—")
        Metric("码率", if (state.meter != null && stats != null) "$BITRATE_KBPS kbps" else "—")
    }
}

@Composable
private fun Metric(label: String, value: String) {
    Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
        Text(label, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Text(value, style = MaterialTheme.typography.bodyMedium, fontFamily = FontFamily.Monospace)
    }
}

@Composable
private fun SettingsSheet(state: Dashboard, onDiagnostic: (Boolean) -> Unit, onQr: () -> Unit, onForget: () -> Unit) {
    Column(Modifier.verticalScroll(rememberScrollState()).padding(start = 24.dp, end = 24.dp, bottom = 24.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)) {
        Text("设置", style = MaterialTheme.typography.titleLarge)
        Setting("诊断时捕获本应用音频", !state.excludeSelf, onDiagnostic,
            enabled = state.meter == null && state.auth != CaptureAuth.AwaitingUserConsent && state.stream2Flow == StreamFlow.Off)
        Text("开启后，下次共享可将本机测试音传给电脑。",
            style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        HorizontalDivider()
        Text("配对方式说明", style = MaterialTheme.typography.titleSmall)
        TextButton(onClick = onQr) { Text("扫码配对") }
        TextButton(onClick = onForget) { Text("清除已配对电脑") }
        Box(Modifier.size(4.dp))
    }
}

private fun captureMessage(state: Dashboard) = when (state.auth) {
    CaptureAuth.AuthorizedPersistent -> "Root 专业捕获中（锁屏不断流）"
    CaptureAuth.ShellDaemonStarting -> "正在启动 Root 捕获守护进程…"
    CaptureAuth.RootUnavailable -> "Root 权限不可用"
    else -> when (state.flow) {
        StreamFlow.WaitingAuth -> "等待授权"
        StreamFlow.Starting -> "正在启动捕获"
        StreamFlow.ActiveSilent -> "捕获已启动，当前未检测到声音"
        StreamFlow.ActiveAudible -> if (state.link.state == "Connected" &&
            (state.link.mode == TransportMode.STREAM_MULTIPLEX || state.link.udpBound)) "音频传输中" else "捕获已启动，等待电脑连接"
        StreamFlow.ErrorRecoverable -> "音频捕获已停止"
        StreamFlow.Off -> "等待开始共享"
    }
}

@Composable
private fun Presets(state: Dashboard, onPreset: (Int, StreamAudioConfig) -> Unit) {
    val udp = state.link.mode == TransportMode.LAN_SPLIT_UDP
    val audio = LocalContext.current.getSystemService(android.media.AudioManager::class.java)
    val bluetooth = state.link.telemetry == "bt_rfcomm" || audio.getDevices(android.media.AudioManager.GET_DEVICES_OUTPUTS).any {
        it.type in setOf(android.media.AudioDeviceInfo.TYPE_BLUETOOTH_A2DP, android.media.AudioDeviceInfo.TYPE_BLUETOOTH_SCO, android.media.AudioDeviceInfo.TYPE_BLE_HEADSET, android.media.AudioDeviceInfo.TYPE_BLE_SPEAKER)
    }
    val configs = listOf(
        "超低延迟" to StreamAudioConfig(opusApp = "lowdelay", frameMs = if (bluetooth) 20 else if (udp) 10 else 5, bitrateKbps = 112, redDepth = if (udp) 1 else 0),
        "均衡推荐" to StreamAudioConfig(frameMs = if (bluetooth) 20 else 10, redDepth = if (udp) 1 else 0),
        "高保真音乐" to StreamAudioConfig(frameMs = 20, bitrateKbps = 320, redDepth = if (udp) 1 else 0),
        "未压缩 PCM" to StreamAudioConfig(codec = "pcm16", frameMs = 5, redDepth = 0),
        "蓝牙抗卡顿" to StreamAudioConfig(frameMs = 20, bitrateKbps = 112, redDepth = 0),
    )
    Card { Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Text("音质预设与实时诊断", style = MaterialTheme.typography.titleMedium)
        val config = state.activeConfig
        Text("${config.codec.uppercase(Locale.ROOT)} · ${config.bitrateKbps} kbps · ${config.frameMs} ms · RED ${config.redDepth}")
        Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            configs.forEach { (label, value) ->
                FilterChip(selected = config == value, enabled = state.link.state == "Connected" && !(label == "未压缩 PCM" && bluetooth), onClick = {
                    if (state.flow in setOf(StreamFlow.Starting, StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)) onPreset(1, value)
                    if (state.stream2Flow in setOf(StreamFlow.Starting, StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)) onPreset(2, value)
                    if (state.micFlow in setOf(StreamFlow.Starting, StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)) onPreset(3, value)
                    if (state.stream4Flow in setOf(StreamFlow.Starting, StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)) onPreset(4, value)
                }, label = { Text(label) })
            }
        }
        if (bluetooth) Text("蓝牙连接时不支持未压缩 PCM，推荐使用蓝牙抗卡顿档。", style = MaterialTheme.typography.bodySmall)
        Diagnostics(state)
    } }
}
