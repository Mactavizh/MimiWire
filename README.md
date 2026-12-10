# MimiWire

开源、免费、低延迟的 **Windows 11（原生 WinUI 3）⇄ Android 17（原生 Material Design 3）** 双向跨设备音频桥梁，支持局域网（UDP/TCP）、有线（ADB Forward / USB 网络共享）与蓝牙（RFCOMM + Opus）三大传输通道。

## 核心架构
- **`core/`**：跨平台 C11/C++20 共享实时 DSP 核心（静态链接 `libopus 1.5.2` + `speexdsp 1.2.1`、应用层 RED 冗余抗丢包、双层自适应抖动缓冲 + 硬件时钟漂移补偿、无锁 SPSC 音频环、确定性 `ChaosLink` 仿真器）。Windows 端用 `Zig` 零 MSVC 编译为 `mimiwire_core.dll`，Android 端用 NDK r28+ 编译为 16 KB 页对齐 `libmimiwire_core.so`。
- **`windows/`**：.NET 10 LTS 原生 WinUI 3 Fluent 2（Unpackaged Self-Contained x64 + 原生 C 启动器便携包），零 Visual Studio 依赖纯 CLI 构建；WASAPI 低延迟渲染 + Win11 进程排除 Loopback + 虚拟麦克风端点路由 + 纯 Win32 托盘与声波状态图标。
- **`android/`**：Kotlin + Jetpack Compose Material 3（动态取色 / 鸢尾紫主题），支持标准 `MediaProjection` + `AudioPlaybackCapture`（含自动静音手机外放）以及面向 Root 设备的 `REMOTE_SUBMIX` 专业捕获扩展。
- **`docs/specs/`**：6 份冻结架构契约与加密/协议审计说明。
- **`tests/golden/`**：跨端加密握手（ECDH P-256 + ECDSA P1363 + HKDF-SHA256 + AES-256-GCM）、帧格式、防重放与 Opus 互解黄金测试向量。

## 里程碑进展
- [x] **Phase 0**：隔离工具链、6 份契约冻结与黄金向量校验、共享 C/C++ 核心 30 分钟仿真通关、Win11 / Android 17 真机四大 Spike 全部验证通过（详见 [docs/PHASE0_SPIKE_REPORT.md](docs/PHASE0_SPIKE_REPORT.md)）。
- [x] **Phase 1 (MVP v0.1)**：手机媒体声音 → 电脑扬声器（USB ADB Forward + LAN UDP/TCP，ECDH/ECDSA/AES-256-GCM 加密与防重放、原生 WinUI 3 + MD3 界面、双端诊断面板、GPT-6.2-Astra 安全/并发审查与真机验收通过，测试报告仅保留在本地）。
- [x] **Phase 2 (v0.2)**：握手协议 v2 升级（RFC 6189 SAS 承诺序 + 双向认证二维码配对）、电脑声音 → 手机扬声器、手机麦克风 → 电脑虚拟麦克风、5 档预设 + 自定义参数热切换、ColorOS 保活引导与 GPT-6.2-Astra 5 轮审查签发 GO（测试报告仅保留在本地）。
- [x] **Phase 3 (v0.3)**：日常可用版（WinUI 3 托盘销毁主窗口省内存、默认设备自动跟随、Android 快捷设置磁贴与多网卡 IP 展示、USB RNDIS 检测与路由劫持预警、断线重连加固、便携免安装 ZIP + R8 签名 APK 打包与 GPT-6.2-Astra 4 轮审查签发 GO，详见 [docs/PHASE3_REPORT.md](docs/PHASE3_REPORT.md)）。
- [x] **Phase 4 (v0.4)**：蓝牙 RFCOMM 抗卡顿引擎（Win32 `AF_BTH` ⇄ Android `BluetoothServerSocket`，60 ms 过期弃帧 + `140–240 ms` 缓冲）+ Root `REMOTE_SUBMIX` 私有管道专业捕获模式与 GPT-6.2-Astra 5 轮审查签发 GO（测试报告仅保留在本地）。
- [x] **Phase 5 (v1.0.0)**：电脑物理麦克风 → 手机实时监听/WAV 本地内录（Stream 4）、先探后切快速通道切换、实时抖动/水位曲线与脱敏诊断导出、Windows 开机自启静默入托盘与 GPT-6.2-Astra 终版审查签发 GO（详见 [docs/PHASE5_REPORT.md](docs/PHASE5_REPORT.md)）。
- [x] **v1.1.0**：双端源端静音修复（Android 17 路由无关 `ADJUST_MUTE`/`ADJUST_UNMUTE` + `USAGE_ASSISTANT` 双向隔离、Windows 11 `IAudioEndpointVolume` 崩溃安全扬声器静音与双向冲突护栏）+ 双端接收端 `0%–200%` 独立音量滑块与软限幅，经 GPT-6.2-Astra 多轮审查签发 GO（详见 [docs/V1_1_REPORT.md](docs/V1_1_REPORT.md)）。
- [x] **v2.0.0**：双端消费级 UI/UX 全面重构（Windows 11 原生 WinUI 3 Fluent 2 多材质/对比度/全控件强调色/圆角与灵动动效、纯 Win32 托盘与声波图标、清爽便携目录启动器、VB-Cable 合规一键助手与新手引导；Android 17 MD3 悬浮底栏、预测性返回、弹性惯性回弹、4:3 扫码校正、Root 冷启动与外放提示优化、三层扁平自适应矢量图标与 Material You 单色主题图标），经 GPT-6.2-Astra 多轮审查签发 GO（详见 [docs/V2_0_REPORT.md](docs/V2_0_REPORT.md)）。
