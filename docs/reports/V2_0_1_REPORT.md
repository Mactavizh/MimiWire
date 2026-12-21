# MimiWire v2.0.1 发布与验收报告

> **发布日期**：2026-12-21  
> **版本基线**：Windows 11 客户端 `2.0.1`（便携版 + 原生启动器） / Android 17 客户端 `2.0.1`（`versionCode = 8`，`targetSdk = 36`，`arm64-v8a`）  
> **协议与核心兼容性**：零线协议破坏性变更，完全向后兼容 Spec 01–07 与 v2.0.0 对端；保持原有 Android 发布签名证书连续性（支持从 v2.0.0 直接覆盖升级）

---

## 1. 版本定位与修复总览

MimiWire v2.0.1 是在 v2.0.0 正式发布后，基于多轮全仓代码审计、故障注入复现与独立反向复核完成的**稳定性、音频可靠性与安全加固版本**，累计落地 **23 笔**独立可回退的 TDD 提交，覆盖 C 实时 DSP 核心、双端连接/协议状态机、Android 音频隐私与录音完整性、双端预设协商以及 Windows VB-Cable 驱动助手。

### 1.1 共享 C/C++ 音频 DSP 核心
- **高保真 20 ms UDP 编码预算修复（A01）**：在已定义链路预算（`cap >= 1200` 字节）下，若初次无约束 Opus 编码超限，则回滚并按目标预算重新编码，解决 `hi_fi`（20 ms / 320 kbps）在 Wi-Fi UDP 与 USB RNDIS 下持续丢包问题，同时保留极小缓冲（如 `cap = 1`）的原有 `-3` 回滚契约与 RED 精确历史边界。
- **采集暂停与时钟漂移长期失步恢复（A02 / R-03）**：在 `mw_receiver.c` 引入显式持续失步判定与延迟至 `mw_receiver_process` 的安全重锚定机制，既能从 250–500 ms 采集暂停及固定 20 ms 缓冲 +350 ppm 时钟偏快中恢复连续新音频，又严格免疫 15 包顺序/乱序突发迟到、同批追平、队列 `EOS + SYNC` 重启及 `4×20 ms` / `5×20 ms` / `6×20 ms` 聚合批到达。

### 1.2 跨端连接、协议与预设协商
- **已配对自动重连 `Busy` 退避（P-01）**：仅在曾经成功建链且仍保留配对记录的自动重连流程中允许对 `PairingFailure.Busy` 执行 6 次有限退避重试；初次配对、已撤销配对与用户取消均立即中止，且不自动重开手机麦克风（S3）。
- **`config_unavailable` 协商拒绝处理（P-05）**：Windows 端将 `config_unavailable` 并入既有配置拒绝逻辑，避免 S1/S3 协商卡死在待确认态。
- **Android 监听容错与媒体套接字一致性（P-02）**：以有界退避监督循环隔离发现、TCP、UDP 与蓝牙监听故障；媒体 UDP 套接字失效时同步更新发送归属并仅回收受影响的 `LAN_SPLIT_UDP` 会话，同时补齐 LAN 媒体就绪配对门禁与蓝牙 `STATE_ON` 防丢重启。
- **双端预设三层解耦与接收缓冲接入（HIGH-02）**：
  - 分离「本地磁盘偏好」「当前会话显式操作」与「各流已确认值」，开流默认遵循发送方声明，不因旧磁盘偏好反向覆写对端；仅在已连接时主动切预设或修改编码传输参数才发起远端协商并绑定当前连接，防止跨连接串用。
  - Windows 端彻底解耦本地双接收器更新与远端编码协商，纯本地缓冲/增益/限幅调整不再触发 `config_propose`，并修复断连排队或切换连接后本地接收器配置被误跳过的问题。
  - Android 端通过单 DSP 线程无锁交接（`ReceiverBuffer.kt`）将本地预设缓冲接入 `PlaybackEngine` / `CoreReceiver`，保留蓝牙安全下限（`140 / 100 / 240 ms`）。

