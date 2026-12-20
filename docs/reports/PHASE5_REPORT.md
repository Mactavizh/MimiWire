# MimiWire Phase 5 (v1.0.0) 终版交付与验收报告

> 验收日期：2026-12-02 · 审查模型：**GPT-6.2-Astra (High)** 3 轮只读审查最终签发 **`v1.0.0 verdict — GO`**  
> 测试硬件：Windows 11 Pro `26300.9974` (x64, MediaTek BT) ⇄ Android test device (Android 17 / API 37, arm64-v8a)

---

## 1. Phase 5 (v1.0.0) 核心交付清单

### 1.1 Stream 4 — 电脑物理麦克风 → 手机实时监听与无阻塞 WAV 内录
- **Windows 物理麦采集与发送**（[WasapiMicCapture.cs](../windows/MimiWire.Core/Audio/WasapiMicCapture.cs)、[MimiWireClientSession.Audio.cs](../windows/MimiWire.Core/Session/MimiWireClientSession.Audio.cs)）：
  - 基于原生 WASAPI COM（`eCapture` + `AUTOCONVERTPCM`）枚举并捕获 48 kHz 立体声电脑物理麦克风，静音段按墙钟补零防断流；独立 `stream_id = 4` 发送管线与 EOS/停流 fail-close 保护；扩展 [Spec 02 §4](specs/02-wire-protocol.md) 动态配置协商至流 1–4。
  - UI 推流期间锁定麦克风下拉防“显 B 采 A”；重启屏障严格等待旧 WASAPI 采集线程真实退出（`_pcCaptureDone`/`_pcMicCaptureDone`）同时保持 UI 停流响应有界。
- **Android 独立监听与无阻塞 WAV 内录**（[PlaybackEngine.kt](../android/app/src/main/java/com/mimiwire/app/audio/PlaybackEngine.kt)、[WavRecorder.kt](../android/app/src/main/java/com/mimiwire/app/audio/WavRecorder.kt)、[MimiWireServer.kt](../android/app/src/main/java/com/mimiwire/app/net/MimiWireServer.kt)）：
  - Stream 2 与 Stream 4 各自独立运行 `PlaybackEngine`，启动前即注入初始静音态防首帧漏音，打开失败时主动向 PC 回发 `stream_stop`；两者共享进程级 `globalClosingPlaybacks` 与 `rootCaptureActive` 防回环互斥保护。
  - `WavRecorder` 采用预分配无锁单生产者队列 + 后台写入线程录制 48 kHz 16-bit 立体声 WAV（2 GiB RIFF 上限保护，正常停止时 `fd.sync()` 回填长度），并在 `MimiWireService.onCreate()` 自动调用 `WavRecorder.recoverInterruptedRecordings` 修复因系统强杀残留的零长度 WAV（通过 `activePaths` 集合杜绝触碰正在录制的文件）。

### 1.2 多传输通道先探后切快速切换（Fast Transport Switch）
- [MimiWireClientSession.cs](../windows/MimiWire.Core/Session/MimiWireClientSession.cs) 新增 `SwitchTransportAsync`：
  - 断链前先做目标通道可达性预检（ADB 在线校验、蓝牙配对校验、RNDIS 经 `RndisDetector.ResolveRndisAddress` 解析精确 IPv4 路由直连、蓝牙豁免 TCP 端口校验），预检失败时保持当前音频连接完全不断。
  - 切换后使用全新 ECDH 会话密钥重连；自动恢复 Stream 2/4 严格绑定**原认证手机指纹**与**停止代次（`_pcAudioStopEpoch`/`_pcMicStopEpoch`）**，并在每次异步等待后于 `_sync` 锁内复检，彻底杜绝将电脑麦泄漏给另一台已配对手机或撤销用户在切换中点击的“停止全部音频”；Stream 3 手机麦切换后一律保持关闭。

