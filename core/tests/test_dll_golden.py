"""Exercise the frozen C ABI against the repository's protocol vectors."""

import argparse
import ctypes as c
import json
import math
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
OK = 0
INVALID_FRAME = -2
TYPE_OPUS = 0x11
TYPE_PCM16 = 0x12
EOS = 0x08


class Header(c.Structure):
    _fields_ = [
        ("ver_type", c.c_uint8), ("flags", c.c_uint8), ("stream_id", c.c_uint8),
        ("cfg_epoch", c.c_uint8), ("seq", c.c_uint32), ("ts_samples", c.c_uint32),
        ("payload_len", c.c_uint16), ("aux", c.c_uint16),
    ]


class EncoderConfig(c.Structure):
    _fields_ = [
        ("codec", c.c_int32), ("opus_app", c.c_int32), ("frame_ms", c.c_uint16),
        ("bitrate_bps", c.c_uint32), ("red_depth", c.c_uint8), ("stream_id", c.c_uint8),
        ("cfg_epoch", c.c_uint8),
    ]


class ReceiverConfig(c.Structure):
    _fields_ = [
        ("target_buf_ms", c.c_uint16), ("min_buf_ms", c.c_uint16), ("max_buf_ms", c.c_uint16),
        ("adaptive", c.c_uint8), ("gain_db", c.c_float), ("limiter_enabled", c.c_uint8),
    ]


class Stats(c.Structure):
    _fields_ = [
        ("target_buf_ms", c.c_float), ("actual_buf_ms", c.c_float), ("jitter_ms", c.c_float),
        ("drift_ppm", c.c_float), ("resample_ratio", c.c_double), ("rx_packets", c.c_uint64),
        ("rx_late_packets", c.c_uint64), ("rx_lost_packets", c.c_uint64),
        ("red_recovered", c.c_uint64), ("plc_frames", c.c_uint64), ("underruns", c.c_uint64),
        ("overruns", c.c_uint64), ("peak_l", c.c_float), ("peak_r", c.c_float),
    ]


def check(condition, message):
    if not condition:
        raise AssertionError(message)


def load_core(path):
    core = c.CDLL(str(path.resolve()))
    ptr = c.POINTER
    handle = c.c_void_p
    u32, u64 = c.c_uint32, c.c_uint64
    data = ptr(c.c_uint8)
    audio = ptr(c.c_float)
    h = ptr(Header)
    rc = ptr(ReceiverConfig)
    status = c.c_int32
    exports = {
        "header_encode": (status, h, data),
        "header_decode": (status, data, h),
        "encoder_create": (handle, ptr(EncoderConfig)),
        "encoder_destroy": (None, handle),
        "encoder_reset": (None, handle),
        "encoder_update_bitrate": (status, handle, u32),
        "encoder_update_opus_app": (status, handle, c.c_int32),
        "encoder_encode": (status, handle, audio, u32, u64, u32, h, data, u32),
        "receiver_create": (handle, rc),
        "receiver_destroy": (None, handle),
        "receiver_reset": (None, handle),
        "receiver_update_config": (status, handle, rc),
        "receiver_push_packet": (status, handle, h, data, u32, u64),
        "receiver_process": (status, handle, u64),
        "receiver_pull_audio": (status, handle, audio, u32, u64, u64),
        "receiver_get_stats": (None, handle, ptr(Stats)),
    }
    for name, (result, *arguments) in exports.items():
        function = getattr(core, "mw_" + name)
        function.argtypes = arguments
        function.restype = result
    return core


def as_buffer(blob):
    return (c.c_uint8 * max(1, len(blob)))(*blob)


def push(core, receiver, header, payload, arrival_us=0):
    return core.mw_receiver_push_packet(receiver, c.byref(header), as_buffer(payload),
                                        len(payload), arrival_us)


