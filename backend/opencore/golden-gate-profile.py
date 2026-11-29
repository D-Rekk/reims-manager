"""Apply or revert the experimental macOS 27 Golden Gate Route A OpenCore relaxation profile."""
import copy
import pathlib
import plistlib
import sys

APPLE = '7C436110-AB2A-4BBB-A880-FE41995C9F82'
RELAX_CSR = bytes([0x03, 0x08, 0x00, 0x00])
BRIDGE_KEXT = 'ReimsMetalCompat.kext'
BRIDGE_ARGS = frozenset(('-reimsmetal', '-reimsmetaloff'))
GOLDEN_GATE_ARGS = (
    '-v',
    'keepsyms=1',
    'serial=3',
    'debug=0x108',
    '-lilubetaall',
    '-crypt_force_avx',
    'amfi_get_out_of_my_way=1',
    'amfi_force_policy=8',
    'ipc_control_port_options=0',
    'auxKCAtBoot=false',
)
RELAXATION_ONLY_ARGS = frozenset((
    '-lilubetaall',
    '-crypt_force_avx',
    'amfi_get_out_of_my_way=1',
    'amfi_force_policy=8',
    'ipc_control_port_options=0',
    'auxKCAtBoot=false',
))

# Canonical load order for macOS 27 Golden Gate Route A kexts when staged in EFI/OC/Kexts.
GOLDEN_GATE_KEXTS = (
    ('Lilu.kext', 'Contents/MacOS/Lilu', '25.0.0', '27.99.99', 'Lilu Golden Gate patcher'),
    ('RestrictEvents.kext', 'Contents/MacOS/RestrictEvents', '25.0.0', '27.99.99', 'RestrictEvents Golden Gate support'),
    ('CryptexFixup.kext', 'Contents/MacOS/CryptexFixup', '27.0.0', '27.99.99', 'CryptexFixup Golden Gate support'),
    ('IntelCommpage.kext', 'Contents/MacOS/IntelCommpage', '27.0.0', '27.99.99', 'IntelCommpage Golden Gate support'),
    ('HaoExec.kext', 'Contents/MacOS/HaoExec', '27.0.0', '27.99.99', 'HaoExec Golden Gate support'),
    ('Graft.kext', 'Contents/MacOS/Graft', '20.0.0', '', 'Binds and routes the owned guest kexts'),
    ('ReimsGraphics.kext', 'Contents/MacOS/ReimsGraphics', '20.0.0', '', 'The reims-graphics display, accelerator and device control'),
    ('RgfxGate.kext', 'Contents/MacOS/RgfxGate', '20.0.0', '', 'Installs the reims-graphics Metal bundle and admits it'),
)
GOLDEN_GATE_ONLY_KEXTS = frozenset((
    'CryptexFixup.kext',
    'IntelCommpage.kext',
    'HaoExec.kext',
    'Graft.kext',
    'ReimsGraphics.kext',
    'RgfxGate.kext',
))


def _kext_entry(bundle_path: str, executable_path: str, min_kernel: str, max_kernel: str, comment: str) -> dict:
    return {
        'Arch': 'x86_64',
        'BundlePath': bundle_path,
        'Comment': comment,
        'Enabled': True,
        'ExecutablePath': executable_path,
        'MaxKernel': max_kernel,
        'MinKernel': min_kernel,
        'PlistPath': 'Contents/Info.plist',
    }


