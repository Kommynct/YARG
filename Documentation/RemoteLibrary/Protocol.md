# Chart worker protocol v1

This API is chart-generation-specific. It does not load Unity assemblies, gameplay mods, or executable code inside the game process. A worker can be implemented in any language.

## Discovery and explicit execution trust

YARG discovers `<persistent-data>/ChartPlugins/*/plugin.json` (configurable via remote-library.json). Discovery only reads manifests. EntryPoint is a relative, existing regular file confined to that plugin directory. Absolute paths, symlinks, unsupported protocol versions, duplicate IDs, malformed versions, missing models and incomplete capabilities are rejected. Diagnostics appear in management.

Every plugin has a unique ID and independent persistent disable state. Explicitly disabled plugins cannot be re-enabled by generation dialogs, and disabling cancels active worker processes. The user must review and enable each plugin in Settings → Songs → Remote Songs and Charting. Trust records a SHA-256 over manifest bytes plus the entry-point file hash. Modifying either disables execution. This digest is local consent, not a signature, publisher certificate, or complete dependency integrity check. A trusted plugin can load its dependencies; review the whole installation, not only its manifest. The Autochart adapter separately pins the upstream commit and model catalog hashes.

A worker is an ordinary user process, NOT a privilege sandbox. It can access files and network available to the user. Never enable an untrusted plugin. Credentials for media acquisition are never included in chart requests. The worker host removes common credential environment variables but cannot prevent a trusted executable from reading other user files. Linux cancellation places workers in a setsid process group where available and terminates that group; .NET tree-kill is used where supported. Platforms lacking either mechanism need further child-process containment testing. Inference crashes cannot directly crash Unity through managed plugin callbacks, though resource exhaustion and driver bugs remain possible.

## Manifest

```json
{
  "ProtocolVersion": 1,
  "Id": "example.community.generator",
  "Version": "1.0.0",
  "EntryPoint": "worker",
  "SupportsAutomaticModelInstall": true,
  "Models": [{
    "Id": "example-model",
    "Revision": "1.0.0",
    "Label": "Example model",
    "License": "MIT",
    "Instruments": ["five-fret-guitar"],
    "Difficulties": ["easy", "medium", "hard", "expert"],
    "InputFormats": ["audio/ogg"],
    "Devices": ["auto", "cpu"],
    "Requirements": "Document disk, memory, runtime and optional GPU needs here."
  }]
}
```

ProtocolVersion is a major wire version; incompatible envelopes require a new version. Plugin Version is semantic `major.minor.patch`. Model Revision identifies the exact weights/settings contract, independently of plugin version. Change it when results or required weights change. A plugin may declare `CompatibleRevisions`, a bounded array of exact earlier `Version` and `Digest` pairs, only when the same model revision and previous option semantics remain supported. YARG recomputes the previous fingerprint, requires explicit trust of the current plugin, preserves the old package validation, and records the current fingerprint when completing a new generation or chart expansion. No consent transfers automatically. Core cache fingerprints include identity, plugin version and consent digest, model ID/revision, seed, device, instruments and difficulties. The initial native validator supports five-fret guitar/bass/rhythm and four-lane drums; other instruments require extending the standard-output validator with YARG.Core's corresponding track types. Workers may declare future capabilities, but the game must validate them before publishing a song.

A `.cjs`/`.mjs` entry runs with the configured standalone Node executable. Other entry points must be executable (a shebang script is sufficient on Linux). No shell expansion is performed. For Python, Rust, C++ or other languages, package an executable entry point. Do not require C# or Unity.

## One invocation per request

YARG launches the worker, writes one JSON line to stdin, and closes stdin. The worker reads it, emits NDJSON, and exits. This bounds lifecycle and cancellation. Maximum message size is 1 MiB. Generation times out after two hours; management operations after one hour. Nonzero process exit, timeout, malformed response, missing terminal response, mismatched IDs, unsupported response versions and data after a terminal response are failures.

```json
{"protocolVersion":1,"id":"unique-request-id","method":"generate","params":{"audioPath":"/owned/job/package/song.ogg","outputDirectory":"/owned/job/package","modelRoot":"/separate/ChartModels","modelId":"example-model","modelRevision":"1.0.0","ffmpegPath":"ffmpeg","options":{"PluginId":"example.community.generator","ModelId":"example-model","Instruments":["five-fret-guitar"],"Difficulties":["expert"],"Device":"cpu","Seed":12345},"track":{"Provider":"youtube-music","VideoId":"abcdefghijk","Title":"Song","Artist":"Artist","Album":"Album","DurationSeconds":180}}}
```