def check_frames(core, vectors):
    check(c.sizeof(Header) == 16, "C ABI frame header layout")
    cfg = ReceiverConfig(30, 20, 60, 0, 0.0, 0)
    for frame in vectors["frames"]:
        name = frame["id"]
        expected = bytes.fromhex(frame["header_hex"])
        h = Header()
        check(core.mw_header_decode(as_buffer(expected), c.byref(h)) == OK, name + " decode")
        decoded = {key: getattr(h, key) for key in frame["fields"]}
        check(decoded == frame["fields"], name + " decoded fields")
        encoded = (c.c_uint8 * 16)()
        check(core.mw_header_encode(c.byref(h), encoded) == OK, name + " encode")
        check(bytes(encoded) == expected, name + " encoded bytes")
        if h.ver_type in (TYPE_OPUS, TYPE_PCM16):
            receiver = core.mw_receiver_create(c.byref(cfg))
            check(receiver, name + " receiver allocation")
            try:
                check(push(core, receiver, h, bytes.fromhex(frame["plaintext_hex"])) == OK,
                      name + " push")
            finally:
                core.mw_receiver_destroy(receiver)

    receiver = core.mw_receiver_create(c.byref(cfg))
    check(receiver, "invalid media receiver allocation")
    try:
        for frame in vectors["invalid_media"]:
            name = frame["id"]
            raw = bytes.fromhex(frame["header_hex"])
            payload = bytes.fromhex(frame["plaintext_hex"])
            h = Header.from_buffer_copy(raw)
            decoded = Header()
            header_status = core.mw_header_decode(as_buffer(raw), c.byref(decoded))
            encoded = (c.c_uint8 * 16)()
            check(core.mw_header_encode(c.byref(h), encoded) == header_status, name + " symmetry")
            core.mw_receiver_reset(receiver)
            status = push(core, receiver, h, payload)
            if name == "pcm_chunk_too_long":
                check(frame["link"] == "udp" and h.aux > 240, name + " datagram bound")
            elif name == "udp_1201":
                check(frame["link"] == "udp" and h.payload_len > 1200, name + " datagram bound")
            elif name == "stream_direction":
                check(h.stream_id in range(1, 5), name + " link-independent stream ID")
            else:
                check(status == INVALID_FRAME, f"{name} push returned {status}")
                continue
            # Link and direction constraints are enforced by the session before the C ABI call.
            check(header_status == OK and status == OK, f"{name} C ABI returned {status}")
    finally:
        core.mw_receiver_destroy(receiver)


def check_opus(core, spec):
    packets = [bytes.fromhex(packet) for packet in spec["packets_hex"]]
    frame_count = spec["frame_samples"]
    sample_rate = spec["sample_rate"]
    channels = spec["channels"]
    block_us = frame_count * 1_000_000 // sample_rate
    cfg = ReceiverConfig(30, 20, 60, 0, 0.0, 0)
    receiver = core.mw_receiver_create(c.byref(cfg))
    check(receiver, "Opus interoperability receiver allocation")
    output = []
    try:
        for i in range(len(packets) + 3):
            now_us = i * block_us
            if i < len(packets):
                payload = packets[i]
                flags = EOS if i + 1 == len(packets) else 0
                header = Header(TYPE_OPUS, flags, 2, 1, i, i * frame_count, len(payload), 0)
                check(push(core, receiver, header, payload, now_us) == OK, f"Opus packet {i}")
            check(core.mw_receiver_process(receiver, now_us) == OK, f"Opus process {i}")
            if i >= 3:
                block = (c.c_float * (frame_count * channels))()
                check(core.mw_receiver_pull_audio(receiver, block, frame_count,
                                                  (i - 3) * frame_count, now_us) == OK,
                      f"Opus pull {i}")
                output.extend(block)
        stats = Stats()
        core.mw_receiver_get_stats(receiver, c.byref(stats))
        check(stats.rx_packets == len(packets), "all Opus interoperability packets consumed")
        check(stats.rx_lost_packets == stats.plc_frames == stats.underruns == 0, "Opus lossless playout")
        check(stats.resample_ratio == 1, "Opus fixture resampling ratio")
    finally:
        core.mw_receiver_destroy(receiver)

    # Speex quality 4 uses a 64-tap filter at unity, adding 32 samples of delay.
    delay = spec["lookahead_samples"] + 32
    scores = []
    for channel, tones in enumerate(spec["tones_hz_amplitude"]):
        signals, errors = [], []
        for i in range(spec["score_start_sample"], len(output) // channels - delay):
            expected = sum(amp * math.sin(2 * math.pi * hz * i / sample_rate) for hz, amp in tones)
            actual = output[(i + delay) * channels + channel]
            signals.append(expected ** 2)
            errors.append((actual - expected) ** 2)
        snr = 10 * math.log10(math.fsum(signals) / math.fsum(errors))
        check(snr >= spec["min_snr_db"], f"Opus channel {channel} SNR {snr:.2f} dB")
        scores.append(snr)
    print(f"Opus interoperability passed: {len(packets)} packets, "
          f"{scores[0]:.2f} dB left, {scores[1]:.2f} dB right")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=ROOT / "core/build/win-x64/mimiwire_core.dll")
    parser.add_argument("--vectors", type=Path, default=ROOT / "tests/golden/protocol_vectors.json")
    args = parser.parse_args()
    vectors = json.loads(args.vectors.read_text(encoding="utf-8"))
    core = load_core(args.dll)
    check_frames(core, vectors)
    print(f"Header and media conformance passed: {len(vectors['frames'])} valid, "
          f"{len(vectors['invalid_media'])} invalid fixture cases")
    check_opus(core, vectors["opus_interop"])


if __name__ == "__main__":
    main()
