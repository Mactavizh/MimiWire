# MimiWire v1.1.0 交付与验收报告

> 验收日期：2026-12-03 · 审查模型：**GPT-6.2-Astra (High)** 多轮只读深度审查最终签发 **`v1.1 verdict — GO`**  
> 测试硬件：Windows 11 Pro `26300.9974` (x64) ⇄ Android test device (Android 17 / API 37, arm64-v8a)<br>
> 范围说明：落地 [POST_PHASE5_BACKLOG.md](POST_PHASE5_BACKLOG.md) 第 1 项（双向源端静音修复）与第 2 项（双端接收端独立音量调节）；第 3 项（双端消费级 UI/UX 全面重构）保留至下一独立里程碑（v2.0）。

---

## 1. 实机根因探针与核心架构方案

### 1.1 Windows 11 源端静音（Stream 2 电脑声音 → 手机）
- **Win11 Build `26300` 实机探针结论**：
  - `IAudioEndpointVolume::SetMute(TRUE)` 静音默认输出扬声器时，`VAD\Process_Loopback` 仍保持 **100% 满幅采集**（`rms = 0.17674` vs 基线 `0.17668`）；
  - 逐会话 `ISimpleAudioVolume::SetMute(TRUE)` 会将 `Process_Loopback` 输出归零（`0.00000`）。
- **核心落地（[PcSpeakerMuteController.cs](../windows/MimiWire.Core/Audio/PcSpeakerMuteController.cs)、[WasapiEndpointMuteBackend.cs](../windows/MimiWire.Core/Audio/WasapiEndpointMuteBackend.cs)、[MimiWireClientSession.Audio.cs](../windows/MimiWire.Core/Session/MimiWireClientSession.Audio.cs)）**：
  - **跨进程/跨会话独占日志锁**：使用 `FileShare.None` + `FileOptions.DeleteOnClose` 独占锁文件保护 `pending_pc_mute.json`（无线程亲和性隐患，进程崩溃由内核瞬间自动释放）。
  - **先落盘后静音 & 失败永不丢账**：每次实机端点静音（含 ephemeral 设置会话）均强制原子落盘恢复日志；启动恢复直接读盘（仅 `FileNotFoundException`/`DirectoryNotFoundException` 视为无日志），未解决的恢复与设备拔出状态保留日志并在 `OnDeviceAdded`/`OnDeviceStateChanged(Active)` 自动重试；清理失败时按“删除 → 原子墓碑 → 原地覆写墓碑”三级兜底。
  - **双向同端点冲突护栏**：若双向传输时 Stream 1 与 Stream 2 共用同一物理默认扬声器，自动暂停硬件静音并展示清晰提醒（`PcSourceMuteConflictsWithStream1`）；一旦 Stream 1 本地静音或切至耳机/副声卡，自动接管扬声器静音；停流/迁移恢复失败时通过 `PcSpeakerRestorePending` 显式透出。
  - **UI 与退出异常隔离**：主窗口设置保存失败不逃逸 UI 线程，且 `App.ExitApplicationAsync()` 保证 `Session.DisposeAsync()` 必定执行复原扬声器。

### 1.2 Android 17 双向源端静音隔离（Stream 1 手机媒体 → 电脑）
- **Android 17（`Android test device` / API 37）实机探针结论**：
  - 查明双向静音失效的两重根因：① 原逻辑在 `stream2Active` 时主动跳过静音；② Android 17 新增 **`AS.HardeningEnforcer`** 在无前台/无 WIU 时静默丢弃 `setStreamVolume`（不抛异常），且 `throw` 测试模式会抛出 `IllegalStateException`。
  - 实测确认 Android 17 启用 `streamAssistantNotAliasedToMusic: true`，`AudioAttributes.USAGE_ASSISTANT`（`STREAM_ASSISTANT(11)`）隶属 `STRATEGY_MEDIA`（完美跟随外放/耳机/蓝牙路由）且与 `STREAM_MUSIC` 音量组完全独立。
