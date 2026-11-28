package com.mimiwire.app.crypto

import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import java.io.IOException
import java.io.StringReader
import java.math.BigInteger
import java.nio.ByteBuffer
import java.security.AlgorithmParameters
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.PrivateKey
import java.security.PublicKey
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECFieldFp
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECParameterSpec
import java.security.spec.ECPoint
import java.security.spec.ECPublicKeySpec
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

internal data class DirectionKeys(val key: ByteArray, val salt: ByteArray) {
    fun zeroize() {
        key.fill(0)
        salt.fill(0)
    }
}
internal data class SessionKeys(val pcToPhone: DirectionKeys, val phoneToPc: DirectionKeys) {
    fun forDirection(direction: Int) = if (direction == 0) pcToPhone else phoneToPc
    fun zeroize() {
        pcToPhone.zeroize()
        phoneToPc.zeroize()
    }
}

internal object ProtocolCrypto {
    private val curveName = ECGenParameterSpec("secp256r1")
    val curve: ECParameterSpec by lazy {
        AlgorithmParameters.getInstance("EC").apply { init(curveName) }
            .getParameterSpec(ECParameterSpec::class.java)
    }

    fun generateKey(): KeyPair = KeyPairGenerator.getInstance("EC").apply { initialize(curveName) }.generateKeyPair()

    fun exportPoint(key: PublicKey): ByteArray {
        val point = (key as ECPublicKey).w
        return byteArrayOf(4) + fixed32(point.affineX) + fixed32(point.affineY)
    }

    fun importPoint(bytes: ByteArray): PublicKey {
        require(bytes.size == 65 && bytes[0] == 4.toByte()) { "Expected an uncompressed P-256 point" }
        val x = BigInteger(1, bytes.copyOfRange(1, 33))
        val y = BigInteger(1, bytes.copyOfRange(33, 65))
        val p = (curve.curve.field as ECFieldFp).p
        require(x < p && y < p && y.pow(2).mod(p) ==
            (x.pow(3) + curve.curve.a * x + curve.curve.b).mod(p)) { "Point is outside P-256" }
        return KeyFactory.getInstance("EC").generatePublic(ECPublicKeySpec(ECPoint(x, y), curve))
    }

    fun sharedSecret(privateKey: PrivateKey, peer: PublicKey): ByteArray {
        val secret = KeyAgreement.getInstance("ECDH").run {
            init(privateKey)
            doPhase(peer, true)
            generateSecret()
        }
        if (secret.size == 32) return secret
        return try {
            require(secret.size in 1..31)
            ByteArray(32).also { secret.copyInto(it, 32 - secret.size) }
        } finally {
            secret.fill(0)
        }
    }

    fun clientCommit(mode: Int, transport: Int, clientNonce: ByteArray, clientEph: ByteArray, clientId: ByteArray): ByteArray {
        require(mode in 0..2 && transport in 0..1)
        require(clientNonce.size == 32 && clientEph.size == 65 && clientId.size == 65)
        return sha256(ascii("MimiWire-v2-ClientCommit") + byteArrayOf(2, mode.toByte(), transport.toByte()) +
            clientNonce + clientEph + clientId)
    }

    fun transcript(
        mode: Int, transport: Int, serverUdpPort: Int,
        clientNonce: ByteArray, clientEphemeral: ByteArray, clientIdentity: ByteArray,
        serverNonce: ByteArray, serverEphemeral: ByteArray, serverIdentity: ByteArray,
        qrSecret: ByteArray,
    ): ByteArray {
        require(mode in 0..2 && qrSecret.size == if (mode == 1) 32 else 0)
        require(transport in 0..1 && serverUdpPort in 0..65535 && (transport == 0) == (serverUdpPort == 0))
        require(clientNonce.size == 32 && serverNonce.size == 32)
        require(clientEphemeral.size == 65 && clientIdentity.size == 65 &&
            serverEphemeral.size == 65 && serverIdentity.size == 65)
        val prefix = byteArrayOf(2, mode.toByte(), transport.toByte(), 0, 0).apply { put16(3, serverUdpPort) }
        return (ascii("MimiWire-v2-Handshake") + prefix +
            clientNonce + clientEphemeral + clientIdentity +
            serverNonce + serverEphemeral + serverIdentity).let {
            if (qrSecret.isEmpty()) it else it.copyOf(it.size + qrSecret.size).also { dst -> qrSecret.copyInto(dst, it.size) }
        }
    }

