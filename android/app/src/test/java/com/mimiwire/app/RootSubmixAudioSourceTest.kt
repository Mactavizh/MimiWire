package com.mimiwire.app

import com.mimiwire.app.audio.RootCheckReason
import com.mimiwire.app.audio.RootSubmixAudioSource
import com.mimiwire.app.audio.readRootSubmixPcm
import com.mimiwire.app.audio.validateRootSubmixHeader
import com.mimiwire.app.net.PlaybackArbitration
import com.mimiwire.app.net.RootCaptureSlot
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.EOFException
import java.io.FileNotFoundException
import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

class RootSubmixAudioSourceTest {
    @get:Rule val files = TemporaryFolder()
    private val header = byteArrayOf(0x4d, 0x57, 0x52, 0x53, 1, 0, 0, 0, 0x80.toByte(), 0xbb.toByte(), 0, 0)

    @Test fun probeFindsKernelSuAfterMissingStandardPathsAndClosesStdinBeforeWaiting() {
        val paths = mutableListOf<String>()
        val child = ProbeChild("uid=0(root) gid=0(root)")
        val result = RootSubmixAudioSource.checkRootAvailability { path ->
            paths.add(path)
            if (path == "/data/adb/ksu/bin/su") child else throw FileNotFoundException(path)
        }
        assertTrue(result.granted)
        assertEquals(RootCheckReason.GRANTED, result.reason)
        assertEquals(listOf("su", "/system/bin/su", "/system/xbin/su", "/vendor/bin/su", "/data/adb/ksu/bin/su"), paths)
        assertTrue(child.stdinClosed)
    }

    @Test fun probeRejectsNonzeroExitEvenWhenOutputMentionsRoot() {
        val result = RootSubmixAudioSource.checkRootAvailability { path ->
            if (path == "su") ProbeChild("uid=0(root)", exitCode = 1) else throw FileNotFoundException(path)
        }
        assertFalse(result.granted)
        assertEquals(RootCheckReason.DENIED, result.reason)
    }

    @Test fun probeRejectsSuccessfulExitFromNonRootUser() {
        val output = "uid=10234(app) gid=0(root)"
        val result = RootSubmixAudioSource.checkRootAvailability { path ->
            if (path == "su") ProbeChild(output) else throw FileNotFoundException(path)
        }
        assertFalse(result.granted)
        assertEquals(RootCheckReason.DENIED, result.reason)
        assertEquals(output, result.detail)
    }

    @Test fun probeReportsNotFoundWhenEveryPathIsMissing() {
        val result = RootSubmixAudioSource.checkRootAvailability { _ ->
            throw IOException("error=2, No such file")
        }
        assertFalse(result.granted)
        assertEquals(RootCheckReason.NOT_FOUND, result.reason)
    }

    @Test fun probeReportsDeniedOnPermissionError() {
        val result = RootSubmixAudioSource.checkRootAvailability { path ->
            throw IOException(if (path == "/system/bin/su") "error=13, Permission denied" else "error=2, No such file")
        }
        assertFalse(result.granted)
        assertEquals(RootCheckReason.DENIED, result.reason)
    }

    @Test fun probeTimesOutAndTerminatesChild() {
        val child = ProbeChild("", timedOut = true)
        val result = RootSubmixAudioSource.checkRootAvailability { child }
        assertFalse(result.granted)
        assertEquals(RootCheckReason.TIMEOUT, result.reason)
        assertTrue(child.waitMillis in 3_500..4_000)
        assertTrue(child.destroyed)
    }

    @Test fun probeReportsUnexpectedLaunchErrors() {
        val result = RootSubmixAudioSource.checkRootAvailability { path ->
            if (path == "su") throw IOException("error=24, Too many open files") else throw FileNotFoundException(path)
        }
        assertFalse(result.granted)
        assertEquals(RootCheckReason.ERROR, result.reason)
        assertEquals("error=24, Too many open files", result.detail)
    }

