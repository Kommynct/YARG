#!/usr/bin/env python3
"""Drive the real player only inside its isolated GitHub Actions Xvfb display."""
import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import time

if os.environ.get('GITHUB_ACTIONS') != 'true' or os.environ.get('DISPLAY') != ':99':
    raise SystemExit('This UI driver is restricted to the isolated CI display.')
actions = json.loads(os.environ.get('YARG_UI_ACTIONS', '[]'))
keys = {'Return', 'Escape', 'Up', 'Down', 'Left', 'Right', 'Tab', 'shift+Tab',
        'ctrl+a', 'ctrl+f', 'BackSpace', 'space', 'F1', 'F2'}
if not isinstance(actions, list) or len(actions) > 40:
    raise SystemExit('Expected at most 40 structured UI actions.')
wait_total = 0
for action in actions:
    if not isinstance(action, dict) or len(action) != 1:
        raise SystemExit('Each UI action must have exactly one operation.')
    operation, value = next(iter(action.items()))
    if operation == 'click':
        if not isinstance(value, list) or len(value) != 2 or any(type(v) is not int for v in value) or not (0 <= value[0] < 1280 and 0 <= value[1] < 720):
            raise SystemExit('Click coordinates must be inside the virtual display.')
    elif operation == 'key':
        if value not in keys:
            raise SystemExit('Unsupported UI key.')
    elif operation == 'type':
        if not isinstance(value, str) or len(value) > 300 or any(ord(c) < 32 for c in value):
            raise SystemExit('Expected short plain search/profile text.')
    elif operation == 'wait_import':
        if type(value) is not int or not 30 <= value <= 3600:
            raise SystemExit('Import wait must be 30–3600 seconds.')
    elif operation == 'wait_gameplay':
        if type(value) is not int or not 30 <= value <= 120:
            raise SystemExit('Gameplay entry wait must be 30–120 seconds.')
    elif operation == 'wait':
        if type(value) is not int or not 0 <= value <= 30:
            raise SystemExit('UI waits must be 0–30 seconds.')
        wait_total += value
    else:
        raise SystemExit('Unsupported UI action.')
if wait_total > 120:
    raise SystemExit('Total UI waits must not exceed 120 seconds.')
if not actions:
    raise SystemExit(0)
windows = subprocess.check_output(['xdotool', 'search', '--onlyvisible', '--name', 'YARG'], text=True).splitlines()
window = windows[-1]
subprocess.run(['xdotool', 'windowfocus', '--sync', window], check=True)
trace = pathlib.Path('launch-evidence/actions.jsonl')

def press_key(value):
    # xdotool key --delay controls spacing between keys, not a guaranteed
    # press duration. Keep both transitions in separate Unity input frames.
    subprocess.run(['xdotool', 'keydown', '--clearmodifiers', value], check=True)
    time.sleep(0.25)
    subprocess.run(['xdotool', 'keyup', value], check=True)

def capture_import_diagnostics(profile, job, label):
    # Only the isolated CI runner is accessible here. Save metadata/process
    # counters, never media bytes, model weights, cookies or process environments.
    processes = subprocess.run(['ps', '-eo', 'pid,ppid,stat,etimes,time,pcpu,pmem,comm', '--sort=-pcpu'],
        capture_output=True, text=True, timeout=10, check=True)
    pathlib.Path(f'launch-evidence/processes-{label}.txt').write_text(processes.stdout)
    identity = job.get('Id', '')
    if len(identity) != 32 or any(c not in '0123456789abcdef' for c in identity):
        return
    workspace = profile / 'RemoteSongs/Jobs' / identity
    files = {str(path.relative_to(workspace)): path.stat().st_size
             for path in [workspace / 'source.mkv', workspace / 'package/song.ogg', workspace / 'package/video.webm'] if path.is_file()}
    pathlib.Path(f'launch-evidence/media-sizes-{label}.json').write_text(json.dumps(files, indent=2) + '\n')
    source = workspace / 'source.mkv'
    report = pathlib.Path('launch-evidence/acquired-media-probe.json')
    if source.is_file() and not report.exists():
        try:
            result = subprocess.run(['ffprobe', '-v', 'error', '-show_streams', '-show_format', '-of', 'json', str(source)],
                capture_output=True, text=True, timeout=15, check=True)
            report.write_text(json.dumps(json.loads(result.stdout), indent=2) + '\n')
        except (subprocess.SubprocessError, json.JSONDecodeError):
            pathlib.Path('launch-evidence/acquired-media-probe-error.txt').write_text('The independent ffprobe did not complete successfully.\n')
    commands = []
    for process in pathlib.Path('/proc').iterdir():
        if not process.name.isdigit():
            continue
        try:
            if (process / 'comm').read_text().strip() not in ('ffmpeg', 'ffprobe'):
                continue
            args = (process / 'cmdline').read_bytes().decode('utf-8', errors='replace').split('\0')
            private_next = False
            safe = []
            for arg in args:
                redact = private_next or any(marker in arg for marker in ('http://', 'https://', '\r', '\n'))
                private_next = arg in ('-cookies', '--cookies', '-headers', '--add-header')
                safe.append('<redacted>' if redact else arg)
            commands.append({'pid': int(process.name), 'args': safe})
        except (OSError, ProcessLookupError):
            continue
    pathlib.Path(f'launch-evidence/media-processes-{label}.json').write_text(json.dumps(commands, indent=2) + '\n')

