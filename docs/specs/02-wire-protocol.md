# 02 — Wire Protocol, Framing & Security Contract

> Status: **FROZEN (handshake v2.0, encrypted framing v1)** · Owner: **Antigravity Architect (Gemini)** · Golden Vector Auditor: **GPT-6.2-Astra**
>
> Media fields and the stream length prefix are little-endian (LE). Section 3 gives the byte order for cryptographic values.

## 1. Stream IDs
| `stream_id` | Direction / Role |
|---|---|
| `0` | Control Plane (Versioned JSON messages, strict highest priority) |
| `1` | Audio: Phone Media → PC Speaker |
| `2` | Audio: PC System → Phone Speaker |
| `3` | Audio: Phone Mic → PC Virtual Mic / Endpoint |
| `4` | Audio: PC Mic → Phone Monitor / Intercom |

## 2. Binary Media / Control Frame Layout (16-Byte Fixed Header)
Every encrypted frame on Datagram (UDP) and Stream (ADB TCP / Bluetooth RFCOMM) links shares the exact same binary structure:

```text
Byte Offset | Size | Type   | Field         | Description
------------|------|--------|---------------|-----------------------------------------------
0           | 1    | uint8  | ver_type      | High nibble = ver (1); Low nibble = frame type
1           | 1    | uint8  | flags         | Bitmask (see below)
2           | 1    | uint8  | stream_id     | 0=Control, 1..4=Audio streams
3           | 1    | uint8  | cfg_epoch     | Config generation counter (mod 256)
4           | 4    | uint32 | seq           | Per-stream monotonic sequence number (LE)
8           | 4    | uint32 | ts_samples    | Low 32 bits of 48 kHz media timestamp (LE)
12          | 2    | uint16 | payload_len   | Plaintext/ciphertext payload byte length (LE)
14          | 2    | uint16 | aux           | Primary length if HAS_RED; sample count if PCM
16          | N    | bytes  | ciphertext    | AES-256-GCM encrypted payload (len = payload_len)
16 + N      | 16   | bytes  | aead_tag      | AES-256-GCM 128-bit authentication tag
```

### `ver_type` Low Nibble (`type`)
- `0x0`: `CTRL_JSON` (UTF-8 JSON control message; `stream_id` MUST be `0`)
- `0x1`: `AUDIO_OPUS` (Opus packet; optional RED previous frame appended)
- `0x2`: `AUDIO_PCM16` (Stereo 48 kHz signed 16-bit LE interleaved PCM; `aux` = frame count, `payload_len = aux * 4`)
- `0x3`: `KEEPALIVE_PING` (Payload: `uint64 client_tx_us` LE)
- `0x4`: `KEEPALIVE_PONG` (Payload: echoed `uint64 client_tx_us` + `uint64 peer_rx_us` LE)

### `flags` Bitmask
- `0x01` (`FLAG_HAS_RED`): Payload contains `[primary_bytes (len=aux)] [red_count (u8)] [red_frame_1_len (u16 LE)] [red_frame_1_bytes] ...` where `red_frame_k` carries packet `seq - k` (Opus only, `k = 1` or `2`).
- `0x02` (`FLAG_CFG_EPOCH_SYNC`): Signals first frame under a new `cfg_epoch`.
- `0x04` (`FLAG_SILENCE`): Frame contains digital silence (still transmitted to keep radio active — DTX is disabled).
- `0x08` (`FLAG_EOS`): End of stream cleanly signaled by sender.

Accept only version 1, types 0..4 and the defined flag bits. JSON, PING and PONG use stream 0 in either direction, with flags, cfg_epoch, ts_samples and aux all zero. PING and PONG lengths are exactly 8 and 16. Audio uses the stream's assigned direction in §1. SILENCE and EOS still carry a normal codec payload. Opus without RED has nonempty payload and aux zero. With RED, aux is a nonzero primary byte count. Parse exactly 1 or 2 nonempty length-prefixed previous **primary** packets, newest first, with no trailing bytes. Sequence subtraction is modulo 2^32. Never copy an earlier RED envelope. PCM has no RED, aux counts stereo frames, and length multiplication is checked in a widened integer.

### Maximum Frame Payload Limits (Strict)
- **Datagram Link (UDP)**: `payload_len <= 1200` bytes (total UDP datagram `<= 1232` bytes, safely below 1500/1280 MTU with zero IP fragmentation).
- **Stream Link (ADB TCP / Bluetooth RFCOMM)**: Preceded by a `uint16 LE` outer frame length (`total_len = 16 + payload_len + 16`), with `payload_len <= 4096` bytes. Receivers MUST reject `total_len < 32` or `total_len > 4128` immediately and close the stream.

