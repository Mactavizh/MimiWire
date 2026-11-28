# 07 — Pre-Encryption Handshake Wire Framing & LAN Discovery Contract

> Status: **FROZEN (v2.0)** · Owner: **Antigravity Architect (Gemini)**
>
> Complements `02-wire-protocol.md` §3 and `03-transport-and-queue.md` §1 so Windows (PC Client) and Android (Phone Server) interoperate bit-for-bit on first run.

## 1. LAN UDP Discovery (`UDP Port 49159`, Unencrypted)
- **PC Broadcast Probe** (sent to `255.255.255.255:49159` and active IPv4 subnet broadcast addresses):
  ```json
  {"v":1,"op":"discover","client_id":"<uuid>","client_name":"<pc_hostname>"}
  ```
- **Phone Unicast Reply** (sent directly back to probe source IP:port):
  ```json
  {"v":1,"op":"announce","device_id":"<uuid>","device_name":"<phone_model>","tcp_port":49160,"udp_port":49161,"capabilities":["opus","pcm16","red"]}
  ```
- Discovery replies are strictly untrusted hints (never bypass pairing/ECDH verification).

## 2. Pre-encryption handshake (TCP 49160 or Bluetooth RFCOMM)

The PC always initiates. Each message starts with a two-byte unsigned little-endian **body length**, excluding the prefix. Offsets below start at the first body byte. Buffer partial reads and consume exactly one body per state transition, retaining coalesced bytes for the next state/framing layer. Abort on EOF, timeout, out-of-order or repeated messages, unknown enum values, wrong length, trailing bytes or invalid points. Read the initial type and version from a fixed-size buffer so an unsupported version can receive ERR_VERSION. Check the allowed length for each state before allocating the rest of the body. An error or rejection is terminal. Discard tentative session keys and user confirmations on abort.

### QR offer (off-wire, mode 1)

The PC displays this JSON object for local scanning or pasting into the phone.

```json
{"v":2,"id":"<pc_device_uuid>","pub_fp_sha256_b64":"<standard padded Base64 SHA-256 of client_id_pub>","qr_secret_b64":"<standard padded Base64 of 32 random bytes>","ips":["<PC IP address>"],"port":49160}
```

Require integer `v=2`, a UUID string for `id`, an array of IP address strings and an integer TCP port in 1..65535 (default 49160). Reject malformed or duplicate required fields. Decode both Base64 fields strictly using the standard padded alphabet and require exactly 32 bytes each. Hash the exact 65-byte uncompressed PC identity point for the fingerprint. UUID, addresses, discovery replies and port are routing/display hints. The PC still opens the connection to the phone.

Generate a fresh 32-byte CSPRNG secret for each offer. Keep the secret off the network and out of discovery, logs and handshake messages. The PC expires its displayed offer after 120 seconds or on cancellation and retires it on success. On import, the phone arms the fingerprint and secret for 120 seconds using a monotonic clock. Keep one current offer per fingerprint. Replacement invalidates the old offer, including pending attempts. At Msg 3 retain the matched offer's identity for the final atomic check at Msg 6.

### Msg 1 — `HS_CLIENT_COMMIT` (PC → phone)

| Offset | Bytes | Field | Encoding |
|---|---:|---|---|
| 0 | 1 | msg_type | 0x01 |
| 1 | 1 | protocol_version | 2 |
| 2 | 1 | pairing_mode | 0 PAIRED_RESUME, 1 QR_PAIR, 2 SAS_PAIR |
| 3 | 1 | transport_mode | 0 STREAM_MULTIPLEX (ADB/RFCOMM), 1 LAN_SPLIT_UDP |
| 4 | 32 | client_commit | SHA-256 of the 189-byte opening specified in Spec 02 §3 |

Body **36 bytes**. Generate the client nonce and ephemeral key before committing. On receiving an initial bounded type-0x01 body with a readable unsupported version (including a legacy v1 hello), send Msg 2 ERR_VERSION and close. Check this discriminator before enforcing the v2-only 36-byte size. A PC requires the v2 message sequence and exact bodies, aborts on ERR_VERSION or a legacy reply, and never retries with v1.

### Msg 2 — `HS_SERVER_HELLO` (phone → PC)

| Offset | Bytes | Field | Encoding |
|---|---:|---|---|
| 0 | 1 | msg_type | 0x02 |
| 1 | 1 | status | 0 OK, 3 ERR_VERSION, 4 ERR_BUSY |
| 2 | 32 | server_nonce | OK only, fresh CSPRNG bytes |
| 34 | 65 | server_eph_pub | OK only, SEC1 uncompressed P-256 |
| 99 | 65 | server_id_pub | OK only, SEC1 uncompressed P-256 |
| 164 | 2 | server_udp_port | OK only, uint16 LE |

Body **166 bytes** on OK or **2 bytes** on error. The phone fixes its nonce, ephemeral key and port once after receiving the commitment. The PC validates both points and requires port zero for STREAM_MULTIPLEX or nonzero for LAN_SPLIT_UDP. Check transport mode against the actual link. Retain these exact values for H.

### Msg 3 — `HS_CLIENT_REVEAL` (PC → phone)

| Offset | Bytes | Field | Encoding |
|---|---:|---|---|
| 0 | 1 | msg_type | 0x03 |
| 1 | 32 | client_nonce | Original client nonce |
| 33 | 65 | client_eph_pub | Original SEC1 uncompressed P-256 ephemeral point |
| 98 | 65 | client_id_pub | Original SEC1 uncompressed P-256 identity point |

Body **163 bytes**. The phone validates both points, recomputes the commitment with the version/modes retained from Msg 1 and compares all 32 bytes in constant time. A mismatch returns Msg 4 ERR_COMMIT and closes immediately. Only after a valid opening:

