#!/usr/bin/env python3
"""Prepare real chart models for an explicitly requested, isolated CI import test."""
import hashlib
import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import uuid

if os.environ.get('GITHUB_ACTIONS') != 'true':
    raise SystemExit('Run this model setup only in GitHub Actions.')
appdir, profile = map(lambda value: pathlib.Path(value).resolve(), sys.argv[1:3])
video_id = os.environ.get('YARG_CI_VIDEO_ID', '')
if not re.fullmatch(r'[A-Za-z0-9_-]{11}', video_id):
    raise SystemExit('Explicitly select an authorized source video for this test.')
bundled = appdir / 'usr/lib/yarg/YARG_Data/StreamingAssets/ChartPlugins/Autochart'
plugin = profile / 'ChartPlugins/Autochart'
models = profile / 'ChartModels'
plugin.mkdir(parents=True, exist_ok=True)
models.mkdir(parents=True, exist_ok=True)
for name in ['worker.cjs', 'plugin.json', 'LICENSE']:
    shutil.copy2(bundled / name, plugin / name)
node = appdir / 'usr/bin/node'
environment = dict(os.environ)
environment['PATH'] = str(appdir / 'usr/bin') + os.pathsep + environment['PATH']
for name in ['GITHUB_TOKEN', 'GH_TOKEN', 'ACTIONS_RUNTIME_TOKEN', 'UNITY_LICENSE', 'UNITY_EMAIL', 'UNITY_PASSWORD']:
    environment.pop(name, None)
log_path = pathlib.Path('launch-evidence/model-setup.jsonl')

def invoke(method, parameters):
    request_id = uuid.uuid4().hex
    process = subprocess.Popen([str(node), str(plugin / 'worker.cjs')],
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                               text=True, env=environment)
    process.stdin.write(json.dumps({'protocolVersion': 1, 'id': request_id,
                                    'method': method, 'params': parameters}))
    process.stdin.close()
    terminal = None
    with log_path.open('a') as log:
        for line in process.stdout:
            log.write(line)
            log.flush()
            try:
                message = json.loads(line)
            except json.JSONDecodeError:
                continue
            if message.get('id') != request_id or message.get('protocolVersion') != 1:
                raise RuntimeError('Model worker returned a mismatched response.')
            if message.get('type') == 'progress':
                print('Model setup:', message.get('stage'), flush=True)
            if message.get('type') in ('result', 'error'):
                terminal = message
    if process.wait() != 0 or not terminal or terminal['type'] != 'result':
        raise RuntimeError('Real model setup failed; inspect model-setup.jsonl.')

invoke('installRuntime', {'modelRoot': str(models)})
# The operator explicitly requests real Fretformer setup for this noncommercial
# CI test. The model's CC-BY-NC-SA license remains in force; weights are never
# included in the launch-evidence artifact or the AppImage.
invoke('installModel', {'modelRoot': str(models), 'modelId': 'autochart.fretformer.v2-onnx', 'licenseAccepted': True})
worker_hash = hashlib.sha256((plugin / 'worker.cjs').read_bytes()).hexdigest()
manifest = (plugin / 'plugin.json').read_bytes().decode('utf-8-sig')
digest = hashlib.sha256((manifest + worker_hash).encode()).hexdigest()
# This guard does not replace media acquisition. It forwards the real bundled
# downloader unchanged only when the exact authorized URL is present.
guard = profile / 'authorized-yt-dlp'
real_downloader = appdir / 'usr/bin/yt-dlp'
guard.write_text('#!/usr/bin/env python3\nimport os,sys\n' +
                 'expected = ' + repr('https://www.youtube.com/watch?v=' + video_id) + '\n' +
                 'if [a for a in sys.argv[1:] if a.startswith(("http://", "https://"))] != [expected]: raise SystemExit("Unexpected source video in CI import test")\n' +
                 'os.execv(sys.executable, [sys.executable, ' + repr(str(real_downloader)) + ', *sys.argv[1:]])\n')
guard.chmod(0o755)
settings = {
    'PluginRoot': str(profile / 'ChartPlugins'), 'ModelRoot': str(models),
    'StorageRoot': str(profile / 'RemoteSongs'), 'DownloadPermissionConfirmed': True,
    'YtDlpPath': str(guard), 'TrustedPlugins': {'org.yarg.autochart': digest},
    'Generation': {'PluginId': 'org.yarg.autochart', 'ModelId': 'autochart.fretformer.v2-onnx',
                   'Instruments': ['five-fret-guitar'], 'Difficulties': ['expert'], 'Device': 'cpu', 'Seed': 12345}
}
cookies = pathlib.Path(os.environ.get('YARG_CI_COOKIES_FILE', '/nonexistent/yarg-cookies'))
if cookies.is_file():
    if cookies.stat().st_mode & 0o077:
        raise RuntimeError('CI authentication file must have private permissions.')
    settings['YtDlpCookiesFile'] = str(cookies.resolve())
(profile / 'remote-library.json').write_text(json.dumps(settings, indent=2) + '\n')
# Use the game's actual frame-limit settings on the software-rendered CI
# display, which has no physical vblank clock. Leave CPU for the real worker.
(profile / 'settings.json').write_text(json.dumps({
    'SettingsSchemaVersion': 1, 'VSync': False, 'FpsCap': 30, 'VenueFpsCap': 30
}, indent=2) + '\n')
print('Prepared the real plugin/model and an exact-video acquisition guard.', flush=True)
