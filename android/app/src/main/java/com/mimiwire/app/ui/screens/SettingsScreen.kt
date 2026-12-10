package com.mimiwire.app.ui.screens

import android.Manifest
import android.app.NotificationManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.PowerManager
import android.os.SystemClock
import android.provider.Settings
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.mimiwire.app.BuildConfig
import com.mimiwire.app.audio.RootCheckReason
import com.mimiwire.app.service.CardCornerStyle
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.service.RootStatus
import com.mimiwire.app.service.SeedPalette
import com.mimiwire.app.service.ThemeMode
import com.mimiwire.app.ui.MainActivity
import com.mimiwire.app.ui.LocalPageVisible
import com.mimiwire.app.ui.audioBusy
import com.mimiwire.app.ui.components.*
import com.mimiwire.app.ui.isStarted
import com.mimiwire.app.ui.theme.LocalMotionStyle
import com.mimiwire.app.ui.theme.cardBorder
import com.mimiwire.app.ui.theme.cardShape
import com.mimiwire.app.ui.theme.groupedCardShape
import com.mimiwire.app.ui.theme.label
import com.mimiwire.app.ui.theme.mimiColor
import com.mimiwire.app.ui.theme.seedColor
import com.mimiwire.app.ui.theme.tabular

internal data class HealthItem(
    val name: String, val icon: Symbol, val ok: Boolean, val actionLabel: String, val action: () -> Unit,
)

internal data class HealthStatus(val mic: HealthItem, val notifications: HealthItem, val bluetooth: HealthItem,
                                 val camera: HealthItem, val battery: HealthItem) {
    val items get() = listOf(mic, notifications, bluetooth, camera, battery)
    val passed get() = items.count { it.ok }
    val total get() = items.size
    val critical get() = !mic.ok || !notifications.ok
    val summary get() = "$passed/$total 正常"
}

internal fun openAppDetails(context: Context) {
    runCatching { context.startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${context.packageName}"))) }
}

@Composable
internal fun rememberHealth(activity: MainActivity, state: Dashboard): HealthStatus {
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    var revision by remember { mutableIntStateOf(0) }
    val asked = remember(activity) { activity.getSharedPreferences("mimiwire_settings", Context.MODE_PRIVATE) }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {
        activity.refreshPermissionState()
        revision++
    }
    DisposableEffect(lifecycle) {
        val observer = LifecycleEventObserver { _, event -> if (event == Lifecycle.Event.ON_RESUME) revision++ }
        lifecycle.addObserver(observer)
        onDispose { lifecycle.removeObserver(observer) }
    }
    fun check(name: String, icon: Symbol, id: String, minimum: Int, key: String, requestable: Boolean? = null): HealthItem {
        val ok = revision >= 0 && (Build.VERSION.SDK_INT < minimum || activity.checkSelfPermission(id) == PackageManager.PERMISSION_GRANTED)
        val canRequest = requestable ?: (!asked.getBoolean(key, false) || activity.shouldShowRequestPermissionRationale(id))
        return HealthItem(name, icon, ok, if (canRequest) "去授权" else "去系统设置") {
            if (canRequest) {
                asked.edit().putBoolean(key, true).apply()
                permission.launch(id)
            } else openAppDetails(activity)
        }
    }
    val battery = revision >= 0 && activity.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(activity.packageName)
    val notification = check("通知", Symbol.BELL, Manifest.permission.POST_NOTIFICATIONS, 33, "asked_notifications")
    val notificationsEnabled = activity.getSystemService(NotificationManager::class.java).areNotificationsEnabled()
    return HealthStatus(
        mic = check("麦克风", Symbol.MIC, Manifest.permission.RECORD_AUDIO, 23, "asked_mic", state.canRequestMicPermission),
        notifications = if (!notification.ok || notificationsEnabled) notification
            else notification.copy(ok = false, actionLabel = "去系统设置", action = {
                runCatching {
                    activity.startActivity(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                        .putExtra(Settings.EXTRA_APP_PACKAGE, activity.packageName))
                }.onFailure { openAppDetails(activity) }
            }),
        bluetooth = check("附近设备", Symbol.BLUETOOTH, Manifest.permission.BLUETOOTH_CONNECT, 31, "asked_bluetooth"),
        camera = check("相机", Symbol.QR, Manifest.permission.CAMERA, 23, "asked_camera"),
        battery = HealthItem("电池优化", Symbol.BATTERY, battery, "去系统设置") {
            runCatching { activity.startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)) }
                .onFailure { openAppDetails(activity) }
        },
    )
}

