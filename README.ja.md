<div align="center">

<img src="docs/images/banner.png" alt="Reims Manager" width="900">

# Reims Manager

**Windows 11 で Reims QEMU の macOS 仮想マシンを扱うためのデスクトップマネージャー**

[English](README.md) · **日本語** · [한국어](README.ko.md) · [简体中文](README.zh-CN.md)

[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square&logo=windows11)](https://github.com/tqmane/reims-manager/actions/workflows/windows.yml)
[![.NET](https://img.shields.io/badge/.NET-10%20WPF-512BD4?style=flat-square&logo=dotnet)](src/ReimsManager/ReimsManager.csproj)
[![License](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-orange?style=flat-square)](LICENSE)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/dashboard-light.png">
  <img src="docs/images/dashboard-dark.png" alt="Reims Manager ダッシュボード" width="900">
</picture>

</div>

Reims Manager は、Reims 対応の QEMU エンジン（`WHPX` + Vulkan ベースの `reims-vgpu`）上で macOS 仮想マシンの作成・設定・起動・操作を行うための Windows 11 ネイティブアプリ（.NET 10 WPF / Fluent Design）です。

## 主な機能

- **Windows 11 純正 Fluent UI** — ライト / ダークテーマに自動追従し、**日本語・English・한국어・简体中文** の 4 言語を再起動なしで切り替えられます。
- **エンジン自動セットアップ** — Reims QEMU、OpenCore、OVMF、GPU ROM、ISO ツールを自動ダウンロード＆ハッシュ検証します。手元の `qemu-system-x86_64.exe` を直接指定することも可能です。
- **VM ライブラリ & ディスク取り込み** — 新規 VM 作成（macOS 27 Golden Gate 構成にも対応）、`.reimsvm` の読み込み、既存の `VMDK` / `QCOW2` / `RAW` ディスクからの安全な複製取り込みに対応しています。
- **埋め込み / 別ウィンドウコンソール** — アイコン中心のシンプルな上部バー、別ウィンドウ切り離し、自動非表示の全画面ツールバー（`F11` で全画面切替、`Ctrl + Alt + Win` で入力解放）を備えています。
- **ハードウェア・ネットワーク・クリップボード** — CPU / メモリ / ストレージ / 解像度 / オーディオ設定、NAT・有線ブリッジ・Wi-Fi 互換モード、SSH 経由のテキストクリップボード共有に対応しています。
- **USB & iPhone / iPad パススルー** — ホスト上の USB デバイス一覧取得、VM ごとの自動再接続登録、`WinUSB` / `UsbDk` の転送方式切替が可能です。
- **OpenCore & ゲストアドオン** — SMBIOS の管理や、[Metal/WebGL ゲストブリッジ](docs/guest-bridge.md) の導入・切替を行えます。

## スクリーンショット

| 設定画面（ライト / ダーク対応） | コンソール画面 |
| :---: | :---: |
| <picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/settings-dark.png"><source media="(prefers-color-scheme: light)" srcset="docs/images/settings-light.png"><img src="docs/images/settings-dark.png" alt="VM 設定画面"></picture> | ![コンソール画面](docs/images/console-dark.png) |

| アプリ設定・言語切替 |
| :---: |
| <img src="docs/images/app-settings-dark.png" alt="アプリ設定モーダル" width="520"> |

## 動作環境

- **Windows 11 x64**（**Windows ハイパーバイザー プラットフォーム / WHPX** が有効であること）
- **Reims 対応 QEMU エンジン**（通常の QEMU には Reims グラフィックスが含まれていません）
- ポータブル版には `.NET`・`PowerShell`・`Python` が同梱されているため、別途ランタイムを入れる必要はありません

## 使い方

1. [Actions → Windows build](https://github.com/tqmane/reims-manager/actions/workflows/windows.yml) から最新のポータブル ZIP をダウンロードして展開し、`ReimsManager.exe` を起動します。
2. **エンジンを準備** から対応エンジンを自動導入するか、既存の `qemu-system-x86_64.exe` を指定します。
3. 左上の **+** から新しい macOS VM を作成するか、既存の仮想ディスク / `.reimsvm` ファイルを開きます。

### コマンドライン引数

```powershell
ReimsManager.exe --root <engine-root> --qemu <qemu-executable>
ReimsManager.exe --open <machine.reimsvm>
ReimsManager.exe <machine.reimsvm>
```

設定やライブラリ保存先を分離したい場合は、環境変数 `REIMS_MANAGER_HOME` を指定できます。

## ソースからのビルド

**Windows**、**.NET 10 SDK**、**PowerShell 7** が必要です。

```powershell
./tools/fetch-runtimes.ps1
./tools/build.ps1
```

完了すると `artifacts/ReimsManager-win-x64.zip` と `.sha256` ファイルが生成されます。

## 詳細ドキュメント

- [エンジンのセットアップと取得元](docs/engine-setup.md)
- [コンソールと設定の仕様](docs/console-and-settings.md)
- [Metal/WebGL ゲストブリッジ](docs/guest-bridge.md)
- [iPhone / iPad USB パススルー](docs/iphone-usb.md)
- [Wi-Fi 互換モードとネットワーク](docs/wifi-macnat-contract.md)

## 注意事項

- 配布ビルドは現在 **コード署名されていません**。
- Apple 製ソフトウェア、macOS インストーラー、VM ディスクイメージ、SMBIOS 情報、認証情報などは一切含まれていません。
- USB ドライバー（`WinUSB` / `UsbDk`）やネットワークブリッジの導入には管理者権限（UAC）が必要で、Windows の再起動を求められる場合があります。

## ライセンス

Reims Manager は **[PolyForm Noncommercial License 1.0.0](LICENSE)**（`PolyForm-Noncommercial-1.0.0`）の下で提供されています。

- **許可される利用:** 個人利用、学習、研究、その他非商用目的での使用・改変・再配布（ライセンス条項に従う必要があります）。
- **禁止される利用:** 著作権者の別途書面による許諾のない商用利用。

同梱ランタイムおよびサードパーティ製コンポーネントのライセンス表記は [NOTICE.md](NOTICE.md) と [`LICENSES/`](LICENSES) を参照してください。
