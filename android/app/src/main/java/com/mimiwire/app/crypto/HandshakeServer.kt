package com.mimiwire.app.crypto

import java.io.DataInputStream
import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import java.security.KeyFactory
import java.security.KeyPair
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.spec.PKCS8EncodedKeySpec
import java.util.Base64
import java.util.Properties
import java.util.UUID
import java.util.concurrent.CompletableFuture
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
            Files.newOutputStream(temporary).use { properties.store(it, null) }
            Files.move(temporary, path, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
        } finally {
            Files.deleteIfExists(temporary)
        }
    }
}

internal class QrPairing(private val now: () -> Long = System::nanoTime) {
    data class Offer(val fingerprint: ByteArray, val token: ByteArray, val deadline: Long)
    private var current: Offer? = null

    @Synchronized
    fun arm(fingerprint: String, token: String) {
        val decoder = Base64.getDecoder()
        val fp = decoder.decode(fingerprint)
        val bytes = decoder.decode(token)
        require(fp.size == 32 && bytes.size == 16)
        require(Base64.getEncoder().encodeToString(fp) == fingerprint &&
            Base64.getEncoder().encodeToString(bytes) == token)
        current = Offer(fp, bytes, now() + TimeUnit.MINUTES.toNanos(2))
    }

    @Synchronized
    fun match(point: ByteArray, token: ByteArray): Offer? = current?.takeIf {
        it.deadline - now() > 0 && MessageDigest.isEqual(it.token, token) &&
            MessageDigest.isEqual(it.fingerprint, ProtocolCrypto.sha256(point))
    }

    @Synchronized
    fun consume(offer: Offer): Boolean {
        if (current !== offer || offer.deadline - now() <= 0) return false
        current = null
        return true
    }

    @Synchronized
    fun clear() { current = null }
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
) {
    fun run(
        input: InputStream, output: OutputStream,
        waitForFinish: (Int) -> Unit,
        commitPairing: (String?) -> Boolean = { fingerprint ->
            if (fingerprint != null) store.pair(fingerprint)
            true
        },
    ): HandshakeResult? {
        val client = readMessage(input)
        require(client.size >= 4 && client.u8(0) == 1) { "Expected HS_CLIENT_HELLO" }
        if (client.u8(1) != 1) return errorHello(output, 3)
        val mode = client.u8(2)
        require(mode in 0..2 && client.size == if (mode == 1) 182 else 166)
        val transport = TransportMode.entries.getOrNull(client.u8(3)) ?: return errorHello(output, 3)
        val clientNonce = client.copyOfRange(4, 36)
        val clientEph = client.copyOfRange(36, 101)
        val clientId = client.copyOfRange(101, 166)
        val token = client.copyOfRange(166, client.size)
        val peerEphemeral = ProtocolCrypto.importPoint(clientEph)
        val peerIdentity = ProtocolCrypto.importPoint(clientId)
        val fingerprint = ProtocolCrypto.fingerprint(clientId)
        if (mode == 0 && !store.isPaired(fingerprint)) return errorHello(output, 1)
        val offer = if (mode == 1) qr.match(clientId, token) ?: return errorHello(output, 2) else null

        val identity = store.identity.keys
        val ephemeral = ProtocolCrypto.generateKey()
        val serverNonce = ByteArray(32).also(random::nextBytes)
        val serverEph = ProtocolCrypto.exportPoint(ephemeral.public)
        val serverId = ProtocolCrypto.exportPoint(identity.public)
        val hash = ProtocolCrypto.sha256(ProtocolCrypto.transcript(
            mode, clientNonce, clientEph, clientId, serverNonce, serverEph, serverId, token,
        ))
        val signature = ProtocolCrypto.sign(identity.private, true, hash)
        val port = ByteArray(2).apply {
            if (transport == TransportMode.LAN_SPLIT_UDP) put16(0, udpPort)
        }
        writeMessage(output, byteArrayOf(2, 0) + serverNonce + serverEph + serverId + signature + port)

        val challenge = if (mode == 2) SasChallenge(ProtocolCrypto.sas(hash)) else null
        val timeout = if (challenge == null) 5_000 else 120_000
        val started = System.nanoTime()
        try {
            if (challenge != null) onSas(challenge)
            waitForFinish(timeout)
            val finish = readMessage(input)
            require(finish.size >= 2 && finish.u8(0) == 3)
            val decision = finish.u8(1)
            require(decision in 0..2 && finish.size == if (decision == 0) 66 else 2)
            if (decision != 0) return reject(output, if (decision == 1) 2 else 1)
            if (!ProtocolCrypto.verify(peerIdentity, false, hash, finish.copyOfRange(2, 66)))
                return reject(output, 1)
            if (challenge != null && !challenge.await(timeout - TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - started)))
                return reject(output, 2)
            val secret = ProtocolCrypto.sharedSecret(ephemeral.private, peerEphemeral)
            val keys = try {
                ProtocolCrypto.derive(secret, hash)
            } finally {
                secret.fill(0)
            }
            var handedOff = false
            try {
                if (offer != null && !qr.consume(offer)) return reject(output, 1)
                if (!commitPairing(fingerprint.takeIf { mode != 0 })) return null
                writeMessage(output, byteArrayOf(4, 0))
                handedOff = true
                return HandshakeResult(transport, keys)
            } finally {
                if (!handedOff) keys.zeroize()
            }
        } finally {
            if (challenge != null) onSas(null)
        }
    }

    companion object {
        fun busy(output: OutputStream) { errorHello(output, 4) }
        private fun errorHello(output: OutputStream, status: Int): Nothing? {
            writeMessage(output, byteArrayOf(2, status.toByte()))
            return null
        }

        private fun reject(output: OutputStream, decision: Int): Nothing? {
            writeMessage(output, byteArrayOf(4, decision.toByte()))
            return null
        }

        fun readMessage(input: InputStream): ByteArray {
            val low = input.read()
            val high = input.read()
            if (low < 0 || high < 0) throw EOFException("Incomplete handshake prefix")
            val length = low or (high shl 8)
            if (length !in 2..230) throw FramingException("Invalid handshake length")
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