@Composable
internal fun SettingsScreen(
    state: Dashboard, activity: MainActivity, health: HealthStatus,
    onHealth: () -> Unit, onAbout: () -> Unit, onOnboarding: () -> Unit,
) {
    val prefs = state.uiPreferences
    val colors = MaterialTheme.colorScheme
    var themeMenu by remember { mutableStateOf(false) }
    var motionMenu by remember { mutableStateOf(false) }
    var cornersMenu by remember { mutableStateOf(false) }
    var diagnostics by rememberSaveable { mutableStateOf(false) }
    val dynamicAvailable = Build.VERSION.SDK_INT >= 31
    val showSeeds = !prefs.useDynamicColor || !dynamicAvailable
    val root = when (state.rootStatus) {
        RootStatus.UNKNOWN -> "未知"
        RootStatus.CHECKING -> "检测中"
        RootStatus.GRANTED -> "已允许"
        RootStatus.UNAVAILABLE_OR_DENIED -> when (state.rootCheckReason) {
            RootCheckReason.DENIED -> "未获得授权（若刚覆盖安装或更换签名，请在 SukiSU / KernelSU 重新开关一次超级用户）"
            RootCheckReason.NOT_FOUND -> "未检测到 su 命令"
            RootCheckReason.TIMEOUT -> "Root 检测超时，请点击重试"
            else -> "Root 不可用，请点击重试"
        }
    }
    Section("捕获")
    Group(2) {
        if (it == 0) SettingRow("Root 模式", Symbol.PHONE, it, 2) {
            Switch(checked = prefs.preferRootCapture, onCheckedChange = activity::preferRoot,
                modifier = Modifier.semantics { contentDescription = "Root 模式" })
        } else SettingRow("Root 状态", Symbol.CHECK, it, 2, subtitle = root,
            onClick = if (state.rootStatus == RootStatus.CHECKING) null else activity::recheckRoot) {
            Text("检测", color = if (state.rootStatus == RootStatus.CHECKING) colors.onSurfaceVariant else colors.primary,
                style = MaterialTheme.typography.labelLarge)
        }
    }
    Section("外观")
    ThemePreview()
    val appearanceRows = if (showSeeds) 7 else 6
    Group(appearanceRows) { index ->
        when {
            index == 0 -> SettingRow("主题模式", Symbol.SUN, index, appearanceRows, onClick = { themeMenu = true }) {
                Box {
                    Text(prefs.themeMode.label, color = colors.primary, style = MaterialTheme.typography.labelLarge)
                    DropdownMenu(expanded = themeMenu, onDismissRequest = { themeMenu = false }) {
                        for (mode in ThemeMode.entries) DropdownMenuItem(text = { Text(mode.label) }, onClick = {
                            themeMenu = false
                            activity.updateAppearance { it.copy(themeMode = mode) }
                        })
                    }
                }
                Glyph(Symbol.DOWN, size = 18.dp)
            }
            index == 1 -> SettingRow("动态取色", Symbol.PALETTE, index, appearanceRows) {
                Switch(checked = prefs.useDynamicColor && dynamicAvailable, enabled = dynamicAvailable,
                    onCheckedChange = { enabled -> activity.updateAppearance { it.copy(useDynamicColor = enabled) } },
                    modifier = Modifier.semantics { contentDescription = "动态取色" })
            }
            index == 2 && showSeeds -> Surface(
                shape = groupedCardShape(index, appearanceRows), color = colors.surfaceContainerLow, border = cardBorder(),
            ) {
                Column(Modifier.fillMaxWidth().padding(start = 14.dp, end = 14.dp, top = 8.dp, bottom = 4.dp)) {
                    Row(horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
                        IconTile(Symbol.PALETTE)
                        Text("主题色板", Modifier.weight(1f))
                        Text(prefs.seedPalette.label, color = colors.primary, style = MaterialTheme.typography.labelLarge)
                    }
                    Row(Modifier.selectableGroup()) {
                        for (seed in SeedPalette.entries) {
                            val selected = prefs.seedPalette == seed
                            Box(Modifier.size(48.dp).clip(CircleShape)
                                .selectable(selected, role = Role.RadioButton, onClick = {
                                    activity.updateAppearance { it.copy(seedPalette = seed) }
                                }).semantics { contentDescription = seed.label }, contentAlignment = Alignment.Center) {
                                Box(Modifier.size(30.dp).background(seed.seedColor, CircleShape), contentAlignment = Alignment.Center) {
                                    if (selected) Glyph(Symbol.CHECK, tint = Color.White, size = 17.dp)
                                }
                            }
                        }
                    }
                }
            }
            index == appearanceRows - 4 -> SettingRow(
                "界面动效", Symbol.AUDIO, index, appearanceRows,
                subtitle = if (prefs.motionStyle != MotionStyle.OFF && LocalMotionStyle.current == MotionStyle.OFF)
                    "系统已关闭动画" else null,
                onClick = { motionMenu = true },
            ) {
                Box {
                    Text(prefs.motionStyle.label, color = colors.primary, style = MaterialTheme.typography.labelLarge)
                    DropdownMenu(expanded = motionMenu, onDismissRequest = { motionMenu = false }) {
                        for (style in MotionStyle.entries) DropdownMenuItem(text = { Text(style.label) }, onClick = {
                            motionMenu = false
                            activity.updateAppearance { it.copy(motionStyle = style) }
                        })
                    }
                }
                Glyph(Symbol.DOWN, size = 18.dp)
            }
            index == appearanceRows - 3 -> SettingRow("卡片描边", Symbol.PALETTE, index, appearanceRows) {
                Switch(checked = prefs.showCardBorder, onCheckedChange = { enabled ->
                    activity.updateAppearance { it.copy(showCardBorder = enabled) }
                }, modifier = Modifier.semantics { contentDescription = "卡片描边" })
            }
            index == appearanceRows - 2 -> SettingRow("卡片圆角", Symbol.PALETTE, index, appearanceRows, onClick = { cornersMenu = true }) {
                Box {
                    Text(prefs.cardCornerStyle.label, color = colors.primary, style = MaterialTheme.typography.labelLarge)
                    DropdownMenu(expanded = cornersMenu, onDismissRequest = { cornersMenu = false }) {
                        for (style in CardCornerStyle.entries) DropdownMenuItem(text = { Text(style.label) }, onClick = {
                            cornersMenu = false
                            activity.updateAppearance { it.copy(cardCornerStyle = style) }
                        })
                    }
                }
                Glyph(Symbol.DOWN, size = 18.dp)
            }
            else -> SettingRow("状态装饰图形", Symbol.INFO, index, appearanceRows) {
                Switch(checked = prefs.showBrandDecoration, onCheckedChange = { enabled ->
                    activity.updateAppearance { it.copy(showBrandDecoration = enabled) }
                }, modifier = Modifier.semantics { contentDescription = "状态装饰图形" })
            }
        }
    }
    Section("系统与排查")
    Group(if (Build.VERSION.SDK_INT >= 33) 2 else 1) { index ->
        if (index == 0) SettingRow("健康检查", Symbol.HEALTH, index, if (Build.VERSION.SDK_INT >= 33) 2 else 1, onClick = onHealth) {
            Text(health.summary, color = colors.primary, style = MaterialTheme.typography.labelMedium.tabular)
            Glyph(Symbol.RIGHT, size = 16.dp)
        } else SettingRow("添加快捷开关磁贴", Symbol.SETTINGS, index, 2, onClick = activity::requestTile) {
            Glyph(Symbol.RIGHT, size = 16.dp)
        }
    }
    Disclosure("排查工具", diagnostics, { diagnostics = !diagnostics }) {
        DiagnosticTools(state, activity)
    }
    SettingRow("使用引导", Symbol.HEADPHONES, onClick = onOnboarding) { Glyph(Symbol.RIGHT, size = 16.dp) }
    SettingRow("关于 MimiWire", Symbol.INFO, onClick = onAbout) { Glyph(Symbol.RIGHT, size = 16.dp) }
}

