# MimiWire 开发手册

本文档面向参与 MimiWire 二次开发、调试与打包发布的开发者，涵盖源码结构、四路音频数据流、纯 CLI 工具链配置、自动化测试与正式发布流程。

---

## 1. 架构与音频数据流

MimiWire 由**跨平台 C/C++ 实时 DSP 核心**、**Windows 11 原生 WinUI 3 客户端**与**Android 原生 Jetpack Compose 客户端**三部分组成，双端完全对等复用同一套 DSP 引擎与端到端加密线协议。

```mermaid
flowchart LR
    subgraph Android["Android 客户端 (Kotlin + Jetpack Compose MD3)"]
        AUI["4-Tab UI / 悬浮底栏 / 快捷磁贴"]
        ASVC["MimiWireService 前台服务"]
        ACAP["S1 MediaProjection / Root Submix<br/>S3 手机麦克风采集"]
        APLY["S2 电脑声音播放 (USAGE_ASSISTANT)<br/>S4 电脑麦监听 + WAV 内录"]
        ACORE["libmimiwire_core.so<br/>(Opus + SpeexDSP + RED + Jitter)"]
        AUI <--> ASVC
        ACAP --> ACORE
        ACORE --> APLY
        ASVC <--> ACORE
    end

    NET["加密传输通道 (ECDH/ECDSA + AES-256-GCM)<br/>USB ADB / USB RNDIS / LAN UDP+TCP / Bluetooth RFCOMM"]

    subgraph Windows["Windows 11 客户端 (.NET 10 + 原生 WinUI 3 Fluent 2)"]
        WUI["WinUI 3 主窗口 / 纯 Win32 托盘 / C 启动器"]
        WSES["MimiWireClientSession"]
        WPLY["S1 WASAPI 扬声器渲染<br/>S3 虚拟麦克风端点 (严禁回退)"]
        WCAP["S2 进程排除 WASAPI Loopback<br/>S4 物理麦克风采集"]
        WCORE["mimiwire_core.dll<br/>(Opus + SpeexDSP + RED + Jitter)"]
        WUI <--> WSES
        WCAP --> WCORE
        WCORE --> WPLY
        WSES <--> WCORE
    end

    ACORE <--> NET
    NET <--> WCORE
```

### 关键设计原则
- **实时音频回调零分配 / 零阻塞**：音频回调线程仅操作无锁 SPSC 环与预分配缓冲，所有编码、解码、重采样、抖动缓冲推进与网络 I/O 均在独立工作线程执行（见 [01-audio-format-and-threading.md](specs/01-audio-format-and-threading.md)）。
- **无云端与强认证**：PC 为客户端、手机为服务端，采用 6 消息握手 v2（RFC 6189 风格提交序 + 6 位 SAS 或双向签名二维码 Offer），每次连接均派生独立会话密钥（见 [02-wire-protocol.md](specs/02-wire-protocol.md) 与 [07-handshake-and-discovery-wire.md](specs/07-handshake-and-discovery-wire.md)）。

---

## 2. 源码地图

| 路径 | 职责说明 |
|---|---|
| `core/` | C11/C++20 共享实时音频核（`libopus 1.5.2`、`speexdsp 1.2.1`、RED 冗余、双层抖动缓冲、时钟漂移补偿、`ChaosLink` 仿真器）及 `build_win.ps1` |
| `windows/MimiWire.Core/` | 会话编排、握手 v2、AES-256-GCM 帧与防重放、WASAPI 渲染/采集、设备变更防抖监听、崩溃安全扬声器静音、合规 VB-Cable 管理、四大传输层与脱敏诊断导出 |
| `windows/MimiWire.App/` | WinUI 3 Fluent 2 界面（主页、预设、实时诊断、设置与关于、新手引导）、原生材质控制器（`WindowMaterial.cs`）、全控件强调色、纯 Win32 托盘与声波图标（`TrayHostWindow.cs`、`TrayBrand.cs`） |
| `windows/MimiWire.Launcher/` | 原生 C Win32 启动器（`Launcher.c`、`Launcher.rc`、`MimiWire.ico`），为便携版提供清爽根目录入口 |
| `windows/MimiWire.Core.Tests/` | Windows 核心全量回归测试（含黄金向量、回环、静音恢复、托盘竞态、VB-Cable 跨重启与安全解压校验） |
| `android/app/` | Kotlin + Jetpack Compose MD3 界面、前台服务、加密握手与传输服务端、标准/Root 捕获与播放引擎、WAV 内录、源端静音协调器、三层扁平自适应矢量图标与 JUnit 单测 |
| `scripts/env.ps1` | 统一缓存与代理环境注入脚本（支持通过 `MIMIWIRE_CACHE_ROOT` 隔离全部构建缓存） |
| `scripts/package_release.ps1` | 双端一键发布打包脚本（Windows 便携 ZIP + Android 签名 APK + 16 KB 对齐校验 + `SHA256SUMS.txt`） |
| `tests/golden/` | 跨端握手、加密帧、防重放与 Opus 互解黄金向量及 Python 校验脚本 |
| `docs/specs/` | 7 份冻结底层协议与架构契约及审计笔记 |
| `docs/reports/` | 各阶段与各版本（Phase 0 / Phase 3 / Phase 5 / v1.1.0 / v2.0.0 / v2.0.1）公开验收报告 |

