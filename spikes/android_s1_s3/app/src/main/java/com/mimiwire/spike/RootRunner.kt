package com.mimiwire.spike

import android.content.Context
import org.json.JSONObject
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

internal object RootRunner {
    private var running = false

    @Synchronized
    fun start(context: Context, seconds: Int) {
        if (running) return
        running = true
        SpikeState.root.value = "Running for ${seconds}s…"
        val apk = context.packageCodePath.replace("'", "'\\''")
        thread(name = "mw-root") {
            var process: java.lang.Process? = null
            try {
                val child = ProcessBuilder("su", "-c",
                    "CLASSPATH='$apk' /system/bin/app_process / com.mimiwire.spike.RootSubmixProbe --seconds $seconds")
                    .redirectErrorStream(true)
                    .start()
                process = child
                val output = mutableListOf<String>()
                val reader = thread(name = "mw-root-output", isDaemon = true) {
                    runCatching { child.inputStream.bufferedReader().useLines { it.forEach(output::add) } }
                }
                check(child.waitFor(seconds.toLong() + 30, TimeUnit.SECONDS)) { "Timed out waiting for su / app_process" }
                reader.join(1_000)
                check(!reader.isAlive) { "Timed out reading app_process output" }
                val summary = output.asReversed().firstNotNullOfOrNull { line ->
                    runCatching { JSONObject(line) }.getOrNull()?.takeIf { it.has("opened") }
                }
                logJson(event("root_submix_result").put("exit_code", child.exitValue())
                    .put("summary", summary ?: JSONObject.NULL)
                    .put("output", output.joinToString("\n")))
                SpikeState.root.value = summary?.toString()
                    ?: "su exit ${child.exitValue()}: ${output.lastOrNull() ?: "no output"}"
            } catch (error: Exception) {
                SpikeState.root.value = "Error: ${error.message}"
                logJson(event("root_submix_error").put("message", error.toString()))
            } finally {
                process?.destroyForcibly()
                synchronized(this) { running = false }
            }
        }
    }
}
