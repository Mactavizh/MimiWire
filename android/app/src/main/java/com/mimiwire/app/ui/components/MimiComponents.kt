package com.mimiwire.app.ui.components

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.mimiwire.app.service.MotionStyle
import com.mimiwire.app.ui.theme.LocalMotionStyle
import com.mimiwire.app.ui.theme.cardBorder
import com.mimiwire.app.ui.theme.cardShape
import com.mimiwire.app.ui.theme.groupedCardShape
import com.mimiwire.app.ui.theme.mimiColor
import com.mimiwire.app.ui.theme.mimiSpring
import com.mimiwire.app.ui.theme.pageTitle
import com.mimiwire.app.ui.theme.tabular

internal enum class Symbol(val path: String) {
    HOME("M 3 11 L 12 3 L 21 11 M 5 10 V 21 H 10 V 15 H 14 V 21 H 19 V 10"),
    LINK("M 10 14 L 14 10 M 8 16 L 7 17 A 3.5 3.5 0 0 1 2 12 L 7 7 A 3.5 3.5 0 0 1 12 7 M 12 17 A 3.5 3.5 0 0 0 17 17 L 22 12 A 3.5 3.5 0 0 0 17 7 L 16 8"),
    AUDIO("M 3 10 V 14 M 7.5 6 V 18 M 12 3 V 21 M 16.5 7 V 17 M 21 10 V 14"),
    SETTINGS("M 3 6 H 8 M 12 6 H 21 M 3 12 H 14 M 18 12 H 21 M 3 18 H 6 M 10 18 H 21 M 10 4 V 8 M 16 10 V 14 M 8 16 V 20"),
    POWER("M 12 2 V 11 M 6 5 A 9 9 0 1 0 18 5"),
    HEALTH("M 3 10 H 7 L 10 5 L 14 17 L 17 11 H 21 M 4 17 L 12 22 L 20 17 M 3 7 L 5 4 Q 8 1 12 5 Q 16 1 19 4 L 21 7"),
    PHONE("M 8 2 H 16 Q 19 2 19 5 V 19 Q 19 22 16 22 H 8 Q 5 22 5 19 V 5 Q 5 2 8 2 Z M 10 18.5 H 14"),
    COMPUTER("M 4 4 H 20 Q 22 4 22 6 V 16 H 2 V 6 Q 2 4 4 4 Z M 12 16 V 21 M 8 21 H 16"),
    MIC("M 9 5 A 3 3 0 0 1 15 5 V 12 A 3 3 0 0 1 9 12 Z M 5 11 V 12 A 7 7 0 0 0 19 12 V 11 M 12 19 V 22"),
    HEADPHONES("M 3 14 V 12 A 9 9 0 0 1 21 12 V 14 M 6 12 H 8 V 21 H 6 Q 3 21 3 18 V 15 Q 3 12 6 12 Z M 18 12 H 16 V 21 H 18 Q 21 21 21 18 V 15 Q 21 12 18 12 Z"),
    USB("M 12 21 V 3 M 9 6 L 12 3 L 15 6 M 12 17 L 7 13 V 9 M 5 9 H 9 M 12 15 L 17 11 V 8 M 15 8 H 19"),
    WIFI("M 2 8 Q 12 0 22 8 M 5 12 Q 12 6 19 12 M 8 16 Q 12 12 16 16 M 12 20 H 12.1"),
    BLUETOOTH("M 6 7 L 18 17 L 12 22 V 2 L 18 7 L 6 17"),
    ROUTER("M 4 13 H 20 Q 22 13 22 15 V 19 Q 22 21 20 21 H 4 Q 2 21 2 19 V 15 Q 2 13 4 13 Z M 17 13 V 7 M 6 17 H 6.1 M 10 17 H 10.1"),
    QR("M 3 3 H 9 V 9 H 3 Z M 15 3 H 21 V 9 H 15 Z M 3 15 H 9 V 21 H 3 Z M 15 15 H 18 V 18 H 21 V 21 H 15 Z M 21 14 H 21.1"),
    CHECK("M 5 12 L 10 17 L 19 7"),
    ALERT("M 12 4 Q 13 4 14 6 L 21 18 Q 22 20 20 20 H 4 Q 2 20 3 18 L 10 6 Q 11 4 12 4 Z M 12 9 V 13 M 12 16.5 H 12.1"),
    DOWN("M 6 9 L 12 15 L 18 9"),
    RIGHT("M 9 6 L 15 12 L 9 18"),
    BACK("M 19 12 H 5 M 11 6 L 5 12 L 11 18"),
    LOCK("M 7 10 V 7 A 5 5 0 0 1 17 7 V 10 M 5 10 H 19 V 21 H 5 Z M 12 14 V 17"),
    VOLUME("M 3 9 H 7 L 12 5 V 19 L 7 15 H 3 Z M 15 9 Q 18 12 15 15 M 18 6 Q 24 12 18 18"),
    MUTED("M 3 9 H 7 L 12 5 V 19 L 7 15 H 3 Z M 16 9 L 21 15 M 21 9 L 16 15"),
    MORE("M 12 5 H 12.1 M 12 12 H 12.1 M 12 19 H 12.1"),
    SUN("M 12 7 A 5 5 0 1 0 12 17 A 5 5 0 1 0 12 7 M 12 2 V 4 M 12 20 V 22 M 2 12 H 4 M 20 12 H 22 M 5 5 L 6 6 M 18 18 L 19 19 M 5 19 L 6 18 M 18 6 L 19 5"),
    INFO("M 12 2 A 10 10 0 1 0 12 22 A 10 10 0 1 0 12 2 M 12 10 V 17 M 12 7 H 12.1"),
    BELL("M 4 17 H 20 L 18 14 V 9 A 6 6 0 0 0 6 9 V 14 Z M 9 20 Q 12 23 15 20"),
    BATTERY("M 4 6 H 19 V 18 H 4 Z M 21 10 V 14 M 11 8 L 8 13 H 12 L 10 16"),
    PALETTE("M 12 2 A 10 10 0 0 0 12 22 H 14 Q 16 22 15 20 Q 13 17 17 17 H 19 Q 22 17 22 12 A 10 10 0 0 0 12 2 Z M 6 12 H 6.1 M 8 7 H 8.1 M 13 6 H 13.1 M 18 10 H 18.1"),
}

