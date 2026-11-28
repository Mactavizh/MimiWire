"""Verify the frozen MimiWire handshake v2 / framing v1 fixtures. Requires Python 3.9+, cryptography and libopus.
Set MW_OPUS_LIBRARY to a shared-library path if libopus is outside the loader path.
Run: python tests/golden/verify_vectors.py
"""
import base64
import ctypes as C
import ctypes.util
import hashlib
import hmac
import json
import math
import os
from pathlib import Path
import struct
import sys

from cryptography.exceptions import InvalidSignature, InvalidTag
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec, utils
from cryptography.hazmat.primitives.ciphers.aead import AESGCM


HEX = bytes.fromhex
HEADER = struct.Struct("<BBBBIIHH")
FIELDS = "ver_type flags stream_id cfg_epoch seq ts_samples payload_len aux".split()


def check(condition, message):
    if not condition:
        raise ValueError(message)


def sha(data):
    return hashlib.sha256(data).digest()


def hkdf(secret, salt):
    prk = hmac.digest(salt, secret, "sha256")
    output = bytearray()
    block = b""
    for counter in range(1, 4):
        block = hmac.digest(prk, block + b"MimiWire-v2-Keys" + bytes([counter]), "sha256")
        output.extend(block)
    return bytes(output[:72])


def commit(params, opening):
    return sha(b"MimiWire-v2-ClientCommit" + params + opening)


def framed(body):
    return struct.pack("<H", len(body)) + body


def valid_signature(key, signature, label, digest):
    r = int.from_bytes(signature[:32], "big")
    s = int.from_bytes(signature[32:], "big")
    try:
        key.verify(utils.encode_dss_signature(r, s), label + digest, ec.ECDSA(hashes.SHA256()))
    except InvalidSignature:
        return False
    return True


