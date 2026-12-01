<div align="center">

<img src="docs/images/banner.png" alt="Reims Manager" width="900">

# Reims Manager

**Windows 11에서 Reims QEMU 기반 macOS 가상 머신을 관리하는 데스크톱 앱**

[English](README.md) · [日本語](README.ja.md) · **한국어** · [简体中文](README.zh-CN.md)

[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square&logo=windows11)](https://github.com/tqmane/reims-manager/actions/workflows/windows.yml)
[![.NET](https://img.shields.io/badge/.NET-10%20WPF-512BD4?style=flat-square&logo=dotnet)](src/ReimsManager/ReimsManager.csproj)
[![License](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-orange?style=flat-square)](LICENSE)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/dashboard-light.png">
  <img src="docs/images/dashboard-dark.png" alt="Reims Manager 대시보드" width="900">
</picture>

</div>

Reims Manager는 Reims 지원 QEMU 엔진(`WHPX` + Vulkan 기반 `reims-vgpu`) 위에서 macOS 가상 머신을 생성·설정·실행할 수 있는 Windows 11 네이티브 데스크톱 앱(.NET 10 WPF / Fluent Design)입니다.

## 주요 기능

- **Windows 11 네이티브 Fluent UI** — 시스템 라이트/다크 테마를 자동으로 따르며, **한국어·English·日本語·简体中文** 4개 언어를 재시작 없이 즉시 전환할 수 있습니다.
- **간편한 엔진 설정** — Reims QEMU, OpenCore, OVMF, GPU ROM, ISO 도구를 자동으로 다운로드하고 무결성을 검증합니다. 기존 `qemu-system-x86_64.exe`를 직접 지정할 수도 있습니다.
- **VM 라이브러리 및 디스크 가져오기** — 새 VM 생성(macOS 27 Golden Gate 구성 지원), `.reimsvm` 파일 열기, 기존 `VMDK` / `QCOW2` / `RAW` 디스크의 원본을 보존한 안전한 복제 가져오기를 지원합니다.
- **내장 / 분리형 콘솔** — 간결한 아이콘 전용 상단 컨트롤, 별도 창 분리 모드, 자동 숨김 전체 화면 툴바(`F11`로 전체 화면 전환, `Ctrl + Alt + Win`으로 입력 해제)를 제공합니다.
- **하드웨어·네트워크·클립보드** — CPU, 메모리, 스토리지, 해상도, 오디오, NAT / 유선 브리지 / Wi-Fi 호환 모드, SSH 기반 텍스트 클립보드 공유를 설정할 수 있습니다.
- **USB 및 iPhone/iPad 패스스루** — 호스트 USB 장치 목록 조회, VM별 자동 재연결 등록, `WinUSB` / `UsbDk` 백엔드 전환을 지원합니다.
- **OpenCore 및 게스트 애드온** — SMBIOS 식별 정보 관리와 [Metal/WebGL 게스트 브리지](docs/guest-bridge.md) 설치·관리를 지원합니다.

## 스크린샷

| 설정 화면 (라이트 / 다크) | 콘솔 화면 |
| :---: | :---: |
| <picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/settings-dark.png"><source media="(prefers-color-scheme: light)" srcset="docs/images/settings-light.png"><img src="docs/images/settings-dark.png" alt="VM 설정 화면"></picture> | ![콘솔 화면](docs/images/console-dark.png) |

| 앱 설정 및 언어 전환 |
| :---: |
| <img src="docs/images/app-settings-dark.png" alt="앱 설정 모달" width="520"> |

## 시스템 요구 사항

- **Windows 11 x64** (**Windows 하이퍼바이저 플랫폼 / WHPX** 활성화 필요)
- **Reims 지원 QEMU 엔진** (일반 QEMU 빌드에는 Reims 그래픽이 포함되어 있지 않습니다)
- 포터블 빌드에 `.NET`, `PowerShell`, `Python`이 내장되어 있어 별도 런타임 설치가 필요 없습니다

## 시작하기

1. [Actions → Windows build](https://github.com/tqmane/reims-manager/actions/workflows/windows.yml)에서 최신 포터블 ZIP을 받아 압축을 풀고 `ReimsManager.exe`를 실행합니다.
2. **엔진 설정**에서 호환 엔진을 자동으로 설치하거나, 이미 보유한 `qemu-system-x86_64.exe`를 선택합니다.
3. 좌측 상단의 **+** 버튼으로 새 macOS VM을 만들거나 기존 가상 디스크 / `.reimsvm` 파일을 엽니다.

### 명령줄 옵션

```powershell
ReimsManager.exe --root <engine-root> --qemu <qemu-executable>
ReimsManager.exe --open <machine.reimsvm>
ReimsManager.exe <machine.reimsvm>
```

설정 및 라이브러리 경로를 분리하려면 `REIMS_MANAGER_HOME` 환경 변수를 지정하세요.

## 소스에서 빌드하기

**Windows**, **.NET 10 SDK**, **PowerShell 7**이 필요합니다.

```powershell
./tools/fetch-runtimes.ps1
./tools/build.ps1
```

빌드가 완료되면 `artifacts/ReimsManager-win-x64.zip`과 `.sha256` 파일이 생성됩니다.

## 상세 문서

- [엔진 설정 및 소스 정보](docs/engine-setup.md)
- [콘솔 및 설정 명세](docs/console-and-settings.md)
- [Metal/WebGL 게스트 브리지](docs/guest-bridge.md)
- [iPhone / iPad USB 패스스루](docs/iphone-usb.md)
- [Wi-Fi 호환 모드 및 네트워크](docs/wifi-macnat-contract.md)

## 참고 사항

- 배포 빌드는 현재 **코드 서명되어 있지 않습니다**.
- Apple 소프트웨어, macOS 설치 이미지, VM 디스크 이미지, SMBIOS 정보 및 인증 정보는 포함되어 있지 않습니다.
- USB 드라이버(`WinUSB` / `UsbDk`) 설치 및 네트워크 브리지 설정에는 관리자 권한(UAC)이 필요하며 Windows 재부팅이 요구될 수 있습니다.

## 라이선스

Reims Manager는 **[PolyForm Noncommercial License 1.0.0](LICENSE)**(`PolyForm-Noncommercial-1.0.0`) 라이선스로 배포됩니다.

- **허용:** 개인, 교육, 연구 등 비상업적 목적의 사용·수정·재배포(라이선스 조건 준수 필요).
- **금지:** 저작권자의 별도 서면 허가 없는 상업적 이용.

포함된 런타임 및 서드파티 구성 요소의 라이선스 정보는 [NOTICE.md](NOTICE.md)와 [`LICENSES/`](LICENSES)를 참고하세요.
