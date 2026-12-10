package com.mimiwire.app.ui.theme

import android.os.Build
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.mimiwire.app.service.SeedPalette
import com.mimiwire.app.service.CardCornerStyle
import com.mimiwire.app.service.ThemeMode
import com.mimiwire.app.service.UiPreferences

internal val LocalMimiDark = staticCompositionLocalOf { false }
private val LocalCardCorners = staticCompositionLocalOf { CardCornerStyle.DEFAULT }
private val LocalShowCardBorder = staticCompositionLocalOf { true }

private val CardCornerStyle.outer get() = when (this) {
    CardCornerStyle.SHARP -> 14.dp
    CardCornerStyle.DEFAULT -> 20.dp
    CardCornerStyle.ROUNDED -> 28.dp
}

private val CardCornerStyle.inner get() = when (this) {
    CardCornerStyle.SHARP -> 4.dp
    CardCornerStyle.DEFAULT -> 6.dp
    CardCornerStyle.ROUNDED -> 8.dp
}

@Composable
internal fun cardShape(scale: Float = 1f) = RoundedCornerShape(LocalCardCorners.current.outer * scale)

@Composable
internal fun groupedCardShape(index: Int, count: Int): RoundedCornerShape {
    val corners = LocalCardCorners.current
    val top = if (index == 0) corners.outer else corners.inner
    val bottom = if (index == count - 1) corners.outer else corners.inner
    return RoundedCornerShape(top, top, bottom, bottom)
}

@Composable
internal fun cardBorder(highlighted: Boolean = false): BorderStroke? {
    if (!LocalShowCardBorder.current) return null
    val colors = MaterialTheme.colorScheme
    return if (highlighted) BorderStroke(1.5.dp, colors.primary.copy(alpha = .75f))
    else BorderStroke(1.dp, colors.outlineVariant.copy(alpha = if (LocalMimiDark.current) .38f else .55f))
}
internal val TextStyle.tabular get() = copy(fontFeatureSettings = "tnum")
internal val pageTitle = TextStyle(fontSize = 34.sp, lineHeight = 42.sp, fontWeight = FontWeight.Normal)
private val baseType = Typography()
private val mimiType = baseType.copy(
    titleLarge = baseType.titleLarge.copy(fontWeight = FontWeight.SemiBold),
    titleMedium = baseType.titleMedium.copy(fontWeight = FontWeight.SemiBold),
    titleSmall = baseType.titleSmall.copy(fontWeight = FontWeight.SemiBold),
    labelLarge = baseType.labelLarge.copy(fontWeight = FontWeight.Normal),
    labelMedium = baseType.labelMedium.copy(fontWeight = FontWeight.Normal),
    labelSmall = baseType.labelSmall.copy(fontWeight = FontWeight.Normal),
)

internal val SeedPalette.seedColor: Color
    get() = when (this) {
        SeedPalette.IRIS -> Color(0xFF6C5CE7)
        SeedPalette.BAY -> Color(0xFF2F7DD1)
        SeedPalette.TEAL -> Color(0xFF1F9E89)
        SeedPalette.CORAL -> Color(0xFFE8704A)
    }

internal val SeedPalette.label: String
    get() = when (this) {
        SeedPalette.IRIS -> "鸢尾紫"
        SeedPalette.BAY -> "海湾蓝"
        SeedPalette.TEAL -> "松石绿"
        SeedPalette.CORAL -> "珊瑚橙"
    }

@Composable
internal fun MimiWireTheme(prefs: UiPreferences, content: @Composable () -> Unit) {
    val context = LocalContext.current
    val systemDark = isSystemInDarkTheme()
    val dark = when (prefs.themeMode) {
        ThemeMode.SYSTEM -> systemDark
        ThemeMode.LIGHT -> false
        ThemeMode.DARK -> true
    }
    val scheme = when {
        prefs.useDynamicColor && Build.VERSION.SDK_INT >= 31 && dark -> dynamicDarkColorScheme(context)
        prefs.useDynamicColor && Build.VERSION.SDK_INT >= 31 -> dynamicLightColorScheme(context)
        else -> remember(prefs.seedPalette, dark) { tones(prefs.seedPalette, dark) }
    }
    CompositionLocalProvider(
        LocalMimiDark provides dark,
        LocalMotionStyle provides effectiveMotion(prefs.motionStyle),
        LocalCardCorners provides prefs.cardCornerStyle,
        LocalShowCardBorder provides prefs.showCardBorder,
    ) {
        MaterialTheme(colorScheme = scheme, typography = mimiType, content = content)
    }
}

private data class Tones(
    val primary: Long, val onPrimary: Long, val primaryContainer: Long, val onPrimaryContainer: Long,
    val secondaryContainer: Long, val onSecondaryContainer: Long,
    val surface: Long, val low: Long, val container: Long, val high: Long, val highest: Long,
)

