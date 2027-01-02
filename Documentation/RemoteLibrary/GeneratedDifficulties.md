# Generated difficulty management

Fretformer 3 generates each requested five-fret guitar track from audio at its own difficulty. When adding a difficulty to an existing chart, the bundled Autochart adapter uses Imported chart sync. The model receives a snapshot with resolution, time signatures, tempo map and effective audio offset. Original notes stay out of the model input. YARG verifies timing and rejects a changed source before publishing an expansion. Regenerating an entire remote chart is a separate action and can replace the old timing.

## Auto by difficulty

Open **Autochart generation options → Chart style**. Auto starts with Standard sampling (temperature 0.95, top-p 0.98), automatic speed, chords, HOPOs, taps and movement, and no fixed notes-per-second target. The same seed and timing settings apply to each requested track. The adapter applies these constraints after inference, including on a cache hit.

| Level | Fretting | Rhythm |
|---|---|---|
| Easy | Single notes on green through yellow, no tap or forced HOPO flags | Thin runs faster than 260 ms between attacks |
| Medium | Green through blue, up to two notes within a two-fret span | Thin runs faster than 140 ms and lighten repeated chords between accents |
| Hard | All five frets, open notes and up to two notes within a three-fret span | Preserve attacks and lighten fast offbeat chord repetitions |
| Expert | Native model shapes before optional phrase checks | Full rhythm |

Spacing targets allow isolated pickups. First and last attacks, held attacks and entrances to star power phrases take priority. Overlapping holds release before the next attack on Easy and Medium. Hard only shortens a hold if that fret is needed again. Difficulty filtering never adds a timestamp. Phrase checks can accept a new model passage in a long rest as described below. These guidelines do not guarantee increasing note counts on every song. Switch to **Manual settings** to keep native shapes and adjust the controls directly. Auto remembers manual values and ignores them until you switch back. Solo markers and timing smoothing are shared, with smoothing disabled under imported sync. Fretformer 3 ignores the force-solo option, so its menu omits it.

## Phrase checks

Under **Advanced Autochart options → Chart style → Auto by difficulty**, **Phrase checks** defaults to on in adapter 0.11.0. Turn it off to keep the original Auto profiles with no additional chord changes or section retries. Manual settings always bypass these checks. Existing charts stay intact when changing this setting or adding another part.

* **Repeated chords.** Keep chord changes and accents. In a sustained run, selected weaker repeats become single attacks on the lead fret. Expert requires eight consecutive identical chords and keeps every full beat. Hard can ease repeated pairs inside longer strings of chords. Medium can reduce a short offbeat held pair with matching releases to one held note of the same length. Tap flags, forced HOPOs, star power entrances and timestamps are protected.
* **Coverage.** The worker compares internal gaps after sustains with activity on other levels. On expansion the host sends counts per beat separately from the timing snapshot. No saved note data goes to Fretformer. Shared rests, isolated bursts and long holds do not qualify. Only gaps of at least four seconds with 4–48 interior beats are considered.
* **Lead instrument.** Use the existing separated audio features to check for a continuing guitar part. Piano or other melodic material needs support from at least two other levels. The latter also needs local continuity. Without another level, a longer gap needs strong, sustained guitar evidence and matching nearby attacks. Estimated stems can be imperfect.
* **One optional retry per song.** The highest-ranked qualifying gap gets one Fretformer inpainting attempt on the same tempo map, using the generated take as context and the next deterministic seed. The adapter extracts only attacks within that interval. It checks spacing, density, boundaries, agreement with the lead and mix, and peer activity before merging. If evidence is weak, the retry fails, or validation rejects it, the original passage stays in place. An accepted or rejected evaluation is cached for identical inputs.

This check targets missing phrases. It cannot identify every wrong instrument or tell whether every rest was intentional. It never shifts playback calibration.

## Beat timing

Under **Advanced Autochart options → Beat timing**, choose one grid for the whole song. Chart style and timing are independent. New settings on adapter 0.10.0 default to Precise. A saved Standard or Raw choice stays in effect until you change it or reset Autochart options.

| Mode | Behavior |
|---|---|
| Precise | Smooth the detected beats, then export the beat times with millisecond offset and thousandth-BPM precision. |
| Standard | Use the same smoothed predictions with Autochart's original rounded tempo map. |
| Raw detections | Skip smoothing. The first detected beat can be well after audio starts, so preserve that time as the chart offset. Irregular detections can make tempo changes more abrupt. |
| Saved chart (locked) | Adding parts to a saved chart keeps its grid and offset. Changes to the timing default only affect new timing, including full regeneration. |

