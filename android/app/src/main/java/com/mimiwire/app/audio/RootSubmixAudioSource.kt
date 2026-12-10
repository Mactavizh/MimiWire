package com.mimiwire.app.audio

import java.io.EOFException
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.io.InputStream
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException
import kotlin.concurrent.thread

internal enum class RootCheckReason { GRANTED, NOT_FOUND, DENIED, TIMEOUT, ERROR }

internal data class RootCheckResult(val granted: Boolean, val reason: RootCheckReason, val detail: String? = null)

internal class RootSubmixAudioSource(
    private val apkPath: String,
    private val startChild: ((String) -> Process)? = null,
) : IAudioSource {
    private val lifecycle = Any()
    private val pcm = ByteArray(BLOCK_SAMPLES * Short.SIZE_BYTES)
    @Volatile private var process: Process? = null
    @Volatile private var closed = false
    @Volatile var rootCheckFailure: RootCheckResult? = null
        private set
    val isReleased: Boolean get() = closed && process?.isAlive != true

    override fun open() {
        require(apkPath.none { it == '\u0000' || it == '\r' || it == '\n' } && File(apkPath).isFile) {
            "无法读取用于 Root 音频共享的 APK"
        }
        val quotedApk = apkPath.replace("'", "'\\''")
        if (closed) return
        val launcher = startChild ?: resolveLauncher()
        val child = synchronized(lifecycle) {
            if (closed) return
            check(process == null)
            try {
                launcher("CLASSPATH='$quotedApk' exec /system/bin/app_process / com.mimiwire.app.audio.RootSubmixDaemon")
                    .also { process = it }
            } catch (error: IOException) {
                throw IOException("无法启动 su，请检查手机的 Root 权限", error)
            }
        }

        val stderr = PipeTail()
        thread(name = "mw-submix-stderr", isDaemon = true) { runCatching { stderr.drain(child.errorStream) } }
        val header = FutureTask { validateRootSubmixHeader(child.inputStream) }
        thread(name = "mw-submix-header", isDaemon = true) { header.run() }
        try {
            header.get(5, TimeUnit.SECONDS)
        } catch (error: Exception) {
            close()
            header.cancel(true)
            val detail = stderr.text().ifBlank { error.cause?.message ?: error.message.orEmpty() }
            throw IOException("Root 音频共享启动失败，请检查 su 授权和 REMOTE_SUBMIX 支持" +
                if (detail.isEmpty()) "" else "（$detail）", error)
        }
    }

    private fun resolveLauncher(): (String) -> Process {
        var resolved = verifiedLauncher
        if (resolved == null) {
            val probe = probeRoot(::startProbe)
            resolved = probe.launcher
            verifiedLauncher = resolved
            if (resolved == null) {
                rootCheckFailure = probe.result
                throw IOException("无法启动 su，请检查手机的 Root 权限")
            }
        }
        return resolved
    }

    override fun read(destination: FloatArray, offset: Int, count: Int): Int {
        val input = checkNotNull(process).inputStream
        return readRootSubmixPcm(input, pcm, destination, offset, count)
    }

    override fun requestStop() = close()

    override fun close() {
        val child = synchronized(lifecycle) {
            if (closed) return
            closed = true
            process
        } ?: return
        // EOF lets the Root daemon release AudioRecord before its su launcher exits.
        // Killing the launcher would not prove that the Root daemon has released the route.
        runCatching { child.outputStream.close() }
        try {
            child.waitFor(1_000, TimeUnit.MILLISECONDS)
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        }
    }

    companion object {
        private val ROOT_UID = Regex("""(?:^|\s)uid=0(?:\(|\s|$)""")
        private val missingExecutable = Regex("""\berror=(2|20)\b""")
        private val accessDenied = Regex("""\berror=13\b""")
        private val candidates = listOf("su", "/system/bin/su", "/system/xbin/su", "/vendor/bin/su",
            "/data/adb/ksu/bin/su", "/data/adb/ap/bin/su", "/debug_ramdisk/su", "/sbin/su")
        private const val SH_SU_CANDIDATE = "/system/bin/sh::su"
        @Volatile private var verifiedLauncher: ((String) -> Process)? = null

        private data class Probe(val result: RootCheckResult, val launcher: ((String) -> Process)? = null)

        /** Run on a background thread because su may prompt or time out. */
        fun checkRootAvailability(): RootCheckResult {
            val probe = probeRoot(::startProbe)
            verifiedLauncher = probe.launcher
            return probe.result
        }

        internal fun checkRootAvailability(startProbe: (String) -> Process): RootCheckResult =
            probeRoot(startProbe, includeShellFallback = false).result

        private fun startProbe(executable: String): Process =
            if (executable == SH_SU_CANDIDATE) {
                ProcessBuilder("/system/bin/sh", "-c", "su -c id").redirectErrorStream(true).start()
            } else {
                ProcessBuilder(executable, "-c", "id").redirectErrorStream(true).start()
            }

        private fun launcherFor(executable: String): (String) -> Process =
            if (executable == SH_SU_CANDIDATE) {
                { command ->
                    val escaped = command.replace("'", "'\\''")
                    ProcessBuilder("/system/bin/sh", "-c", "su -c '$escaped'").start()
                }
            } else {
                { command -> ProcessBuilder(executable, "-c", command).start() }
            }

        private fun probeRoot(startProbe: (String) -> Process, includeShellFallback: Boolean = true): Probe {
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(4)
            var denied: RootCheckResult? = null
            var error: RootCheckResult? = null
            val list = if (includeShellFallback) candidates + SH_SU_CANDIDATE else candidates
            for (executable in list) {
                val child = try {
                    startProbe(executable)
                } catch (failure: IOException) {
                    val msg = failure.message.orEmpty()
                    if (accessDenied.containsMatchIn(msg)) {
                        if (denied == null) denied = RootCheckResult(false, RootCheckReason.DENIED, "E13")
                    } else if (failure !is FileNotFoundException && !missingExecutable.containsMatchIn(msg)) {
                        error = RootCheckResult(false, RootCheckReason.ERROR, msg)
                    }
                    continue
                } catch (failure: SecurityException) {
                    error = RootCheckResult(false, RootCheckReason.ERROR, failure.message)
                    continue
                }
                val result = checkChild(child, deadline)
                when (result.reason) {
                    RootCheckReason.GRANTED -> return Probe(result, launcherFor(executable))
                    RootCheckReason.TIMEOUT -> return Probe(result)
                    RootCheckReason.DENIED -> if (denied == null) denied = result
                    RootCheckReason.ERROR -> if (error == null) error = result
                    RootCheckReason.NOT_FOUND -> Unit
                }
                if (Thread.currentThread().isInterrupted) return Probe(result)
            }
            return Probe(denied ?: error ?: RootCheckResult(false, RootCheckReason.NOT_FOUND, "E2"))
        }

        private fun checkChild(child: Process, deadline: Long): RootCheckResult {
            val output = PipeTail()
            val reader = FutureTask { child.inputStream.use(output::drain) }
            fun remaining() = (deadline - System.nanoTime()).coerceAtLeast(0)
            return try {
                child.outputStream.close()
                thread(name = "mw-root-id-output", isDaemon = true) { reader.run() }
                if (!child.waitFor(remaining(), TimeUnit.NANOSECONDS)) throw TimeoutException()
                reader.get(remaining(), TimeUnit.NANOSECONDS)
                val exitCode = child.exitValue()
                val detail = output.text()
                if (exitCode == 0 && ROOT_UID.containsMatchIn(detail)) {
                    RootCheckResult(true, RootCheckReason.GRANTED)
                } else {
                    RootCheckResult(false, RootCheckReason.DENIED, detail.ifBlank { "su exit=$exitCode" })
                }
            } catch (_: TimeoutException) {
                RootCheckResult(false, RootCheckReason.TIMEOUT, output.text().ifBlank { null })
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
                RootCheckResult(false, RootCheckReason.ERROR)
            } catch (failure: Exception) {
                RootCheckResult(false, RootCheckReason.ERROR, failure.cause?.message ?: failure.message)
            } finally {
                if (child.isAlive) child.destroyForcibly()
                reader.cancel(true)
            }
        }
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