    fun sha256(bytes: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(bytes)
    fun fingerprint(point: ByteArray): String = Base64.getEncoder().encodeToString(sha256(point))

    fun sign(key: PrivateKey, server: Boolean, hash: ByteArray): ByteArray =
        derToP1363(Signature.getInstance("SHA256withECDSA").run {
            initSign(key)
            update(signatureMessage(server, hash))
            sign()
        })

    fun verify(key: PublicKey, server: Boolean, hash: ByteArray, raw: ByteArray): Boolean =
        runCatching {
            Signature.getInstance("SHA256withECDSA").run {
                initVerify(key)
                update(signatureMessage(server, hash))
                verify(p1363ToDer(raw))
            }
        }.getOrDefault(false)

    private fun signatureMessage(server: Boolean, hash: ByteArray): ByteArray =
        ascii(if (server) "MimiWire-v2-ServerSig" else "MimiWire-v2-ClientSig") + hash

    fun derToP1363(der: ByteArray): ByteArray {
        require(der.size in 8..72 && der.u8(0) == 0x30 && der.u8(1) == der.size - 2)
        val raw = ByteArray(64)
        var position = 2
        for (offset in intArrayOf(0, 32)) {
            require(position + 2 <= der.size && der.u8(position++) == 2)
            val size = der.u8(position++)
            require(size in 1..33 && position + size <= der.size)
            val first = der.u8(position)
            require(first < 128 && (size == 1 || first != 0 || der.u8(position + 1) >= 128))
            val padding = if (first == 0 && size > 1) 1 else 0
            val significant = size - padding
            require(significant <= 32)
            der.copyInto(raw, offset + 32 - significant, position + padding, position + size)
            position += size
        }
        require(position == der.size)
        return raw
    }

    fun p1363ToDer(raw: ByteArray): ByteArray {
        require(raw.size == 64)
        val r = BigInteger(1, raw.copyOfRange(0, 32)).toByteArray()
        val s = BigInteger(1, raw.copyOfRange(32, 64)).toByteArray()
        return byteArrayOf(0x30, (r.size + s.size + 4).toByte(), 2, r.size.toByte()) + r +
            byteArrayOf(2, s.size.toByte()) + s
    }

    fun derive(secret: ByteArray, hash: ByteArray): SessionKeys {
        require(secret.size == 32 && hash.size == 32)
        val mac = Mac.getInstance("HmacSHA256")
        var prk: ByteArray? = null
        val okm = ByteArray(72)
        var previous = ByteArray(0)
        try {
            mac.init(SecretKeySpec(hash, "HmacSHA256"))
            prk = mac.doFinal(secret)
            mac.init(SecretKeySpec(prk, "HmacSHA256"))
            val info = ascii("MimiWire-v2-Keys")
            for (i in 0..2) {
                mac.update(previous)
                mac.update(info)
                val next = mac.doFinal(byteArrayOf((i + 1).toByte()))
                previous.fill(0)
                previous = next
                previous.copyInto(okm, i * 32, 0, minOf(32, okm.size - i * 32))
            }
            return SessionKeys(
                DirectionKeys(okm.copyOfRange(0, 32), okm.copyOfRange(32, 36)),
                DirectionKeys(okm.copyOfRange(36, 68), okm.copyOfRange(68, 72)),
            )
        } finally {
            prk?.fill(0)
            previous.fill(0)
            okm.fill(0)
        }
    }

    fun sasDigest(hash: ByteArray) = sha256(hash + ascii("MimiWire-v2-SAS"))

    fun sas(hash: ByteArray): String {
        val decimal = (ByteBuffer.wrap(sasDigest(hash)).int and Int.MAX_VALUE) % 1_000_000
        return decimal.toString().padStart(6, '0')
    }

    fun nonce(salt: ByteArray, direction: Int, stream: Int, epoch: Int, wrap: Int, sequence: Int): ByteArray =
        ByteArray(12).apply {
            salt.copyInto(this, endIndex = 4)
            this[4] = ((direction shl 7) or (stream and 15)).toByte()
            this[5] = epoch.toByte()
            put16(6, wrap)
            put32(8, sequence)
        }

    fun seal(
        keys: DirectionKeys, direction: Int, wrap: Int, header: ByteArray, payload: ByteArray,
        prefixed: Boolean = false,
    ): ByteArray {
        val length = header.le16(12)
        val prefix = if (prefixed) 2 else 0
        val frame = ByteArray(prefix + 32 + length)
        if (prefixed) frame.put16(0, 32 + length)
        header.copyInto(frame, prefix, 0, 16)
        cipher(Cipher.ENCRYPT_MODE, keys, direction, wrap, header)
            .doFinal(payload, 0, length, frame, prefix + 16)
        return frame
    }

    fun open(keys: DirectionKeys, direction: Int, wrap: Int, wire: ByteArray): ByteArray =
        cipher(Cipher.DECRYPT_MODE, keys, direction, wrap, wire).doFinal(wire, 16, wire.size - 16)

    private fun cipher(mode: Int, keys: DirectionKeys, direction: Int, wrap: Int, header: ByteArray): Cipher =
        Cipher.getInstance("AES/GCM/NoPadding").apply {
            val iv = nonce(keys.salt, direction, header.u8(2), header.u8(3), wrap, header.le32(4))
            init(mode, SecretKeySpec(keys.key, "AES"), GCMParameterSpec(128, iv))
            updateAAD(header, 0, 16)
        }

    private fun fixed32(value: BigInteger): ByteArray {
        val bytes = value.toByteArray()
        val start = if (bytes.size == 33 && bytes[0] == 0.toByte()) 1 else 0
        val size = bytes.size - start
        require(value.signum() >= 0 && size <= 32)
        return ByteArray(32).also { bytes.copyInto(it, 32 - size, start) }
    }

    private fun ascii(value: String) = value.toByteArray(Charsets.US_ASCII)
}

internal enum class LinkFraming(val maxPayload: Int) { UDP(1200), STREAM(4096) }

internal data class WireHeader(
    val type: Int, val flags: Int, val stream: Int, val epoch: Int, val sequence: Int,
    val timestamp: Int, val payloadLength: Int, val aux: Int,
) {
    fun bytes() = ByteArray(16).apply {
        this[0] = type.toByte()
        this[1] = flags.toByte()
        this[2] = stream.toByte()
        this[3] = epoch.toByte()
        put32(4, sequence)
        put32(8, timestamp)
        put16(12, payloadLength)
        put16(14, aux)
    }

    companion object {
        const val JSON = 0x10
        const val OPUS = 0x11
        const val PCM = 0x12
        const val PING = 0x13
        const val PONG = 0x14
        const val FLAG_HAS_RED = 0x01
        const val FLAG_CFG_EPOCH_SYNC = 0x02
        const val FLAG_SILENCE = 0x04
        const val FLAG_EOS = 0x08

        fun read(bytes: ByteArray) = WireHeader(
            bytes.u8(0), bytes.u8(1), bytes.u8(2), bytes.u8(3), bytes.le32(4),
            bytes.le32(8), bytes.le16(12), bytes.le16(14),
        )
    }
}

internal fun wireSizeMatches(frame: ByteArray, size: Int, link: LinkFraming): Boolean =
    size in 32..(32 + link.maxPayload) && size == 32 + frame.le16(12)

internal fun validatePayload(h: WireHeader, payload: ByteArray, link: LinkFraming, direction: Int): String? {
    if (h.type !in WireHeader.JSON..WireHeader.PONG) return "ver_type"
    if (h.payloadLength > link.maxPayload) return "link_limit"
    if (h.payloadLength != payload.size) return "payload_size"
    val red = h.flags and 1 != 0
    if (h.flags and 0xf0 != 0 || (red && h.type != WireHeader.OPUS)) return "flags"
    when (h.type) {
        WireHeader.JSON, WireHeader.PING, WireHeader.PONG -> {
            if (h.flags != 0 || h.stream != 0 || h.epoch != 0 || h.timestamp != 0 || h.aux != 0)
                return "control_fields"
            return when (h.type) {
                WireHeader.JSON -> if (isControlJson(payload)) null else "control_json"
                WireHeader.PING -> if (payload.size == 8) null else "keepalive_size"
                else -> if (payload.size == 16) null else "keepalive_size"
            }
        }
    }
    if (h.stream !in 1..4 || direction != h.stream % 2) return "stream_id"
    if (h.type == WireHeader.PCM) {
        if (h.aux == 0 || h.aux * 4 != payload.size) return "pcm_size"
        return if (link == LinkFraming.UDP && h.aux > 240) "pcm_chunk" else null
    }
    if (payload.isEmpty()) return "empty_opus"
    if (!red) return if (h.aux == 0) null else "opus_aux"
    if (h.aux !in 1 until payload.size) return "red_primary"
    val count = payload.u8(h.aux)
    if (count !in 1..2) return "red_count"
    var position = h.aux + 1
    repeat(count) {
        if (position + 2 > payload.size) return "red_length"
        val length = payload.le16(position)
        position += 2
        if (length == 0 || position + length > payload.size) return "red_length"
        position += length
    }
    return if (position == payload.size) null else "red_trailing"
}

private fun isControlJson(payload: ByteArray): Boolean = runCatching {
    val json = Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(payload)).toString()
    JsonReader(StringReader(json)).use { reader ->
        reader.strictness = Strictness.STRICT
        reader.beginObject()
        var version = false
        var operation = false
        val fields = mutableSetOf<String>()
        while (reader.hasNext()) {
            val field = reader.nextName()
            if (!fields.add(field)) return false
            when (field) {
                "v" -> {
                    if (version || reader.peek() != JsonToken.NUMBER || reader.nextString() != "1") return false
                    version = true
                }
                "op" -> {
                    if (operation || reader.peek() != JsonToken.STRING) return false
                    reader.nextString()
                    operation = true
                }
                else -> reader.skipValue()
            }
        }
        reader.endObject()
        version && operation && reader.peek() == JsonToken.END_DOCUMENT
    }
}.getOrDefault(false)

