package com.mimiwire.app.net

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothServerSocket
import android.bluetooth.BluetoothSocket
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.SystemClock
import com.mimiwire.app.audio.PlaybackEngine
import com.mimiwire.app.audio.ReceiverBuffer
import com.mimiwire.app.audio.RootSubmixAudioSource
import com.mimiwire.app.audio.DEFAULT_BITRATE_KBPS
import com.mimiwire.app.audio.StreamAudioConfig
import com.mimiwire.app.audio.StreamFormat
import com.mimiwire.app.crypto.HandshakeResult
import com.mimiwire.app.crypto.HandshakeServer
import com.mimiwire.app.crypto.FileIdentityStore
import com.mimiwire.app.crypto.LAST_SEQUENCE
import com.mimiwire.app.crypto.LinkFraming
import com.mimiwire.app.crypto.ProtocolCrypto
import com.mimiwire.app.crypto.QrPairing
import com.mimiwire.app.crypto.ReplayWindow
import com.mimiwire.app.crypto.SasChallenge
import com.mimiwire.app.crypto.StreamFrameReader
import com.mimiwire.app.crypto.TransportMode
import com.mimiwire.app.crypto.WireHeader
import com.mimiwire.app.crypto.le64
import com.mimiwire.app.crypto.put64
import com.mimiwire.app.crypto.validatePayload
import com.mimiwire.app.crypto.wireSizeMatches
import com.mimiwire.app.service.AudioPresetId
import com.mimiwire.app.service.CaptureSession
import org.json.JSONArray
import org.json.JSONObject
import java.io.Closeable
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.util.ArrayDeque
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import javax.crypto.AEADBadTagException
import kotlin.concurrent.thread

internal const val TCP_PORT = 49160
private const val DISCOVERY_PORT = 49159
private const val UDP_PORT = 49161
private const val AUDIO_DEADLINE_US = 30_000L
private const val BLUETOOTH_AUDIO_DEADLINE_US = 60_000L
private const val HANDSHAKE_TIMEOUT_MS = 5_000
private const val LINK_TIMEOUT_US = 15_000_000L
private const val SOCKET_FAILURE_LIMIT = 3
private const val MAX_REBUILDS = 3
private val retryDelays = longArrayOf(50, 100, 250, 500, 1_000)
private const val AUDIO_CAPACITY = 16
private const val CONTROL_CAPACITY = 32
private val playbackStreams = listOf(2, 4)
private fun isPlaybackStream(streamId: Int) = streamId == 2 || streamId == 4
internal const val BITRATE_KBPS = DEFAULT_BITRATE_KBPS
private val SERVICE_UUID = UUID.fromString("7b5c9f10-4d3a-4e82-9a1b-6c8f3e2d1a09")

internal fun monotonicUs(): Long = TimeUnit.NANOSECONDS.toMicros(System.nanoTime())
internal fun control(op: String): JSONObject = JSONObject().put("v", 1).put("op", op)
internal fun authenticatedDeviceModel(model: String?, device: String?, manufacturer: String?): String =
    sequenceOf(model, device, manufacturer).filterNotNull().map(String::trim)
        .firstOrNull { it.isNotEmpty() && !it.equals("unknown", ignoreCase = true) } ?: "Android"

internal fun discoveryDeviceModel(model: String?): String =
    model.orEmpty().filter { it.isLetterOrDigit() || it in " -_().+" }.trim().take(64).trimEnd()
        .takeIf { value -> value.any(Char::isLetterOrDigit) && !value.equals("unknown", ignoreCase = true) }
        ?: "MimiWire Android"

private fun capabilities(bluetooth: Boolean = false) =
    JSONArray(if (bluetooth) listOf("opus", "bt_rfcomm", "root_capture")
        else listOf("opus", "pcm16", "red", "bt_rfcomm", "root_capture"))
private fun configJson(op: String, streamId: Int, config: StreamAudioConfig) =
    control(op).put("stream_id", streamId).put("codec", config.codec).put("mode", config.opusApp)
        .put("frame_ms", config.frameMs).put("bitrate_kbps", config.bitrateKbps).put("red_depth", config.redDepth)

private fun JSONObject.audioConfig(): StreamAudioConfig? {
    return StreamAudioConfig(
        opt("codec") as? String ?: return null,
        opt("mode") as? String ?: return null,
        opt("frame_ms") as? Int ?: return null,
        opt("bitrate_kbps") as? Int ?: return null,
        opt("red_depth") as? Int ?: return null,
    )
}

internal data class ShareStatus(
    val generation: Long?,
    val state: String,
    val detail: String = "",
    val stopReason: String = "user_stop",
    val notifyStop: Boolean = true,
)

internal data class LinkInfo(
    val state: String = "Idle",
    val peer: String? = null,
    val mode: TransportMode? = null,
    val udpBound: Boolean = false,
    val telemetry: String? = mode?.telemetry,
    val sessionGeneration: Long? = null,
    val peerFingerprint: String? = null,
    val channel: LinkChannel? = null,
)

internal enum class LinkChannel { USB, LAN, BLUETOOTH, USB_TETHER, NETWORK }

internal enum class ConfigProposalState { IDLE, PENDING, REJECTED }
internal data class StreamConfigState(
    val activeConfig: StreamAudioConfig?,
    val proposalState: ConfigProposalState = ConfigProposalState.IDLE,
    val requestedConfig: StreamAudioConfig? = null,
)

/** One instance per connection, accessed under the server guard. Only a user action arms an open. */
internal class PlaybackPresets(
    private val framing: LinkFraming,
    private val bluetooth: Boolean,
    private val selected: () -> AudioPresetId?,
) {
    private val onOpen = mutableMapOf<Int, StreamAudioConfig>()

    fun buffer() = (selected() ?: AudioPresetId.BALANCED).buffer.forTransport(bluetooth)

    fun select(active: (Int) -> Boolean, apply: (Int, StreamAudioConfig, ReceiverBuffer) -> Unit) {
        val preset = selected() ?: return
        val config = preset.config(framing, bluetooth)
        val buffer = preset.buffer.forTransport(bluetooth)
        for (id in playbackStreams) {
            if (active(id)) apply(id, config, buffer)
            else onOpen[id] = config
        }
    }

    fun opened(id: Int, declared: StreamAudioConfig) = onOpen.remove(id)?.takeUnless { it == declared }
}

internal data class LinkStats(
    val sessionId: String,
    val mode: TransportMode,
    val epoch: Int,
    val rttUs: Long,
    val sent: Long,
    val expired: Long,
    val queueDrops: Long,
    val writeP99Ms: Double,
    val authFailures: Long,
    val replayDrops: Long,
    val degraded: Boolean,
    val telemetry: String = mode.telemetry,
)

internal interface PeerConnection : Closeable {
    val inputStream: InputStream
    val outputStream: OutputStream
    val expectedTransport: TransportMode
    val isBluetooth: Boolean
    val isClosed: Boolean
    val peerAddress: InetAddress?
    val maxWriteChunk: Int
    val audioDeadlineUs: Long
    fun setReadTimeout(ms: Int)
}

internal class TcpPeerConnection(private val socket: Socket) : PeerConnection {
    fun localChannel(): LinkChannel {
        if (expectedTransport == TransportMode.STREAM_MULTIPLEX) return LinkChannel.USB
        val name = runCatching {
            NetworkInterface.getByInetAddress(socket.localAddress)?.name?.lowercase(java.util.Locale.ROOT)
        }.getOrNull().orEmpty()
        return when {
            name.startsWith("rndis") || name.startsWith("usb") || name.startsWith("ncm") -> LinkChannel.USB_TETHER
            name.startsWith("wlan") || name.startsWith("wifi") -> LinkChannel.LAN
            else -> LinkChannel.NETWORK
        }
    }

