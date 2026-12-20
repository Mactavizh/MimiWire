package com.mimiwire.app

import com.mimiwire.app.audio.StreamAudioConfig
import com.mimiwire.app.audio.StreamFormat
import com.mimiwire.app.crypto.*
import com.mimiwire.app.net.*
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.Base64
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class MimiWireServerListenerTest {
    @get:Rule val temp = TemporaryFolder()
    private val host = InetAddress.getLoopbackAddress()
    private val failures = CopyOnWriteArrayList<String>()
    private val links = LinkedBlockingQueue<LinkInfo>()
    private val delays = LinkedBlockingQueue<Pair<Thread, Int>>()
    private var delayMs = 2L
    private var mode = TransportMode.LAN_SPLIT_UDP
    private val pc = ProtocolCrypto.generateKey()
    private val fingerprint = ProtocolCrypto.fingerprint(ProtocolCrypto.exportPoint(pc.public))
    private val qr = QrPairing()
    private var beforeBind: () -> Unit = {}
    private val store by lazy {
        FileIdentityStore(temp.newFolder().toPath()).apply {
            pair(fingerprint)
        }
    }

    private inner class FaultUdp(var faults: Int = 0) : DatagramSocket(0, host) {
        @Volatile var reader: Thread? = null
        @Volatile var sendFaults = 0
        val listening = CountDownLatch(1)

        override fun receive(packet: DatagramPacket) {
            reader = Thread.currentThread()
            if (faults > 0) {
                faults--
                throw IOException("receive fault")
            }
            listening.countDown()
            super.receive(packet)
        }

        override fun send(packet: DatagramPacket) {
            if (sendFaults > 0) {
                sendFaults--
                throw IOException("send fault")
            }
            super.send(packet)
        }
    }

    private inner class FaultTcp(var faults: Int) : ServerSocket() {
        @Volatile var reader: Thread? = null
        val listening = CountDownLatch(1)
        override fun accept(): Socket {
            reader = Thread.currentThread()
            if (faults > 0) {
                faults--
                throw IOException("accept fault")
            }
            listening.countDown()
            return super.accept()
        }
    }

    private var tcpFaults = 0
    private var receiveFaults = 0
    private var discoveryFaults = 0
    private val tcp = CopyOnWriteArrayList<FaultTcp>()
    private val media = CopyOnWriteArrayList<FaultUdp>()
    private val probes = CopyOnWriteArrayList<FaultUdp>()
    private val discoveryBinds = AtomicInteger()
    private val mediaBinds = AtomicInteger()
    @Volatile private var refuseDiscovery = false
    @Volatile private var refuseMedia = false
    private val sockets = object : ListenerSockets() {
        override fun tcp() = FaultTcp(tcpFaults).also { tcp.add(it) }
        override fun bindTcp(socket: ServerSocket) {
            beforeBind()
            socket.bind(InetSocketAddress(host, 0))
        }
        override fun media(): FaultUdp {
            mediaBinds.incrementAndGet()
            if (refuseMedia) throw IOException("media bind fault")
            return FaultUdp(receiveFaults).also { media.add(it) }
        }
        override fun discovery(): FaultUdp {
            discoveryBinds.incrementAndGet()
            if (refuseDiscovery) throw IOException("discovery bind fault")
            return FaultUdp(discoveryFaults).also { probes.add(it) }
        }
        override fun peer(socket: Socket) = object : PeerConnection by TcpPeerConnection(socket) {
            override val expectedTransport = mode
            override val audioDeadlineUs = 2_000_000L
        }
    }

    private fun server() = MimiWireServer(store, qr, "phone", "test",
        onLink = { links.add(it) }, onBluetoothListening = {}, onSas = { it?.resolve(true) }, onLanStreaming = {},
        onFailure = { failures.add(it) }, onPeerStreamStop = { _, _, _ -> }, authorizeSas = { true },
        onMicRequest = { _, _, _ -> }, onPlaybackChanged = {}, onRootPlaybackRequested = {},
        selectedPreset = { null }, elapsedMs = { monotonicUs() / 1_000 }, sockets = sockets,
        retryDelayMs = { delays.add(Thread.currentThread() to it); delayMs },
    )

    private fun await(condition: () -> Boolean) {
        val until = System.nanoTime() + TimeUnit.SECONDS.toNanos(3)
        while (!condition() && System.nanoTime() < until) Thread.sleep(5)
        assertTrue("condition timed out, failures=$failures", condition())
    }

    private fun Thread.stopped() {
        join(2_000)
        assertFalse("still running: $name", isAlive)
    }

    private fun ready() {
        await { tcp.firstOrNull()?.listening?.count == 0L &&
            probes.firstOrNull()?.listening?.count == 0L && media.firstOrNull()?.listening?.count == 0L }
    }

    @Test fun transientErrorsResumeAllThreeListenersOnTheSameSockets() {
        tcpFaults = 1
        receiveFaults = 1
        discoveryFaults = 1
        server().use {
            it.start()
            ready()
            assertEquals(listOf(0, 0, 0), delays.map { entry -> entry.second })
            assertEquals(1, tcp.size)
            assertEquals(1, media.size)
            assertEquals(1, probes.size)
        }
        assertTrue(failures.isEmpty())
    }

    @Test fun persistentAcceptFailuresEvenAfterRebindConsumeOneBoundedBudget() {
        tcpFaults = Int.MAX_VALUE
        server().use {
            it.start()
            await { failures.isNotEmpty() }
            tcp.first().reader!!.stopped()
            assertEquals(4, tcp.size)
            assertEquals(12, tcp.sumOf { socket -> Int.MAX_VALUE - socket.faults })
            assertEquals((0..10).toList(), delays.map { entry -> entry.second })
            assertTrue(tcp.all { socket -> socket.isClosed })
            assertEquals(1, failures.size)
        }
    }

    @Test fun simultaneousCriticalFailuresReportOnlyOnce() {
        server().use {
            it.start()
            ready()
            refuseMedia = true
            tcpFaults = Int.MAX_VALUE
            tcp.first().close()
            media.first().close()
            tcp.first().reader!!.stopped()
            media.first().reader!!.stopped()
            assertEquals(4, mediaBinds.get())
            assertEquals(4, tcp.size)
            assertEquals(1, failures.size)
        }
    }

    @Test fun stopInterruptsBackoffWithoutAnotherBind() {
        delayMs = 60_000
        server().use {
            it.start()
            ready()
            media.single().close()
            val sleeping = checkNotNull(delays.poll(2, TimeUnit.SECONDS)).first
            await { sleeping.state == Thread.State.TIMED_WAITING }
            it.close()
            sleeping.stopped()
            assertEquals(1, mediaBinds.get())
            assertTrue(failures.isEmpty())
        }
    }

    @Test fun stoppingActiveListenersIsSilentAndFinal() {
        server().use {
            it.start()
            ready()
        }
        tcp.single().reader!!.stopped()
        media.single().reader!!.stopped()
        probes.single().reader!!.stopped()
        assertTrue(tcp.single().isClosed && media.single().isClosed && probes.single().isClosed)
        assertTrue(delays.isEmpty() && failures.isEmpty())
    }

    @Test fun closeDoesNotWaitForBindAndLateSocketIsRetired() {
        val opening = CountDownLatch(1)
        val release = CountDownLatch(1)
        beforeBind = {
            opening.countDown()
            release.await()
        }
        server().use { server ->
            server.start()
            try {
                assertTrue(opening.await(2, TimeUnit.SECONDS))
                thread(isDaemon = true) { server.close() }.stopped()
            } finally {
                release.countDown()
            }
            await { tcp.single().isClosed }
            assertNull(tcp.single().reader)
            assertTrue(failures.isEmpty())
        }
    }

    @Test fun bluetoothRestartDuringTeardownRunsOnce() {
        val runs = AtomicInteger()
        val workers = LinkedBlockingQueue<Thread>()
        val release = CountDownLatch(1)
        val worker = {
            runs.incrementAndGet()
            workers.add(Thread.currentThread())
            release.await()
        }
        server().use { server ->
            server.start()
            try {
                server.startBluetoothListener(worker)
                val first = checkNotNull(workers.poll(2, TimeUnit.SECONDS))
                repeat(2) { server.startBluetoothListener(worker) }
                release.countDown()
                first.stopped()
                checkNotNull(workers.poll(2, TimeUnit.SECONDS)).stopped()
                assertEquals(2, runs.get())
            } finally {
                release.countDown()
            }
        }
    }

    @Test fun absentMediaReturnsBusyBeforeLanHandshake() {
        refuseMedia = true
        delayMs = 60_000
        server().use { server ->
            server.start()
            await { tcp.firstOrNull()?.listening?.count == 0L && mediaBinds.get() > 0 }
            for (pairing in 0..2) {
                links.clear()
                Socket(host, tcp.single().localPort).use { client ->
                    client.soTimeout = 3_000
                    HandshakeServer.writeMessage(client.getOutputStream(),
                        byteArrayOf(1, 2, pairing.toByte(), mode.ordinal.toByte()) + ByteArray(32))
                    assertArrayEquals(byteArrayOf(2, 4), HandshakeServer.readMessage(client.getInputStream()))
                }
                await { links.any { it.state == "Disconnected" } }
            }
            assertTrue(store.isPaired(fingerprint))
        }
    }

    @Test fun mediaLostBeforeQrFinishPreservesOfferAndPinState() = loseMediaBeforeFinish(1)

    @Test fun mediaLostBeforeSasFinishDoesNotPin() = loseMediaBeforeFinish(2)

    private fun loseMediaBeforeFinish(pairing: Int) {
        store.forgetPeers()
        val secret = if (pairing == 1) ByteArray(32) { it.toByte() } else ByteArray(0)
        val offer = if (pairing == 1) checkNotNull(qr.armJsonReturningOffer("""
            {"v":2,"id":"00000000-0000-0000-0000-000000000001","port":49160,"ips":[],
             "pub_fp_sha256_b64":"$fingerprint","qr_secret_b64":"${Base64.getEncoder().encodeToString(secret)}"}
        """)) else null
        delayMs = 60_000
        server().use { server ->
            server.start()
            ready()
            Socket(host, tcp.single().localPort).use { client ->
                sendFinish(client, pairing, secret) {
                    media.single().close()
                    assertNotNull(delays.poll(2, TimeUnit.SECONDS))
                }.zeroize()
                assertEquals(-1, client.getInputStream().read())
                await { links.any { it.state == "Disconnected" } }
                assertFalse(store.isPaired(fingerprint))
                if (offer != null) {
                    val copy = ByteArray(32)
                    assertSame(offer, qr.match(fingerprint, copy))
                    assertArrayEquals(secret, copy)
                }
            }
        }
        qr.clear()
    }

    private fun sendFinish(
        client: Socket, pairing: Int, secret: ByteArray, beforeFinish: () -> Unit,
    ): SessionKeys {
        client.soTimeout = 3_000
        val input = client.getInputStream()
        val output = client.getOutputStream()
        val nonce = ByteArray(32)
        val ephemeral = ProtocolCrypto.generateKey()
        val eph = ProtocolCrypto.exportPoint(ephemeral.public)
        val id = ProtocolCrypto.exportPoint(pc.public)
        val transport = mode.ordinal
        HandshakeServer.writeMessage(output, byteArrayOf(1, 2, pairing.toByte(), transport.toByte()) +
            ProtocolCrypto.clientCommit(pairing, transport, nonce, eph, id))
        val hello = HandshakeServer.readMessage(input, 166)
        HandshakeServer.writeMessage(output, byteArrayOf(3) + nonce + eph + id)
        val auth = HandshakeServer.readMessage(input, 66)
        val serverEph = hello.copyOfRange(34, 99)
        val hash = ProtocolCrypto.sha256(ProtocolCrypto.transcript(pairing, transport, hello.le16(164), nonce,
            eph, id, hello.copyOfRange(2, 34), serverEph, hello.copyOfRange(99, 164), secret))
        assertTrue(ProtocolCrypto.verify(ProtocolCrypto.importPoint(hello.copyOfRange(99, 164)), true,
            hash, auth.copyOfRange(2, 66)))
        beforeFinish()
        HandshakeServer.writeMessage(output, byteArrayOf(5, 0) + ProtocolCrypto.sign(pc.private, false, hash))
        return ProtocolCrypto.derive(ProtocolCrypto.sharedSecret(ephemeral.private,
            ProtocolCrypto.importPoint(serverEph)), hash)
    }

    private fun connect(client: Socket): SessionKeys {
        val keys = sendFinish(client, 0, ByteArray(0)) {}
        assertArrayEquals(byteArrayOf(6, 0), HandshakeServer.readMessage(client.getInputStream(), 2))
        val output = client.getOutputStream()
        links.clear()
        val payload = """{"v":1,"op":"hello","device_name":"pc","device_id":"id","platform":"win11","app_ver":"test","capabilities":[]}""".toByteArray()
        val header = WireHeader(WireHeader.JSON, 0, 0, 0, 0, 0, payload.size, 0)
        output.write(ProtocolCrypto.seal(keys.pcToPhone, 0, 0, header.bytes(), payload, prefixed = true))
        await { links.any { it.state == "Connected" } }
        links.clear()
        return keys
    }

    private fun DatagramSocket.sendFrame(keys: SessionKeys, type: Int, sequence: Int,
                                         bytes: ByteArray = ByteArray(8), stream: Int = 0) {
        val header = WireHeader(type, 0, stream, 0, sequence, 0, bytes.size, 0)
        val frame = ProtocolCrypto.seal(keys.pcToPhone, 0, 0, header.bytes(), bytes, prefixed = false)
        send(DatagramPacket(frame, frame.size, host, media.last().localPort))
    }

    private fun DatagramSocket.readFrame(keys: SessionKeys, type: Int): ByteArray {
        soTimeout = 2_000
        repeat(5) {
            val packet = DatagramPacket(ByteArray(1232), 1232)
            receive(packet)
            assertEquals(media.last().localPort, packet.port)
            val wire = packet.data.copyOf(packet.length)
            val payload = ProtocolCrypto.open(keys.phoneToPc, 1, 0, wire)
            if (WireHeader.read(wire).type == type) return payload
        }
        error("Missing UDP frame $type")
    }

    private fun MimiWireServer.withUdpPeer(block: DatagramSocket.(SessionKeys) -> Unit) {
        Socket(host, tcp.single().localPort).use { client ->
            val keys = connect(client)
            DatagramSocket(0, host).use { peer ->
                peer.sendFrame(keys, WireHeader.PING, 1)
                assertEquals(16, peer.readFrame(keys, WireHeader.PONG).size)
                await { links.any { it.udpBound } }
                peer.block(keys)
            }
        }
    }

    @Test fun confirmedSenderConfigDoesNotBecomeTheNextStreamsDefault() {
        server().use { server ->
            server.start()
            ready()
            server.withUdpPeer {
                for (id in listOf(1, 3)) {
                    server.updateShare(ShareStatus(1, "active"), id)
                    val sender = checkNotNull(server.streamTarget(id))
                    val initial = sender.format
                    val changed = StreamAudioConfig(frameMs = 20, bitrateKbps = 320)
                    sender.acknowledge(StreamFormat(changed, initial.epoch))
                    assertEquals(changed, server.streamConfigs()[id]?.activeConfig)
                    server.updateShare(ShareStatus(null, "stopped"), id)
                    server.updateShare(ShareStatus(2, "active"), id)
                    assertEquals(initial.config, server.streamConfigs()[id]?.activeConfig)
                }
            }
        }
    }

    @Test fun permanentDiscoveryBindFailureLeavesActiveMediaAlone() {
        server().use { server ->
            server.start()
            ready()
            server.withUdpPeer { keys ->
                refuseDiscovery = true
                probes.single().close()
                probes.single().reader!!.stopped()
                assertEquals(4, discoveryBinds.get())
                sendFrame(keys, WireHeader.PING, 2)
                assertEquals(16, readFrame(keys, WireHeader.PONG).size)
                assertTrue(failures.isEmpty())
            }
        }
    }

    @Test fun mediaRebuildDoesNotRetireStreamMultiplex() {
        mode = TransportMode.STREAM_MULTIPLEX
        server().use { server ->
            server.start()
            ready()
            Socket(host, tcp.single().localPort).use { client ->
                connect(client)
                val scope = checkNotNull(server.captureSession())
                media.single().close()
                await { media.size == 2 && media.last().listening.count == 0L }
                assertEquals(scope, server.captureSession())
                assertTrue(failures.isEmpty())
            }
        }
    }

    @Test fun closedReceiverRetiresLanAndReconnectsBidirectionally() = recoverMedia(sendFailure = false)

    @Test fun persistentSendFailureRetiresLanAndReconnectsBidirectionally() = recoverMedia(sendFailure = true)

    private fun recoverMedia(sendFailure: Boolean) {
        server().use { server ->
            server.start()
            ready()
            val original = media.single()
            server.withUdpPeer { keys ->
                if (sendFailure) {
                    original.sendFaults = 1
                    sendFrame(keys, WireHeader.PING, 2)
                    assertEquals(16, readFrame(keys, WireHeader.PONG).size)
                    assertFalse(original.isClosed)
                    original.sendFaults = Int.MAX_VALUE
                    sendFrame(keys, WireHeader.PING, 3)
                } else original.close()
                await { links.any { it.state == "Disconnected" } }
                assertNull(server.captureSession())
                await { media.size == 2 && media.last().listening.count == 0L }
                assertTrue(original.isClosed)
                assertTrue(media.last().sendBufferSize >= 32_768)
            }
            server.withUdpPeer { keys ->
                val audio = byteArrayOf(0xf8.toByte(), 0xff.toByte(), 0xfe.toByte())
                // The duplicate only increments replayDrops if the first audio frame authenticated.
                repeat(2) { sendFrame(keys, WireHeader.OPUS, 0, audio, stream = 2) }
                await { server.stats(2)?.replayDrops == 1L }
                server.updateShare(ShareStatus(1, "active"))
                val target = checkNotNull(server.streamTarget1)
                val seq = target.reserveSequence()
                val header = WireHeader(WireHeader.OPUS, 0, 1, 0, seq.toInt(), 0, audio.size, 0)
                target.send(seq, header.bytes(), audio, monotonicUs())
                assertArrayEquals(audio, readFrame(keys, WireHeader.OPUS))
            }
            assertEquals(2, media.size)
            assertTrue(failures.isEmpty())
        }
    }
}