internal const val LAST_SEQUENCE = 0xffff_ffff_ffffL

internal class ReplayWindow(private var high: Long = -1, private var bitmap: Long = 0) {
    data class Probe(val number: Long, val rejection: String? = null)

    fun probe(sequence: Int): Probe {
        // Int subtraction wraps modulo 2^32 and selects the signed nearest distance.
        if (high < 0) return Probe(sequence.toLong() and 0xffff_ffffL)
        val delta = sequence - high.toInt()
        val candidate = high + delta
        return when {
            delta == Int.MIN_VALUE || candidate !in 0..LAST_SEQUENCE -> Probe(candidate, "ambiguous_or_exhausted")
            delta <= -64 -> Probe(candidate, "old")
            delta <= 0 && bitmap and (1L shl -delta) != 0L -> Probe(candidate, "duplicate")
            else -> Probe(candidate)
        }
    }

    fun accept(number: Long) {
        if (number > high) {
            val distance = number - high
            bitmap = if (high < 0 || distance >= 64) 0 else bitmap shl distance.toInt()
            high = number
        }
        bitmap = bitmap or (1L shl (high - number).toInt())
    }
}

internal class FramingException(message: String) : IOException(message)

/** Retains only the current prefix/body, even if a socket read carries several frames. */
internal class StreamFrameReader {
    private var low = -1
    private var frame: ByteArray? = null
    private var position = 0

