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
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

CONFIG_PATH = Path.home() / 'Library' / 'Application Support' / 'ReimsGuestTools' / 'config.json'
AGENT_LABEL = 'com.reims.guesttools'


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
    try:
        with urllib.request.urlopen(req, timeout=5) as resp:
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

    while True:
        cfg = load_config()
        url = (cfg.get('url') or '').rstrip('/')
        token = cfg.get('token') or ''
        vm_id = cfg.get('vm_id') or ''
        if not url or not token or not vm_id:
            time.sleep(2.0)
            continue

        now = time.monotonic()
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
    plist_obj = {
        'Label': AGENT_LABEL,
        'ProgramArguments': ['/usr/bin/python3', str(script_dest)],
        'RunAtLoad': True,
        'KeepAlive': True,
        'StandardOutPath': '/tmp/reims-guesttools.out.log',
        'StandardErrorPath': '/tmp/reims-guesttools.err.log',
    }
    plist_path.write_bytes(plistlib.dumps(plist_obj))
    subprocess.run(['/bin/launchctl', 'bootout', f'gui/{uid}/{AGENT_LABEL}'], capture_output=True, check=False)
    subprocess.run(['/bin/launchctl', 'bootstrap', f'gui/{uid}', str(plist_path)], capture_output=True, check=False)


def main() -> int:
    if len(sys.argv) >= 2 and sys.argv[1] == '--install':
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
        install_launchagent(dest)
        print(json.dumps({'schema': 1, 'installed': True, 'agent': AGENT_LABEL}))
        return 0
    return run_loop()


if __name__ == '__main__':
    raise SystemExit(main())
