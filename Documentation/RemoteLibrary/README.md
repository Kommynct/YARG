# Native remote music library (development)

This branch extends YARG's existing Music Library list and search field. It is not a separate player, external gameplay mod, or new gameplay mode. Read [Status.md](Status.md) for verified behavior and remaining release blockers.

1. Build YARG with the upstream-required Unity 6000.3.5f2, Blender, Git LFS assets, Core submodule and NuGet dependencies. The new host-only tests do not replace a Unity build.
2. Install standalone Node 24+, npm, git, FFmpeg/FFprobe with Vorbis/VP8 encoders, and yt-dlp. Put executables on PATH or set their paths in `<YARG persistent data>/remote-library.json`. Node path is also supplied to yt-dlp for its supported JavaScript runtime.
3. Open **Quickplay → YouTube Music**. Search by track or artist, or paste a YouTube video URL to look up that exact upload. Select a result to stream a short audio preview when previews are enabled. **Preview** can also start the sample explicitly. Starting an import stops it. Long selected titles scroll. More results load when you reach the end.
4. Select a result to open per-song import options, then choose Import now. The first import can ask for download permission, plugin trust and the model license together. YARG installs the selected model and its runtime on demand. Only import videos you are authorized to download. If authorized access needs authentication, choose an exported Netscape cookies file in settings.
5. Import progress appears on the result and in **Downloads**. Transfers show a percentage when the size is known or the amount received otherwise. Leaving YouTube Music pauses unfinished imports. Reopening it resumes those imports from their saved files. Use **Cancel** on an active row to discard a new import and its partial files. Select a failed row for error details and retry. Select a finished song to play it directly. Returning from difficulty selection or the results screen restores the search or Downloads view and the song selection. Click its secondary text or press the usual **More Options** control to add a difficulty or remove the download.
6. Use **Settings → Songs → Remote Songs and Charting** or **Downloads → Charting settings** to choose the charting model, video quality and song destination. **Manage charting plugins** contains the plugin folder, rescan and enable/disable controls. Each installed plugin ID has independent persistent enable/disable state. Disabled plugins cannot be selected, trusted from an import dialog, or run; enable them again in plugin management. The only bundled model is Fretformer 3 guitar, powered by [Autochart 0.3.2](https://github.com/dvar0/autochart/releases/tag/v0.3.2) (existing 0.3.1 installs share the same engine). Built with [Autochart](https://github.com/dvar0/autochart). Fretformer 3 weights and the Diffusion beat finder are non-commercial; the installer retains the model notices and licenses. Settings define defaults; the import dialog can override the model, requested difficulties/instruments, inference device, fixed seed, and video height for a single song without modifying defaults. Quick retries and difficulty expansion retain that song’s settings. Failed imports also offer Edit settings and retry: change model, seed, difficulty or advanced controls without deleting the import or reacquiring verified media. Editing a failed update of a saved generated chart explicitly regenerates the selected difficulties; the saved chart remains intact until replacement succeeds. New Fretformer 3 jobs default to [Auto by difficulty](GeneratedDifficulties.md). Select Manual in Autochart generation options to adjust sampling, style, guidance and target notes per second. Existing custom settings are retained. Choose the [beat timing mode](GeneratedDifficulties.md#beat-timing) separately from the chart style. Auto enables [phrase checks](GeneratedDifficulties.md#phrase-checks) to ease repeated chords and review long gaps. The 0.13.0 adapter accepts known 0.12.0, 0.11.0, 0.10.0, 0.9.0 and 0.8.2 revisions for retries and expansion. Enable the new adapter in Manage charting plugins after an upgrade. Modified plugins require their own explicit trust.

The optional `LocalVideos` setting maps `youtube-music:<exactVideoId>` to an authorized local original video. This is an alternate acquisition implementation and the deterministic Linux integration-test path, not a title search or video replacement. Both audio and video must be present. FFmpeg derives gameplay audio and silent video from that same source.

## When YouTube limits requests

Automatic previews wait 400 ms for the selection to settle. YARG skips unselected rows, failed imports and automatic remote previews while an import is active. A manual preview can still start immediately under normal conditions.

If the downloader reports **HTTP 429**, YouTube is limiting requests. YARG pauses remote previews and shows a countdown in Downloads. If the transfer has not started, YARG can retry the same selection once after two minutes or a longer reported Retry-After interval. Queued downloads restart at least five seconds apart with one fragment at a time during recovery. Further limits increase the delay. A wait longer than ten minutes returns control to the player. Choose **Retry** later. Cached originals and local videos do not need to wait.

A verification challenge alone stops the request. A video-specific sign-in requirement is reported separately. YARG does not read browser sessions automatically or substitute another upload. A new release cannot lift a limit imposed by YouTube.

## Storage and control

Defaults below YARG's persistent data:

```text
remote-library.json
ChartPlugins/Autochart/{plugin.json,worker.cjs,LICENSE,runtime/}
ChartModels/{f3-guitar-1/,...}
RemoteSongs/
  Jobs/<jobId>.json
  Jobs/<jobId>/...partial download and generation scratch...
  Songs/<sha256(provider:videoId)>/
    song.ini
    song.ogg
    video.webm or video.mp4
    album.jpg
    notes.chart
    metadata.json
```

YARG uses the first configured Song Folder for new imports by default. If you have several folders, select the destination in **Save songs to**. YARG places completed songs under `<scanned folder>/RemoteSongs/Songs`. Changes take effect for newly queued imports. Add that same scanned folder in Clone Hero and choose **Scan Songs** there. When there are no configured Song Folders, or you select **YARG managed storage**, YARG uses its persistent data directory as shown above.

Downloads, inference work and journals stay in YARG’s managed storage. A shared destination receives the final chart only after the companion files have arrived and their hashes match. YARG extracts local artwork from a frame of the selected video. Remote rows use the provider’s artwork. The [audio and video timeline filters](https://ffmpeg.org/ffmpeg-filters.html) pad delayed audio and normalize video presentation times. The song metadata retains the original video delay in milliseconds.

**Compatible VP8** is the default. YARG retains compatible VP8 and converts other video to VP8 at the selected height limit, without upscaling. **Native** can also preserve VP9 and AV1 in WebM and H.264 in MP4 on VLC systems. Every copied video is decoded for validation. See [video compatibility and fallback](Performance.md#experimental-native-media-paths).

On eligible Autochart imports, YARG requests the full-quality audio first so it can start [charting while the video downloads](Performance.md#charting-during-download). It only uses this chart if the final prepared audio matches exactly. YARG still verifies the original video ID, complete media, chart and song registration.

The queue accepts up to 32 jobs. Three downloads can run simultaneously with one media preparation and one chart-generation job. The first download can fetch up to eight [DASH or native HLS fragments](https://github.com/yt-dlp/yt-dlp#download-options) concurrently on a system with at least four logical processors outside gameplay. Additional downloads, smaller systems and jobs starting during gameplay use up to four. A missing fragment fails the download so the song timeline stays complete. On Linux, background helpers run at lower CPU and I/O priority. With taskset available, inference and media tools use separate, limited parts of the process’s allowed CPU set. Auto charting delegates device selection to the plugin while browsing. When a model also supports CPU, jobs starting during gameplay use CPU, and a running potentially GPU-backed job switches to CPU if gameplay starts. If Autochart confirms the rest of the job will run on CPU, gameplay can throttle it in place. Autochart shows the selected provider during transcription. On systems with enough graphics memory it can [analyze instruments and timing together](Performance.md#first-charts-in-adapter-0130). Completed imports persist across restarts and keep their original video identity. A difficulty can be added to a completed song independently of the defaults. YARG reuses saved audio and video and keeps the original chart sections when the plugin returns the same timing map. Enabling a default difficulty also offers to queue it for compatible finished downloads. Removal only affects managed, identity-marked imports.

A crash leaves a retryable journal. Restart recovery verifies cached files on a background task before accepting new imports. yt-dlp can resume ordinary HTTP transfers. An interrupted segmented stream restarts from its first fragment. Autochart can reuse verified instrument analysis and beat detection even if the first difficulty was interrupted. A partially generated difficulty starts again. Changing the destination leaves earlier imports in their original folders. Existing imports in YARG’s persistent data directory remain available. Keep earlier shared song folders in each game’s scan paths if you still want those songs to appear. Settings remain editable in remote-library.json for executable/plugin/model paths and explicit local-video mappings.

Known bundled adapters update automatically, retaining existing weights and songs; review and enable the updated digest. Older default model selections migrate to Fretformer 3. Existing saved charts remain playable; to regenerate with a different model, explicitly select it. To install a legacy model, install a separate compatible third-party worker and manifest with its own unique plugin ID. Custom adapters are not overwritten. Model install/verify/update applies the revision declared by that adapter. This avoids automatically executing downloaded plugins or swapping model versions underneath a queued import.

Private YouTube Music WEB_REMIX search is not a guaranteed public API. Network or authentication failures are displayed. yt-dlp can also fail as YouTube changes; install a supported yt-dlp update separately. There is no claim of unlimited service quota, universal availability, or authorization for every search result.

## Tests

From the repository root, with .NET 10 and Node 24+:

```sh
git submodule update --init --recursive
dotnet build Tests/RemoteLibrary/Compatibility.csproj
dotnet run --project Tests/RemoteLibrary/RemoteLibrary.Tests.csproj
```

FFmpeg/FFprobe are required. A separate probe can compile the real worker host against the exact Unity reference assemblies and run it on Unity's bundled Linux Mono (it does not launch or activate the editor):

```sh
python3 Tests/RemoteLibrary/run-unity-mono-probe.py --editor /path/to/Unity/Editor --dotnet /path/to/dotnet --node /path/to/node
```

This verifies UTF-8 pipes, streamed progress and process-group cancellation on the actual embedded runtime. It does not replace a licensed Unity build/gameplay run.

The normal suite runs a fixture charting plugin with procedural media, FFmpeg, and the real Core scanner, chart loader, and background loader. Run the following commands for live search and model inference.

```sh
dotnet run --project Tests/RemoteLibrary/RemoteLibrary.Tests.csproj -- --live-only
YARG_REAL_PLUGIN_ROOT=/path/to/installed/ChartPlugins \
YARG_REAL_MODEL_ROOT=/path/to/ChartModels \
YARG_NODE=/path/to/node \
dotnet run --project Tests/RemoteLibrary/RemoteLibrary.Tests.csproj -- --real-only
```

Install the Autochart runtime/models first through its protocol or native management. The real test uses the actual adapter, downloaded model, procedural original video, FFmpeg, Core scanning and chart/video selection. Set `YARG_REAL_SONG_FOLDER` to a disposable scan folder to exercise the shared destination with real inference. CPU integration is slow. It is separate from Unity UI and gameplay playback checks.

Before submitting the PR, run a licensed Unity player build and check the following on Linux.

- Navigate local tracks, remote results, and Downloads with the keyboard and a controller. Scroll through several result pages while thumbnails load and check that selected long titles keep scrolling.
- Move across several results while a preview starts. Check that selecting another row, closing the library, or leaving the game window stops the old audio.
- Import an authorized video using yt-dlp. Cancel and retry, restart during an import, and check that recovery registers the finished song. Play it and return to the same library selection.
- Exercise Unity and VLC video playback with 4:3, 16:9, and portrait sources. Check positive and negative offsets, pause and resume, seeking, practice restart, 50%, 100%, and 150% speed, and synchronization over a full song.
- Test charting on the GPU and check what happens when gameplay begins during chart generation.

See [Architecture.md](Architecture.md) for the prior source audit and [Protocol.md](Protocol.md) for third-party plugin development.

For an explicitly authorized remote-media integration test, the test executable also accepts `--remote-media-only`. Set `YARG_TRACK_METADATA` to actual yt-dlp metadata JSONL, `YARG_TEST_VIDEO_ID` to the selected ID, and `YARG_YTDLP` to the downloader executable, alongside the model/plugin/Node variables above. This tests acquisition through Core loading independently of Music catalog indexing. `--remote-only` additionally requires that exact ID to appear in live search; choose its query with `YARG_TEST_QUERY`. A film trailer missing from the Music catalog is reported as such, never replaced with a different result.

## GitHub-built test AppImage

See [AppImage.md](AppImage.md) for the GitHub-hosted Unity build, activation requirements, packaged dependencies and downloadable artifact. No Unity build runs on the test computer.