### 1.3 Android 安全体验与录音完整性
- **通知栏明确停止手机麦克风（A03）**：S1/S3 同开时明确体现麦克风采集状态，新增独立「停止麦克风」操作复用 `MIC_STOP`，并将外放静音按钮明确为「静音手机」。
- **崩溃安全静音恢复（A-09）**：异常重启后不再静默解除媒体静音，改为首页显式横幅确认/保持静音。
- **拔耳机防外放（A-07）**：结合 `ACTION_AUDIO_BECOMING_NOISY` 与 `AudioDeviceCallback.onAudioDevicesRemoved` 覆盖常规通道与 S4 `USAGE_ASSISTANT` 通道，拔出外接个人听音输出时自动静音 S2/S4 监听，不申请独占音频焦点且不中断 WAV 内录。
- **WAV 内录完整性（A04）**：记录 `droppedChunks`、`reachedSizeLimit`（2 GiB 上限）并保留首个写盘 `IOException`，向 UI 准确呈现完整/缺段/失败状态。
- **图标与提示细节（HIGH-09 / MED-16）**：通知与快捷设置磁贴切换至单色 `ic_mimiwire_status`；修复 `sanitizeUserNotice` 误过滤以常见 ASCII 词开头的合法中文提示。

### 1.4 Windows 稳定性、VB-Cable 安全与脱敏
- **日志、连接与设置队列加固（A05 / A08 / HIGH-08）**：`JsonlTelemetryWriter` 改为有界非阻塞单消费者落盘与受控轮转；`RunConnectionAsync` 独立收尾防止清理掩盖首错；`AppSettingsCoordinator` 确认回调异常兜底防止队列锁死。
- **VB-Cable 提权前验签与三态恢复状态机（W-01 / MED-13 / W-08）**：
  - 提权前持有只读句柄防 TOCTOU，通过 `WinVerifyTrust` 校验证书链与吊销状态并核对 VB-Audio 官方发布者身份，按发布者不匹配、证书吊销与吊销检查不可达细化中文失败提示并保留官网手动安装入口。
  - 简化为三态枚举 `PendingVirtualCableStage`（`RestoreOnly / Confirmed / Completed`），移除 5 秒后台无限轮询；安装失败且存在未恢复默认设备时绝不自动选中 `CABLE Input`；兼容旧版 v2.0.0 日志，修复清理竞态与安装成功确认期设备就绪通知丢失问题，并隔离清理 I/O 异常不掩盖真实退出码。
- **CLI 与文档脱敏（W-12）**：清除 `MimiWire.Cli` 与旧报告文档中残留的特定测试机型号偏置。

---

## 2. 自动化与打包验收摘要

| 验收项 | 覆盖范围 | 结果 |
|---|---|---|
| C 实时 DSP 核心 | `core\build_win.ps1` + `test_core.exe`（24 组 A01 600 主帧 0 丢包、Scenario C、36 万包 Soak A/B、A02 250/500 ms、R-03 120 s +350 ppm、15 包突发 0 误触、`4×/5×/6×20 ms` 聚合稳态 `420/420`、队列 `EOS+SYNC`、同批追平 0 underruns） | **100% PASS** |
| Windows Core 单元测试 | `MimiWire.Core.Tests`（39 组回归测试，含黄金向量、18 包 Opus SNR、日志/连接/设置故障注入、Busy 重连、`config_unavailable`、预设三层解耦与跨连接隔离、VB-Cable 验签/三态恢复/锁清理） | **100% PASS** |
| Windows 客户端与便携包 | `MimiWire.Cli` / `MimiWire.App` / `MimiWire.Launcher` Release x64（均 0 警告 0 错误）；打包 `MimiWire-v2.0.1-win-x64-portable.zip`（92.47 MB）并通过外层 `MimiWire.exe --smoke-exit`（验证关于页 `v2.0.1`）与 `--smoke-tray-destroy` | **全部退出码 0** |
| Android 单元测试与 Release 构建 | 117 项 JUnit 单测 + `:app:lintVitalRelease` + `:app:assembleRelease`（`versionName = 2.0.1`、`versionCode = 8`，Kotlin 0 警告 0 错误，R8 混淆与 arm64-v8a 全部 `.so` 16 KB `0x4000` 对齐通过，Manifest/DEX 零 `CommandReceiver`） | **通过** |
| 公开仓库隐私脱敏审计 | 扫描 `v2.0.0..v2.0.1` 全部新增内容，个人绝对路径、主机名、测试机型号与敏感凭据 | **0 命中** |

---

## 3. 建议发布后真机复核项

- Android 17 真机验证后台增量开启 FGS（S1/S3）与权限撤销路径；
- 真机在 S2（常规/隔离）与 S4（`USAGE_ASSISTANT` 且无音乐播放）同时开启 WAV 内录时拔出有线/蓝牙耳机，核对扬声器立即静音且录音完整；
- 不同深/浅色与动态取色主题下核对状态栏单色图标与快捷设置磁贴外观；
- 联网实机验证官方 VB-Cable 最新安装包通过 `WinVerifyTrust` 发布者验签与默认设备恢复流程。
