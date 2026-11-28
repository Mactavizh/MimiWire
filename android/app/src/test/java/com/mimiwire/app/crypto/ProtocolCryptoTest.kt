package com.mimiwire.app.crypto

import com.google.gson.JsonObject
import com.google.gson.JsonParser
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.io.PipedInputStream
import java.io.PipedOutputStream
import java.math.BigInteger
import java.security.KeyFactory
import java.security.spec.ECPrivateKeySpec
import java.util.Base64
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.crypto.AEADBadTagException

class ProtocolCryptoTest {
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
        assertEquals(1, root.int("format_version"))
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
            val transcript = ProtocolCrypto.transcript(mode, vector.bytes("client_nonce_hex"), clientEph, clientId,
                vector.bytes("server_nonce_hex"), serverEph, serverId, vector.bytes("qr_token_hex"))
            assertEquals(if (mode == 1) 363 else 347, transcript.size)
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
    fun fourMessageServerSupportsSasResumeAndOneTimeQr() {
        val store = MemoryStore()
        val qr = QrPairing()
        val peer = ProtocolCrypto.generateKey()
        val fingerprint = ProtocolCrypto.fingerprint(ProtocolCrypto.exportPoint(peer.public))
        val token = ByteArray(16) { it.toByte() }
        assertNull(exchange(store, qr, peer, mode = 0, error = 1))
        assertNull(exchange(store, qr, peer, mode = 2, acceptSas = false))
        assertFalse(store.isPaired(fingerprint))
        assertNotNull(exchange(store, qr, peer, mode = 2))
        assertTrue(store.isPaired(fingerprint))
        assertNotNull(exchange(store, qr, peer, mode = 0))
        store.forgetPeers()
        qr.arm(fingerprint, Base64.getEncoder().encodeToString(token))
        assertNull(exchange(store, qr, peer, mode = 1, token = ByteArray(16), error = 2))
        assertNotNull(exchange(store, qr, peer, mode = 1, token = token))
        assertTrue(store.isPaired(fingerprint))
        assertNull(exchange(store, qr, peer, mode = 1, token = token, error = 2))
    }

    private fun exchange(
        store: MemoryStore, qr: QrPairing, identity: java.security.KeyPair, mode: Int,
        token: ByteArray = ByteArray(0), acceptSas: Boolean = true, error: Int? = null,
    ): HandshakeResult? {
        val pool = Executors.newSingleThreadExecutor()
        try {
            PipedInputStream(4096).use { clientInput ->
                PipedInputStream(4096).use { serverInput ->
                    PipedOutputStream(serverInput).use { clientOutput ->
                        PipedOutputStream(clientInput).use { serverOutput ->
                            val server = HandshakeServer(store, qr, 49161,
                                { challenge -> challenge?.resolve(acceptSas) })
                            val done = pool.submit<HandshakeResult?> { server.run(serverInput, serverOutput, {}) }
                            val ephemeral = ProtocolCrypto.generateKey()
                            val nonce = ByteArray(32) { (it + 1).toByte() }
                            val eph = ProtocolCrypto.exportPoint(ephemeral.public)
                            val id = ProtocolCrypto.exportPoint(identity.public)
                            val transport = if (mode == 1) 1 else 0
                            HandshakeServer.writeMessage(clientOutput,
                                byteArrayOf(1, 1, mode.toByte(), transport.toByte()) + nonce + eph + id + token)
                            val hello = HandshakeServer.readMessage(clientInput)
                            if (error != null) {
                                assertArrayEquals(byteArrayOf(2, error.toByte()), hello)
                                return done.get(5, TimeUnit.SECONDS)
                            }
                            assertEquals(230, hello.size)
                            assertEquals(2, hello.u8(0))
                            assertEquals(0, hello.u8(1))
                            assertEquals(if (transport == 0) 0 else 49161, hello.le16(228))
                            val serverEphemeral = hello.copyOfRange(34, 99)
                            val serverIdentity = hello.copyOfRange(99, 164)
                            assertArrayEquals(ProtocolCrypto.exportPoint(store.identity.keys.public), serverIdentity)
                            val hash = ProtocolCrypto.sha256(ProtocolCrypto.transcript(mode, nonce, eph, id,
                                hello.copyOfRange(2, 34), serverEphemeral, serverIdentity, token))
                            assertTrue(ProtocolCrypto.verify(ProtocolCrypto.importPoint(serverIdentity), true, hash,
                                hello.copyOfRange(164, 228)))
                            val signature = ProtocolCrypto.sign(identity.private, false, hash)
                            HandshakeServer.writeMessage(clientOutput, byteArrayOf(3, 0) + signature)
                            val ready = HandshakeServer.readMessage(clientInput)
                            assertArrayEquals(byteArrayOf(4, if (acceptSas) 0 else 2), ready)
                            val result = done.get(5, TimeUnit.SECONDS)
                            if (acceptSas) {
                                val keys = ProtocolCrypto.derive(ProtocolCrypto.sharedSecret(ephemeral.private,
                                    ProtocolCrypto.importPoint(serverEphemeral)), hash)
                                assertArrayEquals(keys.pcToPhone.key, result!!.keys.pcToPhone.key)
                                assertArrayEquals(keys.phoneToPc.salt, result.keys.phoneToPc.salt)
                                assertEquals(TransportMode.entries[transport], result.mode)
                            }
                            return result
                        }
                    }
                }
            }
        } finally {
            pool.shutdownNow()
        }
    }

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
