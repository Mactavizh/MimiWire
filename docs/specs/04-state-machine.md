# 04 — Orthogonal Session, Permission & Audio State Machine

> Status: **FROZEN (v1.0)** · Owner: **Antigravity Architect (Gemini)**  
> Both Windows and Android MUST model these 5 dimensions independently (never collapse permission loss into "disconnected").

## 1. Pairing State (`PairingState`)
- `Unpaired` → `PairingPending` (QR token scanned OR 6-digit SAS shown) → `Paired` (ECDSA pubkey fingerprint persisted locally)
- `Revoked`: User deleted paired device on either side; immediately tears down link and clears stored key.

## 2. Transport Link State (`LinkState`)
- `Idle` → `Discovering` → `Connecting` → `Handshaking` (ECDH + identity verify + `hello`) → `Connected`
- `Degraded`: Connected, but `tx_dropped_expired` or packet loss exceeds threshold (UI shows amber link badge).
- `Reconnecting`: Link dropped unexpectedly; PC runs bounded exponential backoff (`0.5s, 1s, 2s, 4s, max 5s`). On reconnect, fresh ECDH handshake runs automatically if paired.
- `Disconnected`: User stopped or unrecoverable error.

## 3. Capture Authorization State (`CaptureAuthState`, Android-side per capture mode)
- **Standard App Mode (`MediaProjection`)**:
  - `NotRequested` → `AwaitingUserConsent` → `Authorized`
  - `RevokedBySystem` (triggered by `MediaProjection.Callback.onStop()` on lock screen, status chip stop, incoming call, or OS reclaim):
    - Android immediately stops `AudioRecord`, sends `stream_state(stream_id=1, state="waiting_auth", detail="projection_stopped")`, and keeps the transport link alive!
    - Windows UI displays **"等待手机重新授权（手机可能已锁屏或停止共享）"** — NEVER misreports as network failure.
- **Root / ADB Shell Pro Mode (Optional, Moto edge s / OnePlus 13T)**:
  - `RootUnavailable` | `ShellDaemonStarting` | `AuthorizedPersistent` (survives screen lock, zero consent popup, optional phone speaker auto-mute via `REMOTE_SUBMIX`).
- **Microphone Capture (`RECORD_AUDIO`)**:
  - Separate from `MediaProjection`! `NotGranted` | `Granted` | `DeniedPermanent` (link to system App Settings).

## 4. Per-Stream Flow State (`StreamFlowState`, independent for streams `1..4`)
- `Off`
- `WaitingAuth` (stream enabled by user, waiting for Android consent/permission)
- `Starting` (`stream_start` sent, initializing codec/audio device)
- `ActiveSilent` (capture running, RMS < -72 dBFS for > 2s; UI displays **"捕获已启动，当前未检测到声音"** + test-tone troubleshooting hint)
- `ActiveAudible` (real audio flowing)
- `ErrorRecoverable` (e.g., temporary audio focus interruption)
- `ErrorActionRequired` (e.g., Windows virtual mic endpoint unplugged -> NEVER fallback to speakers!)

## 5. Audio Output Endpoint State (`OutputEndpointState`, Windows & Android)
- `Ready` (device opened at 48 kHz stereo)
- `FollowingDefault` (Windows `IMMNotificationClient` automatically switches when OS default changes)
- `EndpointMissing` (specifically when user selected an explicit Endpoint ID such as `CABLE Input` and it was removed/disabled -> stops playback, emits `stream_stop(reason="endpoint_lost")`, shows UI prompt to re-select).

## 6. Mandatory Transition Rules
1. `StopStream(id)` MUST be idempotent and complete in `< 200 ms`.
2. When `LinkState` enters `Disconnected`, all active capture sources MUST stop and release Android FGS wake/WiFi locks within `500 ms` (zero battery drain when idle).
3. Reconnecting transport after `MediaProjection` was revoked MUST NOT attempt to reuse an old `MediaProjection` Intent token (forbidden on Android 14–17); it MUST transition stream `1` to `WaitingAuth` and prompt user cleanly.
