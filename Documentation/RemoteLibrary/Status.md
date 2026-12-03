# Implementation and verification status

This native development branch has compiled a real Unity Linux player in GitHub Actions; it is not a finished release. The final objective is only partially verified: real inference and normal song loading have been exercised on Linux; an authorized exact-ID remote media import also passed. Unity gameplay/UI, playback synchronization and GPU execution remain unverified.

## Phase 1 — repository audit and architecture

Inspected pinned YARG dev/Core, Autochart, ArchiveTune, ArchiveTune core and morideobfuscator source before changing architecture. [Architecture.md](Architecture.md) records actual classes, paths, dependencies, licenses and the incremental plan. No headless API or Unity-compatible Kotlin library was assumed.

Checks: source clones/submodules and entry-point inspection succeeded. The host initially lacked .NET, Node/npm tooling, gh and Unity; workspace-local SDK/tooling enabled host checks. Unity 6000.3.5f2, LFS assets and NuGet dependencies were subsequently restored; the player build is running on GitHub Actions.

Limitations/next step: successful AppImage packaging and runtime verification are still required before a release.

## Phase 2 — generic chart-generation plugin API

Added language-independent v1 NDJSON manifests, discovery, explicit digest-based execution consent, capability declarations, model lifecycle requests, isolated processes, bounded messages, transport validation, cancellation/timeouts and path checks. [Protocol.md](Protocol.md) is the public interface. No Autochart classes are referenced by generic generation core; only the default selected plugin/model settings name the bundled first provider.

Checks: discovery, registration, invalid manifest/version/path rejection, untrusted worker refusal, changed-worker consent invalidation, model install/update protocol, response identity validation, process quoting, live progress, cancellation and timeout tests pass. These protocol tests use an explicitly labeled test fixture, not fake AI inference.

Limitations/next step: ordinary worker processes are crash isolation, not an OS privilege sandbox. Only reviewed, explicitly enabled code should execute. Windows/macOS process-tree behavior needs platform tests; Linux uses process-group termination. Manifest consent does not hash every installed dependency.

## Phase 3 — Autochart plugin

Bundled an independent MIT adapter, with separately installed pinned AGPL Autochart source, ONNX runtime/dependencies and separately downloaded licensed weights. Uses actual CLI job/result/events and upstream Demucs workspace helper. Exposes Fretformer 1/2, four guitar difficulties, CPU/auto/CUDA/WebGPU selection. Merges requested difficulty sections only when timing tracks match. Installs/verifies model packs with upstream catalog hashes/licenses.

Checks: actual runtime installation and approximately 1.1 GiB Fretformer 2 model installation succeeded. A real CPU Expert inference on procedural audio/video completed, produced playable notes, packaged a video song, and passed the real Core scanner/chart/background loader. A Hard+Expert pure-tone test correctly failed validation because Hard contained no notes; no notes were fabricated. A separate 30-second procedural-music Hard+Expert run also passed actual inference, merged chart validation, packaging and Core loading.

Limitations/next step: no GPU execution claim. Inpaint UI/model and lite model are not exposed. Upstream model quality, short/nonmusical inputs and long-song limits still apply. Native validation rejects empty requested difficulties. Model updates are to the plugin's declared pinned revision; no unattended latest-weight replacement.

## Phase 4 — YouTube Music provider

Added original C# WEB_REMIX video search, continuation parsing, title, artist/uploader, available album, duration, artwork and exact video identity. Search has no chart-generation dependency. It does not independently search for a replacement music video.

Checks: parser fixtures cover initial/continuation responses, duplicate IDs, invalid IDs and metadata. Live native C# search and a continuation page passed against YouTube Music. yt-dlp metadata resolution for that exact returned video ID succeeded with 18 available formats.

Limitations/next step: WEB_REMIX is a private endpoint and can change. Video results may provide an uploader rather than the musical artist, and no album. Search is unauthenticated; private/account-only catalog searching is not implemented. Authorized media login can use an explicitly selected exported cookies file, never automatic browser-cookie collection.

## Phase 5 — media acquisition and importer

Added exact-ID yt-dlp acquisition (as subsequently authorized by the user), explicit download-permission setting, optional cookies file, original-video identity confirmation and an alternate explicit local-original-video mapping. FFmpeg/FFprobe require both moving video and audio; output is Ogg Vorbis plus silent VP8 WebM and cover art. No audio-only fallback. Preparation pads audio against the source origin and carries delayed video through native millisecond offsets.

