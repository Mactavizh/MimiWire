package com.mimiwire.app.crypto

import com.mimiwire.app.net.MimiWireServer
import com.mimiwire.app.net.PeerConnection
import com.mimiwire.app.net.TcpPeerConnection
import com.mimiwire.app.net.authenticatedDeviceModel
import com.mimiwire.app.net.discoveryDeviceModel
import com.mimiwire.app.service.Dashboard
import com.google.gson.JsonObject
import com.google.gson.JsonParser
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FilterOutputStream
import java.io.IOException
import java.io.PipedInputStream
import java.io.PipedOutputStream
import java.math.BigInteger
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.KeyFactory
import java.security.spec.ECPrivateKeySpec
import java.util.Base64
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference
import javax.crypto.AEADBadTagException

class ProtocolCryptoTest {
    @get:Rule val temporaryFolder = TemporaryFolder()
    private val root = File(checkNotNull(System.getProperty("mimiwire.vectors"))).reader().use {
        JsonParser.parseReader(it).asJsonObject
    }
    private val handshake = root.getAsJsonObject("handshake")
    private val modes = handshake.objects("modes").associateBy { it.int("pairing_mode") }
    private val frames = group("frames", 14).associateBy { it.string("id") }
    private val frameKeys = modes.getValue(root.int("frame_pairing_mode")).let {
        ProtocolCrypto.derive(handshake.bytes("ecdh_shared_secret_hex"), it.bytes("transcript_hash_hex"))
    }

    @Test
    fun allThreeHandshakeModesMatchTheFrozenTranscriptAndKeySchedule() {
        assertEquals(2, root.int("format_version"))
        assertEquals(2, handshake.int("protocol_version"))
        assertEquals(setOf(0, 1, 2), modes.keys)
        val clientEph = handshake.bytes("client_eph_pub_hex")
        val serverEph = handshake.bytes("server_eph_pub_hex")
        val clientId = handshake.bytes("client_id_pub_hex")
        val serverId = handshake.bytes("server_id_pub_hex")
        for (point in listOf(clientEph, serverEph, clientId, serverId))
            assertArrayEquals(point, ProtocolCrypto.exportPoint(ProtocolCrypto.importPoint(point)))
        val clientPrivate = privateKey(handshake.bytes("client_eph_private_hex"))
        val serverPrivate = privateKey(handshake.bytes("server_eph_private_hex"))
        val secret = handshake.bytes("ecdh_shared_secret_hex")
        assertArrayEquals(secret, ProtocolCrypto.sharedSecret(clientPrivate, ProtocolCrypto.importPoint(serverEph)))
        assertArrayEquals(secret, ProtocolCrypto.sharedSecret(serverPrivate, ProtocolCrypto.importPoint(clientEph)))
        assertEquals(32, secret.size)
        assertEquals(0, secret.u8(0))
        assertEquals(handshake.string("qr_fingerprint_b64"), ProtocolCrypto.fingerprint(clientId))
        for ((mode, vector) in modes) {
            val transport = vector.int("transport_mode")
            val port = vector.int("server_udp_port")
            val clientNonce = vector.bytes("client_nonce_hex")
            val serverNonce = vector.bytes("server_nonce_hex")
            val commitment = ProtocolCrypto.clientCommit(mode, transport, clientNonce, clientEph, clientId)
            assertArrayEquals(vector.bytes("client_commit_hex"), commitment)
            val transcript = ProtocolCrypto.transcript(mode, transport, port, clientNonce, clientEph, clientId,
                serverNonce, serverEph, serverId, vector.bytes("qr_secret_hex"))
            assertEquals(if (mode == 1) 382 else 350, transcript.size)
            assertArrayEquals(vector.bytes("transcript_hex"), transcript)
            val hash = ProtocolCrypto.sha256(transcript)
            assertArrayEquals(vector.bytes("transcript_hash_hex"), hash)
            val client = ProtocolCrypto.importPoint(clientId)
            val server = ProtocolCrypto.importPoint(serverId)
            for ((key, isServer, signatureName) in listOf(
                Triple(client, false, "client_signature_hex"), Triple(server, true, "server_signature_hex"),
            )) {
                val signature = vector.bytes(signatureName)
                assertArrayEquals(signature, ProtocolCrypto.derToP1363(ProtocolCrypto.p1363ToDer(signature)))
                assertTrue(ProtocolCrypto.verify(key, isServer, hash, signature))
                assertFalse(ProtocolCrypto.verify(key, !isServer, hash, signature))
            }
            val keys = ProtocolCrypto.derive(secret, hash)
            assertArrayEquals(vector.bytes("pc_to_phone_key_hex"), keys.pcToPhone.key)
            assertArrayEquals(vector.bytes("pc_to_phone_salt_hex"), keys.pcToPhone.salt)
            assertArrayEquals(vector.bytes("phone_to_pc_key_hex"), keys.phoneToPc.key)
            assertArrayEquals(vector.bytes("phone_to_pc_salt_hex"), keys.phoneToPc.salt)
            if (mode == 2) {
                assertArrayEquals(vector.bytes("sas_digest_hex"), ProtocolCrypto.sasDigest(hash))
                assertEquals(vector.string("sas_code"), ProtocolCrypto.sas(hash))
            }
            val flights = listOf(
                byteArrayOf(1, 2, mode.toByte(), transport.toByte()) + commitment,
                byteArrayOf(2, 0) + serverNonce + serverEph + serverId + ByteArray(2).apply { put16(0, port) },
                byteArrayOf(3) + clientNonce + clientEph + clientId,
                byteArrayOf(4, 0) + vector.bytes("server_signature_hex"),
                byteArrayOf(5, 0) + vector.bytes("client_signature_hex"),
                byteArrayOf(6, 0),
            )
            val framed = vector.getAsJsonArray("messages_framed_hex")
            assertEquals(6, framed.size())
            for ((index, flight) in flights.withIndex()) {
                val expected = hex(framed[index].asString)
                val output = ByteArrayOutputStream()
                HandshakeServer.writeMessage(output, flight)
                assertArrayEquals(expected, output.toByteArray())
                assertArrayEquals(flight, HandshakeServer.readMessage(ByteArrayInputStream(expected), flight.size))
            }
        }
        assertThrows(IllegalArgumentException::class.java) {
            ProtocolCrypto.importPoint(ByteArray(65).apply { this[0] = 4 })
        }
    }

