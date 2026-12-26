# Remote library performance

## Reproducible measurements (2026-12-12)

Run `python3 Tests/RemoteLibrary/benchmark-media.py` on Linux with FFmpeg and taskset. The procedural 8-second 720p30 VP9/Opus fixture is converted to the same VP8/Vorbis formats using identical encoder settings, alternating combined and split commands three times on two allowed CPUs. Decoded audio/video hashes must match across all six runs. Source creation is not timed.

| Median seconds | Combined | Split |
|---|---:|---:|
| Audio ready | 2.625376683 | 0.150037709 |
| Total media preparation | 2.625378756 | 2.744603437 |

Measured with FFmpeg 7.1.5. Split preparation releases audio 17.5 times sooner but total encoding is slightly slower in isolation. The expected full-import saving comes from overlapping video conversion and real inference. No video quality, dimensions, codec, or timing settings were relaxed.

The real Fretformer 2 [benchmark run 48910660722](https://github.com/Kommynct/YARG/actions/runs/48910660722) compared commit `fa929e78cac5767b5e6c9a9db407ff5fbf3b3490` with baseline `eb285c8176b157eca0bab7c2fd5444c2363d2010`. It uses the pinned upstream procedural audio fixture, CPU, seed 12345, and the same installed model. Cold and warm four-difficulty charts were byte-identical to the baseline; the added Hard track and SyncTrack also matched.

| Case | Wall seconds | Max child RSS (KiB) |
|---|---:|---:|
| Baseline four difficulties | 27.218911 | 3782508 |
| Candidate cold four | 25.923297 | 3804860 |
| Candidate warm retry four | 0.415229 | 106276 |
| Baseline single | 19.108567 | 3805740 |
| Candidate single | 17.440125 | 3796224 |
| Add Hard with cached Expert preprocessing | 2.774629 | 1042800 |

These are single executions of a short fixture, not statistical claims about full-length songs. GNU time reports maximum child RSS, not simultaneous aggregate process-tree memory.

Run `python3 Tests/RemoteLibrary/benchmark-autochart.py --host-integration` on Linux with Node 24+, git, npm, FFmpeg, GNU time and .NET 10. The script installs the exact pinned licensed assets into a temporary directory, checks nonempty difficulties and seeded byte parity, compares CPU session reuse and isolated engines, and tests the actual host import and YARG.Core scanner. Results are emitted as JSON; neither models nor source media are published as artifacts. Use the correct baseline SHA from the repository's history via `--baseline` if reproducing on combined.

The subsequent [real CPU session-reuse run 48911451236](https://github.com/Kommynct/YARG/actions/runs/48911451236), at `96cf0b1ad18540ea06928b8e83080ace3fb63ec1`, validated the chart-only install and the derived CPU runner. All requested tracks contained notes, all cold/warm/batch four-difficulty charts were byte-identical, and no batch fallback occurred.

| Case | Wall seconds | Max child RSS (KiB) |
|---|---:|---:|
| Baseline four | 34.967641 | 3785168 |
| Candidate four, isolated | 36.330996 | 3786752 |
| Candidate four, reused sessions | 32.157979 | 3812104 |
| Warm retry four | 0.465319 | 131012 |
| Baseline single | 25.079416 | 3790600 |
| Candidate single | 24.946958 | 3790188 |
| Add Hard with cached Expert preprocessing | 4.252257 | 1041252 |

The runner's wall time fell 11.5% relative to the same candidate with isolated sessions, and 8.0% relative to the baseline in this run. Cold single-track latency was approximately unchanged. Installed model files occupied 500,825,259 bytes including notices and metadata; download/catalog estimates exclude those files. Install took 4.06 seconds on this runner (network and runner dependent). Session reuse is now the default for CPU multi-difficulty jobs, with an explicit opt-out and an isolated-process fallback. The initial runner experiment failed due to a misplaced shebang; the corrected run validated actual reuse.

## Scope and constraints

The initial model pack included unnecessary inpainting weights. The pinned catalog's chart-only Fretformer 2 component totals 500,780,621 remote bytes, compared with 952,319,821 for the full pack. This removes 451,539,200 bytes (47.4%) of download demand without changing the chart model. Full SHA-256 verification still precedes inference.

CPU/GPU and media-worker limits continue to prioritize gameplay. VP8 stream copy is limited to compatible video and is validated by decoding the result. Native playback for VP9/AV1, hardware encoding, GPU performance on the user's AMD system, sustained long-song throughput, and live-game frame times require separate device testing. Do not claim these short host benchmarks establish a global optimum.

## Background queue and frame-time budget

The remote queue now belongs to the application rather than the music library scene. Leaving the library does not interrupt inference. Downloads can be explicitly paused from the Downloads view; shutdown records interrupted jobs for recovery. Registration runs in the library, not while playing.

On Linux, CPU-limited worker groups start on physical-core partitions derived from the process's permitted CPU list and kernel SMT topology. Menu mode assigns available non-media cores to charting; gameplay starts at a single physical core shared with media, relaxes after four healthy half-second frame-time windows, and tightens after a missed window. Existing worker threads are re-affinitized within their dedicated process groups without restarting inference. Nice and idle I/O priority remain. GPU inference still yields to CPU on gameplay entry. Platforms without supported process-group affinity retain their existing scheduling safeguards.

This is a conservative 60 FPS feedback target, not a hardware-independent FPS guarantee. Actual player frame times, including no-import baseline and video playback, must be measured on the target AMD system. Host tests verify the controller policy and Linux scheduling; they cannot validate real GPU contention or Unity frame presentation.

## Experimental native media paths

Charting settings now include Compatible VP8 (default), Native VP9/AV1, and Native + hardware H.264. The latter two preserve a compatible original WebM video stream rather than encoding it again. A stream-copy is allowed only with compatible dimensions, pixel format, rotation and timestamps, and is decode-validated. Native mode falls back to VP8 when the original needs a conversion.

Hardware mode attempts H.264 VA-API on Linux render devices (AMD first) when conversion is necessary and gameplay is inactive. It emits an actual MP4, checks stream format/timing, and falls back to the existing CPU VP8 path if the device or codec fails. No AMD AV1 or VP9 encoding capability is assumed. New jobs snapshot the selected mode; old media checkpoints and VP8 manifests remain valid. File manifests explicitly allow only video.webm or video.mp4.

On Linux, Unity VideoPlayer plays VP8 WebM. For VP9, AV1 and H.264, FFprobe identifies the local video stream and FFmpeg decodes it directly into buffers for Unity's background texture. This keeps the original file intact and leaves audio playback to YARG. The Linux AppImage includes both tools and does not use VLC. Other Linux installations need FFmpeg and FFprobe on PATH or configured in the remote library settings.

The decoder outputs up to 1920×1080 at 30 frames per second of source time, with three reusable RGBA buffers. Software decoding and texture uploads add CPU and memory bandwidth costs. Host tests check remux parity, frame delivery, seeking and cancellation. Use the windowed playback checks in the [test guide](README.md) to assess synchronization and performance on the target device.

## Encoder context and local regeneration

Adapter 0.6.0 derives a separate batch pipeline from the verified pinned Autochart sources. CPU batches retain one encoder context keyed by exact beat-mel/mask bytes and encoder session identity. Decoder histories remain independent, with native difficulty tokens and unchanged sampling. Forced-solo and non-CPU paths do not use this optimization. `YARG_AUTOCHART_ENCODER_CACHE=0` disables it. The benchmark requires three observed reuses in a four-difficulty batch and byte-identical charts against both the prior adapter and a reuse-disabled control.

Local difficulty edits now pass a content-addressed, managed inference cache instead of discarding all preprocessing. The cache is limited to 1 GiB and eight audio identities; adapter keys still include engine, model, runtime, audio and timing inputs. Updated executable trust remains digest-specific and the known 0.5.0 adapter upgrades automatically without redownloading installed models. Its old caches may need one cold regeneration because the worker digest changed.

The real benchmark accepts `--long-songs` (120, 240 and 480 second repeated procedural fixtures) and `--gpu-probe` (explicit WebGPU, actual provider in coverage). Records include model token/beat counts, source duration and any upstream length warnings. These are timing fixtures, not evidence of chart quality on real music. The current model's 1,280-beat/8,192-token bounds remain; do not report an incomplete model output as full-song coverage.
