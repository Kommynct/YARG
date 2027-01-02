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

**Compatible VP8** remains the default. Both native modes require VLC and can retain VP9 or AV1 in WebM and H.264 in MP4. Unity’s Linux fallback may lack these codecs. Copy requires compatible dimensions, pixel format, rotation and timestamps. For H.264, the first presentation timestamp is shifted to zero while preserving the spacing between presentation and decode timestamps. This avoids an extra delay from reordered B-frames. YARG checks the MP4 stream, dimensions, start and duration. It fully decodes all copied video and falls back to encoding if copying or validation fails.

With at least eight logical processors outside gameplay, a separate audio pass can run alongside video copy and validation. These steps share the existing media budget. On smaller systems and during gameplay the steps run in sequence. When a conversion is needed, Native mode uses the existing VP8 settings.

Hardware mode attempts H.264 VA-API on Linux render devices (AMD first) when conversion is necessary and gameplay is inactive. It emits an actual MP4, checks stream format/timing, and falls back to the existing CPU VP8 path if the device or codec fails. No AMD AV1 or VP9 encoding capability is assumed. New jobs snapshot the selected mode; old media checkpoints and VP8 manifests remain valid. File manifests explicitly allow only video.webm or video.mp4.

Host fixture checks establish original-frame parity for native remux, not player playback or actual AMD performance. Retain Compatible VP8 for unverified devices.

## Encoder context and local regeneration

Adapter 0.12.0 uses the same pinned Fretformer 3 engine tree for existing Autochart 0.3.1 and fresh 0.3.2 installations. The derived CPU batch runner keeps one audio encoder result for the same session, beat count, channel count and SHA-256 of the beat-mel bytes. Each difficulty gets its own inference. Set `YARG_AUTOCHART_ENCODER_CACHE=0` to disable audio reuse or `YARG_AUTOCHART_BATCH=0` to run isolated processes. The short benchmark checks for three reuses and seeded byte parity. Only compare git baselines compatible with the selected runtime.

An exact raw-chart hit checks the input audio, timing, controls, runtime, model and adapter identities, checksum covering both chart and beat times, and required sections. It skips loading the preprocessing workspace and hashing weights that the job will never run. Every inference still verifies the model files. Changing a profile with identical underlying sampling can reuse a raw track. The adapter also recognizes the exact 0.11.0 worker for raw predictions and the known 0.8.0 through 0.11.0 workers for preprocessing. All other fields must match, including the exact upstream pin. Older raw predictions without a verified timing grid are excluded.

The managed cache retains up to 96 remote entries under 2 GiB and 48 local entries under 1 GiB. Search keeps up to 12 successful, bounded pages in memory for 60 seconds, keyed by exact query and cursor. Menu cache hits skip the 400 ms typing delay. Callers get independent copies. Empty and failed requests remain retryable.

The real benchmark accepts `--long-songs` (120, 240 and 480 second repeated procedural fixtures) and `--gpu-probe` (explicit WebGPU, actual provider in coverage). Records include model token/beat counts, source duration and any upstream length warnings. These are timing fixtures, not evidence of chart quality on real music. The current model's 1,280-beat/8,192-token bounds remain; do not report an incomplete model output as full-song coverage.


### Optional phrase review

With **Phrase checks** enabled in Auto, the adapter scans the generated guitar parts before returning the chart. When there are no suspect gaps it skips reading the stem tables. When evidence supports a retry, a single additional model call refills one region after the original engine exits. This can add latency on a first import. No lower resolution, shorter source audio or cheaper model is used. When the host provides persistent caching, the decision is stored separately from unmodified predictions. The key includes the inference scope, raw parts, playable parts, review timing and saved activity counts. Unchanged inputs can reuse an accepted repair or a decision to keep the original. Changing the review setting alone reuses the raw prediction.

## First import and recovery in 0.12.0