The adapter stores verified beat times alongside the raw inference. Changing between Precise and Standard can reuse the exact same notes under identical generation settings. Switching to Raw changes the model's timing input and may change the notes. Playback calibration and per-song offsets remain separate. Existing charts and scores are never rewritten by a settings change.

## Managing tracks

- Library rows use distinct AI and AI+ badges/icons for fully generated and mixed charts. Difficulty selection shows an inline `[AI]` label on otherwise normal playable generated rows. An `[AI?]` label denotes unverified provenance.
- The song popup offers Manage generated difficulties. On an imported download, Regenerate chart reuses existing media and allows editing model, difficulty, seed, device and advanced controls.
- On an unpacked five-fret guitar notes.chart song, select missing difficulties (including higher difficulties) or previously generated difficulties. Existing manual sections are not replaced. A persistent sidecar records generated difficulty settings and chart hashes. An original chart backup is kept. The scanner refreshes after a successful update.
- Local audio is taken from recognized song/stem files. The original audio and video files are not changed. A single inference slot is shared with the download queue.
- A missing or empty result, incompatible timing map, unsupported explicit timing anchors, changed source chart, cancellation or validation error cannot publish generated notes over a manual chart.
- Current local support is limited to standard UTF-8 unpacked notes.chart songs. MIDI and packed song formats, and instruments not supported by Fretformer, are not edited by this implementation.
- Update the YARG build to install adapter 0.11.0, then explicitly enable its new executable digest. Installed models and runtime are retained.

## Progress and sampling

Remote import rows show a single estimated overall percentage and a progress bar. Select an active row for a live checklist of acquisition, media preparation, charting, publication and registration; chart-only updates skip acquisition and preparation. The estimate combines independent work fractions so concurrent video encoding and chart inference cannot reset it. The weights are not an elapsed-time prediction; first-time model setup, retries and cache hits can change the time remaining. Only successful library registration reaches 100%.

New jobs use Auto when supported and no options were saved. Manual sampling overrides and queued generation settings are retained. When expanding a pre-0.9 Standard Expert-only Autochart import, YARG uses the current Auto preference for newly added levels if the model matches. Other saved imports retain their own settings.

## Inline difficulty selection

For a supported single song in quickplay or practice, the normal five-fret difficulty picker displays Expert, Hard, Medium and Easy in descending order. Missing supported difficulties are selectable generation offers, not playable choices. They use the native row and highlight, with a muted label and a `+ Generate` action. Only verified playable generated difficulties use the `[AI]` label; manual rows retain their original appearance. Beginner and Expert+ are not synthesized. Setlists, careers and replay sessions do not offer chart modifications.

Selecting an offer opens a short confirmation and cancellable progress dialog. Local songs use the selected compatible charting model and defaults; saved remote imports use their existing model/settings. Trust and model-license consent remain explicit. A new chart is rescanned before the active SongEntry is replaced. The newly playable row receives focus, while the previous difficulty remains selected until the player confirms the new choice normally. Cancelling or failing generation leaves the prior playable selection intact. The library's Manage generated difficulties action remains available for advanced options, multiple difficulties and regeneration.

Known upstream scanner limitation at Core revision `09d6eadf`: its fast chart track skipper can miss the section following a single-note track when the closing brace is immediately next. The inline picker requires a freshly scanned playable difficulty and verified provenance rather than treating a successful write as sufficient. The multi-note integration fixture exercises actual scanner visibility; this change does not modify the pinned Core dependency or synthesize extra notes in real charts.

Local chart publication additionally runs the real pinned song scanner against a temporary candidate with copied audio and metadata. A candidate must retain all existing instrument/subtrack availability and expose every requested difficulty before the original chart or provenance is replaced. This rejects the single-note scanner edge case transactionally without altering note content or changing the Core dependency. The candidate scan and ordinary library scans share a gate because Core maintains global scan progress. The normal library refresh still registers successful edits.

Inline offers distinguish Generate, Generating, Waiting, Retry, Resolve and Refresh. Failed requests can be explicitly discarded from the selector without visiting song management; cancelling or failing retains the prior playable selection and restores focus to the attempted row. These state transitions do not mark missing rows as AI-generated.