- **核心落地（[SourceMuteCoordinator.kt](../android/app/src/main/java/com/mimiwire/app/service/SourceMuteCoordinator.kt)、[PlaybackEngine.kt](../android/app/src/main/java/com/mimiwire/app/audio/PlaybackEngine.kt)、[MimiWireServer.kt](../android/app/src/main/java/com/mimiwire/app/net/MimiWireServer.kt)、[MimiWireService.kt](../android/app/src/main/java/com/mimiwire/app/service/MimiWireService.kt)）**：
  - **路由无关的 `ADJUST_MUTE` / `ADJUST_UNMUTE`**：仅翻转 `STREAM_MUSIC` 静音位，绝不改写任何输出设备的音量索引（无论拔插静音耳机、蓝牙耳机或切换外放，各设备原始音量均完整保留），从根源消除跨路由误恢复竞态。
  - **同步确认的 `USAGE_ASSISTANT` 热切隔离**：`MimiWireServer` 在 `guard` 锁内发布隔离请求并经 `PlaybackEngine.setIsolateFromMusicSync()` 同步确认全部活跃渲染轨完成无缝切轨后才允许静音 `STREAM_MUSIC`；双向模式下对 OEM 别名（含“先单向静音后启动回放”场景）实时回滚。
  - **Android 17 加固与 v1.0 升级保护**：捕获 `SecurityException` 与 `IllegalStateException`、回读校验防静默丢弃、跳过已静音/零音量流所有权；对旧版 v1.0 遗留的无路由 `pending_restore_volume` 永不自动覆盖静音耳机，界面提供“恢复当前设备音量 / 清除旧记录”显式用户确认按钮。

### 1.3 双端接收端独立音量（`0%–200%`）与软限幅
- **Windows 端（[AudioOutputPump.cs](../windows/MimiWire.Core/Audio/AudioOutputPump.cs)、[AudioPresets.cs](../windows/MimiWire.Core/Config/AudioPresets.cs)、[MainWindow.xaml](../windows/MimiWire.App/MainWindow.xaml)）**：
  - Stream 1（手机媒体）与 Stream 3（手机麦克风）新增 `0%–200%` 实时滑块，拖拽零磁盘 IO、松手/失焦/关闭持久化至 `settings.json`（完全向下兼容 v1.0 配置），托盘销毁重建窗口自动同步。
  - `0.85` 拐点 `tanh` 软限幅防削波，保留增益前 RMS（防低音量误判 `ActiveSilent`）与增益后峰值表显。
- **Android 端（[PlaybackEngine.kt](../android/app/src/main/java/com/mimiwire/app/audio/PlaybackEngine.kt)、[MimiWireScreen.kt](../android/app/src/main/java/com/mimiwire/app/ui/MimiWireScreen.kt)）**：
  - Stream 2（电脑声音）与 Stream 4（电脑麦克风监听）新增 `0%–200%` 实时滑块，拖拽零写盘、松手（`onValueChangeFinished`）持久化至 `SharedPreferences`；`WavRecorder` 保持在增益与静音之前干净录制原始 0 dB 音频。
  - `CommandReceiver.kt` 迁入 `android/app/src/debug/`，Release 构建与清单零编译残留。

---

## 2. 验证与打包结果
- **Windows 编译与单测**：`MimiWire.sln` Release x64 **0 警告 0 错误**；`MimiWire.Core.Tests.exe` **24/24 套件 100% PASS**（含软限幅、v1.0 配置兼容、跨进程锁、启动读盘失败保护、迁移待恢复提示与墓碑清理回归）。
- **Android 编译与单测**：`gradlew testDebugUnitTest assembleDebug assembleRelease lintVitalRelease` **0 Kotlin 警告 / 0 错误**，全部单元测试（含 `ADJUST_MUTE`/`ADJUST_UNMUTE`、静音耳机切路由、Android 17 `HardeningEnforcer` 静默/抛异常、先静音后回放 OEM 别名、v1.0 旧记录显式确认恢复）**100% PASS**。
- **Win11 ⇄ `Android test device` 真机端到端实测**：
  - `V1_1_HW_VERIFY=PASS`（`EXIT=0`）：单向 Stream 2 扬声器静音（`MutedByMW=True`）、双向同端点自动护栏（`Conflict=True, MutedByMW=False`）、本地静音 Stream 1 自动接管（`MutedByMW=True`）、Windows `SetLocalVolume` 精确线性缩放（`100% → 0.2407`, `25% → 0.0602`, `180% → 0.4332`）；
  - `XT2125_ADJUST_MUTE_VERIFY=PASS`：Android 17 真机 `ADJUST_MUTE` 置 `STREAM_MUSIC Muted: true` 且完整保留 `speaker: 4` 与 `STREAM_ASSISTANT: 5`，停流 `ADJUST_UNMUTE` 精确复原 `Muted: false`。
- **v1.1.0 交付产物**：
  - `dist/MimiWire-v1.1.0-win-x64-portable.zip`（`92.04 MB`，独立零依赖目录 `--smoke-exit=0`、`--smoke-tray-destroy=0`，托管内存 `1.09 -> 0.44 MiB`）
  - `dist/MimiWire-v1.1.0-android-arm64.apk`（`2.87 MB`，R8 签名、`apksigner verify` 与全部 3 个 `.so` `0x4000` 16 KB 对齐校验通过，Release 清单零 `CommandReceiver`）
