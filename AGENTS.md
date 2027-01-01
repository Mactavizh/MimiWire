# AGENTS.md — MimiWire 协作与工程红线

本文档面向参与 **MimiWire**（Windows 11 原生 WinUI 3 ⇄ Android 原生 Jetpack Compose 双向低延迟跨设备音频桥）开发与审查的 AI Agent 及贡献者。接手前请先读 [README.md](README.md) 与 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)。

---

## 1. 项目地图与职责边界

- **`core/`**：跨平台 C11/C++20 共享实时 DSP 核心（`libopus` + `speexdsp` + RED 冗余 + 双层抖动缓冲 + 时钟漂移补偿 + 无锁 SPSC 环）。Windows 通过 `core/build_win.ps1` 用 Zig 零 MSVC 编译为 `mimiwire_core.dll`；Android 通过 CMake + NDK r28+ 编译为 16 KB 页对齐 `libmimiwire_core.so`。
- **`windows/MimiWire.Core/`**：.NET 10 核心会话、握手 v2、AES-256-GCM 帧编解码、WASAPI 渲染/进程排除 Loopback/麦克风采集、设备热插拔监听、崩溃安全扬声器静音、合规 VB-Cable 管理、ADB / RNDIS / LAN / Bluetooth 传输与脱敏诊断导出。
- **`windows/MimiWire.App/`**：WinUI 3 Fluent 2 桌面界面、多背景材质底层管理（`WindowMaterial.cs`）、全控件主题强调色（`MainWindow.Accent.cs`）、纯 Win32 系统托盘与声波图标（`TrayHostWindow.cs`、`TrayBrand.cs`）、新手引导与单写者配置协调器（`AppSettingsCoordinator.cs`）。
- **`windows/MimiWire.Launcher/`**：原生 C Win32 启动器（`Launcher.c` + `Launcher.rc` + `MimiWire.ico`），负责便携包根目录清爽启动 `app\MimiWire.App.exe`。
- **`windows/MimiWire.Core.Tests/`**：Windows 核心全量回归测试（含黄金向量、回环、静音状态机、托盘竞态、VB-Cable 跨重启与安全解压）。
- **`android/app/`**：Kotlin + Jetpack Compose Material 3 应用、前台服务（`MimiWireService.kt`）、握手服务端、音频引擎（`CaptureEngine` / `PlaybackEngine` / `RootSubmixAudioSource` / `WavRecorder`）、源端静音协调器、三层扁平自适应矢量图标与 JUnit 单测。
- **`docs/specs/`**：7 份冻结架构与协议规范；**`tests/golden/`**：跨端加密、帧格式、防重放与 Opus 互解黄金向量。

---

## 2. 不可破坏的核心不变量

1. **线协议与核心契约冻结**：严禁破坏 `docs/specs/01–07` 定义的握手 v2、QR v2、AES-256-GCM 帧格式、防重放窗口、C ABI 与四路音频流语义；任何跨端协议变更必须同步更新规格书与黄金向量。
2. **S3 手机麦克风严禁回退物理扬声器**：当虚拟声卡端点缺失或掉线时，Stream 3 必须进入缺失/停止态并明确提示用户，**绝不允许**静默回退到系统默认扬声器导致啸叫（仅 Stream 1 允许按用户显式配置选择掉线回退策略）。
3. **防啸叫与静音隔离**：
   - Windows Loopback 必须保持进程排除（排除 MimiWire 自身）；扬声器静音必须保持跨进程锁与崩溃恢复日志；
   - Android 标准模式 `MediaProjection` 源端静音需维持 `ADJUST_MUTE` + `USAGE_ASSISTANT` 双向隔离；Root `REMOTE_SUBMIX` 模式**不得**对 `STREAM_MUSIC` 执行 `ADJUST_MUTE`（否则部分定制 ROM 会导致捕获流静音）。
