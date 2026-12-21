# 更新日志（Changelog）

本文件记录 **MimiWire** 各正式版本的主要修复、架构加固与功能演进。所有版本均遵守 `docs/specs/01–07` 线协议与核心契约。

---

## [v2.0.1] - 2026-12-21

**定位**：v2.0 全面深度代码审计后的稳定性、音频可靠性与安全加固版本。**零线协议破坏性变更**，完全向后兼容 v2.0.0 对端，保持原有 Android 发布签名证书连续性（可直接覆盖升级）。详细验收数据见 [docs/reports/V2_0_1_REPORT.md](docs/reports/V2_0_1_REPORT.md)。

### 共享 C/C++ 音频 DSP 核心
- **修复高保真 20 ms UDP 编码超预算丢包**：在已定义链路预算（`cap >= 1200` 字节）下，当初次无约束 Opus 编码超出单包预算时回滚并按目标预算重新编码，彻底消除 `hi_fi`（20 ms / 320 kbps）在 Wi-Fi UDP 与 USB RNDIS 链路下的持续出包失败，同时保留极小容量失败回滚与 RED 历史一致性。
- **修复采集暂停与时钟漂移导致的长期失步**：接收端显式区分持续失步（如手机采集停顿 250–500 ms、或固定 20 ms 缓冲下 +350 ppm 时钟持续偏快）与短时网络突发迟到，在安全重锚定并保留自适应水位的同时，严格免疫 15 包顺序/乱序突发迟到、`4×20 ms` / `5×20 ms` / `6×20 ms` 聚合批到达、同批追平及队列 `EOS + SYNC` 重启场景。

### 跨端连接与协议鲁棒性
- **已配对自动重连 `Busy` 退避恢复**：仅在已成功建链且仍保留本地配对记录的自动重连流程中允许对 `PairingFailure.Busy` 执行既有 6 次有限退避重试；初次配对、配对撤销或用户取消仍立即中止，绝不静默重试首次授权或自动重开手机麦克风（S3）。
- **补全 `config_unavailable` 协商拒绝处理**：Windows 端将 `config_unavailable` 并入既有的配置拒绝分支，避免 S1/S3 音质协商卡在待确认状态，保留活动格式并允许后续新提案。
- **Android 监听容错与媒体套接字一致性恢复**：将发现、TCP 控制、UDP 媒体与蓝牙监听隔离在有界指数退避监督循环内，防止单次网络/套接字抖动导致整服退出；媒体 UDP 套接字失效时同步更新发送持有者并仅安全回收受影响的 `LAN_SPLIT_UDP` 会话，同时补齐 LAN 媒体就绪配对门禁与蓝牙 `STATE_ON` 重启防丢失。

### 双端预设协商与接收缓冲
- **预设三层语义解耦**：双端分离「本地磁盘偏好」「当前会话显式操作」与「各流已确认参数」。开流默认遵循发送方声明，不再因历史持久化偏好差异在每次开流时反向覆写对端；仅在已连接状态下用户主动修改预设或编码参数时发起协商并绑定当前连接，绝不跨连接串用，也不覆写本机持久化偏好。
- **Windows 本地接收器参数独立生效**：彻底解耦本地双接收器更新与远端编码协商——在自定义模式下仅调整缓冲、增益或限幅不再触发向手机发送 `config_propose`，并修复断连排队或切换连接后本地接收器配置被误跳过且无法独立重试的问题。
- **Android 接收端接入本地预设缓冲**：将本地预设缓冲目标与自适应设置通过单 DSP 线程无锁交接接入 `PlaybackEngine` / `CoreReceiver`，支持开流与动态切换生效，并严格保留蓝牙安全下限（`140 / 100 / 240 ms`）。

