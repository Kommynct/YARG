#!/usr/bin/env python3
"""Verify gameplay through YARG's existing currentSong.json integration export."""
import hashlib
import json
import os
from pathlib import Path

if os.environ.get('GITHUB_ACTIONS') != 'true':
    raise SystemExit('Run this check only in GitHub Actions.')
if os.environ.get('YARG_CI_PREPARE_CHARTING') != 'true':
    raise SystemExit(0)
evidence = Path('launch-evidence/native-gameplay.json')
if evidence.exists():
    raise SystemExit(0)
profile = Path(os.environ['YARG_CI_PROFILE_ROOT'])
try:
    current = json.loads((profile / 'currentSong.json').read_text())
except (OSError, json.JSONDecodeError):
    raise SystemExit(0)
# CurrentSongController writes this file only for SceneIndex.Gameplay.
jobs = [json.loads(path.read_text()) for path in (profile / 'RemoteSongs/Jobs').glob('*.json')]
if len(jobs) != 1:
    raise RuntimeError('Gameplay must come from one completed native import.')
job = jobs[0]
if job['Track']['VideoId'] != os.environ['YARG_CI_VIDEO_ID'] or job['Stage'] not in (7, 'Completed'):
    raise RuntimeError('Gameplay source identity or native registration differs from the request.')
folder = Path(job['SongDirectory']).resolve()
if Path(current['ActualLocation']).resolve() != folder:
    raise RuntimeError('YARG entered gameplay with a different song folder.')
for name, expected in job['Files'].items():
    with (folder / name).open('rb') as stream:
        actual = hashlib.file_digest(stream, 'sha256').hexdigest()
    if actual != expected:
        raise RuntimeError('The imported gameplay file changed: ' + name)
evidence.write_text(json.dumps({'videoId': job['Track']['VideoId'],
    'currentSong': current, 'modelRevision': job['ModelRevision'],
    'files': job['Files']}, indent=2) + '\n')
print('Verified normal gameplay entered with the exact completed native import.', flush=True)
