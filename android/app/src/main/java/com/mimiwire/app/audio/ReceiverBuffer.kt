package com.mimiwire.app.audio

internal data class ReceiverBuffer(
    val targetBufMs: Int,
    val minBufMs: Int,
    val maxBufMs: Int,
    val adaptive: Boolean = true,
) {
    fun forTransport(bluetooth: Boolean): ReceiverBuffer {
        // The native receiver accepts at most 4000 ms. Preserve a deeper local target.
        val target = targetBufMs.coerceIn(if (bluetooth) 140 else 1, 4000)
        return copy(
            targetBufMs = target,
            minBufMs = minBufMs.coerceIn(if (bluetooth) 100 else 0, target),
            maxBufMs = maxBufMs.coerceIn(maxOf(target, if (bluetooth) 240 else 0), 4000),
        )
    }
}

/** Control publishes immutable settings. Only the DSP worker reads and advances applied. */
internal class ReceiverBufferUpdates(initial: ReceiverBuffer, private val update: (ReceiverBuffer) -> Unit) {
    @Volatile private var requested = initial
    private var applied = initial

    fun request(buffer: ReceiverBuffer) {
        requested = buffer
    }

    fun applyPending() {
        val next = requested
        if (next == applied) return
        update(next)
        applied = next
    }
}