4. **Release 安全性与权限红线**：
   - Android Release APK 的 Manifest 与 DEX 中**严禁**包含调试用 `CommandReceiver`；所有 `.so` 必须满足 `>= 16 KB`（`0x4000`）ELF `PT_LOAD` 对齐；
   - Android `PredictiveBackHandler` 必须始终收集 `events` 流（避免 `activity-compose` 抛出异常）；
   - Windows **绝不允许**在仓库或安装包内夹带第三方 VB-Cable 驱动文件，下载解压必须保持严格的 Zip Slip / 符号链接 / 重解析点校验。
5. **WinUI 3 稳定性红线**：
   - 背景材质由 `WindowMaterial.cs` 直接管理底层 `MicaController` / `DesktopAcrylicController`，严禁退回易在动态切主题时崩溃的 WinUI `SystemBackdrop` 路径；
   - 托盘菜单须使用纯 Win32 `Shell_NotifyIconW` + `TrackPopupMenuEx`，且动作必须绑定显式 `(sessionId, stream, Start/Stop)` 与停止计数防竞态。
6. **正式发布签名连续性**：`scripts/package_release.ps1` 在默认正式模式下必须显式提供原发布密钥环境变量与 `-ExpectedCertSha256` 证书指纹锁，严禁静默换签；本地开发测试仅允许显式传入 `-AllowGenerateDevKeystore`。
7. **许可证与第三方合规**：代码遵循 GPL-3.0；便携分发包必须同步携带 `LICENSE` 与 `THIRD_PARTY_NOTICES.txt`（保留 `libopus` 与 `speexdsp` 的 BSD-3-Clause 版权声明）。

---

## 3. 公开仓库隐私脱敏铁律

本仓库为**公开仓库**，提交前必须核验变更与未跟踪文件，**严禁提交以下任何内容**：
- 本机绝对路径（如开发盘路径、用户目录路径）、本机用户名、主机名、真实局域网 IP、真实设备序列号/蓝牙 MAC 或个人手机型号；
- 私有目录与构建产物：`UI/`、`dist/`、`.cache/`、`.codex-collab/`、`*.jks`、`*.keystore`、`*.apk`、`*.zip`、`*.jsonl`、`smoke*.json`；
- 本地真机私有报告：`docs/reports/PHASE1_MVP_REPORT.md`、`PHASE2_REPORT.md`、`PHASE4_REPORT.md`（已由 `.gitignore` 忽略）。

---

## 4. 每次改动后的标准验证序列

```powershell
# 1. 加载环境（根据本机 SDK 安装位置设置 DOTNET_ROOT / ANDROID_HOME / JAVA_HOME / Zig PATH）
. .\scripts\env.ps1

# 2. Windows Core 全量单测（须 100% PASS）
dotnet run --project windows\MimiWire.Core.Tests\MimiWire.Core.Tests.csproj -c Release -p:Platform=x64

# 3. Windows 客户端 Release x64 编译（须 0 警告 0 错误）与核心烟雾测试（须全部退出码 0）
dotnet build windows\MimiWire.App\MimiWire.App.csproj -c Release -p:Platform=x64
$exe = ".\windows\MimiWire.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\MimiWire.App.exe"
Start-Process $exe "--smoke-exit" -Wait
Start-Process $exe "--smoke-tray-destroy" -Wait
Remove-Item ".\smoke*.json" -Force -ErrorAction SilentlyContinue

# 4. Android 单元测试、Vital Lint 与 Release 构建（须 Kotlin 0 警告 0 错误）
Push-Location android
.\gradlew.bat :app:testDebugUnitTest :app:lintVitalRelease :app:assembleRelease
Pop-Location

# 5. 如修改了 core/ 或加密/帧代码，追加黄金向量校验
python tests\golden\verify_vectors.py

# 6. 发版前校验四份清单版本号一致性与合规文件（与 CI validate 任务对等）
python scripts\verify_version_parity.py --version 2.0.1
```

---

## 5. 自动化发布流水线与本地校验对等