    @Test
    fun fourteenFramesAuthenticateAndMatchWireByteForByte() {
        for ((id, frame) in frames) {
            val f = frame.getAsJsonObject("fields")
            val header = WireHeader(f.int("ver_type"), f.int("flags"), f.int("stream_id"), f.int("cfg_epoch"),
                f.int("seq"), f.int("ts_samples"), f.int("payload_len"), f.int("aux"))
            val bytes = frame.bytes("header_hex")
            assertArrayEquals(id, bytes, header.bytes())
            assertEquals(id, header, WireHeader.read(bytes))
            val plaintext = frame.bytes("plaintext_hex")
            val direction = frame.int("direction")
            val wrap = frame.int("seq_wrap_epoch")
            val keys = frameKeys.forDirection(direction)
            assertArrayEquals(id, frame.bytes("nonce_hex"),
                ProtocolCrypto.nonce(keys.salt, direction, header.stream, header.epoch, wrap, header.sequence))
            val wire = frame.wire()
            assertArrayEquals(id, wire, ProtocolCrypto.seal(keys, direction, wrap, bytes, plaintext))
            val withPrefix = ProtocolCrypto.seal(keys, direction, wrap, bytes, plaintext, prefixed = true)
            assertEquals(id, wire.size, withPrefix.le16(0))
            assertArrayEquals(id, wire, withPrefix.copyOfRange(2, withPrefix.size))
            assertArrayEquals(id, plaintext, ProtocolCrypto.open(keys, direction, wrap, wire))
            assertTrue(id, wireSizeMatches(wire, wire.size, frame.link()))
            assertNull(id, validatePayload(header, plaintext, frame.link(), direction))
        }
    }

    @Test
    fun sevenNonceCasesPreserveUnsignedFields() {
        for (case in group("nonce_cases", 7)) {
            val direction = case.int("direction")
            assertArrayEquals(case.bytes("nonce_hex"), ProtocolCrypto.nonce(frameKeys.forDirection(direction).salt,
                direction, case.int("stream_id"), case.int("cfg_epoch"), case.int("seq_wrap_epoch"), case.int("seq")))
        }
    }

    @Test
    fun rejectsTwentyThreeInvalidMediaCasesForTheSpecifiedReason() {
        for (case in group("invalid_media", 23)) {
            val header = WireHeader.read(case.bytes("header_hex"))
            val direction = if (case.has("direction")) case.int("direction") else header.stream % 2
            assertEquals(case.string("id"), case.string("reason"),
                validatePayload(header, case.bytes("plaintext_hex"), case.link(), direction))
        }
    }

    @Test
    fun rejectsAllThreeMalformedDatagrams() {
        for (case in group("datagrams", 3)) {
            val wire = case.bytes("wire_hex")
            val result = if (wireSizeMatches(wire, wire.size, LinkFraming.UDP)) "ok" else "bad_size"
            assertEquals(case.string("id"), case.string("result"), result)
        }
    }

