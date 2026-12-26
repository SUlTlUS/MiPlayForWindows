<div align="center">

# MiPlayForWindows

**把 Windows 上正在播放的声音，低延迟无线投送到局域网音箱**

![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square&logo=windows11)
![Stack](https://img.shields.io/badge/Built%20with-.NET%2010%20%C2%B7%20WinUI%203-512BD4?style=flat-square)
![Core](https://img.shields.io/badge/Core-MiPlayCore%20(Rust)-DEA584?style=flat-square&logo=rust)
![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg?style=flat-square)

[简介](#简介) · [核心特性](#核心特性) · [功能状态与实机验证](#功能状态与实机验证) · [快速开始](#快速开始) · [从源码构建](#从源码构建) · [生态项目](#miplay-生态项目)

</div>

---

## 简介

**MiPlayForWindows** 是一款面向 Windows 11 的桌面音频投送工具，支持将整机声音或指定应用的声音实时投送到局域网内的小米音箱（小米妙播 MiPlay）与普通 DLNA 网络音箱。

应用会自动识别目标音箱的能力并选择最合适的投送方式：小米音箱优先走低延迟的 MiPlay 路径，其他网络音箱自动回落至兼容面更广的 DLNA 路径，开箱即用，无需手动配置复杂参数。

> 本项目为社区独立开发的开源项目，与小米公司无隶属或背书关系。

## 核心特性

- **智能协议路由**：自动识别设备支持情况，在小米妙播（MiPlay）与 DLNA 之间无感切换，无需手动选择传输方式。
- **灵活的音频来源**：支持投送整个 Windows 输出设备的声音，或仅投送某个指定应用及其子进程的声音。
- **单音箱与立体声分组**：既可投送到单台音箱，也可开启立体声模式，为左、右声道分别指定一台或多台音箱。
- **仅音箱播放（免关安全启动）**：全局模式自动静音本机输出；单应用模式支持自动识别微软正式签名的 **VB-Cable** 等虚拟声卡，或直接选择电脑空闲输出口（如显示器 HDMI/DP 音频），无需自建或测试签名内核驱动。
- **媒体信息同步**：自动跟随 Windows 系统媒体状态，将当前播放的曲目信息同步显示到支持的音箱端。
- **内置低延迟 AAC-ELD 编码**：Release 发布包由 GitHub Actions 从上游 `mstorsjo/fdk-aac` 源码编译并内置 `fdk-aac.dll`（无需额外安装 FFmpeg），缺失时自动回退至 Windows 系统内置 AAC 编码。
- **实时频谱与多音箱状态面板**：投送状态卡片内置基于实时 PCM 采样的 5 频段 FFT 频谱，并在多音箱 / 立体声分组时清晰展示每台音箱的声道、状态、协议码率、缓冲与延迟指标。
- **应用内自动更新**：基于 [Velopack](https://velopack.io/) 对接 GitHub Releases，通过 `Setup.exe` 安装的版本支持一键检查更新、进度下载与增量差分升级。
- **常驻托盘与状态反馈**：关闭主窗口后可在系统托盘继续运行，随时快速切换音箱与调节音量。
- **独立跨平台内核**：底层投送能力由纯 Rust 编写的 [MiPlayCore](https://github.com/SUlTlUS/MiPlayCore) 驱动，与桌面界面解耦。

## 功能状态与实机验证

> **状态说明**
> - ✅ **已实机验证**：已在真实设备与日常使用环境中验证通过
> - 🧪 **已实现（待更多实机验证）**：已完成开发并通过自动化测试，仍需在更多机型与固件上收集实测反馈
> - ⚙️ **可选扩展**：默认不依赖，按需手动启用

| 功能模块 | 状态 | 说明 |
| --- | :---: | --- |
| 局域网音箱自动发现与协议路由 | ✅ | 小米音箱自动使用 MiPlay，普通音箱自动回落 DLNA |
| 单台小米音箱低延迟音频投送 | ✅ | 已在小米音箱 LX06 上稳定发声并完成实测 |
| 整机声音与指定应用声音投送 | ✅ | 支持捕获系统混音或单一应用及其子进程音频 |
| 音箱音量调节与托盘快速控制 | ✅ | 支持应用内与系统托盘快捷操作 |
| 实时音频频谱与多音箱状态面板 | ✅ | 5 频段实时 FFT 频谱 + 汇总指标条 + 逐音箱状态卡片 |
| 应用内自动更新（Velopack） | ✅ | 支持 GitHub Releases 检查更新、进度下载与差分升级 |
| 系统媒体信息同步 | ✅ | 跟随 Windows 正在播放的曲目信息同步更新 |
| DLNA 普通网络音箱投送 | 🧪 | 已实现自动回落，兼容范围视具体音箱而定 |
| 多音箱与左右声道立体声分组 | 🧪 | 支持分组播放，但多设备相位与严格同步仍待更多实机验证 |
| 媒体流加密与自适应缓冲 | 🧪 | 已随内核默认接入，不同固件兼容性持续验证中 |
| 低延迟 AAC-ELD 编码（FDK-AAC） | ✅ | Release 包内置 `fdk-aac.dll`（由 CI 从源码编译）自动启用 |
| 单应用仅音箱播放（VB-Cable / 空闲输出口） | ✅ | 免关安全启动；自动识别 VB-Cable 或手动指定静默输出设备 |
| 蓝牙 / UWB 近场发现与无缝配对 | 🧪 | 内核已完成能力预留，Windows 桌面端暂未接入系统硬件交互 |

### 已验证设备

| 设备型号 | 固件版本 | 投送方式 | 验证结果 |
| --- | --- | --- | :---: |
| 小米音箱（LX06） | `1.94.13` / `1.94.41` | MiPlay（单音箱） | ✅ 正常发声、控制稳定 |

*欢迎在 Issue 中反馈你的音箱型号、固件版本与实测体验，帮助完善兼容列表。*

## 快速开始

### 环境要求

- **操作系统**：Windows 11 x64（Build 22000 或更高版本）
- **网络环境**：电脑与目标音箱处于同一局域网
- **运行方式**：
  - 安装包（推荐，Velopack）：下载 Release 中的 `MiPlayCast-win-Setup.exe` 直接安装（已内置 .NET 10、Windows App SDK 与 `fdk-aac.dll`，无需信任证书，支持应用内自动更新）。
  - 便携版：下载 `MiPlayCast-win-Portable.zip` 解压即用（不支持应用内自动更新）。
  - 从源码运行：需要 .NET 10 SDK 与 Rust 工具链。

### 使用步骤

1. 打开 **MiPlayForWindows**，等待应用自动发现局域网内的可用音箱。
2. 选择要投送的声音来源：**输出设备全部声音** 或 **应用及其子进程**。
3. 在设备列表中选择目标音箱（或开启立体声模式分别指定左、右声道设备）。
4. 按需开启 **仅音箱播放**、调节音量，关闭窗口后可在通知区托盘随时切换或停止。

## 从源码构建

克隆仓库时请一并拉取子模块（[MiPlayCore](https://github.com/SUlTlUS/MiPlayCore)）：

```powershell
git clone --recursive https://github.com/SUlTlUS/MiPlayForWindows.git

# 若此前未使用 --recursive 克隆：
git submodule update --init --recursive
```

依次构建内核、运行测试并构建桌面应用：

```powershell
# 1. 测试并构建 MiPlayCore 内核
cargo test --manifest-path rust/Cargo.toml --jobs 1
cargo build --release --manifest-path rust/Cargo.toml

# 2. 还原、测试并构建 Windows 桌面端
dotnet restore DLNACast.slnx
dotnet test DLNACast.slnx
dotnet build src/DLNACast.App/DLNACast.App.csproj -c Release -p:Platform=x64
```

### 打包 Velopack 安装包

```powershell
# 首次需要安装 Velopack CLI
dotnet tool install -g vpk

# 构建并生成 Setup.exe、Portable.zip 与更新清单（输出至 artifacts\velopack-releases）
.\scripts\package-velopack.ps1
```

GitHub Actions 工作流（`Release Velopack`）会在推送 / PR 到 `main` 时自动执行检查与构建验证；正式发布 Release 时，请在 GitHub Actions 页面手动触发 **Run workflow**（工作流会自动从上游 `mstorsjo/fdk-aac` 编译并内置 `fdk-aac.dll`）。

## 隐私与数据

- 应用配置与滚动日志仅保存在本地（`%LOCALAPPDATA%\DLNACast`）。
- **不录制、不保存原始音频内容**，也**不发送任何遥测数据**。

## 已知边界

- 多音箱播放目前不承诺严格同步，暂不适合对相位和毫秒级同步极为敏感的场景。
- MiPlay 为面向特定生态适配的私有投送路径，不同型号与固件的表现可能存在差异。
- 界面展示的延迟/缓冲指标供参考，最终听感延迟还取决于音箱自身的固件缓冲策略。
- Release 包内置的 `fdk-aac.dll` 遵循 Fraunhofer FDK AAC 许可证（免费分发，不包含 AAC/AAC-ELD 专利授权），详情见 [THIRD-PARTY-NOTICES.txt](packaging/THIRD-PARTY-NOTICES.txt)。
- 当前不支持 AirPlay、QPlay、系统级多房间编组，且暂未上架 Microsoft Store。

## MiPlay 生态项目

| 项目 | 简介 |
| --- | --- |
| [MiPlayCore](https://github.com/SUlTlUS/MiPlayCore) | 跨平台、零依赖的纯 Rust 投送协议内核 |
| [MiPlayForWindows](https://github.com/SUlTlUS/MiPlayForWindows) | Windows 11 桌面端客户端（本仓库） |
| [MiPlayForAndroid](https://github.com/SUlTlUS/MiPlayForAndroid) | Android 伴随客户端 |

## 许可证

本项目基于 [GNU General Public License v3.0 (GPL-3.0)](LICENSE) 开源发布。

附带 [GPLv3 第 7 条链接例外条款（LICENSE-FDK-AAC-EXCEPTION）](LICENSE-FDK-AAC-EXCEPTION)：允许本程序与遵循 Fraunhofer FDK AAC 许可证的 `fdk-aac.dll` / `libfdk-aac-2.dll` 动态库链接与组合分发。
