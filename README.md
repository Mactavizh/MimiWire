# MimiWire

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-6C5CE7.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/Mactavizh/MimiWire?color=5A45CC)](https://github.com/Mactavizh/MimiWire/releases)
[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20%E2%87%84%20Android%2011%2B%20(Target%2017)-7E6EF3.svg)](#系统要求与快速上手)

开源、免费、低延迟的 **Windows 11（原生 WinUI 3 Fluent 2）⇄ Android（原生 Jetpack Compose Material Design 3）** 双向跨设备音频桥梁。

让电脑当手机的外放音响、让手机当电脑的无线耳机或麦克风，也能实时监听并内录电脑麦克风——全链路端到端加密，纯本地直连，无账号、无云端、无时长与音质限制。

<p align="center">
  <img src="docs/assets/windows-home-light.jpg" alt="MimiWire Windows 11 主界面" width="71%" />
  &nbsp;
  <img src="docs/assets/android-home-light.jpg" alt="MimiWire Android 主界面" width="25%" />
</p>

---

## 核心特性

### 四路独立双向音频流

| 音频流 | 方向 | 典型用途 | 核心能力 |
|---|---|---|---|
| **S1 · 手机声音** | 手机 → 电脑 | 用电脑音响/耳机播放手机游戏、视频、音乐 | 标准 `AudioPlaybackCapture`（支持推送时自动静音手机外放）或 Root `REMOTE_SUBMIX` 专业捕获；电脑端 `0%–200%` 独立音量与软限幅 |
| **S2 · 电脑声音** | 电脑 → 手机 | 用手机或连在手机上的耳机听电脑声音 | Win11 进程排除 WASAPI Loopback；支持推送时崩溃安全静音电脑扬声器；手机端 `0%–200%` 独立音量 |
| **S3 · 手机麦克风** | 手机 → 电脑 | 把手机当作电脑语音通话/开会/录屏麦克风 | 路由至虚拟声卡（如 VB-Cable，**严格禁止回退到物理扬声器防啸叫**）；支持降噪/原始模式与 `0%–200%` 增益 |
| **S4 · 电脑麦克风** | 电脑 → 手机 | 在手机上实时监听或内录电脑物理麦克风 | 实时监听 + 手机本地无损 WAV 内录（0 dB 原始纯净采集，不受监听音量影响） |

### 传输、音质与安全
- **三大传输通道与先探后切热切换**：
  - **有线 USB**：支持 ADB Forward 与 USB 网络共享（RNDIS），延迟最低，支持未压缩 PCM 16-bit。
  - **局域网 Wi-Fi**：mDNS 自动发现 + UDP 音频 / TCP 控制，支持扫码一键双向认证配对。
  - **蓝牙 RFCOMM**：无 Wi-Fi/无数据线兜底方案，针对蓝牙波动深度调校抗卡顿缓冲与 Opus 编码。
- **共享 C/C++ 实时 DSP 核心**：内置 `libopus 1.5.2`、`speexdsp 1.2.1` 硬件时钟漂移重采样、应用层 RED 冗余抗丢包与双层自适应抖动缓冲；提供 5 档音质预设（极速、低延迟、均衡、高音质、无损 PCM）及自定义参数热切换。
- **端到端加密与零云端**：基于握手协议 v2（ECDH P-256 + ECDSA P1363 角色签名 + HKDF-SHA256 + AES-256-GCM 帧加密与滑窗防重放），支持 6 位 SAS 验证码比对与双向防中间人二维码配对，所有音频与配置均仅留在本地设备。
- **双端原生消费级界面**：
  - **Windows 11**：原生 WinUI 3 Fluent 2，支持云母/亚克力/磨砂玻璃/纯色 4 档背景材质、3 档深色对比度、5 档全控件强调色、圆角与灵动动效、纯 Win32 托盘与声波状态图标、清爽便携启动器目录、3 步首次使用引导及内置合规 VB-Cable 一键安装/卸载助手。
  - **Android**：原生 Jetpack Compose Material 3，支持动态取色 / 鸢尾紫品牌色、灵动悬浮底栏、Android 17 预测性返回、弹性惯性越界回弹、原生刷新率平滑波形/诊断图表、快捷设置磁贴与 Material You 单色主题图标。

---

## 系统要求与快速上手

### 系统要求
- **电脑端**：Windows 11 x64（便携版自包含运行时，无需额外安装 .NET）。
- **手机端**：Android 11+（`minSdk 30`，`arm64-v8a`，已针对 Android 17 / `targetSdk 36` 与 16 KB 页大小完成适配与验证）。

### 3 分钟开始使用
1. 前往 [Releases](https://github.com/Mactavizh/MimiWire/releases) 下载对应版本的两份安装包：
   - Windows：`MimiWire-vX.Y.Z-win-x64-portable.zip`（完整解压后双击根目录 `MimiWire.exe`，保持 `app/` 目录在旁即可）。
   - Android：`MimiWire-vX.Y.Z-android-arm64.apk`（安装并按引导授予音频/通知等必要权限）。
2. **首次连接**：在手机端「连接」页点击开启监听，电脑端首页选择 **局域网 / USB / 蓝牙** 之一，支持直接 **扫码配对** 或列表选择设备并核对 6 位验证码完成配对。
3. **启用手机麦克风（可选）**：在电脑端「设置与关于」点击虚拟声卡安装助手（或手动从 [VB-Audio 官网](https://vb-audio.com/Cable/) 安装 VB-Cable），首页选择 `CABLE Input`，再在你的语音/会议软件里把麦克风设为 `CABLE Output`。

遇到防火墙拦截、USB 连接、VB-Cable 或 Root 权限问题时，请查阅 [用户排障与系统指南](docs/TROUBLESHOOTING.md)。

---

## 五分钟接手（开发者）

1. 先读 [开发手册](docs/DEVELOPMENT.md)，了解完整源码地图、音频数据流架构、零 Visual Studio 纯 CLI 工具链配置与发版签名流程。
2. 涉及线协议、加密握手、状态机、C ABI 或预设契约时，查阅 `docs/specs/` 下的 7 份冻结规范（[01 音频与线程](docs/specs/01-audio-format-and-threading.md) · [02 线协议](docs/specs/02-wire-protocol.md) · [03 传输与队列](docs/specs/03-transport-and-queue.md) · [04 状态机](docs/specs/04-state-machine.md) · [05 遥测与预设](docs/specs/05-telemetry-and-presets.md) · [06 Core C ABI](docs/specs/06-core-c-abi.md) · [07 握手与发现](docs/specs/07-handshake-and-discovery-wire.md)）。
3. 涉及界面规范与交互边界时，参阅 [双端 UI/UX 设计规范](docs/UI_REDESIGN_SPEC.md)。
4. AI 协作或提交 PR 前，请务必阅读 [AGENTS.md](AGENTS.md) 了解不可破坏的核心不变量、脱敏红线与标准验证清单。

### 快速构建与测试

```powershell
# 1. 加载隔离构建缓存环境（需已安装 .NET 10 SDK、Zig、JDK、Android SDK/NDK 并配置 PATH/环境变量）
. .\scripts\env.ps1

# 2. 编译共享 C/C++ DSP 核心（Windows x64，Zig 零 MSVC）
.\core\build_win.ps1

# 3. 运行 Windows Core 全量单元测试与客户端 Release 构建
dotnet run --project windows\MimiWire.Core.Tests\MimiWire.Core.Tests.csproj -c Release -p:Platform=x64
dotnet build windows\MimiWire.App\MimiWire.App.csproj -c Release -p:Platform=x64

# 4. 运行 Android 单元测试、Vital Lint 与 Release 构建
Push-Location android
.\gradlew.bat :app:testDebugUnitTest :app:lintVitalRelease :app:assembleRelease
Pop-Location

# 5. 本地开发打包（自动生成隔离开发密钥；正式发版请务必显式提供原发布密钥与 -ExpectedCertSha256）
.\scripts\package_release.ps1 -Version "2.0.1" -SkipCoreRebuild -AllowGenerateDevKeystore
```

---

## 版本演进

完整变更记录见 [CHANGELOG.md](CHANGELOG.md)。

- **v2.0.1**（当前正式版）：深度稳定性与安全加固版本——修复 20 ms 高保真 UDP 编码超预算丢包与接收端采集暂停/时钟漂移长期失步；加固 Windows 日志/连接/设置队列与双端 Busy 自动重连/监听容错；补齐 Android 通知栏独立停麦、崩溃安全静音恢复、拔耳机防外放与 WAV 录音完整性警示；双端预设协商三层解耦并接入 Android 接收端缓冲；强化 VB-Cable 提权前 Authenticode 发布者验签与恢复状态机（详见 [v2.0.1 报告](docs/reports/V2_0_1_REPORT.md)）。
- **v2.0.0**：双端消费级 UI/UX 全面重构、扁平新图标与 Material You 单色图标、纯 Win32 托盘与声波图标、清爽便携启动器目录、合规 VB-Cable 一键助手与新手引导（详见 [v2.0.0 报告](docs/reports/V2_0_REPORT.md)）。
- **v1.1.0**：双端源端静音修复（Android `ADJUST_MUTE`/`USAGE_ASSISTANT` 隔离 + Win11 崩溃安全扬声器静音）与双端 `0%–200%` 独立音量调节（详见 [v1.1.0 报告](docs/reports/V1_1_REPORT.md)）。
- **v1.0.0（Phase 5）**：电脑麦克风 → 手机监听/WAV 内录（S4）、先探后切热切换、实时抖动/水位曲线与静默入托盘自启（详见 [Phase 5 报告](docs/reports/PHASE5_REPORT.md)）。

<details>
<summary>早期开发里程碑（Phase 0 – Phase 4）</summary>

- **Phase 4 (v0.4)**：蓝牙 RFCOMM 抗卡顿引擎 + Root `REMOTE_SUBMIX` 私有管道捕获模式。
- **Phase 3 (v0.3)**：托盘销毁主窗口省内存、默认设备跟随、Android 快捷设置磁贴、USB RNDIS 检测与便携打包（详见 [Phase 3 报告](docs/reports/PHASE3_REPORT.md)）。
- **Phase 2 (v0.2)**：握手协议 v2（RFC 6189 SAS 承诺序 + 双向认证二维码配对）、S2 电脑声音、S3 手机麦克风与 5 档预设。
- **Phase 1 (MVP v0.1)**：S1 手机媒体声音 → 电脑扬声器、端到端加密与防重放。
- **Phase 0**：6 份契约冻结、黄金测试向量校验、共享 C/C++ 核心仿真与双端底层 Spike 验证（详见 [Phase 0 报告](docs/reports/PHASE0_SPIKE_REPORT.md)）。

</details>

---

## 致谢与第三方许可

- **[libopus](https://opus-codec.org/)** & **[SpeexDSP](https://www.speex.org/)**（BSD-3-Clause）：核心音频编解码与高质量时钟漂移重采样引擎，完整版权声明与免责条款详见 [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt)（便携分发包同步附带）。
- **[SukiSU-Ultra](https://github.com/ShirkNeko/SukiSU-Ultra)**（GPL-3.0）：Android 端灵动悬浮胶囊底栏的视觉与交互设计灵感致谢。
- **[VB-Audio VB-Cable](https://vb-audio.com/Cable/)**：手机麦克风（S3）功能的可选第三方虚拟声卡方案（本仓库与安装包均不内嵌其驱动文件，由用户从官方源独立获取）。

---

## 开源协议与品牌边界

- **源代码许可**：本项目源代码基于 **[GNU General Public License v3.0 (GPL-3.0)](LICENSE)** 开源发布。
- **品牌资产边界**：代码可按 GPL-3.0 协议自由使用、修改与再分发，但 **“MimiWire” 项目名称、定制猫耳耳麦图标（Logo）及专属品牌视觉资产归作者保留**。如您基于本项目代码二次开发或公开发布衍生版本，请更换独立的应用名称与图标，避免与官方版本混淆。
