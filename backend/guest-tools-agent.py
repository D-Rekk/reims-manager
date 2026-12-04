#!/usr/bin/env python3
"""macOS Guest Tools agent for Reims Manager HTTP + WebDAV bridge.

Syncs bidirectional UTF-8 text and PNG images with the host clipboard and mounts
configured WebDAV shared folders / read-only drives under ~/ReimsShared.
"""
from __future__ import annotations

import base64
import hashlib
import json
import os
from pathlib import Path
import plistlib
import struct
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

CONFIG_PATH = Path.home() / 'Library' / 'Application Support' / 'ReimsGuestTools' / 'config.json'
AGENT_LABEL = 'com.reims.guesttools'
PREPARED_APPS_DIR = Path.home() / 'Applications' / 'Reims ARM64 Apps'
_NO_PROXY_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def pick_python_executable() -> str:
    candidates = [
        '/usr/local/lib/hao/python/bin/python3',
        '/private/var/db/reims-arm64-tools/python/bin/python3',
        '/Library/Frameworks/Python.framework/Versions/Current/bin/python3',
        '/usr/local/bin/python3',
        '/opt/homebrew/bin/python3',
        sys.executable,
        '/usr/bin/python3',
    ]
    for cand in candidates:
        if not cand or not os.path.isfile(cand) or not os.access(cand, os.X_OK):
            continue
        if os.path.realpath(cand) == '/usr/bin/python3':
            try:
                res = subprocess.run([cand, '--version'], capture_output=True, text=True, timeout=2)
                if res.returncode != 0:
                    continue
            except Exception:
                continue
        return cand
    return sys.executable or '/usr/bin/python3'


def _first_existing(paths: list[str]) -> str | None:
    for p in paths:
        if os.path.exists(p):
            return p
    return None


def find_hao_paths() -> dict:
    hao_cli = _first_existing([
        '/usr/libexec/hao',
        '/usr/local/lib/hao/hao',
        '/private/var/db/reims-arm64-tools/bin/hao',
        '/usr/local/bin/hao',
    ])
    stub = _first_existing([
        '/usr/local/lib/hao/hao-stub',
        '/usr/local/lib/hao/bin/hao-stub',
        '/private/var/db/reims-arm64-tools/bin/hao-stub',
        '/usr/local/bin/hao-stub',
    ])
    stub_obj = _first_existing([
        '/usr/local/lib/hao/front/stub.o',
        '/usr/local/lib/hao/stub.o',
        '/private/var/db/reims-arm64-tools/bin/front/stub.o',
        '/private/var/db/reims-arm64-tools/bin/stub.o',
    ])
    watch = _first_existing([
        '/private/var/db/reims-arm64-tools/tools/hao-watch-apps',
        '/usr/local/lib/hao/tools/hao-watch-apps',
        '/usr/local/bin/hao-watch-apps',
    ])
    embed = _first_existing([
        '/private/var/db/reims-arm64-tools/tools/hao-embed',
        '/usr/local/lib/hao/tools/hao-embed',
        '/usr/local/bin/hao-embed',
    ])
    dylib = _first_existing([
        '/usr/lib/hao/libhao.dylib',
        '/usr/local/lib/hao/libhao.dylib',
        '/private/var/db/reims-arm64-tools/bin/libhao.dylib',
        '/usr/lib/libhao.dylib',
    ])
    kext = _first_existing([
        '/Library/Extensions/HaoExec.kext',
        '/System/Library/Extensions/HaoExec.kext',
    ])
    clang = _first_existing([
        '/Library/Developer/CommandLineTools/usr/bin/clang',
        '/Applications/Xcode.app/Contents/Developer/Toolchains/XcodeDefault.xctoolchain/usr/bin/clang',
    ])
    return {
        'hao_cli_path': hao_cli,
        'stub_path': stub,
        'stub_obj_path': stub_obj,
        'watch_apps_path': watch,
        'embed_path': embed,
        'dylib_path': dylib,
        'kext_path': kext,
        'clang_path': clang,
        'python_path': pick_python_executable(),
    }


