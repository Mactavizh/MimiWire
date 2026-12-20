package com.mimiwire.app.service

internal interface VolumeBackend {
    fun getMusicVolume(): Int
    fun getMusicMaxVolume(): Int = 15
    fun isMusicMuted(): Boolean
    fun muteMusic()
    fun unmuteMusic()
    fun restoreLegacyMusicVolume(index: Int) {}
    fun supportsIsolation(): Boolean
    fun getIsolatedVolume(): Int
    fun isIsolatedMuted(): Boolean = false
    fun setPlaybackIsolation(isolated: Boolean): Boolean
    fun savePendingUnmute()
    fun clearPendingUnmute(): Boolean
    fun hasPendingUnmute(): Boolean
    fun isUnmuteCleanupOnly(): Boolean = false
    fun markUnmuteCleanupOnly() {}
    fun getLegacyPendingVolume(): Int = -1
    fun clearLegacyPendingVolume(): Boolean = true
}

internal class SourceMuteCoordinator(private val backend: VolumeBackend) {
    @Volatile private var ownedMute: Boolean = false
    private var savedBaselineIsoVol: Int = -1
    private var pendingCleanupFailed: Boolean = false
    val isMuted: Boolean get() = ownedMute
    val sourceMuteActive: Boolean get() = ownedMute && backend.isMusicMuted()
    val sourceMuteRestorePending: Boolean
        get() = !ownedMute && backend.hasPendingUnmute() && !cleanupOnly && backend.isMusicMuted()
    val sourceMuteCleanupPending: Boolean
        get() = !ownedMute && (cleanupOnly || (backend.hasPendingUnmute() && !backend.isMusicMuted()))
    private val cleanupOnly: Boolean get() = pendingCleanupFailed || backend.isUnmuteCleanupOnly()
    val legacyRestoreVolume: Int? get() = backend.getLegacyPendingVolume().takeIf { it >= 0 }
    val hasLegacyPending: Boolean get() = legacyRestoreVolume != null
    var legacyActionError: String? = null
        private set
    var sourceMuteInfoHint: String? = null
        private set
    private var restoreError: String? = null
    val lastHint: String? get() = when {
        sourceMuteRestorePending -> restoreError ?: "检测到上次未完成的手机静音记录。请确认当前输出设备后恢复声音，或清除记录并保持静音。"
        sourceMuteCleanupPending -> "静音记录尚未清理完成，返回前台后将重试"
        else -> legacyActionError
            ?: legacyRestoreVolume?.let { "检测到旧版 MimiWire 音量恢复记录（原音量 $it），请确认当前输出设备后选择恢复或清除" }
            ?: sourceMuteInfoHint
    }

    fun dashboard(state: Dashboard): Dashboard = state.copy(
        sourceMuteActive = sourceMuteActive,
        sourceMuteRestorePending = sourceMuteRestorePending,
        sourceMuteCleanupPending = sourceMuteCleanupPending,
        hasLegacyVolumeRecord = hasLegacyPending,
        legacyRestoreVolume = legacyRestoreVolume,
        legacyActionError = legacyActionError,
        sourceMuteInfoHint = sourceMuteInfoHint,
        sourceMuteHint = lastHint,
    )

    fun applyForCapture(mode: CaptureMode?, wantMute: Boolean, playbackActive: Boolean) {
        apply(wantMute && mode != CaptureMode.RootSubmix, playbackActive)
    }