def verify_handshake(hs):
    check(hs["protocol_version"] == 2, "handshake version")
    public = {}
    for name in ("client_eph", "client_id", "server_eph", "server_id"):
        point = HEX(hs[name + "_pub_hex"])
        check(len(point) == 65 and point[0] == 4, name)
        public[name] = ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), point)

    secrets = []
    for side, peer in (("client", "server"), ("server", "client")):
        private = ec.derive_private_key(int(hs[side + "_eph_private_hex"], 16), ec.SECP256R1())
        encoded = private.public_key().public_bytes(
            serialization.Encoding.X962, serialization.PublicFormat.UncompressedPoint)
        check(encoded.hex() == hs[side + "_eph_pub_hex"], side + " ephemeral public key")
        secrets.append(private.exchange(ec.ECDH(), public[peer + "_eph"]))
    check(secrets[0] == secrets[1] == HEX(hs["ecdh_shared_secret_hex"]), "raw ECDH")
    check(len(secrets[0]) == 32, "ECDH width")
    fp = base64.b64encode(sha(HEX(hs["client_id_pub_hex"]))).decode("ascii")
    check(fp == hs["qr_fingerprint_b64"], "QR identity fingerprint")
    keys = {}
    check([m["pairing_mode"] for m in hs["modes"]] == [0, 1, 2], "pairing modes")
    for m in hs["modes"]:
        mode = m["pairing_mode"]
        transport, port = m["transport_mode"], m["server_udp_port"]
        check((transport == 0 and port == 0) or (transport == 1 and 1 <= port <= 65535),
              "transport and UDP port")
        params = bytes([2, mode, transport])
        secret = HEX(m["qr_secret_hex"])
        check(len(secret) == (32 if mode == 1 else 0), "QR secret width")
        parts = []
        for side in ("client", "server"):
            nonce = HEX(m[side + "_nonce_hex"])
            check(len(nonce) == 32, "handshake nonce")
            parts.append(nonce + HEX(hs[side + "_eph_pub_hex"]) + HEX(hs[side + "_id_pub_hex"]))
        client, server = parts
        commitment = commit(params, client)
        check(hmac.compare_digest(commitment, HEX(m["client_commit_hex"])), "client commitment")
        port_le = struct.pack("<H", port)
        transcript = b"MimiWire-v2-Handshake" + params + port_le + client + server + secret
        digest = sha(transcript)
        check(len(transcript) == 350 + len(secret) and transcript.hex() == m["transcript_hex"],
              f"mode {mode} transcript")
        check(digest.hex() == m["transcript_hash_hex"], "transcript hash")
        labels = {"client": b"MimiWire-v2-ClientSig", "server": b"MimiWire-v2-ServerSig"}
        for side, other in (("client", "server"), ("server", "client")):
            sig = HEX(m[side + "_signature_hex"])
            key = public[side + "_id"]
            check(len(sig) == 64, "P1363 signature size")
            check(valid_signature(key, sig, labels[side], digest), side + " signature")
            check(not valid_signature(key, sig, labels[other], digest), "reflected signature")
            if mode == 1:
                wrong_secret_h = sha(transcript[:-1] + bytes([transcript[-1] ^ 1]))
                check(not valid_signature(key, sig, labels[side], wrong_secret_h), "wrong QR secret")
        messages = [b"\x01" + params + commitment, b"\x02\x00" + server + port_le,
                    b"\x03" + client, b"\x04\x00" + HEX(m["server_signature_hex"]),
                    b"\x05\x00" + HEX(m["client_signature_hex"]), b"\x06\x00"]
        check([len(body) for body in messages] == [36, 166, 163, 66, 66, 2], "body lengths")
        check([framed(body).hex() for body in messages] == m["messages_framed_hex"],
              "length-prefixed handshake messages")
        if mode == 1:
            check(all(secret not in body for body in messages), "cleartext QR secret")
        okm = hkdf(secrets[0], digest)
        keys[mode] = []
        for direction, label in enumerate(("pc_to_phone", "phone_to_pc")):
            offset = 36 * direction
            key, salt = okm[offset:offset + 32], okm[offset + 32:offset + 36]
            check(key.hex() == m[label + "_key_hex"] and salt.hex() == m[label + "_salt_hex"], label)
            keys[mode].append((key, salt))
        if mode == 2:
            sas = sha(digest + b"MimiWire-v2-SAS")
            num = (int.from_bytes(sas[:4], "big") & 0x7fffffff) % 1000000
            check(sas.hex() == m["sas_digest_hex"] and f"{num:06d}" == m["sas_code"], "SAS")
    negative = hs["commit_mismatch"]
    check(negative["pairing_mode"] == 2, "commit mismatch mode")
    sas_mode = hs["modes"][2]
    original = HEX(sas_mode["messages_framed_hex"][2])
    reveal = HEX(negative["reveal_framed_hex"])
    check(len(reveal) == 165 and reveal[:3] == original[:3] and reveal[4:] == original[4:]
          and reveal[3] == (original[3] ^ 1), "commit mismatch reveal")
    params = bytes([2, 2, sas_mode["transport_mode"]])
    matches = hmac.compare_digest(commit(params, reveal[3:]), HEX(sas_mode["client_commit_hex"]))
    check(not matches and framed(bytes([4, 5])).hex() == negative["response_framed_hex"],
          "commit mismatch must return HS_SERVER_AUTH(ERR_COMMIT)")
    return keys


def validate_media(header, payload, link, direction=None):
    vt, flags, sid, epoch, seq, ts, size, aux = HEADER.unpack(header)
    if vt not in range(0x10, 0x15):
        return "ver_type"
    if size > {"udp": 1200, "stream": 4096}[link]:
        return "link_limit"
    if size != len(payload):
        return "payload_size"
    if flags & 0xf0 or (vt != 0x11 and flags & 1):
        return "flags"
    if vt in (0x10, 0x13, 0x14):
        if any((flags, sid, epoch, ts, aux)):
            return "control_fields"
        if vt == 0x10:
            try:
                obj = json.loads(payload.decode("utf-8"))
                if not isinstance(obj, dict) or type(obj.get("v")) is not int:
                    return "control_json"
                if obj["v"] != 1 or not isinstance(obj.get("op"), str):
                    return "control_json"
            except (UnicodeError, ValueError):
                return "control_json"
        elif size != {0x13: 8, 0x14: 16}[vt]:
            return "keepalive_size"
        return None
    if sid not in range(1, 5) or (direction is not None and direction != sid % 2):
        return "stream_id"
    if vt == 0x12:
        if not aux or size != 4 * aux:
            return "pcm_size"
        if link == "udp" and aux > 240:
            return "pcm_chunk"
        return None
    if not size:
        return "empty_opus"
    if not flags & 1:
        return "opus_aux" if aux else None
    if not 0 < aux < size:
        return "red_primary"
    count = payload[aux]
    if count not in (1, 2):
        return "red_count"
    pos = aux + 1
    for _ in range(count):
        if pos + 2 > size:
            return "red_length"
        length = struct.unpack_from("<H", payload, pos)[0]
        pos += 2
        if not length or pos + length > size:
            return "red_length"
        pos += length
    return "red_trailing" if pos != size else None