@Composable
internal fun Glyph(
    symbol: Symbol,
    modifier: Modifier = Modifier,
    description: String? = null,
    tint: Color = LocalContentColor.current,
    size: Dp = 22.dp,
) {
    val path = remember(symbol) { PathParser().parsePathString(symbol.path).toPath() }
    val semantics = if (description == null) Modifier else Modifier.semantics { contentDescription = description }
    Canvas(modifier.size(size).then(semantics)) {
        scale(this.size.width / 24f, this.size.height / 24f, pivot = androidx.compose.ui.geometry.Offset.Zero) {
            drawPath(path, tint, style = Stroke(1.85f, cap = StrokeCap.Round, join = StrokeJoin.Round))
        }
    }
}

@Composable
internal fun IconTile(symbol: Symbol, active: Boolean = false, size: Dp = 38.dp) {
    val colors = MaterialTheme.colorScheme
    Box(
        Modifier.size(size).background(if (active) colors.primary else colors.secondaryContainer, RoundedCornerShape(12.dp)),
        contentAlignment = Alignment.Center,
    ) { Glyph(symbol, tint = if (active) colors.onPrimary else colors.onSecondaryContainer) }
}

@Composable
internal fun PageHeading(title: String, onBack: (() -> Unit)? = null, actions: @Composable RowScope.() -> Unit = {}) {
    Row(
        Modifier.fillMaxWidth().heightIn(min = 56.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        if (onBack != null) RoundAction(Symbol.BACK, "返回", onBack)
        Text(title, Modifier.weight(1f), style = pageTitle)
        actions()
    }
}

@Composable
internal fun RoundAction(symbol: Symbol, label: String, onClick: () -> Unit, tint: Color = LocalContentColor.current) {
    IconButton(onClick) {
        Box(Modifier.size(40.dp).background(MaterialTheme.colorScheme.surfaceContainer, CircleShape), contentAlignment = Alignment.Center) {
            Glyph(symbol, description = label, tint = tint)
        }
    }
}

@Composable
internal fun Section(title: String) {
    Text(title, Modifier.padding(start = 5.dp), style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
}

@Composable
internal fun Group(count: Int, content: @Composable (Int) -> Unit) {
    Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
        repeat(count) { index -> content(index) }
    }
}

@Composable
internal fun Panel(
    modifier: Modifier = Modifier,
    color: Color = MaterialTheme.colorScheme.surfaceContainerLow,
    content: @Composable ColumnScope.() -> Unit,
) {
    val fill by mimiColor(color, "panel")
    Surface(modifier.fillMaxWidth(), shape = cardShape(), color = fill, border = cardBorder()) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp), content = content)
    }
}