Requests use camel-case envelope/parameter keys and the named C# contract's PascalCase options/track fields, as shown. Optional model capability `AutochartOptionsVersion: 1` advertises support for `options.Autochart` with PascalCase fields `Temperature` (0.05–2), `TopP` (0.01–1), `GuidanceScale` (1–8), `TimingSmoothing` (bool), `Solos` (bool), `ForceSolo` (bool), and `Knobs` (map of declared `StyleKnobs` to integer bins 0–6; absent key means auto). Solo controls are available only when `SupportsSoloMarkers` is true. Omit the optional object to preserve legacy generation settings and fingerprints for an unchanged plugin. The built-in adapter validates values against the pinned generator capabilities before inference. Other plugins need not implement these extension fields. Optional manifest capability `SupportsEarlyAudioGeneration` indicates a worker can safely start once song.ogg is finished, concurrently with preparation of the other media. Such workers must only use the input audio and their own chart/scratch files, never read or modify video.webm or album.jpg. The host overlaps work only on sufficiently parallel systems outside gameplay at scheduling time, keeps the same global media and generation limits, and cancels both stages on failure. Publication still waits for validated media and chart. Workers must not infer a different source identity, modify the input audio, move timing, or write outside their assigned job/model directories.

Responses:

```json
{"protocolVersion":1,"id":"unique-request-id","type":"progress","stage":"separation","fraction":0.4}
{"protocolVersion":1,"id":"unique-request-id","type":"result","result":{"chartPath":"notes.chart","format":"chart","modelRevision":"1.0.0"}}
```

Or one terminal error:

```json
{"protocolVersion":1,"id":"unique-request-id","type":"error","code":"model_missing","message":"Install the selected model before generating."}
```

The bundled Autochart adapter can receive an optional positive integer `graphicsMemoryMB` on generation requests. This is a scheduling hint from Unity. It does not select a provider, alter the song fingerprint or replace the runtime probe. A missing hint is valid.

A generation progress event can include `"remainingDevice":"cpu"` once the worker guarantees CPU execution through the end of this request, including any retry or review. The host keeps that worker alive under its normal gameplay limits instead of restarting it when gameplay begins. Omit the field if any remaining stage can use the GPU. Cancellation still terminates the group.

Fractions are clamped to 0..1. The UI also reports the enclosing import stage; it does not pretend to estimate unreported inference progress. Exactly one terminal response is required. Operational error codes are plugin-defined strings; transport/protocol errors are host failures.

## Methods

- `listModels`: params `{ "modelRoot": "/models" }`; result `{ "models": [{ "id": "...", "revision": "...", "installed": true }] }`. Discovery/manifest capabilities are available without executing this method.
- `installModel`, `updateModel`: params `{ "modelRoot": "/models", "modelId": "...", "modelRevision": "1.0.0", "licenseAccepted": true }`; report progress, return installed ID/revision. Plugins must verify file hashes and licenses before publication. Installation is distinct from plugin installation. Updates mean the plugin's declared revision, not arbitrary unpinned newest weights.
- `generate`: the complete request above; return a relative `.chart` path confined to outputDirectory. The host validates requested nonempty difficulties, timing headers, audio references, size limits, paths and YARG.Core chart parsing. Core then writes its own song.ini, hashes and provenance; plugin-supplied metadata cannot redirect a song folder.
- `installRuntime`: optional. `SupportsRuntimeInstall` declares that the worker has an installable runtime. Workers with this flag or `SupportsAutomaticModelInstall` can receive `listModels` and then `installModel` during an import. Return the exact installed revision from `listModels`. `installModel` must be idempotent and may install required runtime components as well.