    @Test
    fun nineStreamCasesCoverSplitsCoalescingMismatchAndEof() {
        for (case in group("stream_framing", 9)) {
            val reader = StreamFrameReader()
            val expectedChunks = case.getAsJsonArray(
                if (case.has("emitted_hex_by_chunk")) "emitted_hex_by_chunk" else "emitted_ids_by_chunk",
            )
            var actualResult = "ok"
            var chunkCount = 0
            for (chunk in case.getAsJsonArray("chunks_hex")) {
                val actual = mutableListOf<ByteArray>()
                try {
                    reader.feed(hex(chunk.asString), emit = actual::add)
                } catch (error: FramingException) {
                    actualResult = error.message.orEmpty()
                }
                val expected = expectedChunks[chunkCount++].asJsonArray.map {
                    if (case.has("emitted_hex_by_chunk")) hex(it.asString) else frames.getValue(it.asString).wire()
                }
                assertEquals(case.string("id"), expected.size, actual.size)
                for ((wanted, got) in expected.zip(actual)) assertArrayEquals(wanted, got)
                if (case.has("empty_payload_validation")) {
                    val validation = case.getAsJsonObject("empty_payload_validation")
                    val wire = actual.single()
                    val dir = validation.int("direction")
                    val payload = ProtocolCrypto.open(frameKeys.forDirection(dir), dir, validation.int("seq_wrap_epoch"), wire)
                    assertEquals(validation.string("result"),
                        validatePayload(WireHeader.read(wire), payload, LinkFraming.STREAM, dir))
                }
                if (actualResult != "ok") break
            }
            if (actualResult == "ok") {
                try { reader.end() } catch (error: FramingException) { actualResult = error.message.orEmpty() }
            }
            assertEquals(case.string("id"), expectedChunks.size(), chunkCount)
            assertEquals(case.string("id"), case.string("result"), actualResult)
        }
    }

    @Test
    fun aadCiphertextAndTagTamperingEachFailAuthentication() {
        for (case in group("tamper", 3)) {
            val frame = frames.getValue(case.string("frame_id"))
            val wire = listOf("header_hex", "ciphertext_hex", "tag_hex").fold(ByteArray(0)) { body, field ->
                body + if (case.string("replace") == field) case.bytes("value_hex") else frame.bytes(field)
            }
            val direction = frame.int("direction")
            assertEquals("auth_failure", case.string("result"))
            assertThrows(AEADBadTagException::class.java) {
                ProtocolCrypto.open(frameKeys.forDirection(direction), direction, frame.int("seq_wrap_epoch"), wire)
            }
        }
    }

    @Test
    fun nineReplayStepsCoverWrapLatePacketsAndBadTagRollback() {
        val replay = root.getAsJsonObject("replay")
        val direction = replay.int("direction")
        val window = ReplayWindow(replay.get("initial_high").asLong,
            replay.string("initial_bitmap_hex").toULong(16).toLong())
        val steps = replay.objects("steps")
        assertEquals(9, steps.size)
        for (step in steps) {
            val frame = frames.getValue(step.string("frame_id"))
            val wire = frame.wire()
            if (step.get("flip_tag_bit")?.asBoolean == true)
                wire[wire.lastIndex] = (wire.last().toInt() xor 1).toByte()
            val header = WireHeader.read(wire)
            assertEquals(replay.int("stream_id"), header.stream)
            assertEquals(direction, frame.int("direction"))
            val probe = window.probe(header.sequence)
            val result = probe.rejection ?: try {
                ProtocolCrypto.open(frameKeys.forDirection(direction), direction, (probe.number ushr 32).toInt(), wire)
                window.accept(probe.number)
                "accept"
            } catch (_: AEADBadTagException) {
                "bad_tag"
            }
            assertEquals(step.string("frame_id"), step.string("result"), result)
        }
        assertEquals("ambiguous_or_exhausted", ReplayWindow(0, 1).probe(Int.MIN_VALUE).rejection)
        assertEquals("ambiguous_or_exhausted", ReplayWindow(LAST_SEQUENCE, 1).probe(0).rejection)
    }

    @Test(timeout = 15_000)
    fun sixMessageServerSupportsSasResumeAndOneTimeQr() {
        val store = MemoryStore()
        val qr = QrPairing()
        val peer = ProtocolCrypto.generateKey()
        val fingerprint = ProtocolCrypto.fingerprint(ProtocolCrypto.exportPoint(peer.public))
        val secret = ByteArray(32) { it.toByte() }
        assertNull(exchange(store, qr, peer, mode = 0, authError = 1))
        assertNull(exchange(store, qr, peer, mode = 2, allowSas = false))
        assertNull(exchange(store, qr, peer, mode = 2, acceptSas = false))
        assertFalse(store.isPaired(fingerprint))
        assertNotNull(exchange(store, qr, peer, mode = 2))
        assertTrue(store.isPaired(fingerprint))
        assertNull(exchange(store, qr, peer, mode = 0, badSignature = true))
        assertNotNull(exchange(store, qr, peer, mode = 0))
        store.forgetPeers()
        assertTrue(qr.armJson(qrJson(fingerprint, secret)))
        assertNull(exchange(store, qr, peer, mode = 1, qrSecret = ByteArray(32), wrongQrSecret = true))
        assertFalse(store.isPaired(fingerprint))
        assertNotNull(exchange(store, qr, peer, mode = 1, qrSecret = secret))
        assertTrue(store.isPaired(fingerprint))
        assertNull(exchange(store, qr, peer, mode = 1, qrSecret = secret, authError = 2))
    }