private val light = mapOf(
    SeedPalette.IRIS to Tones(0x5D4BD6, 0xFFFFFF, 0xE5E0FF, 0x1C0D6B, 0xE4E0F2, 0x201C33, 0xF6F4FA, 0xFDFCFF, 0xEBE7F3, 0xE4DFEE, 0xDCD6E9),
    SeedPalette.BAY to Tones(0x2568B8, 0xFFFFFF, 0xD7E8FF, 0x002752, 0xDCE5F2, 0x132238, 0xF3F6FB, 0xFBFDFE, 0xE7EEF7, 0xDDE6F2, 0xD3DFEE),
    SeedPalette.TEAL to Tones(0x136C5D, 0xFFFFFF, 0xC7F1E7, 0x002C25, 0xD8EAE5, 0x0E2B25, 0xF2F8F6, 0xFAFDFC, 0xE5F0ED, 0xDCE9E5, 0xD1E2DD),
    SeedPalette.CORAL to Tones(0xAC4526, 0xFFFFFF, 0xFFDDD2, 0x451202, 0xF2DFD8, 0x361C14, 0xFAF5F3, 0xFFFDFC, 0xF3E9E5, 0xECE0DB, 0xE4D5CF),
)

private val darkTones = mapOf(
    SeedPalette.IRIS to Tones(0xC8BFFF, 0x2B1A8C, 0x3C2FA3, 0xEAE6FF, 0x353147, 0xE6E1F5, 0x121118, 0x1D1C26, 0x201E29, 0x2A2835, 0x343141),
    SeedPalette.BAY to Tones(0xA6C8FF, 0x00315F, 0x1B487E, 0xD7E8FF, 0x2B3646, 0xDAE4F7, 0x0F131A, 0x191F29, 0x1D2430, 0x262E3D, 0x303A4C),
    SeedPalette.TEAL to Tones(0x82DBC8, 0x00372F, 0x0F5448, 0xC7F1E7, 0x263935, 0xD1ECE4, 0x0E1514, 0x17211F, 0x1B2725, 0x243330, 0x2E3F3A),
    SeedPalette.CORAL to Tones(0xFFB49B, 0x5D1C08, 0x863117, 0xFFDDD2, 0x422E27, 0xF8DED4, 0x171211, 0x221B19, 0x2A211F, 0x352A27, 0x423532),
)

private fun rgb(hex: Long) = Color(0xFF000000 or hex)

private fun tones(seed: SeedPalette, dark: Boolean): ColorScheme {
    val t = (if (dark) darkTones else light).getValue(seed)
    val base = if (dark) darkColorScheme(
        tertiary = rgb(0xFBBF24), onTertiary = rgb(0x3D2500), tertiaryContainer = rgb(0x4E3410),
        onTertiaryContainer = rgb(0xFDE5B6), error = rgb(0xFFB4AB), errorContainer = rgb(0x7F1D1D),
        onErrorContainer = rgb(0xFFDAD6), onSurface = rgb(0xECEAF4), onSurfaceVariant = rgb(0xB9B4C8),
        outline = rgb(0xA09AB0), outlineVariant = rgb(0x494554),
    ) else lightColorScheme(
        tertiary = rgb(0x92520B), onTertiary = Color.White, tertiaryContainer = rgb(0xFDE8CC),
        onTertiaryContainer = rgb(0x3D1D00), error = rgb(0xBA1A1A), errorContainer = rgb(0xFFDAD6),
        onErrorContainer = rgb(0x410002), onSurface = rgb(0x1B1A22), onSurfaceVariant = rgb(0x565268),
        outline = rgb(0x7C7791), outlineVariant = rgb(0xCFC9DC),
    )
    return base.copy(
        primary = rgb(t.primary), onPrimary = rgb(t.onPrimary),
        primaryContainer = rgb(t.primaryContainer), onPrimaryContainer = rgb(t.onPrimaryContainer),
        secondary = rgb(if (dark) t.onSecondaryContainer else t.onPrimaryContainer),
        onSecondary = rgb(if (dark) t.secondaryContainer else t.onPrimary),
        secondaryContainer = rgb(t.secondaryContainer), onSecondaryContainer = rgb(t.onSecondaryContainer),
        surface = rgb(t.surface), background = rgb(t.surface), onBackground = base.onSurface,
        surfaceTint = rgb(t.primary), surfaceBright = rgb(if (dark) t.highest else t.low),
        surfaceDim = rgb(if (dark) t.surface else t.highest),
        surfaceContainerLowest = rgb(t.low), surfaceContainerLow = rgb(t.low),
        surfaceContainer = rgb(t.container), surfaceContainerHigh = rgb(t.high),
        surfaceContainerHighest = rgb(t.highest),
    )
}
