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
    fun getLegacyPendingVolume(): Int = -1
    fun clearLegacyPendingVolume(): Boolean = true
}

internal class SourceMuteCoordinator(private val backend: VolumeBackend) {
    @Volatile private var ownedMute: Boolean = false
    private var savedBaselineIsoVol: Int = -1
    private var pendingCleanupFailed: Boolean = false
    val isMuted: Boolean get() = ownedMute
    val hasLegacyPending: Boolean get() = backend.getLegacyPendingVolume() > 0
    var lastHint: String? = null
        private set

    fun apply(wantMute: Boolean, playbackActive: Boolean) {
        lastHint = null
        if (!wantMute) {
            val wasOwned = ownedMute
            ownedMute = false
            savedBaselineIsoVol = -1
            backend.setPlaybackIsolation(false)
            if (wasOwned) restoreUnmute()
            else if (pendingCleanupFailed) clearPendingTracked()
            return
        }
        if (playbackActive && !backend.supportsIsolation()) {
            val wasOwned = ownedMute
            ownedMute = false
            savedBaselineIsoVol = -1
            if (wasOwned) restoreUnmute()
            backend.setPlaybackIsolation(false)
            lastHint = "双向回放中：当前系统不支持独立静音手机媒体"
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
            hintIfIsolatedVolumeIsZero(afterIso)
            return
        }

        if (pendingCleanupFailed) {
            clearPendingTracked()
            if (pendingCleanupFailed) {
                backend.setPlaybackIsolation(false)
                lastHint = "上次恢复记录尚未清理完成，已跳过静音"
                return
            }
        }

        // Finish any deferred v1.0 legacy volume restore or v1.1 unmute before taking new ownership.
        if (!reconcileLegacyPending() || (backend.hasPendingUnmute() && !restoreUnmute())) {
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
            lastHint = "无法切换独立播放通道，双向模式已跳过静音"
            return
        }
        if (!playbackActive) backend.setPlaybackIsolation(false)

        val beforeIso = if (backend.supportsIsolation()) backend.getIsolatedVolume() else -1
        try {
            backend.savePendingUnmute()
            pendingCleanupFailed = false
        } catch (_: IllegalStateException) {
            backend.setPlaybackIsolation(false)
            lastHint = "无法保存静音状态，已跳过静音"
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
            lastHint = "当前系统将独立播放通道与媒体音量联动，双向模式已跳过静音"
            return
        }
        ownedMute = true
        savedBaselineIsoVol = beforeIso
        hintIfIsolatedVolumeIsZero(afterIso)
    }

    fun reconcilePending() {
        if (ownedMute) return
        if (!reconcileLegacyPending()) return
        if (pendingCleanupFailed) {
            clearPendingTracked()
            if (pendingCleanupFailed) return
        }
        if (!backend.hasPendingUnmute()) return
        if (restoreUnmute()) lastHint = null
    }

    fun confirmRestoreLegacyPending(): Boolean {
        val legacy = backend.getLegacyPendingVolume()
        if (legacy < 0) {
            lastHint = null
            return true
        }
        val target = legacy.coerceIn(0, backend.getMusicMaxVolume())
        if (target == 0) return dismissLegacyPending()
        try {
            backend.restoreLegacyMusicVolume(target)
        } catch (_: SecurityException) {
            lastHint = "Android 未允许恢复媒体音量，返回前台后将重试"
            return false
        } catch (_: IllegalStateException) {
            lastHint = "Android 17 限制后台恢复媒体音量，返回前台后将重试"
            return false
        }
        if (backend.getMusicVolume() == target) {
            val cleared = backend.clearLegacyPendingVolume()
            lastHint = if (cleared) null else "旧版恢复记录清理失败，请重试"
            return cleared
        }
        lastHint = "Android 17 限制后台恢复媒体音量，返回前台后将重试"
        return false
    }

    fun dismissLegacyPending(): Boolean {
        val cleared = backend.clearLegacyPendingVolume()
        if (cleared) lastHint = null
        else lastHint = "旧版恢复记录清理失败，请重试"
        return cleared
    }

    private fun reconcileLegacyPending(): Boolean {
        val legacy = backend.getLegacyPendingVolume()
        if (legacy < 0) return true
        val target = legacy.coerceIn(0, backend.getMusicMaxVolume())
        if (target == 0) {
            val cleared = backend.clearLegacyPendingVolume()
            if (!cleared) lastHint = "上次恢复记录尚未清理完成，返回前台后将重试"
            return cleared
        }
        // A v1.0 record has no route identity: never write it automatically (even if the active route is 0,
        // it may be a silenced headset rather than the original speaker). Require explicit user confirmation.
        lastHint = "检测到旧版 MimiWire 音量恢复记录（原音量 $target），请确认当前输出设备后选择恢复或清除"
        return false
    }

    private fun rollbackActiveMute(hint: String) {
        ownedMute = false
        savedBaselineIsoVol = -1
        restoreUnmute()
        backend.setPlaybackIsolation(false)
        lastHint = hint
    }

    private fun restoreUnmute(): Boolean {
        if (!backend.isMusicMuted()) {
            return clearPendingTracked()
        }
        try {
            backend.unmuteMusic()
        } catch (_: SecurityException) {
            lastHint = "Android 未允许恢复媒体音量，返回前台后将重试"
            return false
        } catch (_: IllegalStateException) {
            lastHint = "Android 17 限制后台恢复媒体音量，返回前台后将重试"
            return false
        }
        if (!backend.isMusicMuted()) {
            return clearPendingTracked()
        }
        lastHint = "Android 17 限制后台恢复媒体音量，返回前台后将重试"
        return false
    }

    private fun clearPendingTracked(): Boolean {
        val cleared = backend.clearPendingUnmute()
        pendingCleanupFailed = !cleared
        return cleared
    }

    private fun muteFailed(playbackActive: Boolean, hint: String) {
        clearPendingTracked()
        if (playbackActive) backend.setPlaybackIsolation(false)
        lastHint = hint
    }

    private fun hintIfIsolatedVolumeIsZero(volume: Int) {
        if (volume == 0) {
            lastHint = "提示：手机独立音频通道当前音量为 0，如听不到电脑声音请按音量键调高或拉高电脑音量滑块"
        }
    }
}