    @Test(timeout = 8_000)
    fun phoneCanRejectSasBeforeClientFinishAndReleaseSlotImmediately() {
        checkSasRejection(pcConfirmsFirst = false)
    }

    @Test(timeout = 8_000)
    fun phoneRejectingAfterVerifiedClientFinishSendsRejectSasBeforeClose() {
        checkSasRejection(pcConfirmsFirst = true)
    }

    @Test(timeout = 8_000)
    fun blockedRfcommFinalFlushExpiresAndOldReaderCannotReleaseReplacement() {
        checkSasRejection(pcConfirmsFirst = true, blockFinalFlush = true)
    }

    private fun checkSasRejection(pcConfirmsFirst: Boolean, blockFinalFlush: Boolean = false) {
        val directory = temporaryFolder.newFolder().toPath()
        val store = FileIdentityStore(directory)
        val challenge = AtomicReference<SasChallenge?>()
        val challengeOffered = CountDownLatch(1)
        val waitingForPhone = CountDownLatch(1)
        val disconnected = CountDownLatch(1)
        val flushBlocked = CountDownLatch(1)
        val closedDuringFlush = CountDownLatch(1)
        val releaseOldReader = CountDownLatch(1)
        val oldReader = AtomicReference<Thread>()
        val clock = AtomicLong(10_000)
        val loopback = InetAddress.getLoopbackAddress()
        MimiWireServer(store, QrPairing(), "test-phone", "test",
            onLink = { if (it.state == "Disconnected") disconnected.countDown() },
            onBluetoothListening = {},
            onSas = {
                challenge.set(it)
                if (it != null) challengeOffered.countDown()
            },
            onLanStreaming = {},
            onFailure = { error(it) },
            onPeerStreamStop = { _, _, _ -> },
            authorizeSas = { true },
            onMicRequest = { _, _, _ -> },
            onPlaybackChanged = {},
            onRootPlaybackRequested = {},
            selectedPreset = { null },
            elapsedMs = {
                if (challenge.get()?.awaitingLocalDecision == true) waitingForPhone.countDown()
                clock.get()
            },
        ).use { server ->
            DatagramSocket(0, loopback).use { audio ->
                ServerSocket(0, 3, loopback).use { listener ->
                    Socket(loopback, listener.localPort).use { client ->
                        client.soTimeout = 2_000
                        listener.accept().use { accepted ->
                            val peer = TcpPeerConnection(accepted)
                            server.acceptPeer(object : PeerConnection by peer {
                                override val isBluetooth get() = blockFinalFlush
                                override fun setReadTimeout(ms: Int) {
                                    if (!blockFinalFlush) peer.setReadTimeout(ms)
                                }
                                override fun close() {
                                    peer.close()
                                    closedDuringFlush.countDown()
                                }
                                override val outputStream = object : FilterOutputStream(peer.outputStream.buffered()) {
                                    private var flushes = 0
                                    override fun flush() {
                                        if (blockFinalFlush && ++flushes == 3) {
                                            oldReader.set(Thread.currentThread())
                                            flushBlocked.countDown()
                                            check(closedDuringFlush.await(3, TimeUnit.SECONDS))
                                            check(releaseOldReader.await(3, TimeUnit.SECONDS))
                                            throw IOException("Peer closed during RFCOMM flush")
                                        }
                                        super.flush()
                                    }
                                }
                            }, audio)
                            val nonce = ByteArray(32)
                            val eph = ProtocolCrypto.exportPoint(ProtocolCrypto.generateKey().public)
                            val identity = ProtocolCrypto.generateKey()
                            val id = ProtocolCrypto.exportPoint(identity.public)
                            val output = client.getOutputStream()
                            val input = client.getInputStream()
                            HandshakeServer.writeMessage(output,
                                byteArrayOf(1, 2, 2, 0) + ProtocolCrypto.clientCommit(2, 0, nonce, eph, id))
                            val hello = HandshakeServer.readMessage(input, 166)
                            HandshakeServer.writeMessage(output, byteArrayOf(3) + nonce + eph + id)
                            val auth = HandshakeServer.readMessage(input, 66)
                            assertEquals(0, auth.u8(1))
                            assertTrue(challengeOffered.await(2, TimeUnit.SECONDS))
                            val current = checkNotNull(challenge.get())
                            if (pcConfirmsFirst) {
                                val transcript = ProtocolCrypto.transcript(2, 0, hello.le16(164), nonce, eph, id,
                                    hello.copyOfRange(2, 34), hello.copyOfRange(34, 99), hello.copyOfRange(99, 164), ByteArray(0))
                                val signature = ProtocolCrypto.sign(identity.private, false, ProtocolCrypto.sha256(transcript))
                                HandshakeServer.writeMessage(output, byteArrayOf(5, 0) + signature)
                                assertTrue(waitingForPhone.await(2, TimeUnit.SECONDS))
                            }
                            assertFalse(server.resolveSasAttempt("old-attempt", accepted = false))
                            assertFalse(peer.isClosed)
                            assertTrue(server.resolveSasAttempt(current.attemptId, accepted = false))
                            if (blockFinalFlush) {
                                assertTrue(flushBlocked.await(2, TimeUnit.SECONDS))
                                clock.addAndGet(4_999)
                                server.expireHandshake()
                                assertFalse(peer.isClosed)
                                assertEquals(current.attemptId, challenge.get()?.attemptId)
                                clock.incrementAndGet()
                                server.expireHandshake()
                                assertTrue(peer.isClosed)
                            } else if (pcConfirmsFirst) {
                                assertArrayEquals(byteArrayOf(6, 2), HandshakeServer.readMessage(input, 2))
                            } else {
                                assertTrue(peer.isClosed)
                                assertEquals(0L, disconnected.count)
                            }
                            assertEquals(-1, input.read())
                            assertTrue(disconnected.await(2, TimeUnit.SECONDS))
                            assertNull(challenge.get())
                            assertFalse(FileIdentityStore(directory).isPaired(ProtocolCrypto.fingerprint(id)))
                        }
                        Socket(loopback, listener.localPort).use { retry ->
                            retry.soTimeout = 2_000
                            listener.accept().use { accepted ->
                                server.acceptPeer(TcpPeerConnection(accepted), audio)
                                if (blockFinalFlush) {
                                    releaseOldReader.countDown()
                                    val reader = checkNotNull(oldReader.get())
                                    reader.join(2_000)
                                    assertFalse(reader.isAlive)
                                    Socket(loopback, listener.localPort).use { extra ->
                                        extra.soTimeout = 2_000
                                        server.acceptPeer(TcpPeerConnection(listener.accept()), audio)
                                        assertArrayEquals(byteArrayOf(2, 4), HandshakeServer.readMessage(extra.getInputStream(), 2))
                                    }
                                }
                                HandshakeServer.writeMessage(retry.getOutputStream(), byteArrayOf(1, 1))
                                assertArrayEquals(byteArrayOf(2, 3), HandshakeServer.readMessage(retry.getInputStream(), 2))
                            }
                        }
                    }
                }
            }
        }
    }