def _cputype_to_arch(cputype: int, cpusubtype: int) -> str | None:
    sub = cpusubtype & 0xff
    if cputype == 0x01000007:
        return 'x86_64h' if sub == 8 else 'x86_64'
    if cputype == 0x0100000c:
        return 'arm64e' if sub == 2 else 'arm64'
    if cputype == 7:
        return 'i386'
    return None


def _macho_architectures(exe: Path) -> list[str]:
    try:
        with exe.open('rb') as f:
            head = f.read(8)
            if len(head) < 8:
                return []
            magic = struct.unpack('>I', head[:4])[0]
            arches: list[str] = []

            def add(arch: str | None) -> None:
                if arch and arch not in arches:
                    arches.append(arch)

            if magic in (0xcafebabe, 0xbebafeca):
                endian = '>' if magic == 0xcafebabe else '<'
                nfat = struct.unpack(endian + 'I', head[4:8])[0]
                if nfat == 0 or nfat > 64:
                    return []
                raw = f.read(nfat * 20)
                for i in range(nfat):
                    off = i * 20
                    if off + 20 > len(raw):
                        break
                    ct, cst, _, _, _ = struct.unpack_from(endian + 'IIIII', raw, off)
                    add(_cputype_to_arch(ct, cst))
                return arches

            if magic in (0xcafebabf, 0xbfbafeca):
                endian = '>' if magic == 0xcafebabf else '<'
                nfat = struct.unpack(endian + 'I', head[4:8])[0]
                if nfat == 0 or nfat > 64:
                    return []
                raw = f.read(nfat * 32)
                for i in range(nfat):
                    off = i * 32
                    if off + 32 > len(raw):
                        break
                    ct, cst, _, _, _, _ = struct.unpack_from(endian + 'IIQQII', raw, off)
                    add(_cputype_to_arch(ct, cst))
                return arches

            if magic in (0xfeedfacf, 0xfeedface):
                rest = f.read(4)
                if len(rest) == 4:
                    ct = struct.unpack('>I', head[4:8])[0]
                    cst = struct.unpack('>I', rest)[0]
                    add(_cputype_to_arch(ct, cst))
                return arches

            if magic in (0xcffaedfe, 0xcefaedfe):
                rest = f.read(4)
                if len(rest) == 4:
                    ct = struct.unpack('<I', head[4:8])[0]
                    cst = struct.unpack('<I', rest)[0]
                    add(_cputype_to_arch(ct, cst))
                return arches
    except Exception:
        pass
    return []


def _app_executable(app_path: Path) -> Path | None:
    info_plist = app_path / 'Contents' / 'Info.plist'
    if not info_plist.is_file():
        return None
    try:
        info = plistlib.loads(info_plist.read_bytes())
        exe_name = info.get('CFBundleExecutable')
        if not exe_name:
            return None
        exe = app_path / 'Contents' / 'MacOS' / exe_name
        return exe if exe.is_file() else None
    except Exception:
        return None


def _app_architectures(app_path: Path) -> list[str]:
    exe = _app_executable(app_path)
    if not exe:
        return []
    return _macho_architectures(exe)