These stream rules also cover the LAN TCP control socket. The prefix excludes its own two bytes and is outside the AAD. Buffer partial prefixes/bodies and consume every complete frame in order. Close on a header/prefix length mismatch or EOF mid-frame. A datagram contains exactly one unprefixed frame of the declared size. Reject extra or missing bytes. Datagram PCM carries at most 240 frames (960 bytes). Count all RED overhead against the link budget, dropping the oldest redundant packet first and clearing HAS_RED/aux if none fits. Validate the authenticated plaintext before dispatch.

## 3. Cryptography, Pairing & Anti-Replay
- **Key Agreement**: Ephemeral **ECDH P-256** (native `.NET System.Security.Cryptography.ECDiffieHellman` & Android `KeyPairGenerator("EC")`) combined with long-term device identity keys (ECDSA P-256 stored locally per paired device).
- **Handshake v2** runs before encrypted framing. PC initiates on every transport. Spec 07 gives exact message layouts, lengths and state transitions. Require version 2 without fallback. Each side generates a fresh 32-byte CSPRNG nonce and ephemeral P-256 key per attempt. Validate every public key as a finite on-curve P-256 point encoded as exactly `04 || X[32 BE] || Y[32 BE]` with canonical field coordinates. ASCII labels have no terminator. Hash raw bytes without extra lengths, padding or JSON.
- **Wire order** is HS_CLIENT_COMMIT → HS_SERVER_HELLO → HS_CLIENT_REVEAL → HS_SERVER_AUTH → HS_CLIENT_FINISH → HS_SERVER_READY. Each flight has a uint16 LE body-length prefix. An error or rejection ends the exchange.
- **Client commitment** fixes the PC contribution before the phone chooses its contribution. Msg 1 sends only the version, modes and commitment after its type. Msg 2 fixes the phone contribution and UDP port. Msg 3 opens the commitment. The phone checks it in constant time before applying the pairing policy or signing. Each side processes each flight once in order.

  ```text
  client_commit = SHA-256(ASCII("MimiWire-v2-ClientCommit")
    || u8(2) || u8(pairing_mode) || u8(transport_mode)
    || client_nonce[32] || client_eph_pub[65] || client_id_pub[65])

  transcript = ASCII("MimiWire-v2-Handshake")
    || u8(2) || u8(pairing_mode) || u8(transport_mode) || u16_le(server_udp_port)
    || client_nonce[32] || client_eph_pub[65] || client_id_pub[65]
    || server_nonce[32] || server_eph_pub[65] || server_id_pub[65]
    || qr_secret
  H = SHA-256(transcript)
  ```

  The commitment preimage is 189 bytes. The transcript is 350 bytes in modes 0/2 (empty suffix) and 382 bytes in mode 1 (32 raw secret bytes). The secret belongs only in the transcript. The nonce hides the committed opening, and both signature inputs and the key schedule bind the QR secret through H.
- **Role signatures** in Msg 4 and Msg 5 use ECDSA-P256-SHA256 over `ASCII("MimiWire-v2-ServerSig") || H` and `ASCII("MimiWire-v2-ClientSig") || H` respectively. Hash the complete role-prefixed message once for ECDSA. Encode signatures as exactly 64 P1363 bytes, `r[32 BE] || s[32 BE]`. Verify with the corresponding validated identity key.
- **Key derivation** uses the 32-byte big-endian X coordinate of raw ephemeral ECDH as IKM, retaining leading zeros. HKDF-SHA256 Extract(salt=H, IKM), then one Expand(info=ASCII("MimiWire-v2-Keys"), length=72). Half-open OKM slices are PC→phone key [0,32), salt [32,36), phone→PC key [36,68), salt [68,72).
- **Every reconnect MUST run a fresh ephemeral ECDH handshake** to guarantee zero AES-GCM nonce reuse.
- **12-Byte AES-256-GCM Nonce** (never transmitted; derived deterministically from header + directional salt):
  ```text
  Bytes 0..3 : directional_salt (4 bytes)
  Byte  4    : direction_bit (0=PC->Phone, 1=Phone->PC) << 7 | (stream_id & 0x0F)
  Byte  5    : cfg_epoch
  Bytes 6..7 : seq_wrap_epoch (uint16 LE, increments every 2^32 packets)
  Bytes 8..11: seq (uint32 LE)
  ```
