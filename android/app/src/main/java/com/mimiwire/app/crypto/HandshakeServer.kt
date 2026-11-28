package com.mimiwire.app.crypto

import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import java.io.DataInputStream
import java.io.EOFException
import java.io.FileOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.io.StringReader
import java.nio.channels.FileChannel
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import java.nio.file.StandardOpenOption
import java.security.KeyFactory
import java.security.KeyPair
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.spec.PKCS8EncodedKeySpec
import java.util.Base64
import java.util.Properties
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException

internal data class DeviceIdentity(val id: String, val keys: KeyPair)

internal interface IdentityStore {
    val identity: DeviceIdentity
    fun isPaired(fingerprint: String): Boolean
    fun pair(fingerprint: String)
    fun forgetPeers()
}

/** Uses the owner's app-private files directory. Writes replace the previous snapshot atomically. */
internal class FileIdentityStore(private val root: Path) : IdentityStore {
    override val identity: DeviceIdentity by lazy {
        val file = root.resolve("identity.properties")
        val base64 = Base64.getDecoder()
        if (Files.exists(file)) {
            val saved = load(file)
            val public = ProtocolCrypto.importPoint(base64.decode(saved.getProperty("public")))
            val private = KeyFactory.getInstance("EC")
                .generatePrivate(PKCS8EncodedKeySpec(base64.decode(saved.getProperty("private"))))
            DeviceIdentity(UUID.fromString(saved.getProperty("id")).toString(), KeyPair(public, private))
        } else {
            val keys = ProtocolCrypto.generateKey()
            val id = UUID.randomUUID().toString()
            val encoder = Base64.getEncoder()
            save(file, Properties().apply {
                setProperty("id", id)
                setProperty("public", encoder.encodeToString(ProtocolCrypto.exportPoint(keys.public)))
                setProperty("private", encoder.encodeToString(keys.private.encoded))
            })
            DeviceIdentity(id, keys)
        }
    }
    private val peerFile = root.resolve("paired.properties")
    private val peers by lazy { load(peerFile) }

    @Synchronized
    override fun isPaired(fingerprint: String) = peers.getProperty(fingerprint) == "1"

    @Synchronized
    override fun pair(fingerprint: String) {
        val next = Properties().apply { putAll(peers); setProperty(fingerprint, "1") }
        save(peerFile, next)
        peers.putAll(next)
    }

    @Synchronized
    override fun forgetPeers() {
        save(peerFile, Properties())
        peers.clear()
    }

    private fun load(path: Path) = Properties().apply {
        if (Files.exists(path)) Files.newInputStream(path).use { load(it) }
    }

    private fun save(path: Path, properties: Properties) {
        Files.createDirectories(root)
        val temporary = Files.createTempFile(root, "pairing-", ".tmp")
        try {
            FileOutputStream(temporary.toFile()).use { out ->
                properties.store(out, null)
                out.flush()
                out.fd.sync()
            }
            Files.move(temporary, path, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
            if (!(System.getProperty("os.name") ?: "").startsWith("Windows", ignoreCase = true)) {
                FileChannel.open(root, StandardOpenOption.READ).use { it.force(true) }
            }
        } finally {
            Files.deleteIfExists(temporary)
        }
    }
}

internal class QrPairing(private val now: () -> Long = System::nanoTime) {
    class Offer(val fingerprint: String, val secret: ByteArray, val deadline: Long) {
        var expiry: ScheduledFuture<*>? = null
        fun retire() {
            expiry?.cancel(false)
            secret.fill(0)
        }
    }

    private val offers = mutableMapOf<String, Offer>()

    fun armJson(rawJson: String): Boolean = armJsonReturningOffer(rawJson) != null

    fun armJsonReturningOffer(rawJson: String): Offer? = try {
        val strings = mutableMapOf<String, String>()
        val seen = mutableSetOf<String>()
        JsonReader(StringReader(rawJson)).use { reader ->
            reader.strictness = Strictness.STRICT
            reader.beginObject()
            while (reader.hasNext()) {
                val name = reader.nextName()
                require(seen.add(name))
                when (name) {
                    "v", "port" -> {
                        require(reader.peek() == JsonToken.NUMBER)
                        strings[name] = reader.nextString()
                    }
                    "id", "pub_fp_sha256_b64", "qr_secret_b64" -> {
                        require(reader.peek() == JsonToken.STRING)
                        strings[name] = reader.nextString()
                    }
                    "ips" -> {
                        reader.beginArray()
                        while (reader.hasNext()) {
                            require(reader.peek() == JsonToken.STRING)
                            reader.nextString()
                        }
                        reader.endArray()
                    }
                    else -> throw IllegalArgumentException("Unknown QR offer field")
                }
            }
            reader.endObject()
            require(reader.peek() == JsonToken.END_DOCUMENT)
        }
        val id = strings.getValue("id")
        require(UUID.fromString(id).toString().equals(id, ignoreCase = true))
        val port = strings.getValue("port").toIntOrNull()
        require(strings["v"] == "2" && port != null && port in 1..65535 && "ips" in seen)
        val fingerprint = strings.getValue("pub_fp_sha256_b64")
        decode32(fingerprint).fill(0)
        arm(fingerprint, decode32(strings.getValue("qr_secret_b64")))
    } catch (_: Exception) {
        null
    }

