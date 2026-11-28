# 07 — Pre-Encryption Handshake Wire Framing & LAN Discovery Contract

> Status: **FROZEN (v1.0)** · Owner: **Antigravity Architect (Gemini)**  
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

## 2. Pre-Encryption Handshake Envelope (`TCP Port 49160` or `Bluetooth RFCOMM`)
Immediately after connecting (before switching to encrypted Spec 02 framing), PC (Client) and Phone (Server) exchange up to 4 binary messages, each prefixed with a **`uint16 LE` body length** (excluding the 2 prefix bytes):

### Message 1 — `HS_CLIENT_HELLO` (PC → Phone)
| Offset | Size | Field | Value / Notes |
|---|---|---|---|
| 0 | 1 | `msg_type` | `0x01` |
| 1 | 1 | `protocol_version` | `0x01` |
| 2 | 1 | `pairing_mode` | `0=PAIRED_RESUME`, `1=QR_PAIR`, `2=SAS_PAIR` |
| 3 | 1 | `transport_mode` | `0=STREAM_MULTIPLEX` (ADB/BT), `1=LAN_SPLIT_UDP` |
| 4 | 32 | `client_nonce` | CSPRNG 32 bytes |
| 36 | 65 | `client_eph_pub` | SEC1 uncompressed P-256 (`0x04 \|\| X \|\| Y`) |
| 101 | 65 | `client_id_pub` | SEC1 uncompressed P-256 long-term identity key |
| 166 | 0 or 16 | `qr_token` | 16 raw bytes iff `pairing_mode == 1`, else omitted |

- Exact body size: `166` bytes (modes 0/2) or `182` bytes (mode 1).

### Message 2 — `HS_SERVER_HELLO` (Phone → PC)
| Offset | Size | Field | Value / Notes |
|---|---|---|---|
| 0 | 1 | `msg_type` | `0x02` |
| 1 | 1 | `status` | `0=OK`, `1=ERR_UNPAIRED`, `2=ERR_BAD_QR`, `3=ERR_VERSION`, `4=ERR_BUSY` |
| 2 | 32 | `server_nonce` | Present iff `status == 0` |
| 34 | 65 | `server_eph_pub` | SEC1 uncompressed P-256 |
| 99 | 65 | `server_id_pub` | SEC1 uncompressed P-256 |
| 164 | 64 | `server_sig` | Raw P1363 `r \|\| s` ECDSA-P256-SHA256 over `"MimiWire-v1-ServerSig" \|\| H` |
| 228 | 2 | `server_udp_port` | `uint16 LE` (`0` if `STREAM_MULTIPLEX`, else e.g. `49161`) |

- Exact body size: `2` bytes on error, `230` bytes when `status == 0`.
- `H = SHA-256(transcript)` strictly follows `02-wire-protocol.md` §3.

### Message 3 — `HS_CLIENT_FINISH` (PC → Phone)
- PC verifies `server_sig` (and pinned `server_id_pub` in mode 0, or SAS match confirmation in mode 2).
| Offset | Size | Field | Value / Notes |
|---|---|---|---|
| 0 | 1 | `msg_type` | `0x03` |
| 1 | 1 | `decision` | `0=ACCEPT`, `1=REJECT_SAS`, `2=REJECT_SIG` |
| 2 | 64 | `client_sig` | Present iff `decision == 0`: raw P1363 ECDSA-P256-SHA256 over `"MimiWire-v1-ClientSig" \|\| H` |

- Exact body size: `66` bytes (`ACCEPT`) or `2` bytes (reject).

### Message 4 — `HS_SERVER_READY` (Phone → PC)
- Phone verifies `client_sig` (and confirms user accepted SAS in mode 2).
| Offset | Size | Field | Value / Notes |
|---|---|---|---|
| 0 | 1 | `msg_type` | `0x04` |
| 1 | 1 | `decision` | `0=READY`, `1=REJECT_SIG`, `2=REJECT_SAS` |

- Exact body size: `2` bytes.

## 3. Transition to Encrypted Session & UDP Endpoint Binding
1. Immediately after `HS_SERVER_READY(0)`, both sides derive the 72-byte HKDF-SHA256 key schedule (`02-wire-protocol.md` §3) and switch the TCP stream to encrypted Spec 02 Stream Framing (`uint16 LE total_len + 16B header + ciphertext + 16B GCM tag`), with sequence counters starting at `0` for every `(direction, stream_id)`.
2. Both sides exchange encrypted `hello` (`CTRL_JSON`, `stream_id=0`).
3. **If `transport_mode == 1 (LAN_SPLIT_UDP)`**:
   - PC binds an ephemeral local UDP socket and sends an encrypted `KEEPALIVE_PING` (`ver_type=0x13, stream_id=0, seq=next_stream0_seq`) to `(phone_ip, server_udp_port)` (retrying every 200 ms up to 2 s until `KEEPALIVE_PONG` arrives).
   - Phone authenticates the UDP `KEEPALIVE_PING` using the active session's `pc_to_phone` key + anti-replay window, binds `(sender_ip, sender_port)` as the session's verified UDP media target, replies with encrypted `KEEPALIVE_PONG`, and transmits encrypted `stream_id=1` audio datagrams (`payload_len <= 1200`) to that bound UDP endpoint!
   - Note: In `LAN_SPLIT_UDP` mode, `stream_id=0` `KEEPALIVE_PING`/`PONG` MAY travel over UDP (while `CTRL_JSON` travels over TCP), sharing the same `stream_id=0` session sequence counter & anti-replay window!
