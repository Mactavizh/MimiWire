package com.mimiwire.spike

import android.Manifest
import android.app.Activity
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.Checkbox
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp

class MainActivity : ComponentActivity() {
    private var excludeSelf by mutableStateOf(false)
    private var notificationsGranted by mutableStateOf(false)
    private var projectionPending = false
    private var bluetoothPermissionPending = false
    private var bluetoothSeconds = 60
    private var nextCommand: Intent? = null

    private val projectionConsent = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        projectionPending = false
        val data = result.data
        if (result.resultCode == Activity.RESULT_OK && data != null) {
            sendService(Cmd.CAPTURE_START) {
                putExtra(Cmd.PROJECTION_DATA, data)
                putExtra(Cmd.EXCLUDE_SELF, excludeSelf)
            }
        } else {
            errorStatus("MediaProjection consent was denied")
        }
    }
    private val audioPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) requestProjection() else {
            projectionPending = false
            errorStatus("Microphone permission is required for playback capture")
        }
    }
    private val bluetoothPermission = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
        bluetoothPermissionPending = false
        if (hasPermission(Manifest.permission.BLUETOOTH_CONNECT)) startBluetooth(bluetoothSeconds)
        else errorStatus("Nearby devices permission is required for RFCOMM")
    }
    private val notificationPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        notificationsGranted = granted
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        excludeSelf = savedInstanceState?.getBoolean(Cmd.EXCLUDE_SELF) ?: false
        projectionPending = savedInstanceState?.getBoolean("projection_pending") ?: false
        bluetoothPermissionPending = savedInstanceState?.getBoolean("bluetooth_pending") ?: false
        bluetoothSeconds = savedInstanceState?.getInt(Cmd.SECONDS, 60) ?: 60
        if (savedInstanceState == null) nextCommand = intent
        setContent { SpikeScreen() }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        nextCommand = intent
    }

    override fun onPostResume() {
        super.onPostResume()
        notificationsGranted = Build.VERSION.SDK_INT < 33 || hasPermission(Manifest.permission.POST_NOTIFICATIONS)
        val command = nextCommand
        nextCommand = null
        val action = Cmd.normalize(command?.getStringExtra(Cmd.ACTION))
        if (command != null && action != null) {
            val seconds = command.getIntExtra(Cmd.SECONDS, if (action == Cmd.ROOT_PROBE) 10 else 60)
            if (command.hasExtra(Cmd.EXCLUDE_SELF)) excludeSelf = command.getBooleanExtra(Cmd.EXCLUDE_SELF, false)
            dispatch(action, seconds)
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putBoolean(Cmd.EXCLUDE_SELF, excludeSelf)
        outState.putBoolean("projection_pending", projectionPending)
        outState.putBoolean("bluetooth_pending", bluetoothPermissionPending)
        outState.putInt(Cmd.SECONDS, bluetoothSeconds)
        super.onSaveInstanceState(outState)
    }

    private fun dispatch(action: String, seconds: Int = 60) {
        SpikeState.commandError.value = ""
        when (action) {
            Cmd.TONE_START, Cmd.TONE_STOP, Cmd.CAPTURE_STOP, Cmd.BT_STOP -> sendService(action)
            Cmd.CAPTURE_START -> if (!projectionPending) {
                projectionPending = true
                if (hasPermission(Manifest.permission.RECORD_AUDIO)) requestProjection()
                else audioPermission.launch(Manifest.permission.RECORD_AUDIO)
            }
            Cmd.BT_START -> startBluetooth(seconds)
            Cmd.ROOT_PROBE -> if (seconds in 1..300) RootRunner.start(applicationContext, seconds)
                else errorStatus("Root duration must be 1–300 seconds")
            else -> errorStatus("Unknown command: $action")
        }
    }

    private fun requestProjection() {
        try {
            val manager = getSystemService(MediaProjectionManager::class.java)
            projectionConsent.launch(manager.createScreenCaptureIntent())
        } catch (error: Exception) {
            projectionPending = false
            errorStatus(error.toString())
        }
    }

    private fun startBluetooth(seconds: Int) {
        if (seconds !in 1..3600) {
            errorStatus("RFCOMM duration must be 1–3600 seconds")
            return
        }
        if (Build.VERSION.SDK_INT >= 31 && !hasPermission(Manifest.permission.BLUETOOTH_CONNECT)) {
            if (!bluetoothPermissionPending) {
                bluetoothPermissionPending = true
                bluetoothSeconds = seconds
                bluetoothPermission.launch(arrayOf(Manifest.permission.BLUETOOTH_CONNECT, Manifest.permission.BLUETOOTH_SCAN))
            }
            return
        }
        sendService(Cmd.BT_START) { putExtra(Cmd.SECONDS, seconds) }
    }

    private fun sendService(action: String, extras: Intent.() -> Unit = {}) {
        val command = Intent(this, SpikeService::class.java).setAction(action).apply(extras)
        try {
            if (action.endsWith("_start")) startForegroundService(command) else startService(command)
        } catch (error: Exception) {
            errorStatus(error.toString())
        }
    }

    private fun hasPermission(permission: String) = checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED

    private fun errorStatus(message: String) {
        SpikeState.commandError.value = message
        logJson(event("activity_error").put("message", message))
    }

    @Composable
    private fun SpikeScreen() {
        val dark = isSystemInDarkTheme()
        val context = LocalContext.current
        val colors = when {
            Build.VERSION.SDK_INT >= 31 && dark -> dynamicDarkColorScheme(context)
            Build.VERSION.SDK_INT >= 31 -> dynamicLightColorScheme(context)
            dark -> darkColorScheme()
            else -> lightColorScheme()
        }
        val tone by SpikeState.tone.collectAsState()
        val tonePlaying by SpikeState.tonePlaying.collectAsState()
        val capture by SpikeState.capture.collectAsState()
        val root by SpikeState.root.collectAsState()
        val bluetooth by SpikeState.bluetooth.collectAsState()
        val error by SpikeState.commandError.collectAsState()
        var btDuration by rememberSaveable { mutableStateOf("60") }
        val btSeconds = btDuration.toIntOrNull()?.takeIf { it in 1..3600 }

        MaterialTheme(colorScheme = colors) {
            Scaffold { insets ->
                Column(
                    Modifier.fillMaxSize().padding(insets).verticalScroll(rememberScrollState()).padding(20.dp),
                    verticalArrangement = Arrangement.spacedBy(14.dp)
                ) {
                    Text("MimiWire Spike", style = MaterialTheme.typography.headlineMedium)
                    if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
                    ProbeCard("Tone generator", tone) {
                        Button(onClick = { dispatch(if (tonePlaying) Cmd.TONE_STOP else Cmd.TONE_START) }) {
                            Text(if (tonePlaying) "Stop tone" else "Start tone")
                        }
                    }
                    ProbeCard("S1 Playback capture", capture) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Checkbox(checked = excludeSelf, onCheckedChange = { excludeSelf = it })
                            Text("Exclude MimiWire tone")
                        }
                        ProbeButtons({ dispatch(Cmd.CAPTURE_START) }, { dispatch(Cmd.CAPTURE_STOP) })
                    }
                    ProbeCard("S1 Root REMOTE_SUBMIX", root) {
                        Button(onClick = { dispatch(Cmd.ROOT_PROBE, 10) }) { Text("Run 10-second probe") }
                    }
                    ProbeCard("S3 Bluetooth RFCOMM", bluetooth) {
                        OutlinedTextField(value = btDuration, onValueChange = { btDuration = it },
                            label = { Text("Duration in seconds") }, singleLine = true)
                        ProbeButtons(
                            { btSeconds?.let { dispatch(Cmd.BT_START, it) } },
                            { dispatch(Cmd.BT_STOP) },
                            btSeconds != null
                        )
                    }
                    if (!notificationsGranted && Build.VERSION.SDK_INT >= 33) {
                        TextButton(onClick = { notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS) }) {
                            Text("Allow status notifications")
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun ProbeCard(title: String, status: String, content: @Composable ColumnScope.() -> Unit) {
    Card(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(title, style = MaterialTheme.typography.titleMedium)
            Text(status, style = MaterialTheme.typography.bodyMedium)
            content()
        }
    }
}

@Composable
private fun ProbeButtons(start: () -> Unit, stop: () -> Unit, canStart: Boolean = true) {
    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        Button(onClick = start, enabled = canStart) { Text("Start") }
        OutlinedButton(onClick = stop) { Text("Stop") }
    }
}

class CommandReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Cmd.BROADCAST || !intent.hasExtra(Cmd.ACTION)) return
        val command = Intent(context, MainActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .putExtras(intent)
        try {
            context.startActivity(command)
        } catch (error: Exception) {
            logJson(event("broadcast_error").put("message", error.toString()))
        }
    }
}