    private fun decode32(value: String): ByteArray {
        val bytes = Base64.getDecoder().decode(value)
        if (bytes.size != 32 || Base64.getEncoder().encodeToString(bytes) != value) {
            bytes.fill(0)
            throw IllegalArgumentException("Invalid QR Base64")
        }
        return bytes
    }

    @Synchronized
    private fun arm(fingerprint: String, secret: ByteArray): Offer {
        val offer = Offer(fingerprint, secret, now() + TTL_NANOS)
        offers.put(fingerprint, offer)?.retire()
        offer.expiry = expiry.schedule({ expire(offer) }, TTL_NANOS, TimeUnit.NANOSECONDS)
        return offer
    }

    @Synchronized
    fun cancel(offer: Offer) {
        expire(offer)
    }

    @Synchronized
    private fun expire(offer: Offer) {
        if (offers.remove(offer.fingerprint, offer)) offer.retire()
    }

    @Synchronized
    fun match(fingerprint: String, secretCopy: ByteArray): Offer? {
        val offer = offers[fingerprint] ?: return null
        if (offer.deadline - now() <= 0) {
            expire(offer)
            return null
        }
        offer.secret.copyInto(secretCopy)
        return offer
    }

    @Synchronized
    fun consume(offer: Offer, pin: () -> Unit): Boolean {
        if (offers[offer.fingerprint] !== offer) return false
        if (offer.deadline - now() <= 0) {
            expire(offer)
            return false
        }
        pin()
        expire(offer)
        return true
    }

    @Synchronized
    fun clear() {
        offers.values.forEach(Offer::retire)
        offers.clear()
    }

