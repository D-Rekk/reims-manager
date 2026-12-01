<div align="center">

<img src="docs/images/banner.png" alt="Reims Manager" width="900">

# Reims Manager

**在 Windows 11 上管理 Reims QEMU macOS 虚拟机的原生桌面应用**

[English](README.md) · [日本語](README.ja.md) · [한국어](README.ko.md) · **简体中文**

[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square&logo=windows11)](https://github.com/tqmane/reims-manager/actions/workflows/windows.yml)
[![.NET](https://img.shields.io/badge/.NET-10%20WPF-512BD4?style=flat-square&logo=dotnet)](src/ReimsManager/ReimsManager.csproj)
[![License](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-orange?style=flat-square)](LICENSE)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/dashboard-light.png">
  <img src="docs/images/dashboard-dark.png" alt="Reims Manager 仪表盘" width="900">
</picture>

</div>

Reims Manager 是一款基于 .NET 10 WPF 与 Windows 11 Fluent Design 构建的原生桌面应用，用于在支持 Reims 的 QEMU 引擎（`WHPX` + 基于 Vulkan 的 `reims-vgpu`）上创建、配置并运行 macOS 虚拟机。

## 主要功能

- **Windows 11 原生 Fluent UI** — 自动跟随系统浅色/深色主题，内置 **简体中文、English、日本語、한국어** 四种语言，切换后立即生效无需重启。
- **引导式引擎配置** — 自动下载并校验 Reims QEMU、OpenCore、OVMF、GPU ROM 与 ISO 工具，也支持直接指定本地已有的 `qemu-system-x86_64.exe`。
- **虚拟机库与磁盘导入** — 支持新建虚拟机（包含 macOS 27 Golden Gate 配置预设）、打开 `.reimsvm` 描述文件，以及无损复制导入现有的 `VMDK` / `QCOW2` / `RAW` 磁盘镜像。
- **内嵌 / 独立窗口控制台** — 简洁的纯图标顶部工具栏、独立窗口模式与自动隐藏的全屏工具栏（按 `F11` 切换全屏，按 `Ctrl + Alt + Win` 释放输入）。
- **硬件、网络与剪贴板** — 管理 CPU、内存、存储、分辨率、音频、NAT / 有线桥接 / Wi-Fi 兼容模式，以及基于 SSH 的文本剪贴板共享。
- **USB 与 iPhone/iPad 直通** — 扫描宿主机 USB 设备、按虚拟机保存自动重连列表，并支持在 `WinUSB` 与 `UsbDk` 后端之间切换。
- **OpenCore 与客户机插件** — 管理 SMBIOS 标识信息，并可选安装 [Metal/WebGL 客户机桥接插件](docs/guest-bridge.md)。

## 界面截图

| 设置界面（浅色 / 深色自适应） | 控制台界面 |
| :---: | :---: |
| <picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/settings-dark.png"><source media="(prefers-color-scheme: light)" srcset="docs/images/settings-light.png"><img src="docs/images/settings-dark.png" alt="虚拟机设置界面"></picture> | ![控制台界面](docs/images/console-dark.png) |

| 应用设置与语言切换 |
| :---: |
| <img src="docs/images/app-settings-dark.png" alt="应用设置弹窗" width="520"> |

## 运行要求

- **Windows 11 x64**，且已启用 **Windows 虚拟机监控程序平台（WHPX）**
- **支持 Reims 的 QEMU 引擎**（标准 QEMU 不包含 Reims 图形支持）
- 便携版已内置 `.NET`、`PowerShell` 和 `Python`，无需单独安装运行时

## 快速开始

1. 前往 [Actions → Windows build](https://github.com/tqmane/reims-manager/actions/workflows/windows.yml) 下载最新便携版 ZIP，解压后运行 `ReimsManager.exe`。
2. 通过 **引擎设置** 自动下载并校验匹配的 Reims 引擎，或直接选择现有的 `qemu-system-x86_64.exe`。
3. 点击左上角 **+** 创建新的 macOS 虚拟机、导入已有虚拟磁盘，或打开 `.reimsvm` 文件。

### 命令行参数

```powershell
ReimsManager.exe --root <engine-root> --qemu <qemu-executable>
ReimsManager.exe --open <machine.reimsvm>
ReimsManager.exe <machine.reimsvm>
```

如需隔离配置与虚拟机库路径，可设置环境变量 `REIMS_MANAGER_HOME`。

## 从源码构建

需要 **Windows**、**.NET 10 SDK** 和 **PowerShell 7**：

```powershell
./tools/fetch-runtimes.ps1
./tools/build.ps1
```

构建完成后会在 `artifacts/` 目录生成 `ReimsManager-win-x64.zip` 及其 `.sha256` 校验文件。

## 相关文档

- [引擎安装与固定源说明](docs/engine-setup.md)
- [控制台与设置说明](docs/console-and-settings.md)
- [Metal/WebGL 客户机桥接](docs/guest-bridge.md)
- [iPhone / iPad USB 直通](docs/iphone-usb.md)
- [Wi-Fi 兼容模式与网络](docs/wifi-macnat-contract.md)

## 注意事项

- 当前发布的预览构建 **尚未进行代码签名**。
- 本项目 **不包含** Apple 软件、macOS 安装镜像、虚拟机磁盘、SMBIOS 信息或任何凭据。
- 安装 USB 驱动（`WinUSB` / `UsbDk`）及配置网络桥接需要管理员权限（UAC），部分操作可能需要重启 Windows。

## 许可证

Reims Manager 采用 **[PolyForm Noncommercial License 1.0.0](LICENSE)**（`PolyForm-Noncommercial-1.0.0`）许可证。

- **允许：** 在遵守许可证条款的前提下，用于个人、教育、科研及其他非商业用途的使用、修改与再分发。
- **禁止：** 未经版权所有者另行书面许可的任何商业用途。

内置运行时及第三方组件的许可声明请参阅 [NOTICE.md](NOTICE.md) 与 [`LICENSES/`](LICENSES)。
