#!/usr/bin/env python3
"""Drive the real player only inside its isolated GitHub Actions Xvfb display."""
import json
import os
import pathlib
import subprocess
import time

if os.environ.get('GITHUB_ACTIONS') != 'true' or os.environ.get('DISPLAY') != ':99':
    raise SystemExit('This UI driver is restricted to the isolated CI display.')
actions = json.loads(os.environ.get('YARG_UI_ACTIONS', '[]'))
keys = {'Return', 'Escape', 'Up', 'Down', 'Left', 'Right', 'Tab', 'shift+Tab',
        'ctrl+a', 'ctrl+f', 'BackSpace', 'space', 'F1', 'F2'}
if not isinstance(actions, list) or len(actions) > 20:
    raise SystemExit('Expected at most 20 structured UI actions.')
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
for index, action in enumerate(actions, 1):
    operation, value = next(iter(action.items()))
    if operation == 'click':
        subprocess.run(['xdotool', 'mousemove', '--window', window, *map(str, value)], check=True)
        subprocess.run(['xdotool', 'click', '1'], check=True)
    elif operation == 'key':
        subprocess.run(['xdotool', 'key', '--clearmodifiers', value], check=True)
    elif operation == 'type':
        subprocess.run(['xdotool', 'type', '--clearmodifiers', '--delay', '20', '--', value], check=True)
    else:
        time.sleep(value)
    time.sleep(1)
    subprocess.run(['ffmpeg', '-nostdin', '-hide_banner', '-loglevel', 'error', '-y',
                    '-f', 'x11grab', '-video_size', '1280x720', '-i', ':99', '-frames:v', '1',
                    f'launch-evidence/action-{index:02}.png'], check=True)
    with trace.open('a') as stream:
        stream.write(json.dumps({'index': index, 'action': action}) + '\n')
