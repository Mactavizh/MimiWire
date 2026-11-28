# 03 — Transport Layer, PC-Initiated Rule & Queue Expiry Contract

> Status: **FROZEN (v1.0)** · Owner: **Antigravity Architect (Gemini)**

## 1. Golden Rule: PC Always Initiates Connection
To eliminate Windows Firewall inbound blocks/prompts, Windows WinRT Bluetooth SDP registration failures, and multi-adapter routing ambiguity, **the Windows PC is ALWAYS the active client/initiator**, and **the Android phone is ALWAYS the passive listener/responder**:

| Transport | Android (Listener) | Windows PC (Initiator) | Firewall / OS Privilege Impact |
|---|---|---|---|
| **LAN (Wi-Fi / Hotspot)** | Listens on ephemeral or configured TCP control port (default `49160`) + UDP media port (`49161`); responds unicast to PC UDP discovery broadcasts (`49159`). | Sends UDP broadcast probe (`49159`), receives phone unicast reply, initiates outbound TCP control + outbound UDP media punch. | Zero Windows Firewall inbound rules or admin prompts needed (Windows permits outbound + unicast replies to outbound broadcasts by default). |
| **USB — ADB Forward (Primary)** | Listens on local loopback TCP (`127.0.0.1:49160` multiplexing control + media frames). | Detects device serial via existing/bundled `adb`, runs `adb -s <serial> forward tcp:<local_port> tcp:49160`, connects to `127.0.0.1:<local_port>`. | Pure loopback, zero firewall issues, works with no Wi-Fi/router. On exit, removes ONLY its own forward mapping; NEVER calls `adb kill-server`. |
| **USB — RNDIS / NCM (Secondary)** | Standard LAN listener on USB NIC IP. | Detects USB tethered NIC by interface/route inspection (NOT hardcoding `"RNDIS"` name); warns user if Windows switched default internet route onto phone cellular data. | Standard outbound IP. |
| **Bluetooth RFCOMM** | Registers Secure RFCOMM service via `listenUsingRfcommWithServiceRecord("MimiWire", SERVICE_UUID)`. | Connects via Win32 Winsock `AF_BTH` (`32feet.NET` / P/Invoke) using `SERVICE_UUID` (OS resolves SDP channel dynamically; NEVER hardcode RFCOMM channel). | Completely bypasses Windows WinRT `RfcommServiceProvider` SDP & Package Identity bugs! |

- Fixed MimiWire Bluetooth RFCOMM Service UUID: `7b5c9f10-4d3a-4e82-9a1b-6c8f3e2d1a09` (UUIDv4, constant across versions).

## 2. Unified Link Interface (`IMediaLink`)
Session state (keys, epochs, sequence numbers) lives ABOVE `IMediaLink`. Each transport only implements:

```text
interface IMediaLink {
    LinkKind Kind;            // Datagram | Stream
    int MaxPayloadBytes;      // 1200 (UDP) | 4096 (Stream)
    bool TryEnqueueSend(ReadOnlySpan<byte> frame, uint64 deadlineUs, bool isControl);
    event OnFrameReceived(ReadOnlySpan<byte> frame);
    event OnLinkClosed(LinkCloseReason reason);
    LinkStats GetStats();     // rtt_us, tx_dropped_expired, tx_queue_ms, write_block_p99_ms
}
```

## 3. Bounded Queue & Deadline Expiry (Anti-Stutter Law)
Reliable stream transports (TCP/ADB and especially Bluetooth RFCOMM credit-based flow control) WILL block `write()` when radio congestion happens. **Unbounded queuing causes runaway multi-second latency.**

1. Every `StreamLink` MUST use a single dedicated writer thread + bounded ring queue (capacity e.g. `16` audio frames + separate `32`-slot priority queue for control frames).
2. **Control frames (`stream_id == 0`) take priority at the next frame boundary** and are never dropped for staleness. Finish all partial writes of the current prefix/body/tag before selecting another frame; close on unrecoverable partial write.
3. Before calling `write()` on an audio frame, the writer checks `now_us > frame.deadline_us`:
   - Default audio deadline: **30 ms** (LAN/ADB), **60 ms** (Bluetooth RFCOMM).
   - Expired audio frames are **dropped BEFORE entering the OS socket buffer**, incrementing `tx_dropped_expired`.
   - If `tx_dropped_expired` exceeds threshold (e.g., > 5 frames in 2 s), link emits `BackpressureSignal` so sender may step down Opus bitrate or notify diagnostics.
4. Socket tuning:
   - TCP/ADB: `TCP_NODELAY = 1`, small `SO_SNDBUF` (16–32 KB) so OS kernel cannot buffer seconds of stale audio.
   - UDP: Use six-bit DSCP EF (46) or CS4 (32) where permitted. APIs taking the whole traffic-class byte use 0xB8 or 0x80 respectively with ECN zero. Respect the 1200-byte payload limit.
   - Bluetooth RFCOMM: align write chunks to `BluetoothSocket.getMaxTransmitPacketSize()` on Android; full-read loop on both ends to handle partial stream reads & coalesced frames.

## 4. Wi-Fi & Radio Anti-Jitter Requirements
- **Android**: Hold `WifiManager.WifiLock` (`WIFI_MODE_FULL_LOW_LATENCY`) while streaming over LAN, and `WifiManager.MulticastLock` ONLY during active discovery. Release immediately on stop/disconnect.
- **Opus DTX MUST BE DISABLED (`OPUS_SET_DTX(0)`)**: Pace continuously at the selected 5, 10 or 20 ms frame duration, including during silence.

## 5. `ChaosLink` (Mandatory Phase 0/1 Test Link)
In-memory deterministic `IMediaLink` implementation for automated unit & soak testing:
- Configurable: base RTT, jitter distribution (Gaussian + periodic burst spikes), Gilbert-Elliott burst packet loss, packet reordering, stream partial-read fragmentation, and simulated sender/receiver clock drift (`±200 ppm`).
- Seeded PRNG so every regression test is 100% reproducible.
