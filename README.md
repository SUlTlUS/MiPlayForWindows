# MiPlay Cast

把 Windows 正在播放的声音投到局域网音箱。

项目支持按设备能力自动路由：**小米音箱自动走 MiPlay（低延迟 Rust 内核）**，其他普通网络音箱自动回落 **DLNA**。

单音箱 MiPlay 已在小米音箱 LX06（固件 `1.94.13` / `1.94.41`）上实际验证。

## 核心特性

- **自动协议路由**：自动探测目标音箱是否支持 MiPlay（TCP 5000），无需手动切换 DLNA / MiPlay 或调节 `TIME_OFFSET`。
- **独立纯 `std` Rust 内核**：`rust/` 作为 Git 子模块引用 [MiPlayCore](https://github.com/SUlTlUS/MiPlayCore)，零外部 crate、零平台耦合代码。
- **对齐 HyperOS 2.0 协议**：
  - M3/M4 自动协商 `wfd_audio_codecs_v2`（`1 1` AAC-LC、`0 1` LPCM、`2 1` AAC-ELD）及 V1 自动回落。
  - 按官方机制自动开启 `wfd_content_SP_protection` AES-128-CBC 媒体加密（M4 掩码密钥/IV、单帧 `data_len` 上限、PES `0x8E` IV）。
  - 实时解析音箱 `VIDEO_LATENCY` 上报（延迟 / 码率），在状态面板直接展示并驱动自适应缓冲裁剪。
  - 内置 BLE（`0xFE95` / `0x038F`）、UWB 指向滤波与 Wi-Fi P2P 凭据交接的纯协议核心。
- **宿主层编码器**：默认使用 Windows 内置 Media Foundation AAC-LC（无需 FFmpeg）；可选在输出目录放置 x64 `fdk-aac.dll` 自动启用进程内 10.67 ms AAC-ELD，或探测外部 FFmpeg `libfdk_aac`。
- **SMTC 元数据同步**：自动监听 Windows 系统媒体信息（歌名/歌手/专辑/时长）并经 `0x0012` 推送给音箱。
- **立体声与多音箱分组**：支持单台或左/右声道多台分组投送、“仅音箱播放”、通知区托盘快速控制。

## 目录结构

| 目录 | 说明 |
| --- | --- |
| `src/DLNACast.Core/` | Windows 宿主核心（音频采集、编码器封装、Rust FFI 互操作、SMTC、DLNA） |
| `src/DLNACast.App/` | WinUI 3 桌面界面 |
| `rust/` | Git 子模块 → [MiPlayCore](https://github.com/SUlTlUS/MiPlayCore)（纯 `std` Rust 协议内核） |
| `tests/DLNACast.Tests/` | .NET 单元测试与回环集成测试 |
| `tools/DLNACast.Probe/` | 协议研究与真机排查工具 |
| `scripts/` | 打包脚本（`package-msix.ps1`）；逆向脚本归档在 `scripts/research/` |
| `docs/` | 文档索引；历史逆向与抓包分析归档在 `docs/research/` |
| `packaging/` | MSIX 清单与第三方声明 |
| `drivers/` | 可选测试签名虚拟音频驱动 |
| `android/` | 伴随 Android 工程 |

## 环境与克隆

要求 Windows 11 x64（Build 22000+）、.NET 10 SDK 与 Rust 工具链。克隆时请带上子模块：

```powershell
git clone --recursive https://github.com/SUlTlUS/MiPlayForWindows.git
# 若已克隆主仓库：
git submodule update --init --recursive
```

## 构建与测试

```powershell
# 1. 构建并测试 Rust 内核（生成 rust/target/release/miplay_core.dll）
cargo test --manifest-path rust/Cargo.toml --jobs 1
cargo build --release --manifest-path rust/Cargo.toml

# 2. 构建并测试 .NET 方案
dotnet restore DLNACast.slnx
dotnet test DLNACast.slnx
dotnet build src/DLNACast.App/DLNACast.App.csproj -c Release -p:Platform=x64
```

可选：如需启用进程内 10.67 ms AAC-ELD，将 x64 版 `fdk-aac.dll`（或 `libfdk-aac-2.dll` / `libfdk-aac.dll`）放入 `DLNACast.App.exe` 同级目录即可自动识别。

## 生成 MSIX

```powershell
$password = Read-Host '测试 PFX 密码' -AsSecureString
.\scripts\package-msix.ps1 -ExportPassword $password
```

配置和滚动日志写入 MSIX 的 `LocalState`；未打包运行时写入 `%LOCALAPPDATA%\DLNACast`。程序不保存原始音频，也不发送遥测。