    override val inputStream: InputStream get() = socket.getInputStream()
    override val outputStream: OutputStream get() = socket.getOutputStream()
    override val expectedTransport = if (socket.inetAddress.isLoopbackAddress)
        TransportMode.STREAM_MULTIPLEX else TransportMode.LAN_SPLIT_UDP
    override val isBluetooth = false
    override val isClosed: Boolean get() = socket.isClosed
    override val peerAddress: InetAddress get() = socket.inetAddress
    override val maxWriteChunk = Int.MAX_VALUE
    override val audioDeadlineUs = AUDIO_DEADLINE_US

    override fun setReadTimeout(ms: Int) { socket.soTimeout = ms }
    override fun close() = socket.close()
}

internal class RfcommPeerConnection(private val socket: BluetoothSocket) : PeerConnection {
    private val closed = AtomicBoolean()
    override val inputStream: InputStream get() = socket.inputStream
    override val outputStream: OutputStream get() = socket.outputStream
    override val expectedTransport = TransportMode.STREAM_MULTIPLEX
    override val isBluetooth = true
    override val isClosed: Boolean get() = closed.get()
    override val peerAddress: InetAddress? = null
    override val maxWriteChunk: Int get() = socket.maxTransmitPacketSize.takeIf { it > 0 } ?: Int.MAX_VALUE
    override val audioDeadlineUs = BLUETOOTH_AUDIO_DEADLINE_US

    // The link timer closes the socket to interrupt an RFCOMM read.
    override fun setReadTimeout(ms: Int) = Unit
    override fun close() {
        if (closed.compareAndSet(false, true)) socket.close()
    }
}

/** Accessed under the listener lock. A retired connection can only clean up its own slot. */
private class PeerHandshakeSlot(private val guard: Any) {
    data class FinalWrite(val peer: PeerConnection, val attemptId: String?, val expiresAtMs: Long)

    var connection: PeerConnection? = null
        private set
    var challenge: SasChallenge? = null
    var finalWrite: FinalWrite? = null
        private set

    fun accept(peer: PeerConnection): Boolean {
        if (connection != null) return false
        connection = peer
        return true
    }

    fun remove(peer: PeerConnection): Boolean {
        if (connection !== peer) return false
        connection = null
        finalWrite = null
        challenge?.resolve(false)
        challenge = null
        return true
    }

    fun beginFinalWrite(peer: PeerConnection, attemptId: String?, nowMs: Long): FinalWrite? {
        if (connection !== peer || challenge?.attemptId != attemptId) return null
        return FinalWrite(peer, attemptId, nowMs + HANDSHAKE_TIMEOUT_MS).also { finalWrite = it }
    }

    fun finishFinalWrite(write: FinalWrite, nowMs: Long): Boolean {
        if (finalWrite !== write || nowMs >= write.expiresAtMs) return false
        finalWrite = null
        return true
    }

    fun reject(attemptId: String, onReleased: () -> Unit): Boolean {
        val rejected = synchronized(guard) {
            val peer = connection ?: return false
            val active = challenge?.takeIf { it.attemptId == attemptId } ?: return false
            // Once Msg 5 is verified, the reader owns the socket until it flushes Msg 6.
            if (!active.rejectAndShouldClose()) return true
            remove(peer)
            onReleased()
            peer
        }
        runCatching { rejected.close() }
        return true
    }
}

internal open class ListenerSockets {
    open fun tcp(): ServerSocket = ServerSocket().apply { reuseAddress = true }
    open fun bindTcp(socket: ServerSocket) = socket.bind(InetSocketAddress(TCP_PORT), 8)
    open fun discovery() = DatagramSocket(DISCOVERY_PORT)
    open fun media() = DatagramSocket(UDP_PORT)
    open fun peer(socket: Socket): PeerConnection = TcpPeerConnection(socket)
}