Checks: actual FFmpeg preparation passes; downloader contract tests verify exact watch URL/no playlist/no ambient configuration. Actual yt-dlp resolution passed. Real acquisition from an explicitly mapped procedural original video went through actual inference and song packaging. Audio/video timeline lengths/start times agree within 50 ms in the baseline fixture; an original 500 ms video delay is preserved in metadata.

Checks also include an authorized exact-ID Sintel trailer download through yt-dlp, stream merging, media preparation, real Fretformer inference, packaging and normal Core loading. Retrying the persisted job reused the downloaded source streams.

Limitations/next step: a catalog music-video selection through interactive gameplay, mid-transfer interruption/resume and authenticated failure cases remain release checks. The local-original-video integration is not presented as proof that every YouTube selection can download.

## Phase 6 — persistent cache and library registration

Added dedicated managed song/job/model/plugin roots, bounded persistent queue, identity deduplication, settings/plugin/model fingerprints, per-file hash manifests, atomic completed-song publication, background recovery, retry and ownership-checked removal. The normal SongContainer scanner includes only the completed managed root. Refreshes are serialized with other library scans; scan failures propagate. Registration waits until the existing scanner actually finds the completed folder.

Checks: duplicate selection, settings/model invalidation, incomplete/modified cache, interrupted journal recovery, registration acknowledgement/restart recovery and preservation of manual song folders pass. The real YARG.Core scanner and chart loader load the produced song and playable notes.

Limitations/next step: no checkpointed inference resume; failed preparation/generation restarts. A changed fingerprint requires explicit removal/regeneration, preserving the previous completed song. Downloads can reuse yt-dlp partial files. Storage changes require restart and do not migrate prior imports. Queue concurrency is deliberately one inference/media job with capacity 32.

## Phase 7 — existing native video playback

Packages video.webm and native video_start_time/video_end_time/video_loop metadata. Reuses BackgroundManager/YargVideoPlayer for seeking, pause, restart and song-speed behavior. Adds texture/venue aspect fitting instead of a YouTube player. Explicit video end times prevent accidental short-video looping.

Checks: actual video encoding, silent VP8 streams, aspect dimensions, timeline metadata and real Core background selection pass. Generated packages include the video and no embedded network player.

Limitations/next step: Unity/VLC decoding, visible/audible synchronization, seeking, pause/restart, runtime speed changes and portrait/4:3 letterboxing have NOT been executed. The existing player's behavior cannot be certified from a headless Core test. Run the README playback checklist on Linux before considering this phase verified.

## Phase 8 — native UI and background work

Extends the existing MusicLibraryMenu partial class, SongSearchingField, ViewType/SongView list and navigation. Adds source/result rows, artwork, end-of-list continuation, queued/imported status, cancellation/retry/removal, plugin consent, runtime/model install/verification, model/device/instrument/difficulty choices, download permission, authentication-file selection and storage selection. No separate app, song-selection scene or gameplay mode.

Checks: services and runtime bridge compile against actual Core. UI integration is source-reviewed and follows the existing list/search APIs. Expensive media/inference and cache recovery run outside the Unity main thread.

Limitations/next step: the cloud build compiled the UI code and reached shader compilation; it has not been interactively tested; layout, focus, controller navigation and artwork must be checked there. New UI strings are currently English literals and need localization. Automatic acquisition always begins when a result is selected; advanced scheduling/concurrency controls are not included. The AppImage packager bundles Node/npm, yt-dlp, FFmpeg/FFprobe and VLC; Python 3.11+ remains a host requirement. Other builds require tools on PATH or configured.

## Phase 9 — tests, docs and publication

Added a host test executable, a .NET Standard 2.1 compatibility build, protocol/setup/architecture documentation and Linux GitHub Actions checks that do not download models or require Unity. Weights, inference runtimes, test-media scratch, credentials and signed media URLs are excluded from publication.

Local evidence: the final source passes 44 host assertions, including background recovery and delayed-video normalization. The final .NET Standard 2.1 compatibility build passes with zero warnings/errors. Live search/pagination and real CPU Expert import passed independently. No Unity test result or finished Linux game binary is claimed.

Next step: finish the GitHub Actions Unity/AppImage build, then run the interactive search-to-gameplay and GPU/playback checks above. The implemented branch has been published to https://github.com/minkytown/YARG/tree/remote-music-library . A source fork is not a substitute for those release checks.

