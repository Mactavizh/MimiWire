# MimiWire Phase 3 (v0.3) 日常可用版交付与验收报告

> 验收日期：2026-12-01 · 审查模型：**GPT-6.2-Astra (High)** 4 轮只读审查最终签发 **`GO`**  
> 测试硬件：Windows 11 Pro `26300.9974` (x64) ⇄ Android test device (Android 17 / API 37, arm64-v8a)

---

## 1. Phase 3 核心交付清单

### 1.1 WinUI 3 托盘销毁主窗口省内存架构
- **生命周期解耦**：将 `MimiWireClientSession` 及窗口恢复状态（选定输出设备/虚拟麦/传输模式/地址与端口）提升至 [App.xaml.cs](../windows/MimiWire.App/App.xaml.cs)，托盘图标独立托管于极简隐藏窗口 [TrayHostWindow.cs](../windows/MimiWire.App/TrayHostWindow.cs)（兼容 Win11 `IsShownInSwitchers` `NotImplementedException` 并回退 `WS_EX_TOOLWINDOW`）。
- **真销毁主窗口与后台保流**：开启“关闭窗口时最小化到托盘”后关闭主窗口，立即停掉 30 Hz 定时器、取消 SAS/QR 对话框与原子清理剪贴板，彻底销毁 `MainWindow` 并在 WinUI 完成卸载后通过低优先级后台任务回收托管堆（实测托管内存由 **`0.95 MiB` 降至 `0.41 MiB`，降幅 57%**），后台音频传输零中断；再次点击托盘图标无缝重建主窗口。
- **托盘快捷菜单**：支持“显示主窗口 / 静音切换 / 快速切换预设（超低延迟·均衡·高保真·未压缩 PCM）/ 停止全部音频（同时停止 Stream 1/2/3）/ 退出 MimiWire（等待剪贴板有界清理后释放会话）”。

### 1.2 USB RNDIS 网络共享检测、路由劫持预警与出向绑定
- **智能检测与路由风险预警**（[RndisDetector.cs](../windows/MimiWire.Core/Transport/RndisDetector.cs)）：识别 `Remote NDIS` / `RNDIS` / `USB Ethernet` / `USB NCM` / `CDC NCM` / `Android` 适配器并排除 Hyper-V/VPN 虚拟网卡，通过 Win32 `GetBestRoute` 与 `GetIpForwardTable` 判断是否接管默认上网路由，风险成立时在 WinUI 3 弹出醒目 `InfoBar` 警告提示优先使用 USB ADB 或调高网卡跃点数。
- **真实出向强校验与 MTU 安全**（[LanSplitTransport.cs](../windows/MimiWire.Core/Transport/LanSplitTransport.cs)、[AudioPresets.cs](../windows/MimiWire.Core/Config/AudioPresets.cs)）：`UsbRndis` 连接校验实际本地出口 IP 确属活跃 USB RNDIS 适配器（杜绝静默回落 Wi-Fi 误报 `usb_rndis`），并将 UDP 套接字绑定至该本地接口；强制 PCM16 使用 5 ms（≤ 960 B）分包严守 UDP MTU 上限。
- **断线重连与端点恢复**：指数退避重连扩展至 6 次（17.5 s，满足物理 USB ADB 拔插枚举耗时），重连期间明确展示重试进度且严格保持 Stream 3 手机麦克风关闭不自动恢复；被拔掉的输出设备插回后自动清除 `ErrorActionRequired` 状态；默认设备自动跟随模式在主页实时展示当前跟随的设备名与采样率。

### 1.3 Android 快捷设置磁贴、多网卡 IP 展示与 Release R8/签名发布
- **快捷设置磁贴**（[MimiWireTileService.kt](../android/app/src/main/java/com/mimiwire/app/service/MimiWireTileService.kt)）：实时反映未监听/等待连接/已连接/音频共享状态；锁屏下先经 `unlockAndRun` 解锁后再执行启停操作；后台 FGS 受限时安全回退至非导出私有别名 `TileStartActivity`（`exported="false"`，不可被第三方应用劫持），服务状态变化主动调用 `TileService.requestListeningState` 刷新磁贴。
- **多网卡 IP 分类展示**（[NetworkAddresses.kt](../android/app/src/main/java/com/mimiwire/app/service/NetworkAddresses.kt)）：自动区分 Wi-Fi / 热点、USB 共享（`rndis*`/`usb*`/`ncm*`）与有线网卡并过滤蜂窝/隧道虚拟口，在主控台清晰展示全部本机 IPv4。
- **Release 构建与签名加固**（[build.gradle.kts](../android/app/build.gradle.kts)、[proguard-rules.pro](../android/app/proguard-rules.pro)）：升级 `versionCode = 3` / `versionName = "0.3.0"`，开启 R8 压缩与资源裁剪并精确保留 `NativeCore` JNI 签名；严格拒绝部分签名环境变量配置；确认 `CommandReceiver` 仅限 Debug 清单，Release APK 零暴露。

