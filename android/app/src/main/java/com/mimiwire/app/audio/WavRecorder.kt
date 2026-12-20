package com.mimiwire.app.audio

import java.io.Closeable
import java.io.File
import java.io.RandomAccessFile
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.locks.LockSupport
import kotlin.concurrent.thread
import kotlin.math.roundToInt

internal enum class WavRecordingState { IDLE, RECORDING, SAVING, SAVED, FAILED }

internal data class WavRecordingResult(
    val recordingId: Long,
    val path: String?,
    val error: String?,
    val droppedChunks: Long = 0,
    val reachedSizeLimit: Boolean = false,
    val warning: String? = null,
)

internal data class WavRecordingStatus(
    val recordingId: Long = 0,
    val recordingStartedElapsedMs: Long? = null,
    val state: WavRecordingState = WavRecordingState.IDLE,
    val path: String? = null,
    val error: String? = null,
    val droppedChunks: Long = 0,
    val reachedSizeLimit: Boolean = false,
    val warning: String? = null,
) {
    fun saving(id: Long): WavRecordingStatus =
        if (id == recordingId && state == WavRecordingState.RECORDING) copy(state = WavRecordingState.SAVING) else this

    fun completed(result: WavRecordingResult): WavRecordingStatus =
        if (result.recordingId != recordingId ||
            (state != WavRecordingState.RECORDING && state != WavRecordingState.SAVING)) this
        else copy(
            state = if (result.path != null) WavRecordingState.SAVED else WavRecordingState.FAILED,
            path = result.path,
            error = result.error,
            droppedChunks = result.droppedChunks,
            reachedSizeLimit = result.reachedSizeLimit,
            warning = result.warning,
        )
}