    companion object {
        private val TTL_NANOS = TimeUnit.SECONDS.toNanos(120)
        private val expiry = ScheduledThreadPoolExecutor(1) { work ->
            Thread(work, "mw-qr-expiry").apply { isDaemon = true }
        }.apply { removeOnCancelPolicy = true }
    }
}

internal class SasChallenge(val code: String) {
    private val decision = CompletableFuture<Boolean>()
    fun resolve(accepted: Boolean) { decision.complete(accepted) }
    fun await(timeoutMs: Long) = try {
        decision.get(timeoutMs.coerceAtLeast(0), TimeUnit.MILLISECONDS)
    } catch (_: TimeoutException) {
        false
    }
}

internal enum class TransportMode(val telemetry: String) {
    STREAM_MULTIPLEX("usb_adb"), LAN_SPLIT_UDP("lan_udp")
}

internal data class HandshakeResult(val mode: TransportMode, val keys: SessionKeys)

internal class HandshakeServer(
    private val store: IdentityStore,
    private val qr: QrPairing,
    private val udpPort: Int,
    private val onSas: (SasChallenge?) -> Unit,
    private val random: SecureRandom = SecureRandom(),
    private val authorizeSas: () -> Boolean,
    private val allowedTransport: TransportMode? = null,
) {
    fun run(
        input: InputStream, output: OutputStream,
        waitForFinish: (Int) -> Unit,
        commitPairing: (() -> Boolean) -> Boolean? = { it() },
    ): HandshakeResult? {
        val length = readLength(input)
        val discriminator = ByteArray(2).also { DataInputStream(input).readFully(it) }
        require(discriminator.u8(0) == 1) { "Expected HS_CLIENT_COMMIT" }
        if (discriminator.u8(1) != 2) return status(output, 2, 3)
        require(length == 36) { "Invalid HS_CLIENT_COMMIT length" }
        val client = ByteArray(36).also {
            discriminator.copyInto(it)
            DataInputStream(input).readFully(it, 2, 34)
        }
        val mode = client.u8(2)
        require(mode in 0..2)
        val transport = TransportMode.entries.getOrNull(client.u8(3))
            ?: throw FramingException("Invalid transport mode")
        if (allowedTransport != null && transport != allowedTransport)
            throw FramingException("Transport mode does not match accepted link")
        require(transport == TransportMode.STREAM_MULTIPLEX || udpPort in 1..65535)
        if (mode == 2 && !authorizeSas()) return status(output, 2, 4)

        val identity = store.identity.keys
        val ephemeral = ProtocolCrypto.generateKey()
        val serverNonce = ByteArray(32).also(random::nextBytes)
        val serverEph = ProtocolCrypto.exportPoint(ephemeral.public)
        val serverId = ProtocolCrypto.exportPoint(identity.public)
        val boundPort = if (transport == TransportMode.LAN_SPLIT_UDP) udpPort else 0
        val port = ByteArray(2).apply {
            put16(0, boundPort)
        }
        writeMessage(output, byteArrayOf(2, 0) + serverNonce + serverEph + serverId + port)

        val reveal = readMessage(input, 163)
        require(reveal.u8(0) == 3)
        val clientNonce = reveal.copyOfRange(1, 33)
        val clientEph = reveal.copyOfRange(33, 98)
        val clientId = reveal.copyOfRange(98, 163)
        val peerEphemeral = ProtocolCrypto.importPoint(clientEph)
        val peerIdentity = ProtocolCrypto.importPoint(clientId)
        val commitment = ProtocolCrypto.clientCommit(mode, transport.ordinal, clientNonce, clientEph, clientId)
        if (!MessageDigest.isEqual(commitment, client.copyOfRange(4, 36))) return status(output, 4, 5)

        val fingerprint = ProtocolCrypto.fingerprint(clientId)
        if (mode == 0 && !store.isPaired(fingerprint)) return status(output, 4, 1)
        val qrSecret = ByteArray(if (mode == 1) 32 else 0)
        var challenge: SasChallenge? = null
        try {
            val offer = if (mode == 1) qr.match(fingerprint, qrSecret) ?: return status(output, 4, 2) else null
            val transcript = ProtocolCrypto.transcript(mode, transport.ordinal, boundPort, clientNonce, clientEph,
                clientId, serverNonce, serverEph, serverId, qrSecret)
            val hash = try { ProtocolCrypto.sha256(transcript) } finally { transcript.fill(0) }
            challenge = if (mode == 2) SasChallenge(ProtocolCrypto.sas(hash)) else null
            val timeout = if (challenge == null) 5_000 else 120_000
            val started = System.nanoTime()
            if (challenge != null) onSas(challenge)
            val signature = ProtocolCrypto.sign(identity.private, true, hash)
            writeMessage(output, byteArrayOf(4, 0) + signature)
            waitForFinish(timeout)
            val finish = readMessage(input, 2, 66)
            require(finish.u8(0) == 5)
            val decision = finish.u8(1)
            require(decision in 0..2 && finish.size == if (decision == 0) 66 else 2)
            if (decision != 0) return null
            if (!ProtocolCrypto.verify(peerIdentity, false, hash, finish.copyOfRange(2, 66)))
                return status(output, 6, 1)
            if (challenge != null && !challenge.await(timeout - TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - started)))
                return status(output, 6, 2)
            val secret = ProtocolCrypto.sharedSecret(ephemeral.private, peerEphemeral)
            val keys = try {
                ProtocolCrypto.derive(secret, hash)
            } finally {
                secret.fill(0)
            }
            var handedOff = false
            try {
                val committed = commitPairing {
                    when {
                        offer != null -> qr.consume(offer) { store.pair(fingerprint) }
                        mode == 2 -> { store.pair(fingerprint); true }
                        else -> store.isPaired(fingerprint)
                    }
                } ?: return null
                if (!committed) return if (offer != null) status(output, 6, 3) else null
                writeMessage(output, byteArrayOf(6, 0))
                handedOff = true
                return HandshakeResult(transport, keys)
            } finally {
                if (!handedOff) keys.zeroize()
            }
        } finally {
            qrSecret.fill(0)
            if (challenge != null) onSas(null)
        }
    }

    companion object {
        fun busy(output: OutputStream) { status(output, 2, 4) }
        private fun status(output: OutputStream, type: Int, value: Int): Nothing? {
            writeMessage(output, byteArrayOf(type.toByte(), value.toByte()))
            return null
        }

        private fun readLength(input: InputStream): Int {
            val low = input.read()
            val high = input.read()
            if (low < 0 || high < 0) throw EOFException("Incomplete handshake prefix")
            val length = low or (high shl 8)
            if (length !in 2..230) throw FramingException("Invalid handshake length")
            return length
        }

        fun readMessage(input: InputStream, vararg allowedLengths: Int): ByteArray {
            val length = readLength(input)
            if (allowedLengths.isNotEmpty() && length !in allowedLengths) throw FramingException("Invalid flight length")
            return ByteArray(length).also { DataInputStream(input).readFully(it) }
        }

        fun writeMessage(output: OutputStream, body: ByteArray) {
            val framed = ByteArray(2 + body.size)
            framed.put16(0, body.size)
            body.copyInto(framed, 2)
            output.write(framed)
            output.flush()
        }
    }
}