---

## 3. 开发环境与零 VS 纯 CLI 构建

MimiWire 支持**零 Visual Studio、纯命令行**完成双端全量编译与打包。推荐环境：

- **Windows 11 x64** + **PowerShell 7+**
- **.NET 10 SDK**（用于构建 `MimiWire.Core`、`MimiWire.App` 与 `MimiWire.Launcher`）
- **Zig 0.14+**（用于零 MSVC 编译 `mimiwire_core.dll` 与原生 C 启动器 `MimiWire.exe`）
- **JDK 17 / 21** + **Android SDK**（含 `build-tools 36.1.0`、`platform-tools`、`cmake`）+ **Android NDK r28+**（如 `28.2.13676358`，支持 16 KB ELF 对齐）
- **Python 3.9+**（可选，仅在运行 `tests/golden/verify_vectors.py` 时需要 `cryptography`）

### 环境变量约定
`scripts/env.ps1` 不硬编码任何本机绝对路径，开箱自动将所有工具链缓存隔离到仓库外或 `.cache/`：

```powershell
# 可选：自定义工具根与外部缓存目录（若已加入系统 PATH 则可省略）
$env:DOTNET_ROOT = "<你的 dotnet 目录>"
$env:ANDROID_HOME = "<你的 Android SDK 目录>"
$env:JAVA_HOME = "<你的 JDK 目录>"
$env:MIMIWIRE_CACHE_ROOT = "<自定义构建缓存目录>"

# 加载隔离缓存与代理传播环境
. .\scripts\env.ps1
```

---

## 4. 构建、测试与烟雾验证

### 4.1 共享 C/C++ 核心
```powershell
.\core\build_win.ps1
# 如需校验跨端黄金加密与 Opus 向量：
python tests\golden\verify_vectors.py
```

### 4.2 Windows 端测试、构建与烟雾验证
```powershell
# 1. 核心全量单元测试
dotnet run --project windows\MimiWire.Core.Tests\MimiWire.Core.Tests.csproj -c Release -p:Platform=x64

# 2. 客户端 Release x64 构建（要求 0 警告 0 错误）
dotnet build windows\MimiWire.App\MimiWire.App.csproj -c Release -p:Platform=x64

# 3. 四项无头/窗口烟雾验证（均须退出码 0）
$app = ".\windows\MimiWire.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\MimiWire.App.exe"
Start-Process $app "--smoke-exit" -Wait
Start-Process $app "--smoke-tray-destroy" -Wait
Start-Process $app "--smoke-frosted-fail" -Wait
Start-Process $app "--smoke-acrylic-fail" -Wait
Remove-Item ".\smoke*.json" -Force -ErrorAction SilentlyContinue
```

### 4.3 Android 端测试与构建
```powershell
Push-Location android
.\gradlew.bat :app:testDebugUnitTest :app:lintVitalRelease :app:assembleRelease --console=plain
Pop-Location
```
> **离线提示**：如需在无外网环境下快速编译 Windows 端，可为 `dotnet` 附加 `--no-restore -p:NuGetAudit=false`。

---

## 5. 正式打包与发布流程

`scripts/package_release.ps1` 负责产出官方三件套并自动执行完整性门禁：
- `dist/MimiWire-v<Version>-win-x64-portable.zip`（根目录仅含 `MimiWire.exe`、`app/`、`README.txt`、`LICENSE`、`THIRD_PARTY_NOTICES.txt`；仅保留 `zh-CN` / `en-us` 语言资源）
- `dist/MimiWire-v<Version>-android-arm64.apk`（R8 混淆压缩、强制验签、证书 SHA-256 指纹锁、全部 `.so` 16 KB ELF `PT_LOAD` 对齐核验）
- `dist/SHA256SUMS.txt`

### 5.1 本地开发测试打包
仅限本地自测使用，显式允许生成/复用隔离缓存中的开发密钥：
```powershell
.\scripts\package_release.ps1 -Version "2.0.1-dev" -SkipCoreRebuild -AllowGenerateDevKeystore
```

### 5.2 正式 Release 打包（强制证书指纹连续性）
默认正式模式**严禁**回退或自动生成开发密钥，必须显式提供既有发布密钥与预期证书 SHA-256 指纹，保证老版本 Android 用户可以直接覆盖升级：
```powershell
$env:MIMIWIRE_KEYSTORE_PATH = "<正式发布 keystore 路径>"
$env:MIMIWIRE_KEYSTORE_PASS = "<keystore 密码>"
$env:MIMIWIRE_KEY_ALIAS     = "<key alias>"
$env:MIMIWIRE_KEY_PASS      = "<key 密码>"

.\scripts\package_release.ps1 `
    -Version "2.0.1" `
    -SkipCoreRebuild `
    -ExpectedCertSha256 "<64位小写十六进制证书SHA-256指纹>"
```

发布前建议把生成的 `MimiWire-v<Version>-win-x64-portable.zip` 解压到独立临时目录，直接通过外层 `MimiWire.exe --smoke-exit` 与 `--smoke-tray-destroy` 验证便携包洁净启动无误，再上传至 GitHub Releases。
