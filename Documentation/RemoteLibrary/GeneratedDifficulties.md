# Generated difficulty management

The bundled Autochart 0.5.0 adapter uses the pinned engine's native Imported chart sync mode. Fretformer generates notes from audio, conditioned on the requested difficulty and supported style controls. The original chart supplies only its tempo map, time signatures, resolution and effective audio offset. No handwritten note reduction or higher-difficulty note conditioning is used.

- Library rows use distinct AI and AI+ badges/icons for fully generated and mixed charts. Difficulty selection labels generated difficulties. An AI? badge denotes unverified provenance.
- The song popup offers Manage generated difficulties. On an imported download, Regenerate chart reuses existing media and allows editing model, difficulty, seed, device and advanced controls.
- On an unpacked five-fret guitar notes.chart song, select missing lower difficulties or previously generated difficulties. Existing manual sections are not replaced. A persistent sidecar records generated difficulty settings and chart hashes. An original chart backup is kept. The scanner refreshes after a successful update.
- Local audio is taken from recognized song/stem files. The original audio and video files are not changed. A single inference slot is shared with the download queue.
- A missing or empty result, incompatible timing map, unsupported explicit timing anchors, changed source chart, cancellation or validation error cannot publish generated notes over a manual chart.
- Current local support is limited to standard UTF-8 unpacked notes.chart songs. MIDI and packed song formats, and instruments not supported by Fretformer, are not edited by this implementation.
- Update the YARG build to install adapter 0.5.0, then explicitly enable its new executable digest. Installed models and runtime are retained.

## Progress and sampling

Remote import rows show a single estimated overall percentage and a progress bar. Select an active row for a live checklist of acquisition, media preparation, charting, publication and registration; chart-only updates skip acquisition and preparation. The estimate combines independent work fractions so concurrent video encoding and chart inference cannot reset it. The weights are not an elapsed-time prediction; first-time model setup, retries and cache hits can change the time remaining. Only successful library registration reaches 100%.

New jobs with no explicit sampling override use the pinned engine's Standard preset (temperature 0.95, top-p 0.98). These values are materialized in new job/provenance settings. Existing explicit settings and old implicit queued jobs retain their original sampling behavior. The bundled 0.5.0 worker, cache scope and trust digest are unchanged.