def detect_hao_status() -> dict:
    hp = find_hao_paths()
    PREPARED_APPS_DIR.mkdir(mode=0o700, parents=True, exist_ok=True)
    prepared_names = sorted(p.name for p in PREPARED_APPS_DIR.glob('*.app'))
    apps = []
    seen = set()
    for base in (Path('/Applications'), Path.home() / 'Applications'):
        if not base.is_dir() or base == PREPARED_APPS_DIR:
            continue
        for app in sorted(base.glob('*.app')):
            if app == PREPARED_APPS_DIR or str(app) in seen:
                continue
            seen.add(str(app))
            arches = _app_architectures(app)
            if any(a in ('arm64', 'arm64e') for a in arches):
                prep = PREPARED_APPS_DIR / app.name
                has_x64 = any(a in ('x86_64', 'x86_64h') for a in arches)
                apps.append({
                    'name': app.name,
                    'path': str(app),
                    'arches': arches,
                    'arm64_only': not has_x64,
                    'prepared': prep.exists(),
                    'prepared_path': str(prep) if prep.exists() else None,
                })
    runtime_available = bool(hp['hao_cli_path'] and hp['dylib_path'])
    app_wrapper_available = bool(hp['stub_path'] and hp['watch_apps_path'])
    available = bool(runtime_available or app_wrapper_available)
    return {
        'schema': 1,
        'available': available,
        'runtime_available': runtime_available,
        'app_wrapper_available': app_wrapper_available,
        'clang_available': bool(hp['clang_path']),
        'arch_label': 'x86_64 + ARM64 (Hao)' if available else 'x86_64',
        'prepared_dir': str(PREPARED_APPS_DIR),
        'prepared_apps': prepared_names,
        'arm64_apps': apps,
        **hp,
    }


def _strip_quarantine_and_perms(bundle: Path) -> None:
    subprocess.run(['/usr/bin/xattr', '-dr', 'com.apple.quarantine', str(bundle)], capture_output=True, check=False)


def sync_hao_watch_once(hp: dict | None = None, directory: Path | None = None, set_arm_name: str | None = None) -> tuple[int, str, str]:
    hp = hp or find_hao_paths()
    if not hp['watch_apps_path'] or not hp['stub_path']:
        return 1, '', 'Hao ARM64 tools are not installed in this VM.'
    scan_dir = directory or Path('/Applications')
    if not scan_dir.is_dir():
        return 0, '', ''
    PREPARED_APPS_DIR.mkdir(mode=0o700, parents=True, exist_ok=True)
    os.chmod(PREPARED_APPS_DIR, 0o700)
    cmd = [hp['python_path'], '-I', hp['watch_apps_path'], str(scan_dir), '--output', str(PREPARED_APPS_DIR), '--stub', hp['stub_path']]
    if set_arm_name:
        cmd.extend(['--set-arm', set_arm_name])
    res = subprocess.run(cmd, capture_output=True, text=True, timeout=180)
    return res.returncode, res.stdout, res.stderr


def prepare_arm64_app(app_path_str: str, force_arm: bool = False) -> dict:
    app = Path(app_path_str.strip()).expanduser()
    if not app.is_dir() or app.suffix != '.app':
        raise FileNotFoundError(f'macOS .app bundle not found: {app_path_str}')
    hp = find_hao_paths()
    runtime_available = bool(hp['hao_cli_path'] and hp['dylib_path'])
    app_wrapper_available = bool(hp['watch_apps_path'] and hp['stub_path'])
    if not runtime_available and not app_wrapper_available:
        raise RuntimeError('Golden Gate Hao ARM64 tools are missing in this VM.')

    _strip_quarantine_and_perms(app)
    arches = _app_architectures(app)
    has_arm = any(a in ('arm64', 'arm64e') for a in arches)
    has_x64 = any(a in ('x86_64', 'x86_64h') for a in arches)
    if has_x64 and not force_arm:
        return {'schema': 1, 'ok': True, 'prepared_path': str(app), 'mode': 'native_x86_64', 'arches': arches}

    last_err = ''
    if app_wrapper_available:
        set_arm = app.name if (force_arm or has_x64) else None
        rc, out, err = sync_hao_watch_once(hp, app.parent, set_arm_name=set_arm)
        prep = PREPARED_APPS_DIR / app.name
        if rc == 0 and prep.exists():
            return {'schema': 1, 'ok': True, 'prepared_path': str(prep), 'mode': 'hao_watch_apps', 'arches': arches}
        last_err = (err or out).strip()

    if runtime_available and _app_executable(app) and (has_arm or not arches):
        res = {
            'schema': 1,
            'ok': True,
            'prepared_path': str(app),
            'mode': 'hao_direct',
            'arches': arches,
            'needs_clt': not bool(hp['clang_path']),
        }
        if last_err:
            res['wrapper_warning'] = last_err
        return res

    if not hp['clang_path']:
        raise RuntimeError(
            f'hao-watch-apps failed ({last_err or "wrapper tools unavailable"}). '
            '署名・entitlement 付き ARM64 専用 .app の再リンクには macOS 側で xcode-select --install (Command Line Tools) が必要です。'
        )
    raise RuntimeError(f'hao-watch-apps failed: {last_err}')


