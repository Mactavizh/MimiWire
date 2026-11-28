package com.mimiwire.spike

import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothServerSocket
import android.bluetooth.BluetoothSocket
import android.os.SystemClock
import org.json.JSONObject
import java.io.DataInputStream
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.locks.LockSupport
import kotlin.concurrent.thread
import kotlin.math.ceil
import kotlin.math.min

internal class RfcommServer(
    private val adapter: BluetoothAdapter,
    private val durationSeconds: Int,
    private val finished: (RfcommServer, String) -> Unit,
) {
    private var listener: BluetoothServerSocket? = null
    private var client: BluetoothSocket? = null
    @Volatile private var end: End? = null
    private val expired = AtomicLong()
    private val writeTimes = mutableListOf<Double>()
    private var txMaxGap: Double? = null
    private var rxMaxGap: Double? = null
    private var rxFrames = 0L
    private var rxControls = 0L
    private var packetSize: Int? = null

    fun start() {
        thread(name = "mw-rfcomm") {
            try {
                listen()
            } catch (error: Exception) {
                finish("server_error", error.toString())
            } finally {
                finish("stopped")
                val outcome = checkNotNull(end)
                writeTimes.sort()
                logJson(event("rfcomm_summary")
                    .put("duration_s", durationSeconds)
                    .put("stop_reason", outcome.reason)
                    .put("error", outcome.error ?: JSONObject.NULL)
                    .put("max_transmit_packet_size", packetSize ?: JSONObject.NULL)
                    .put("tx_frames", writeTimes.size)
                    .put("rx_frames", rxFrames)
                    .put("rx_control_frames", rxControls)
                    .put("max_gap_ms", txMaxGap ?: JSONObject.NULL)
                    .put("rx_max_gap_ms", rxMaxGap ?: JSONObject.NULL)
                    .put("write_block_p50_ms", percentile(0.50))
                    .put("write_block_p95_ms", percentile(0.95))
                    .put("write_block_p99_ms", percentile(0.99))
                    .put("tx_dropped_expired", expired.get()))
                finished(this, outcome.error?.let { "Error: $it" }
                    ?: "Stopped · ${writeTimes.size} sent / $rxFrames received")
            }
        }
    }

    fun stop() = finish("command_stop")

    private fun listen() {
        val server = adapter.listenUsingRfcommWithServiceRecord("MimiWireSpike", SERVICE_ID)
        synchronized(this) {
            if (end != null) {
                server.close()
                return
            }
            listener = server
            SpikeState.bluetooth.value = "Listening for RFCOMM"
        }
        logJson(event("rfcomm_listening").put("uuid", SERVICE_ID.toString()))
        val connection = server.accept()
        synchronized(this) {
            if (end != null) {
                connection.close()
                return
            }
            client = connection
            server.close()
            listener = null
        }
        packetSize = connection.maxTransmitPacketSize
        logJson(event("rfcomm_connected").put("max_transmit_packet_size", packetSize)
            .put("duration_s", durationSeconds))
        SpikeState.bluetooth.value = "Connected · MTU $packetSize B · ${durationSeconds}s"
        stream(connection, checkNotNull(packetSize))
    }

    private fun stream(socket: BluetoothSocket, maxPacket: Int) {
        val pending = ArrayBlockingQueue<Frame>(16)
        val start = nowNs()
        val reader = thread(name = "mw-rfcomm-read") {
            try {
                readFrames(socket)
            } catch (error: IOException) {
                finish("read_error", error.toString())
            }
        }
        val writer = thread(name = "mw-rfcomm-write") {
            try {
                writeFrames(socket, pending, maxPacket)
            } catch (error: IOException) {
                finish("write_error", error.toString())
            }
        }
        try {
            for (seq in 0 until durationSeconds * 50) {
                if (end != null) break
                val scheduled = start + seq * FRAME_NS
                waitUntil(scheduled)
                if (end != null) break
                val deadline = scheduled + DEADLINE_NS
                val remaining = deadline - nowNs()
                if (remaining < 0 || !pending.offer(Frame(seq, deadline), remaining, TimeUnit.NANOSECONDS)) {
                    expired.incrementAndGet()
                }
            }
            waitUntil(start + durationSeconds * 1_000_000_000L)
        } finally {
            finish("duration_elapsed")
            reader.join()
            writer.join()
        }
    }

    private fun readFrames(socket: BluetoothSocket) {
        val input = DataInputStream(socket.inputStream)
        val payload = ByteArray(65_535)
        var lastReceived = 0L
        while (end == null) {
            val low = input.read()
            if (low < 0) {
                finish("peer_disconnected")
                return
            }
            val size = low or (input.readUnsignedByte() shl 8)
            if (size == 0) throw IOException("Empty RFCOMM frame")
            input.readFully(payload, 0, size)
            if (size == PAYLOAD_BYTES) {
                val received = nowNs()
                rxMaxGap = updateGap(rxMaxGap, lastReceived, received)
                lastReceived = received
                rxFrames++
            } else {
                rxControls++
            }
        }
    }

    private fun writeFrames(socket: BluetoothSocket, pending: ArrayBlockingQueue<Frame>, maxPacket: Int) {
        val output = socket.outputStream
        val bytes = ByteArray(2 + PAYLOAD_BYTES)
        val frame = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
        frame.putShort(0, PAYLOAD_BYTES.toShort())
        val chunkSize = if (maxPacket > 0) maxPacket else bytes.size
        var lastWritten = 0L

        while (end == null) {
            val item = pending.poll(20, TimeUnit.MILLISECONDS) ?: continue
            val writeAt = nowNs()
            if (end != null) break
            if (writeAt > item.deadline) {
                expired.incrementAndGet()
                continue
            }
            frame.putInt(2, item.seq)
            frame.putLong(6, writeAt / 1_000)
            for (offset in bytes.indices step chunkSize) {
                output.write(bytes, offset, min(chunkSize, bytes.size - offset))
            }
            val written = nowNs()
            writeTimes += toMs(written - writeAt)
            txMaxGap = updateGap(txMaxGap, lastWritten, written)
            lastWritten = written
        }
    }

    @Synchronized
    private fun finish(reason: String, error: String? = null) {
        if (end != null) return
        end = End(reason, error)
        runCatching { client?.close() }
        runCatching { listener?.close() }
    }

    private fun waitUntil(target: Long) {
        while (end == null) {
            val left = target - nowNs()
            if (left <= 0) return
            LockSupport.parkNanos(min(left, FRAME_NS))
        }
    }

    private fun percentile(p: Double): Any =
        if (writeTimes.isEmpty()) JSONObject.NULL else writeTimes[ceil(p * writeTimes.size).toInt() - 1]

    private fun updateGap(maxGap: Double?, previous: Long, current: Long): Double? =
        if (previous == 0L) maxGap else maxOf(maxGap ?: 0.0, toMs(current - previous))

    private fun nowNs() = SystemClock.elapsedRealtimeNanos()
    private fun toMs(nanos: Long) = nanos / 1_000_000.0

    private data class Frame(val seq: Int, val deadline: Long)
    private data class End(val reason: String, val error: String?)

    private companion object {
        const val PAYLOAD_BYTES = 280
        const val FRAME_NS = 20_000_000L
        const val DEADLINE_NS = 60_000_000L
        val SERVICE_ID: UUID = UUID.fromString("7b5c9f10-4d3a-4e82-9a1b-6c8f3e2d1a09")
    }
}