    @Test
    fun discoveryPublishesOnlySanitizedHardwareModel() {
        val model = authenticatedDeviceModel(" Pixel 10 ", "frankel", "Google")
        assertEquals("Pixel 10", model)
        assertEquals("frankel", authenticatedDeviceModel("unknown", "frankel", "Google"))
        assertEquals("Android", authenticatedDeviceModel(null, " ", "UNKNOWN"))
        assertEquals("Pixel 10", discoveryDeviceModel(" Pixel 10\u200B "))
        assertEquals("MimiPhone 14 (MW-100)", discoveryDeviceModel("MimiPhone 14 (MW-100)\n"))
        assertEquals("MimiWire Android", discoveryDeviceModel("UNKNOWN"))
        assertEquals("MimiWire Android", discoveryDeviceModel(null))
    }

    @Test(timeout = 15_000)
    fun revokingOneAuthenticatedFingerprintLeavesOtherComputerWithSameNamePaired() {
        val directory = temporaryFolder.newFolder().toPath()
        val first = ProtocolCrypto.generateKey()
        val second = ProtocolCrypto.generateKey()
        val qr = QrPairing()
        val initial = FileIdentityStore(directory)
        val firstAuth = checkNotNull(exchange(initial, qr, first, mode = 2))
        val secondAuth = checkNotNull(exchange(initial, qr, second, mode = 2))
        assertEquals(ProtocolCrypto.fingerprint(ProtocolCrypto.exportPoint(first.public)), firstAuth.fingerprint)
        assertEquals(ProtocolCrypto.fingerprint(ProtocolCrypto.exportPoint(second.public)), secondAuth.fingerprint)
        val reloaded = FileIdentityStore(directory)
        assertEquals(setOf(PeerRecord(firstAuth.fingerprint, null, 0), PeerRecord(secondAuth.fingerprint, null, 0)),
            reloaded.pairedPeers().toSet())
        reloaded.recordConnection(firstAuth.fingerprint, "共享设备名", 100)
        reloaded.recordConnection(secondAuth.fingerprint, "共享设备名", 200)
        reloaded.recordConnection("unknown fingerprint", "共享设备名", 300)
        assertEquals(listOf(secondAuth.fingerprint, firstAuth.fingerprint), reloaded.pairedPeers().map { it.fingerprint })
        assertTrue(reloaded.revokePeer(firstAuth.fingerprint))
        assertFalse(reloaded.revokePeer("共享设备名"))
        val afterRevoke = FileIdentityStore(directory)
        assertEquals(listOf(PeerRecord(secondAuth.fingerprint, "共享设备名", 200)), afterRevoke.pairedPeers())
        assertNull(exchange(afterRevoke, qr, first, mode = 0, authError = 1))
        assertNotNull(exchange(afterRevoke, qr, second, mode = 0))
        afterRevoke.forgetPeers()
        assertTrue(FileIdentityStore(directory).pairedPeers().isEmpty())
    }