仓库通过 `.github/workflows/release.yml` 实现基于 Git 标签（`v*`，如 `v2.0.2`）的自动化发布，同时支持 `workflow_dispatch` 手动触发演练验证（演练模式仅构建与验证产物，不创建 GitHub Release）。

### 5.1 权限最小化与作业隔离
- 工作流顶层强制 `permissions: contents: read`；`validate`、`build-windows`、`build-android` 三个作业均不持有写权限。
- 仅最终 `publish` 作业授予 `contents: write`、`id-token: write` 与 `attestations: write`，用于生成 `SHA256SUMS.txt`、通过 `actions/attest-build-provenance` 签发 SLSA 构建溯源证明并创建 GitHub Release。
- Windows 与 Android 构建隔离在独立作业中，分别上传互不冲突的产物名称 `mimiwire-win-x64-portable` 与 `mimiwire-android-arm64-apk`。

### 5.2 必需的发布 Secrets（建议在 `release` Environment 中配置）
正式 Android 签名严禁回退到未签名 APK 或自动生成的开发密钥；CI 发布需配置以下 5 项 Secrets（建议放入 GitHub Environment `release` 并按需开启人工审批）：
- `MIMIWIRE_KEYSTORE_BASE64`：正式发布 Keystore 文件的 Base64 编码内容（作业中解码至临时路径并在 `always()` 步骤中强制删除）；
- `MIMIWIRE_KEYSTORE_PASS`：Keystore 密码；
- `MIMIWIRE_KEY_ALIAS`：发布签名 Alias；
- `MIMIWIRE_KEY_PASS`：发布签名 Key 密码；
- `MIMIWIRE_EXPECTED_CERT_SHA256`：64 位十六进制证书 SHA-256 指纹锁，用于 `apksigner verify` 强制校验升级签名连续性。

### 5.3 CI 门禁与本地验证对等
CI 与 `scripts/package_release.ps1` 执行一致的快速失败门禁，任一环节不通过即终止发布：
1. **四清单版本一致与合规文件**：校验 `windows/MimiWire.App/MimiWire.App.csproj`、`windows/MimiWire.Launcher/MimiWire.Launcher.csproj`、`windows/MimiWire.Launcher/Launcher.rc` 与 `android/app/build.gradle.kts` 版本一致，且仓库根目录存在 `LICENSE` 与 `THIRD_PARTY_NOTICES.txt`。
2. **Windows 门禁**：编译原生 C 核心（`core/build_win.ps1`）、执行原生 C 核心单测（`core/build/win-x64/test_core.exe`）、运行 `tests/golden/verify_vectors.py` 与 `windows/MimiWire.Core.Tests`，随后调用 `scripts/package_release.ps1 -SkipCoreRebuild -SkipCoreTests -SkipAndroid` 打包便携 ZIP 并核验 `LICENSE` / `THIRD_PARTY_NOTICES.txt` 入包（本地直接运行 `scripts/package_release.ps1` 默认仍完整执行原生编译测试与 `MimiWire.Core.Tests`）。
3. **Android 门禁**：执行 `:app:testDebugUnitTest`、`:app:lintVitalRelease`、`:app:assembleRelease`，校验 `apksigner` 证书 SHA-256 连续性、确认 Release APK 清单与 DEX 零 `CommandReceiver`，并对全部 `lib/arm64-v8a/*.so`（含 `libmimiwire_core.so` 与 `libmimiwire_jni.so`）执行 `llvm-readelf` 16 KB（`0x4000`）ELF `PT_LOAD` 对齐校验。

本地发版前预检命令：
```powershell
# 1. 校验四清单版本与合规文件
python scripts\verify_version_parity.py --version 2.0.1

# 2. 本地完整双端打包与门禁预检（正式密钥模式需提供全部 MIMIWIRE_KEYSTORE_* 与 -ExpectedCertSha256）
.\scripts\package_release.ps1 -Version "2.0.1" -ExpectedCertSha256 "<64位十六进制SHA-256>"
```