def nonce(salt, direction, fields, epoch):
    return salt + struct.pack("<BBHI", (direction << 7) | fields["stream_id"],
                              fields["cfg_epoch"], epoch, fields["seq"])


def wire(frame):
    return b"".join(HEX(frame[k]) for k in ("header_hex", "ciphertext_hex", "tag_hex"))


def datagram_size_ok(data):
    if len(data) < 32:
        return False
    payload_size = struct.unpack_from("<H", data, 12)[0]
    return payload_size <= 1200 and len(data) == payload_size + 32


def verify_frames(v, directions):
    frames = {}
    used = set()
    for f in v["frames"]:
        name, fields, d = f["id"], f["fields"], f["direction"]
        check(name not in frames and d in (0, 1), name)
        frames[name] = f
        head, plain = HEX(f["header_hex"]), HEX(f["plaintext_hex"])
        check(HEADER.pack(*(fields[k] for k in FIELDS)) == head, name + " encode")
        check(dict(zip(FIELDS, HEADER.unpack(head))) == fields, name + " decode")
        error = validate_media(head, plain, f["link"], d)
        check(error is None, f"{name}: {error}")
        key, salt = directions[d]
        n = nonce(salt, d, fields, f["seq_wrap_epoch"])
        check(n.hex() == f["nonce_hex"] and (key, n) not in used, name + " nonce")
        used.add((key, n))
        sealed = wire(f)[16:]
        check(len(sealed) == len(plain) + 16, name + " size")
        if f["link"] == "udp":
            check(datagram_size_ok(wire(f)), name + " datagram")
        aes = AESGCM(key)
        check(aes.encrypt(n, plain, head) == sealed, name + " encrypt")
        check(aes.decrypt(n, sealed, head) == plain, name + " decrypt")
    for name, depth in (("red_one", 1), ("red_two", 2)):
        history = ["opus"] if depth == 1 else ["red_one", "opus"]
        f = frames[name]
        tail = bytes([depth])
        for k, prior in enumerate(history, 1):
            prev = frames[prior]
            p = HEX(prev["plaintext_hex"])
            if prev["fields"]["flags"] & 1:
                p = p[:prev["fields"]["aux"]]
            check((f["fields"]["seq"] - k) & 0xffffffff == prev["fields"]["seq"], "RED seq")
            tail += struct.pack("<H", len(p)) + p
        check(HEX(f["plaintext_hex"])[f["fields"]["aux"]:] == tail, name + " RED history")

    pcm = HEX(frames["pcm_5ms"]["plaintext_hex"])
    check(list(struct.iter_unpack("<hh", pcm)) == [(-32768 + 53*i, 32767 - 53*i) for i in range(240)],
          "PCM stereo samples")
    ping, = struct.unpack("<Q", HEX(frames["ping"]["plaintext_hex"]))
    times = struct.unpack("<QQ", HEX(frames["pong"]["plaintext_hex"]))
    check(ping == 0x0102030405060708 and times == (ping, 0x1122334455667788), "keepalive times")
    for item in v["invalid_media"]:
        reason = validate_media(HEX(item["header_hex"]), HEX(item["plaintext_hex"]), item["link"], item.get("direction"))
        check(reason == item["reason"] and reason is not None, item["id"] + " rejection")
    check({a["replace"] for a in v["tamper"]} == {"header_hex", "ciphertext_hex", "tag_hex"}, "tamper inventory")
    for case in v["tamper"]:
        orig = frames[case["frame_id"]]
        f = dict(orig)
        field = case["replace"]
        check(orig[field] != case["value_hex"] and case["result"] == "auth_failure", field)
        f[field] = case["value_hex"]
        try:
            AESGCM(directions[f["direction"]][0]).decrypt(
                HEX(orig["nonce_hex"]), wire(f)[16:], HEX(f["header_hex"]))
        except InvalidTag:
            continue
        raise ValueError("accepted tampered " + field)
    return frames


