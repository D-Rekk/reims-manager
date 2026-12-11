"""Authored fixtures for the shipped OpenCore configuration patches."""
import copy
from pathlib import Path
import plistlib
import runpy
import sys
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parents[1]/'opencore'
APPLE = '7C436110-AB2A-4BBB-A880-FE41995C9F82'


class OpenCorePatches(unittest.TestCase):
    def test_base_and_reversible_version_scoped_account_patch(self):
        original = {'ACPI': {}, 'Booter': {'Quirks': {}}, 'DeviceProperties': {},
                    'Kernel': {'Emulate': {}, 'Quirks': {}},
                    'Misc': {'Boot': {}, 'Debug': {}, 'Serial': {}, 'Security': {}},
                    'NVRAM': {'Add': {}, 'Delete': {}}, 'PlatformInfo': {'Generic': {}},
                    'UEFI': {'Drivers': [{'Path': 'OpenRuntime.efi', 'Enabled': True, 'Arguments': '', 'Comment': ''}], 'Output': {}}}
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            source, base, patched, removed = [root/n for n in ('sample.plist', 'base.plist', 'account.plist', 'removed.plist')]
            source.write_bytes(plistlib.dumps(original))
            def run(name, *args):
                previous = sys.argv
                try:
                    sys.argv = [name, *map(str, args)]
                    runpy.run_path(str(SCRIPTS/name), run_name='__main__')
                finally:
                    sys.argv = previous
            run('base.py', source, base)
            result = plistlib.loads(base.read_bytes())
            self.assertEqual(result['NVRAM']['Add'][APPLE]['csr-active-config'], bytes(4))
            self.assertEqual(result['PlatformInfo']['Generic']['SystemProductName'], 'iMac20,1')
            self.assertEqual(result['Misc']['Security']['SecureBootModel'], 'x86legacy')
            self.assertEqual(result['Misc']['Security']['ScanPolicy'], (1 << 0) | (1 << 8) | (1 << 9))
            self.assertFalse(result['Misc']['Boot']['HideAuxiliary'])
            self.assertEqual(result['DeviceProperties']['Add']['PciRoot(0x0)/Pci(0x3,0x0)'], {'built-in': b'\x01'})
            self.assertEqual(plistlib.loads(source.read_bytes()), original)
            result['Kernel']['Patch'].append({'Comment': 'Keep unrelated patch'})
            result['Kernel']['Patch'].append({'Comment': 'Reims Tahoe 25.4.0 legacy'})
            base.write_bytes(plistlib.dumps(result))
            run('apple-account.py', base, patched, 'Enable')
            enabled = plistlib.loads(patched.read_bytes())
            additions = enabled['Kernel']['Patch'][1:]
            self.assertEqual(len(additions), 2)
            for patch in additions:
                self.assertEqual(patch['MinKernel'], '24.0.0')
                self.assertEqual(patch['MaxKernel'], '27.99.99')
                self.assertEqual(len(patch['Find']), len(patch['Replace']))
            self.assertEqual(enabled['NVRAM'], result['NVRAM'])
            run('apple-account.py', patched, removed, 'Enable')
            self.assertEqual(plistlib.loads(removed.read_bytes()), enabled)
            run('apple-account.py', patched, removed, 'Disable')
            expected_after_disable = copy.deepcopy(result)
            expected_after_disable['Kernel']['Patch'] = [
                p for p in expected_after_disable['Kernel']['Patch']
                if not p.get('Comment', '').startswith('Reims Tahoe 25.4.0 ')
            ]
            self.assertEqual(plistlib.loads(removed.read_bytes()), expected_after_disable)

    def test_explicit_boot_profile_preserves_identity_and_other_settings(self):
        with tempfile.TemporaryDirectory() as tmp:
            source, destination = Path(tmp)/'source.plist', Path(tmp)/'candidate.plist'
            original = {'Misc': {'Security': {'ScanPolicy': 0x7fffffff, 'SecureBootModel': 'x86legacy'},
                                 'Boot': {'HideAuxiliary': True, 'Timeout': 5}},
                        'PlatformInfo': {'Generic': {'SystemUUID': 'fixture-identity'}}, 'Kernel': {'Patch': ['keep']}}
            source.write_bytes(plistlib.dumps(original)); before = source.read_bytes()
            previous = sys.argv
            try:
                sys.argv = ['boot-policy.py', str(source), str(destination)]
                runpy.run_path(str(SCRIPTS/'boot-policy.py'), run_name='__main__')
            finally:
                sys.argv = previous
            expected = copy.deepcopy(original); expected['Misc']['Security']['ScanPolicy'] = 0x301
            self.assertEqual(plistlib.loads(destination.read_bytes()), expected)
            self.assertEqual(source.read_bytes(), before)

    def test_golden_gate_poc_profile_relaxes_and_reverts_cleanly(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            source, enabled_p, reverted_p = root/'source.plist', root/'enabled.plist', root/'reverted.plist'
            original = {
                'Kernel': {
                    'Add': [
                        {'BundlePath': 'Lilu.kext', 'Enabled': True},
                        {'BundlePath': 'ReimsMetalCompat.kext', 'Enabled': True},
                    ],
                    'Patch': [{'Comment': 'Keep kernel patch'}],
                },
                'Misc': {'Security': {'ScanPolicy': 0x301, 'SecureBootModel': 'x86legacy', 'DmgLoading': 'Signed'}},
                'NVRAM': {
                    'Add': {APPLE: {'boot-args': '-v keepsyms=1 -reimsmetal amfi_force_policy=8', 'csr-active-config': bytes(4)}},
                    'Delete': {APPLE: ['boot-args']},
                },
                'PlatformInfo': {'Generic': {'SystemUUID': 'fixture-identity'}},
            }
            source.write_bytes(plistlib.dumps(original))
            def run_script(*args):
                previous = sys.argv
                try:
                    sys.argv = ['golden-gate-profile.py', *map(str, args)]
                    runpy.run_path(str(SCRIPTS/'golden-gate-profile.py'), run_name='__main__')
                finally:
                    sys.argv = previous

            run_script(source, enabled_p, 'Enable')
            enabled = plistlib.loads(enabled_p.read_bytes())
            self.assertEqual(enabled['PlatformInfo'], original['PlatformInfo'])
            self.assertEqual(enabled['Kernel']['Patch'][0], original['Kernel']['Patch'][0])
            self.assertTrue(any('getattrlist ENOTTY' in p.get('Comment', '') and p.get('Enabled') for p in enabled['Kernel']['Patch']))
            self.assertTrue(enabled['Kernel']['Quirks']['DisableLinkeditJettison'])
            self.assertEqual(enabled['Misc']['Security']['SecureBootModel'], 'Disabled')
            self.assertEqual(enabled['Misc']['Security']['DmgLoading'], 'Any')
            self.assertEqual(enabled['NVRAM']['Add'][APPLE]['csr-active-config'], bytes([0x03, 0x08, 0x00, 0x00]))
            args_enabled = enabled['NVRAM']['Add'][APPLE]['boot-args'].split()
            for token in ('-lilubetaall', '-crypt_force_avx', 'amfi_get_out_of_my_way=1', 'ipc_control_port_options=0', 'auxKCAtBoot=false'):
                self.assertIn(token, args_enabled)
            self.assertNotIn('amfi_force_policy=8', args_enabled)
            self.assertNotIn('-reimsmetal', args_enabled)
            self.assertFalse(enabled['Kernel']['Add'][1]['Enabled'])
            self.assertIn('csr-active-config', enabled['NVRAM']['Delete'][APPLE])

            # Idempotent re-enable
            re_enabled_p = root/'re_enabled.plist'
            run_script(enabled_p, re_enabled_p, 'Enable')
            self.assertEqual(plistlib.loads(re_enabled_p.read_bytes()), enabled)

            # Revert restores strict security and CSR
            run_script(enabled_p, reverted_p, 'Disable')
            reverted = plistlib.loads(reverted_p.read_bytes())
            self.assertEqual(reverted['Misc']['Security']['SecureBootModel'], 'x86legacy')
            self.assertEqual(reverted['Misc']['Security']['DmgLoading'], 'Signed')
            self.assertEqual(reverted['NVRAM']['Add'][APPLE]['csr-active-config'], bytes(4))
            args_reverted = reverted['NVRAM']['Add'][APPLE]['boot-args'].split()
            for token in ('-lilubetaall', '-crypt_force_avx', 'amfi_get_out_of_my_way=1', 'amfi_force_policy=8', 'ipc_control_port_options=0', 'auxKCAtBoot=false'):
                self.assertNotIn(token, args_reverted)
            self.assertEqual(reverted['PlatformInfo'], original['PlatformInfo'])

    def test_golden_gate_profile_registers_staged_kexts(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            oc_dir = root/'EFI'/'OC'
            kexts_dir = oc_dir/'Kexts'
            for name in ('Graft.kext', 'ReimsGraphics.kext', 'RgfxGate.kext', 'Lilu.kext', 'RestrictEvents.kext'):
                (kexts_dir/name/'Contents').mkdir(parents=True)
            plist = oc_dir/'config.plist'
            enabled_p = oc_dir/'enabled.plist'
            reverted_p = oc_dir/'reverted.plist'
            original = {
                'Kernel': {
                    'Add': [{'BundlePath': 'ReimsMetalCompat.kext', 'Enabled': True}],
                    'Quirks': {'DisableLinkeditJettison': False},
                },
                'Misc': {'Security': {'ScanPolicy': 0x301, 'SecureBootModel': 'x86legacy', 'DmgLoading': 'Signed'}},
                'NVRAM': {
                    'Add': {APPLE: {'boot-args': '-v keepsyms=1 -reimsmetal amfi_force_policy=8', 'csr-active-config': bytes(4)}},
                    'Delete': {APPLE: ['boot-args']},
                },
            }
            plist.write_bytes(plistlib.dumps(original))
            previous = sys.argv
            try:
                sys.argv = ['golden-gate-profile.py', str(plist), str(enabled_p), 'Enable']
                runpy.run_path(str(SCRIPTS/'golden-gate-profile.py'), run_name='__main__')
                sys.argv = ['golden-gate-profile.py', str(enabled_p), str(reverted_p), 'Disable']
                runpy.run_path(str(SCRIPTS/'golden-gate-profile.py'), run_name='__main__')
            finally:
                sys.argv = previous

            enabled = plistlib.loads(enabled_p.read_bytes())
            bundles = [(e['BundlePath'], e['Enabled']) for e in enabled['Kernel']['Add']]
            self.assertEqual(bundles, [
                ('Lilu.kext', True),
                ('RestrictEvents.kext', True),
                ('Graft.kext', True),
                ('ReimsGraphics.kext', True),
                ('RgfxGate.kext', True),
                ('RgfxPointerFix.kext', True),
                ('ReimsMetalCompat.kext', False),
            ])
            self.assertTrue((kexts_dir/'RgfxPointerFix.kext'/'Contents'/'MacOS'/'RgfxPointerFix').is_file())
            self.assertTrue((kexts_dir/'RgfxPointerFix.kext'/'Contents'/'Info.plist').is_file())
            reverted = plistlib.loads(reverted_p.read_bytes())
            by_name = {e['BundlePath']: e['Enabled'] for e in reverted['Kernel']['Add']}
            self.assertFalse(by_name['Graft.kext'])
            self.assertFalse(by_name['ReimsGraphics.kext'])
            self.assertFalse(by_name['RgfxGate.kext'])
            self.assertFalse(by_name['RgfxPointerFix.kext'])
            self.assertTrue(by_name['Lilu.kext'])
            hfs_en = [p for p in enabled['Kernel']['Patch'] if 'getattrlist ENOTTY' in p.get('Comment', '')]
            self.assertEqual(len(hfs_en), 1)
            self.assertTrue(hfs_en[0]['Enabled'])
            self.assertEqual(hfs_en[0]['Identifier'], 'kernel')
            hfs_rev = [p for p in reverted['Kernel']['Patch'] if 'getattrlist ENOTTY' in p.get('Comment', '')]
            self.assertEqual(len(hfs_rev), 1)
            self.assertFalse(hfs_rev[0]['Enabled'])

    def test_golden_gate_profile_stages_apfs_cryptex_commpage_haoexec_and_patches(self):
        import json
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            oc_dir = root/'EFI'/'OC'
            kexts_dir = oc_dir/'Kexts'
            drivers_dir = oc_dir/'Drivers'
            drivers_dir.mkdir(parents=True)
            (drivers_dir/'apfs.efi').write_bytes(b'MZfake-apfs')
            for name in ('Lilu.kext', 'RestrictEvents.kext', 'CryptexFixup.kext', 'IntelCommpage.kext',
                         'HaoExec.kext', 'Graft.kext', 'ReimsGraphics.kext', 'RgfxGate.kext'):
                (kexts_dir/name/'Contents').mkdir(parents=True)
            plist = oc_dir/'config.plist'
            enabled_p = oc_dir/'enabled.plist'
            patches_p = root/'patches.json'
            patches_p.write_text(json.dumps({
                'schema': 1,
                'patches': [
                    {
                        'Arch': 'x86_64', 'Comment': 'Initialize early VM range before reservation',
                        'Enabled': True, 'Find': '48c705', 'Replace': '50488d',
                        'Identifier': 'kernel', 'MinKernel': '27.2.0', 'MaxKernel': '27.2.0',
                    },
                    {
                        'Arch': 'x86_64', 'Comment': 'hao: hardened programs keep the dyld environment policy (AMFI)',
                        'Enabled': True, 'Find': '4531e4', 'Replace': '909090',
                        'Identifier': 'com.apple.driver.AppleMobileFileIntegrity', 'MinKernel': '27.2.0', 'MaxKernel': '27.2.0',
                    },
                ],
            }), encoding='utf-8')
            original = {
                'Kernel': {'Add': [], 'Patch': [], 'Quirks': {}},
                'UEFI': {'Drivers': [{'Path': 'OpenRuntime.efi', 'Enabled': True, 'Arguments': '', 'Comment': ''}]},
                'Misc': {'Security': {'ScanPolicy': 0x301, 'SecureBootModel': 'x86legacy', 'DmgLoading': 'Signed'}},
                'NVRAM': {'Add': {APPLE: {'boot-args': '-v'}}, 'Delete': {APPLE: []}},
            }
            plist.write_bytes(plistlib.dumps(original))
            previous = sys.argv
            try:
                sys.argv = ['golden-gate-profile.py', str(plist), str(enabled_p), 'Enable', '--kernel-patches', str(patches_p)]
                runpy.run_path(str(SCRIPTS/'golden-gate-profile.py'), run_name='__main__')
            finally:
                sys.argv = previous

            enabled = plistlib.loads(enabled_p.read_bytes())
            self.assertEqual([e['BundlePath'] for e in enabled['Kernel']['Add']], [
                'Lilu.kext', 'RestrictEvents.kext', 'CryptexFixup.kext', 'IntelCommpage.kext',
                'HaoExec.kext', 'Graft.kext', 'ReimsGraphics.kext', 'RgfxGate.kext', 'RgfxPointerFix.kext',
            ])
            drv_paths = [d['Path'] for d in enabled['UEFI']['Drivers'] if d.get('Enabled')]
            self.assertIn('apfs.efi', drv_paths)
            self.assertEqual(len(enabled['Kernel']['Patch']), 3)
            self.assertEqual(enabled['Kernel']['Patch'][0]['Find'], b'\x48\xc7\x05')
            self.assertIn('getattrlist ENOTTY', enabled['Kernel']['Patch'][2]['Comment'])

    def test_rgfx_pointer_fix_bundle_and_only_if_changed_cli(self):
        import struct
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            kexts_dir = root/'Kexts'
            kexts_dir.mkdir()
            plist = root/'config.plist'
            out_plist = root/'out.plist'
            plist.write_bytes(plistlib.dumps({'Kernel': {'Add': [{'BundlePath': 'RgfxGate.kext', 'Enabled': True}]}}))
            previous = sys.argv
            try:
                sys.argv = [
                    'rgfx_pointer_fix.py',
                    '--kexts-dir', str(kexts_dir),
                    '--config', str(plist),
                    '--out-config', str(out_plist),
                    '--only-if-changed',
                ]
                runpy.run_path(str(SCRIPTS/'rgfx_pointer_fix.py'), run_name='__main__')
            finally:
                sys.argv = previous

            self.assertTrue(out_plist.is_file())
            macho = (kexts_dir/'RgfxPointerFix.kext'/'Contents'/'MacOS'/'RgfxPointerFix').read_bytes()
            magic, cputype, _, filetype = struct.unpack_from('<IIII', macho, 0)
            self.assertEqual(magic, 0xFEEDFACF)
            self.assertEqual(cputype, 0x01000007)
            self.assertEqual(filetype, 11)
            self.assertIn(b'_kmod_info\x00', macho)

            info = plistlib.loads((kexts_dir/'RgfxPointerFix.kext'/'Contents'/'Info.plist').read_bytes())
            self.assertTrue(info['AppleKernelExternalComponent'])
            pers = info['IOKitPersonalities']
            self.assertEqual(pers['RgfxPointerMouse']['IOPropertyMatch'], {'VendorID': 0x1234, 'ProductID': 0x5247})
            self.assertEqual(pers['RgfxPointerScroller']['IOPropertyMatch'], {'VendorID': 0x1234, 'ProductID': 0x5248})

            # Second run against already-updated plist with --only-if-changed must not emit duplicate file
            out2 = root/'out2.plist'
            previous = sys.argv
            try:
                sys.argv = [
                    'rgfx_pointer_fix.py',
                    '--kexts-dir', str(kexts_dir),
                    '--config', str(out_plist),
                    '--out-config', str(out2),
                    '--only-if-changed',
                ]
                runpy.run_path(str(SCRIPTS/'rgfx_pointer_fix.py'), run_name='__main__')
            finally:
                sys.argv = previous
            self.assertFalse(out2.exists())


if __name__ == '__main__':
    unittest.main()
