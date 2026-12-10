package com.mimiwire.app.crypto

import java.util.concurrent.atomic.AtomicLong

internal class SasAuthorization(private val elapsedMs: () -> Long) {
    private val deadline = AtomicLong()
    val expiresAtElapsedMs: Long? get() = deadline.get().takeIf { it > elapsedMs() }

    fun open() { deadline.set(elapsedMs() + 120_000L) }

    fun consume(): Boolean = deadline.getAndSet(0L) > elapsedMs()
}