def verify_stream(case, frames, directions):
    pending = bytearray()
    emitted = []
    result = "ok"
    for chunk in case["chunks_hex"]:
        pending.extend(HEX(chunk))
        completed = []
        while len(pending) >= 2:
            size = int.from_bytes(pending[:2], "little")
            if not 32 <= size <= 4128:
                result = "bad_prefix"
                break
            if len(pending) >= 18 and 32 + struct.unpack_from("<H", pending, 14)[0] != size:
                result = "length_mismatch"
                break
            if len(pending) < size + 2:
                break
            body = bytes(pending[2:size + 2])
            completed.append(body)
            del pending[:size + 2]
        emitted.append(completed)
        if result != "ok":
            break
    if result == "ok" and pending:
        result = "truncated"
    if "emitted_hex_by_chunk" in case:
        expected = [[HEX(s) for s in chunk] for chunk in case["emitted_hex_by_chunk"]]
        spec = case["empty_payload_validation"]
        body, = expected[0]
        fields = dict(zip(FIELDS, HEADER.unpack(body[:16])))
        d = spec["direction"]
        key, salt = directions[d]
        n = nonce(salt, d, fields, spec["seq_wrap_epoch"])
        payload = AESGCM(key).decrypt(n, body[16:], body[:16])
        check(validate_media(body[:16], payload, "stream", d) == spec["result"],
              "minimum frame media rejection")
    else:
        expected = [[wire(frames[name]) for name in chunk] for chunk in case["emitted_ids_by_chunk"]]
    check(emitted == expected and result == case["result"], case["id"])


def verify_replay(case, frames, directions):
    high = case["initial_high"]
    bitmap = int(case["initial_bitmap_hex"], 16)
    d = case["direction"]
    key, salt = directions[d]
    for step in case["steps"]:
        f = frames[step["frame_id"]]
        fields = f["fields"]
        check(fields["stream_id"] == case["stream_id"] and f["direction"] == d, "replay pair")
        diff = (fields["seq"] - high) & 0xffffffff
        delta = diff if diff < 0x80000000 else diff - 0x100000000
        candidate = high + delta
        if diff == 0x80000000 or not 0 <= candidate < (1 << 48):
            result = "ambiguous_or_exhausted"
        elif delta <= -64:
            result = "old"
        elif delta <= 0 and bitmap & (1 << -delta):
            result = "duplicate"
        else:
            sealed = bytearray(wire(f)[16:])
            if step.get("flip_tag_bit", False):
                sealed[-1] ^= 1
            n = nonce(salt, d, fields, candidate >> 32)
            try:
                AESGCM(key).decrypt(n, bytes(sealed), HEX(f["header_hex"]))
            except InvalidTag:
                result = "bad_tag"
            else:
                if delta > 0:
                    bitmap = ((bitmap << delta) if delta < 64 else 0) & ((1 << 64) - 1)
                    high = candidate
                bitmap |= 1 << (high - candidate)
                result = "accept"
        check(result == step["result"], step["frame_id"] + " replay " + result)


