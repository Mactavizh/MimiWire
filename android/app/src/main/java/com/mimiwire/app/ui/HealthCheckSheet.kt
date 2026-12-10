package com.mimiwire.app.ui

import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.mimiwire.app.ui.components.*
import com.mimiwire.app.ui.screens.HealthStatus
import com.mimiwire.app.ui.screens.openAppDetails
import com.mimiwire.app.ui.theme.LocalMimiDark
import com.mimiwire.app.ui.theme.tabular

@Composable
internal fun HealthScreen(health: HealthStatus, hideBackgroundGuide: Boolean, activity: MainActivity, onBack: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    val success = if (LocalMimiDark.current) Color(0xFF6DD58C) else Color(0xFF176B44)
    PageHeading("健康检查", onBack)
    Panel(color = if (health.passed == health.total) colors.primaryContainer else colors.tertiaryContainer) {
        Text(health.summary, style = MaterialTheme.typography.headlineLarge.tabular, fontWeight = FontWeight.SemiBold)
        Note(if (health.passed == health.total) "全部正常" else "${health.total - health.passed} 项待处理",
            color = if (health.passed == health.total) colors.onPrimaryContainer else colors.onTertiaryContainer)
    }
    val items = health.items.sortedBy { it.ok }
    Group(items.size) { index ->
        val item = items[index]
        SettingRow(item.name, item.icon, index, items.size, subtitle = when (item.icon) {
            Symbol.BLUETOOTH -> "蓝牙传输"
            Symbol.QR -> "扫码配对"
            else -> null
        }) {
            Column(horizontalAlignment = Alignment.End) {
                Pill(if (item.ok) "正常" else "待处理", if (item.ok) Symbol.CHECK else Symbol.ALERT,
                    if (item.ok) colors.surfaceContainerHigh else colors.tertiaryContainer,
                    if (item.ok) success else colors.onTertiaryContainer)
                if (!item.ok) TextButton(onClick = item.action, contentPadding = PaddingValues(horizontal = 6.dp)) { Text(item.actionLabel) }
            }
        }
    }
    if (hideBackgroundGuide) {
        TextButton(onClick = { activity.setBackgroundGuideHidden(false) }) {
            Text("恢复显示后台运行指南", color = colors.onSurfaceVariant)
        }
    } else {
        Panel {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text("国产系统后台运行指南", Modifier.weight(1f), style = MaterialTheme.typography.titleSmall)
                TextButton(onClick = { activity.setBackgroundGuideHidden(true) }) { Text("不再显示") }
            }
            ValueRow("1. 应用管理", "找到 MimiWire")
            HorizontalDivider()
            ValueRow("2. 耗电管理", "允许后台运行和自启动")
            HorizontalDivider()
            ValueRow("3. 最近任务", "锁定 MimiWire 卡片")
            TextButton(onClick = { openAppDetails(activity) }) { Text("打开应用详情") }
        }
    }
}