    @Test(timeout = 8_000)
    fun slowSuReleaseRunsOffCallerAndKeepsPlaybackBlockedThroughTimeoutAndDisconnect() {
        val waiting = CountDownLatch(1)
        val returnFromWait = CountDownLatch(1)
        val checked = CountDownLatch(1)
        val exited = CountDownLatch(1)
        val stdinClosed = CountDownLatch(1)
        val waits = mutableListOf<Long>()
        val stdin = object : ByteArrayOutputStream() {
            override fun close() { stdinClosed.countDown() }
        }
        val child = object : Process() {
            override fun getInputStream() = ByteArrayInputStream(header)
            override fun getErrorStream() = ByteArrayInputStream(ByteArray(0))
            override fun getOutputStream() = stdin
            override fun waitFor(): Int = error("su wait must have a timeout")
            override fun waitFor(timeout: Long, unit: TimeUnit): Boolean {
                waits.add(unit.toMillis(timeout))
                waiting.countDown()
                check(returnFromWait.await(5, TimeUnit.SECONDS))
                return !isAlive
            }
            override fun isAlive() = exited.count > 0
            override fun exitValue(): Int = if (isAlive) throw IllegalThreadStateException() else 0
            override fun destroy() = Unit
            override fun destroyForcibly(): Process = error("Killing su does not prove AudioRecord was released")
        }
        val source = RootSubmixAudioSource(files.newFile("app.apk").path) { child }
        val slot = RootCaptureSlot()
        val queued = PlaybackArbitration<String>(7) { 1_000L }
        assertTrue(slot.acquire(source))
        source.open()
        assertEquals(1L, stdinClosed.count)
        queued.enqueue(2, "S2")
        queued.enqueue(4, "S4")
        try {
            slot.release(source, checked::countDown)
            assertTrue(waiting.await(2, TimeUnit.SECONDS))
            assertEquals(0L, stdinClosed.count)
            assertFalse(slot.completeRelease())
            assertFalse(slot.acquire(source))
            assertTrue(queued.takePending(7, slot.occupied).isEmpty())
            assertTrue(queued.cancel(2)) // PC stops S2 while su is still releasing.

            returnFromWait.countDown()
            assertTrue(checked.await(2, TimeUnit.SECONDS))
            assertEquals(listOf(1_000L), waits)
            assertFalse(slot.completeRelease())
            assertTrue(queued.takePending(7, slot.occupied).isEmpty())

            exited.countDown()
            assertTrue(slot.completeRelease())
            assertTrue(queued.takePending(8, slot.occupied).isEmpty()) // A reconnect cannot drain session 7.
            assertEquals(listOf(4 to "S4"), queued.takePending(7, slot.occupied))
        } finally {
            returnFromWait.countDown()
            exited.countDown()
        }
    }

    @Test fun headerAndFragmentedPcmDecodeAsExactLittleEndianStereoSamples() {
        val pcm = byteArrayOf(0, 0x80.toByte(), -1, 0x7f, 1, 0, -1, -1, 42)
        val input = object : ByteArrayInputStream(header + pcm) {
            override fun read(buffer: ByteArray, offset: Int, length: Int): Int =
                super.read(buffer, offset, minOf(length, 1))
        }
        validateRootSubmixHeader(input)
        val floats = FloatArray(6) { Float.NaN }
        assertEquals(4, readRootSubmixPcm(input, ByteArray(4), floats, 2, 4))
        assertArrayEquals(floatArrayOf(Float.NaN, Float.NaN, -1f, 32767f / 32768f, 1f / 32768f, -1f / 32768f),
            floats, 0f)
        assertEquals(42, input.read())
    }

    @Test fun headerRejectsBadMagicVersionAndSampleRate() {
        for (byteIndex in listOf(0, 4, 9)) {
            val invalid = header.copyOf().apply { this[byteIndex] = 0 }
            assertThrows(IOException::class.java) { validateRootSubmixHeader(ByteArrayInputStream(invalid)) }
        }
        assertThrows(EOFException::class.java) { validateRootSubmixHeader(ByteArrayInputStream(header.copyOf(11))) }
    }

    @Test fun pcmRejectsIncompleteStereoFrame() {
        assertThrows(EOFException::class.java) {
            readRootSubmixPcm(ByteArrayInputStream(byteArrayOf(0, 1, 2)), ByteArray(4), FloatArray(2), 0, 2)
        }
    }

    private class ProbeChild(output: String, private val exitCode: Int = 0, private val timedOut: Boolean = false) : Process() {
        private val stdout = ByteArrayInputStream(output.toByteArray())
        var stdinClosed = false
            private set
        var waitMillis = -1L
            private set
        var destroyed = false
            private set
        private val stdin = object : ByteArrayOutputStream() {
            override fun close() { stdinClosed = true }
        }

        override fun getInputStream() = stdout
        override fun getErrorStream() = ByteArrayInputStream(ByteArray(0))
        override fun getOutputStream() = stdin
        override fun waitFor(): Int = error("su wait must have a timeout")
        override fun waitFor(timeout: Long, unit: TimeUnit): Boolean {
            assertTrue("close stdin before waiting for su", stdinClosed)
            waitMillis = unit.toMillis(timeout)
            return !timedOut
        }
        override fun exitValue(): Int = if (isAlive) throw IllegalThreadStateException() else exitCode
        override fun isAlive() = timedOut && !destroyed
        override fun destroy() { destroyed = true }
    }
}
