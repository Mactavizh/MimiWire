package com.mimiwire.app.service

import com.mimiwire.app.net.ShareStatus
import java.util.UUID

internal data class CaptureSession(val generation: Long, val stopRevision: Long)
internal data class S1StartIntent(val session: CaptureSession, val id: Long)
internal data class ProjectionRequest(val requestId: String, val intent: S1StartIntent) {
    val sessionGeneration: Long get() = intent.session.generation
}
internal data class ConsentRejection(val session: CaptureSession, val status: ShareStatus)

/** Service main thread owns both the desired S1 and its one-use consent request. */
internal class CaptureIntents {
    private var nextId = 0L
    var current: S1StartIntent? = null
        private set
    var request: ProjectionRequest? = null
        private set
    @Volatile private var acceptedProjection: ProjectionRequest? = null
    private var rootRecoveryIntent: S1StartIntent? = null
    private var waitingForRootCheck = false

    fun start(session: CaptureSession): S1StartIntent =
        S1StartIntent(session, ++nextId).also { clear(); current = it }

    fun requestConsent(): ProjectionRequest? = current?.let { intent ->
        if (request != null || waitingForRootCheck) null
        else ProjectionRequest(UUID.randomUUID().toString(), intent).also { request = it }
    }

    fun waitForRootCheck() { waitingForRootCheck = true }

    fun finishRootCheck(session: CaptureSession?): S1StartIntent? {
        if (!waitingForRootCheck) return null
        waitingForRootCheck = false
        return current?.takeIf { it.session == session }
    }

    fun matches(requestId: String, session: CaptureSession?): Boolean =
        request?.let { it.requestId == requestId && it.intent == current && it.intent.session == session } == true

    private fun take(requestId: String, session: CaptureSession?): ProjectionRequest? =
        request.takeIf { matches(requestId, session) }?.also { request = null }

    fun accept(requestId: String, session: CaptureSession?): ProjectionRequest? =
        take(requestId, session)?.also { acceptedProjection = it }

    fun canStartProjection(request: ProjectionRequest) = acceptedProjection === request

    fun reject(requestId: String, session: CaptureSession?): ConsentRejection? {
        val request = take(requestId, session) ?: return null
        clear()
        return ConsentRejection(request.intent.session, ShareStatus(null, "stopped", "consent_denied"))
    }

    fun armRootRecovery() { rootRecoveryIntent = current }
    fun cancelRootRecovery() { rootRecoveryIntent = null }

    fun rootRecoverySession(session: CaptureSession?, preferred: Boolean, status: RootStatus): CaptureSession? =
        session?.takeIf { preferred && status == RootStatus.GRANTED &&
            rootRecoveryIntent != null && rootRecoveryIntent == current && rootRecoveryIntent?.session == it }

    fun cancelConsent() {
        request = null
        acceptedProjection = null
    }

    fun stopForPeer(stop: CaptureSession): CaptureSession? {
        val session = current?.session ?: return null
        if (session.generation != stop.generation || session.stopRevision >= stop.stopRevision) return null
        clear()
        return session
    }

    fun clear() {
        cancelConsent()
        current = null
        waitingForRootCheck = false
        cancelRootRecovery()
    }
}
