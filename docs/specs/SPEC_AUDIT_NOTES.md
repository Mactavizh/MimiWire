# MimiWire v1.0 contract audit

Reviewed specs 01–06 on 2026-11-27. The endpoint state name in 01 now matches 04. The preset defaults and non-goals in 05 were retained.

## Changes to the contract

- **01 and 03** define first-frame audio timestamps, callback-safe stop requests, packet pacing at 5/10/20 ms and control priority at complete stream-frame boundaries. A partial socket write must finish before another frame can start. Spec 03 also distinguishes six-bit DSCP values from the socket traffic-class byte.
- **02, framing** fixes the control and audio field combinations, RED ordering, exact consumption of length-prefixed previous primaries, PCM stereo-frame units, and payload budgets including RED overhead. LAN TCP uses the same incremental framing as ADB/RFCOMM. The UDP limit is 1200 payload bytes; the stream limit is 4096 payload bytes or 4128 bytes after the prefix.
- **02, authentication** fixes the PC/client and phone/server roles, SEC1 encoding, binary transcript, P1363 role signatures, QR fingerprint, raw ECDH secret, four HKDF slices and six-digit SAS calculation. The session owns the sequence across encoder/stream restarts. Receive-side epoch reconstruction handles reordered pre-wrap packets. The replay window advances only after successful authentication. Exhausting the 48-bit counter requires fresh keys.
- **06** fixes Windows DLL import/export, status values, byte-count ownership, borrowed buffers and handle lifetime. Encode consumes a session-reserved sequence. Reset, configuration changes and sequence gaps invalidate RED history. The worker owns DSP and can advance playout during loss via `mw_receiver_process`. The render callback only consumes precomputed audio and publishes clock observations. The Opus application setter exposes the existing per-packet mode-change contract.

## Verified vector inventory

| Fixture group | Coverage |
|---|---|
| 3 pairing modes | Both ECDH directions, leading-zero shared X coordinate, 347/363-byte transcripts, both role signatures and rejection under the reflected role, QR fingerprint, 72-byte HKDF output slices. SAS mode yields `009853`. |
| 14 authenticated frames | Exact header, plaintext, nonce, ciphertext and tag for Opus, RED depths 1/2, 240 stereo PCM frames, control timestamps, maximum UDP/stream payloads, wrap, config rollover and late packets. |
| 7 nonce-only cases | Isolate stream ID, config epoch and wrap epoch changes, both directions on stream 0, multibyte LE counters and the final 48-bit counter. |
| 23 invalid media and 3 invalid datagrams | Header/type/flag/stream/direction errors, keepalive sizes, Opus aux, malformed RED, PCM frame counts, link caps, truncated and overlong datagrams. |
| 9 stream-framing cases | Split and coalesced frames, prefix/body disagreement, EOF in prefix/tag, and outer lengths 31, 32, 4128 and 4129. The 32-byte frame authenticates, then fails the nonempty Opus rule. |
| 3 tamper cases and 9 replay steps | Altered AAD, ciphertext and tag. A failed tag across wrap leaves the genuine packet admissible. Late packets at offsets 63/64 test the bitmap boundary. |
| 18 Opus packets | 48 kHz stereo, 480 frames/packet, encoded by libopus 1.5.2. Each channel has a 1 kHz tone and a distinct second tone. Score each channel against the specified source after the 312-frame codec delay and 960-frame warm-up. |

Run `python tests/golden/verify_vectors.py` with Python 3.9+, `cryptography` and a libopus shared library. Set `MW_OPUS_LIBRARY` if libopus is outside the loader path. In the fixture, hex strings encode bytes in order. All private inputs are public test material. References in split/coalesced cases name complete encrypted frames.

The generator used Node.js crypto for ECDH, signatures, HKDF and AES-GCM. Python independently reconstructed the ECDH result, verified the signatures, computed HKDF with HMAC-SHA256 and checked GCM in both directions. .NET HKDF and AesGcm also matched all three key schedules and all 14 media/control ciphertexts and tags. The Python verifier exited 0 on Windows with both libopus 1.5.2 and 1.6.1. Each reported 41.82 dB left and 40.55 dB right against the 25 dB minimum. C/C++, C# and Kotlin application integrations remain outside this fixture run.

## Handshake v2.0 upgrade (2026-11-28)

- Specs 02 and 07 freeze the six-message PC-initiated exchange. Msg 1 commits the client opening before the phone fixes its contribution. Both users compare the six-digit SAS once per authorized attempt. The transcript binds the version, pairing mode, transport, UDP port, nonces and all four public keys. Unsupported versions terminate the connection.
- QR v2 binds the scanned PC fingerprint and 32-byte off-wire offer to both role signatures. The phone rechecks and consumes the offer atomically with the pin write. The PC requires READY and the authenticated phone `hello` before saving its pin, so the two-byte plaintext decision alone cannot confirm acceptance.
- The v2 fixtures cover the 189-byte commitment preimage, a changed reveal returning ERR_COMMIT, all 18 length-prefixed success messages, both signature roles, wrong-secret rejection, 350/382-byte transcripts, the leading-zero ECDH result and directional HKDF slices. The SAS fixture yields `142006`. The three modes share fixture key inputs solely for known-answer testing.
- Node.js regenerated the ciphertexts and dependent wire cases under the v2 SAS keys. The independent Python verifier passed all groups and decoded the original 18 Opus packets with libopus 1.5.2 (41.82 dB left, 40.55 dB right). Comparison with v1 confirmed the 14 frame templates and original Opus bytes. Spec 02 §4 now defines phone mic requests and sender acknowledgement of preset changes on streams 1–3.