    @Test(timeout = 15_000)
    fun qrExpiryAndReplacementRejectBeforePinAndReady() {
        val now = AtomicLong()
        val store = MemoryStore()
        val qr = QrPairing(now::get)
        val peer = ProtocolCrypto.generateKey()
        val fingerprint = ProtocolCrypto.fingerprint(ProtocolCrypto.exportPoint(peer.public))
        val secret = ByteArray(32) { 42 }
        try {
            assertTrue(qr.armJson(qrJson(fingerprint, secret)))
            assertNull(exchange(store, qr, peer, 1, qrSecret = secret, qrExpired = true,
                beforeFinish = { now.addAndGet(120_000L) }))
            assertFalse(store.isPaired(fingerprint))
            assertTrue(qr.armJson(qrJson(fingerprint, secret)))
            val replacement = ByteArray(32) { 17 }
            assertNull(exchange(store, qr, peer, 1, qrSecret = secret, qrExpired = true,
                beforeFinish = { assertTrue(qr.armJson(qrJson(fingerprint, replacement))) }))
            assertFalse(store.isPaired(fingerprint))
            assertNotNull(exchange(store, qr, peer, 1, qrSecret = replacement))
        } finally {
            qr.clear()
        }
    }

    @Test
    fun strictQrRejectsMalformedOffersAndKeepsOneCurrentOfferPerFingerprint() {
        val qr = QrPairing()
        val fingerprint = handshake.string("qr_fingerprint_b64")
        val secret = ByteArray(32) { it.toByte() }
        val json = qrJson(fingerprint, secret)
        val badOffers = listOf(
            json.replace("\"v\":2", "\"v\":1"),
            json.replace("\"v\":2", "\"v\":2,\"v\":2"),
            json.replace("\"v\":2", "\"v\":\"2\""),
            json.replace("\"v\":2", "\"v\":2.0"),
            json.replace("\"port\":49160", "\"port\":65536"),
            json.replace("\"port\":49160", "\"port\":\"49160\""),
            json.replace("\"127.0.0.1\"", "127"),
            json.replace(fingerprint, fingerprint.dropLast(1)),
            json.replace(UUID(0, 1).toString(), "1-1-1-1-1"),
            json.trimEnd('}') + ",}",
            "$json {}",
            qrJson(fingerprint, ByteArray(31)),
        )
        try {
            assertTrue(qr.armJson(json))
            for (bad in badOffers) assertFalse(qr.armJson(bad))
            val copy = ByteArray(32)
            val old = checkNotNull(qr.match(fingerprint, copy))
            assertArrayEquals(secret, copy)
            val other = ProtocolCrypto.fingerprint(ProtocolCrypto.exportPoint(ProtocolCrypto.generateKey().public))
            assertTrue(qr.armJson(qrJson(other, secret)))
            assertTrue(qr.armJson(qrJson(fingerprint, ByteArray(32) { 7 })))
            assertArrayEquals(ByteArray(32), old.secret)
            assertFalse(qr.consume(old) { error("Replaced offers cannot pin") })
            val valid = checkNotNull(qr.match(other, copy))
            assertTrue(qr.consume(valid) {})
            assertArrayEquals(ByteArray(32), valid.secret)
            assertNull(qr.match(other, copy))
            assertNotNull(qr.match(fingerprint, copy))
        } finally {
            qr.clear()
        }
    }

    @Test
    fun qrV2AcceptsOnlyIpv4AndIpv6LiteralsInEveryArrayEntry() {
        val qr = QrPairing()
        val fingerprint = handshake.string("qr_fingerprint_b64")
        val json = qrJson(fingerprint, ByteArray(32))
        try {
            val valid = listOf("0.0.0.0", "255.255.255.255", "::", "::1", "2001:db8::1",
                "2001:DB8:0:0:0:0:0:1", "::ffff:192.0.2.1", "fe80::abcd%12")
            val arrayEntries = valid.joinToString { "\"$it\"" }
            assertTrue(qr.armJson(json.replace("\"127.0.0.1\"", arrayEntries)))
            val invalid = listOf("localhost", "pc.example.org", "not an IP", "", " 127.0.0.1", "127.1",
                "256.1.1.1", "01.2.3.4", "127.0.0.1:49160", "[::1]", "2001:::1", "1::2::3",
                "1:2:3:4:5:6:7", "1:2:3:4:5:6:7:8:9", "1:2:3:4:5:6:7:8::", "::ffff:192.0.2.999",
                "192.0.2.1::", "fe80::1%not-an-id")
            for (ip in invalid) {
                assertFalse(ip, qr.armJson(json.replace("\"127.0.0.1\"", "\"127.0.0.1\",\"$ip\"")))
            }
        } finally {
            qr.clear()
        }
    }