@Composable
private fun ThemePreview() {
    val colors = MaterialTheme.colorScheme
    val hero by mimiColor(colors.primaryContainer, "preview hero")
    val heroInk by mimiColor(colors.onPrimaryContainer, "preview hero content")
    val stream by mimiColor(colors.surfaceContainerHigh, "preview stream")
    val streamInk by mimiColor(colors.onSurface, "preview stream content")
    val accent by mimiColor(colors.primary, "preview accent")
    val onAccent by mimiColor(colors.onPrimary, "preview switch thumb")
    Panel {
        Surface(Modifier.fillMaxWidth(), shape = cardShape(.8f), color = hero, contentColor = heroInk, border = cardBorder()) {
            Row(Modifier.heightIn(min = 58.dp).padding(start = 12.dp, end = 8.dp),
                verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("已连接", style = MaterialTheme.typography.titleSmall)
                    Note("MimiWire", color = heroInk.copy(alpha = .8f))
                }
                MimiBrand(BrandPose.CONNECTED, heroInk, Modifier.size(52.dp))
            }
        }
        Surface(Modifier.fillMaxWidth(), shape = cardShape(.6f), color = stream, contentColor = streamInk, border = cardBorder(highlighted = true)) {
            Row(Modifier.padding(10.dp), horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalAlignment = Alignment.CenterVertically) {
                Glyph(Symbol.PHONE, tint = accent, size = 18.dp)
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text("手机声音", style = MaterialTheme.typography.labelMedium)
                    Row(horizontalArrangement = Arrangement.spacedBy(2.dp)) {
                        repeat(8) { index ->
                            Box(Modifier.size(5.dp, 3.dp).background(accent.copy(alpha = if (index < 5) .85f else .22f), CircleShape))
                        }
                    }
                }
                Box(Modifier.size(29.dp, 16.dp).background(accent, CircleShape).padding(3.dp),
                    contentAlignment = Alignment.CenterEnd) {
                    Box(Modifier.size(10.dp).background(onAccent, CircleShape))
                }
            }
        }
    }
}

