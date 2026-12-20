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
internal data class PeerRecord(val fingerprint: String, val displayName: String?, val lastConnectedEpochMs: Long)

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
    override fun isPaired(fingerprint: String) = peers.containsKey(fingerprint)

    @Synchronized
    override fun pair(fingerprint: String) {
        if (isPaired(fingerprint)) return
        val next = Properties().apply { putAll(peers); setProperty(fingerprint, "1") }
        save(peerFile, next)
        peers.putAll(next)
    }

    @Synchronized
    fun pairedPeers(): List<PeerRecord> = peers.stringPropertyNames().map { fingerprint ->
        val parts = peers.getProperty(fingerprint).split(',', limit = 2)
        val time = if (parts.size == 2) parts[0].toLongOrNull() ?: 0L else 0L
        val name = parts.getOrNull(1)?.takeIf(String::isNotEmpty)?.let {
            runCatching { String(Base64.getDecoder().decode(it), Charsets.UTF_8) }.getOrNull()
        }
        PeerRecord(fingerprint, name, time)
    }.sortedWith(compareByDescending<PeerRecord> { it.lastConnectedEpochMs }.thenBy { it.fingerprint })

    @Synchronized
    fun recordConnection(fingerprint: String, displayName: String?, epochMs: Long) {
        if (!isPaired(fingerprint)) return
        val name = displayName?.trim()?.take(100)?.takeIf(String::isNotEmpty)
        val encoded = name?.let { Base64.getEncoder().encodeToString(it.toByteArray(Charsets.UTF_8)) }.orEmpty()
        val next = Properties().apply { putAll(peers); setProperty(fingerprint, "$epochMs,$encoded") }
        save(peerFile, next)
        peers.putAll(next)
    }

    @Synchronized
    fun revokePeer(fingerprint: String): Boolean {
        if (!isPaired(fingerprint)) return false
        val next = Properties().apply { putAll(peers); remove(fingerprint) }
        save(peerFile, next)
        peers.remove(fingerprint)
        return true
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

internal class QrPairing(
    private val elapsedMs: () -> Long = { TimeUnit.NANOSECONDS.toMillis(System.nanoTime()) },
    private val onDeadlineChanged: (Long?) -> Unit = {},
) {
    class Offer(val fingerprint: String, val secret: ByteArray, val expiresAtElapsedMs: Long) {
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
                            require(isIpLiteral(reader.nextString()))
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
        val offer = Offer(fingerprint, secret, elapsedMs() + TTL_MS)
        offers.put(fingerprint, offer)?.retire()
        offer.expiry = expiry.schedule({ expire(offer) }, TTL_MS, TimeUnit.MILLISECONDS)
        publishDeadline()
        return offer
    }

    @Synchronized
    fun cancel(offer: Offer) {
        expire(offer)
    }

    @Synchronized
    fun cancelFingerprint(fingerprint: String) { offers[fingerprint]?.let(::expire) }

    @Synchronized
    private fun expire(offer: Offer) {
        if (offers.remove(offer.fingerprint, offer)) {
            offer.retire()
            publishDeadline()
        }
    }

    @Synchronized
    fun match(fingerprint: String, secretCopy: ByteArray): Offer? {
        val offer = offers[fingerprint] ?: return null
        if (elapsedMs() >= offer.expiresAtElapsedMs) {
            expire(offer)
            return null
        }
        offer.secret.copyInto(secretCopy)
        return offer
    }

    @Synchronized
    fun consume(offer: Offer, pin: () -> Unit): Boolean {
        if (offers[offer.fingerprint] !== offer) return false
        if (elapsedMs() >= offer.expiresAtElapsedMs) {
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
        publishDeadline()
    }

    private fun publishDeadline() = onDeadlineChanged(
        offers.values.maxOfOrNull(Offer::expiresAtElapsedMs)?.takeIf { it > elapsedMs() },
    )

    companion object {
        private const val TTL_MS = 120_000L
        private val expiry = ScheduledThreadPoolExecutor(1) { work ->
            Thread(work, "mw-qr-expiry").apply { isDaemon = true }
        }.apply { removeOnCancelPolicy = true }
    }
}

private fun isIpv4Literal(value: String): Boolean {
    val parts = value.split('.')
    return parts.size == 4 && parts.all { part ->
        part.length in 1..3 && (part.length == 1 || part[0] != '0') &&
            part.all { it in '0'..'9' } && part.toInt() <= 255
    }
}

private fun isIpLiteral(value: String): Boolean {
    if (':' !in value) return isIpv4Literal(value)
    // A Windows IPv6 literal can include a numeric scope ID.
    val address = value.substringBefore('%')
    if (address != value) {
        val scope = value.substringAfter('%')
        if (scope.isEmpty() || scope.any { it !in '0'..'9' } || scope.toUIntOrNull() == null) return false
    }
    val halves = address.split("::", limit = 3)
    if (halves.size > 2) return false
    val left = if (halves[0].isEmpty()) emptyList() else halves[0].split(':')
    val right = halves.getOrNull(1)?.takeIf(String::isNotEmpty)?.split(':').orEmpty()
    val groups = left + right
    var count = 0
    for ((index, group) in groups.withIndex()) {
        if ('.' in group) {
            if (index != groups.lastIndex || !address.endsWith(group) || !isIpv4Literal(group)) return false
            count += 2
        } else {
            if (group.length !in 1..4 || group.any { it !in '0'..'9' && it !in 'a'..'f' && it !in 'A'..'F' }) return false
            count++
        }
    }
    return if (halves.size == 2) count < 8 else count == 8
}

internal class SasChallenge(
    val code: String,
    private val elapsedMs: () -> Long,
    val expiresAtElapsedMs: Long = elapsedMs() + 120_000L,
) {
    private enum class ClientFinish { WAITING, VERIFIED, ABORTED }

    val attemptId: String = UUID.randomUUID().toString()
    private val decision = CompletableFuture<Boolean>()
    @Volatile private var clientFinish = ClientFinish.WAITING
    val awaitingLocalDecision: Boolean get() = clientFinish == ClientFinish.VERIFIED
    val locallyConfirmed: Boolean get() = decision.getNow(false)
    fun resolve(accepted: Boolean) { decision.complete(accepted && elapsedMs() < expiresAtElapsedMs) }

    @Synchronized fun markClientFinishVerified(): Boolean {
        if (clientFinish == ClientFinish.ABORTED) return false
        clientFinish = ClientFinish.VERIFIED
        return true
    }

    @Synchronized fun rejectAndShouldClose(): Boolean {
        if (clientFinish != ClientFinish.VERIFIED) clientFinish = ClientFinish.ABORTED
        resolve(false)
        return clientFinish == ClientFinish.ABORTED
    }

    fun await(timeoutMs: Long) = try {
        val remaining = minOf(timeoutMs, expiresAtElapsedMs - elapsedMs())
        remaining > 0 && decision.get(remaining, TimeUnit.MILLISECONDS) && elapsedMs() < expiresAtElapsedMs
    } catch (_: TimeoutException) {
        false
    }
}

internal enum class TransportMode(val telemetry: String) {
    STREAM_MULTIPLEX("usb_adb"), LAN_SPLIT_UDP("lan_udp")
}

internal data class HandshakeResult(val mode: TransportMode, val keys: SessionKeys, val fingerprint: String)

internal class HandshakeServer(
    private val store: IdentityStore,
    private val qr: QrPairing,
    private val udpPort: Int,
    private val onSas: (SasChallenge?) -> Unit,
    private val random: SecureRandom = SecureRandom(),
    private val authorizeSas: () -> Boolean,
    private val allowedTransport: TransportMode? = null,
    private val canUseTransport: (TransportMode) -> Boolean = { true },
    private val elapsedMs: () -> Long = { TimeUnit.NANOSECONDS.toMillis(System.nanoTime()) },
) {
    fun run(
        input: InputStream, output: OutputStream,
        waitForFinish: (Int) -> Unit,
        writeVerifiedFinish: (String?, () -> Unit) -> Boolean = { _, write -> write(); true },
        commitPairing: (TransportMode, () -> Boolean) -> Boolean? = { _, commit -> commit() },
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
        if (!canUseTransport(transport) || (mode == 2 && !authorizeSas())) return status(output, 2, 4)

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
            challenge = if (mode == 2) SasChallenge(ProtocolCrypto.sas(hash), elapsedMs) else null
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
            if (challenge != null) {
                if (!challenge.markClientFinishVerified()) return null
                if (!challenge.await(timeout - TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - started))) {
                    writeVerifiedFinish(challenge.attemptId) { writeMessage(output, byteArrayOf(6, 2)) }
                    return null
                }
            }
            val secret = ProtocolCrypto.sharedSecret(ephemeral.private, peerEphemeral)
            val keys = try {
                ProtocolCrypto.derive(secret, hash)
            } finally {
                secret.fill(0)
            }
            var handedOff = false
            try {
                val committed = commitPairing(transport) {
                    when {
                        offer != null -> qr.consume(offer) { store.pair(fingerprint) }
                        mode == 2 -> { store.pair(fingerprint); true }
                        else -> store.isPaired(fingerprint)
                    }
                } ?: return null
                if (!committed) {
                    if (offer != null) writeVerifiedFinish(null) { writeMessage(output, byteArrayOf(6, 3)) }
                    return null
                }
                if (!writeVerifiedFinish(challenge?.attemptId) { writeMessage(output, byteArrayOf(6, 0)) }) return null
                handedOff = true
                return HandshakeResult(transport, keys, fingerprint)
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
