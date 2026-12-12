# Generated difficulty management

The bundled Autochart 0.5.0 adapter uses the pinned engine's native Imported chart sync mode. Fretformer generates notes from audio, conditioned on the requested difficulty and supported style controls. The original chart supplies only its tempo map, time signatures, resolution and effective audio offset. No handwritten note reduction or higher-difficulty note conditioning is used.

- Library rows use distinct AI and AI+ badges/icons for fully generated and mixed charts. Difficulty selection shows a compact monochrome AI icon on otherwise normal playable generated rows. An AI? badge denotes unverified provenance.
- The song popup offers Manage generated difficulties. On an imported download, Regenerate chart reuses existing media and allows editing model, difficulty, seed, device and advanced controls.
- On an unpacked five-fret guitar notes.chart song, select missing difficulties (including higher difficulties) or previously generated difficulties. Existing manual sections are not replaced. A persistent sidecar records generated difficulty settings and chart hashes. An original chart backup is kept. The scanner refreshes after a successful update.
- Local audio is taken from recognized song/stem files. The original audio and video files are not changed. A single inference slot is shared with the download queue.
- A missing or empty result, incompatible timing map, unsupported explicit timing anchors, changed source chart, cancellation or validation error cannot publish generated notes over a manual chart.
- Current local support is limited to standard UTF-8 unpacked notes.chart songs. MIDI and packed song formats, and instruments not supported by Fretformer, are not edited by this implementation.
- Update the YARG build to install adapter 0.5.0, then explicitly enable its new executable digest. Installed models and runtime are retained.

## Progress and sampling

Remote import rows show a single estimated overall percentage and a progress bar. Select an active row for a live checklist of acquisition, media preparation, charting, publication and registration; chart-only updates skip acquisition and preparation. The estimate combines independent work fractions so concurrent video encoding and chart inference cannot reset it. The weights are not an elapsed-time prediction; first-time model setup, retries and cache hits can change the time remaining. Only successful library registration reaches 100%.

New jobs with no explicit sampling override use the pinned engine's Standard preset (temperature 0.95, top-p 0.98). These values are materialized in new job/provenance settings. Existing explicit settings and old implicit queued jobs retain their original sampling behavior. The bundled 0.5.0 worker, cache scope and trust digest are unchanged.

## Inline difficulty selection

For a supported single song in quickplay or practice, the normal five-fret difficulty picker displays Expert, Hard, Medium and Easy in descending order. Missing supported difficulties are selectable generation offers, not playable choices. They use the native row and highlight, with a muted label and a small trailing plus icon next to Generate. Only verified playable generated difficulties use the AI chip; manual rows retain their original appearance. Beginner and Expert+ are not synthesized. Setlists, careers and replay sessions do not offer chart modifications.

Selecting an offer opens a short confirmation and cancellable progress dialog. Local songs use the selected compatible charting model and defaults; saved remote imports use their existing model/settings. Trust and model-license consent remain explicit. A new chart is rescanned before the active SongEntry is replaced. The newly playable row receives focus, while the previous difficulty remains selected until the player confirms the new choice normally. Cancelling or failing generation leaves the prior playable selection intact. The library's Manage generated difficulties action remains available for advanced options, multiple difficulties and regeneration.

Known upstream scanner limitation at Core revision `09d6eadf`: its fast chart track skipper can miss the section following a single-note track when the closing brace is immediately next. The inline picker requires a freshly scanned playable difficulty and verified provenance rather than treating a successful write as sufficient. The multi-note integration fixture exercises actual scanner visibility; this change does not modify the pinned Core dependency or synthesize extra notes in real charts.

Local chart publication additionally runs the real pinned song scanner against a temporary candidate with copied audio and metadata. A candidate must retain all existing instrument/subtrack availability and expose every requested difficulty before the original chart or provenance is replaced. This rejects the single-note scanner edge case transactionally without altering note content or changing the Core dependency. The candidate scan and ordinary library scans share a gate because Core maintains global scan progress. The normal library refresh still registers successful edits.

Inline offers distinguish Generate, Generating, Waiting, Retry, Resolve and Refresh. Failed requests can be explicitly discarded from the selector without visiting song management; cancelling or failing retains the prior playable selection and restores focus to the attempted row. These state transitions do not mark missing rows as AI-generated.
