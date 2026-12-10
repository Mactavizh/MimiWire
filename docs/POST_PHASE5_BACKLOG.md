# MimiWire Post-Phase 5 改进清单（Backlog）

> 状态：**#1、#2 已于 v1.1.0 交付；#3 双端消费级 UI/UX 全面重构已于 v2.0.0 全部交付验收（GPT-6.2-Astra GO）**  
> 来源：Phase 2 (v0.2) & Phase 4 (v0.4) 真机实测用户反馈

## 1. [已完成 · v1.1.0] 双向音频传输时“静音源设备声音”失效
- **交付摘要**（详见 [reports/V1_1_REPORT.md](reports/V1_1_REPORT.md)）：
  - **Android 17 端**：改用路由无关的 `AudioManager.adjustStreamVolume(STREAM_MUSIC, ADJUST_MUTE / ADJUST_UNMUTE, 0)` + 同步确认热切 `PlaybackEngine(USAGE_ASSISTANT)`（Android 17 `STREAM_ASSISTANT(11)` 独立音量组），并补齐 Android 17 `AS.HardeningEnforcer` 静默/抛异常防护、OEM 别名回滚与 v1.0 旧记录显式确认恢复。
  - **Windows 11 端**：新增 `PcSpeakerMuteController`（`IAudioEndpointVolume::SetMute` 静音扬声器且 `VAD\Process_Loopback` 100% 满幅采集），配备跨进程独占锁、崩溃恢复日志、设备热插拔自动重试与双向同端点冲突护栏。

## 2. [已完成 · v1.1.0] 接收端应用内独立传输音量调节
- **交付摘要**（详见 [reports/V1_1_REPORT.md](reports/V1_1_REPORT.md)）：
  - **Windows 端**：Stream 1 与 Stream 3 接入 `0%–200%` 实时音量滑块、松手持久化（兼容 v1.0 `settings.json`）与 `0.85` 拐点 `tanh` 软限幅。
  - **Android 端**：Stream 2 与 Stream 4 接入 `0%–200%` 实时音量滑块、松手持久化与 `tanh` 软限幅（`WavRecorder` 保持增益/静音前 0 dB 干净录制）。

## 3. [已完成 · v2.0.0] 双端消费级 UI/UX 全面重构（脱离“开发控制台”观感）
- **交付摘要**（详见 [reports/V2_0_REPORT.md](reports/V2_0_REPORT.md) 与 [UI_REDESIGN_SPEC.md](UI_REDESIGN_SPEC.md)）：
  - **信息分层与去噪**：双端主页统一聚焦连接状态大卡、四路音频核心开关与独立音量滑块，预设与实时诊断独立分页（原生刷新率平滑波形与图表），首次启动内置 3 步使用引导。
  - **视觉、动效与日常细节打磨**：Windows 11 端落地多背景材质、三档深色对比度、全控件 5 档强调色、圆角与灵动动效、纯 Win32 托盘与声波状态图标、原生 C 启动器清爽便携目录及合规 VB-Cable 一键安装/卸载助手；Android 17 端落地悬浮胶囊底栏、预测性返回与惯性越界回弹、扫码等比校正、Root 冷启动探测与柔和提示条、全新扁平三层自适应矢量图标与 Material You 单色主题图标。