## Final verification record

- Final host suite: **44 assertions passed** on Linux (.NET 10, Node 24, FFmpeg/FFprobe).
- Final .NET Standard 2.1 services/runtime bridge build against pinned YARG.Core: **0 warnings, 0 errors**.
- Native C# live search: results, exact IDs and continuation page **passed**.
- yt-dlp exact-ID metadata resolution: **passed**, 18 formats; no media download claimed.
- Real Fretformer 2 CPU Expert -> generated video song -> Core scanner/chart/background selection: **passed** on an eight-second procedural fixture.
- Hard+Expert pure-tone run: **rejected empty Hard difficulty**, correct validation behavior.
- Musical Hard+Expert integration: **passed** using Autochart's original 30-second procedural music fixture and a moving procedural video. Both generated difficulty tracks passed Core validation.
- Authorized exact-ID remote media import: **passed** with the Sintel trailer, including real inference and Core loading.
- Unity Linux player build: **passed** in GitHub Actions. AppImage packaging exposed an incompatible upstream libusb asset; the packaging fix is being tested. UI/playback and GPU checks remain release blockers.

The first [GitHub CI run](https://github.com/minkytown/YARG/actions/runs/46231893207) built successfully, then exposed an overly strict zero-offset assertion in the test fixture on Ubuntu FFmpeg. The importer preserved the source timestamp; the baseline test now accepts codec-level offsets below 50 ms while the separate 500 ms offset test remains precise. All 44 local assertions pass with this correction. The corrected [CI rerun passed](https://github.com/minkytown/YARG/actions/runs/46234956103) on commit 48519b3.

## Linux editor setup follow-up

Unity 6000.3.5f2 and official portable Unity Hub were installed in the task workspace, YARG Git LFS assets were restored, and its NuGet dependencies were restored with NuGetForUnity.Cli 4.5.0. An earlier local editor invocation exited with code 198 for a missing license. The user subsequently supplied a license and authorized encrypted Actions secrets; cloud build configuration now passes the credential-presence preflight. Actual Unity activation is verified by the cloud build, not by that preflight. Builds now run on GitHub Actions at the user’s request.

The real authorized Sintel trailer acquisition test exposed that yt-dlp's ffmpeg-location requires a filesystem path, not a bare command name. The importer now resolves the configured command through PATH before passing it. Retrying the same persisted job successfully reused/downloaded the original streams, merged the source, prepared media, and reached actual model inference. The real test completed successfully: authorized exact-ID download, stream merge, preparation, Fretformer inference, atomic packaging, normal Core chart loading and original-video background selection all passed. Sintel attribution/license: (c) copyright Blender Foundation | durian.blender.org, CC BY 3.0, https://durian.blender.org/sharing/ . This is a media-import test; the film trailer was not found in the Music search catalog, so it is not claimed as proof of a complete catalog-search-to-gameplay test.

Unity-bundled Mono compatibility probe: **passed** UTF-8 request/results, progress before process exit, and cancellation of the complete Linux worker process group using the actual worker host. Reproduction source/runner are in Tests/RemoteLibrary/MonoWorkerProbe.cs and run-unity-mono-probe.py. The final host suite remains **44 assertions passed** after the FFmpeg-resolution fix; the actual Unity player build is in progress in GitHub Actions; gameplay verification remains pending.


## GitHub-hosted player build follow-up

Unity license activation succeeded in GitHub Actions using repository secrets.
The first activated build exposed two build-image dependencies: HIDrogen loads
`libhidapi-hidraw.so.0` through managed native imports, and the checked-in Blender
model requires a newer Blender than Ubuntu 22.04's 3.0 package. The corrected
image explicitly installs HIDAPI and checksum-verifies official Blender 4.4.3.
Its log confirms successful model-to-FBX conversion, no missing HIDAPI library,
and no C# compiler errors before shader compilation. These checks do not claim
a finished player or successful gameplay. Follow the
[corrected build](https://github.com/minkytown/YARG/actions/runs/46248247294).

A separate `Linux AppImage launch check` workflow can download a successful
player artifact and launch it in an isolated Xvfb display with software OpenGL.
It captures screenshots, player logs and loader failures without running the
Unity editor locally. It still requires inspection of the captured screen and
cannot certify real controller hardware, GPU inference or A/V synchronization.


The corrected cloud run successfully compiled the real Linux player, then
packaging rejected the upstream libusb asset because it requires glibc 2.38.
HIDrogen 0.5.3 uses the standard libusb API. The AppImage now substitutes only
its staged copy with Ubuntu 22.04's libusb 1.0.25, records the corresponding
source/package license, and checks every native import against the library.
All 26 imports were verified against the official Ubuntu package; its maximum
glibc requirement is 2.34. The checked-in upstream binary is unchanged.
Successful Unity imports/shaders are now cached independently of packaging,
so a later packaging failure does not discard all compiled work.


The libusb retry built Unity successfully, saved a 1.66 GB import/shader cache,
and verified all 26 USB entry points. Packaging then correctly rejected the
system VLC 3 runtime: the existing VLCUnityPlugin requires `libvlc.so.12` from
VLC 4, as documented in `vlc/BUILDING.md`. CI now builds the pinned VLC revision
`169ec94fc4073b67171c5e7fc322cfa67331c5ee` separately, using Ubuntu 22.04 codec,
OpenGL and PulseAudio dependencies. Its runtime ABI is checked before Unity.
The AppImage places matching VLC libraries and codec modules in the existing
`YARG_Data/Plugins` layout, preserves SONAME symlinks, and includes the exact VLC
source and build recipe. No VLC 3-to-4 library renaming or video removal is used.
The cloud build and actual launch check must pass before this is considered
verified video playback.

The native result list now loads artwork for visible rows with at most eight
concurrent requests and a 64-entry least-recently-used cache. It can reload
images after reopening the menu and display images on later result pages;
this UI fix still requires the next Unity build and interactive verification.


## Actual Linux player launch

The cloud AppImage build and package checks passed on commit `a45bd54`.
The downloaded AppImage, source archive and build information also passed their
published SHA-256 checks locally. An actual software-OpenGL launch then exposed
a pre-existing MIDI startup crash when ALSA sequencer devices are absent: the
old Minis backend registered update callbacks before its constructor could
fail. The new package pin `c4f63221fe9bb5d431d50e0e42c1c76dfff30bbc`
includes upstream initialization and device-queue fixes while retaining YARG's
public MIDI API; its native Linux runtime requires glibc 2.34, compatible with
the Ubuntu 22.04 baseline. A separate focus-event guard prevents access to
settings before their initialization. These fixes require a new player build
and repeated actual launch testing; the earlier binary is not a verified
working release.

## Native Crab Rave workflow verification

The replacement player at `0a66d543` built and packaged successfully in
[Actions run 46359731836](https://github.com/minkytown/YARG/actions/runs/46359731836).
Its actual Linux software-OpenGL startup passed in
[run 46361851179](https://github.com/minkytown/YARG/actions/runs/46361851179),
without the earlier fatal MIDI callback crash or settings focus exception.

The user selected video `LDU_Txk06tM` for the real search-to-gameplay test.
The first charting-enabled runner installed the real pinned Autochart runtime
and Fretformer model successfully, then correctly failed because simulated
mouse input had not opened the remote library and no import job was created.
The runner now waits for pointer movement and press/release transitions to be
sampled by Unity, pastes the search query through the normal X11 clipboard, and
installs EGL for the native VLC plugin. The authorized import guard requires
the selected video's exact URL. Charting-enabled tests must observe completed
library registration and the existing gameplay-state export for that exact
folder with unchanged file hashes. Full Crab Rave import, video playback and
scoring remain unverified until the actual workflow and evidence pass.

[Run 46368074823](https://github.com/minkytown/YARG/actions/runs/46368074823)
confirmed the connected native bot, real Music search, selected identity
`LDU_Txk06tM`, and creation of a real native import job. The journal moved from
Acquisition (2) to Failed (8): YouTube required sign-in to confirm that the
GitHub-hosted downloader was not a bot. Conversion, generation, registration and
gameplay therefore did not run for this video. No replacement video or
audio-only fallback was used.

The follow-up adds an optional encrypted `YOUTUBE_COOKIES` secret path with
YouTube-domain validation, private temporary-file permissions and unconditional
cleanup. The original-video URL guard remains active. The native importer now
provides authentication recovery instructions for the observed rejection, and
failed jobs expose a full-error dialog through the existing music library.
Regression coverage uses the recorded rejection as an error fixture, not as
evidence of successful downloading. Authenticated acquisition and the complete
Crab Rave gameplay test still require a supplied, accepted YouTube session.

The user subsequently authorized using their LibreWolf YouTube session. Only
YouTube-domain cookies from the primary profile were uploaded directly to the
encrypted Actions secret; no plaintext local export was saved. In
[run 46369370905](https://github.com/minkytown/YARG/actions/runs/46369370905),
the actual native journal reached Acquisition at 06:55:17 UTC and Preparation at
06:55:25 UTC: authenticated exact-video acquisition succeeded. The run was
superseded while preparation was still active after twelve minutes. The updated
AppImage at `851a5ed6` built successfully in
[run 46369049246](https://github.com/minkytown/YARG/actions/runs/46369049246),
and the cloud suite passed 46 assertions plus two cookie-scope/permissions tests.

The next production fix bounds prepared video height to 1080p, retains the
original moving visuals, frame rate, display aspect ratio and native timing,
and uses libvpx's faster `good`/`cpu-used=4` setting with two encoder threads.
Smaller sources are not enlarged. Real FFmpeg progress feeds the existing import
queue. A 4K fixture regression verifies output dimensions, aspect ratio and
progress; the existing delayed-video test continues to check timing. This fix
requires its cloud tests, updated player build and a fresh full gameplay run.

The v2 NuGet restore subsequently timed out repeatedly. The exact installed
NuGetForUnity 4.5.0 implements v3 feeds; the fork now uses the official v3 index
and caches `Assets/Packages` by the pinned package/configuration hashes. The
actual Unity player and AppImage at `ef97232` built successfully in
[run 46399303493](https://github.com/minkytown/YARG/actions/runs/46399303493).

The full native test
[46401979409](https://github.com/minkytown/YARG/actions/runs/46401979409)
downloaded the selected video in eight seconds, prepared its media in about
5 minutes 28 seconds, ran real Fretformer generation in about 2 minutes 54
seconds, and atomically published the song. It then timed out in Registration.
The shorter five-minute probe ended during preparation; it did not establish
that conversion was stuck. The full log supplies the actual stage timings.

The registration defect is a null loading-screen context:
`SongContainer.RunRefresh(false)` completes the scan, then calls
`SongSources.LoadSprites(null)`, which unconditionally dereferenced that context
before acknowledging the import. The next fix makes the loading-text update
optional while keeping real source-icon loading. Registration failures become
persistent retryable errors with logged exceptions, and retry reuses the valid
completed package. Worker progress is journaled at a bounded rate so diagnostic
readers can observe actual model-stage detail. The native registration/gameplay
rerun remains required; no successful Crab Rave gameplay is claimed yet.

The `9554a7e` Linux AppImage built successfully in
[run 46412560807](https://github.com/minkytown/YARG/actions/runs/46412560807).
The cloud regression suite passed 50 assertions and two cookie-handling tests.
[Native run 46474567445](https://github.com/minkytown/YARG/actions/runs/46474567445)
then completed the exact-video import and library registration with real
Fretformer v2 inference. Its five packaged file hashes are recorded in the
`native-import-result.json` artifact. Normal gameplay did not start: the open
library's `SongSearching` cache still held the empty list from before import,
even though the scanned container correctly reported one song. Registration now
uses the existing `Refresh(false)` method to invalidate that cache and update
recommendations before rebuilding the menu. This correction still requires a
new player build and a full gameplay rerun.

The corrected `b28a9b7` player built in
[run 46478420814](https://github.com/minkytown/YARG/actions/runs/46478420814).
[Run 46484222052](https://github.com/minkytown/YARG/actions/runs/46484222052)
passed the native import, registration, gameplay-folder/file-hash checks and
audio measurement (-33.86 dB RMS). Screenshots show normal Expert guitar
gameplay, pause/restart, and a completed bot result of 163,154 points with
437/437 notes hit. **The full video objective is still incomplete:** gameplay
screenshots show a black background. A green automated launch result does not
establish working video playback.

The video correction preserves VLC's decoder/output by pausing during first
texture preparation instead of stopping it. Preparation errors or failure to
produce a texture now retry the same local video through YARG's existing Unity
VideoPlayer path. Late preparation seeks to the current song timeline. Optional
`YARG_VIDEO_DIAGNOSTICS=1` logs native video/audio clock samples without media
contents. The strengthened cloud test must reject black/static gameplay
backgrounds; the corrected build and video rerun remain required.

The `630bbc7` build succeeded in
[run 46488760582](https://github.com/minkytown/YARG/actions/runs/46488760582).
The independent procedural playback regression
[46491780238](https://github.com/minkytown/YARG/actions/runs/46491780238)
showed visible moving video, but failed its timing gate. The new observed
exception identifies the original black-video cause: the SDK's `OpenAsync`
calls `libvlc_parser_queue`, which the pinned VLC runtime does not export.
The wrapper previously discarded that task's exception. Runtime recovery
rendered the same file through Unity VideoPlayer, where the `time` getter
retained its last seek value during playback. Therefore those timing samples
cannot establish presentation alignment.

Local video now uses the existing non-parsing VLC `Open` API and the native
player's length, avoiding parser-dependent metadata. The exact runtime header
documents microsecond units for player length/time. Pausing uses the actual
SDK's idempotent `SetPause(true)`. Unity fallback receives the song audio clock
through its supported external-reference-time API; diagnostic timestamps use
`frameReady` frame positions for the prepared constant-frame-rate test media.
The clock gate is unchanged. New player build and both playback/full original
video tests are still required.

## Settings and shared-folder continuation

- **Source audit and integration.** Continued the existing remote-library branch after matching the supplied artifact to `dc1fff1d`. Reviewed the upstream YARG and Core entry points, Autochart’s pinned headless pipeline and licenses, and ArchiveTune’s pinned Kotlin Core search, authentication and playback interfaces.
- **Plugin and model setup.** Moved charting controls to Settings → Songs → Remote Songs and Charting. The section discovers drop-in worker manifests and defaults to a compatible model when one plugin is enabled. Autochart’s model action installs its pinned runtime when needed. The real Fretformer 2 CPU test generated Hard and Expert charts into a selected folder and loaded the output by scanning that parent through YARG.Core. Unity’s bundled Linux Mono also passed UTF-8 and whole-process-group cancellation checks after the NixOS process lookup fix.
- **Search and import.** Live anonymous YouTube Music search and pagination passed. Host integration used an authorized local test video and the actual Fretformer 2 model. An authenticated YouTube download and GPU inference were outside those results.
- **Shared destination and recovery.** New imports use a selected scan folder immediately, with per-job destinations captured when queued. Test coverage includes a regular nested song package, re-scanning, recovery between file transfer and chart publication, deduplication across destination changes, and removal limited to managed folders.
- **Linux checks.** 67 host assertions, two cookie-handling tests and the .NET Standard 2.1 compatibility build passed. The supplied artifact’s archive checksums matched. Its original launcher failed to start yt-dlp on NixOS due to a bundled OpenSSL conflicting with host Python. The revised launcher passed the package helper check against the unpacked artifact. The licensed Unity 6000.3.5f2 Linux player build succeeded. An isolated OpenGL player showed 20 live anonymous YouTube Music results with thumbnails and saved a song destination selected through the new Settings section.


### Native playback verification

The supplied AppImage entered normal gameplay after using matching host ALSA libraries. Its VLC backend rejected the llvmpipe software renderer, then Unity’s fallback showed a maximum stable clock error of 12.207 seconds. The updated build selects Unity’s video backend immediately on this renderer and applies bounded corrections against presented frames. The same fixture showed moving video after restart and five paused clock samples. The maximum stable error fell to 1.344 seconds, which still exceeds the regression’s one-second limit. The bundled BASS library decoded non-silent audio from the real shared-folder import in decode-only mode. The isolated PulseAudio monitor remained silent during the gameplay run, so audible in-game output remains unverified in this environment.

### Exact-link import on the NixOS desktop

The installed `0a66d543` AppImage failed its package check because bundled OpenSSL shadowed the host Python dependency. The rebuilt AppImage passed its package check and used the host ALSA library, allowing BASS to initialize and create a stream in the desktop’s PipeWire session. The test sent only that stream to a temporary PipeWire sink.

Pasting the full requested YouTube watch URL in the native library produced the single Noisestorm upload `cE0wfjsybIQ`. The AppImage acquired the original video and audio anonymously, ran Fretformer 2 for Hard and Expert guitar, published the five hashed song files under the configured scan folder and registered the result. Gameplay opened the exact installed folder and verified all five hashes. The PipeWire monitor captured ten seconds of non-silent game output at up to −53.19 dBFS RMS with the test stream volume already set to 47 percent.

On software OpenGL, native playback passed the moving-image, pause, restart and one-second clock checks. The largest sampled clock difference during steady play was 0.295 seconds at 1× speed. The Linux Unity player built successfully and 70 host assertions passed, including exact-link handling and playlist exclusion.