### 1.3 实时诊断曲线、诊断包导出与 Windows 开机自启
- **实时图表与安全导出**（[MainWindow.Phase5.cs](../windows/MimiWire.App/MainWindow.Phase5.cs)）：原生 `Canvas` + `Polyline` 实时绘制 60 秒缓冲水位（实际 vs 目标）与 RTT/抖动曲线；一键导出最近 5 份活跃 `.jsonl` 与脱敏 `snapshot.json`（显式清除 `SasCode = null`）为 `.zip` 诊断包。
- **开机自启**（[StartupManager.cs](../windows/MimiWire.App/StartupManager.cs)、[App.xaml.cs](../windows/MimiWire.App/App.xaml.cs)）：通过当前用户 HKCU `Run` 注册表项支持免 UAC 开机自启 `--minimized` 静默常驻托盘。

---

## 2. 自动化构建、单元测试、干净环境与真机验收数据

| 验收维度 | 执行目标 / 场景 | 实测结果 |
|---|---|---|
| **Windows 构建与单测** | `MimiWire.sln` Release x64 + `MimiWire.Core.Tests.exe` | **0 警告 0 错误**，全部 **21 组单测 100% PASS**（含 Stream 4 加密/热切/EOS/指标与 LAN→RNDIS 新密钥切换） |
| **Android 单测与 Release 构建** | `gradlew testDebugUnitTest assembleDebug assembleRelease` | **0 Kotlin 警告 / 0 错误**，**27 项单测全过**，`lintVitalRelease` 通过，R8 保留 `RootSubmixDaemon.main` 与全部 16 个 `NativeCore` JNI 方法，零 `CommandReceiver` |
| **真机四路全双工并发（Stream 1+2+3+4）** | `Android test device` 同时跑手机媒体 + 电脑声音 + 手机真实麦 + 电脑麦 | **`P5_4STREAM_EXIT=0`**：Stream 1 `989` 包 / Stream 3 麦 `952` 包 / Stream 2 & 4 `ActiveAudible`、**`0` 欠载、`0.20%` PLC、RTT `2.0–10.1 ms`**、四路独立 JSONL `stream1=9, stream2=9, stream3=9, stream4=9`、`0` 残留 `49160` 映射 |
| **真机 Stream 4 实时 WAV 录制校验** | 推流中 `stream4_record_start` → 4s → `stream4_record_stop` 拉取实机 WAV | `pc-mic-1796216577601.wav`（`506,924` B）：`RIFF/WAVE/fmt/data` 完整，`48000 Hz / 2 ch / 16-bit PCM`，`dataSize=506880`（`exactMatch=True`），实测 **`-12.11 dBFS`** |
| **v1.0.0 便携包与签名 Release APK** | `scripts/package_release.ps1 -Version "1.0.0"` + 干净独立环境双烟测 | Windows 便携 ZIP **`94.71 MB`**（`V100_CLEAN_SMOKE_EXIT=0`, `V100_CLEAN_TRAY_EXIT=0`, 托管堆 `1.03 -> 0.44 MiB`）；Android 签名 Release APK **`2.84 MB`**（`apksigner verify` 与全部 3 个 `.so` `0x4000` 16 KB 对齐校验通过） |

---

## 3. GPT-6.2-Astra (High) v1.0.0 终审闭环

**GPT-6.2-Astra (High)** 对 Phase 5 (v1.0.0) 执行了 3 轮只读终审（`change_id = P5-dual-review-final`），检出的 **4 项 P0** 与 **7 项 P1** 全部闭环并获 **`v1.0.0 verdict — GO.`**：
1. **P0 #1 & #2**：`SwitchTransportAsync` 仅在认证指纹一致时恢复 Stream 2/4，并将目标 `expectedConnection` 与 `stopEpoch` 传入 `StartPcSenderAsync` 在每次等待后于 `_sync` 锁内复检；
2. **P0 #3**：`SwitchTransportAsync` 仅对 LAN/RNDIS 校验 TCP 端口 `1..65535`，WinUI 蓝牙快切恢复正常；
3. **P0 #4**：新增 `WavRecorder.recoverInterruptedRecordings` 在服务启动时修复异常强杀残留的零长度 WAV，并用 `activePaths` 避免干扰正在录制的文件；
4. **P1 #1–#7**：RNDIS 预检直接返回验证通过的精确 IPv4 字面量拨号、推流中锁定电脑麦选择、Android `playback_unavailable` 同步回发 `stream_stop`、控制队列满停流 fail-close、启动前预置 `initialMuted`、分离 WASAPI 真实退出屏障，以及诊断导出清除 `SasCode`。
