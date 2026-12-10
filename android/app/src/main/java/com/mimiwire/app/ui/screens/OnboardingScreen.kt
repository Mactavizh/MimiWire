package com.mimiwire.app.ui.screens

import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.widget.Toast
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.PagerDefaults
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import com.mimiwire.app.R
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.ui.components.Glyph
import com.mimiwire.app.ui.components.Group
import com.mimiwire.app.ui.components.SettingRow
import com.mimiwire.app.ui.components.Symbol
import com.mimiwire.app.ui.theme.LocalMotionStyle
import com.mimiwire.app.ui.theme.cardShape
import com.mimiwire.app.ui.theme.pageTitle
import kotlinx.coroutines.launch

private const val PAGE_COUNT = 3
private const val PC_RELEASES = "https://github.com/Mactavizh/MimiWire/releases"
private val pageTurn = tween<Float>(300, easing = FastOutSlowInEasing)

@Composable
internal fun OnboardingScreen(onFinish: () -> Unit) {
    val pager = rememberPagerState { PAGE_COUNT }
    val scope = rememberCoroutineScope()
    val motion = LocalMotionStyle.current != MotionStyle.OFF
    val animation = if (motion) pageTurn else snap()
    val page = pager.currentPage

    Column(Modifier.fillMaxSize(), horizontalAlignment = Alignment.CenterHorizontally) {
        HorizontalPager(
            state = pager,
            modifier = Modifier.fillMaxWidth().weight(1f),
            flingBehavior = PagerDefaults.flingBehavior(pager, snapAnimationSpec = animation),
        ) { index ->
            BoxWithConstraints(Modifier.fillMaxSize(), contentAlignment = Alignment.TopCenter) {
                val pageHeight = maxHeight
                Column(
                    Modifier.widthIn(max = 520.dp).fillMaxWidth().verticalScroll(rememberScrollState())
                        .heightIn(min = pageHeight).padding(horizontal = 24.dp, vertical = 20.dp),
                    verticalArrangement = Arrangement.spacedBy(16.dp, Alignment.CenterVertically),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    when (index) {
                        0 -> WelcomePage()
                        1 -> ConnectionPage()
                        2 -> AudioPage()
                    }
                }
            }
        }
        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = .5f))
        Row(
            Modifier.widthIn(max = 520.dp).fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Box(Modifier.weight(1f), contentAlignment = Alignment.CenterStart) {
                TextButton(onClick = onFinish, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 8.dp)) {
                    Text("跳过引导", textAlign = TextAlign.Center)
                }
            }
            PageDots(page, motion)
            Box(Modifier.weight(1f), contentAlignment = Alignment.CenterEnd) {
                val last = page == PAGE_COUNT - 1
                Button(
                    onClick = {
                        if (last) onFinish()
                        else scope.launch { pager.animateScrollToPage(page + 1, animationSpec = animation) }
                    },
                    enabled = !pager.isScrollInProgress,
                    contentPadding = PaddingValues(horizontal = 14.dp, vertical = 8.dp),
                ) { Text(if (last) "开始使用" else "下一步", textAlign = TextAlign.Center) }
            }
        }
    }
}

@Composable
private fun PageDots(page: Int, motion: Boolean) {
    val colors = MaterialTheme.colorScheme
    Row(
        Modifier.semantics { contentDescription = "第 ${page + 1} 页，共 ${PAGE_COUNT} 页" },
        horizontalArrangement = Arrangement.spacedBy(6.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        repeat(PAGE_COUNT) { index ->
            val selected = index == page
            val width by animateDpAsState(
                if (selected) 16.dp else 7.dp, if (motion) tween(200) else snap(), label = "page indicator",
            )
            Box(Modifier.size(width, 7.dp)
                .background(if (selected) colors.primary else colors.outlineVariant, CircleShape))
        }
    }
}

@Composable
private fun WelcomePage() {
    val colors = MaterialTheme.colorScheme
    val context = LocalContext.current
    Box(Modifier.size(72.dp).background(colors.primaryContainer, cardShape(.85f)), contentAlignment = Alignment.Center) {
        Box(Modifier.size(58.dp).background(colors.primary, cardShape(.65f)), contentAlignment = Alignment.Center) {
            Icon(painterResource(R.drawable.ic_mimiwire_status), contentDescription = null,
                modifier = Modifier.size(52.dp), tint = colors.onPrimary)
        }
    }
    GuideTitle("欢迎使用 MimiWire")
    GuideNote("手机与电脑双向互传声音和麦克风，需两端配合使用")
    SettingRow("获取电脑端", Symbol.COMPUTER, subtitle = "GitHub Releases", onClick = {
        try {
            context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(PC_RELEASES)))
        } catch (_: ActivityNotFoundException) {
            Toast.makeText(context, "找不到可以打开链接的浏览器", Toast.LENGTH_SHORT).show()
        }
    }) { Glyph(Symbol.RIGHT, size = 16.dp) }
}

@Composable
private fun ConnectionPage() {
    GuideTitle("快速连接")
    GuideNote("先在手机端开启监听，再从电脑端发起连接。扫码配对时，用手机扫描电脑显示的二维码")
    Group(3) { index ->
        when (index) {
            0 -> SettingRow("USB 有线", Symbol.USB, index, 3, subtitle = "用数据线连接手机和电脑")
            1 -> SettingRow("局域网", Symbol.WIFI, index, 3, subtitle = "让手机和电脑接入同一网络")
            2 -> SettingRow("蓝牙", Symbol.BLUETOOTH, index, 3, subtitle = "在系统设置中配对两台设备")
        }
    }
}

@Composable
private fun AudioPage() {
    GuideTitle("音频与权限")
    Group(4) { index ->
        when (index) {
            0 -> SettingRow("手机声音", Symbol.PHONE, index, 4, subtitle = "在电脑上播放手机声音")
            1 -> SettingRow("电脑声音", Symbol.COMPUTER, index, 4, subtitle = "在手机上播放电脑声音")
            2 -> SettingRow("手机麦克风", Symbol.MIC, index, 4, subtitle = "作为电脑的麦克风")
            3 -> SettingRow("电脑麦克风", Symbol.HEADPHONES, index, 4, subtitle = "在手机上收听或录制")
        }
    }
    GuideNote("可在健康检查中逐项授予通知、麦克风和蓝牙权限")
}

@Composable
private fun GuideTitle(title: String) {
    Text(title, Modifier.semantics { heading() }, style = pageTitle, textAlign = TextAlign.Center)
}

@Composable
private fun GuideNote(text: String) {
    Text(text, style = MaterialTheme.typography.bodyLarge,
        color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center)
}
