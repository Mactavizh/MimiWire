package com.mimiwire.app.net

import com.mimiwire.app.crypto.HandshakeResult
import com.mimiwire.app.crypto.HandshakeServer
import com.mimiwire.app.crypto.IdentityStore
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
import org.json.JSONArray
import org.json.JSONObject
import java.io.Closeable
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.ArrayDeque
import java.util.UUID
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import javax.crypto.AEADBadTagException
import kotlin.concurrent.thread

internal const val TCP_PORT = 49160
private const val DISCOVERY_PORT = 49159
private const val UDP_PORT = 49161
private const val AUDIO_DEADLINE_US = 30_000L
private const val LINK_TIMEOUT_US = 15_000_000L
private const val AUDIO_CAPACITY = 16
private const val CONTROL_CAPACITY = 32
internal const val BITRATE_KBPS = 160

internal fun monotonicUs(): Long = TimeUnit.NANOSECONDS.toMicros(System.nanoTime())
internal fun control(op: String): JSONObject = JSONObject().put("v", 1).put("op", op)
private fun capabilities() = JSONArray(listOf("opus", "pcm16", "red"))

internal data class ShareStatus(
    val generation: Long?,
    val state: String,
    val detail: String = "",
    val stopReason: String = "user_stop",
)

internal data class LinkInfo(
    val state: String = "Idle",
    val peer: String? = null,
    val mode: TransportMode? = null,
    val udpBound: Boolean = false,
)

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
)

