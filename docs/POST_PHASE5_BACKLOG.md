# MimiWire Post-Phase 5 改进清单（Backlog）

> 状态：**#1、#2 已于 v1.1.0 全部交付验收（GPT-6.2-Astra GO）；#3 双端消费级 UI/UX 全面重构已启动设计构思，待定稿后于 v2.0 实施**  
> 来源：Phase 2 (v0.2) & Phase 4 (v0.4) 真机实测用户反馈

## 1. [已完成 · v1.1.0] 双向音频传输时“静音源设备声音”失效
- **交付摘要**（详见 [V1_1_REPORT.md](V1_1_REPORT.md)）：
  - **Android 17 端**：改用路由无关的 `AudioManager.adjustStreamVolume(STREAM_MUSIC, ADJUST_MUTE / ADJUST_UNMUTE, 0)` + 同步确认热切 `PlaybackEngine(USAGE_ASSISTANT)`（Android 17 `STREAM_ASSISTANT(11)` 独立音量组），并补齐 Android 17 `AS.HardeningEnforcer` 静默/抛异常防护、OEM 别名回滚与 v1.0 旧记录显式确认恢复。
  - **Windows 11 端**：新增 `PcSpeakerMuteController`（`IAudioEndpointVolume::SetMute` 静音扬声器且 `VAD\Process_Loopback` 100% 满幅采集），配备跨进程独占锁、崩溃恢复日志、设备热插拔自动重试与双向同端点冲突护栏。

## 2. [已完成 · v1.1.0] 接收端应用内独立传输音量调节
- **交付摘要**（详见 [V1_1_REPORT.md](V1_1_REPORT.md)）：
  - **Windows 端**：Stream 1 与 Stream 3 接入 `0%–200%` 实时音量滑块、松手持久化（兼容 v1.0 `settings.json`）与 `0.85` 拐点 `tanh` 软限幅。
  - **Android 端**：Stream 2 与 Stream 4 接入 `0%–200%` 实时音量滑块、松手持久化与 `tanh` 软限幅（`WavRecorder` 保持增益/静音前 0 dB 干净录制）。

## 3. [待实施 · v2.0] 双端消费级 UI/UX 全面重构（脱离“开发控制台”观感）
- **用户实测反馈（2026-12-02）**：当前 Windows WinUI 3 与 Android MD3 界面偏重工程开发态与调试控制台风格，尚不像面向普通用户的成品消费级应用。
- **待重构方向（Phase 5 全功能收官后与 #1、#2 一并落地）**：
  - **信息分层与去噪**：主页聚焦“一键连接设备 + 核心音频流开关 + 直观音量滑块 + 静音源设备开关”，将技术参数（`cfg_epoch`、原始 JSON/端点状态枚举、诊断指标等）收纳至独立的“高级/诊断”二级面板。
  - **视觉与交互打磨**：Windows 端采用更精致的 WinUI 3 Fluent Design 卡片层级、图标化连接方式切换与引导空状态；Android 端采用清爽的 Material 3 Expressive 视觉布局、大触控主控卡片与更友好的首次配对/权限引导流程。