internal class WavRecorder(
    private val file: File,
    private val sampleRate: Int = 48_000,
    private val channels: Int = 2,
    val recordingId: Long = 0,
    val recordingStartedElapsedMs: Long = TimeUnit.NANOSECONDS.toMillis(System.nanoTime()),
    maxFileBytes: Long = MAX_FILE_BYTES,
    private val openOutput: (File) -> RandomAccessFile = { RandomAccessFile(it, "rw") },
    private val onSaving: (Long) -> Unit = {},
    private val onFinished: (WavRecordingResult) -> Unit = {},
) : Closeable {
    init {
        require(channels in 1..Short.MAX_VALUE / Short.SIZE_BYTES)
        require(sampleRate in 1..Int.MAX_VALUE / (channels * Short.SIZE_BYTES))
        require(maxFileBytes in (HEADER_BYTES + channels * Short.SIZE_BYTES).toLong()..MAX_FILE_BYTES)
    }

    private val frameBytes = channels * Short.SIZE_BYTES
    private val chunkSamples = BLOCK_FRAMES * channels
    private val dataLimit = (maxFileBytes - HEADER_BYTES) / frameBytes * frameBytes
    private var reachedSizeLimit = false
    // Preallocated single-producer/single-consumer queue. The cursors publish completed slots.
    private val chunks = Array(64) { ByteArray(chunkSamples * Short.SIZE_BYTES) }
    private val lengths = IntArray(chunks.size)
    @Volatile private var readIndex = 0L
    @Volatile private var writeIndex = 0L
    @Volatile private var producerBusy = false
    @Volatile var isRecording = true
        private set
    @Volatile var bytesWritten = 0L
        private set
    @Volatile var droppedChunks = 0L
        private set
    @Volatile var failure: Exception? = null
        private set
    val filePath: String = file.absolutePath
    init { activePaths.add(filePath) }
    private val writer = thread(name = "mw-wav-writer", isDaemon = true) { writeFile() }

    /** Called only by the playback render thread. Copies samples before they are reused. */
    fun offerPcmFloat(samples: FloatArray, sampleCount: Int) {
        if (!isRecording) return
        require(sampleCount in 0..samples.size && sampleCount % channels == 0)
        producerBusy = true
        try {
            if (!isRecording) return
            var offset = 0
            while (offset < sampleCount) {
                val next = writeIndex
                if (next - readIndex == chunks.size.toLong()) {
                    droppedChunks += (sampleCount - offset - 1) / chunkSamples + 1
                    break
                }
                val slot = (next % chunks.size).toInt()
                val bytes = chunks[slot]
                val count = minOf(chunkSamples, sampleCount - offset)
                for (i in 0 until count) {
                    val sample = samples[offset + i]
                    val pcm = if (sample.isNaN()) 0 else
                        (sample.coerceIn(-1f, 1f) * 32768f).roundToInt().coerceIn(-32768, 32767)
                    bytes[2 * i] = pcm.toByte()
                    bytes[2 * i + 1] = (pcm shr 8).toByte()
                }
                lengths[slot] = count * Short.SIZE_BYTES
                writeIndex = next + 1
                offset += count
            }
        } finally {
            producerBusy = false
            LockSupport.unpark(writer)
        }
    }

    fun stop() {
        isRecording = false
        LockSupport.unpark(writer)
    }

    override fun close() {
        stop()
        joinWorkers(writer)
    }

    private fun writeFile() {
        try {
            file.parentFile?.mkdirs()
            check(file.createNewFile()) { "WAV file already exists: $filePath" }
            openOutput(file).use { output ->
                output.write(header())
                try {
                    drain(output)
                } catch (error: Exception) {
                    failure = error
                } finally {
                    isRecording = false
                    onSaving(recordingId)
                    // Salvage complete frames even after a short write. Keep the first failure.
                    runCatching {
                        output.setLength(HEADER_BYTES + bytesWritten)
                        output.seek(4)
                        output.writeInt(Integer.reverseBytes((36 + bytesWritten).toInt()))
                        output.seek(40)
                        output.writeInt(Integer.reverseBytes(bytesWritten.toInt()))
                        output.fd.sync()
                    }.onFailure { if (failure == null) throw it }
                }
            }
        } catch (error: Exception) {
            failure = failure ?: error
        } finally {
            isRecording = false
            activePaths.remove(filePath)
        }
        val error = failure
        val warning = when {
            error != null -> null
            reachedSizeLimit && droppedChunks > 0 ->
                "已达到 2 GB 文件上限，录音已截断保存，另有 $droppedChunks 个音频块因写入繁忙而缺失"
            reachedSizeLimit -> "已达到 2 GB 文件上限，录音已自动停止并截断保存"
            droppedChunks > 0 -> "已保存，但有 $droppedChunks 个音频块因写入繁忙而缺失"
            else -> null
        }
        onFinished(WavRecordingResult(recordingId, filePath.takeIf { error == null },
            error?.let { it.message ?: "无法写入 WAV 文件" }, droppedChunks, reachedSizeLimit, warning))
    }

    private fun drain(output: RandomAccessFile) {
        while (true) {
            val next = readIndex
            if (next != writeIndex) {
                val slot = (next % chunks.size).toInt()
                val count = minOf(lengths[slot].toLong(), dataLimit - bytesWritten).toInt()
                if (count > 0) {
                    output.write(chunks[slot], 0, count)
                    bytesWritten += count
                }
                if (bytesWritten == dataLimit) {
                    reachedSizeLimit = true
                    isRecording = false
                }
                readIndex = next + 1
            } else if (!isRecording && !producerBusy && next == writeIndex) {
                return
            } else {
                LockSupport.park()
            }
        }
    }

    private fun header(): ByteArray = ByteBuffer.allocate(HEADER_BYTES).order(ByteOrder.LITTLE_ENDIAN)
        .put("RIFF".toByteArray()).putInt(36)
        .put("WAVEfmt ".toByteArray()).putInt(16).putShort(1).putShort(channels.toShort())
        .putInt(sampleRate).putInt(sampleRate * frameBytes).putShort(frameBytes.toShort()).putShort(16)
        .put("data".toByteArray()).putInt(0).array()

    companion object {
        private const val HEADER_BYTES = 44
        private const val MAX_FILE_BYTES = 2L * 1024 * 1024 * 1024
        private val activePaths = ConcurrentHashMap.newKeySet<String>()

        /** Finalizes any nonempty pc-mic-*.wav left with zeroed data length after an abrupt process kill. */
        fun recoverInterruptedRecordings(directory: File, excludePath: String? = null): Int {
            val files = directory.listFiles { f ->
                f.isFile && f.name.startsWith("pc-mic-") && f.name.endsWith(".wav") &&
                    f.absolutePath != excludePath && f.absolutePath !in activePaths
            } ?: return 0
            var recovered = 0
            for (file in files) {
                if (file.absolutePath in activePaths) continue
                val totalLen = file.length()
                if (totalLen <= HEADER_BYTES) continue
                runCatching {
                    RandomAccessFile(file, "rw").use { raf ->
                        val hdr = ByteArray(HEADER_BYTES)
                        if (raf.read(hdr) != HEADER_BYTES) return@use
                        val bb = ByteBuffer.wrap(hdr).order(ByteOrder.LITTLE_ENDIAN)
                        val riff = String(hdr, 0, 4, Charsets.US_ASCII)
                        val waveFmt = String(hdr, 8, 8, Charsets.US_ASCII)
                        val audioFormat = bb.getShort(20).toInt() and 0xffff
                        val channels = bb.getShort(22).toInt() and 0xffff
                        val bitsPerSample = bb.getShort(34).toInt() and 0xffff
                        val dataTag = String(hdr, 36, 4, Charsets.US_ASCII)
                        val dataSize = bb.getInt(40)
                        if (riff != "RIFF" || waveFmt != "WAVEfmt " || audioFormat != 1 ||
                            channels !in 1..8 || bitsPerSample != 16 || dataTag != "data" || dataSize != 0) {
                            return@use
                        }
                        val frameBytes = channels * Short.SIZE_BYTES
                        val maxData = (MAX_FILE_BYTES - HEADER_BYTES) / frameBytes * frameBytes
                        val validData = minOf(((totalLen - HEADER_BYTES) / frameBytes) * frameBytes, maxData)
                        if (validData <= 0L) return@use
                        raf.setLength(HEADER_BYTES + validData)
                        raf.seek(4)
                        raf.writeInt(Integer.reverseBytes((36 + validData).toInt()))
                        raf.seek(40)
                        raf.writeInt(Integer.reverseBytes(validData.toInt()))
                        raf.fd.sync()
                        recovered++
                    }
                }
            }
            return recovered
        }
    }
}
