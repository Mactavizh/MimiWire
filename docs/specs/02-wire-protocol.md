# 02 — Wire Protocol, Framing & Security Contract

> Status: **FROZEN (v1.0)** · Owner: **Antigravity Architect (Gemini)** · Golden Vector Auditor: **GPT-6.2-Astra**  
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
- **Canonical handshake**: PC is client, phone is server on every transport. Each supplies a fresh 32-byte nonce and ephemeral P-256 key. Each public key below is a validated, uncompressed SEC1 P-256 point, exactly `04 || X[32 BE] || Y[32 BE]`. Pairing modes are 0 (paired resume), 1 (QR), 2 (SAS). Hash the following concatenation of bytes before encrypted traffic. ASCII literals exclude any terminator. There are no JSON bytes, lengths, padding or signatures in the transcript.

  ```text
  ASCII("MimiWire-v1-Handshake") || u8(1) || u8(pairing_mode)
  || client_nonce || client_eph_pub || client_id_pub
  || server_nonce || server_eph_pub || server_id_pub
  || qr_token  (16 raw bytes in mode 1, zero bytes in modes 0 and 2)
  ```

  The transcript is 347 bytes in modes 0/2 and 363 bytes in mode 1. Let H = SHA-256(transcript). Each identity signs `ASCII("MimiWire-v1-ClientSig") || H` or `ASCII("MimiWire-v1-ServerSig") || H` according to role, using ECDSA-P256-SHA256 (hash the complete role-prefixed message once). Exchange signatures as 64 raw P1363 bytes, `r[32 BE] || s[32 BE]`. Verify both roles and the selected pairing policy before admitting encrypted frames. Resume requires the pinned peer identity.
- **Key derivation**: IKM is the 32-byte big-endian X coordinate of raw ephemeral ECDH, retaining leading zeros. Apply HKDF-SHA256 Extract(salt=H, IKM), then one Expand(info=ASCII("MimiWire-v1-Keys"), length=72). Half-open OKM slices are PC→phone key [0,32), salt [32,36), phone→PC key [36,68), salt [68,72).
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
- **Pairing Modes**:
  1. **QR**: PC displays JSON `{v:1, id, pub_fp_sha256_b64, token_128bit_b64, ips:[...], port}`. Verify the fingerprint as standard padded Base64(SHA-256(client_id_pub)) over the 65 SEC1 bytes. Bind the scanned one-time token to the signed transcript. PC initiates the connection per spec 03.
  2. **SAS**: In mode 2 compute D = SHA-256(H || ASCII("MimiWire-v1-SAS")). Read D[0:4] as unsigned big-endian, clear bit 31, reduce modulo 1,000,000 and display exactly six zero-padded ASCII digits. Both users confirm a match before pairing or media flow.

## 4. Control Plane Messages (`stream_id = 0`, JSON)
Every CTRL_JSON payload is a UTF-8 JSON object with integer `"v": 1` and a string `"op"`. PING and PONG use the binary layouts in §2.
- `hello`: `{v, op:"hello", device_id, device_name, platform:"win11"|"android", app_ver, capabilities:["opus","pcm16","red","bt_rfcomm","root_capture"]}`
- `stream_start`: `{v, op:"stream_start", stream_id, cfg_epoch, codec:"opus"|"pcm16", sample_rate:48000, channels:2, frame_ms:10, bitrate_kbps:160, red_depth:1, mode:"audio"|"lowdelay"}`
- `stream_stop`: `{v, op:"stream_stop", stream_id, reason:"user_stop"|"auth_revoked"|"lock_screen"|"endpoint_lost"|"error"}`
- `stream_state`: `{v, op:"stream_state", stream_id, state:"waiting_auth"|"capturing_silent"|"active"|"stopped", detail}`
- `config_propose` / `config_ack`: Change codec after acknowledgement, increment cfg_epoch modulo 256, and mark the first new audio packet CFG_EPOCH_SYNC. Stereo is fixed in v1. Bind the acknowledged configuration to the stream and reject stale media at playout. Loss of the sync packet cannot undo the acknowledgement. Opus bitrate/frame_ms/mode changes take effect per packet in the same epoch.
- `telemetry_report`: Periodic peer stats summary.
- `error`: `{v, op:"error", code, message, recoverable:bool}`

## 5. Golden Test Vectors Requirement
`tests/golden/protocol_vectors.json` supplies fixed bytes for C/C++ (`mimiwire-core`), C# (Windows) and Kotlin (Android). Conformance covers:
1. Header encoding/decoding (normal, RED, PCM16, wraparound `seq = 0xFFFFFFFF -> 0`).
2. Nonce construction + AES-256-GCM encryption/decryption + tampered-AAD rejection.
3. Stream length-prefix split/coalesced TCP/RFCOMM chunk reassembly.
4. Opus cross-decode interoperability verified by SNR `>= 25 dB` on a 1 kHz + multi-tone test signal (never byte-identical PCM assertion).