def _reconcile_golden_gate_kexts(kernel: dict, kexts_dir: pathlib.Path | None) -> None:
    existing = [entry for entry in kernel.get('Add', []) if isinstance(entry, dict)]
    by_bundle: dict[str, dict] = {}
    others: list[dict] = []
    specs = {bundle: spec for spec in GOLDEN_GATE_KEXTS for bundle in (spec[0],)}

    for entry in existing:
        bundle = entry.get('BundlePath', '')
        if bundle == BRIDGE_KEXT:
            entry['Enabled'] = False
            others.append(entry)
        elif bundle in specs:
            by_bundle[bundle] = entry
        else:
            others.append(entry)

    has_staged_dir = kexts_dir is not None and kexts_dir.is_dir()
    ordered_gg: list[dict] = []
    for bundle, exe, min_k, max_k, comment in GOLDEN_GATE_KEXTS:
        entry = by_bundle.get(bundle)
        staged = has_staged_dir and (kexts_dir / bundle).is_dir()
        if entry is None and staged:
            entry = _kext_entry(bundle, exe, min_k, max_k, comment)
        if entry is not None:
            entry['Enabled'] = True
            if bundle in ('Lilu.kext', 'RestrictEvents.kext') and entry.get('MaxKernel', '') == '25.99.99':
                entry['MaxKernel'] = '27.99.99'
            ordered_gg.append(entry)

    if ordered_gg:
        kernel['Add'] = ordered_gg + others
    elif existing:
        kernel['Add'] = others


def patch_config(config: dict, enable: bool, kexts_dir: pathlib.Path | None = None) -> dict:
    """Return a copy of config with the Golden Gate PoC profile enabled or reverted."""
    result = copy.deepcopy(config)
    security = result.setdefault('Misc', {}).setdefault('Security', {})
    kernel = result.setdefault('Kernel', {})
    quirks = kernel.setdefault('Quirks', {})
    nvram = result.setdefault('NVRAM', {})
    add_apple = nvram.setdefault('Add', {}).setdefault(APPLE, {})
    delete_apple = nvram.setdefault('Delete', {}).setdefault(APPLE, [])

    raw_args = add_apple.get('boot-args', '')
    if not isinstance(raw_args, str):
        raw_args = ''
    tokens = [tok for tok in raw_args.split() if tok not in BRIDGE_ARGS]

    if enable:
        security['ScanPolicy'] = 0x301
        security['SecureBootModel'] = 'Disabled'
        security['DmgLoading'] = 'Any'
        quirks['DisableLinkeditJettison'] = True
        add_apple['csr-active-config'] = RELAX_CSR
        add_apple['boot-args'] = ' '.join(dict.fromkeys([*tokens, *GOLDEN_GATE_ARGS]))
        _reconcile_golden_gate_kexts(kernel, kexts_dir)
    else:
        security['ScanPolicy'] = 0x301
        security['SecureBootModel'] = 'x86legacy'
        security['DmgLoading'] = 'Signed'
        add_apple['csr-active-config'] = bytes(4)
        cleaned = [tok for tok in tokens if tok not in RELAXATION_ONLY_ARGS and not tok.startswith('amfi_force_policy=')]
        add_apple['boot-args'] = ' '.join(cleaned) if cleaned else '-v keepsyms=1 serial=3 debug=0x108'
        for entry in kernel.get('Add', []):
            if isinstance(entry, dict) and entry.get('BundlePath') in GOLDEN_GATE_ONLY_KEXTS:
                entry['Enabled'] = False

    for key in ('boot-args', 'csr-active-config'):
        if key not in delete_apple:
            delete_apple.append(key)

    return result


def main(argv: list[str]) -> None:
    if len(argv) not in (4, 6) or (len(argv) == 6 and argv[4] != '--kexts-dir'):
        raise SystemExit('Usage: golden-gate-profile.py <source.plist> <destination.plist> <Enable|Disable> [--kexts-dir <Kexts>]')
    source, destination, mode = argv[1:4]
    kexts_dir = pathlib.Path(argv[5]) if len(argv) == 6 else pathlib.Path(source).parent / 'Kexts'
    normalized = mode.strip().lower()
    if normalized not in ('enable', 'disable'):
        raise ValueError(f'Unknown Golden Gate profile mode: {mode}')
    config = plistlib.loads(pathlib.Path(source).read_bytes())
    updated = patch_config(config, enable=(normalized == 'enable'), kexts_dir=kexts_dir)
    pathlib.Path(destination).write_bytes(plistlib.dumps(updated, sort_keys=False))


if __name__ == '__main__':
    main(sys.argv)