Cancellation closes the request's process lifetime and terminates the worker group/tree. An interrupted inference step may need to start again. The Autochart adapter also handles termination signals and stops engine children. A retried job retains partial downloads and validated checkpoints. Acquisition receipts bind the selected identity, video height, local source (if any), and acquired-file SHA-256. Preparation receipts bind source content, media algorithm version, requested height and tool identities, plus hashes of all three prepared media files. Completed generation receipts bind the job fingerprint and prepared-audio hash to the chart hash. The host verifies these before reuse and runs its chart validator again before publication; corrupted or incompatible checkpoints are rebuilt. Receipts stay in the managed job workspace, not the published song. Successful publication or explicit removal clears scratch. This is stage-level recovery, not arbitrary inference checkpointing. Workers must not leave background daemons.

## Autochart adapter

Bundled under Assets/StreamingAssets/ChartPlugins/Autochart. At remote-library startup, before discovery or import recovery, YARG installs the bundled adapter or automatically upgrades an exact known older bundled revision. Only plugin.json, worker.cjs and LICENSE are replaced; installed runtime, models, songs, settings and licenses are preserved. A replacement receipt lets the same bundled revision resume a partially completed update. Newer or modified/custom adapters are not overwritten, and failures are reported in charting settings. Review and enable the new digest explicitly; existing plugin consent is never transferred. A Git push does not update a running or previously installed game: launch the new YARG build to obtain its bundled adapter. After the user accepts the model license, YARG installs the selected weights on the first import that needs them. The model operation prepares the pinned headless runtime if it is missing. Adapter 0.4.0 advertises `SupportsInlineModelSetup`: the host supplies explicit `licenseAccepted` and serializes model updates against generation. The adapter checks runtime and model presence, verifies all pinned hashes, and repairs missing or corrupt files once only with license consent. It uses the upstream installer's `pinnedCatalogPath` option to select exactly the requested generation component, keeping every original URL, SHA-256 and license. Only Fretformer 3 guitar is bundled; legacy models require an independently installed compatible plugin with a distinct plugin ID. Standalone Node >=24, npm and git are required for runtime installation. FFmpeg/FFprobe and yt-dlp are separately installed executables. `YARG_NPM_PATH` can identify npm when it is not on PATH.

The adapter invokes the actual `engine/bin/autochart-engine.cjs generate --job ...` from pinned Autochart source. Demucs workspaces come from upstream's `resolveDemucsWorkspace`; engine progress is translated to generic events. Each requested difficulty is decoded independently against the same audio/timing cache. Multiple difficulties can reuse CPU sessions. With Auto, the first run must report CPU for the probe and every active stage before the next difficulty can share that process. Set `YARG_AUTOCHART_BATCH=0` to restore the original isolated CLI. It derives a local AGPL-licensed entry point from the exact pinned CLI, processes one difficulty at a time using upstream's session cache, checkpoints each completed difficulty, and falls back once to the original isolated CLI on failure. GPU and single-difficulty jobs retain isolated engine processes. SyncTracks must match before sections merge. No fabricated notes or alternate inference implementation is used. Adapter 0.4.0 supports optional `cacheDirectory`, a host-owned per-import inference cache separate from the published package. It scopes the preprocessing cache by prepared audio SHA-256, engine pin, model catalog and revision, Node/ORT runtime and adapter implementation. The adapter verifies all preprocessing file hashes before reuse. It records completed separation and timing stages and seals the cache again after a successful difficulty. Completed difficulty charts additionally bind seed, all generation settings, requested device and metadata and carry a content SHA-256. The host retains up to 96 remote entries within 2 GiB and 48 local entries within 1 GiB after generation (an active worker may temporarily exceed this), evicts oldest entries first, and deletes an import's cache on removal. The existing full model hash verification still runs. Completed difficulty caches are keyed by the original requested device preference, so a host-initiated temporary CPU fallback during gameplay can reuse already finished difficulties from the same import. A different user-selected device invalidates that cache.

Fretformer 2 is the built-in choice for new charting. Existing Fretformer 1 jobs retain their declared model. Inpaint and Lite are outside the menu. CPU is the portability baseline; CUDA/WebGPU remain subject to upstream runtime/driver availability. No GPU performance claim is made without a device test.

Source attribution and weights licenses are in the adapter LICENSE and separately installed upstream source. Autochart is AGPL-3.0-or-later, Fretformer weights CC-BY-NC-SA-4.0, and Demucs/Beat This MIT. The adapter is MIT; YARG remains under its upstream LGPL license. No weights or downloaded runtime binaries are committed or redistributed in this fork.
