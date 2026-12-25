#!/usr/bin/env python3
"""Check visible moving video and native clocks in the real Crab Rave CI run."""
import json
import os
import pathlib
import statistics
import subprocess

if os.environ.get('GITHUB_ACTIONS') != 'true':
    raise SystemExit('Run this check only in GitHub Actions.')
if os.environ.get('YARG_CI_PREPARE_CHARTING') != 'true' and os.environ.get('YARG_CI_VIDEO_FIXTURE') != 'true':
    raise SystemExit(0)
root = pathlib.Path('launch-evidence')
frames = []
# After the restart these captures are inside the 192-second song. Sample a
# clean left-side venue region, outside the highway, score, title and pause UI.
for second in (60, 90, 120, 150, 180):
    path = root / f'screen-{second}.png'
    if not path.is_file():
        continue
    pixels = subprocess.check_output(['ffmpeg', '-nostdin', '-hide_banner',
        '-loglevel', 'error', '-i', str(path), '-vf',
        'crop=300:400:40:180,scale=32:32,format=gray', '-frames:v', '1',
        '-f', 'rawvideo', '-'])
    if len(pixels) != 1024:
        raise RuntimeError('Unexpected screenshot analysis output.')
    frames.append((second, pixels))
samples = [{'second': second, 'mean': statistics.mean(pixels),
            'standardDeviation': statistics.pstdev(pixels)} for second, pixels in frames]
motion = [{'fromSecond': left[0], 'toSecond': right[0],
           'meanAbsoluteDifference': statistics.mean(abs(a-b) for a, b in zip(left[1], right[1]))}
          for left, right in zip(frames, frames[1:])]
if os.environ.get('YARG_CI_VIDEO_CODEC') == 'vp9':
    if 'FFmpeg video prepared:' not in (root / 'Player.log').read_text(errors='replace'):
        raise RuntimeError('The VP9 fixture did not reach the Linux FFmpeg player.')
clocks = []
for line in (root / 'Player.log').read_text(errors='replace').splitlines():
    if '[SongVideo] ' in line:
        clocks.append(json.loads(line.split('[SongVideo] ', 1)[1]))
playing = [sample for sample in clocks if sample['started'] and not sample['paused']
           and not sample['seeking'] and 5 <= sample['songSeconds'] <= 180
           and sample['width'] > 0 and sample['height'] > 0]
errors = [abs(sample['videoSeconds'] - max(0, sample['songSeconds'] + sample['offsetSeconds']))
          for sample in playing]
result = {'backgroundRegion': [40, 180, 300, 400], 'frames': samples,
          'motion': motion, 'clockSamples': clocks,
          'maximumPlayingClockErrorSeconds': max(errors) if errors else None}
(root / 'native-video.json').write_text(json.dumps(result, indent=2) + '\n')
if len([sample for sample in samples if sample['mean'] >= 5 and sample['standardDeviation'] >= 3]) < 3:
    raise RuntimeError('The real gameplay background is black or lacks visible video detail.')
if len([sample for sample in motion if sample['meanAbsoluteDifference'] >= 1]) < 2:
    raise RuntimeError('The real gameplay background does not show moving video.')
if len(playing) < 3 or not any(sample['paused'] and sample['started'] for sample in clocks):
    raise RuntimeError('Native video clocks did not establish playback and pausing.')
if max(errors) > 1:
    raise RuntimeError('Native video differs from the song timeline by more than one second; inspect native-video.json.')
if not any(right['songSeconds'] + 10 < left['songSeconds'] for left, right in zip(clocks, clocks[1:])):
    raise RuntimeError('Native video clock evidence did not include the requested restart.')
print('Verified visible moving gameplay video, native pause/restart clocks and bounded audio/video clock alignment.')