- [yt-dlp fragment concurrency](https://github.com/yt-dlp/yt-dlp#download-options) applies to segmented streams. Direct HTTP downloads still use one stream. The format selector, source ID, height, and audio quality stay the same. Import fails if a required segment remains unavailable after retries. A new attempt restarts the affected segmented stream because a partial file and its fragment index can disagree.
- FFmpeg now writes a deterministic Ogg container serial. Regenerating the same media with the same tools can retain the prepared-audio hash after an interruption. The Vorbis encoder, quality setting and timeline filter are unchanged.
- The adapter writes a checksum receipt when separation or beat detection completes, while the next stage runs. A retry verifies the receipt and all files. Changes, incomplete writes or unknown versions cause a fresh run. The chart worker always uses its normal inference steps for an unfinished difficulty.
- Auto keeps the usual provider probe. Confirmed CPU jobs can continue under gameplay scheduling limits. Only a CPU-only run can share the encoder across levels. Use `YARG_AUTOCHART_BATCH=0` to compare against independent processes. Version 0.12.0 used the original engine for a single difficulty.
- Packaging reuses the expected media hashes and checks the files again after generation. A clean six-file package can move directly to a shared library on the same filesystem. Cross-volume exports and directories with extra working files use the existing selective copy and destination verification.

These changes leave model weights, beat detection, sampling, difficulty profiles and phrase checks unchanged. Network speed, device selection, concurrent gameplay and the number of difficulties determine how much time they save.

## First charts in adapter 0.13.0

While browsing, Auto uses Autochart's WebGPU probe with CPU fallback. On Linux, a known software-only Vulkan driver selection or the absence of GPU device nodes sends Auto to CPU directly. Explicit selections still reach the requested backend. Auto tests availability. It does not rank multiple graphics cards or benchmark CUDA. The progress text names the provider during note generation. Parts of the pipeline still run on the CPU when WebGPU is active. Starting gameplay continues to give the renderer priority.

A fresh song can run instrument separation and beat detection together. Both read the exact prepared mix. The second process starts only after WebGPU selection. Note generation waits for both outputs. Failed parallel preparation discards its unverified results and retries sequentially. The shared receipt is written after both helpers finish successfully. Existing verified analysis, imported timing, a transcriber override or CPU-only selection keeps the sequential path.

- Overlap needs at least four available logical CPUs, 4 GiB of available RAM and a known duration of at most six minutes. On systems exposing [Linux graphics memory counters](https://docs.kernel.org/6.16/gpu/amdgpu/driver-misc.html), the worker checks for at least 8000 MiB total and 4800 MiB free on a single render device. With only [Unity's approximate memory total](https://docs.unity3d.com/cn/6000.0/ScriptReference/SystemInfo-graphicsMemorySize.html), the minimum is 12000 MB. These are conservative scheduling choices. Unknown capacity and ambiguous Linux devices keep the single-process path.
- Both paths can prepare the original spectral features on a CPU thread while loading the separation model. The sequential path reuses the decoded stereo downmix. Reusing a full-mix spectrogram requires the identical sample buffer and ONNX session. The beat detector keeps its separate mono decode. No model pass, difficulty, beat smoothing step, phrase review or sampling round is dropped.
- Set `YARG_AUTOCHART_OVERLAP=0` to test sequential analysis, or `YARG_AUTOCHART_BATCH=0` to use the unmodified upstream CLI. Neither option changes the selected chart profile. Use a new cache directory for each cold test. Compare chart bytes and the beat grid within the same backend. CPU and GPU may differ numerically even with the same seed.

## Charting during download

A split-stream import with the bundled Autochart adapter can request the best audio before the best video at the selected height. The same single yt-dlp process resolves both streams and merges them. The single-file fallback remains available. This changes which work can finish during transfer. The network still transfers all selected data.

1. The host looks for [yt-dlp progress records](https://github.com/yt-dlp/yt-dlp#verbosity-and-simulation-options) confirming a completed audio stream for the selected ID. It builds the file name from a numeric format ID and an allowed extension. This path requires at least four logical processors, spare worker capacity and inactive gameplay. The first 250 ms of the video transfer give short downloads a chance to finish without extra preparation.
2. The host uses [FFmpeg stream copy](https://ffmpeg.org/ffmpeg.html#Streamcopy) to put the separate audio in Matroska before applying the usual timeline filter and Vorbis settings. This duplicates the final container’s timestamp rounding. The worker can chart this private copy while yt-dlp downloads the video. The normal concurrency and gameplay limits apply.
3. The final merge still has to identify the exact video. The host prepares gameplay audio from that source again. It accepts the early chart only if the Ogg SHA-256 matches, the plugin remains trusted and the chart passes its checksum and loader checks. A difference in padding or container metadata can cause a fresh run on the final audio. The host discards failed provisional work and drains cancelled workers before cleanup. No provisional package is playable.
4. After publication, a registration counter wakes the library check on the next eligible menu frame. The regular recovery scan and retry timer remain in place. Only successful registration marks the song ready.

For an isolated comparison, measure from queue submission through the scanner and chart loader with fresh job and inference directories. Compare the same seed, device and media settings. Check decoded samples, frame hashes, presentation timestamps and chart bytes. Reordering streams can change inherited container tags, even when decoded audio and chart bytes agree.
