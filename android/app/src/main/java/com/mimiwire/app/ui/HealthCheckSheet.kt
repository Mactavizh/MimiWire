package com.mimiwire.app.ui

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.PowerManager
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.mimiwire.app.service.Commands
import com.mimiwire.app.service.MimiWireService

internal fun openAppDetails(context: Context) {
    runCatching { context.startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${context.packageName}"))) }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun HealthCheckSheet(onDismiss: () -> Unit) {
    val context = LocalContext.current
    val owner = LocalLifecycleOwner.current
    var revision by remember { mutableIntStateOf(0) }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { revision++ }
    val bluetoothPermission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        revision++
        if (allowed) MimiWireService.dispatch(context, Commands.REFRESH_BT)
    }
    DisposableEffect(owner) {
        val observer = LifecycleEventObserver { _, event -> if (event == Lifecycle.Event.ON_RESUME) revision++ }
        owner.lifecycle.addObserver(observer)
        onDispose { owner.lifecycle.removeObserver(observer) }
    }
    fun granted(p: String) = revision >= 0 && context.checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED
    val battery = revision >= 0 && context.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(context.packageName)
    ModalBottomSheet(onDismissRequest = onDismiss) {
        Column(Modifier.verticalScroll(rememberScrollState()).padding(horizontal = 24.dp).padding(bottom = 32.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text("后台保活健康检查", style = MaterialTheme.typography.titleLarge)
            HealthRow("通知权限", Build.VERSION.SDK_INT < 33 || granted(Manifest.permission.POST_NOTIFICATIONS)) {
                if (Build.VERSION.SDK_INT >= 33) permission.launch(Manifest.permission.POST_NOTIFICATIONS) else openAppDetails(context)
            }
            HealthRow("麦克风权限", granted(Manifest.permission.RECORD_AUDIO)) { permission.launch(Manifest.permission.RECORD_AUDIO) }
            HealthRow("相机权限（扫码配对，可选）", granted(Manifest.permission.CAMERA)) { permission.launch(Manifest.permission.CAMERA) }
            HealthRow("附近设备 / 蓝牙权限（蓝牙传输，可选）", Build.VERSION.SDK_INT < 31 || granted(Manifest.permission.BLUETOOTH_CONNECT)) {
                if (Build.VERSION.SDK_INT >= 31) bluetoothPermission.launch(Manifest.permission.BLUETOOTH_CONNECT)
            }
            if (!granted(Manifest.permission.RECORD_AUDIO) || !granted(Manifest.permission.CAMERA) ||
                (Build.VERSION.SDK_INT >= 33 && !granted(Manifest.permission.POST_NOTIFICATIONS)) ||
                (Build.VERSION.SDK_INT >= 31 && !granted(Manifest.permission.BLUETOOTH_CONNECT))) {
                TextButton(onClick = { openAppDetails(context) }) { Text("权限请求被拒绝？打开应用详情") }
            }
            HealthRow("电池优化“不限制”", battery) {
                val request = Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:${context.packageName}"))
                if (runCatching { context.startActivity(request) }.isFailure &&
                    runCatching { context.startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)) }.isFailure) openAppDetails(context)
            }
            val brand = "${Build.MANUFACTURER} ${Build.BRAND}".lowercase()
            val highlighted = listOf("oneplus", "oppo", "realme").any { it in brand }
            Card(colors = CardDefaults.cardColors(containerColor = if (highlighted) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceContainer)) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("ColorOS / 一加 后台保活指南", style = MaterialTheme.typography.titleSmall)
                    Text("1. 打开应用管理 → MimiWire → 耗电管理，允许完全后台行为并允许自启动。\n2. 在最近任务中下拉 MimiWire 卡片并锁定。不同系统版本的名称可能不同。")
                    TextButton(onClick = { openAppDetails(context) }) { Text("打开应用详情") }
                }
            }
        }
    }
}

@Composable
private fun HealthRow(label: String, ok: Boolean, action: () -> Unit) {
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
        Column(Modifier.weight(1f)) {
            Text(label)
            Text(if (ok) "已开启" else "待设置", color = if (ok) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.error, style = MaterialTheme.typography.labelMedium)
        }
        if (!ok) TextButton(onClick = action) { Text("设置") }
    }
}