internal class MimiWireServer(
    private val identity: FileIdentityStore,
    private val qr: QrPairing,
    private val authenticatedModel: String,
    private val appVersion: String,
    private val onLink: (LinkInfo) -> Unit,
    private val onBluetoothListening: (Boolean) -> Unit,
    private val onSas: (SasChallenge?) -> Unit,
    private val onLanStreaming: (Boolean) -> Unit,
    private val onFailure: (String) -> Unit,
    private val onPeerStreamStop: (Int, String, CaptureSession) -> Unit,
    private val authorizeSas: () -> Boolean,
    private val onMicRequest: (Boolean, String, () -> Boolean) -> Unit,
    private val onPlaybackChanged: () -> Unit,
    private val onRootPlaybackRequested: (Long) -> Unit,
    private val selectedPreset: () -> AudioPresetId?,
    private val isStreamMuted: (Int) -> Boolean = { false },
    private val streamGain: (Int) -> Float = { 1f },
    private val shouldIsolatePlayback: () -> Boolean = { false },
    private val elapsedMs: () -> Long = SystemClock::elapsedRealtime,
    private val discoveryModel: String = "MimiWire Android",
    private val sockets: ListenerSockets = ListenerSockets(),
    private val retryDelayMs: (Int) -> Long = { retryDelays[it.coerceAtMost(retryDelays.lastIndex)] },
) : Closeable {
    private val guard = Any()
    private val closed = AtomicBoolean()
    private val stopped = CountDownLatch(1)
    private var failureReported = false
    private var acceptor: ServerSocket? = null
    private var bluetoothAcceptor: BluetoothServerSocket? = null
    private var bluetoothStarting = false
    private var bluetoothRestartRequested = false
    private var linkTimer: Thread? = null
    private var discovery: DatagramSocket? = null
    private var media: DatagramSocket? = null
    private val handshakeSlot = PeerHandshakeSlot(guard)
    private val pending get() = handshakeSlot.connection
    private var handshakeDeadline = 0L
    private val sas get() = handshakeSlot.challenge
    private var session: Session? = null
    private val shares = Array(4) { ShareStatus(null, "stopped") }
    private val highestGeneration = LongArray(4)
    private val retiredGeneration = LongArray(4)
    @Volatile var streamTarget1: StreamTarget? = null
        private set
    @Volatile var streamTarget3: StreamTarget? = null
        private set
    @Volatile var playbackEngine: PlaybackEngine? = null
        private set
    @Volatile var playbackState = "stopped"
        private set
    @Volatile var playbackEngine4: PlaybackEngine? = null
        private set
    @Volatile var playbackState4 = "stopped"
        private set
    private var lanStreaming = false
    private var playbackIsolationRequested = false

    private fun hasPlayback() = playbackEngine != null || playbackEngine4 != null

    fun hasActiveOrClosingPlayback(): Boolean = synchronized(guard) {
        hasPlayback() || session?.arbitration?.hasPending == true || hasGlobalClosingPlayback()
    }

    fun captureSession(): CaptureSession? = synchronized(guard) { session?.captureSession() }

    fun withCaptureSession(scope: CaptureSession, action: () -> Boolean): Boolean = synchronized(guard) {
        if (session?.captureSession() != scope) return false
        action()
    }

    fun setRootRecovery(scope: CaptureSession, armed: Boolean): Boolean = synchronized(guard) {
        val active = session ?: return false
        if (active.captureSession() != scope) return false
        active.arbitration.rootRecoveryArmed = armed
        true
    }

    fun tryAcquireRootCapture(
        scope: CaptureSession, afterPlayback: Boolean, input: () -> RootSubmixAudioSource,
    ): RootSubmixAudioSource? = synchronized(guard) {
        val active = session ?: return null
        if (active.captureSession() != scope || rootCapture.occupied || hasActiveOrClosingPlayback()) return null
        if (afterPlayback && !active.arbitration.recoveryDue(hasPlayback(), playbackReleases.snapshot())) return null
        input().takeIf(rootCapture::acquire)?.also { active.arbitration.rootRecoveryArmed = false }
    }

    fun hasRootPlaybackRequest(generation: Long): Boolean = synchronized(guard) {
        session?.takeIf { it.captureSession()?.generation == generation }?.arbitration?.hasPending == true
    }

    fun startQueuedPlaybacks(generation: Long) {
        val replaced = synchronized(guard) {
            val active = session ?: return
            if (active.captureSession()?.generation != generation) return
            val engines = active.arbitration.takePending(generation, rootCapture.occupied).mapNotNull { (id, format) ->
                active.startPlayback(id, format)
            }
            active.arbitration.update(hasPlayback())
            engines
        }
        replaced.forEach(::closePlaybackAsync)
    }

    private fun finishClosePlayback(engine: PlaybackEngine?) {
        if (engine == null) return
        try {
            runCatching { engine.close() }
        } finally {
            playbackReleases.complete()
            val notify = synchronized(guard) {
                !closed.get() && !hasActiveOrClosingPlayback()
            }
            if (notify) onPlaybackChanged()
        }
    }

    fun playbackEngine(streamId: Int) = when (streamId) {
        2 -> playbackEngine
        4 -> playbackEngine4
        else -> null
    }

    fun setPlaybackIsolation(isolated: Boolean): Boolean {
        val swapped = LinkedHashSet<PlaybackEngine>()
        repeat(4) {
            val engines = synchronized(guard) {
                playbackIsolationRequested = isolated
                listOfNotNull(playbackEngine, playbackEngine4)
            }
            for (engine in engines) {
                if (engine in swapped && engine.isIsolated == isolated) continue
                if (!engine.setIsolateFromMusicSync(isolated)) {
                    if (isolated) {
                        synchronized(guard) { playbackIsolationRequested = false }
                        swapped.forEach { it.setIsolateFromMusicSync(false) }
                    }
                    return false
                }
                swapped.add(engine)
            }
            val settled = synchronized(guard) {
                val current = listOfNotNull(playbackEngine, playbackEngine4)
                current.all { it.isIsolated == isolated }
            }
            if (settled) return true
        }
        if (isolated) {
            synchronized(guard) { playbackIsolationRequested = false }
            swapped.forEach { it.setIsolateFromMusicSync(false) }
        }
        return false
    }

    fun setPlaybackGain(streamId: Int, gain: Float) {
        synchronized(guard) { playbackEngine(streamId)?.linearGain = gain }
    }

    fun setPlaybackMuted(streamId: Int, muted: Boolean) {
        synchronized(guard) { playbackEngine(streamId)?.muted = muted }
    }

    private fun setPlaybackEngine(streamId: Int, engine: PlaybackEngine?) {
        if (streamId == 2) playbackEngine = engine else playbackEngine4 = engine
    }

    private fun setPlaybackState(streamId: Int, state: String) {
        if (streamId == 2) playbackState = state else playbackState4 = state
    }

    fun streamTarget(streamId: Int) = when (streamId) {
        1 -> streamTarget1
        3 -> streamTarget3
        else -> null
    }

    fun start(context: Context? = null) {
        try {
            identity.identity
            synchronized(guard) {
                check(!closed.get() && linkTimer == null)
                onLink(LinkInfo("Discovering"))
                listen("mw-tcp-listener") {
                    supervise(::openTcp, { acceptor = it }, ServerSocket::isClosed, ::acceptTcp)
                }
                listen("mw-discovery", critical = false) { discover() }
                listen("mw-udp") { receiveUdp() }
                linkTimer = listen("mw-link-timer") { monitorLink() }
            }
            if (context != null) enableBluetoothListener(context)
        } catch (error: Exception) {
            close()
            throw error
        }
    }

    private fun openTcp(): ServerSocket {
        val socket = sockets.tcp()
        try {
            sockets.bindTcp(socket)
            return socket
        } catch (error: Exception) {
            runCatching { socket.close() }
            throw error
        }
    }

    private fun openMedia(): DatagramSocket {
        val socket = sockets.media()
        try {
            runCatching { socket.trafficClass = 0xB8 }
            socket.sendBufferSize = 32_768
            return socket
        } catch (error: Exception) {
            socket.close()
            throw error
        }
    }

    @SuppressLint("MissingPermission")
    fun enableBluetoothListener(context: Context) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
            context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) !=
            PackageManager.PERMISSION_GRANTED) return
        val app = context.applicationContext
        startBluetoothListener {
            val adapter = app.getSystemService(BluetoothManager::class.java)?.adapter ?: return@startBluetoothListener
            supervise(open = {
                if (adapter.isEnabled) adapter.listenUsingRfcommWithServiceRecord("MimiWire", SERVICE_UUID)
                else null
            }, publish = { socket ->
                bluetoothAcceptor = socket
                onBluetoothListening(socket != null)
            }, isClosed = { !adapter.isEnabled }) { socket ->
                acceptPeer(RfcommPeerConnection(socket.accept()))
            }
        }
    }

    internal fun startBluetoothListener(worker: () -> Unit) {
        synchronized(guard) {
            if (closed.get() || linkTimer == null) return
            if (bluetoothStarting) {
                bluetoothRestartRequested = true
                return
            }
            bluetoothStarting = true
            listen("mw-bt-listener", critical = false) {
                try {
                    worker()
                } finally {
                    synchronized(guard) {
                        bluetoothStarting = false
                        // STATE_ON may have arrived while the old worker was exiting.
                        val restart = bluetoothRestartRequested
                        bluetoothRestartRequested = false
                        if (!closed.get() && restart) startBluetoothListener(worker)
                    }
                }
            }
        }
    }

    private fun listen(name: String, critical: Boolean = true, action: () -> Unit): Thread =
        thread(name = name, isDaemon = true) {
            try {
                action()
            } catch (error: Exception) {
                // SDP/permission loss and discovery exhaustion never stop the service.
                synchronized(guard) {
                    if (critical && !closed.get() && !failureReported) {
                        failureReported = true
                        onFailure(error.message ?: name)
                    }
                }
            }
        }

    // One worker owns each bind/retirement cycle. A successful bind alone is
    // not progress: a replacement that immediately fails still spends the budget.
    private fun <S : Closeable> supervise(
        open: () -> S?, publish: (S?) -> Unit, isClosed: (S) -> Boolean, step: (S) -> Unit,
    ) {
        var socket: S? = null
        var failures = 0
        var socketFailures = 0
        var rebuilds = 0

        fun retire() = synchronized(guard) {
            val old = socket ?: return@synchronized
            socket = null
            runCatching { old.close() }
            if (!closed.get()) publish(null)
        }

        try {
            while (!closed.get()) {
                try {
                    val current = socket ?: run {
                        if (closed.get()) return
                        val bound = open() ?: return
                        synchronized(guard) {
                            if (closed.get()) {
                                bound.close()
                                return
                            }
                            socket = bound
                            publish(bound)
                        }
                        bound
                    }
                    step(current)
                    failures = 0
                    socketFailures = 0
                    rebuilds = 0
                } catch (error: IOException) {
                    if (closed.get()) return
                    val current = socket
                    if (current == null || isClosed(current) || ++socketFailures >= SOCKET_FAILURE_LIMIT) {
                        retire()
                        socketFailures = 0
                        if (rebuilds++ >= MAX_REBUILDS) throw error
                    }
                    if (stopped.await(retryDelayMs(failures++), TimeUnit.MILLISECONDS)) return
                }
            }
        } finally {
            retire()
        }
    }

    private fun discover() {
        val buffer = ByteArray(1025)
        val packet = DatagramPacket(buffer, buffer.size)
        val announce = control("announce").put("device_id", identity.identity.id)
            .put("device_name", discoveryModel).put("tcp_port", TCP_PORT).put("udp_port", UDP_PORT)
            .put("capabilities", capabilities()).toString().toByteArray()
        supervise(sockets::discovery, { discovery = it }, DatagramSocket::isClosed) { socket ->
            packet.length = buffer.size
            socket.receive(packet)
            if (packet.length > 1024) return@supervise
            val probe = runCatching { JSONObject(String(buffer, 0, packet.length, Charsets.UTF_8)) }.getOrNull()
            if (probe?.opt("v") != 1 || probe.opt("op") != "discover" ||
                probe.opt("client_id") !is String || probe.opt("client_name") !is String) return@supervise
            socket.send(DatagramPacket(announce, announce.size, packet.socketAddress))
        }
    }

    private fun acceptTcp(tcp: ServerSocket) {
        val socket = tcp.accept()
        try {
            socket.tcpNoDelay = true
            socket.sendBufferSize = 32_768
        } catch (_: IOException) {
            runCatching { socket.close() }
            return
        }
        acceptPeer(sockets.peer(socket))
    }

    internal fun acceptPeer(connection: PeerConnection) {
        val accepted = synchronized(guard) {
            if (closed.get() || !handshakeSlot.accept(connection)) false else {
                handshakeDeadline = monotonicUs() + HANDSHAKE_TIMEOUT_MS * 1_000L
                onLink(LinkInfo("Handshaking", telemetry = if (connection.isBluetooth) "bt_rfcomm" else null))
                true
            }
        }
        if (accepted) {
            thread(name = "mw-control-reader", isDaemon = true) { serve(connection) }
        } else {
            runCatching { connection.use { if (!closed.get()) HandshakeServer.busy(it.outputStream) } }
        }
    }

    // Called under guard both at negotiation and immediately before pinning.
    private fun transportReady(mode: TransportMode) =
        mode != TransportMode.LAN_SPLIT_UDP || media?.isClosed == false

    private fun serve(connection: PeerConnection) {
        var connected: Session? = null
        try {
            connection.setReadTimeout(HANDSHAKE_TIMEOUT_MS)
            val input = connection.inputStream
            val output = connection.outputStream
            val handshake = HandshakeServer(identity, qr, UDP_PORT, { challenge ->
                synchronized(guard) {
                    if (pending === connection && !connection.isClosed && !closed.get()) {
                        handshakeSlot.challenge = challenge
                        if (challenge != null) handshakeDeadline = monotonicUs() + 120_000_000L
                        onSas(challenge)
                    } else {
                        challenge?.resolve(false)
                    }
                }
            }, authorizeSas = authorizeSas, allowedTransport = connection.expectedTransport,
                canUseTransport = { synchronized(guard) { transportReady(it) } }, elapsedMs = elapsedMs)
            val result = handshake.run(input, output, { timeout ->
                synchronized(guard) {
                    if (pending === connection && sas == null) handshakeDeadline = monotonicUs() + timeout * 1_000L
                }
                connection.setReadTimeout(timeout)
            }, writeVerifiedFinish = { attemptId, write ->
                writeHandshakeFinish(connection, attemptId, write)
            }) { mode, commit ->
                synchronized(guard) {
                    if (pending !== connection || connection.isClosed || closed.get() ||
                        monotonicUs() > handshakeDeadline || !transportReady(mode)) null else commit()
                }
            } ?: return
            val link = Session(connection, result)
            connected = link
            connection.setReadTimeout((LINK_TIMEOUT_US / 1_000).toInt())
            synchronized(guard) {
                if (pending !== connection || connection.isClosed || closed.get() ||
                    !identity.isPaired(result.fingerprint)) return
                if (!transportReady(link.mode)) return
                session = link
                link.start()
            }
            val reader = StreamFrameReader()
            val chunk = ByteArray(8192)
            while (!link.closed.get()) {
                val count = try {
                    input.read(chunk)
                } catch (_: java.net.SocketTimeoutException) {
                    if (link.isTimedOut()) break
                    continue
                }
                if (count < 0) {
                    reader.end()
                    break
                }
                reader.feed(chunk, count) { link.receive(it, LinkFraming.STREAM, null) }
            }
        } catch (_: Exception) {
            // Malformed handshakes and broken peer sockets are scoped to this session.
        } finally {
            connected?.close()
            runCatching { connection.close() }
            val playbackToClose = synchronized(guard) {
                val hadSas = sas != null
                if (handshakeSlot.remove(connection)) {
                    if (hadSas && !closed.get()) onSas(null)
                    val stopped = session?.detachPlaybacks()
                    session = null
                    for (id in intArrayOf(1, 3)) {
                        val gen = maxOf(highestGeneration[id], shares[id].generation ?: 0L, streamTarget(id)?.generation ?: 0L)
                        if (gen > retiredGeneration[id]) retiredGeneration[id] = gen
                        setTarget(id, null)
                        shares[id] = ShareStatus(null, "stopped", "disconnected", "disconnected", notifyStop = false)
                    }
                    if (!closed.get()) onLink(LinkInfo("Disconnected"))
                    stopped
                } else null
            }
            playbackToClose?.forEach(::finishClosePlayback)
        }
    }

    fun resolveSasAttempt(attemptId: String, accepted: Boolean): Boolean {
        if (!accepted) return handshakeSlot.reject(attemptId) {
            onSas(null)
            if (!closed.get()) onLink(LinkInfo("Disconnected"))
        }
        return synchronized(guard) {
            if (closed.get() || session != null || sas?.attemptId != attemptId) return false
            sas?.resolve(true)
            true
        }
    }

    private fun receiveUdp() {
        // One extra byte makes an oversized datagram distinguishable after truncation.
        val buffer = ByteArray(1233)
        val packet = DatagramPacket(buffer, buffer.size)
        supervise(::openMedia, { socket ->
            // The port is exclusive. Retire the LAN session before rebinding;
            // serve() cannot install another LAN session while media is absent.
            media = socket
            if (socket == null) session?.takeIf { it.mode == TransportMode.LAN_SPLIT_UDP }?.close()
        }, DatagramSocket::isClosed) { socket ->
            packet.length = buffer.size
            socket.receive(packet)
            val active = synchronized(guard) { session }
            if (active?.mode != TransportMode.LAN_SPLIT_UDP || active.closed.get()) return@supervise
            val source = packet.socketAddress as InetSocketAddress
            if (source.address != active.peerAddress || !wireSizeMatches(buffer, packet.length, LinkFraming.UDP))
                return@supervise
            try {
                active.receive(buffer.copyOf(packet.length), LinkFraming.UDP, source)
            } catch (_: IOException) {
                if (!socket.isClosed) active.close()
            }
        }
    }

    fun registerCaptureGeneration(streamId: Int, generation: Long, expectedSession: CaptureSession? = null): Boolean = synchronized(guard) {
        require(streamId == 1 || streamId == 3)
        if (expectedSession != null && session?.captureSession() != expectedSession) return false
        if (generation > highestGeneration[streamId]) highestGeneration[streamId] = generation
        true
    }

    fun updateShare(status: ShareStatus, streamId: Int = 1, force: Boolean = false,
                    expectedSession: CaptureSession? = null) = synchronized(guard) {
        require(streamId == 1 || streamId == 3)
        if (expectedSession != null && session?.captureSession() != expectedSession) return
        if (status.generation != null) {
            if (status.generation <= retiredGeneration[streamId]) return
            if (status.generation > highestGeneration[streamId]) highestGeneration[streamId] = status.generation
        }
        if (shares[streamId] != status || force) {
            shares[streamId] = status
            session?.applyShare(streamId, status, force)
        }
    }

    fun proposeStreamConfig(streamId: Int, config: StreamAudioConfig) = synchronized(guard) {
        require(streamId in 1..4)
        session?.propose(streamId, config, local = true)
    }

    fun applySelectedPreset(generation: Long) = synchronized(guard) {
        session?.takeIf { it.captureSession()?.generation == generation }?.applySelectedPreset()
    }

    fun streamConfigs(): Map<Int, StreamConfigState> = synchronized(guard) {
        session?.streamConfigs() ?: emptyMap()
    }

    fun sendStreamStop(streamId: Int, reason: String) {
        require(isPlaybackStream(streamId))
        val engine = synchronized(guard) { session?.detachPlayback(streamId, reason) }
        closePlaybackAsync(engine)
    }

    private fun closePlaybackAsync(engine: PlaybackEngine?) {
        if (engine != null) {
            runCatching {
                thread(name = "mw-rx-close", isDaemon = true) { finishClosePlayback(engine) }
            }.onFailure {
                finishClosePlayback(engine)
            }
        }
    }

    fun forgetPeers() = synchronized(guard) {
        identity.forgetPeers()
        sas?.resolve(false)
        qr.clear()
        runCatching { pending?.close() }
        session?.close()
    }

    fun revokePeer(fingerprint: String) = synchronized(guard) {
        identity.revokePeer(fingerprint)
        qr.cancelFingerprint(fingerprint)
        if (session?.fingerprint == fingerprint) session?.close()
    }

    private fun writeHandshakeFinish(connection: PeerConnection, attemptId: String?, write: () -> Unit): Boolean {
        val finalWrite = synchronized(guard) {
            if (closed.get() || connection.isClosed) null
            else handshakeSlot.beginFinalWrite(connection, attemptId, elapsedMs())
        } ?: return false
        write()
        return synchronized(guard) {
            handshakeSlot.finishFinalWrite(finalWrite, elapsedMs()).also { written ->
                if (written) handshakeDeadline = monotonicUs() + HANDSHAKE_TIMEOUT_MS * 1_000L
            }
        }
    }

    internal fun expireHandshake() {
        val retired = synchronized(guard) {
            if (closed.get() || session != null) return
            val finalWrite = handshakeSlot.finalWrite
            if (finalWrite != null) {
                if (elapsedMs() < finalWrite.expiresAtMs || sas?.attemptId != finalWrite.attemptId ||
                    !handshakeSlot.remove(finalWrite.peer)) return
                if (finalWrite.attemptId != null) onSas(null)
                onLink(LinkInfo("Disconnected"))
                finalWrite.peer
            } else {
                val peer = pending ?: return
                val sasExpired = sas?.let { elapsedMs() >= it.expiresAtElapsedMs } == true
                if (monotonicUs() <= handshakeDeadline && !sasExpired) return
                if (sas?.rejectAndShouldClose() == false) return
                runCatching { peer.close() }
                return
            }
        }
        runCatching { retired.close() }
    }

    private fun monitorLink() {
        var nextPing = monotonicUs() + 1_000_000L
        while (!closed.get()) {
            Thread.sleep(250)
            val now = monotonicUs()
            expireHandshake()
            val active = synchronized(guard) { session }
            if (now >= nextPing) {
                active?.keepalive()
                nextPing = now + 1_000_000L
            }
        }
    }

    fun stats(streamId: Int = 1): LinkStats? = synchronized(guard) {
        if (streamId in 1..4) session?.stats(streamId) else null
    }

    private fun setTarget(streamId: Int, target: StreamTarget?) {
        if (streamId == 1) streamTarget1 = target else streamTarget3 = target
        updateLanStreaming()
    }

    private fun updateLanStreaming() {
        val isLan = session?.mode == TransportMode.LAN_SPLIT_UDP &&
            (streamTarget1 != null || streamTarget3 != null || playbackEngine != null || playbackEngine4 != null)
        if (isLan != lanStreaming) {
            lanStreaming = isLan
            onLanStreaming(isLan)
        }
    }

    override fun close() {
        val playbackToClose = synchronized(guard) {
            if (!closed.compareAndSet(false, true)) return
            stopped.countDown()
            sas?.resolve(false)
            handshakeSlot.challenge = null
            onSas(null)
            runCatching { acceptor?.close() }
            bluetoothAcceptor?.let {
                runCatching { it.close() }
                bluetoothAcceptor = null
                onBluetoothListening(false)
            }
            linkTimer?.interrupt()
            discovery?.close()
            media?.close()
            val stopped = session?.detachPlaybacks()
            session?.close()
            runCatching { pending?.close() }
            setTarget(1, null)
            setTarget(3, null)
            stopped
        }
        playbackToClose?.forEach(::finishClosePlayback)
    }

    internal class StreamTarget internal constructor(
        val streamId: Int,
        val generation: Long,
        initialFormat: StreamFormat,
        val link: LinkFraming,
        private val audioDeadlineUs: Long,
        private val reserve: () -> Long,
        private val send: (Long, ByteArray, ByteArray, Long) -> Unit,
        private val ack: (StreamFormat) -> Unit,
        private val reject: (StreamAudioConfig) -> Unit,
    ) {
        private val proposals = ArrayBlockingQueue<StreamAudioConfig>(16)
        @Volatile var format = initialFormat
        fun reserveSequence() = reserve()
        fun send(sequence: Long, header: ByteArray, payload: ByteArray, capturedUs: Long) =
            send.invoke(sequence, header, payload, capturedUs + audioDeadlineUs)

        fun pollProposal(): StreamAudioConfig? = proposals.poll()
        fun offerProposal(config: StreamAudioConfig) = proposals.offer(config)
        fun acknowledge(next: StreamFormat) = ack(next)
        fun rejectConfig(config: StreamAudioConfig) = reject(config)
    }

    private inner class Session(
        private val connection: PeerConnection,
        handshake: HandshakeResult,
    ) : Closeable {
        val closed = AtomicBoolean()
        val mode = handshake.mode
        val fingerprint = handshake.fingerprint
        val generation = sessionGenerations.incrementAndGet()
        val arbitration = PlaybackArbitration<StreamFormat>(generation, elapsedMs)
        val peerAddress = connection.peerAddress
        private val isBluetooth = connection.isBluetooth
        private val telemetry = if (isBluetooth) "bt_rfcomm" else mode.telemetry
        private val channel = when {
            isBluetooth -> LinkChannel.BLUETOOTH
            connection is TcpPeerConnection -> connection.localChannel()
            else -> LinkChannel.NETWORK
        }
        private val keys = handshake.keys
        private val id = UUID.randomUUID().toString()
        private val windows = Array(5) { ReplayWindow() }
        private val rxGuard = Any()
        private val txGuard = Any()
        private val nextControl = AtomicLong()
        private val outbound = Array(5) { OutboundStats() }
        private val authFailures = AtomicLong()
        private val replayDrops = AtomicLong()
        private val rtt = AtomicLong(-1)
        private val queue = StreamQueue()
        @Volatile private var lastRx = monotonicUs()
        @Volatile private var pingId = -1L
        @Volatile private var peer: String? = null
        @Volatile private var endpoint: InetSocketAddress? = null
        private val framing = if (mode == TransportMode.LAN_SPLIT_UDP) LinkFraming.UDP else LinkFraming.STREAM
        private val playbackPresets = PlaybackPresets(framing, isBluetooth, selectedPreset)
        private val advertised = arrayOfNulls<ShareStatus>(4)
        private val defaultConfig = if (isBluetooth) StreamAudioConfig.BLUETOOTH_DEFAULT else StreamAudioConfig.forLink(framing)
        private val lastFormats = Array(5) { StreamFormat(defaultConfig, 0) }
        private val started = BooleanArray(5)
        private val proposed = arrayOfNulls<StreamAudioConfig>(5)
        private val nextProposal = arrayOfNulls<StreamAudioConfig>(5)
        private val rejected = arrayOfNulls<StreamAudioConfig>(5)

        fun captureSession(): CaptureSession? =
            if (peer == null || closed.get()) null else arbitration.captureSession

        fun start() {
            sendJson(control("hello").put("device_id", identity.identity.id).put("device_name", authenticatedModel)
                .put("platform", "android").put("app_ver", appVersion).put("capabilities", capabilities(isBluetooth)))
            thread(name = "mw-stream-writer", isDaemon = true) { writeLoop() }
        }

        // Only the writer updates this counter. Keep it across expired audio
        // frames so short deadlines cannot mask a permanently broken sender.
        private var sendFailures = 0

        private fun sendUdp(frame: QueuedFrame, destination: InetSocketAddress): Boolean {
            val packet = DatagramPacket(frame.bytes, frame.bytes.size, destination)
            while (!closed.get()) {
                val socket = synchronized(guard) {
                    if (session !== this || closed.get()) return false
                    media ?: return false
                }
                try {
                    socket.send(packet)
                    sendFailures = 0
                    return true
                } catch (_: IOException) {
                    if (closed.get()) return false
                    if (socket.isClosed || ++sendFailures >= SOCKET_FAILURE_LIMIT) {
                        // Wake the sole rebinder in receiveUdp. A retired writer
                        // must never invalidate a replacement socket or session.
                        synchronized(guard) {
                            if (session === this && media === socket) {
                                socket.close()
                                close()
                            }
                        }
                        return false
                    }
                    if (stopped.await(retryDelayMs(sendFailures - 1), TimeUnit.MILLISECONDS)) return false
                    val target = frame.audioTarget
                    if (target != null && streamTarget(target.streamId) !== target) return false
                    val now = monotonicUs()
                    if (now > frame.deadlineUs) {
                        if (target != null) outbound[target.streamId].recordExpiry(now)
                        return false
                    }
                }
            }
            return false
        }

        private fun writeLoop() {
            try {
                val output = connection.outputStream
                val maxChunk = connection.maxWriteChunk
                while (!closed.get()) {
                    val frame = queue.take() ?: break
                    val target = frame.audioTarget
                    if (target != null && streamTarget(target.streamId) !== target) continue
                    val now = monotonicUs()
                    if (now > frame.deadlineUs) {
                        if (target != null) outbound[target.streamId].recordExpiry(now)
                        continue
                    }
                    if (frame.udpDestination != null) {
                        if (!sendUdp(frame, frame.udpDestination)) continue
                    } else {
                        for (offset in frame.bytes.indices step maxChunk) {
                            output.write(frame.bytes, offset, minOf(maxChunk, frame.bytes.size - offset))
                        }
                    }
                    if (target != null) {
                        val stats = outbound[target.streamId]
                        stats.writes.recordWrite(monotonicUs() - now)
                        stats.sent.incrementAndGet()
                    }
                }
            } catch (_: Exception) {
                close()
            }
        }

        private fun reserve(counter: AtomicLong): Long {
            val number = counter.getAndIncrement()
            if (number > LAST_SEQUENCE) {
                connection.close()
                throw IOException("MimiWire sequence exhausted")
            }
            return number
        }

        private fun sendJson(json: JSONObject) = sendControl(WireHeader.JSON, json.toString().toByteArray(), null)

        private fun sendControl(
            type: Int, payload: ByteArray, destination: InetSocketAddress?,
            expectedTarget: StreamTarget? = null, onQueued: () -> Unit = {},
        ) {
            val accepted = synchronized(txGuard) {
                if (closed.get()) return
                if (expectedTarget != null && streamTarget(expectedTarget.streamId) !== expectedTarget) return
                val number = reserve(nextControl)
                val header = WireHeader(type, 0, 0, 0, number.toInt(), 0, payload.size, 0)
                val wire = ProtocolCrypto.seal(keys.phoneToPc, 1, (number ushr 32).toInt(), header.bytes(),
                    payload, prefixed = destination == null)
                queue.control(wire, destination).also { if (it) onQueued() }
            }
            if (!accepted) close()
        }

        private fun sendAudio(
            stream: StreamTarget, number: Long, header: ByteArray, payload: ByteArray, deadline: Long,
        ) {
            if (closed.get() || streamTarget(stream.streamId) !== stream) return
            val stats = outbound[stream.streamId]
            val now = monotonicUs()
            if (now > deadline) {
                stats.recordExpiry(now)
                return
            }
            val tcp = stream.link == LinkFraming.STREAM
            val wire = synchronized(txGuard) {
                if (closed.get() || streamTarget(stream.streamId) !== stream) return
                ProtocolCrypto.seal(keys.phoneToPc, 1, (number ushr 32).toInt(), header, payload, prefixed = tcp)
            }
            val destination = if (tcp) null else endpoint ?: return
            if (!queue.audio(wire, deadline, stream, destination)) stats.queueDrops.incrementAndGet()
        }

        fun applyShare(streamId: Int, status: ShareStatus, force: Boolean = false) {
            if (peer == null || closed.get()) return
            if (mode == TransportMode.LAN_SPLIT_UDP && endpoint == null && status.generation != null) return
            if (!force && status == advertised[streamId]) return
            val previous = streamTarget(streamId)
            val generation = status.generation
            if (previous != null && previous.generation != generation) {
                synchronized(txGuard) {
                    lastFormats[streamId] = previous.format
                    setTarget(streamId, null)
                    queue.clearAudio(previous)
                }
                clearProposal(streamId)
                if (status.state != "waiting_auth" && status.notifyStop) {
                    sendJson(control("stream_stop").put("stream_id", streamId).put("reason", status.stopReason))
                }
            }
            if (generation != null && streamTarget(streamId) == null) {
                val previousFormat = lastFormats[streamId]
                val config = selectedPreset()?.config(framing, isBluetooth) ?: defaultConfig
                val epoch = if (!started[streamId] || config.codec == previousFormat.config.codec) previousFormat.epoch
                    else (previousFormat.epoch + 1) and 255
                val format = StreamFormat(config, epoch)
                sendJson(configJson("stream_start", streamId, format.config).put("cfg_epoch", format.epoch)
                    .put("sample_rate", 48_000).put("channels", 2))
                sendState(streamId, status)
                lateinit var stream: StreamTarget
                stream = StreamTarget(streamId, generation, format, framing, connection.audioDeadlineUs,
                    reserve = { reserve(outbound[streamId].nextSequence) },
                    send = { seq, header, payload, deadline -> sendAudio(stream, seq, header, payload, deadline) },
                    ack = { next ->
                        val ack = configJson("config_ack", streamId, next.config).put("cfg_epoch", next.epoch)
                        sendControl(WireHeader.JSON, ack.toString().toByteArray(), null, stream) { stream.format = next }
                        synchronized(guard) {
                            if (streamTarget(streamId) === stream) finishProposal(streamId, next.config, true)
                        }
                    },
                    reject = { config -> synchronized(guard) {
                        if (streamTarget(streamId) === stream) {
                            configError(streamId)
                            finishProposal(streamId, config, false)
                        }
                    } },
                )
                if (!closed.get()) {
                    started[streamId] = true
                    setTarget(streamId, stream)
                }
            } else {
                sendState(streamId, status)
            }
            advertised[streamId] = status
        }

        private fun sendState(streamId: Int, status: ShareStatus) {
            sendJson(control("stream_state").put("stream_id", streamId).put("state", status.state).put("detail", status.detail))
        }

        fun receive(wire: ByteArray, framing: LinkFraming, from: InetSocketAddress?) {
            val header = WireHeader.read(wire)
            if (header.stream !in windows.indices) return
            val audio = header.type == WireHeader.OPUS || header.type == WireHeader.PCM
            if (audio && (!isPlaybackStream(header.stream) || (from != null) != (this.framing == LinkFraming.UDP))) return
            if (from != null && (peer == null ||
                    (audio && from != endpoint) || (!audio && header.type !in WireHeader.PING..WireHeader.PONG))) return
            val payload = synchronized(rxGuard) {
                if (closed.get()) return
                val window = windows[header.stream]
                val probe = window.probe(header.sequence)
                if (probe.rejection != null) {
                    replayDrops.incrementAndGet()
                    return
                }
                try {
                    ProtocolCrypto.open(keys.pcToPhone, 0, (probe.number ushr 32).toInt(), wire)
                        .also { window.accept(probe.number) }
                } catch (_: AEADBadTagException) {
                    authFailures.incrementAndGet()
                    return
                }
            }
            if (validatePayload(header, payload, framing, 0) != null) return
            if (isBluetooth && (header.type == WireHeader.PCM || header.flags and WireHeader.FLAG_HAS_RED != 0)) return
            val received = monotonicUs()
            if (peer == null) {
                if (header.type != WireHeader.JSON || from != null) throw IOException("Peer hello was required")
                val hello = JSONObject(payload.toString(Charsets.UTF_8))
                val name = hello.opt("device_name")
                if (hello.opt("op") != "hello" || name !is String ||
                    hello.opt("device_id") !is String || hello.opt("platform") != "win11" ||
                    hello.opt("app_ver") !is String || hello.optJSONArray("capabilities") == null)
                    throw IOException("Invalid peer hello")
                synchronized(guard) {
                    if (session !== this || closed.get()) return
                    val displayName = name.trim().take(100).takeIf(String::isNotEmpty)
                    identity.recordConnection(fingerprint, displayName, System.currentTimeMillis())
                    peer = displayName ?: "电脑"
                    lastRx = received
                    notifyLink()
                    applyShare(1, shares[1])
                    applyShare(3, shares[3])
                }
                return
            }
            lastRx = received
            when (header.type) {
                WireHeader.PING -> {
                    val pong = payload.copyOf(16).apply { put64(8, received) }
                    sendControl(WireHeader.PONG, pong, from)
                    if (from != null && endpoint != from) {
                        synchronized(guard) {
                            if (session !== this || closed.get()) return
                            endpoint = from
                            notifyLink()
                            applyShare(1, shares[1])
                            applyShare(3, shares[3])
                        }
                    }
                }
                WireHeader.PONG -> {
                    val sentAt = payload.le64(0)
                    if (sentAt == pingId && received >= sentAt) rtt.set(received - sentAt)
                }
                WireHeader.JSON -> handleControl(JSONObject(payload.toString(Charsets.UTF_8)))
                WireHeader.OPUS, WireHeader.PCM -> {
                    val playback = playbackEngine(header.stream)
                    if (!closed.get()) playback?.offer(header, wire, payload, received)
                }
            }
        }

        private fun handleControl(message: JSONObject) {
            var requestRootPause = false
            val playbackToClose = synchronized(guard) {
                if (session !== this || closed.get()) return@synchronized null
                val streamId = message.opt("stream_id") as? Int ?: return@synchronized null
                var detached: PlaybackEngine? = null
                when (message.opt("op")) {
                    "stream_request" -> if (streamId == 3) {
                        val enabled = message.opt("enabled") as? Boolean
                        val rawProcessing = message.opt("mic_processing")
                        val processing = when {
                            rawProcessing is String && rawProcessing in setOf("voice", "raw") -> rawProcessing
                            enabled == false && (rawProcessing == null || rawProcessing === JSONObject.NULL) -> "voice"
                            else -> null
                        }
                        if (enabled == null || processing == null) {
                            controlError(streamId, "invalid_stream_request", "Expected enabled and mic_processing")
                        } else {
                            onMicRequest(enabled, processing) { !closed.get() }
                        }
                    }
                    "stream_start" -> if (isPlaybackStream(streamId)) {
                        val format = message.playbackFormat()
                        if (format == null || message.opt("sample_rate") != 48_000 || message.opt("channels") != 2) {
                            configError(streamId)
                        } else if (rootCapture.occupied || arbitration.hasPending) {
                            arbitration.enqueue(streamId, format)
                            requestRootPause = true
                        } else {
                            detached = startPlayback(streamId, format)
                        }
                    }
                    "stream_stop" -> {
                        val reason = message.opt("reason") as? String ?: return@synchronized null
                        when (streamId) {
                            1, 3 -> {
                                if (streamId == 1) {
                                    arbitration.stopS1()
                                    updateShare(ShareStatus(null, "stopped", reason.take(64), notifyStop = false))
                                }
                                onPeerStreamStop(streamId, reason.take(64), checkNotNull(captureSession()))
                            }
                            2, 4 -> detached = detachPlayback(streamId)
                        }
                    }
                    "stream_state" -> if (isPlaybackStream(streamId)) {
                        when (val state = message.opt("state")) {
                            "stopped" -> detached = detachPlayback(streamId)
                            "waiting_auth", "capturing_silent", "active" -> {
                                setPlaybackState(streamId, state as String)
                                onPlaybackChanged()
                            }
                        }
                    }
                    "config_propose" -> propose(streamId, message.audioConfig(), local = false)
                    "config_ack" -> if (isPlaybackStream(streamId)) {
                        val engine = playbackEngine(streamId) ?: return@synchronized null
                        val next = message.playbackFormat()
                        val current = engine.format
                        if (next == null || (next.config.codec != current.config.codec &&
                                next.epoch != ((current.epoch + 1) and 255)) ||
                            (next.config.codec == current.config.codec && next.epoch != current.epoch)) {
                            configError(streamId)
                        } else {
                            engine.bind(next)
                            finishProposal(streamId, next.config, true)
                            onPlaybackChanged()
                        }
                    }
                    "error" -> if (isPlaybackStream(streamId) && message.opt("code") == "unsupported_config") {
                        proposed[streamId]?.let { finishProposal(streamId, it, false) }
                    }
                }
                detached
            }
            if (requestRootPause) onRootPlaybackRequested(generation)
            finishClosePlayback(playbackToClose)
        }

        fun propose(streamId: Int, config: StreamAudioConfig?, local: Boolean) {
            if (config == null || !config.supportedOn(framing, bluetooth = isBluetooth)) {
                if (local) rejected[streamId] = config else configError(streamId)
                return
            }
            if (local) {
                if (proposed[streamId] != null) {
                    nextProposal[streamId] = config.takeUnless { it == proposed[streamId] }
                    return
                }
                rejected[streamId] = null
                val active = currentConfig(streamId) ?: return
                if (active == config) return
                proposed[streamId] = config
                if (playbackEngine(streamId) != null) {
                    sendJson(configJson("config_propose", streamId, config))
                } else if (streamTarget(streamId)?.offerProposal(config) != true) {
                    finishProposal(streamId, config, false)
                }
                return
            }
            if (streamTarget(streamId)?.offerProposal(config) == true) return
            controlError(streamId, "config_unavailable", "No Android sender for this proposal or sender busy")
        }

        private fun currentConfig(streamId: Int): StreamAudioConfig? =
            streamTarget(streamId)?.format?.config ?: playbackEngine(streamId)?.format?.config

        fun streamConfigs(): Map<Int, StreamConfigState> = (1..4).associateWith { id ->
            val status = when {
                proposed[id] != null -> ConfigProposalState.PENDING
                rejected[id] != null -> ConfigProposalState.REJECTED
                else -> ConfigProposalState.IDLE
            }
            StreamConfigState(currentConfig(id), status, nextProposal[id] ?: proposed[id] ?: rejected[id])
        }

        fun applySelectedPreset() {
            val config = selectedPreset()?.config(framing, isBluetooth) ?: return
            propose(1, config, local = true)
            propose(3, config, local = true)
            playbackPresets.select({ playbackEngine(it) != null }) { id, desired, buffer ->
                playbackEngine(id)?.requestBuffer(buffer)
                propose(id, desired, local = true)
            }
        }

        private fun finishProposal(streamId: Int, config: StreamAudioConfig, accepted: Boolean) {
            if (proposed[streamId] != config) return
            proposed[streamId] = null
            rejected[streamId] = config.takeUnless { accepted }
            val next = nextProposal[streamId] ?: return
            nextProposal[streamId] = null
            propose(streamId, next, local = true)
        }

        private fun clearProposal(streamId: Int) {
            proposed[streamId] = null
            nextProposal[streamId] = null
            rejected[streamId] = null
        }

        private fun JSONObject.playbackFormat(): StreamFormat? {
            val config = audioConfig()?.takeIf { it.supportedOn(framing, bluetooth = isBluetooth) } ?: return null
            val epoch = opt("cfg_epoch") as? Int ?: return null
            return if (epoch in 0..255) StreamFormat(config, epoch) else null
        }

        private fun configError(streamId: Int) =
            controlError(streamId, "unsupported_config", "Unsupported stream configuration")

        private fun controlError(streamId: Int, code: String, message: String) =
            sendJson(control("error").put("stream_id", streamId).put("code", code)
                .put("message", message).put("recoverable", true))

        fun startPlayback(streamId: Int, format: StreamFormat): PlaybackEngine? {
            check(!rootCapture.occupied)
            val previous = detachPlayback(streamId)
            var engine: PlaybackEngine? = null
            try {
                engine = PlaybackEngine(format, initialBuffer = playbackPresets.buffer(), streamId = streamId,
                    initialMuted = isStreamMuted(streamId),
                    initialGain = streamGain(streamId),
                    initialIsolateFromMusic = playbackIsolationRequested || shouldIsolatePlayback())
                engine.start()
                setPlaybackEngine(streamId, engine)
                setPlaybackState(streamId, "active")
                playbackPresets.opened(streamId, format.config)?.let { propose(streamId, it, local = true) }
                updateLanStreaming()
                onPlaybackChanged()
            } catch (error: Exception) {
                engine?.close()
                controlError(streamId, "playback_unavailable", error.message ?: "AudioTrack unavailable")
                sendJson(control("stream_stop").put("stream_id", streamId).put("reason", "error"))
            } catch (_: LinkageError) {
                engine?.close()
                controlError(streamId, "playback_unavailable", "Native receiver unavailable")
                sendJson(control("stream_stop").put("stream_id", streamId).put("reason", "error"))
            }
            arbitration.update(hasPlayback())
            return previous
        }

        fun detachPlaybacks() = playbackStreams.mapNotNull { detachPlayback(it) }

        fun detachPlayback(streamId: Int, reason: String? = null): PlaybackEngine? {
            val engine = playbackEngine(streamId)
            val state = if (streamId == 2) playbackState else playbackState4
            val cancelledStart = arbitration.cancel(streamId)
            val changed = engine != null || state != "stopped" || cancelledStart
            setPlaybackEngine(streamId, null)
            setPlaybackState(streamId, "stopped")
            clearProposal(streamId)
            if (engine != null) playbackReleases.begin()
            arbitration.update(hasPlayback())
            if (reason != null && changed) sendJson(control("stream_stop").put("stream_id", streamId).put("reason", reason))
            if (changed) onPlaybackChanged()
            updateLanStreaming()
            return engine
        }

        private fun notifyLink() =
            onLink(LinkInfo("Connected", peer, mode, endpoint != null, telemetry, generation, fingerprint, channel))

        fun isTimedOut() = monotonicUs() - lastRx > LINK_TIMEOUT_US

        fun keepalive() {
            val now = monotonicUs()
            if (now - lastRx > LINK_TIMEOUT_US) {
                close()
            } else if (peer != null) {
                pingId = now
                runCatching { sendControl(WireHeader.PING, ByteArray(8).apply { put64(0, now) }, endpoint) }
                    .onFailure { close() }
            }
        }

        fun stats(streamId: Int): LinkStats {
            val stats = outbound[streamId]
            val epoch = playbackEngine(streamId)?.format?.epoch ?: streamTarget(streamId)?.format?.epoch
            return LinkStats(id, mode, epoch ?: lastFormats[streamId].epoch, rtt.get(), stats.sent.get(),
                stats.expired.get(), stats.queueDrops.get(), stats.writes.p99Ms(), authFailures.get(),
                replayDrops.get(), outbound.any { it.writes.degraded(monotonicUs()) }, telemetry)
        }

        override fun close() {
            if (!closed.compareAndSet(false, true)) return
            queue.close()
            runCatching { connection.close() }
            synchronized(rxGuard) {
                synchronized(txGuard) {
                    keys.zeroize()
                }
            }
        }
    }

    companion object {
        private val sessionGenerations = AtomicLong()
        private val playbackReleases = PlaybackReleases(SystemClock::elapsedRealtime)
        val rootCapture = RootCaptureSlot()
        fun hasGlobalClosingPlayback(): Boolean = playbackReleases.snapshot().closing > 0
    }
}