- **AAD**: Exact raw 16-byte binary header (bytes `0..15`).
- **Sequence ownership**: Under a fresh key the session allocates extended sequence numbers starting at zero per (direction, stream_id), shared by all frame types and transports for that pair. Reserve each number once, including on encode/enqueue failure or expiry. Increment the wrap epoch on FFFFFFFF → 0. Stream restart, encoder recreation and cfg_epoch rollover preserve these counters and replay state. Rekey before issuing a number beyond 0xFFFFFFFFFFFF. A receiver never infers a wrap from a cfg_epoch change.
- **Anti-replay**: Track a 64-packet bitmap and highest authenticated extended sequence per pair. Initially use wrap epoch zero. Subsequently unwrap to the nearest extended number to the high-water mark using signed modulo-2^32 distance. Reject the ambiguous half-range distance and candidates outside the 48-bit space. Peers require a fresh handshake if the receive gap could reach 2^31 packets. This also selects the previous epoch for late pre-wrap packets. Drop duplicates and packets 64 or more behind the high-water mark. Authenticate with the candidate nonce before advancing the window or setting any bit. Count bad tags in `auth_failures` and old/duplicate drops in `replays_dropped`.
- **Pairing policies**
  - `0 PAIRED_RESUME` requires each side to match the peer's identity public key against its local pin and verify the peer's signature.
  - `1 QR_PAIR` uses the v2 QR in Spec 07. The phone checks the PC fingerprint from the scan. Both sides verify the peer's signature using H computed with their local copy of the one-time, off-wire 256-bit secret. The phone atomically checks expiry, consumes that offer and stores the pairing on acceptance.
  - `2 SAS_PAIR` computes `D = SHA-256(H || ASCII("MimiWire-v2-SAS"))` and displays `(BE_u32(D[0:4]) & 0x7fffffff) % 1000000` as six zero-padded ASCII digits. The phone displays after verifying the reveal and sends Msg 4 without waiting for user input. The PC displays after verifying Msg 4. Both users must compare all six digits and confirm this attempt.
  - The phone sends READY only after accepting Msg 5 and satisfying its local policy. After Msg 6 READY, the PC verifies the phone's encrypted session `hello` before persisting a new pin or enabling streams (Spec 07 §3).

## 4. Control Plane Messages (`stream_id = 0`, JSON)
Every CTRL_JSON payload is a UTF-8 JSON object with integer `"v": 1` and a string `"op"`. PING and PONG use the binary layouts in §2.
- `hello`: `{v, op:"hello", device_id, device_name, platform:"win11"|"android", app_ver, capabilities:["opus","pcm16","red","bt_rfcomm","root_capture"]}`
- `stream_request` (PC → phone) requests start or stop of the phone mic with `{"v":1,"op":"stream_request","stream_id":3,"enabled":true,"mic_processing":"voice"}`. Use a Boolean `enabled` and `"voice"` or `"raw"` for `mic_processing`. The phone reports the effective result through `stream_start` / `stream_state` / `stream_stop`. For a start without Android `RECORD_AUDIO` permission it returns `stream_state` with `state:"waiting_auth", detail:"mic_permission_denied"` and keeps capture stopped.
- `stream_start`: `{v, op:"stream_start", stream_id, cfg_epoch, codec:"opus"|"pcm16", sample_rate:48000, channels:2, frame_ms:10, bitrate_kbps:160, red_depth:1, mode:"audio"|"lowdelay"}`
- `stream_stop`: `{v, op:"stream_stop", stream_id, reason:"user_stop"|"auth_revoked"|"lock_screen"|"endpoint_lost"|"error"}`
- `stream_state`: `{v, op:"stream_state", stream_id, state:"waiting_auth"|"capturing_silent"|"active"|"stopped", detail}`
- `config_propose` / `config_ack` apply to active audio streams 1, 2, 3 and 4. Either side may propose a preset or custom configuration by sending its resolved `stream_id, codec, frame_ms, bitrate_kbps, red_depth, mode` with `v:1` and `op:"config_propose"`. The audio sender handles local and remote proposals in one order and validates the full configuration against the codec and link limits. For an unsupported configuration (including PCM16 on `bt_rfcomm` or PCM16 above 5 ms on UDP), the sender keeps the current configuration and reports `error` with the affected `stream_id` and `recoverable:true`. On acceptance, the sender applies the configuration at a packet boundary and emits `config_ack` with the effective fields and `cfg_epoch` before sending the affected media. A sender-originated proposal is acknowledged by the same audio sender. Increment `cfg_epoch` modulo 256 only on codec change and mark the first new packet CFG_EPOCH_SYNC. Bitrate, frame duration, RED depth and mode updates within a codec retain the epoch. Stereo stays fixed. The receiver binds the acknowledged configuration to the stream and discards stale-epoch media at playout. Loss of the sync packet cannot undo an acknowledgement.
- `telemetry_report`: Periodic peer stats summary.
- `error`: `{v, op:"error", code, message, recoverable:bool}`

## 5. Golden Test Vectors Requirement
`tests/golden/protocol_vectors.json` supplies fixed bytes for C/C++ (`mimiwire-core`), C# (Windows) and Kotlin (Android). Conformance covers:
1. Header encoding/decoding (normal, RED, PCM16, wraparound `seq = 0xFFFFFFFF -> 0`).
2. Nonce construction + AES-256-GCM encryption/decryption + tampered-AAD rejection.
3. Stream length-prefix split/coalesced TCP/RFCOMM chunk reassembly.
4. Opus cross-decode interoperability verified by SNR `>= 25 dB` on a 1 kHz + multi-tone test signal (never byte-identical PCM assertion).