@Composable
internal fun SettingRow(
    title: String,
    icon: Symbol,
    index: Int = 0,
    count: Int = 1,
    subtitle: String? = null,
    onClick: (() -> Unit)? = null,
    trailing: @Composable RowScope.() -> Unit = {},
) {
    val shape = groupedCardShape(index, count)
    val hit = if (onClick == null) Modifier else Modifier.clickable(onClick = onClick)
    val outline = cardBorder()?.let { Modifier.border(it, shape) } ?: Modifier
    Row(
        Modifier.fillMaxWidth().then(outline).clip(shape).background(MaterialTheme.colorScheme.surfaceContainerLow)
            .then(hit).heightIn(min = 70.dp).padding(horizontal = 14.dp, vertical = 8.dp),
        horizontalArrangement = Arrangement.spacedBy(12.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        IconTile(icon)
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.bodyLarge)
            if (subtitle != null) Note(subtitle)
        }
        trailing()
    }
}

@Composable
internal fun Note(text: String, modifier: Modifier = Modifier, color: Color = MaterialTheme.colorScheme.onSurfaceVariant) {
    Text(text, modifier, style = MaterialTheme.typography.bodySmall.tabular, color = color)
}

@Composable
internal fun ValueRow(label: String, value: String) {
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
        Text(label, Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
        Note(value)
    }
}

@Composable
internal fun Pill(
    text: String,
    icon: Symbol? = null,
    color: Color = MaterialTheme.colorScheme.surfaceContainerHigh,
    foreground: Color = MaterialTheme.colorScheme.onSurfaceVariant,
) {
    Row(
        Modifier.background(color, CircleShape).padding(horizontal = 9.dp, vertical = 5.dp),
        horizontalArrangement = Arrangement.spacedBy(4.dp), verticalAlignment = Alignment.CenterVertically,
    ) {
        if (icon != null) Glyph(icon, tint = foreground, size = 13.dp)
        Text(text, style = MaterialTheme.typography.labelSmall.tabular, color = foreground)
    }
}

@Composable
internal fun Disclosure(title: String, expanded: Boolean, onClick: () -> Unit, content: @Composable ColumnScope.() -> Unit) {
    val motion = LocalMotionStyle.current != MotionStyle.OFF
    val angle by animateFloatAsState(if (expanded) 180f else 0f,
        if (motion) tween(220) else snap(), label = "disclosure")
    Panel(modifier = if (motion) Modifier.animateContentSize(mimiSpring()) else Modifier) {
        Row(Modifier.fillMaxWidth().semantics { stateDescription = if (expanded) "已展开" else "已收起" }
            .clickable(onClick = onClick).heightIn(min = 40.dp),
            verticalAlignment = Alignment.CenterVertically) {
            Text(title, Modifier.weight(1f), fontWeight = FontWeight.SemiBold)
            Glyph(Symbol.DOWN, modifier = Modifier.rotate(angle))
        }
        MimiReveal(expanded) {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp), content = content)
        }
    }
}

@Composable
internal fun MimiReveal(visible: Boolean, content: @Composable () -> Unit) {
    val motion = LocalMotionStyle.current != MotionStyle.OFF
    AnimatedVisibility(visible,
        enter = if (motion) fadeIn(tween(190)) else EnterTransition.None,
        exit = if (motion) fadeOut(tween(90)) else ExitTransition.None,
    ) { content() }
}
