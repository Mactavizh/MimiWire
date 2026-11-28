package com.mimiwire.spike

import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.bluetooth.BluetoothManager
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import kotlin.math.PI
import kotlin.math.sin

internal class SpikeService : Service() {
    private val main = Handler(Looper.getMainLooper())
    private var tone: AudioTrack? = null
    private var capture: PlaybackCapture? = null
    private var bluetooth: RfcommServer? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel(CHANNEL, "MimiWire spike", NotificationManager.IMPORTANCE_LOW)
        )
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val action = intent?.action
        try {
            when (action) {
                Cmd.TONE_START -> if (tone == null) {
                    foreground(ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)
                    tone = startTone()
                    SpikeState.tone.value = "Playing 440 Hz stereo"
                    SpikeState.tonePlaying.value = true
                }
                Cmd.TONE_STOP -> stopTone()
                Cmd.CAPTURE_START -> if (capture == null) {
                    foreground(ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
                    startCapture(checkNotNull(intent))
                }
                Cmd.CAPTURE_STOP -> capture?.stop()
                Cmd.BT_START -> if (bluetooth == null) {
                    foreground(ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
                    startBluetooth(checkNotNull(intent).getIntExtra(Cmd.SECONDS, 60).coerceIn(1, 3600))
                }
                Cmd.BT_STOP -> bluetooth?.stop()
            }
        } catch (error: Exception) {
            logJson(event("command_error").put("action", action).put("message", error.toString()))
            val message = "Error: ${error.message}"
            when (action) {
                Cmd.TONE_START -> SpikeState.tone.value = message
                Cmd.CAPTURE_START -> SpikeState.capture.value = message
                Cmd.BT_START -> SpikeState.bluetooth.value = message
            }
        }
        stopIfIdle()
        return START_NOT_STICKY
    }

    private fun foreground(newType: Int) {
        var types = newType
        if (tone != null) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
        if (capture != null) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
        if (bluetooth != null) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE)
        val notification = Notification.Builder(this, CHANNEL)
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setContentTitle("MimiWire spike running")
            .setContentIntent(open)
            .setOngoing(true)
            .build()
        startForeground(101, notification, types)
    }

    private fun startTone(): AudioTrack {
        val samples = ShortArray(4_800 * 2) { index ->
            (Short.MAX_VALUE * 0.20 * sin(2 * PI * 440 * (index / 2) / 48_000)).toInt().toShort()
        }
        val track = AudioTrack.Builder().setAudioAttributes(AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .setAllowedCapturePolicy(AudioAttributes.ALLOW_CAPTURE_BY_ALL)
            .build())
            .setAudioFormat(AudioFormat.Builder().setSampleRate(48_000)
                .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                .setEncoding(AudioFormat.ENCODING_PCM_16BIT).build())
            .setBufferSizeInBytes(samples.size * Short.SIZE_BYTES)
            .setTransferMode(AudioTrack.MODE_STATIC)
            .build()
        try {
            check(track.write(samples, 0, samples.size) == samples.size) { "Tone write failed" }
            check(track.setLoopPoints(0, samples.size / 2, -1) == AudioTrack.SUCCESS) { "Tone loop failed" }
            track.play()
            check(track.playState == AudioTrack.PLAYSTATE_PLAYING) { "Tone playback did not start" }
            logJson(event("tone_start").put("frequency_hz", 440))
            return track
        } catch (error: Exception) {
            track.release()
            throw error
        }
    }

    private fun stopTone() {
        tone?.let {
            tone = null
            try {
                it.stop()
            } finally {
                it.release()
                SpikeState.tone.value = "Stopped"
                SpikeState.tonePlaying.value = false
                logJson(event("tone_stop"))
            }
        }
    }

    private fun startCapture(intent: Intent) {
        @Suppress("DEPRECATION")
        val data = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(Cmd.PROJECTION_DATA, Intent::class.java)
            else intent.getParcelableExtra<Intent>(Cmd.PROJECTION_DATA)
        val projection = checkNotNull(getSystemService(MediaProjectionManager::class.java)
            .getMediaProjection(Activity.RESULT_OK, checkNotNull(data))) { "MediaProjection was unavailable" }
        SpikeState.capture.value = "Starting…"
        val session = PlaybackCapture(this, projection, intent.getBooleanExtra(Cmd.EXCLUDE_SELF, false), main) { finished, status ->
            if (capture === finished) {
                capture = null
                SpikeState.capture.value = status
                stopIfIdle()
            }
        }
        session.start()
        capture = session
    }

    private fun startBluetooth(seconds: Int) {
        val adapter = checkNotNull(getSystemService(BluetoothManager::class.java)?.adapter) { "No Bluetooth adapter" }
        check(adapter.isEnabled) { "Bluetooth is disabled" }
        SpikeState.bluetooth.value = "Starting…"
        val session = RfcommServer(adapter, seconds) { finished, status ->
            main.post {
                if (bluetooth === finished) {
                    bluetooth = null
                    SpikeState.bluetooth.value = status
                    stopIfIdle()
                }
            }
        }
        bluetooth = session
        session.start()
    }

    private fun stopIfIdle() {
        if (tone == null && capture == null && bluetooth == null) {
            stopForeground(STOP_FOREGROUND_REMOVE)
            stopSelf()
        }
    }

    override fun onDestroy() {
        runCatching { stopTone() }
        capture?.stop()
        bluetooth?.stop()
        super.onDestroy()
    }

    private companion object {
        const val CHANNEL = "mimiwire_spike"
    }
}
