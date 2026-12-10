package com.mimiwire.app.ui.theme

import android.animation.ValueAnimator
import android.database.ContentObserver
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.State
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import com.mimiwire.app.service.MotionStyle

internal val LocalMotionStyle = staticCompositionLocalOf { MotionStyle.PLAYFUL }

@Composable
internal fun effectiveMotion(preference: MotionStyle): MotionStyle {
    val resolver = LocalContext.current.contentResolver
    fun systemAllowsMotion() = ValueAnimator.areAnimatorsEnabled() &&
        Settings.Global.getFloat(resolver, Settings.Global.ANIMATOR_DURATION_SCALE, 1f) > 0f
    var systemEnabled by remember(resolver) { mutableStateOf(systemAllowsMotion()) }
    DisposableEffect(resolver) {
        val observer = object : ContentObserver(Handler(Looper.getMainLooper())) {
            override fun onChange(selfChange: Boolean) { systemEnabled = systemAllowsMotion() }
        }
        resolver.registerContentObserver(Settings.Global.getUriFor(Settings.Global.ANIMATOR_DURATION_SCALE), false, observer)
        systemEnabled = systemAllowsMotion()
        onDispose { resolver.unregisterContentObserver(observer) }
    }
    return if (systemEnabled) preference else MotionStyle.OFF
}

@Composable
internal fun <T> mimiSpring() = if (LocalMotionStyle.current == MotionStyle.OFF) snap<T>()
    else spring(dampingRatio = .86f, stiffness = 520f)

@Composable
internal fun mimiColor(target: Color, label: String): State<Color> =
    animateColorAsState(target, if (LocalMotionStyle.current == MotionStyle.OFF) snap() else tween(240), label)