### Android 隐私安全、录音完整性与界面体验
- **通知栏明确停止手机麦克风**：S1/S3 同开时清晰展示麦克风活动状态，新增独立「停止麦克风」通知按钮复用 `MIC_STOP` 路径，并将手机外放静音按钮文案明确为「静音手机」，避免误以为静音即关麦。
- **崩溃安全静音恢复**：应用异常重启后不再静默解除系统媒体静音，改为在首页横幅展示显式确认/保持静音操作，尊重用户手动静音状态。
- **拔耳机防外放保护**：联合监听 `ACTION_AUDIO_BECOMING_NOISY` 与 `AudioDeviceCallback.onAudioDevicesRemoved`，覆盖常规通道与 S4 `USAGE_ASSISTANT` 独立通道，在拔出有线/USB/蓝牙耳机时自动静音 S2/S4 监听，且不申请独占音频焦点、不中断 `WavRecorder` 原始无损内录。
- **WAV 内录完整性上报**：精确追踪队列溢出丢块（`droppedChunks`）、2 GiB RIFF 文件上限（`reachedSizeLimit`）与首个写盘 `IOException`（不再被收尾写头掩盖），区分完整保存、缺段/截断警告与失败提示。
- **状态栏单色图标与中文提示过滤修复**：前台通知与快捷设置磁贴统一改用单色 `ic_mimiwire_status` 资源；修复 `sanitizeUserNotice` 误过滤以 `Root` / `Android` / `USB` / `MimiWire` 等 ASCII 词开头的合法中文提示。

### Windows 稳定性、VB-Cable 安全与隐私合规
- **日志与连接任务收尾加固**：`JsonlTelemetryWriter` 改为有界非阻塞单消费者队列落盘与受控轮转，避免慢盘或权限异常阻塞音频/UI 线程或导致 `ConnectAsync` 永不结束；独立保护连接 `finally` 清理与 `AppSettingsCoordinator` 确认回调异常，防止设置队列锁死。
- **VB-Cable 提权前验签与恢复状态机重构**：
  - 在 `Verb = "runas"` 提权前持有只读句柄防 TOCTOU，执行 Windows `WinVerifyTrust` 签名链与吊销检查并校验 VB-Audio 官方发布者身份；细化中文失败提示（区分发布者不匹配、证书吊销与吊销检查不可达）并始终保留官网手动安装入口。
  - 将恢复状态收敛为三态枚举 `PendingVirtualCableStage`（`RestoreOnly / Confirmed / Completed`），移除 5 秒后台持续轮询；安装失败且存在未恢复默认设备时仅保留默认设备恢复记录，绝不自动选中 `CABLE Input`；同时兼容旧版 v2.0.0 日志并修复清理竞态与安装成功确认期设备通知丢失问题。
  - 隔离临时目录与日志清理 I/O 异常，确保清理失败绝不掩盖安装器真实退出码。
- **CLI 与文档脱敏**：移除 `MimiWire.Cli` 与旧报告文档中残留的特定测试机型号偏置，统一按唯一已连接/已配对设备自动选择。

---

## [v2.0.0] - 2026-12-10

- 双端消费级 UI/UX 全面重构（Windows 11 原生 WinUI 3 Fluent 2 + Android 17 原生 Jetpack Compose Material Design 3）。
- 首发猫耳耳麦三层自适应扁平图标、Material You 单色主题图标、纯 Win32 托盘与声波状态图标。
- 新增原生 C 启动器 `MimiWire.exe` 清爽便携目录、3 步首次使用引导、合规 VB-Cable 一键安装/卸载助手与 6 类中文连接排障提示。
- 详见 [docs/reports/V2_0_REPORT.md](docs/reports/V2_0_REPORT.md)。

---

## [v1.1.0] - 2026-12-03

- 双端源端静音修复（Android `ADJUST_MUTE`/`USAGE_ASSISTANT` 隔离 + Windows 11 崩溃安全扬声器静音）与双端 `0%–200%` 独立音量调节与软限幅。
- 详见 [docs/reports/V1_1_REPORT.md](docs/reports/V1_1_REPORT.md)。

---

## [v1.0.0] - 2026-12-02

- 补齐四路双向低延迟音频流（新增 S4 电脑麦克风监听与手机无损 WAV 内录）、传输先探后切热切换、实时抖动/水位曲线与静默入托盘自启。
- 详见 [docs/reports/PHASE5_REPORT.md](docs/reports/PHASE5_REPORT.md)。

---

[v2.0.1]: https://github.com/Mactavizh/MimiWire/compare/v2.0.0...v2.0.1
[v2.0.0]: https://github.com/Mactavizh/MimiWire/compare/v1.1.0...v2.0.0
[v1.1.0]: https://github.com/Mactavizh/MimiWire/releases/tag/v1.1.0