def capture_registration_diagnostics(profile, job):
    for name in ('badsongs.txt', 'songcache.bin'):
        path = profile / name
        if path.is_file() and path.stat().st_size < 8 * 1024 * 1024:
            shutil.copy2(path, pathlib.Path('launch-evidence') / name)
    folder = pathlib.Path(job.get('SongDirectory') or '').resolve()
    if not folder.is_relative_to((profile / 'RemoteSongs/Songs').resolve()):
        return
    for name in ('song.ini', 'metadata.json'):
        path = folder / name
        if path.is_file() and path.stat().st_size < 1024 * 1024:
            shutil.copy2(path, pathlib.Path('launch-evidence') / ('generated-' + name))
    chart = folder / 'notes.chart'
    if chart.is_file():
        text = chart.read_text(encoding='utf-8-sig')
        sections = []
        for match in re.finditer(r'\[([^\]\r\n]+)\]\s*\{([^}]*)\}', text):
            name, body = match.groups()
            notes = re.findall(r'^\s*\d+\s*=\s*N\s+\d+\s+\d+\s*$', body, re.M)
            sections.append({'name': name, 'lines': len(body.splitlines()), 'notes': len(notes),
                'header': body[:1200] if name == 'Song' else None,
                'noteSyntaxSample': notes[:2]})
        pathlib.Path('launch-evidence/generated-chart-structure.json').write_text(json.dumps(sections, indent=2) + '\n')
    subprocess.run(['ffmpeg', '-nostdin', '-hide_banner', '-loglevel', 'error', '-y',
        '-f', 'x11grab', '-video_size', '1280x720', '-i', ':99', '-frames:v', '1',
        'launch-evidence/registration.png'], check=True)

