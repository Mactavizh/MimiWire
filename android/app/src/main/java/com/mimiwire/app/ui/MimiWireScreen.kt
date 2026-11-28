package com.mimiwire.app.ui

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
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Scaffold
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
import com.mimiwire.app.crypto.TransportMode
import com.mimiwire.app.net.BITRATE_KBPS
import com.mimiwire.app.net.TCP_PORT
import com.mimiwire.app.service.CaptureAuth
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.StreamFlow
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.StateFlow
import java.util.Locale
import kotlin.math.log10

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
    onMute: (Boolean) -> Unit,
    onTone: (Boolean) -> Unit,
    onDiagnostic: (Boolean) -> Unit,
    onQr: (String) -> Boolean,
    onForgetPeers: () -> Unit,
) {
    val state by runtime.collectAsState()
    var settings by rememberSaveable { mutableStateOf(false) }
    var forgetting by rememberSaveable { mutableStateOf(false) }
    val sharing = state.flow in setOf(StreamFlow.Starting, StreamFlow.ActiveSilent, StreamFlow.ActiveAudible) ||
        state.auth == CaptureAuth.AwaitingUserConsent

    Scaffold(topBar = {
        TopAppBar(title = { Text("MimiWire", fontWeight = FontWeight.SemiBold) }, actions = {
            TextButton(onClick = { settings = true }) { Text("设置") }
        })
    }) { padding ->
        Column(
            Modifier.fillMaxSize().padding(padding).verticalScroll(rememberScrollState()).padding(20.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            LinkCard(state, onListen)
            Button(onClick = { onCapture(!sharing) }, modifier = Modifier.fillMaxWidth()) {
                Text(if (sharing) "停止音频共享" else "开始音频共享", modifier = Modifier.padding(vertical = 6.dp))
            }
            Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainer)) {
                Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Setting("自动静音手机扬声器", state.mute, onMute)
                    HorizontalDivider()
                    Setting("440 Hz 测试音", state.tone, onTone)
                }
            }
            Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainer)) {
                Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text(captureMessage(state), style = MaterialTheme.typography.titleSmall)
                    LevelMeter(state.meter)
                }
            }
            Diagnostics(state)
            state.message?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium) }
        }
    }
    if (settings) {
        ModalBottomSheet(onDismissRequest = { settings = false }) {
            SettingsSheet(state, onDiagnostic, onQr, onForget = { forgetting = true })
        }
    }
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
private fun LinkCard(state: Dashboard, onListen: (Boolean) -> Unit) {
    val status = when {
        state.stats?.degraded == true -> "链路拥塞"
        state.link.state == "Handshaking" -> "正在验证电脑"
        state.link.state == "Connected" -> "电脑已连接"
        state.listening -> "等待电脑连接"
        else -> "监听已停止"
    }
    val mode = when (state.link.mode) {
        TransportMode.STREAM_MULTIPLEX -> "USB · ADB"
        TransportMode.LAN_SPLIT_UDP -> if (state.link.udpBound) "局域网 · UDP" else "局域网 · 等待 UDP"
        null -> null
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
            Text("${state.address}:$TCP_PORT", fontFamily = FontFamily.Monospace,
                color = MaterialTheme.colorScheme.onPrimaryContainer)
            state.link.peer?.let { Text(it, color = MaterialTheme.colorScheme.onPrimaryContainer) }
            TextButton(onClick = { onListen(!state.listening) }) {
                Text(if (state.listening) "停止监听" else "启动监听")
            }
        }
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
private fun SettingsSheet(state: Dashboard, onDiagnostic: (Boolean) -> Unit, @Suppress("UNUSED_PARAMETER") onQr: (String) -> Boolean, onForget: () -> Unit) {
    Column(Modifier.verticalScroll(rememberScrollState()).padding(start = 24.dp, end = 24.dp, bottom = 24.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)) {
        Text("设置", style = MaterialTheme.typography.titleLarge)
        Setting("诊断时捕获本应用音频", !state.excludeSelf, onDiagnostic,
            enabled = state.meter == null && state.auth != CaptureAuth.AwaitingUserConsent)
        Text("开启后，下次共享可将本机测试音传给电脑。",
            style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        HorizontalDivider()
        Text("配对方式说明", style = MaterialTheme.typography.titleSmall)
        Text("当前版本使用 6 位 SAS 配对码；双向认证二维码配对将在 Phase 2 握手升级中开放。",
            style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        TextButton(onClick = onForget) { Text("清除已配对电脑") }
        Box(Modifier.size(4.dp))
    }
}

private fun captureMessage(state: Dashboard) = when (state.flow) {
    StreamFlow.WaitingAuth -> "等待授权"
    StreamFlow.Starting -> "正在启动捕获"
    StreamFlow.ActiveSilent -> "捕获已启动，当前未检测到声音"
    StreamFlow.ActiveAudible -> if (state.link.state == "Connected" &&
        (state.link.mode == TransportMode.STREAM_MULTIPLEX || state.link.udpBound)) "音频传输中" else "捕获已启动，等待电脑连接"
    StreamFlow.ErrorRecoverable -> "音频捕获已停止"
    StreamFlow.Off -> "等待开始共享"
}