private val MotionStyle.label get() = when (this) {
    MotionStyle.PLAYFUL -> "灵动"
    MotionStyle.STANDARD -> "标准"
    MotionStyle.OFF -> "关闭"
}

private val CardCornerStyle.label get() = when (this) {
    CardCornerStyle.SHARP -> "方正"
    CardCornerStyle.DEFAULT -> "默认"
    CardCornerStyle.ROUNDED -> "圆润"
}

private val ThemeMode.label get() = when (this) {
    ThemeMode.SYSTEM -> "跟随系统"
    ThemeMode.LIGHT -> "浅色"
    ThemeMode.DARK -> "深色"
}

@Composable
private fun DiagnosticTools(state: Dashboard, activity: MainActivity) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        Text("440 Hz 本机测试音", Modifier.weight(1f))
        Switch(state.tone, activity::tone, modifier = Modifier.semantics { contentDescription = "440 Hz 本机测试音" })
    }
    HorizontalDivider()
    Row(verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f)) {
            Text("诊断时捕获本应用音频")
            if (state.audioBusy) Note("音频正在运行")
        }
        Switch(!state.excludeSelf, activity::diagnostic, enabled = !state.audioBusy,
            modifier = Modifier.semantics { contentDescription = "诊断时捕获本应用音频" })
    }
}

@Composable
internal fun AboutScreen(activity: MainActivity, onBack: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    var taps by remember { mutableIntStateOf(0) }
    var lastTap by remember { mutableLongStateOf(0L) }
    var twitch by remember { mutableIntStateOf(0) }
    val started = isStarted() && LocalPageVisible.current
    PageHeading("关于", onBack)
    Surface(Modifier.fillMaxWidth(), color = colors.primary, contentColor = colors.onPrimary, shape = cardShape(), border = cardBorder()) {
        Row(Modifier.fillMaxWidth().heightIn(min = 134.dp).padding(18.dp),
            horizontalArrangement = Arrangement.spacedBy(14.dp), verticalAlignment = Alignment.CenterVertically) {
            Surface(
                onClick = {
                    if (!activity.aboutEasterEggShown) {
                        val now = SystemClock.elapsedRealtime()
                        taps = if (now - lastTap <= 700L) taps + 1 else 1
                        lastTap = now
                        if (taps == 5) {
                            activity.aboutEasterEggShown = true
                            twitch++
                            Toast.makeText(activity, "喵～耳朵竖起来了", Toast.LENGTH_SHORT).show()
                        }
                    }
                }, color = colors.surfaceBright, shape = cardShape(.9f), modifier = Modifier.size(72.dp),
            ) {
                MimiBrand(BrandPose.CONNECTED, colors.primary, Modifier.fillMaxSize(), moving = started, badge = true, twitch = twitch)
            }
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text("MimiWire", fontSize = 30.sp, fontWeight = FontWeight.SemiBold)
                Text("竖起耳朵，声音就到。", color = colors.onPrimary.copy(alpha = .8f), style = MaterialTheme.typography.bodyMedium)
                Note("v${BuildConfig.VERSION_NAME}", color = colors.onPrimary.copy(alpha = .74f))
            }
        }
    }
    SettingRow("项目源码", Symbol.LINK, subtitle = "GitHub",
        onClick = { runCatching { activity.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/Mactavizh/MimiWire"))) } },
    ) { Glyph(Symbol.RIGHT, size = 16.dp) }
}