def run_arm64_app(app_path_str: str, force_arm: bool = False) -> dict:
    prep_res = prepare_arm64_app(app_path_str, force_arm=force_arm)
    target = prep_res['prepared_path']
    if prep_res.get('mode') == 'hao_direct':
        hp = find_hao_paths()
        exe = _app_executable(Path(target))
        if not hp['hao_cli_path'] or not exe:
            raise RuntimeError(f'Hao CLI or executable not found for direct launch: {target}')
        subprocess.Popen(
            [hp['hao_cli_path'], str(exe)],
            start_new_session=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        return {**prep_res, 'launched': True}
    open_res = subprocess.run(['/usr/bin/open', target], capture_output=True, text=True, timeout=15)
    if open_res.returncode != 0:
        raise RuntimeError(f'open failed ({open_res.returncode}): {open_res.stderr.strip() or open_res.stdout.strip()}')
    return {**prep_res, 'launched': True}


def load_config() -> dict:
    if not CONFIG_PATH.is_file():
        return {}
    return json.loads(CONFIG_PATH.read_text(encoding='utf-8'))


def http_req(url: str, token: str, method: str = 'GET', data: bytes | None = None,
             headers: dict[str, str] | None = None) -> tuple[int, dict[str, str], bytes]:
    hdrs = {'Authorization': f'Bearer {token}'}
    if headers:
        hdrs.update(headers)
    req = urllib.request.Request(url, data=data, method=method, headers=hdrs)
    opener = _NO_PROXY_OPENER if (url.startswith('http://10.0.2.2') or url.startswith('http://127.0.0.1')) else urllib.request.build_opener()
    try:
        with opener.open(req, timeout=5) as resp:
            return resp.status, {k.lower(): v for k, v in resp.headers.items()}, resp.read()
    except urllib.error.HTTPError as e:
        return e.code, {k.lower(): v for k, v in e.headers.items()}, e.read()


def get_guest_text() -> str | None:
    try:
        res = subprocess.run(['/usr/bin/pbpaste'], capture_output=True, timeout=2)
        if res.returncode == 0 and res.stdout:
            return res.stdout.decode('utf-8', errors='replace')
    except Exception:
        pass
    return None


def set_guest_text(text: str) -> None:
    subprocess.run(['/usr/bin/pbcopy'], input=text.encode('utf-8'), check=False, timeout=2)


def get_guest_png() -> bytes | None:
    # Fast osascript check for PNGf clipboard class; falls back gracefully when text-only.
    jxa = """
ObjC.import('AppKit');
var pb = $.NSPasteboard.generalPasteboard;
var png = pb.dataForType('public.png');
if (!png || png.isNil()) {
  var tiff = pb.dataForType('public.tiff');
  if (tiff && !tiff.isNil()) {
    var rep = $.NSBitmapImageRep.imageRepWithData(tiff);
    if (rep && !rep.isNil()) png = rep.representationUsingTypeProperties($.NSBitmapImageFileTypePNG, $());
  }
}
if (png && !png.isNil()) png.base64EncodedStringWithOptions(0).js; else '';
"""
    try:
        res = subprocess.run(['/usr/bin/osascript', '-l', 'JavaScript', '-e', jxa],
                             capture_output=True, text=True, timeout=4)
        b64 = res.stdout.strip()
        if res.returncode == 0 and b64:
            return base64.b64decode(b64)
    except Exception:
        pass
    return None


def set_guest_png(png_bytes: bytes) -> None:
    with tempfile.NamedTemporaryFile(suffix='.png', delete=False) as tf:
        tf.write(png_bytes)
        tmp = tf.name
    try:
        jxa = f"""
ObjC.import('AppKit');
var data = $.NSData.dataWithContentsOfFile({json.dumps(tmp)});
if (data && !data.isNil()) {{
  var pb = $.NSPasteboard.generalPasteboard;
  pb.clearContents;
  pb.setDataForType(data, 'public.png');
}}
"""
        subprocess.run(['/usr/bin/osascript', '-l', 'JavaScript', '-e', jxa],
                       capture_output=True, timeout=4, check=False)
    finally:
        Path(tmp).unlink(missing_ok=True)


def mount_webdav_shares(base_url: str, token: str, vm_id: str, shares: list[str]) -> None:
    mount_root = Path.home() / 'ReimsShared'
    mount_root.mkdir(parents=True, exist_ok=True)
    parsed = urllib.parse.urlsplit(base_url)
    host_port = parsed.netloc
    for name in shares:
        safe_name = name.replace('/', '_')
        mp = mount_root / safe_name
        mp.mkdir(parents=True, exist_ok=True)
        if os.path.ismount(str(mp)):
            continue
        dav_url = f'{parsed.scheme}://reims:{urllib.parse.quote(token, safe="")}@{host_port}/dav/{urllib.parse.quote(vm_id, safe="")}/{urllib.parse.quote(name, safe="")}/'
        subprocess.run(['/sbin/mount_webdav', '-S', dav_url, str(mp)],
                       capture_output=True, check=False, timeout=8)


def run_loop() -> int:
    last_text_sha = ''
    last_png_sha = ''
    last_host_text_etag = ''
    last_host_png_etag = ''
    last_mount = 0.0
    last_hao_sync = 0.0

    while True:
        now = time.monotonic()
        if now - last_hao_sync > 30.0:
            try:
                sync_hao_watch_once()
            except Exception:
                pass
            last_hao_sync = now

        cfg = load_config()
        url = (cfg.get('url') or '').rstrip('/')
        token = cfg.get('token') or ''
        vm_id = cfg.get('vm_id') or ''
        if not url or not token or not vm_id:
            time.sleep(2.0)
            continue

        if now - last_mount > 15.0:
            try:
                mount_webdav_shares(url, token, vm_id, cfg.get('mount_paths') or [])
            except Exception:
                pass
            last_mount = now

        try:
            # 1. Check guest PNG clipboard first (captures screenshots / rich copies)
            g_png = get_guest_png()
            if g_png:
                g_sha = hashlib.sha256(g_png).hexdigest()
                if g_sha != last_png_sha:
                    st, _, _ = http_req(f'{url}/v1/clipboard/image', token, 'POST', g_png,
                                        {'Content-Type': 'image/png'})
                    if st == 200:
                        last_png_sha = g_sha
                        last_host_png_etag = f'"{g_sha}"'

            # 2. Check guest UTF-8 text clipboard
            g_txt = get_guest_text()
            if g_txt is not None:
                raw_txt = g_txt.encode('utf-8')
                t_sha = hashlib.sha256(raw_txt).hexdigest()
                if t_sha != last_text_sha:
                    st, _, _ = http_req(f'{url}/v1/clipboard/text', token, 'POST', raw_txt,
                                        {'Content-Type': 'text/plain; charset=utf-8'})
                    if st == 200:
                        last_text_sha = t_sha
                        last_host_text_etag = f'"{t_sha}"'

            # 3. Poll host text if changed
            hdrs = {'If-None-Match': last_host_text_etag} if last_host_text_etag else None
            st, rh, body = http_req(f'{url}/v1/clipboard/text', token, 'GET', headers=hdrs)
            if st == 200 and body:
                etag = rh.get('etag', '')
                last_host_text_etag = etag
                t_sha = hashlib.sha256(body).hexdigest()
                if t_sha != last_text_sha:
                    set_guest_text(body.decode('utf-8', errors='replace'))
                    last_text_sha = t_sha

            # 4. Poll host PNG if changed
            hdrs = {'If-None-Match': last_host_png_etag} if last_host_png_etag else None
            st, rh, body = http_req(f'{url}/v1/clipboard/image', token, 'GET', headers=hdrs)
            if st == 200 and body:
                etag = rh.get('etag', '')
                last_host_png_etag = etag
                p_sha = hashlib.sha256(body).hexdigest()
                if p_sha != last_png_sha:
                    set_guest_png(body)
                    last_png_sha = p_sha
        except Exception:
            pass

        time.sleep(0.8)


def install_launchagent(script_dest: Path) -> None:
    agents = Path.home() / 'Library' / 'LaunchAgents'
    agents.mkdir(parents=True, exist_ok=True)
    plist_path = agents / f'{AGENT_LABEL}.plist'
    uid = os.getuid()
    py_exe = pick_python_executable()
    plist_obj = {
        'Label': AGENT_LABEL,
        'ProgramArguments': [py_exe, str(script_dest)],
        'RunAtLoad': True,
        'KeepAlive': True,
        'StandardOutPath': '/tmp/reims-guesttools.out.log',
        'StandardErrorPath': '/tmp/reims-guesttools.err.log',
    }
    plist_path.write_bytes(plistlib.dumps(plist_obj))
    subprocess.run(['/bin/launchctl', 'bootout', f'gui/{uid}/{AGENT_LABEL}'], capture_output=True, check=False)
    subprocess.run(['/bin/launchctl', 'bootstrap', f'gui/{uid}', str(plist_path)], capture_output=True, check=False)


def _read_arm64_request(args: list[str]) -> tuple[str, bool]:
    force_arm = '--force-arm' in args
    if '--stdin-json' in args:
        obj = json.loads(sys.stdin.read() or '{}')
        return str(obj.get('app_path') or ''), bool(obj.get('force_arm', force_arm))
    pos = [a for a in args if not a.startswith('--')]
    return (pos[0] if pos else ''), force_arm


def main() -> int:
    argv = sys.argv[1:]
    if '--install' in argv:
        app_dir = CONFIG_PATH.parent
        app_dir.mkdir(parents=True, exist_ok=True)
        cfg_json = sys.stdin.read()
        if cfg_json.strip():
            CONFIG_PATH.write_text(cfg_json, encoding='utf-8')
            os.chmod(CONFIG_PATH, 0o600)
        dest = app_dir / 'guest-tools-agent.py'
        src = Path(__file__).resolve()
        if src != dest:
            dest.write_text(src.read_text(encoding='utf-8'), encoding='utf-8')
            os.chmod(dest, 0o755)
        try:
            sync_hao_watch_once()
        except Exception:
            pass
        install_launchagent(dest)
        hao_info = detect_hao_status()
        print(json.dumps({'schema': 1, 'installed': True, 'agent': AGENT_LABEL, 'hao_available': hao_info['available'], 'arch_label': hao_info['arch_label']}))
        return 0
    if '--hao-status' in argv:
        print(json.dumps(detect_hao_status(), ensure_ascii=False))
        return 0
    if '--prepare-arm64' in argv:
        app_path, force_arm = _read_arm64_request(argv)
        print(json.dumps(prepare_arm64_app(app_path, force_arm=force_arm), ensure_ascii=False))
        return 0
    if '--run-arm64' in argv:
        app_path, force_arm = _read_arm64_request(argv)
        print(json.dumps(run_arm64_app(app_path, force_arm=force_arm), ensure_ascii=False))
        return 0
    return run_loop()


if __name__ == '__main__':
    raise SystemExit(main())
