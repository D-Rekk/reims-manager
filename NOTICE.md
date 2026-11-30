# Notices and Third-Party Licenses

Required Notice: Copyright (c) 2026 tqmane (https://github.com/tqmane/reims-manager)

Reims Manager is licensed under the **PolyForm Noncommercial License 1.0.0**
(`PolyForm-Noncommercial-1.0.0`). See [`LICENSE`](LICENSE) or
<https://polyformproject.org/licenses/noncommercial/1.0.0> for the full terms.

## Inherited & Third-Party Components

The initial Windows manager and backend were extracted from
[tqmane/reims-vgpu](https://github.com/tqmane/reims-vgpu) at
`d8b9c2afb778d456069bf54cb4cd40e4cc77a0e7`. Upstream-derived components retain
their original license terms (`GPL-2.0-or-later OR LGPL-3.0-or-later`), and the
corresponding license texts are retained in `LICENSES/`.

Portable packages also carry separately licensed, unmodified runtimes:

- [.NET](https://github.com/dotnet/runtime): MIT and included third-party notices.
- [PowerShell](https://github.com/PowerShell/PowerShell): MIT and included third-party notices.
- [Python](https://www.python.org/): PSF license and included license text.

Official URLs and pinned SHA256 values are in `tools/runtimes.json` and
copied into each package. Source control contains no runtime binaries.
Reims/QEMU engines are separate and retain their own license and source
requirements.

iPhone USB handoff bundles the unchanged signed
[libusb-win32](https://github.com/mcuee/libusb-win32) 1.4.0.2 driver package,
its GPL/LGPL license texts, and the released
[libusbK](https://github.com/mcuee/libusbk) 3.1.0.0 user-mode DLL under its
BSD license. Exact archive, payload and license pins are recorded in
`backend/iphone-usb-driver-lock.json`. Driver binaries are not committed.
The engine carries the corresponding libusb source revision and license.

Optional Wi-Fi compatibility includes an authored helper statically
linked to the MIT-licensed [ndisapi SDK](https://github.com/wiresock/ndisapi)
and [Microsoft GSL](https://github.com/microsoft/GSL). Exact source pins and
both license texts accompany the helper. The separately licensed Windows
Packet Filter driver is not bundled or committed; optional installation
downloads the official vendor package after explicit terms acceptance.
See [delivery and licensing](docs/wifi-macnat-contract.md).
