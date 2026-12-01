# Lessons

## Group PowerShell boolean guards before indexing

PowerShell evaluates `-and` and `-or` at the same precedence, from left to
right. `empty -or active -and rows[0]` can therefore read `rows[0]` even when
`empty` is true. The iPhone supervisor hit this during the physical absence
between unplug and reconnect, stopped its session, and restored the driver.

Write `empty -or (active -and rows[0])` and exercise both initial absence
and an actual disappear/reappear interval. Advancing an arrival timestamp
while leaving the device present does not reproduce a physical reconnect.

## Apple Account / iCloud login requires Apple OUI MAC, `built-in` `en0`, and `hv_vmm_present=0`

Changing `SerialNumber` / `MLB` / `SystemUUID` alone is not enough for Apple
Account / iCloud sign-in on macOS 24–27 VMs: QEMU's default `52:54:00` MAC OUI,
missing `DeviceProperties` `built-in=<01>` on `PciRoot(0x0)/Pci(0x3,0x0)` (`en0`),
and `kern.hv_vmm_present=1` cause sign-in failures, and macOS caches NVRAM /
`Hardware UUID` derivations in `OVMF_VARS.fd`.

Verified fixed on macOS 27.2.1 (`26B131`, Darwin `27.2.0`) on 2026-12-01 with all
four pieces applied together: Apple OUI MAC (`3c:22:fb:...` etc.) + matching
`ROM`, `DeviceProperties['Add']['PciRoot(0x0)/Pci(0x3,0x0)']['built-in'] = <01>`,
`apple-account.py` sysctl patches (`kern.hv_vmm_present=0`), and fresh `SystemUUID`
with reset `OVMF_VARS.fd` on identity regeneration.