private class OutboundStats {
    val nextSequence = AtomicLong()
    val sent = AtomicLong()
    val expired = AtomicLong()
    val queueDrops = AtomicLong()
    val writes = WriteStats()

    fun recordExpiry(now: Long) {
        expired.incrementAndGet()
        writes.recordExpiry(now)
    }
}

private data class QueuedFrame(
    val bytes: ByteArray, val deadlineUs: Long = Long.MAX_VALUE,
    val audioTarget: MimiWireServer.StreamTarget? = null,
    val udpDestination: InetSocketAddress? = null,
)

private class StreamQueue {
    private val monitor = Object()
    private val controls = ArrayDeque<QueuedFrame>(CONTROL_CAPACITY)
    private val audio = ArrayDeque<QueuedFrame>(AUDIO_CAPACITY)
    private var closed = false

    fun control(bytes: ByteArray, udpDestination: InetSocketAddress? = null) = synchronized(monitor) {
        if (closed || controls.size == CONTROL_CAPACITY) return false
        controls.addLast(QueuedFrame(bytes, udpDestination = udpDestination))
        monitor.notify()
        true
    }

    fun audio(bytes: ByteArray, deadline: Long, target: MimiWireServer.StreamTarget, destination: InetSocketAddress?) =
        synchronized(monitor) {
            if (closed || audio.size == AUDIO_CAPACITY) return false
            audio.addLast(QueuedFrame(bytes, deadline, target, destination))
            monitor.notify()
            true
        }

