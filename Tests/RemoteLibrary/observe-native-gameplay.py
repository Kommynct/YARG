#!/usr/bin/env python3
"""Verify gameplay through YARG's existing currentSong.json integration export."""
import hashlib
import json
import math
import os
import re
import subprocess
from pathlib import Path

if os.environ.get('GITHUB_ACTIONS') != 'true':
    raise SystemExit('Run this check only in GitHub Actions.')
fixture = os.environ.get('YARG_CI_VIDEO_FIXTURE') == 'true'
if os.environ.get('YARG_CI_PREPARE_CHARTING') != 'true' and not fixture:
    raise SystemExit(0)
evidence = Path('launch-evidence/native-gameplay.json')
audio_evidence = Path('launch-evidence/native-audio.json')
if evidence.exists() and audio_evidence.exists():
    raise SystemExit(0)
profile = Path(os.environ['YARG_CI_PROFILE_ROOT'])
try:
    current = json.loads((profile / 'currentSong.json').read_text())
except (OSError, json.JSONDecodeError):
    raise SystemExit(0)
# CurrentSongController writes this file only for SceneIndex.Gameplay.
if fixture:
    info = json.loads(Path('launch-evidence/video-fixture.json').read_text())
    folder = (profile / 'RemoteSongs/Songs/native-video-fixture').resolve()
    files = info['files']
    result = {'kind': info['kind']}
else:
    jobs = [json.loads(path.read_text()) for path in (profile / 'RemoteSongs/Jobs').glob('*.json')]
    if len(jobs) != 1:
        raise RuntimeError('Gameplay must come from one completed native import.')
    job = jobs[0]
    if job['Track']['VideoId'] != os.environ['YARG_CI_VIDEO_ID'] or job['Stage'] not in (7, 'Completed'):
        raise RuntimeError('Gameplay source identity or native registration differs from the request.')
    folder = Path(job['SongDirectory']).resolve()
    files = job['Files']
    result = {'videoId': job['Track']['VideoId'], 'modelRevision': job['ModelRevision']}
if Path(current['ActualLocation']).resolve() != folder:
    raise RuntimeError('YARG entered gameplay with a different song folder.')
for name, expected in files.items():
    with (folder / name).open('rb') as stream:
        actual = hashlib.file_digest(stream, 'sha256').hexdigest()
    if actual != expected:
        raise RuntimeError('The imported gameplay file changed: ' + name)
result.update(currentSong=current, files=files)
evidence.write_text(json.dumps(result, indent=2) + '\n')
print('Verified normal gameplay entered with the exact ' + ('procedural playback fixture.' if fixture else 'completed native import.'), flush=True)
# Measure the actual native mixer through this runner's virtual PulseAudio
# output. Keep only levels; do not upload the song's audio as an artifact.
capture = subprocess.run(['ffmpeg', '-nostdin', '-hide_banner', '-f', 'pulse',
    '-i', 'yarg_ci.monitor', '-t', '10', '-af', 'astats=metadata=0:reset=0',
    '-f', 'null', '-'], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
    text=True, timeout=30, check=True)
levels = [float(value) for value in re.findall(r'RMS level dB:\s*(-?(?:\d+(?:\.\d+)?|inf))', capture.stderr)]
audible = [level for level in levels if math.isfinite(level) and level > -80]
if audible:
    audio_evidence.write_text(json.dumps({'source': 'yarg_ci.monitor',
        'seconds': 10, 'maximumRmsDb': max(audible)}, indent=2) + '\n')
    print('Verified non-silent native audio output during imported-song gameplay.', flush=True)
else:
    print('Native mixer is silent in this sample; the next gameplay observation will retry.', flush=True)