    @Test
    fun dashboardDeadlineFollowsRealQrOfferReplacementConsumptionExpiryAndClear() {
        var now = 3_000L
        var dashboard = Dashboard()
        val qr = QrPairing({ now }) { deadline -> dashboard = dashboard.copy(qrOfferExpiresAtElapsedMs = deadline) }
        val fingerprint = handshake.string("qr_fingerprint_b64")
        val json = qrJson(fingerprint, ByteArray(32))
        try {
            val first = checkNotNull(qr.armJsonReturningOffer(json))
            assertEquals(123_000L, dashboard.qrOfferExpiresAtElapsedMs)
            now += 37_000L
            val current = checkNotNull(qr.armJsonReturningOffer(json))
            qr.cancel(first)
            assertEquals(160_000L, dashboard.qrOfferExpiresAtElapsedMs)
            assertTrue(qr.consume(current) {})
            assertNull(dashboard.qrOfferExpiresAtElapsedMs)
            assertTrue(qr.armJson(json))
            now += 120_000L
            assertNull(qr.match(fingerprint, ByteArray(32)))
            assertNull(dashboard.qrOfferExpiresAtElapsedMs)
            assertTrue(qr.armJson(json))
            qr.clear()
            assertNull(dashboard.qrOfferExpiresAtElapsedMs)
        } finally {
            qr.clear()
        }
    }

    @Test
    fun commitmentMismatchAndLegacyVersionProduceGoldenErrors() {
        val store = MemoryStore()
        val server = HandshakeServer(store, QrPairing(), 49161,
            onSas = { error("SAS must follow a valid opening") }, authorizeSas = { true })
        val mismatch = handshake.getAsJsonObject("commit_mismatch")
        val commit = hex(modes.getValue(mismatch.int("pairing_mode")).getAsJsonArray("messages_framed_hex")[0].asString)
        val output = ByteArrayOutputStream()
        assertNull(server.run(ByteArrayInputStream(commit + mismatch.bytes("reveal_framed_hex")), output, {}))
        val reply = ByteArrayInputStream(output.toByteArray())
        assertEquals(2, HandshakeServer.readMessage(reply, 166).u8(0))
        assertArrayEquals(mismatch.bytes("response_framed_hex"), reply.readBytes())
        for (version in listOf(1, 99)) {
            output.reset()
            // The legacy discriminator must be read before the v2-only size check or the rest of the body.
            assertNull(server.run(ByteArrayInputStream(byteArrayOf(166.toByte(), 0, 1, version.toByte())), output, {}))
            assertArrayEquals(byteArrayOf(2, 0, 2, 3), output.toByteArray())
        }
    }

