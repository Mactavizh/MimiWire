# 05 — Telemetry JSONL Schema, Presets & Non-Goals Contract

> Status: **FROZEN (v1.0)** · Owner: **Antigravity Architect (Gemini)**

## 1. Unified JSONL Telemetry Schema (Both PC & Android)
Both clients write line-delimited JSON logs (`*.jsonl`) during active sessions so automated acceptance scripts can objectively evaluate 30-minute soak tests without subjective listening alone.

### Periodic Metric Record (emitted every `1000 ms` per active stream)
```json
{
  "ts_utc": "2026-11-27T14:30:01.123Z",
  "side": "pc",
  "event": "metrics",
  "session_id": "a1b2c3d4",
  "transport": "lan_udp",
  "stream_id": 1,
  "cfg_epoch": 1,
  "rtt_ms": 3.4,
  "jitter_ms": 2.1,
  "target_buf_ms": 35.0,
  "actual_buf_ms": 34.6,
  "drift_ppm": -42.5,
  "resample_ratio": 0.999957,
  "rx_packets": 100,
  "rx_late_packets": 0,
  "rx_lost_packets": 0,
  "red_recovered": 0,
  "plc_frames": 0,
  "underruns": 0,
  "overruns": 0,
  "tx_dropped_expired": 0,
  "tx_write_block_p99_ms": 0.4,
  "auth_failures": 0,
  "replays_dropped": 0,
  "peak_l_dbfs": -12.4,
  "peak_r_dbfs": -11.9
}
```

### Discrete Lifecycle Event Record
```json
{
  "ts_utc": "2026-11-27T14:30:15.002Z",
  "side": "android",
  "event": "state_change",
  "category": "capture_auth",
  "from": "Authorized",
  "to": "RevokedBySystem",
  "detail": "MediaProjection.Callback.onStop (screen_locked)"
}
```

## 2. Settings & Presets JSON Schema (Versioned `v: 1`)
```json
{
  "v": 1,
  "active_preset": "balanced",
  "presets": {
    "ultra_low_latency": {
      "label": "超低延迟（游戏/语音）",
      "codec": "opus",
      "opus_app": "restricted_lowdelay",
      "frame_ms_lan": 10,
      "frame_ms_usb": 5,
      "frame_ms_bt": 20,
      "bitrate_kbps": 112,
      "red_depth_udp": 1,
      "buffer_mode": "adaptive",
      "target_buf_ms": 20,
      "max_buf_ms": 60,
      "dtx": false
    },
    "balanced": {
      "label": "均衡推荐（视频/日常）",
      "codec": "opus",
      "opus_app": "audio",
      "frame_ms_lan": 10,
      "frame_ms_usb": 10,
      "frame_ms_bt": 20,
      "bitrate_kbps": 160,
      "red_depth_udp": 1,
      "buffer_mode": "adaptive",
      "target_buf_ms": 40,
      "max_buf_ms": 120,
      "dtx": false
    },
    "hi_fi": {
      "label": "高保真音乐",
      "codec": "opus",
      "opus_app": "audio",
      "frame_ms_lan": 20,
      "frame_ms_usb": 20,
      "frame_ms_bt": 20,
      "bitrate_kbps": 320,
      "red_depth_udp": 1,
      "buffer_mode": "adaptive",
      "target_buf_ms": 60,
      "max_buf_ms": 160,
      "dtx": false
    },
    "uncompressed_pcm": {
      "label": "未压缩 PCM（有线/强 Wi-Fi）",
      "codec": "pcm16",
      "frame_ms_lan": 5,
      "frame_ms_usb": 5,
      "allowed_transports": ["usb_adb", "usb_rndis", "lan_udp"],
      "red_depth_udp": 0,
      "buffer_mode": "adaptive",
      "target_buf_ms": 30,
      "max_buf_ms": 80
    },
    "bt_stable": {
      "label": "蓝牙抗卡顿",
      "codec": "opus",
      "opus_app": "audio",
      "frame_ms_bt": 20,
      "bitrate_kbps": 112,
      "red_depth_udp": 0,
      "buffer_mode": "adaptive",
      "target_buf_ms": 100,
      "max_buf_ms": 240,
      "dtx": false
    }
  },
  "custom": {
    "codec": "opus",
    "opus_app": "audio",
    "frame_ms": 10,
    "bitrate_kbps": 160,
    "red_depth_udp": 1,
    "buffer_mode": "adaptive",
    "target_buf_ms": 40,
    "max_buf_ms": 120,
    "gain_db": 0.0,
    "limiter_enabled": true
  }
}
```
> Note: All numeric preset defaults above are initial baselines subject to Phase 0/1 empirical calibration on Moto edge s (`XT2125-4`) & OnePlus 13T. UI MUST display **measured RTT + actual buffer latency** rather than misleading theoretical numbers.

## 3. Explicit Non-Goals (Scope Guardrails for All Codex Workers)
- NO multi-phone simultaneous mixing (1 active phone session at a time).
- NO 5.1 / 7.1 surround channels (strictly stereo 48 kHz).
- NO screen mirroring or video streaming.
- NO cloud relay / WAN NAT traversal (strictly local LAN / USB / Bluetooth).
- NO plugin / scripting engine.
- NO unsigned custom Windows kernel virtual audio driver (use WHQL-signed external drivers like VB-Cable via `VirtualMicSink`).
- NO claim of bypassing Android DRM or carrier voice-call restrictions in non-root mode.
