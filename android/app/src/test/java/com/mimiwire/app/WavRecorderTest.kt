package com.mimiwire.app

import com.mimiwire.app.audio.WavRecorder
import com.mimiwire.app.audio.WavRecordingResult
import com.mimiwire.app.audio.WavRecordingState
import com.mimiwire.app.audio.WavRecordingStatus
import java.io.File
import java.io.IOException
import java.io.RandomAccessFile
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlin.math.PI
import kotlin.math.sin
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class WavRecorderTest {
    @get:Rule val temporaryFolder = TemporaryFolder()

    @Test fun writesStereoPcmWithExactHeaderAndSamples() {
        val file = temporaryFolder.root.resolve("MimiWire/pc-mic-test.wav")
        val recorder = WavRecorder(file)
        val ramp = floatArrayOf(-1f, -0.75f, -0.5f, -0.25f, 0f, 0.25f, 0.5f, 0.75f, 1f, 2f)
        val sine = FloatArray(8) { index ->
            val sample = sin((index / 2) * PI / 2).toFloat()
            if (index % 2 == 0) sample else -sample
        }
        recorder.use {
            it.offerPcmFloat(ramp, ramp.size)
            ramp.fill(0f)
            it.offerPcmFloat(sine, sine.size)
        }
        assertNull(recorder.failure)
        assertEquals(file.absolutePath, recorder.filePath)
        assertEquals(36L, recorder.bytesWritten)
        assertEquals(0L, recorder.droppedChunks)

        val bytes = file.readBytes()
        val wav = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(80, bytes.size)
        assertEquals("RIFF", wav.fourCc())
        assertEquals(72, wav.int)
        assertEquals("WAVE", wav.fourCc())
        assertEquals("fmt ", wav.fourCc())
        assertEquals(16, wav.int)
        assertEquals(1, wav.short.toInt())
        assertEquals(2, wav.short.toInt())
        assertEquals(48_000, wav.int)
        assertEquals(192_000, wav.int)
        assertEquals(4, wav.short.toInt())
        assertEquals(16, wav.short.toInt())
        assertEquals("data", wav.fourCc())
        assertEquals(36, wav.int)
        assertEquals(44, wav.position())
        val expected = listOf(-32768, -24576, -16384, -8192, 0, 8192, 16384, 24576, 32767, 32767,
            0, 0, 32767, -32768, 0, 0, -32768, 32767)
        assertEquals(expected, List(expected.size) { wav.short.toInt() })
        assertEquals(0, wav.remaining())
    }

    @Test fun closeIsIdempotentAndEmptyRecordingIsValid() {
        val file = temporaryFolder.root.resolve("empty.wav")
        val recorder = WavRecorder(file)
        recorder.close()
        recorder.offerPcmFloat(floatArrayOf(1f, 1f), 2)
        recorder.close()
        assertNull(recorder.failure)
        assertEquals(0L, recorder.bytesWritten)
        val wav = ByteBuffer.wrap(file.readBytes()).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(44, wav.limit())
        assertEquals(36, wav.getInt(4))
        assertEquals(0, wav.getInt(40))
    }

    @Test fun publishesSavedAfterClosingAndFlushingAndIgnoresOldCompletion() {
        val file = temporaryFolder.root.resolve("MimiWire/pc-mic-completion.wav")
        val idle = WavRecordingStatus()
        val recording = idle.copy(recordingId = 8, recordingStartedElapsedMs = 500, state = WavRecordingState.RECORDING)
        val saving = recording.saving(8)
        assertEquals(WavRecordingState.SAVING, saving.state)
        assertNull(saving.path)
        var result: WavRecordingResult? = null
        var savedDataBytes = -1
        var completionCount = 0
        val events = mutableListOf<String>()
        val recorder = WavRecorder(file, recordingId = 8, recordingStartedElapsedMs = 500,
            onSaving = { events.add("saving $it") }) {
            events.add("closed ${it.recordingId}")
            savedDataBytes = ByteBuffer.wrap(file.readBytes()).order(ByteOrder.LITTLE_ENDIAN).getInt(40)
            result = it
            completionCount++
        }
        recorder.offerPcmFloat(floatArrayOf(0.5f, -0.5f), 2)
        recorder.stop()
        recorder.close()
        recorder.close()
        assertEquals(500L, recorder.recordingStartedElapsedMs)
        assertEquals(1, completionCount)
        assertEquals(listOf("saving 8", "closed 8"), events)
        assertEquals(4, savedDataBytes)
        val completion = checkNotNull(result)
        val saved = saving.completed(completion)
        assertEquals(WavRecordingState.SAVED, saved.state)
        assertEquals(file.absolutePath, saved.path)
        assertNull(saved.error)
        assertNull(saved.warning)
        assertEquals(0L, saved.droppedChunks)
        assertEquals(false, saved.reachedSizeLimit)
        val newer = recording.copy(recordingId = 9, recordingStartedElapsedMs = 505)
        assertEquals(newer, newer.completed(completion))
        assertEquals(newer, newer.saving(8))
    }

    @Test fun failedWriterReportsErrorWithoutPathAndCannotBeOverwrittenByAnotherCallback() {
        val file = temporaryFolder.newFile("pc-mic-existing.wav")
        file.writeText("existing")
        var result: WavRecordingResult? = null
        WavRecorder(file, recordingId = 9) { result = it }.close()
        val recording = WavRecordingStatus(9, 505, WavRecordingState.RECORDING)
        val failed = recording.completed(checkNotNull(result))
        assertEquals(WavRecordingState.FAILED, failed.state)
        assertNotNull(failed.error)
        assertNull(failed.path)
        assertEquals("existing", file.readText())
        assertEquals(failed, failed.completed(WavRecordingResult(9, file.path, null)))
    }

    private fun status(result: WavRecordingResult): WavRecordingStatus {
        val status = WavRecordingStatus(state = WavRecordingState.RECORDING).completed(result)
        assertEquals(result.droppedChunks, status.droppedChunks)
        assertEquals(result.reachedSizeLimit, status.reachedSizeLimit)
        assertEquals(result.warning, status.warning)
        return status
    }

    @Test fun overflowReportsMissingChunksWithAndWithoutTruncation() {
        for (limited in listOf(false, true)) {
            val gate = CountDownLatch(1)
            val file = object : File(temporaryFolder.root, "busy-$limited.wav") {
                override fun createNewFile(): Boolean {
                    check(gate.await(5, TimeUnit.SECONDS))
                    return super.createNewFile()
                }
            }
            var result: WavRecordingResult? = null
            val recorder = testRecorder(file, maxFileBytes = if (limited) 52L else 4096L) { result = it }
            recorder.use {
                try {
                    val frame = floatArrayOf(1f, -1f)
                    repeat(67) { recorder.offerPcmFloat(frame, frame.size) }
                } finally {
                    gate.countDown()
                }
            }
            assertEquals(3L, recorder.droppedChunks)
            val saved = status(checkNotNull(result))
            assertEquals(WavRecordingState.SAVED, saved.state)
            assertEquals(file.absolutePath, saved.path)
            assertNull(saved.error)
            assertEquals(3L, saved.droppedChunks)
            assertEquals(limited, saved.reachedSizeLimit)
            val warning = checkNotNull(saved.warning)
            assertTrue(warning.contains("3 个音频块") && warning.contains("缺失"))
            assertEquals(limited, warning.contains("上限"))
        }
    }

    @Test fun sizeLimitStopsAutomaticallyWithFrameAlignedHeaderAndWarning() {
        for (samples in listOf(4, 10)) {
            val file = temporaryFolder.root.resolve("limit-$samples.wav")
            val done = CountDownLatch(1)
            var result: WavRecordingResult? = null
            testRecorder(file, maxFileBytes = 53L) { result = it; done.countDown() }.use {
                it.offerPcmFloat(FloatArray(samples), samples)
                assertTrue(done.await(5, TimeUnit.SECONDS))
            }
            val wav = ByteBuffer.wrap(file.readBytes()).order(ByteOrder.LITTLE_ENDIAN)
            assertEquals(52, wav.limit())
            assertEquals(44, wav.getInt(4))
            assertEquals(8, wav.getInt(40))
            val saved = status(checkNotNull(result))
            assertEquals(WavRecordingState.SAVED, saved.state)
            assertEquals(file.absolutePath, saved.path)
            assertNull(saved.error)
            assertEquals(0L, saved.droppedChunks)
            assertTrue(saved.reachedSizeLimit)
            assertTrue(saved.warning.orEmpty().contains("上限"))
        }
    }

    @Test fun writeFailureWinsOverFinalizeFailureAndFinalizeAloneAlsoFails() {
        for (failWrite in listOf(true, false)) {
            val file = temporaryFolder.root.resolve("broken-$failWrite.wav")
            val primary = IOException("disk full")
            val secondary = IOException("cannot finalize")
            var result: WavRecordingResult? = null
            var finalized = false
            val recorder = testRecorder(file, openOutput = {
                object : RandomAccessFile(it, "rw") {
                    override fun write(bytes: ByteArray, offset: Int, length: Int) {
                        if (failWrite) throw primary
                        super.write(bytes, offset, length)
                    }
                    override fun setLength(newLength: Long) {
                        finalized = true
                        throw secondary
                    }
                }
            }) { result = it }
            recorder.use { it.offerPcmFloat(floatArrayOf(1f, 1f), 2) }
            assertTrue(finalized)
            val expected = if (failWrite) primary else secondary
            assertSame(expected, recorder.failure)
            val failed = status(checkNotNull(result))
            assertEquals(WavRecordingState.FAILED, failed.state)
            assertNull(failed.path)
            assertNull(failed.warning)
            assertTrue(failed.error.orEmpty().contains(checkNotNull(expected.message)))
        }
    }

    private fun ByteBuffer.fourCc() = ByteArray(4).also { get(it) }.toString(Charsets.US_ASCII)
}