def wait_for_native_import(timeout):
    profile = pathlib.Path(os.environ['YARG_CI_PROFILE_ROOT'])
    expected = os.environ.get('YARG_CI_VIDEO_ID', '')
    if not expected:
        raise RuntimeError('Explicit video identity is required for import verification.')
    deadline = time.monotonic() + timeout
    creation_deadline = time.monotonic() + 30
    last_stage = None
    last_progress = None
    last_detail = None
    last_job = None
    registration_deadline = None
    while time.monotonic() < deadline:
        os.kill(int(os.environ['YARG_CI_PLAYER_PID']), 0)
        jobs = []
        for path in (profile / 'RemoteSongs/Jobs').glob('*.json'):
            try:
                job = json.loads(path.read_text())
            except (OSError, json.JSONDecodeError):
                continue
            if job.get('Track', {}).get('VideoId') != expected:
                raise RuntimeError('The native menu queued a different source video.')
            jobs.append(job)
        if jobs:
            if len(jobs) != 1:
                raise RuntimeError('Expected one deduplicated native import job.')
            job = jobs[0]
            last_job = job
            stage = job.get('Stage')
            progress_bucket = int(float(job.get('Progress') or 0) * 20)
            if stage != last_stage:
                with trace.open('a') as stream:
                    stream.write(json.dumps({'nativeImportStage': stage, 'videoId': expected}) + '\n')
                print('Actual native import stage:', stage, flush=True)
                last_stage = stage
                if stage in (3, 'Preparation'):
                    capture_import_diagnostics(profile, job, 'preparation-start')
            if (stage, progress_bucket) != last_progress:
                print('Actual native import progress:', stage, progress_bucket * 5, '%', flush=True)
                last_progress = (stage, progress_bucket)
            detail = job.get('Detail')
            if detail and detail != last_detail:
                print('Actual native import detail:', detail, flush=True)
                last_detail = detail
            if stage in (6, 'Registration'):
                if registration_deadline is None:
                    registration_deadline = time.monotonic() + 90
                elif time.monotonic() >= registration_deadline:
                    capture_registration_diagnostics(profile, job)
                    raise RuntimeError('Native library registration did not acknowledge this single completed import within 90 seconds; inspect badsongs.txt and registration evidence.')
            # These are actual ImportStage values declared by SongImportQueue.
            if stage in (7, 'Completed'):
                pathlib.Path('launch-evidence/native-import-result.json').write_text(json.dumps({
                    'videoId': expected, 'stage': 'Completed', 'options': job.get('Options'),
                    'modelRevision': job.get('ModelRevision'), 'files': job.get('Files')}, indent=2) + '\n')
                return
            if stage in (8, 9, 10, 'Failed', 'Cancelled', 'Interrupted'):
                pathlib.Path('launch-evidence/native-import-failure.json').write_text(json.dumps({
                    'videoId': expected, 'stage': stage, 'error': job.get('Error')}, indent=2) + '\n')
                subprocess.run(['ffmpeg', '-nostdin', '-hide_banner', '-loglevel', 'error', '-y',
                    '-f', 'x11grab', '-video_size', '1280x720', '-i', ':99', '-frames:v', '1',
                    'launch-evidence/native-import-failure.png'], check=True)
                raise RuntimeError('Actual native import failed: ' + str(job.get('Error')))
        elif time.monotonic() >= creation_deadline:
            raise RuntimeError('The native UI did not enqueue the selected video.')
        time.sleep(2)
    if last_job:
        capture_import_diagnostics(profile, last_job, 'timeout')
        if last_job.get('Stage') in (6, 'Registration'):
            capture_registration_diagnostics(profile, last_job)
        pathlib.Path('launch-evidence/native-import-timeout.json').write_text(json.dumps({
            'videoId': expected, 'stage': last_job.get('Stage'),
            'progress': last_job.get('Progress'), 'detail': last_job.get('Detail'),
            'error': last_job.get('Error')}, indent=2) + '\n')
    raise RuntimeError('Native import did not complete within the test limit.')

def wait_for_native_gameplay(timeout):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        os.kill(int(os.environ['YARG_CI_PLAYER_PID']), 0)
        subprocess.run([sys.executable, 'Tests/RemoteLibrary/observe-native-gameplay.py'], check=True)
        if pathlib.Path('launch-evidence/native-gameplay.json').is_file():
            return
        time.sleep(2)
    subprocess.run(['ffmpeg', '-nostdin', '-hide_banner', '-loglevel', 'error', '-y',
        '-f', 'x11grab', '-video_size', '1280x720', '-i', ':99', '-frames:v', '1',
        'launch-evidence/gameplay-entry-failure.png'], check=True)
    raise RuntimeError('The completed native import did not enter normal gameplay; inspect gameplay-entry-failure.png.')

for index, action in enumerate(actions, 1):
    operation, value = next(iter(action.items()))
    if operation == 'click':
        subprocess.run(['xdotool', 'mousemove', '--window', window, *map(str, value)], check=True)
        # Let Unity sample the new pointer position before pressing.
        time.sleep(0.5)
        subprocess.run(['xdotool', 'mousedown', '1'], check=True)
        time.sleep(0.5)
        subprocess.run(['xdotool', 'mouseup', '1'], check=True)
    elif operation == 'key':
        press_key(value)
    elif operation == 'wait_import':
        wait_for_native_import(value)
    elif operation == 'wait_gameplay':
        wait_for_native_gameplay(value)
    elif operation == 'type':
        # Paste through the real X11 clipboard. Unity's frame-based text input
        # can miss synthetic press/release pairs during software rendering.
        subprocess.run(['xclip', '-selection', 'clipboard'], input=value, text=True, check=True)
        press_key('ctrl+v')
    else:
        time.sleep(value)
    time.sleep(3)
    subprocess.run(['ffmpeg', '-nostdin', '-hide_banner', '-loglevel', 'error', '-y',
                    '-f', 'x11grab', '-video_size', '1280x720', '-i', ':99', '-frames:v', '1',
                    f'launch-evidence/action-{index:02}.png'], check=True)
    with trace.open('a') as stream:
        stream.write(json.dumps({'index': index, 'action': action}) + '\n')