### 1.4 一键便携包与签名 APK 发布流水线
- 新增 [scripts/package_release.ps1](../scripts/package_release.ps1)：校验 `Version` 安全字符与父目录边界（`-LiteralPath` 删除防通配符误删）、自动还原并发布 Windows 11 x64 免安装自包含便携包 ZIP（剔除 `.pdb`）、构建并强制校验 Android Release APK 签名（`apksigner verify`）与全部 `.so` 库的 ≥16 KB ELF `PT_LOAD` 对齐（单次独立随机目录提取防并发污染），最终仅对本次实际产出的校验通过包生成 `SHA256SUMS.txt`。

---

## 2. 自动化构建、干净环境与真机验收数据

| 验收维度 | 执行目标 / 场景 | 实测结果 |
|---|---|---|
| **Windows 构建与单测** | `MimiWire.sln` Release x64 + `MimiWire.Core.Tests.exe` | **0 警告 0 错误**，全部 **15 组单测 100% PASS**（含 RNDIS 检测/路由劫持、5ms PCM 约束、定位器撤销、`usb_rndis` 遥测、QR 重连防偷开麦） |
| **Android 单测与 Release 构建** | `gradlew testDebugUnitTest assembleDebug assembleRelease` | **0 Kotlin 警告 / 0 错误**，19 项单测全过，`lintVitalRelease` 通过，Release APK 体积 **`2.81 MB`** |
| **发布产物与安全核验** | `scripts/package_release.ps1 -Version "0.3.0"` | Windows 便携 ZIP **`94.69 MB`**；Android Release APK `apksigner verify` 通过、零 `CommandReceiver`、全部 3 个 `.so` 验证 `PT_LOAD >= 0x4000` |
| **干净独立环境零依赖启动** | 解压便携 ZIP 至全新目录，清空 `DOTNET_ROOT` 与开发工具 `PATH` 运行 `--smoke-exit` & `--smoke-tray-destroy` | **双双退出码 `0`**：`passed: true`, `endpointCount: 7`, `destroyedToNull: true`, `sessionAliveWhileDestroyed: true`, `recreatedLoaded: true`，托管堆 `0.95 -> 0.41 MiB` |
| **`Android test device` 真机 Release 验收** | 干净安装 Release APK → 覆盖安装自身 → R8 冷启动 → `dumpsys package` 检查磁贴 | Fresh & Overwrite 安装均 `Success`，`logcat` **零崩溃/零 R8 反射异常**，`MimiWireTileService` 权限与 `versionName=0.3.0` 完整注册 |
| **`Android test device` 权限撤销与断线重连** | 推流中 `pm revoke RECORD_AUDIO` 触发进程回收与 TCP 断链 | Windows 端优雅进入 `Reconnecting (1/6..4/6)` 并干净退出，**`0` 条残留 `49160` ADB 映射** |

---

## 3. GPT-6.2-Astra (High) 只读审查闭环

**GPT-6.2-Astra (High)** 对 Phase 3 全部改动执行了 4 轮只读审查（`change_id = P3-dual-review-final`），检出的 **6 项 P0** 与 **6 项 P1** 全部闭环并获终审 **`Final verdict: GO.`**，关键加固包括：
1. Windows 拒绝未请求 Stream 3 `stream_start` 时立即回发 `stream_stop`（队列满 fail-close）；
2. 托盘“停止全部音频”补齐 `StopPhoneMediaAsync()` 停止 Stream 1；
3. 托盘退出统一走 `DestroyToTray()` + `Window_Closed` 幂等 `PrepareClose()`；
4. 拒绝不完整生产签名环境变量与未签名回退，发布前强制 `apksigner` 与单次唯一目录 ≥16 KB ELF 校验；
5. 打包脚本严格校验 `Version` 并仅对本次产出写入 `SHA256SUMS.txt`；
6. 锁屏磁贴先解锁再启停、剪贴板忙时有界重试且 `App` 保留任务供退出等待、RNDIS 环回豁免隔离至单测、以及后台延迟合法 GC 释放窗口托管内存。