    private fun exchange(
        store: IdentityStore, qr: QrPairing, identity: java.security.KeyPair, mode: Int,
        qrSecret: ByteArray = ByteArray(0), acceptSas: Boolean = true, authError: Int? = null,
        allowSas: Boolean = true, wrongQrSecret: Boolean = false, badSignature: Boolean = false,
        qrExpired: Boolean = false, beforeFinish: () -> Unit = {},
    ): HandshakeResult? {
        val pool = Executors.newSingleThreadExecutor()
        try {
            PipedInputStream(4096).use { clientInput ->
                PipedInputStream(4096).use { serverInput ->
                    PipedOutputStream(serverInput).use { clientOutput ->
                        PipedOutputStream(clientInput).use { serverOutput ->
                            val sas = AtomicReference<SasChallenge?>()
                            val server = HandshakeServer(store, qr, 49161, sas::set, authorizeSas = { allowSas })
                            val done = pool.submit<HandshakeResult?> { server.run(serverInput, serverOutput, {}) }
                            val ephemeral = ProtocolCrypto.generateKey()
                            val nonce = ByteArray(32) { (it + 1).toByte() }
                            val eph = ProtocolCrypto.exportPoint(ephemeral.public)
                            val id = ProtocolCrypto.exportPoint(identity.public)
                            val transport = if (mode == 1) 1 else 0
                            HandshakeServer.writeMessage(clientOutput,
                                byteArrayOf(1, 2, mode.toByte(), transport.toByte()) +
                                    ProtocolCrypto.clientCommit(mode, transport, nonce, eph, id))
                            val hello = HandshakeServer.readMessage(clientInput, 2, 166)
                            if (mode == 2 && !allowSas) {
                                assertArrayEquals(byteArrayOf(2, 4), hello)
                                return done.get(5, TimeUnit.SECONDS)
                            }
                            assertEquals(166, hello.size)
                            assertEquals(2, hello.u8(0))
                            assertEquals(0, hello.u8(1))
                            assertEquals(if (transport == 0) 0 else 49161, hello.le16(164))
                            val serverEphemeral = hello.copyOfRange(34, 99)
                            val serverIdentity = hello.copyOfRange(99, 164)
                            assertArrayEquals(ProtocolCrypto.exportPoint(store.identity.keys.public), serverIdentity)
                            HandshakeServer.writeMessage(clientOutput, byteArrayOf(3) + nonce + eph + id)
                            val auth = HandshakeServer.readMessage(clientInput, 2, 66)
                            if (authError != null) {
                                assertArrayEquals(byteArrayOf(4, authError.toByte()), auth)
                                return done.get(5, TimeUnit.SECONDS)
                            }
                            assertEquals(66, auth.size)
                            assertEquals(4, auth.u8(0))
                            assertEquals(0, auth.u8(1))
                            val hash = ProtocolCrypto.sha256(ProtocolCrypto.transcript(mode, transport, hello.le16(164),
                                nonce, eph, id, hello.copyOfRange(2, 34), serverEphemeral, serverIdentity, qrSecret))
                            assertEquals(!wrongQrSecret, ProtocolCrypto.verify(ProtocolCrypto.importPoint(serverIdentity),
                                true, hash, auth.copyOfRange(2, 66)))
                            if (wrongQrSecret) {
                                HandshakeServer.writeMessage(clientOutput, byteArrayOf(5, 2))
                                assertNull(done.get(5, TimeUnit.SECONDS))
                                assertEquals(0, clientInput.available())
                                return null
                            }
                            val challenge = sas.get()
                            if (mode == 2) {
                                assertNotNull(challenge)
                                assertEquals(ProtocolCrypto.sas(hash), challenge!!.code)
                            } else assertNull(challenge)
                            beforeFinish()
                            val signature = ProtocolCrypto.sign(identity.private, false, hash)
                            if (badSignature) signature.fill(0)
                            HandshakeServer.writeMessage(clientOutput, byteArrayOf(5, 0) + signature)
                            challenge?.resolve(acceptSas)
                            val ready = HandshakeServer.readMessage(clientInput, 2)
                            val status: Byte = when {
                                badSignature -> 1
                                !acceptSas -> 2
                                qrExpired -> 3
                                else -> 0
                            }
                            assertArrayEquals(byteArrayOf(6, status), ready)
                            val result = done.get(5, TimeUnit.SECONDS)
                            if (status == 0.toByte()) {
                                val keys = ProtocolCrypto.derive(ProtocolCrypto.sharedSecret(ephemeral.private,
                                    ProtocolCrypto.importPoint(serverEphemeral)), hash)
                                assertArrayEquals(keys.pcToPhone.key, result!!.keys.pcToPhone.key)
                                assertArrayEquals(keys.pcToPhone.salt, result.keys.pcToPhone.salt)
                                assertArrayEquals(keys.phoneToPc.key, result.keys.phoneToPc.key)
                                assertArrayEquals(keys.phoneToPc.salt, result.keys.phoneToPc.salt)
                                assertEquals(TransportMode.entries[transport], result.mode)
                            } else assertNull(result)
                            assertNull(sas.get())
                            return result
                        }
                    }
                }
            }
        } finally {
            pool.shutdownNow()
        }
    }

    private fun qrJson(fingerprint: String, secret: ByteArray) = JsonObject().apply {
        addProperty("v", 2)
        addProperty("id", UUID(0, 1).toString())
        addProperty("pub_fp_sha256_b64", fingerprint)
        addProperty("qr_secret_b64", Base64.getEncoder().encodeToString(secret))
        add("ips", com.google.gson.JsonArray().apply { add("127.0.0.1") })
        addProperty("port", 49160)
    }.toString()

    private class MemoryStore : IdentityStore {
        override val identity = DeviceIdentity("test-phone", ProtocolCrypto.generateKey())
        private val peers = mutableSetOf<String>()
        override fun isPaired(fingerprint: String) = fingerprint in peers
        override fun pair(fingerprint: String) { peers.add(fingerprint) }
        override fun forgetPeers() { peers.clear() }
    }

    private fun privateKey(raw: ByteArray) = KeyFactory.getInstance("EC")
        .generatePrivate(ECPrivateKeySpec(BigInteger(1, raw), ProtocolCrypto.curve))

    private fun group(name: String, count: Int) = root.objects(name).also { assertEquals(name, count, it.size) }
    private fun JsonObject.objects(name: String) = getAsJsonArray(name).map { it.asJsonObject }
    private fun JsonObject.string(name: String) = get(name).asString
    private fun JsonObject.int(name: String) = get(name).asLong.toInt()
    private fun JsonObject.bytes(name: String) = hex(string(name))
    private fun JsonObject.link() = if (string("link") == "udp") LinkFraming.UDP else LinkFraming.STREAM
    private fun JsonObject.wire() = bytes("header_hex") + bytes("ciphertext_hex") + bytes("tag_hex")
    private fun hex(value: String) = java.util.HexFormat.of().parseHex(value)
}
