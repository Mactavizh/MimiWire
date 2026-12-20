package com.mimiwire.app.service

import android.content.SharedPreferences
import com.mimiwire.app.audio.ReceiverBuffer
import com.mimiwire.app.audio.StreamAudioConfig
import com.mimiwire.app.crypto.LinkFraming

internal enum class ThemeMode { SYSTEM, LIGHT, DARK }
internal enum class SeedPalette { IRIS, BAY, TEAL, CORAL }
internal enum class MotionStyle { PLAYFUL, STANDARD, OFF }
internal enum class CardCornerStyle { SHARP, DEFAULT, ROUNDED }
internal enum class RootStatus { UNKNOWN, CHECKING, GRANTED, UNAVAILABLE_OR_DENIED }
internal enum class S1CaptureMode { STANDARD, ROOT, NONE }
internal enum class S1PauseReason { WAITING_STANDARD_AUTH, PC_PLAYBACK }
internal enum class MicBlockReason { RECORD_AUDIO, FOREGROUND_REQUIRED }

private val customizedOems = setOf(
    "oppo", "oneplus", "realme", "xiaomi", "redmi", "poco", "vivo", "iqoo",
    "huawei", "honor", "meizu", "nubia", "zte",
)
private val stockRomMarkers = listOf("lineage", "aosp", "pixelexperience", "crdroid", "evolution", "derpfest", "paranoid")
private val oemWordSeparator = Regex("[^a-z0-9]+")

internal fun defaultUseDynamicColor(sdkInt: Int, manufacturer: String, brand: String, display: String, fingerprint: String): Boolean {
    if (sdkInt < 31) return false
    val oemWords = "$manufacturer $brand".lowercase().split(oemWordSeparator)
    val build = "$display $fingerprint"
    return oemWords.none { it in customizedOems } || stockRomMarkers.any { build.contains(it, ignoreCase = true) }
}

internal data class UiPreferences(
    val themeMode: ThemeMode = ThemeMode.SYSTEM,
    val useDynamicColor: Boolean = false,
    val seedPalette: SeedPalette = SeedPalette.IRIS,
    val showBrandDecoration: Boolean = true,
    val preferRootCapture: Boolean = false,
    val motionStyle: MotionStyle = MotionStyle.PLAYFUL,
    val showCardBorder: Boolean = true,
    val cardCornerStyle: CardCornerStyle = CardCornerStyle.ROUNDED,
    val hideBackgroundGuide: Boolean = false,
    val onboardingCompleted: Boolean = false,
)

private const val ONBOARDING_COMPLETED = "onboarding_completed"

internal class UiPreferenceStore(
    private val prefs: SharedPreferences,
    sdkInt: Int,
    manufacturer: String = "",
    brand: String = "",
    display: String = "",
    fingerprint: String = "",
) {
    private val dynamicColorDefault = defaultUseDynamicColor(sdkInt, manufacturer, brand, display, fingerprint)

    fun read(hasPairedPeers: Boolean = false) = UiPreferences(
        themeMode = readEnum("theme_mode", ThemeMode.SYSTEM),
        useDynamicColor = if (prefs.contains("use_dynamic_color")) prefs.getBoolean("use_dynamic_color", dynamicColorDefault)
            else prefs.getBoolean("dynamic_color", dynamicColorDefault),
        seedPalette = readEnum("seed_palette", SeedPalette.IRIS),
        showBrandDecoration = prefs.getBoolean("brand_decoration", true),
        preferRootCapture = prefs.getBoolean("prefer_root_capture", false),
        motionStyle = readEnum("motion_style", MotionStyle.PLAYFUL),
        showCardBorder = prefs.getBoolean("show_card_border", true),
        cardCornerStyle = readEnum("card_corner_style", CardCornerStyle.ROUNDED),
        hideBackgroundGuide = prefs.getBoolean("hide_background_guide", false),
        onboardingCompleted = readOnboardingCompleted(hasPairedPeers),
    )

    private fun readOnboardingCompleted(hasPairedPeers: Boolean): Boolean {
        if (prefs.getBoolean(ONBOARDING_COMPLETED, false)) return true
        val hasLegacySettings = !prefs.contains(ONBOARDING_COMPLETED) && prefs.all.isNotEmpty()
        if (!hasPairedPeers && !hasLegacySettings) return false
        prefs.edit().putBoolean(ONBOARDING_COMPLETED, true).apply()
        return true
    }

    fun write(value: UiPreferences) {
        prefs.edit()
            .putString("theme_mode", value.themeMode.name)
            .putBoolean("use_dynamic_color", value.useDynamicColor)
            .putString("seed_palette", value.seedPalette.name)
            .putBoolean("brand_decoration", value.showBrandDecoration)
            .putBoolean("prefer_root_capture", value.preferRootCapture)
            .putString("motion_style", value.motionStyle.name)
            .putBoolean("show_card_border", value.showCardBorder)
            .putString("card_corner_style", value.cardCornerStyle.name)
            .putBoolean("hide_background_guide", value.hideBackgroundGuide)
            .putBoolean(ONBOARDING_COMPLETED, value.onboardingCompleted)
            .apply()
    }

    fun readPreset(): AudioPresetId? =
        if (prefs.contains("selected_preset")) readEnum("selected_preset", AudioPresetId.BALANCED) else null

    fun writePreset(value: AudioPresetId) {
        prefs.edit().putString("selected_preset", value.name).apply()
    }

    private inline fun <reified T : Enum<T>> readEnum(key: String, default: T): T {
        val name = prefs.getString(key, null)
        return enumValues<T>().firstOrNull { it.name == name } ?: default
    }
}

internal enum class AudioPresetId(val buffer: ReceiverBuffer) {
    LOW_LATENCY(ReceiverBuffer(20, 20, 60)),
    BALANCED(ReceiverBuffer(40, 20, 120)),
    HIGH_FIDELITY(ReceiverBuffer(60, 20, 160)),
    PCM(ReceiverBuffer(30, 20, 80)),
    BLUETOOTH(ReceiverBuffer(140, 100, 240));

    fun config(framing: LinkFraming, bluetooth: Boolean): StreamAudioConfig {
        val red = if (framing == LinkFraming.UDP) 1 else 0
        return when (this) {
            LOW_LATENCY -> StreamAudioConfig(opusApp = "lowdelay",
                frameMs = if (bluetooth) 20 else if (red == 1) 10 else 5, bitrateKbps = 112, redDepth = red)
            BALANCED -> if (bluetooth) StreamAudioConfig.BLUETOOTH_DEFAULT else StreamAudioConfig.forLink(framing)
            HIGH_FIDELITY -> StreamAudioConfig(frameMs = 20, bitrateKbps = 320, redDepth = red)
            PCM -> if (bluetooth) StreamAudioConfig.BLUETOOTH_DEFAULT
                else StreamAudioConfig(codec = "pcm16", frameMs = 5, redDepth = 0)
            BLUETOOTH -> StreamAudioConfig.BLUETOOTH_DEFAULT
        }
    }
}