- Mode 0 requires a pin for this exact client identity, otherwise return ERR_UNPAIRED.
- Mode 1 requires the current unexpired offer with fingerprint SHA-256(client_id_pub), otherwise return ERR_BAD_QR. Supply its 32 raw secret bytes to H.
- Mode 2 requires locally authorized SAS pairing. Compute H and display its six digits immediately. Send Msg 4 without waiting for either user's confirmation.

### Msg 4 — `HS_SERVER_AUTH` (phone → PC)

| Offset | Bytes | Field | Encoding |
|---|---:|---|---|
| 0 | 1 | msg_type | 0x04 |
| 1 | 1 | status | 0 OK, 1 ERR_UNPAIRED, 2 ERR_BAD_QR, 5 ERR_COMMIT |
| 2 | 64 | server_sig | OK only, P1363 signature over the server role label and H |

Body **66 bytes** on OK or **2 bytes** on error. Reconstruct H per Spec 02 §3, including the checked transport and port. In mode 1 the PC uses its own active offer's secret. Verify the server signature and, in mode 0, the exact pinned server identity. Reject a failed identity/signature check. In mode 2 display the SAS only after signature verification, then wait for explicit local confirmation of the matching digits.

### Msg 5 — `HS_CLIENT_FINISH` (PC → phone)

| Offset | Bytes | Field | Encoding |
|---|---:|---|---|
| 0 | 1 | msg_type | 0x05 |
| 1 | 1 | decision | 0 ACCEPT, 1 REJECT_SAS, 2 REJECT_SIG |
| 2 | 64 | client_sig | ACCEPT only, P1363 signature over the client role label and H |

Body **66 bytes** on ACCEPT or **2 bytes** on rejection. The PC sends ACCEPT only after Msg 4 and its pairing-policy checks pass. On rejection, close without storing a pin. The phone verifies the client signature over its own H before accepting.

### Msg 6 — `HS_SERVER_READY` (phone → PC)

| Offset | Bytes | Field | Encoding |
|---|---:|---|---|
| 0 | 1 | msg_type | 0x06 |
| 1 | 1 | decision | 0 READY, 1 REJECT_SIG, 2 REJECT_SAS, 3 ERR_QR_EXPIRED |

Body **2 bytes**. On ACCEPT in Msg 5, reject an invalid client signature with REJECT_SIG. In mode 2 require explicit phone confirmation for this same session or return REJECT_SAS. In mode 1 atomically recheck that the matched offer is current, unexpired and unconsumed, consume it and commit the client pin in one transaction. A stale, replaced or consumed offer returns ERR_QR_EXPIRED. In mode 2 commit the pin before READY. A storage failure aborts the connection. Only a successful phone may send READY followed by its encrypted session `hello`.

### Security invariants

- The fresh hidden 256-bit nonce makes the client opening unpredictable before Msg 2. Collision resistance binds all client fields. A different transcript on each leg leaves about one chance in a million per independent online attempt when users compare all six digits. The maximum probability of a particular code is 2148 / 2³¹ because of the modulo reduction. Allow one in-flight SAS attempt per device and one guess per user authorization. Return ERR_BUSY to concurrent attempts and require a new user action after failure, cancellation or timeout. Never reuse an opening or silently retry. This uses the hash-commitment principle of [RFC 6189 §4.4.1.1](https://www.rfc-editor.org/rfc/rfc6189.html#section-4.4.1.1).
- The QR fingerprint identifies the PC key. Both role signatures bind both identities and ephemeral keys to a transcript containing the secret from the private scan/paste channel. The phone authenticates the PC on Msg 5 and the PC authenticates the holder of the offer and server identity key on Msg 4. Each verifier uses its own local secret. A relayed, unmodified exchange still establishes keys only between the genuine endpoints.
- Pairing mode, transport mode and port are transcript-bound. Mode 0 requires both existing pins. A failed mode or version is terminal. Entering another pairing mode requires a new locally authorized attempt.

## 3. Transition to encrypted session & UDP endpoint binding

1. After sending or receiving READY in the correct state, switch the same connection to encrypted Spec 02 framing with fresh directional keys. Sequence counters start at zero for every (direction, stream_id).
2. Both sides exchange encrypted `hello` (CTRL_JSON on stream 0). The two-byte READY is unauthenticated. The PC MUST receive READY **and** authenticate the phone's subsequent `hello` under this session's phone→PC key before persisting the new server pin, reporting pairing success or starting streams. The phone emits this confirmation only after the Msg 6 acceptance checks and durable commit. A missing or invalid confirmation leaves the tentative PC pin uncommitted.
3. **If `transport_mode == 1 (LAN_SPLIT_UDP)`**:
   - PC binds an ephemeral local UDP socket and sends an encrypted `KEEPALIVE_PING` (`ver_type=0x13, stream_id=0, seq=next_stream0_seq`) to `(phone_ip, server_udp_port)` (retrying every 200 ms up to 2 s until `KEEPALIVE_PONG` arrives).
   - Phone authenticates the UDP `KEEPALIVE_PING` using the active session's `pc_to_phone` key + anti-replay window, binds `(sender_ip, sender_port)` as the session's verified UDP media target, replies with encrypted `KEEPALIVE_PONG`, and transmits encrypted `stream_id=1` audio datagrams (`payload_len <= 1200`) to that bound UDP endpoint!
   - Note: In `LAN_SPLIT_UDP` mode, `stream_id=0` `KEEPALIVE_PING`/`PONG` MAY travel over UDP (while `CTRL_JSON` travels over TCP), sharing the same `stream_id=0` session sequence counter & anti-replay window!
