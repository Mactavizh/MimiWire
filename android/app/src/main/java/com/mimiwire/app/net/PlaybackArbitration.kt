package com.mimiwire.app.net

import com.mimiwire.app.audio.RootSubmixAudioSource
import com.mimiwire.app.service.CaptureSession
import kotlin.concurrent.thread

internal const val ROOT_PLAYBACK_QUIET_MS = 3_000L

/** All local mutations are made under the server lock. */
internal class PlaybackArbitration<T>(private val sessionGeneration: Long, private val elapsedMs: () -> Long) {
    private val pending = mutableMapOf<Int, T>()
    val hasPending: Boolean get() = pending.isNotEmpty()
    private var localQuietSince: Long? = elapsedMs()
    var captureSession = CaptureSession(sessionGeneration, 0)
        private set
    var rootRecoveryArmed = false

    fun stopS1() {
        rootRecoveryArmed = false
        captureSession = captureSession.copy(stopRevision = captureSession.stopRevision + 1)
    }

    fun enqueue(streamId: Int, intent: T) {
        pending[streamId] = intent
        localQuietSince = null
    }

    fun cancel(streamId: Int): Boolean = pending.remove(streamId) != null

    fun takePending(generation: Long, rootCaptureActive: Boolean): List<Pair<Int, T>> {
        if (generation != sessionGeneration || rootCaptureActive) return emptyList()
        return pending.toList().also { pending.clear() }
    }

    fun update(active: Boolean) {
        if (active || hasPending) localQuietSince = null
        else if (localQuietSince == null) localQuietSince = elapsedMs()
    }

    fun recoveryDue(active: Boolean, release: PlaybackReleases.Snapshot): Boolean {
        if (!rootRecoveryArmed || active || hasPending || release.closing != 0) return false
        val quietSince = localQuietSince ?: return false
        return elapsedMs() - maxOf(quietSince, release.lastReleasedElapsedMs) >= ROOT_PLAYBACK_QUIET_MS
    }
}

/** Closing players can outlive their server, so both the count and final release time are shared. */
internal class PlaybackReleases(private val elapsedMs: () -> Long) {
    data class Snapshot(val closing: Int, val lastReleasedElapsedMs: Long)

    private var closing = 0
    private var lastReleasedElapsedMs = 0L

    @Synchronized fun begin() { closing++ }
    @Synchronized fun complete() {
        check(closing > 0)
        if (--closing == 0) lastReleasedElapsedMs = elapsedMs()
    }
    @Synchronized fun snapshot() = Snapshot(closing, lastReleasedElapsedMs)
}

/** Holds the exclusive route across server recreation, including while su is stopping. */
internal class RootCaptureSlot {
    @Volatile private var source: RootSubmixAudioSource? = null
    private var releasing = false
    val occupied: Boolean get() = source != null

    @Synchronized fun acquire(input: RootSubmixAudioSource): Boolean {
        if (occupied) return false
        source = input
        return true
    }

    @Synchronized fun release(input: RootSubmixAudioSource, onReleaseChecked: () -> Unit) {
        check(source === input && !releasing)
        releasing = true
        thread(name = "mw-root-release", isDaemon = true) {
            try {
                input.close()
            } finally {
                onReleaseChecked()
            }
        }
    }

    @Synchronized fun completeRelease(): Boolean {
        if (!releasing || source?.isReleased != true) return false
        releasing = false
        source = null
        return true
    }
}
