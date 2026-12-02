package com.mimiwire.app.audio

import java.io.EOFException
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

internal class RootSubmixAudioSource(private val apkPath: String) : IAudioSource {
    private val lifecycle = Any()
    private val pcm = ByteArray(BLOCK_SAMPLES * Short.SIZE_BYTES)
    @Volatile private var process: Process? = null
    private var closed = false

    override fun open() {
        synchronized(lifecycle) { check(!closed && process == null) }
        require(apkPath.none { it == '\u0000' || it == '\r' || it == '\n' } && File(apkPath).isFile) {
            "无法读取用于 Root 音频共享的 APK"
        }
        val quotedApk = apkPath.replace("'", "'\\''")
        val child = try {
            ProcessBuilder("su", "-c",
                "CLASSPATH='$quotedApk' exec /system/bin/app_process / com.mimiwire.app.audio.RootSubmixDaemon")
                .start()
        } catch (error: IOException) {
            throw IOException("无法启动 su，请检查手机的 Root 权限", error)
        }
        val accepted = synchronized(lifecycle) {
            if (closed) false else {
                process = child
                true
            }
        }
        if (!accepted) {
            stopChild(child)
            return
        }

        val stderr = PipeTail()
        thread(name = "mw-submix-stderr", isDaemon = true) { runCatching { stderr.drain(child.errorStream) } }
        val header = FutureTask { validateRootSubmixHeader(child.inputStream) }
        thread(name = "mw-submix-header", isDaemon = true) { header.run() }
        try {
            header.get(5, TimeUnit.SECONDS)
        } catch (error: Exception) {
            closeProcess(force = true)
            header.cancel(true)
            val detail = stderr.text().ifBlank { error.cause?.message ?: error.message.orEmpty() }
            throw IOException("Root 音频共享启动失败，请检查 su 授权和 REMOTE_SUBMIX 支持" +
                if (detail.isEmpty()) "" else "（$detail）", error)
        }
    }

    override fun read(destination: FloatArray, offset: Int, count: Int): Int {
        val input = checkNotNull(process).inputStream
        return readRootSubmixPcm(input, pcm, destination, offset, count)
    }

    override fun requestStop() = close()

    override fun close() = closeProcess(force = false)

    private fun closeProcess(force: Boolean) {
        val child = synchronized(lifecycle) {
            closed = true
            process.also { process = null }
        } ?: return
        stopChild(child, force)
    }

    companion object {
        private val ROOT_UID = Regex("""(?:^|\s)uid=0(?:\(|\s|$)""")

        /** Run on a background thread because su may prompt or time out. */
        fun isRootAvailable(): Boolean {
            val child = runCatching { ProcessBuilder("su", "-c", "id").redirectErrorStream(true).start() }
                .getOrNull() ?: return false
            val output = PipeTail()
            val reader = FutureTask { output.drain(child.inputStream) }
            thread(name = "mw-root-id-output", isDaemon = true) { reader.run() }
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            return try {
                child.waitFor(2, TimeUnit.SECONDS) && child.exitValue() == 0 && run {
                    reader.get((deadline - System.nanoTime()).coerceAtLeast(0), TimeUnit.NANOSECONDS)
                    ROOT_UID.containsMatchIn(output.text())
                }
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
                false
            } catch (_: Exception) {
                false
            } finally {
                stopChild(child, force = true)
                reader.cancel(true)
            }
        }
    }
}

private fun stopChild(child: Process, force: Boolean = false) {
    runCatching { child.outputStream.close() }
    try {
        // Leave time for CaptureEngine to finish stopping within the stream stop budget.
        if (force || !child.waitFor(150, TimeUnit.MILLISECONDS)) child.destroyForcibly()
    } catch (_: InterruptedException) {
        child.destroyForcibly()
        Thread.currentThread().interrupt()
    } finally {
        runCatching { child.inputStream.close() }
        runCatching { child.errorStream.close() }
    }
}

private val ROOT_SUBMIX_HEADER = byteArrayOf(
    'M'.code.toByte(), 'W'.code.toByte(), 'R'.code.toByte(), 'S'.code.toByte(), 1, 0, 0, 0,
    SAMPLE_RATE.toByte(), (SAMPLE_RATE shr 8).toByte(), 0, 0,
)

internal fun validateRootSubmixHeader(input: InputStream) {
    val header = ByteArray(ROOT_SUBMIX_HEADER.size)
    readFully(input, header, header.size)
    if (!header.contentEquals(ROOT_SUBMIX_HEADER)) throw IOException("无效的 REMOTE_SUBMIX PCM 标头")
}

/** IAudioSource counts interleaved samples. One stereo frame is four bytes. */
internal fun readRootSubmixPcm(
    input: InputStream, buffer: ByteArray, destination: FloatArray, offset: Int, count: Int,
): Int {
    require(offset >= 0 && count >= 0 && count % 2 == 0 && offset <= destination.size - count)
    val samplesPerBuffer = buffer.size / 4 * 2
    require(samplesPerBuffer > 0)
    var copied = 0
    while (copied < count) {
        val samples = minOf(count - copied, samplesPerBuffer)
        readFully(input, buffer, samples * Short.SIZE_BYTES)
        for (i in 0 until samples) {
            val lo = buffer[2 * i].toInt() and 0xff
            val hi = buffer[2 * i + 1].toInt() shl 8
            destination[offset + copied + i] = (hi or lo) / 32768f
        }
        copied += samples
    }
    return copied
}

private fun readFully(input: InputStream, buffer: ByteArray, length: Int) {
    var offset = 0
    while (offset < length) {
        val count = input.read(buffer, offset, length - offset)
        if (count < 0) throw EOFException("REMOTE_SUBMIX PCM 管道已关闭")
        offset += count
    }
}

private class PipeTail {
    private val bytes = ByteArray(1024)
    private var size = 0

    fun drain(input: InputStream) {
        val chunk = ByteArray(bytes.size)
        while (true) {
            val count = input.read(chunk)
            if (count < 0) return
            synchronized(this) {
                val kept = minOf(size, bytes.size - count)
                bytes.copyInto(bytes, 0, size - kept, size)
                chunk.copyInto(bytes, kept, 0, count)
                size = kept + count
            }
        }
    }

    @Synchronized
    fun text() = String(bytes, 0, size, Charsets.UTF_8).trim()
}
