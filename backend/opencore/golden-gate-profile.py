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
    'amfi_get_out_of_my_way=1',
    'ipc_control_port_options=0',
    'auxKCAtBoot=false',
)
RELAXATION_ONLY_ARGS = frozenset((
    '-lilubetaall',
    'amfi_get_out_of_my_way=1',
    'ipc_control_port_options=0',
    'auxKCAtBoot=false',
))


def patch_config(config: dict, enable: bool) -> dict:
    """Return a copy of config with the Golden Gate PoC profile enabled or reverted."""
    result = copy.deepcopy(config)
    security = result.setdefault('Misc', {}).setdefault('Security', {})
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
        add_apple['csr-active-config'] = RELAX_CSR
        add_apple['boot-args'] = ' '.join(dict.fromkeys([*tokens, *GOLDEN_GATE_ARGS]))
        for entry in result.get('Kernel', {}).get('Add', []):
            if isinstance(entry, dict) and entry.get('BundlePath') == BRIDGE_KEXT:
                entry['Enabled'] = False
    else:
        security['ScanPolicy'] = 0x301
        security['SecureBootModel'] = 'x86legacy'
        security['DmgLoading'] = 'Signed'
        add_apple['csr-active-config'] = bytes(4)
        cleaned = [tok for tok in tokens if tok not in RELAXATION_ONLY_ARGS and not tok.startswith('amfi_force_policy=')]
        add_apple['boot-args'] = ' '.join(cleaned) if cleaned else '-v keepsyms=1 serial=3 debug=0x108'

    for key in ('boot-args', 'csr-active-config'):
        if key not in delete_apple:
            delete_apple.append(key)

    return result


def main(argv: list[str]) -> None:
    if len(argv) != 4:
        raise SystemExit('Usage: golden-gate-profile.py <source.plist> <destination.plist> <Enable|Disable>')
    source, destination, mode = argv[1:]
    normalized = mode.strip().lower()
    if normalized not in ('enable', 'disable'):
        raise ValueError(f'Unknown Golden Gate profile mode: {mode}')
    config = plistlib.loads(pathlib.Path(source).read_bytes())
    updated = patch_config(config, enable=(normalized == 'enable'))
    pathlib.Path(destination).write_bytes(plistlib.dumps(updated, sort_keys=False))


if __name__ == '__main__':
    main(sys.argv)
