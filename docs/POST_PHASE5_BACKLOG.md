# MimiWire Post-Phase 5 改进清单（Backlog）

> 状态：**已归档，待 Phase 5 (v1.0) 全部开发完成后统一实施**  
> 来源：Phase 2 (v0.2) 真机实测用户反馈（2026-12-01）

## 1. 双向音频传输时“静音源设备声音”失效
- **用户实测现象**：双向音频（Stream 1 + Stream 2）或单向推送时，“静音源设备声音”选项未生效。
- **初步根因线索（待 Phase 5 后统一深挖与验证）**：
  - **Android 端（手机 → 电脑，Stream 1）**：当前 [MimiWireService.kt](../android/app/src/main/java/com/mimiwire/app/service/MimiWireService.kt) 中 `applyVolume()` 在 `MimiWireRuntime.stream2Active == true` 时主动跳过静音（`shouldMute = mute && !MimiWireRuntime.stream2Active`），避免把同样走 `STREAM_MUSIC` 的 Stream 2 一起静音；同时需在 Android 17（一加 13T ColorOS / Moto `XT2125-4`）实测“将本机外放静音但保持 `AudioPlaybackCapture` 采集非零”的正确音频属性隔离方案（例如 Stream 2 改走独立 `USAGE` 或利用 Root / `AudioManager` 独立路由）。
  - **Windows 端（电脑 → 手机，Stream 2）**：目前仅有 Win11 进程排除 Loopback 采集，尚未提供“推送电脑声音到手机时静音本机扬声器（但不静音 Loopback 捕获）”的源端静音开关及 WASAPI 静音隔离实现（例如通过默认播放设备 / 虚拟静音端点或 per-session 衰减，并确保退出/断连 100% 恢复原音量）。

## 2. 接收端应用内独立传输音量调节
- **用户实测现象**：当前输出端声音完全且只能由输出设备自身的系统媒体音量控制，无法在 MimiWire 内单独调节接收到的音频流音量。
- **待实现目标**：
  - **Windows 端接收（Stream 1 手机媒体 / Stream 3 手机麦克风）**：Core 层已具备 `SetLocalVolume(gain)`、`SetMicVolume(gain)` 与 DSP `gain_db` / 软限幅器能力，待在 WinUI 3 主页对应路由卡上暴露直观的实时音量滑块（0%–200% 或 dB 标尺，与静音开关联动并持久化）。
  - **Android 端接收（Stream 2 电脑声音 / 后续 Stream 4 电脑麦克风）**：在 `PlaybackEngine` / `CoreReceiver` 侧接入实时增益控制（与防削波限幅器联动），并在 MD3 对应卡片提供应用内独立音量滑块与记忆持久化，无需改动系统媒体总音量即可平衡多路混音。

## 3. 双端消费级 UI/UX 全面重构（脱离“开发控制台”观感）
- **用户实测反馈（2026-12-02）**：当前 Windows WinUI 3 与 Android MD3 界面偏重工程开发态与调试控制台风格，尚不像面向普通用户的成品消费级应用。
- **待重构方向（Phase 5 全功能收官后与 #1、#2 一并落地）**：
  - **信息分层与去噪**：主页聚焦“一键连接设备 + 核心音频流开关 + 直观音量滑块 + 静音源设备开关”，将技术参数（`cfg_epoch`、原始 JSON/端点状态枚举、诊断指标等）收纳至独立的“高级/诊断”二级面板。
  - **视觉与交互打磨**：Windows 端采用更精致的 WinUI 3 Fluent Design 卡片层级、图标化连接方式切换与引导空状态；Android 端采用清爽的 Material 3 Expressive 视觉布局、大触控主控卡片与更友好的首次配对/权限引导流程。

