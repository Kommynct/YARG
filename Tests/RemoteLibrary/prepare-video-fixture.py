#!/usr/bin/env python3
"""Create a procedural local song for isolated native video regression testing.

This exercises playback only. It is not a YouTube import or AI generation test.
"""
import hashlib
import json
import os
import pathlib
import subprocess
import sys

if os.environ.get('GITHUB_ACTIONS') != 'true':
    raise SystemExit('Run this fixture only in GitHub Actions.')
profile = pathlib.Path(sys.argv[1]).resolve()
folder = profile / 'RemoteSongs/Songs/native-video-fixture'
folder.mkdir(parents=True, exist_ok=False)

def ffmpeg(*args):
    subprocess.run(['ffmpeg', '-nostdin', '-hide_banner', '-loglevel', 'error',
                    '-y', *args], check=True, timeout=90)

codec = os.environ.get('YARG_CI_VIDEO_CODEC', 'vp8')
if codec not in ('vp8', 'vp9'):
    raise ValueError('Expected vp8 or vp9')
loop = profile / 'video-fixture-loop.webm'
ffmpeg('-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=30', '-t', '8',
       '-an', '-c:v', 'libvpx-vp9' if codec == 'vp9' else 'libvpx', '-deadline', 'realtime', '-cpu-used', '8',
       '-threads', '2', '-b:v', '1M', str(loop))
ffmpeg('-stream_loop', '-1', '-i', str(loop), '-t', '192', '-c', 'copy',
       str(folder / 'video.webm'))
loop.unlink()
ffmpeg('-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000', '-t', '192',
       '-c:a', 'libvorbis', str(folder / 'song.ogg'))
ffmpeg('-i', str(folder / 'video.webm'), '-frames:v', '1', '-update', '1',
       str(folder / 'album.jpg'))
(folder / 'song.ini').write_text('[song]\nname = Native Video Fixture\nartist = YARG CI\n'
    'charter = Procedural playback regression\nsong_length = 192000\nvideo = video.webm\n'
    'video_start_time = 0\nvideo_end_time = 192000\nvideo_loop = false\n')
notes = '\n'.join(f'  {second * 384} = N {second % 5} 0' for second in range(4, 188))
(folder / 'notes.chart').write_text('[Song]\n{\n  Name = "Native Video Fixture"\n  Resolution = 192\n}\n'
    '[SyncTrack]\n{\n  0 = B 120000\n  0 = TS 4\n}\n[Events]\n{\n}\n'
    '[ExpertSingle]\n{\n' + notes + '\n}\n')
(profile / 'settings.json').write_text(json.dumps({'SettingsSchemaVersion': 1,
    'VSync': False, 'FpsCap': 30, 'VenueFpsCap': 30}) + '\n')
info = {'kind': 'procedural-native-video-playback-fixture', 'folder': str(folder),
    'files': {path.name: hashlib.sha256(path.read_bytes()).hexdigest() for path in folder.iterdir()}}
pathlib.Path('launch-evidence/video-fixture.json').write_text(json.dumps(info, indent=2) + '\n')
print('Prepared a procedural playback-only regression song; no downloaded media or AI models used.')