internal class MimiWireServer(
    private val identity: IdentityStore,
    private val qr: QrPairing,
    private val deviceName: String,
    private val appVersion: String,
    private val onLink: (LinkInfo) -> Unit,
    private val onSas: (SasChallenge?) -> Unit,
    private val onLanStreaming: (Boolean) -> Unit,
    private val onFailure: (String) -> Unit,
    private val onPeerStreamStop: (Int, String) -> Unit = { _, _ -> },
) : Closeable {
    private val guard = Any()
    private val closed = AtomicBoolean()
    private var acceptor: ServerSocket? = null
    private var discovery: DatagramSocket? = null
    private var media: DatagramSocket? = null
    private var pending: Socket? = null
    private var handshakeDeadline = 0L
    private var sas: SasChallenge? = null
    private var session: Session? = null
    private var share = ShareStatus(null, "stopped")
    @Volatile var streamTarget: StreamTarget? = null
        private set

    fun start() {
        check(!closed.get())
        try {
            identity.identity
            val tcp = ServerSocket().apply { reuseAddress = true }
            acceptor = tcp
            tcp.bind(InetSocketAddress(TCP_PORT), 8)
            val probes = bindDatagram(DISCOVERY_PORT)
            discovery = probes
            val audio = bindDatagram(UDP_PORT)
            media = audio
            runCatching { audio.trafficClass = 0xB8 }
            audio.sendBufferSize = 32_768
            onLink(LinkInfo("Discovering"))
            listen("mw-tcp-listener") { accept(tcp, audio) }
            listen("mw-discovery") { discover(probes) }
            listen("mw-udp") { receiveUdp(audio) }
        } catch (error: Exception) {
            close()
            throw error
        }
    }

    private fun bindDatagram(port: Int): DatagramSocket {
        val socket = DatagramSocket(null)
        try {
            socket.bind(InetSocketAddress(port))
            return socket
        } catch (error: Exception) {
            socket.close()
            throw error
        }
    }

    private fun listen(name: String, action: () -> Unit) {
        thread(name = name, isDaemon = true) {
            try {
                action()
            } catch (error: Exception) {
                if (!closed.get()) onFailure(error.message ?: name)
            }
        }
    }

    private fun discover(socket: DatagramSocket) {
        val buffer = ByteArray(1025)
        val packet = DatagramPacket(buffer, buffer.size)
        val announce = control("announce").put("device_id", identity.identity.id)
            .put("device_name", deviceName).put("tcp_port", TCP_PORT).put("udp_port", UDP_PORT)
            .put("capabilities", capabilities()).toString().toByteArray()
        while (!closed.get()) {
            packet.length = buffer.size
            socket.receive(packet)
            if (packet.length > 1024) continue
            val probe = runCatching { JSONObject(String(buffer, 0, packet.length, Charsets.UTF_8)) }.getOrNull()
            if (probe?.opt("v") != 1 || probe.opt("op") != "discover" ||
                probe.opt("client_id") !is String || probe.opt("client_name") !is String) continue
            socket.send(DatagramPacket(announce, announce.size, packet.socketAddress))
        }
    }

    private fun accept(tcp: ServerSocket, audio: DatagramSocket) {
        while (!closed.get()) {
            val socket = tcp.accept()
            val accepted = synchronized(guard) {
                if (closed.get() || pending != null) false else {
                    pending = socket
                    handshakeDeadline = monotonicUs() + 5_000_000L
                    onLink(LinkInfo("Handshaking"))
                    true
                }
            }
            if (accepted) {
                thread(name = "mw-control-reader", isDaemon = true) { serve(socket, audio) }
            } else {
                socket.use { runCatching { HandshakeServer.busy(it.getOutputStream()) } }
            }
        }
    }

    private fun serve(socket: Socket, audio: DatagramSocket) {
        var connected: Session? = null
        try {
            socket.tcpNoDelay = true
            socket.sendBufferSize = 32_768
            socket.soTimeout = 5_000
            val input = socket.getInputStream()
            val output = socket.getOutputStream()
            val handshake = HandshakeServer(identity, qr, UDP_PORT, { challenge ->
                synchronized(guard) {
                    if (pending === socket && !closed.get()) {
                        sas = challenge
                        if (challenge != null) handshakeDeadline = monotonicUs() + 120_000_000L
                        onSas(challenge)
                    } else {
                        challenge?.resolve(false)
                    }
                }
            })
            val result = handshake.run(input, output, { socket.soTimeout = it }) { fingerprint ->
                synchronized(guard) {
                    if (pending !== socket || socket.isClosed || closed.get()) false else {
                        if (fingerprint != null) identity.pair(fingerprint)
                        true
                    }
                }
            } ?: return
            socket.soTimeout = 15_000
            val link = Session(socket, audio, result)
            synchronized(guard) {
                if (pending !== socket || closed.get()) {
                    link.close()
                    return
                }
                connected = link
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
            runCatching { socket.close() }
            synchronized(guard) {
                if (pending === socket) {
                    pending = null
                    session = null
                    setTarget(null)
                    if (!closed.get()) onLink(LinkInfo("Disconnected"))
                }
            }
        }
    }

    private fun receiveUdp(socket: DatagramSocket) {
        // One extra byte makes an oversized datagram distinguishable after truncation.
        val buffer = ByteArray(1233)
        val packet = DatagramPacket(buffer, buffer.size)
        while (!closed.get()) {
            packet.length = buffer.size
            socket.receive(packet)
            val active = synchronized(guard) { session }
            if (active?.mode != TransportMode.LAN_SPLIT_UDP || active.closed.get()) continue
            val source = packet.socketAddress as InetSocketAddress
            if (source.address != active.peerAddress || !wireSizeMatches(buffer, packet.length, LinkFraming.UDP)) continue
            try {
                active.receive(buffer.copyOf(packet.length), LinkFraming.UDP, source)
            } catch (_: IOException) {
                if (!socket.isClosed) active.close()
            }
        }
    }

    fun updateShare(status: ShareStatus) = synchronized(guard) {
        if (share != status) {
            share = status
            session?.applyShare(status)
        }
    }

    fun forgetPeers() = synchronized(guard) {
        sas?.resolve(false)
        qr.clear()
        pending?.close()
        identity.forgetPeers()
    }

    fun keepalive() {
        val active = synchronized(guard) {
            if (session == null && pending != null && monotonicUs() > handshakeDeadline) {
                sas?.resolve(false)
                pending?.close()
            }
            session
        }
        active?.keepalive()
    }

    fun stats(): LinkStats? = synchronized(guard) { session?.stats() }

    private fun setTarget(target: StreamTarget?) {
        val wasLan = streamTarget?.link == LinkFraming.UDP
        streamTarget = target
        val isLan = target?.link == LinkFraming.UDP
        if (wasLan != isLan) onLanStreaming(isLan)
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        synchronized(guard) {
            sas?.resolve(false)
            sas = null
            onSas(null)
            acceptor?.close()
            discovery?.close()
            media?.close()
            session?.close()
            pending?.close()
            setTarget(null)
        }
    }

    internal class StreamTarget internal constructor(
        val generation: Long,
        val epoch: Int,
        val link: LinkFraming,
        private val reserve: () -> Long,
        private val send: (Long, ByteArray, ByteArray, Long) -> Unit,
    ) {
        fun reserveSequence() = reserve()
        fun send(sequence: Long, header: ByteArray, payload: ByteArray, capturedUs: Long) =
            send.invoke(sequence, header, payload, capturedUs + AUDIO_DEADLINE_US)
    }

    private inner class Session(
        private val socket: Socket,
        private val udp: DatagramSocket,
        handshake: HandshakeResult,
    ) : Closeable {
        val closed = AtomicBoolean()
        val mode = handshake.mode
        val peerAddress = socket.inetAddress
        private val keys = handshake.keys
        private val id = UUID.randomUUID().toString()
        private val windows = Array(5) { ReplayWindow() }
        private val rxGuard = Any()
        private val txGuard = Any()
        private val nextControl = AtomicLong()
        private val nextAudio = AtomicLong()
        private val sent = AtomicLong()
        private val expired = AtomicLong()
        private val queueDrops = AtomicLong()
        private val authFailures = AtomicLong()
        private val replayDrops = AtomicLong()
        private val rtt = AtomicLong(-1)
        private val writes = WriteStats()
        private val queue = StreamQueue()
        @Volatile private var lastRx = monotonicUs()
        @Volatile private var pingId = -1L
        @Volatile private var peer: String? = null
        @Volatile private var endpoint: InetSocketAddress? = null
        @Volatile private var target: StreamTarget? = null
        @Volatile private var epoch = 255
        private var advertised: ShareStatus? = null

        fun start() {
            sendJson(control("hello").put("device_id", identity.identity.id).put("device_name", deviceName)
                .put("platform", "android").put("app_ver", appVersion).put("capabilities", capabilities()))
            thread(name = "mw-stream-writer", isDaemon = true) { writeLoop() }
        }

        private fun writeLoop() {
            try {
                val output = socket.getOutputStream()
                while (!closed.get()) {
                    val frame = queue.take() ?: break
                    if (frame.audioTarget != null && target !== frame.audioTarget) continue
                    val now = monotonicUs()
                    if (now > frame.deadlineUs) {
                        recordExpiry(now)
                        continue
                    }
                    if (frame.udpDestination != null) {
                        udp.send(DatagramPacket(frame.bytes, frame.bytes.size, frame.udpDestination))
                    } else {
                        output.write(frame.bytes)
                    }
                    writes.recordWrite(monotonicUs() - now)
                    if (frame.audioTarget != null) sent.incrementAndGet()
                }
            } catch (_: Exception) {
                close()
            }
        }

        private fun recordExpiry(now: Long) {
            expired.incrementAndGet()
            writes.recordExpiry(now)
        }

        private fun reserve(counter: AtomicLong): Long {
            val number = counter.getAndIncrement()
            if (number > LAST_SEQUENCE) {
                close()
                throw IOException("MimiWire sequence exhausted")
            }
            return number
        }

        private fun sendJson(json: JSONObject) = sendControl(WireHeader.JSON, json.toString().toByteArray(), null)

        private fun sendControl(type: Int, payload: ByteArray, destination: InetSocketAddress?) {
            val wire = synchronized(txGuard) {
                if (closed.get()) return
                val number = reserve(nextControl)
                val header = WireHeader(type, 0, 0, 0, number.toInt(), 0, payload.size, 0)
                ProtocolCrypto.seal(keys.phoneToPc, 1, (number ushr 32).toInt(), header.bytes(),
                    payload, prefixed = destination == null)
            }
            if (!queue.control(wire, destination)) close()
        }

        private fun sendAudio(
            stream: StreamTarget, number: Long, header: ByteArray, payload: ByteArray, deadline: Long,
        ) {
            if (closed.get() || target !== stream) return
            val now = monotonicUs()
            if (now > deadline) {
                recordExpiry(now)
                return
            }
            val tcp = stream.link == LinkFraming.STREAM
            val wire = synchronized(txGuard) {
                if (closed.get() || target !== stream) return
                ProtocolCrypto.seal(keys.phoneToPc, 1, (number ushr 32).toInt(), header, payload, prefixed = tcp)
            }
            if (tcp) {
                if (!queue.audio(wire, deadline, stream)) queueDrops.incrementAndGet()
                return
            }
            val destination = endpoint ?: return
            if (target !== stream) return
            val writeAt = monotonicUs()
            if (writeAt > deadline) {
                recordExpiry(writeAt)
                return
            }
            try {
                udp.send(DatagramPacket(wire, wire.size, destination))
                sent.incrementAndGet()
                writes.recordWrite(monotonicUs() - writeAt)
            } catch (_: IOException) {
                close()
            }
        }

        fun applyShare(status: ShareStatus) {
            if (peer == null || closed.get()) return
            if (mode == TransportMode.LAN_SPLIT_UDP && endpoint == null && status.generation != null) return
            if (status == advertised) return
            val previous = target
            val generation = status.generation
            if (previous != null && previous.generation != generation) {
                target = null
                setTarget(null)
                queue.clearAudio()
                if (status.state != "waiting_auth" && status.stopReason != "endpoint_lost") {
                    sendJson(control("stream_stop").put("stream_id", 1).put("reason", status.stopReason))
                }
            }
            if (generation != null && target == null) {
                epoch = (epoch + 1) and 255
                val link = if (mode == TransportMode.LAN_SPLIT_UDP) LinkFraming.UDP else LinkFraming.STREAM
                sendJson(control("stream_start").put("stream_id", 1).put("cfg_epoch", epoch).put("codec", "opus")
                    .put("sample_rate", 48_000).put("channels", 2).put("frame_ms", 10)
                    .put("bitrate_kbps", BITRATE_KBPS).put("red_depth", if (link == LinkFraming.UDP) 1 else 0)
                    .put("mode", "audio"))
                sendState(status)
                lateinit var stream: StreamTarget
                stream = StreamTarget(generation, epoch, link, { reserve(nextAudio) }) { seq, header, payload, deadline ->
                    sendAudio(stream, seq, header, payload, deadline)
                }
                if (!closed.get()) {
                    target = stream
                    setTarget(stream)
                }
            } else {
                sendState(status)
            }
            advertised = status
        }

        private fun sendState(status: ShareStatus) {
            sendJson(control("stream_state").put("stream_id", 1).put("state", status.state).put("detail", status.detail))
        }

        fun receive(wire: ByteArray, framing: LinkFraming, from: InetSocketAddress?) {
            val header = WireHeader.read(wire)
            if (header.stream !in windows.indices) return
            if (from != null && (peer == null || header.type !in WireHeader.PING..WireHeader.PONG)) return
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
            val received = monotonicUs()
            if (peer == null) {
                if (header.type != WireHeader.JSON || from != null) throw IOException("Peer hello was required")
                val hello = JSONObject(payload.toString(Charsets.UTF_8))
                val name = hello.opt("device_name")
                if (hello.opt("op") != "hello" || name !is String || name.isBlank() ||
                    hello.opt("device_id") !is String || hello.opt("platform") != "win11" ||
                    hello.opt("app_ver") !is String || hello.optJSONArray("capabilities") == null)
                    throw IOException("Invalid peer hello")
                synchronized(guard) {
                    if (session !== this || closed.get()) return
                    peer = name.take(100)
                    lastRx = received
                    notifyLink()
                    applyShare(share)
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
                            applyShare(share)
                        }
                    }
                }
                WireHeader.PONG -> {
                    val sentAt = payload.le64(0)
                    if (sentAt == pingId && received >= sentAt) rtt.set(received - sentAt)
                }
                WireHeader.JSON -> {
                    val message = JSONObject(payload.toString(Charsets.UTF_8))
                    when (val op = message.optString("op")) {
                        "stream_stop" -> {
                            val streamId = message.optInt("stream_id", -1)
                            val reason = message.optString("reason", "peer_stop").take(64)
                            if (streamId == 1) {
                                val isActive = synchronized(guard) { session === this && !closed.get() }
                                if (isActive) onPeerStreamStop(streamId, reason)
                            }
                        }
                        "stream_start", "config_propose" -> sendJson(control("error")
                            .put("code", "unsupported_operation").put("message", "$op is unavailable on this listener")
                            .put("recoverable", true))
                    }
                }
            }
        }

        private fun notifyLink() = onLink(LinkInfo("Connected", peer, mode, endpoint != null))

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

        fun stats() = LinkStats(id, mode, epoch, rtt.get(), sent.get(), expired.get(), queueDrops.get(),
            writes.p99Ms(), authFailures.get(), replayDrops.get(), writes.degraded(monotonicUs()))

        override fun close() {
            if (!closed.compareAndSet(false, true)) return
            target = null
            queue.close()
            runCatching { socket.close() }
            synchronized(rxGuard) {
                synchronized(txGuard) {
                    keys.zeroize()
                }
            }
        }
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

    fun audio(bytes: ByteArray, deadline: Long, target: MimiWireServer.StreamTarget) = synchronized(monitor) {
        if (closed || audio.size == AUDIO_CAPACITY) return false
        audio.addLast(QueuedFrame(bytes, deadline, target))
        monitor.notify()
        true
    }

    fun take(): QueuedFrame? = synchronized(monitor) {
        while (!closed && controls.isEmpty() && audio.isEmpty()) monitor.wait()
        if (closed) null else controls.pollFirst() ?: audio.pollFirst()
    }

    fun clearAudio() = synchronized(monitor) { audio.clear() }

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
