#!/usr/bin/env python3
"""Linux: measure audio-ready latency, total media preparation, decoded parity."""
import argparse
import json
import os
from pathlib import Path
import statistics
import subprocess
import tempfile
import time

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--output", type=Path, default=Path("media-results.json"))
args = parser.parse_args()

def run(argv):
    subprocess.run(argv, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)

with tempfile.TemporaryDirectory(prefix="yarg-media-benchmark-") as directory:
    root = Path(directory)
    source = root / "fixture.mkv"
    run(["ffmpeg", "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30",
         "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "8",
         "-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "6", "-threads", "2", "-c:a", "libopus", str(source)])
    cpus = ",".join(map(str, sorted(os.sched_getaffinity(0))[:2]))
    base = ["taskset", "-c", cpus, "ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats",
            "-filter_threads", "1", "-threads", "2", "-y", "-i", str(source)]
    audio = ["-map", "0:a:0", "-vn", "-af", "aresample=async=1:first_pts=0", "-c:a", "libvorbis", "-q:a", "5"]
    video = ["-map", "0:V:0", "-an", "-c:v", "libvpx", "-crf", "10", "-b:v", "4M", "-deadline", "good",
             "-cpu-used", "4", "-vf", "setpts=PTS-STARTPTS,scale=w='trunc(iw*sar*min(1,1080/ih)/2)*2':h='trunc(ih*min(1,1080/ih)/2)*2',setsar=1",
             "-threads", "2"]
    rows = []
    for i in range(3):
        for mode in (["combined", "split"] if i % 2 == 0 else ["split", "combined"]):
            out = root / (mode + str(i))
            out.mkdir()
            a, v = str(out / "song.ogg"), str(out / "video.webm")
            start = time.monotonic()
            if mode == "split":
                run(base + audio + [a])
                ready = time.monotonic() - start
                run(base + video + [v])
            else:
                run(base + audio + [a] + video + [v])
                ready = time.monotonic() - start
            elapsed = time.monotonic() - start
            hashes = {name: subprocess.check_output(["ffmpeg", "-nostdin", "-v", "error", "-i", str(out / name), "-f", "hash", "-"],
                                                    text=True).strip() for name in ("song.ogg", "video.webm")}
            row = {"mode": mode, "run": i, "audio_ready_s": ready, "total_s": elapsed, "decoded_hashes": hashes}
            rows.append(row)
            print(json.dumps(row), flush=True)
    assert len({json.dumps(row["decoded_hashes"], sort_keys=True) for row in rows}) == 1
    summary = {mode: {key: statistics.median(row[key] for row in rows if row["mode"] == mode)
                      for key in ("audio_ready_s", "total_s")} for mode in ("combined", "split")}
    result = {"fixture": "8 s 720p30 procedural VP9/Opus", "affinity": cpus, "rows": rows, "medians": summary,
              "ffmpeg": subprocess.check_output(["ffmpeg", "-version"], text=True).splitlines()[0]}
    args.output.write_text(json.dumps(result, indent=2) + "\n")
    print(json.dumps(summary, indent=2))
