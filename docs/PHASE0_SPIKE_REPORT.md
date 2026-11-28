# MimiWire Phase 0 — 环境、契约、核心库与四大真机 Spike 汇总报告

> 验收日期：2026-11-27  
> 真机测试环境：Windows 11 Pro Build `26300.9974` (x64, MediaTek BT) ⇄ Motorola edge s `XT2125-4` (Android 17 / API 37, arm64-v8a, Magisk Root)

---

## 1. E 盘隔离工具链与磁盘预算验收
- **`.NET 10.0.404 LTS SDK`** (`E:\DevTools\dotnet`) — 无 Visual Studio 纯 CLI 编译并发布原生 WinUI 3 (`Microsoft.WindowsAppSDK 2.7.0`)。
- **`Zig 0.17.1`** (`E:\DevTools\zig`) — 无 MSVC 编译纯自包含 Win64 PE32+ DLL（仅依赖 `KERNEL32.dll` + 系统内置 UCRT API sets）。
- **`Android SDK`** (`E:\DevTools\AndroidSDK`) — `platform-tools` (`adb 37.0.3`), `platforms;android-36`, `platforms;android-37.0`, `build-tools;36.1.0 & 37.0.0`, `cmake;3.31.6`, `ndk;28.2.13676358`（未安装任何模拟器/系统镜像）。
- **C 盘保护**：通过 [scripts/env.ps1](../scripts/env.ps1) 将所有 NuGet/Gradle/Zig/TEMP 缓存隔离至 E 盘（支持宿主机与 Codex 沙盒自动回落），**C 盘全程零膨胀**。

## 2. 六份冻结契约与协议黄金向量（GPT-6.2-Astra High 审计）
- `docs/specs/01..06` 全部冻结并完成跨文档一致性审计（见 [SPEC_AUDIT_NOTES.md](specs/SPEC_AUDIT_NOTES.md)）：
  - 定稿了二进制握手 `handshake_transcript`（347/363 字节，域隔离 ECDSA P1363 签名、HKDF-SHA256 72 字节 4 段密钥切片、6 位 SAS）。
  - 确立会话层独占 `(seq_wrap_epoch, seq)` 避免流重启引发 AES-GCM Nonce 复用。
- [verify_vectors.py](../tests/golden/verify_vectors.py) 复验 **PASS**（3 种配对模式、14 组认证加密帧、7 组 Nonce、23 组非法媒体帧、9 组粘拆包、9 步防重放、18 包 Opus 左右声道 **41.82 / 40.55 dB** SNR）。

## 3. 共享 C/C++ 音频核心 `mimiwire-core`（提前完成并通关）
- Windows `core/build/win-x64/mimiwire_core.dll`（静态集成 `libopus 1.5.2` AVX2 + `speexdsp 1.2.1`）：
  - **Soak A（30 分钟 / 180,000 包 / +150 ppm 漂移）**：估算 `+150.00 ppm`，FIFO 稳态 **`37.67–42.75 ms`**，**0 欠载 / 0 溢出 / 0 PLC**。
  - **Soak B（30 分钟 / 180,000 包 / -120 ppm + 2% 突发丢包 + 15ms 抖动 + RED=1）**：估算 `-119.44 ppm`，RED 救回 **3,181 / 3,723** 丢包，PLC 仅 **0.301%**，**0 欠载**。
  - **黄金向量复验**：14 有效 / 23 无效全部通过，18 包 Opus 解码 **41.81 / 40.53 dB**。
  - **并发与内存审计修复**：将单实例 FIFO 从 32 MB 瘦身至 **2 MB**（5.46 秒容量），修复 `flush_generation` 与 `pull_audio` 并发重入快照，并消除未 primed 空载时的误计欠载。
- Android `core/build/android-arm64/libmimiwire_core.so`（NDK 28.2 Clang 19 + NEON）：编译通过，`llvm-readelf -l` 实测全部 4 个 LOAD 段均为 **`0x4000`（16 KB ELF 页对齐）**。

## 4. 四项真机与系统 Spike 实测结论

| Spike | 测试目标 | 实测关键数据与结论 | 决策影响 |
|---|---|---|---|
| **S1-A（Root）** | XT2125-4 Android 17 `su` + `app_process` 启动 `REMOTE_SUBMIX` | **通过**：`opened=true, started=true, framesRead=286720`（6 秒 48kHz，零异常、零弹窗） | Phase 4 Root 专业捕获模式完全可行 |
| **S1-B（标准）** | XT2125-4 Android 17 `MediaProjection` + `AudioPlaybackCapture`（亮屏 / 音量0 / 锁屏） | **通过**：亮屏与锁屏（`screen_on=false, locked=true`）全程稳定 **48 kHz `-16.99 dBFS`** 不断流；**媒体音量调至 0 时手机外放静音而捕获仍为满幅 `-16.99 dBFS`** | 免 Root 标准模式也可提供“一键静音本机扬声器”开关（后续在一加 13T 复测确认） |
| **S2（Win11）** | Build 26300 `IAudioClient3` + 进程排除 Loopback + 端点枚举 | **通过**：Realtek 默认 MixFormat **44.1 kHz**（最小周期 **10.159 ms**），TE-C 耳机 **192 kHz**；进程排除 Loopback 全调用 `S_OK` 捕获 46 包；100 次热路径循环 **0 字节 GC 分配** | Phase 1 渲染端须支持 48k → 端点 MixFormat 转换；虚拟麦可用 `网易虚拟音频设备` 或 VB-Cable 实测 |
| **S3（蓝牙）** | MediaTek BT ↔ XT2125-4 安全 RFCOMM 30 秒对称双向（112 kbps × 2） | **通过**：PC `AF_BTH` 动态 SDP 连接耗时 **801 ms**；收 1501 / 发 1500 包 **0 丢包 0 乱序 0 过期**；PC 写阻塞 p99 仅 **0.43 ms**；接收间隔 p50 `19.99 ms` / p99 `60.16 ms` / **最大突发空窗 `157.49 ms`** | **蓝牙保留为正式功能！** 实测解释了系统 A2DP 卡顿原因（157ms 突发空窗），蓝牙抗卡顿档目标缓冲设为 `120–240 ms` 即可彻底消除卡顿 |
| **S4（构建）** | 无 VS 编译发布 WinUI 3 + Android MD3 APK 真机安装 | **通过**：WinUI 3 需开 `EnableMsixTooling=true` 生成 `.pri` 配合 `WindowsPackageType=None` 实现无 VS 自包含发布，真桌面烟测 `passed=true`；Android MD3 APK 一次性编译并 `adb install` 到 XT2125-4 运行 | 全平台无痛 CLI 构建闭环彻底打通 |
