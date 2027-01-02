#!/usr/bin/env python3
"""Real Autochart inference benchmarks using only its procedural demo music."""
import argparse
import hashlib
import json
import os
import re
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import uuid

MODEL = "autochart.fretformer.v3-guitar-onnx"
ADAPTER = Path("Assets/StreamingAssets/ChartPlugins/Autochart")

def invoke(worker, method, parameters, label, records, batch=False, encoder_cache=True):
    request_id = uuid.uuid4().hex
    request = {"protocolVersion": 1, "id": request_id, "method": method, "params": parameters}
    start = time.monotonic()
    terminal = None
    stages = []
    stats_path = worker.parent / "usage.txt"
    command = ["/usr/bin/time", "-f", "%U %S %M", "-o", str(stats_path), "node", str(worker)]
    environment = dict(os.environ, YARG_AUTOCHART_BATCH="1" if batch else "0",
                       YARG_AUTOCHART_ENCODER_CACHE="1" if encoder_cache else "0")
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, env=environment) as process:
        process.stdin.write(json.dumps(request) + "\n")
        process.stdin.close()
        for line in process.stdout:
            message = json.loads(line)
            assert message["protocolVersion"] == 1 and message["id"] == request_id
            if message["type"] == "progress":
                stage = message["stage"]
                if not stages or stages[-1]["stage"] != stage:
                    stages.append({"stage": stage, "elapsed": time.monotonic() - start})
                    print(label, stage, flush=True)
            elif message["type"] in ("result", "error"):
                assert terminal is None
                terminal = message
        status = process.wait()
    if status or not terminal or terminal["type"] != "result":
        raise RuntimeError(f"{label}: {terminal}, exit {status}")
    user, system, rss = map(float, stats_path.read_text().split())
    result = {"case": label, "seconds": time.monotonic() - start, "user_seconds": user,
              "system_seconds": system, "max_child_rss_kib": int(rss), "stages": stages,
              "coverage": terminal["result"].get("coverage")}
    records.append(result)
    print(json.dumps({k: v for k, v in result.items() if k != "stages"}), flush=True)
    return terminal["result"]

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, default=Path("benchmark-results.json"))
    parser.add_argument("--baseline", help="Optional compatible adapter revision with the same upstream pin")
    parser.add_argument("--host-integration", action="store_true")
    parser.add_argument("--long-songs", action="store_true", help="Run additional multi-minute procedural fixtures")
    parser.add_argument("--gpu-probe", action="store_true", help="Probe explicit WebGPU and compare isolated and optimized Auto with fresh caches")
    parser.add_argument("--smoke", action="store_true", help="Run a short actual-model generation and imported-sync check")
    parser.add_argument("--throughput-only", action="store_true", help="Measure long songs and sustained real host queue without parity suite")
    args = parser.parse_args()
    records = []
    with tempfile.TemporaryDirectory(prefix="yarg-real-benchmark-") as root:
        root = Path(root)
        plugin = root / "Autochart"
        plugin.mkdir()
        for name in ("worker.cjs", "plugin.json", "LICENSE"):
            shutil.copyfile(ADAPTER / name, plugin / name)
        worker = plugin / "worker.cjs"
        candidate = worker.read_bytes()
        baseline = candidate if args.throughput_only or not args.baseline else subprocess.check_output(["git", "show", f"{args.baseline}:{ADAPTER}/worker.cjs"])
        models = root / "models"
        models.mkdir()
        # The requested benchmark uses the actual noncommercial model under its
        # upstream license; neither weights nor runtime binaries are uploaded.
        invoke(worker, "installRuntime", {"modelRoot": str(models)}, "runtime-install", records)
        invoke(worker, "installModel", {"modelRoot": str(models), "modelId": MODEL,
               "modelRevision": "3.0.0", "licenseAccepted": True}, "model-install", records)
        records[-1]["installed_model_bytes"] = sum(f.stat().st_size for f in models.rglob("*") if f.is_file())
        print("Installed model bytes:", records[-1]["installed_model_bytes"], flush=True)
        audio = plugin / "runtime/autochart/fixtures/demo/autochart-demo-30s.wav"
        assert audio.is_file(), "Pinned procedural fixture missing"
        difficulties = ["easy", "medium", "hard", "expert"]
        def generate(label, implementation, requested, cache=None, batch=False, source=None,
                     input_audio=audio, device="cpu", encoder_cache=True):
            worker.write_bytes(implementation)
            directory = root / label
            directory.mkdir()
            params = {"audioPath": str(input_audio), "outputDirectory": str(directory), "modelRoot": str(models),
                      "modelId": MODEL, "modelRevision": "3.0.0", "ffmpegPath": "ffmpeg",
                      "options": {"PluginId": "org.yarg.autochart", "ModelId": MODEL,
                                  "Instruments": ["five-fret-guitar"], "Difficulties": requested,
                                  "Device": device, "Seed": 12345},
                      "track": {"Provider": "youtube-music", "VideoId": "Benchmark01",
                                "Title": "Pinned demo", "Artist": "Procedural fixture"}}
            if input_audio == audio:
                params["track"]["DurationSeconds"] = 30
            if source is not None:
                timing = directory / "source-timing.chart"
                timing.write_bytes(source)
                params["sourceChartPath"] = str(timing)
            if cache is not None:
                params["cacheDirectory"] = str(cache)
            result = invoke(worker, "generate", params, label, records, batch=batch, encoder_cache=encoder_cache)
            chart = (directory / result["chartPath"]).read_bytes()
            for difficulty in requested:
                match = re.search(rb"\[" + (difficulty.capitalize() + "Single").encode() + rb"\]\s*\{([^}]*)\}", chart)
                assert match and re.search(rb"\d+\s*=\s*N\s+\d+\s+\d+", match.group(1)), difficulty
            records[-1]["chart_sha256"] = hashlib.sha256(chart).hexdigest()
            if cache is not None:
                records[-1]["cache_bytes"] = sum(f.stat().st_size for f in cache.rglob("*") if f.is_file())
            return chart
        try:
            if args.smoke:
                chart = generate("smoke-four", candidate, ["hard", "expert"], root / "smoke-cache", batch=True)
                assert not any("Batch engine unavailable" in event["stage"] for event in records[-1]["stages"]), "Batch engine fell back"
                def part(name):
                    return re.search(rb"\[" + name.encode() + rb"\]\s*\{([^}]*)\}", chart).group(1)
                source = b"[Song]\n{" + part("Song") + b"}\n[SyncTrack]\n{" + part("SyncTrack") + b"}\n"
                synced = generate("smoke-imported-sync", candidate, ["hard"], root / "smoke-cache", source=source)
                assert re.search(rb"\[SyncTrack\]\s*\{([^}]*)\}", synced).group(1).split() == part("SyncTrack").split()
                return
            if args.throughput_only:
                for duration in (120, 240, 480):
                    long_audio = root / f"procedural-{duration}s.wav"
                    subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-y", "-stream_loop", "-1",
                                    "-i", str(audio), "-t", str(duration), "-c:a", "pcm_s16le", str(long_audio)], check=True)
                    generate(f"long-{duration}s", candidate, ["expert"], root / f"cache-{duration}",
                             input_audio=long_audio)
                    records[-1]["audio_seconds"] = duration
                    records[-1]["real_time_factor"] = records[-1]["seconds"] / duration
                worker.write_bytes(candidate)
                subprocess.run(["dotnet", "build", "Tests/RemoteLibrary/RemoteLibrary.Tests.csproj"], check=True)
                host_root = root / "host-queue"
                host_environment = dict(os.environ, YARG_REAL_PLUGIN_ROOT=str(root), YARG_REAL_MODEL_ROOT=str(models),
                                        YARG_TEST_ROOT=str(host_root))
                subprocess.run(["dotnet", "run", "--no-build", "--project", "Tests/RemoteLibrary/RemoteLibrary.Tests.csproj",
                                "--", "--queue-benchmark"], env=host_environment, check=True)
                records.append(json.loads((host_root / "queue-benchmark.json").read_text()))
                return
            reference = generate("baseline-four", baseline, difficulties)
            cache = root / "candidate-cache"
            cold = generate("candidate-four", candidate, difficulties, cache)
            assert cold == reference, "Cold candidate changed the seeded chart output"
            batch = generate("batch-four", candidate, difficulties, root / "batch-cache", batch=True)
            assert batch == reference, "Session reuse changed the seeded chart output"
            assert not any("Batch engine unavailable" in event["stage"] for event in records[-1]["stages"]), "Batch engine fell back instead of running"
            hits = sum("reusing encoder context" in event["stage"] for event in records[-1]["stages"])
            assert hits == len(difficulties) - 1, f"Expected one Fretformer 3 audio encode, observed {hits} reuses"
            without_encoder_cache = generate("batch-four-no-encoder-cache", candidate, difficulties,
                                             root / "batch-control-cache", batch=True, encoder_cache=False)
            assert without_encoder_cache == batch, "Encoder context reuse changed seeded chart output"
            warm = generate("candidate-retry-four", candidate, difficulties, cache)
            assert warm == reference, "Warm retry changed the seeded chart output"
            expansion = root / "expansion-cache"
            expert = generate("candidate-single", candidate, ["expert"], expansion, batch=True)
            hard = generate("candidate-add-hard", candidate, ["hard"], expansion)
            reference_expert = generate("baseline-single", baseline, ["expert"])
            assert expert == reference_expert, "Candidate single chart changed seeded output"
            def part(chart, name):
                match = re.search(rb"\[" + name.encode() + rb"\]\s*\{([^}]*)\}", chart)
                assert match, name
                return match.group(1)
            assert part(hard, "HardSingle") == part(reference, "HardSingle")
            assert part(hard, "SyncTrack") == part(reference, "SyncTrack")
            print("Real model chart equality and expansion timing passed.", flush=True)
            # Use the demo's actual detected grid as the existing chart. Arbitrary
            # synthetic BPMs need not correspond to the supplied audio and can
            # lead to an empty model prediction.
            source = b"[Song]\n{" + part(reference_expert, "Song") + b"}\n[SyncTrack]\n{" + part(reference_expert, "SyncTrack") + b"}\n"
            synced = generate("native-imported-sync", candidate, ["easy", "hard"], expansion, batch=True, source=source)
            assert part(synced, "SyncTrack").split() == part(source, "SyncTrack").split(), "Imported sync map changed"
            assert re.search(rb"Resolution\s*=\s*192\b", part(synced, "Song"))
            # Change tick resolution without changing the audio-time grid.
            scaled_song = re.sub(rb"(Resolution\s*=\s*)192\b", rb"\g<1>480", part(source, "Song"))
            scaled_sync = re.sub(rb"(?m)^(\s*)(\d+)(\s*=)", lambda m: m[1] + str(round(int(m[2]) * 2.5)).encode() + m[3], part(source, "SyncTrack"))
            changed = b"[Song]\n{" + scaled_song + b"}\n[SyncTrack]\n{" + scaled_sync + b"}\n"
            synced_changed = generate("native-changed-sync", candidate, ["easy"], expansion, source=changed)
            assert part(synced_changed, "SyncTrack").split() == part(changed, "SyncTrack").split(), "Stale chart cache reused across timing maps"
            assert re.search(rb"Resolution\s*=\s*480\b", part(synced_changed, "Song"))
            print("Real imported sync and timing-cache separation passed.", flush=True)
            if args.long_songs:
                for duration in (120, 240, 480):
                    long_audio = root / f"procedural-{duration}s.wav"
                    subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-y", "-stream_loop", "-1",
                                    "-i", str(audio), "-t", str(duration), "-c:a", "pcm_s16le", str(long_audio)], check=True)
                    generate(f"long-{duration}s", candidate, ["expert"], root / f"cache-{duration}",
                             input_audio=long_audio)
                    records[-1]["audio_seconds"] = duration
                    records[-1]["real_time_factor"] = records[-1]["seconds"] / duration
            if args.gpu_probe:
                generate("webgpu-single", candidate, ["expert"], device="webgpu")
                print("Actual WebGPU probe coverage:", json.dumps(records[-1]["coverage"]), flush=True)
                control = generate("isolated-auto", candidate, ["expert"], root / "control-auto", device="auto")
                optimized = generate("optimized-auto", candidate, ["expert"], root / "optimized-auto", batch=True, device="auto")
                providers = [row["coverage"]["expert"]["provider"] for row in records[-2:]]
                print("Actual Auto providers:", providers, flush=True)
                assert providers[0] == providers[1], "Different providers, cannot compare chart output"
                assert control == optimized, "Optimized Auto changed the seeded chart"
                assert not any("unavailable" in e["stage"] or "Retrying analysis" in e["stage"]
                               for e in records[-1]["stages"]), "Optimized engine fell back"
            if args.host_integration:
                worker.write_bytes(candidate)
                subprocess.run(["dotnet", "build", "Tests/RemoteLibrary/RemoteLibrary.Tests.csproj"], check=True)
                local_source = root / "local-source.chart"
                local_source.write_bytes(source)
                host_environment = dict(os.environ, YARG_REAL_PLUGIN_ROOT=str(root), YARG_REAL_MODEL_ROOT=str(models),
                                        YARG_TEST_ROOT=str(root / "host-integration"), YARG_REAL_LOCAL_SOURCE=str(local_source))
                host_environment.pop("YARG_AUTOCHART_BATCH", None)
                start = time.monotonic()
                subprocess.run(["dotnet", "run", "--no-build", "--project", "Tests/RemoteLibrary/RemoteLibrary.Tests.csproj",
                                "--", "--real-only"], env=host_environment, check=True)
                records.append({"case": "host-integration", "seconds": time.monotonic() - start})
                print("Real host integration passed.", flush=True)
        finally:
            args.output.write_text(json.dumps({"baseline": args.baseline, "fixture": str(audio.name),
                "audio_sha256": hashlib.sha256(audio.read_bytes()).hexdigest(),
                "model": MODEL, "seed": 12345, "device": "cpu",
                "cpu_count": len(os.sched_getaffinity(0)), "records": records}, indent=2) + "\n")

if __name__ == "__main__":
    main()