    fun take(): QueuedFrame? = synchronized(monitor) {
        while (!closed && controls.isEmpty() && audio.isEmpty()) monitor.wait()
        if (closed) null else controls.pollFirst() ?: audio.pollFirst()
    }

    fun clearAudio(target: MimiWireServer.StreamTarget) = synchronized(monitor) {
        audio.removeIf { it.audioTarget === target }
    }

    fun close() = synchronized(monitor) {
        closed = true
        audio.clear()
        controls.clear()
        monitor.notifyAll()
    }
}

private class WriteStats {
    private val writes = LongArray(128)
    private val expires = LongArray(6) { Long.MIN_VALUE }
    private var writeHead = 0
    private var writeSize = 0
    private var expiryHead = 0

    @Synchronized
    fun recordWrite(us: Long) {
        writes[writeHead] = us
        writeHead = (writeHead + 1) % writes.size
        writeSize = minOf(writes.size, writeSize + 1)
    }

    @Synchronized
    fun recordExpiry(now: Long) {
        expires[expiryHead] = now
        expiryHead = (expiryHead + 1) % expires.size
    }

    @Synchronized
    fun degraded(now: Long) = expires[expiryHead] >= now - 2_000_000L

    @Synchronized
    fun p99Ms(): Double {
        if (writeSize == 0) return 0.0
        val sorted = writes.copyOf(writeSize).apply { sort() }
        return sorted[(writeSize * 99 + 99) / 100 - 1] / 1000.0
    }
}