    fun feed(chunk: ByteArray, size: Int = chunk.size, emit: (ByteArray) -> Unit) {
        var offset = 0
        while (offset < size) {
            val body = frame
            if (body == null) {
                if (low < 0) {
                    low = chunk.u8(offset++)
                } else {
                    val length = low or (chunk.u8(offset++) shl 8)
                    if (length !in 32..4128) throw FramingException("bad_prefix")
                    frame = ByteArray(length)
                    low = -1
                }
            } else {
                val boundary = if (position < 16) 16 else body.size
                val copy = minOf(size - offset, boundary - position)
                chunk.copyInto(body, position, offset, offset + copy)
                position += copy
                offset += copy
                if (position == 16 && !wireSizeMatches(body, body.size, LinkFraming.STREAM))
                    throw FramingException("length_mismatch")
                if (position == body.size) {
                    frame = null
                    position = 0
                    emit(body)
                }
            }
        }
    }

    fun end() {
        if (low >= 0 || frame != null) throw FramingException("truncated")
    }
}

internal fun ByteArray.u8(at: Int) = this[at].toInt() and 255
internal fun ByteArray.le16(at: Int) = u8(at) or (u8(at + 1) shl 8)
internal fun ByteArray.le32(at: Int) = le16(at) or (le16(at + 2) shl 16)
internal fun ByteArray.le64(at: Int) = (le32(at).toLong() and 0xffff_ffffL) or (le32(at + 4).toLong() shl 32)
internal fun ByteArray.put16(at: Int, value: Int) {
    this[at] = value.toByte()
    this[at + 1] = (value ushr 8).toByte()
}
internal fun ByteArray.put32(at: Int, value: Int) {
    put16(at, value)
    put16(at + 2, value ushr 16)
}
internal fun ByteArray.put64(at: Int, value: Long) {
    put32(at, value.toInt())
    put32(at + 4, (value ushr 32).toInt())
}
