package com.mimiwire.app.ui.screens

import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.mimiwire.app.net.LinkChannel
import com.mimiwire.app.net.TCP_PORT
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.ui.*
import com.mimiwire.app.ui.components.*
import com.mimiwire.app.ui.theme.LocalMotionStyle
import com.mimiwire.app.ui.theme.cardBorder
import com.mimiwire.app.ui.theme.cardShape
import com.mimiwire.app.ui.theme.mimiColor
import com.mimiwire.app.ui.theme.tabular
import java.text.DateFormat
import java.util.Date

private val channels = listOf(
    LinkChannel.USB to Symbol.USB, LinkChannel.LAN to Symbol.WIFI,
    LinkChannel.BLUETOOTH to Symbol.BLUETOOTH, LinkChannel.USB_TETHER to Symbol.ROUTER,
)

@Composable
internal fun ConnectionScreen(
    state: Dashboard, activity: MainActivity, health: HealthStatus, switching: Boolean, onQr: () -> Unit,
) {
    val colors = MaterialTheme.colorScheme
    var channelInfo by rememberSaveable { mutableStateOf<LinkChannel?>(null) }
    var details by rememberSaveable { mutableStateOf(false) }
    var revoke by rememberSaveable { mutableStateOf<String?>(null) }
    var forget by rememberSaveable { mutableStateOf(false) }
    val paired = state.connected && state.pairedPeers.any { it.fingerprint == state.link.peerFingerprint }
    val sasDeadline = state.sasAuthWindowExpiresAtElapsedMs
    val offerDeadline = state.qrOfferExpiresAtElapsedMs
    val now = elapsedClock(if (sasDeadline != null || offerDeadline != null) sasDeadline to offerDeadline else null)
    val sasSeconds = secondsRemaining(sasDeadline, now)
    val qrSeconds = secondsRemaining(offerDeadline, now)
    val visible = isStarted() && LocalPageVisible.current
    val waiting = state.listening && !state.connected
    val animateWaiting = waiting && visible && LocalMotionStyle.current != MotionStyle.OFF
    val breathing = if (animateWaiting) rememberInfiniteTransition(label = "connection status").animateFloat(
        initialValue = 0f, targetValue = 1f, animationSpec = infiniteRepeatable(tween(1500), RepeatMode.Reverse), label = "halo",
    ) else null
    val cardFill by mimiColor(if (state.connected) colors.primaryContainer else colors.secondaryContainer, "connection card")
    val cardInk by mimiColor(if (state.connected) colors.onPrimaryContainer else colors.onSecondaryContainer, "connection card content")
    val lan = state.addresses.filterNot { it.isUsbTether }
    val tether = state.addresses.filter { it.isUsbTether }
    Surface(
        color = cardFill,
        contentColor = cardInk,
        shape = cardShape(),
        border = cardBorder(),
    ) {
        Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(when {
                        state.connected -> "已连接"
                        state.listening -> "等待连接"
                        else -> "未连接"
                    }, style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.SemiBold)
                    if (state.connected) {
                        Text(listOfNotNull(state.peerName, state.currentChannel?.label).joinToString(" · "),
                            style = MaterialTheme.typography.bodyMedium)
                    }
                }
                if (state.uiPreferences.showBrandDecoration || breathing != null) {
                    Box(Modifier.padding(end = 8.dp).size(58.dp), contentAlignment = Alignment.Center) {
                        if (breathing != null) Canvas(Modifier.matchParentSize()) {
                            val pulse = breathing.value
                            drawCircle(cardInk.copy(alpha = .10f + .12f * pulse), size.minDimension * (.36f + .09f * pulse),
                                style = Stroke(1.dp.toPx()))
                        }
                        if (state.uiPreferences.showBrandDecoration) MimiBrand(
                            when {
                                state.connected -> BrandPose.CONNECTED
                                waiting -> BrandPose.WAITING
                                else -> BrandPose.OFF
                            }, cardInk, Modifier.size(54.dp), moving = visible,
                        )
                    }
                }
                Switch(state.listening, activity::listen, modifier = Modifier.semantics { contentDescription = "监听" })
            }
            if (paired) Pill("已配对", Symbol.CHECK, colors.surfaceContainerLow, colors.onSurfaceVariant)
        }
    }
    if (switching) Panel(color = colors.tertiaryContainer) { Note("请在电脑上选择通道后重新连接。", color = colors.onTertiaryContainer) }
    Section("通道")
    for (row in channels.chunked(2)) {
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            for ((channel, icon) in row) {
                val current = state.connected && state.currentChannel == channel
                val denied = channel == LinkChannel.BLUETOOTH && !health.bluetooth.ok
                val subtitle = when {
                    current -> "已连接"
                    denied -> "需授权"
                    channel == LinkChannel.USB -> if (state.listening) "已就绪" else "等待监听"
                    channel == LinkChannel.LAN -> lan.firstOrNull()?.address ?: "未检测到地址"
                    channel == LinkChannel.USB_TETHER -> tether.firstOrNull()?.address ?: "未开启共享"
                    state.bluetoothListening -> "已就绪"
                    else -> "未监听"
                }
                val fill by mimiColor(if (current) colors.primaryContainer else colors.surfaceContainerLow, "channel card")
                Surface(
                    modifier = Modifier.weight(1f).heightIn(min = 74.dp),
                    onClick = { channelInfo = channel }, shape = cardShape(),
                    border = cardBorder(highlighted = current),
                    color = fill,
                    contentColor = if (current) colors.onPrimaryContainer else colors.onSurface,
                ) {
                    Row(Modifier.padding(12.dp), horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                        Glyph(icon)
                        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(channel.label, style = MaterialTheme.typography.titleSmall)
                            Text(subtitle, style = MaterialTheme.typography.bodySmall, maxLines = 1,
                                overflow = TextOverflow.Ellipsis, color = LocalContentColor.current.copy(alpha = .75f))
                        }
                        if (current || denied) Glyph(if (current) Symbol.CHECK else Symbol.ALERT, size = 16.dp)
                    }
                }
            }
        }
    }
    Disclosure("连接详情", details, { details = !details }) {
        ValueRow("USB", "在电脑上选择 USB")
        HorizontalDivider()
        ValueRow("局域网", lan.joinToString("\n") { it.address }.ifEmpty { "暂无地址" })
        HorizontalDivider()
        ValueRow("USB 共享", tether.joinToString("\n") { it.address }.ifEmpty { "未检测到 USB 共享" })
        HorizontalDivider()
        ValueRow("蓝牙", when {
            !health.bluetooth.ok -> "需要附近设备权限"
            state.bluetoothListening -> "已就绪"
            else -> "未监听"
        })
        if (state.listening) {
            HorizontalDivider()
            ValueRow("监听端口", TCP_PORT.toString())
        }
    }
    Section("配对")
    Panel {
        if (!state.connected && qrSeconds > 0) {
            Text("已读取，等待电脑", fontWeight = FontWeight.SemiBold)
            Pill("配对码剩余 ${minuteSecond(qrSeconds)}")
            Note("在电脑上选择「我已扫码，立即连接」。")
        }
        if (!state.connected && sasSeconds > 0) Pill("核对码授权剩余 ${minuteSecond(sasSeconds)}")
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            if (state.connected) {
                TextButton(onClick = onQr) { Text("扫码配对") }
            } else {
                Button(onClick = onQr, enabled = state.sas == null) { Text("扫码配对") }
                FilledTonalButton(
                    onClick = activity::allowSas,
                    enabled = sasSeconds == 0 && state.sas == null && qrSeconds == 0,
                ) { Text("允许核对码") }
            }
        }
    }
    Section("已配对电脑")
    val peers = state.pairedPeers.sortedByDescending { it.lastConnectedEpochMs }
    if (peers.isEmpty()) Panel { Note("暂无已配对电脑") }
    Group(peers.size) { index ->
        val peer = peers[index]
        val active = state.connected && peer.fingerprint == state.link.peerFingerprint
        val last = if (peer.lastConnectedEpochMs > 0)
            DateFormat.getDateTimeInstance(DateFormat.MEDIUM, DateFormat.SHORT).format(Date(peer.lastConnectedEpochMs))
        else "暂无连接记录"
        SettingRow(peer.displayName?.takeIf(String::isNotBlank) ?: "已配对电脑", Symbol.COMPUTER,
            index, peers.size, subtitle = if (active) "已连接 · $last" else last) {
            var menu by remember(peer.fingerprint) { mutableStateOf(false) }
            Box {
                IconButton(onClick = { menu = true }) { Glyph(Symbol.MORE, description = "管理配对") }
                DropdownMenu(menu, { menu = false }) {
                    DropdownMenuItem(text = { Text("撤销配对") }, onClick = { menu = false; revoke = peer.fingerprint })
                }
            }
        }
    }
    if (peers.isNotEmpty()) TextButton(onClick = { forget = true }) { Text("清除所有已配对电脑") }

    channelInfo?.let { channel ->
        val denied = channel == LinkChannel.BLUETOOTH && !health.bluetooth.ok
        val localAddress = when (channel) {
            LinkChannel.LAN -> state.addresses.filterNot { it.isUsbTether }.joinToString("\n") { it.address }
            LinkChannel.USB_TETHER -> state.addresses.filter { it.isUsbTether }.joinToString("\n") { it.address }
            else -> ""
        }
        val message = when (channel) {
            LinkChannel.USB -> "用 USB 线连接电脑，在电脑上选择 USB。"
            LinkChannel.LAN -> "让手机和电脑连接同一网络，在电脑上选择局域网。"
            LinkChannel.BLUETOOTH -> if (denied) "需要附近设备权限" else "在电脑上选择蓝牙连接。"
            LinkChannel.USB_TETHER -> "在手机系统设置开启 USB 共享，再在电脑上选择该通道。"
            LinkChannel.NETWORK -> "在电脑上选择通道。"
        }
        AlertDialog(onDismissRequest = { channelInfo = null }, title = { Text(channel.label) }, text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(message)
                if (localAddress.isNotEmpty()) Note(localAddress)
            }
        }, confirmButton = {
            when {
                denied -> TextButton(onClick = { channelInfo = null; health.bluetooth.action() }) { Text(health.bluetooth.actionLabel) }
                !state.listening && !state.connected -> TextButton(onClick = { channelInfo = null; activity.listen(true) }) { Text("启动监听") }
                else -> TextButton(onClick = { channelInfo = null }) { Text("完成") }
            }
        }, dismissButton = {
            if (denied || !state.listening && !state.connected) TextButton(onClick = { channelInfo = null }) { Text("取消") }
        })
    }
    val target = peers.firstOrNull { it.fingerprint == revoke }
    if (target != null || forget) {
        AlertDialog(
            onDismissRequest = { revoke = null; forget = false },
            title = { Text(if (forget) "清除所有已配对电脑？" else "撤销配对？") },
            text = {
                val name = target?.displayName?.takeIf(String::isNotBlank) ?: "这台电脑"
                Text(if (forget) "这些电脑再次连接时需要重新配对。" else "$name 再次连接时需要重新配对。")
            },
            confirmButton = { TextButton(onClick = {
                if (forget) activity.forgetPeers() else target?.let { activity.revokePeer(it.fingerprint) }
                revoke = null
                forget = false
            }) { Text(if (forget) "清除" else "撤销") } },
            dismissButton = { TextButton(onClick = { revoke = null; forget = false }) { Text("取消") } },
        )
    }
}