def verify_opus(v):
    name = os.environ.get("MW_OPUS_LIBRARY") or ctypes.util.find_library("opus")
    check(name, "libopus not found; set MW_OPUS_LIBRARY to its shared-library path")
    lib = C.CDLL(name)
    p, i = C.c_void_p, C.c_int
    lib.opus_decoder_create.argtypes = [i, i, C.POINTER(i)]
    lib.opus_decoder_create.restype = p
    lib.opus_decoder_destroy.argtypes = [p]
    lib.opus_decoder_destroy.restype = None
    lib.opus_decode_float.argtypes = [p, C.c_char_p, i, C.POINTER(C.c_float), i, i]
    lib.opus_get_version_string.restype = C.c_char_p
    rate, chans, size = v["sample_rate"], v["channels"], v["frame_samples"]
    check((rate, chans, size) == (48000, 2, 480) and v["min_snr_db"] >= 25, "Opus format")
    error = i()
    decoder = lib.opus_decoder_create(rate, chans, C.byref(error))
    check(decoder and not error.value, "Opus decoder initialization")
    samples = []
    buf = (C.c_float * (size * chans))()
    try:
        for packet in v["packets_hex"]:
            data = HEX(packet)
            check(lib.opus_decode_float(decoder, data, len(data), buf, size, 0) == size, "Opus frame")
            samples.extend(buf)
    finally:
        lib.opus_decoder_destroy(decoder)
    delay = v["lookahead_samples"]
    scores = []
    for channel, tones in enumerate(v["tones_hz_amplitude"]):
        signal = noise = 0.0
        for n in range(v["score_start_sample"], len(samples) // chans - delay):
            ref = sum(a * math.sin(math.tau * hz * n / rate) for hz, a in tones)
            signal += ref * ref
            noise += (ref - samples[(n + delay) * chans + channel]) ** 2
        db = 10 * math.log10(signal / noise)
        check(db >= v["min_snr_db"], f"Opus channel {channel}: {db:.2f} dB")
        scores.append(db)
    return lib.opus_get_version_string().decode(), scores


def main():
    v = json.loads(Path(__file__).with_name("protocol_vectors.json").read_text(encoding="utf-8"))
    check(v["format_version"] == 2 and v["frame_pairing_mode"] == 2, "fixture version")
    counts = {"frames": 14, "invalid_media": 23, "nonce_cases": 7, "datagrams": 3,
              "stream_framing": 9, "tamper": 3}
    for group, count in counts.items():
        check(len(v[group]) == count, group + " inventory")
    check(len(v["replay"]["steps"]) == 9, "replay inventory")
    check(len(v["opus_interop"]["packets_hex"]) == 18, "Opus packet inventory")
    keys = verify_handshake(v["handshake"])[v["frame_pairing_mode"]]
    frames = verify_frames(v, keys)
    for n in v["nonce_cases"]:
        d = n["direction"]
        check(nonce(keys[d][1], d, n, n["seq_wrap_epoch"]).hex() == n["nonce_hex"], "nonce fields")
    opus_frame = wire(frames["opus"])
    malformed = {"short_header": opus_frame[:15], "truncated_tag": opus_frame[:-1],
                 "trailing_byte": opus_frame + b"\x00"}
    check({case["id"] for case in v["datagrams"]} == set(malformed), "datagram inventory")
    for case in v["datagrams"]:
        data = HEX(case["wire_hex"])
        check(data == malformed[case["id"]] and not datagram_size_ok(data)
              and case["result"] == "bad_size", case["id"])
    for case in v["stream_framing"]:
        verify_stream(case, frames, keys)
    verify_replay(v["replay"], frames, keys)
    version, snr = verify_opus(v["opus_interop"])
    print(f"PASS: handshake v2, 3 modes, 18 framed handshake messages, commit mismatch, "
          f"QR fingerprint and secret binding, {len(frames)} authenticated frames, "
          f"{len(v['nonce_cases'])} nonce cases, {len(v['invalid_media'])} invalid media, "
          f"{len(v['datagrams'])} invalid datagrams, {len(v['stream_framing'])} framing cases, "
          f"{len(v['tamper'])} tamper cases, {len(v['replay']['steps'])} replay steps.")
    print(f"Opus: 18 packets, {version}, left {snr[0]:.2f} dB, right {snr[1]:.2f} dB.")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, InvalidTag, struct.error) as exc:
        sys.exit(f"FAIL: {exc}")
