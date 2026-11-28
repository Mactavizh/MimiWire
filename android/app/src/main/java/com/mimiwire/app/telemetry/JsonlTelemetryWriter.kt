package com.mimiwire.app.telemetry

import android.util.Log
import com.mimiwire.app.audio.CaptureMeter
import com.mimiwire.app.audio.ReceiverStats
import com.mimiwire.app.net.LinkStats
import org.json.JSONObject
import java.io.File
import java.time.Instant
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import kotlin.math.log10

internal class JsonlTelemetryWriter(directory: File) : AutoCloseable {
    private val file = File(directory, "mimiwire_android.jsonl")
    private val writer = ThreadPoolExecutor(1, 1, 0, TimeUnit.SECONDS, ArrayBlockingQueue(32),
        { work -> Thread(work, "mw-telemetry").apply { isDaemon = true } },
        ThreadPoolExecutor.DiscardOldestPolicy())

    fun state(category: String, from: String, to: String, detail: String) {
        if (from == to) return
        append(record("state_change").put("category", category).put("from", from).put("to", to).put("detail", detail))
    }

    fun metrics(stats: LinkStats, meter: CaptureMeter, streamId: Int, receiver: ReceiverStats? = null) {
        append(record("metrics").put("session_id", stats.sessionId).put("transport", stats.mode.telemetry)
            .put("stream_id", streamId).put("cfg_epoch", stats.epoch)
            .put("rtt_ms", if (stats.rttUs < 0) JSONObject.NULL else stats.rttUs / 1000.0)
            .put("jitter_ms", receiver?.jitterMs ?: 0.0).put("target_buf_ms", receiver?.targetBufMs ?: 0.0)
            .put("actual_buf_ms", receiver?.actualBufMs ?: 0.0).put("drift_ppm", receiver?.driftPpm ?: 0.0)
            .put("resample_ratio", receiver?.resampleRatio ?: 1.0)
            .put("rx_packets", receiver?.rxPackets ?: 0).put("rx_late_packets", receiver?.rxLatePackets ?: 0)
            .put("rx_lost_packets", receiver?.rxLostPackets ?: 0).put("red_recovered", receiver?.redRecovered ?: 0)
            .put("plc_frames", receiver?.plcFrames ?: 0).put("underruns", receiver?.underruns ?: 0)
            .put("overruns", receiver?.overruns ?: 0)
            .put("tx_packets", stats.sent).put("tx_dropped_expired", stats.expired)
            .put("tx_dropped_queue", stats.queueDrops).put("tx_write_block_p99_ms", stats.writeP99Ms)
            .put("auth_failures", stats.authFailures).put("replays_dropped", stats.replayDrops)
            .put("peak_l_dbfs", dbfs(meter.peakLeft)).put("peak_r_dbfs", dbfs(meter.peakRight)))
    }

    private fun record(event: String) = JSONObject().put("ts_utc", Instant.now().toString())
        .put("side", "android").put("event", event)

    private fun dbfs(peak: Float) = 20.0 * log10(peak.toDouble().coerceIn(0.000001, 1.0))

    private fun append(record: JSONObject) {
        val line = record.toString() + "\n"
        writer.execute {
            runCatching { file.appendText(line) }.onFailure { Log.w("MimiWire", "Telemetry write failed", it) }
        }
    }

    override fun close() { writer.shutdown() }
}