@Composable
internal fun SasDialog(state: Dashboard, decide: (String, Boolean) -> Unit) {
    val challenge = state.sas ?: return
    val now = elapsedClock(challenge.attemptId)
    val seconds = secondsRemaining(challenge.expiresAtElapsedMs, now)
    val confirmed = state.sasLocallyConfirmed
    LaunchedEffect(challenge.attemptId, seconds) {
        if (seconds == 0) decide(challenge.attemptId, false)
    }
    AlertDialog(
        onDismissRequest = { if (!confirmed) decide(challenge.attemptId, false) },
        shape = RoundedCornerShape(28.dp),
        title = { Text("核对配对码") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Text(if (confirmed) "本机已确认，等待对方" else "请核对电脑上的六位配对码。")
                Text(challenge.code.chunked(3).joinToString(" "), style = MaterialTheme.typography.displaySmall.tabular,
                    fontWeight = FontWeight.SemiBold, letterSpacing = 2.sp)
                Row(horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
                    CircularProgressIndicator(
                        progress = { seconds.coerceIn(0, 120) / 120f }, modifier = Modifier.size(24.dp), strokeWidth = 3.dp,
                    )
                    Note(minuteSecond(seconds))
                }
            }
        },
        confirmButton = { Button(onClick = { decide(challenge.attemptId, true) }, enabled = !confirmed && seconds > 0) { Text("一致") } },
        dismissButton = { TextButton(onClick = { decide(challenge.attemptId, false) }, enabled = !confirmed) { Text("拒绝") } },
    )
}

private fun secondsRemaining(deadline: Long?, now: Long) = (((deadline ?: 0) - now).coerceAtLeast(0) + 999L).div(1000).toInt()
internal fun minuteSecond(seconds: Int) = "${seconds / 60}:${(seconds % 60).toString().padStart(2, '0')}"