    fun apply(wantMute: Boolean, playbackActive: Boolean) {
        sourceMuteInfoHint = null
        if (!ownedMute) {
            reconcilePending()
            if (cleanupOnly || backend.hasPendingUnmute()) {
                backend.setPlaybackIsolation(false)
                return
            }
        }
        if (!wantMute) {
            val wasOwned = ownedMute
            ownedMute = false
            savedBaselineIsoVol = -1
            backend.setPlaybackIsolation(false)
            if (wasOwned) restoreUnmute()
            return
        }
        if (playbackActive && !backend.supportsIsolation()) {
            val wasOwned = ownedMute
            ownedMute = false
            savedBaselineIsoVol = -1
            if (wasOwned) restoreUnmute()
            backend.setPlaybackIsolation(false)
            sourceMuteInfoHint = "双向回放中：当前系统不支持独立静音手机媒体"
            return
        }

        if (ownedMute) {
            if (!playbackActive) {
                backend.setPlaybackIsolation(false)
                return
            }
            if (!backend.setPlaybackIsolation(true)) {
                rollbackActiveMute("无法切换独立播放通道，双向模式已跳过静音")
                return
            }
            val afterIso = backend.getIsolatedVolume()
            if (savedBaselineIsoVol > 0 && (afterIso == 0 || backend.isIsolatedMuted())) {
                rollbackActiveMute("当前系统将独立播放通道与媒体音量联动，双向模式已跳过静音")
                return
            }
            if (afterIso == 0) rollbackActiveMute(ISOLATED_VOLUME_ZERO)
            return
        }

        if (hasLegacyPending) {
            backend.setPlaybackIsolation(false)
            return
        }

        // Do not take ownership of a media stream that is already muted or silenced.
        if (backend.isMusicMuted() || backend.getMusicVolume() == 0) {
            backend.setPlaybackIsolation(false)
            return
        }

        if (playbackActive && !backend.setPlaybackIsolation(true)) {
            backend.setPlaybackIsolation(false)
            sourceMuteInfoHint = "无法切换独立播放通道，双向模式已跳过静音"
            return
        }
        if (!playbackActive) backend.setPlaybackIsolation(false)

        val beforeIso = if (backend.supportsIsolation()) backend.getIsolatedVolume() else -1
        if (playbackActive && beforeIso == 0) {
            backend.setPlaybackIsolation(false)
            sourceMuteInfoHint = ISOLATED_VOLUME_ZERO
            return
        }
        try {
            backend.savePendingUnmute()
            pendingCleanupFailed = false
        } catch (_: IllegalStateException) {
            backend.setPlaybackIsolation(false)
            sourceMuteInfoHint = "无法保存静音状态，已跳过静音"
            return
        }
        try {
            backend.muteMusic()
        } catch (_: SecurityException) {
            muteFailed(playbackActive, "Android 未允许调整媒体音量")
            return
        } catch (_: IllegalStateException) {
            muteFailed(playbackActive, "Android 17 限制后台静音，请回到 MimiWire 前台再开启")
            return
        }
        if (!backend.isMusicMuted()) {
            muteFailed(playbackActive, "Android 17 限制后台静音，请回到 MimiWire 前台再开启")
            return
        }

        val afterIso = if (playbackActive) backend.getIsolatedVolume() else -1
        if (playbackActive && beforeIso > 0 && (afterIso == 0 || backend.isIsolatedMuted())) {
            restoreUnmute()
            backend.setPlaybackIsolation(false)
            sourceMuteInfoHint = "当前系统将独立播放通道与媒体音量联动，双向模式已跳过静音"
            return
        }
        ownedMute = true
        savedBaselineIsoVol = beforeIso
    }

    fun reconcilePending() {
        if (ownedMute) return
        // A persisted marker cannot distinguish our old mute from a later manual re-mute.
        if (cleanupOnly) clearPendingTracked()
        else if (backend.hasPendingUnmute() && !backend.isMusicMuted()) finishRestore()
    }

    fun confirmRestorePendingUnmute(): Boolean {
        if (ownedMute || !backend.hasPendingUnmute()) return false
        return if (cleanupOnly) clearPendingTracked() else restoreUnmute()
    }

    fun dismissPendingUnmute(): Boolean {
        if (ownedMute || !backend.hasPendingUnmute()) return false
        return finishRestore()
    }

    fun confirmRestoreLegacyPending(): Boolean {
        val legacy = backend.getLegacyPendingVolume()
        if (legacy < 0) {
            legacyActionError = null
            return true
        }
        val target = legacy.coerceIn(0, backend.getMusicMaxVolume())
        try {
            backend.restoreLegacyMusicVolume(target)
        } catch (_: SecurityException) {
            legacyActionError = "Android 未允许恢复媒体音量，请在前台重试"
            return false
        } catch (_: IllegalStateException) {
            legacyActionError = "Android 17 限制后台恢复媒体音量，请在前台重试"
            return false
        }
        if (backend.getMusicVolume() == target) {
            val cleared = backend.clearLegacyPendingVolume()
            legacyActionError = if (cleared) null else "旧版恢复记录清理失败，请重试"
            return cleared
        }
        legacyActionError = "媒体音量未恢复，请在前台重试"
        return false
    }

    fun dismissLegacyPending(): Boolean {
        val cleared = backend.clearLegacyPendingVolume()
        legacyActionError = if (cleared) null else "旧版恢复记录清理失败，请重试"
        return cleared
    }

    private fun rollbackActiveMute(hint: String) {
        ownedMute = false
        savedBaselineIsoVol = -1
        restoreUnmute()
        backend.setPlaybackIsolation(false)
        sourceMuteInfoHint = hint
    }

    private fun restoreUnmute(): Boolean {
        if (!backend.isMusicMuted()) {
            return finishRestore()
        }
        try {
            backend.unmuteMusic()
        } catch (_: SecurityException) {
            restoreError = "Android 未允许恢复媒体音量，请确认后重试"
            return false
        } catch (_: IllegalStateException) {
            restoreError = "Android 17 限制后台恢复媒体音量，请在前台确认后重试"
            return false
        }
        if (!backend.isMusicMuted()) {
            return finishRestore()
        }
        restoreError = "媒体仍处于静音状态，请确认后重试"
        return false
    }

    private fun finishRestore(): Boolean {
        backend.markUnmuteCleanupOnly()
        return clearPendingTracked()
    }

    private fun clearPendingTracked(): Boolean {
        val cleared = backend.clearPendingUnmute()
        pendingCleanupFailed = !cleared
        restoreError = null
        return cleared
    }

    private fun muteFailed(playbackActive: Boolean, hint: String) {
        restoreUnmute()
        if (playbackActive) backend.setPlaybackIsolation(false)
        sourceMuteInfoHint = hint
    }

    companion object {
        private const val ISOLATED_VOLUME_ZERO = "手机独立音频通道当前音量为 0，本次未静音"
    }
}
