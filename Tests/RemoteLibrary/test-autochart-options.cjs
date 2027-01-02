// SPDX-License-Identifier: MIT
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { resolveGeneration, importedTiming, supportedModel, requiredComponents } = require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');

const v1 = { capabilities: { descriptorKnobs: true } };
const v2 = { capabilities: { descriptorKnobs: ['speed', 'chords', 'hopos', 'taps', 'movement'], structureMarkers: ['solos', 'sections'] } };
const advanced = () => ({
  Temperature: 1, TopP: 0.98, GuidanceScale: 3, TimingSmoothing: false,
  Solos: true, ForceSolo: false, Knobs: { speed: 6, hopos: 2 }
});

test('absent advanced controls use upstream Standard defaults', () => {
  assert.deepEqual(resolveGeneration({ Seed: 12345 }, v2, 'expert'), {
    difficulty: 'expert', seed: 12345, timingDetector: 'beat_this_custom_timing',
    detector: 'beat_this_custom_timing', timingRaw: true, bpmTolerance: 0,
    temperature: 0.95, topP: 0.98, guidanceScale: 2, timingSmoothing: { enabled: true }, stripSustains: false
  });
});

test('model options are passed to the engine for every requested difficulty', () => {
  for (const difficulty of ['easy', 'medium', 'hard', 'expert']) {
    const controls = { ...advanced(), ForceSolo: true };
    const resolved = resolveGeneration({ Seed: 7, Autochart: controls }, v2, difficulty);
    assert.equal(resolved.difficulty, difficulty);
    assert.equal(resolved.seed, 7);
    assert.equal(resolved.temperature, 1);
    assert.equal(resolved.topP, 0.98);
    assert.equal(resolved.guidanceScale, 3);
    assert.deepEqual(resolved.knobs, { speed: 6, hopos: 2 });
    assert.deepEqual(resolved.timingSmoothing, { enabled: false });
    assert.equal(resolved.solos, true);
    assert.equal(resolved.forceSolo, true);
    assert.equal(resolved.stripSustains, false);
  }
});

test('unsupported controls and out-of-range values fail before inference', () => {
  for (const controls of [
    { ...advanced(), Temperature: NaN },
    { ...advanced(), TopP: 0 },
    { ...advanced(), GuidanceScale: 9 },
    { ...advanced(), Knobs: { speed: 7 } },
    { ...advanced(), Knobs: { hopos: 2.5 } },
    { ...advanced(), Knobs: { repetition: 2 } },
    { ...advanced(), Solos: false, ForceSolo: true }
  ]) assert.throws(() => resolveGeneration({ Seed: 7, Autochart: controls }, v2, 'expert'));
  assert.throws(() => resolveGeneration({ Seed: 2147483647 }, v2, 'expert'));
  assert.throws(() => resolveGeneration({ Seed: 7, Autochart: advanced() }, v1, 'expert'));
  assert.doesNotThrow(() => resolveGeneration({ Seed: 7, Autochart: { ...advanced(), Knobs: { technique: 3 } } }, v1, 'expert'));
});

test('imported chart sync uses pinned native timing mode without altering sampling', () => {
  const settings = resolveGeneration({ Seed: 17, Autochart: advanced() }, v2, 'hard');
  assert.equal(importedTiming(settings, null), settings);
  const synced = importedTiming(settings, { sha256: 'fixture' });
  assert.deepEqual(synced, { ...settings, timingDetector: 'source_chart_sync', detector: 'source_chart', timingRaw: false, timingSmoothing: { enabled: false } });
});

test('Fretformer 3 supports whole chart generation despite inpaint capability', () => {
  const generator = { id: 'autochart.fretformer.v3-guitar-onnx', capabilities: {
    ...v2.capabilities, inpaint: true, mdTiming: true, npsKnob: true
  } };
  assert.equal(supportedModel(generator), true);
  assert.equal(supportedModel({ id: 'autochart.fretformer.v1-onnx' }), false);
  assert.equal(supportedModel({ id: 'autochart.fretformer.v2-onnx' }), false);
  assert.equal(supportedModel({ id: 'autochart.fretformer.v2-inpaint-onnx' }), false);
  assert.deepEqual(require('../../Assets/StreamingAssets/ChartPlugins/Autochart/plugin.json').Models.map(model => model.Id), [generator.id]);
  assert.equal(supportedModel({ id: 'autochart.fretformer.v3-drums-onnx' }), false);
  const controls = { ...advanced(), GuidanceScale: null, Knobs: {}, Nps: 6 };
  let resolved = resolveGeneration({ Seed: 7, Autochart: controls }, generator, 'expert');
  assert.equal(resolved.timingDetector, 'md_beat_this');
  assert.equal(resolved.guidanceScale, 1.5);
  assert.equal(resolved.nps, 6);
  controls.Knobs.speed = 4;
  assert.equal(resolveGeneration({ Seed: 7, Autochart: controls }, generator, 'expert').guidanceScale, 2);
  controls.GuidanceScale = 3;
  assert.equal(resolveGeneration({ Seed: 7, Autochart: controls }, generator, 'expert').guidanceScale, 3);
  assert.throws(() => resolveGeneration({ Seed: 7, Autochart: controls }, v2, 'expert'));
  assert.equal(resolveGeneration({ Seed: 7 }, generator, 'expert').nps, null);
});

test('all required auxiliary model components are included', () => {
  const shared = { id: 'mel' }, timing = { id: 'timing', requires: ['mel'] };
  const chart = { id: 'chart', requires: ['mel', 'timing'] };
  assert.deepEqual(requiredComponents({ components: [shared, timing, chart] }, chart), [chart, shared, timing]);
  assert.throws(() => requiredComponents({ components: [chart] }, chart));
});

test('obsolete models reject install and generation before runtime setup', () => {
  const { spawnSync } = require('node:child_process');
  const worker = require.resolve('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');
  for (const method of ['installModel', 'updateModel', 'generate']) {
    for (const version of [1, 2]) {
      const result = spawnSync(process.execPath, [worker], {
        input: JSON.stringify({ protocolVersion: 1, id: 'obsolete', method,
          params: { modelId: 'autochart.fretformer.v' + version + '-onnx', licenseAccepted: true } }),
        encoding: 'utf8', timeout: 5000
      });
      assert.equal(result.status, 0);
      const response = JSON.parse(result.stdout);
      assert.equal(response.type, 'error');
      assert.equal(response.message, 'Unsupported model.');
    }
  }
});

const { applyDifficultyProfile } = require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');
const chartParts = new Map([['Song', '\n  Resolution = 192\n'], ['SyncTrack', '\n  0 = B 120000\n  768 = B 240000\n']]);

test('Auto preserves the native conditioning, timing preference and untouched Expert track', () => {
  const f3 = { id: 'autochart.fretformer.v3-guitar-onnx',
    capabilities: { ...v2.capabilities, npsKnob: true, mdTiming: true } };
  const controls = { ...advanced(), AutoByDifficulty: true, Nps: 7 };
  for (const difficulty of ['easy', 'medium', 'hard', 'expert']) {
    const resolved = resolveGeneration({ Seed: 10, Autochart: controls }, f3, difficulty);
    assert.equal(resolved.difficulty, difficulty);
    assert.equal(resolved.seed, 10);
    assert.equal(resolved.temperature, 0.95);
    assert.equal(resolved.topP, 0.98);
    assert.equal(resolved.nps, null);
    assert.deepEqual(resolved.knobs, {});
    assert.equal(resolved.timingSmoothing.enabled, false);
  }
  const original = '\n  0 = N 7 0\n  96 = N 3 0\n  96 = N 6 0\n  192 = N 4 20\n';
  assert.equal(applyDifficultyProfile(original, 'expert', chartParts), original);
  assert.throws(() => resolveGeneration({ Seed: 10, Autochart: controls }, v2, 'hard'));
  assert.throws(() => resolveGeneration({ Seed: 10, Autochart: { ...controls, AutoByDifficulty: 1 } }, f3, 'hard'));
  const manual = resolveGeneration({ Seed: 10, Autochart: { ...controls, AutoByDifficulty: false } }, f3, 'hard');
  assert.equal(manual.temperature, controls.Temperature);
  assert.deepEqual(manual.knobs, controls.Knobs);
  assert.equal(manual.nps, 7);
});

test('Easy keeps attacks on the model grid and protects endpoints, holds and star power', () => {
  const body = '\n  0 = N 7 0\n  192 = N 1 0\n  192 = N 4 48\n  192 = N 6 0\n  240 = N 3 0\n  288 = S 2 24\n  288 = N 0 0\n  336 = N 2 0\n  336 = N 5 0\n  384 = N 1 0\n';
  assert.equal(applyDifficultyProfile(body, 'easy', chartParts),
    '\n  0 = N 0 0\n  192 = N 2 48\n  288 = S 2 24\n  288 = N 0 0\n  384 = N 1 0\n');
});

test('Medium distinguishes isolated pairs from fast runs across a tempo change', () => {
  const body = '\n  0 = N 4 0\n  96 = N 1 0\n  768 = N 0 0\n  816 = N 3 0\n  864 = N 2 0\n  912 = N 2 0\n  960 = N 4 0\n';
  assert.equal(applyDifficultyProfile(body, 'medium', chartParts),
    '\n  0 = N 3 0\n  96 = N 1 0\n  768 = N 0 0\n  960 = N 3 0\n');
});

test('Medium and Hard accent different repetitions while preserving each attack', () => {
  const ticks = [0, 96, 192, 288, 384];
  const body = ticks.map(t => '  ' + t + ' = N 1 0\n  ' + t + ' = N 3 0\n').join('');
  for (const [difficulty, chordTicks] of [['easy', []], ['medium', [0, 384]], ['hard', [0, 192, 384]]]) {
    const output = applyDifficultyProfile(body, difficulty, chartParts);
    const lines = [...output.matchAll(/(\d+) = N (\d+) /g)];
    const kept = lines.map(m => Number(m[1]));
    if (difficulty !== 'easy') assert.deepEqual([...new Set(kept)], ticks);
    assert.deepEqual(kept.filter((t, i) => kept.indexOf(t) !== i), chordTicks);
  }
});

test('Auto leaves open Hard notes intact and limits stretch and chord size', () => {
  const body = '\n  0 = N 7 0\n  192 = N 0 0\n  192 = N 1 0\n  192 = N 4 120\n  192 = N 5 0\n';
  assert.equal(applyDifficultyProfile(body, 'hard', chartParts),
    '\n  0 = N 7 0\n  192 = N 1 0\n  192 = N 4 120\n');
});

test('Auto releases conflicting holds and retains unrelated Hard extensions', () => {
  const body = '\n  0 = N 1 600\n  192 = N 2 0\n  384 = N 1 0\n';
  for (const level of ['easy', 'medium'])
    assert.equal(applyDifficultyProfile(body, level, chartParts), body.replace('600', '168'));
  assert.equal(applyDifficultyProfile(body, 'hard', chartParts), body.replace('600', '360'));
  assert.equal(applyDifficultyProfile(body, 'expert', chartParts), body);
  const taps = '\n  0 = N 2 0\n  0 = N 3 0\n  0 = N 4 0\n  0 = N 6 0\n';
  assert.equal(applyDifficultyProfile(taps, 'hard', chartParts), taps.replace('  0 = N 2 0\n', ''));
});

test('Hard keeps both attacks as chords in an isolated pair', () => {
  const pair = '\n  0 = N 1 0\n  0 = N 2 0\n  96 = N 1 0\n  96 = N 2 0\n';
  assert.equal(applyDifficultyProfile(pair, 'hard', chartParts), pair);
});

const { alignGeneratedGrid } = require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');
function generatedGrid() {
  return new Map([['Song', '\n  Offset = 0\n  Resolution = 192\n'],
    ['SyncTrack', '\n  0 = TS 4\n  0 = B 124000\n'], ['ExpertSingle', '\n  0 = N 0 0\n']]);
}

test('a late first beat is an audio offset and leaves the first interval and note ticks intact', () => {
  const parts = generatedGrid();
  alignGeneratedGrid(parts, [10.1, 10.6, 11.1, 11.35, 11.6]);
  assert.match(parts.get('Song'), /Offset = 10\.1\n/);
  assert.equal(parts.get('SyncTrack'), '\n  0 = TS 4\n  0 = B 120000\n  384 = B 240000\n');
  assert.equal(parts.get('ExpertSingle'), generatedGrid().get('ExpertSingle'));
});

test('beat export controls cumulative error over thousands of slow and fast beats', () => {
  const parts = generatedGrid();
  const beats = [1.001];
  for (let i = 0; i < 4096; i++)
    beats.push(beats[i] + (i % 7 === 0 ? 0.260309 : 0.953743));
  alignGeneratedGrid(parts, beats);
  const tempo = new Map([...parts.get('SyncTrack').matchAll(/(\d+) = B (\d+)/g)].map(m => [+m[1], +m[2]]));
  let time = Math.trunc(Number(parts.get('Song').match(/Offset = ([^\n]+)/)[1]) * 1000) / 1000;
  assert.equal(time, 1.001);
  let bpm;
  for (let i = 0; i < beats.length - 1; i++) {
    bpm = tempo.get(i * 192) ?? bpm;
    time += 60000 / bpm;
    assert.ok(Math.abs(time - beats[i + 1]) <= 0.000026);
  }
});

test('malformed grids and existing offsets cannot be silently retimed', () => {
  for (const bad of [[0], [0, NaN], [-1, 0], [0, 0.5, 0.5], [0.1, 0.05]])
    assert.throws(() => alignGeneratedGrid(generatedGrid(), bad));
  const parts = generatedGrid();
  parts.set('Song', parts.get('Song').replace('Offset = 0', 'Offset = 0.125'));
  assert.throws(() => alignGeneratedGrid(parts, [0, 0.5]));
  assert.throws(() => resolveGeneration({ Seed: 1, Autochart: { ...advanced(), PreciseTiming: 1 } }, v2, 'easy'));
});

const { readGuitarTrack, easeChordRuns, phraseGaps, inspectGap, acceptFill, phraseAudio, reviewPhrases } =
  require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');

const phraseParts = (body, offset = 0) => new Map([
  ['Song', '\n  Resolution = 192\n  Offset = ' + offset + '\n'],
  ['SyncTrack', '\n  0 = B 120000\n'],
  ['HardSingle', body]
]);
const rest = '\n  0 = N 1 0\n  960 = S 2 192\n  2304 = N 2 0\n';
const passage = Array.from({ length: 11 }, (_, i) => '  ' + (i + 1) * 192 + ' = N 1 0').join('\n');
const active = Array(13).fill(1);

function evidence(stem = 'guitar') {
  const energy = new Float64Array(310).fill(1);
  const rises = new Float64Array(310);
  for (let i = 0; i <= 12; i++) rises[Math.round(i / 2 * 22050 / 512)] = 1;
  return { mix: energy, meanMix: 1, attack: rises, leads: new Map([[stem, { energy, rises, mean: 1 }]]) };
}

test('repeated chords relax between accents without losing pickups, tap flags, holds or star power', () => {
  const lines = [];
  for (let i = 0; i < 13; i++) {
    const add = event => lines.push('  ' + i * 96 + ' = ' + event);
    if (i === 3) add('S 2 96');
    add('N 1 ' + (i === 5 ? 48 : 0));
    add('N 3 ' + (i === 5 ? 48 : 0));
    if (i === 1) add('N 6 0');
    if (i === 7) add('N 5 0');
  }
  const original = lines.join('\n');
  const parts = phraseParts(original);
  const t = readGuitarTrack(original, parts);
  assert.equal(easeChordRuns(t, 'expert'), 3);
  const after = readGuitarTrack(t.body, parts);
  assert.deepEqual(after.notes.map(n => n.tick), t.notes.map(n => n.tick));
  assert.deepEqual(after.notes.map(n => n.gems.length), [2, 1, 2, 2, 2, 2, 2, 2, 2, 1, 2, 1, 2]);
  assert.match(t.body, /96 = N 6 0/);
  assert.match(t.body, /672 = N 5 0/);
  assert.equal(easeChordRuns(readGuitarTrack(lines.slice(0, 4).join('\n'), parts), 'hard'), 0);
});

test('a lighter repeated Medium sustain keeps its full length', () => {
  const body = [0, 96, 192].map(t => t + ' = N 0 48\n' + t + ' = N 2 48').join('\n');
  const track = readGuitarTrack(body, phraseParts(body));
  assert.equal(easeChordRuns(track, 'medium'), 1);
  const notes = readGuitarTrack(track.body, phraseParts(body)).notes;
  assert.deepEqual(notes.map(n => n.gems.length), [2, 1, 2]);
  assert.ok(notes.every(n => n.gems.every(g => g.length === 48)));
});

function scanGap(body = rest, saved = { expert: active }) {
  return phraseGaps(new Map([['hard', readGuitarTrack(body, phraseParts(body))]]), saved);
}
test('phrase checks ignore shared rests, sustained notes and isolated bursts', () => {
  assert.equal(scanGap().length, 1);
  assert.equal(scanGap(rest, { expert: [1, 0, 0, 10] }).length, 0);
  assert.equal(scanGap(rest, { medium: [1, 0, 0] }).length, 0);
  assert.equal(scanGap(rest.replace('N 1 0', 'N 1 1800')).length, 0);
  const saved = new Map([['hard', readGuitarTrack(rest, phraseParts(rest))],
    ['expert', readGuitarTrack(passage, phraseParts(passage))]]);
  assert.equal(phraseGaps(saved).length, 1);
});

test('a lead handoff needs two supporting levels and audible melodic activity', () => {
  const gap = scanGap()[0];
  assert.ok(inspectGap(gap, evidence()));
  assert.equal(inspectGap(gap, evidence('piano')), null);
  const shared = scanGap(rest, { expert: active, easy: active })[0];
  assert.equal(inspectGap(shared, evidence('piano')).stem, 'piano');
  assert.equal(inspectGap(shared, evidence('drums')), null);
  const silent = evidence();
  silent.leads.get('guitar').energy = new Float64Array(310);
  assert.equal(inspectGap(shared, silent), null);
  const single = scanGap(rest.replace('960 = S 2 192', '192 = N 1 0'), {})[0];
  assert.ok(inspectGap(single, evidence()));
  const weak = evidence();
  weak.leads.get('guitar').rises = new Float64Array(310);
  assert.equal(inspectGap(single, weak), null);
});

test('only a well-aligned, bounded refill can be spliced into the original grid', () => {
  const audio = evidence(), gap = inspectGap(scanGap()[0], audio);
  const original = phraseParts(rest);
  const accept = candidate => acceptFill(original, candidate, gap, audio);
  assert.equal(accept(phraseParts('')), null);
  assert.equal(accept(phraseParts(passage, 0.01)), null);
  assert.equal(accept(phraseParts(passage).set('SyncTrack', '0 = B 119000')), null);
  assert.equal(accept(phraseParts(passage.replace('192 = N 1 0', '192 = N 1 2200'))), null);
  const good = accept(phraseParts('0 = N 4 80\n' + passage + '\n2304 = N 4 0'));
  assert.equal(good.added, 11);
  assert.doesNotMatch(good.body, /N 4/);
  assert.match(good.body, /960 = S 2 192/);
  assert.ok(good.body.startsWith('\n  0 = N 1 0') && good.body.endsWith('2304 = N 2 0\n'));
  audio.attack = new Float64Array(310);
  assert.equal(accept(phraseParts(passage)), null);
  assert.equal(original.get('HardSingle'), rest);
});

test('mel evidence reader rejects malformed data and unexpected frame counts', () => {
  assert.throws(() => phraseAudio(Buffer.of(1, 2)));
  const header = Buffer.from(JSON.stringify({ format: 'autochart-mel-tables', version: 1,
    recipe: 'transcriber-mel-80+mel-stems-test', channels: ['guitar'], shapes: [[80, 100]] }));
  const bytes = Buffer.alloc(4 + header.length + header.length % 2 + 2 * 80 * 100);
  bytes.writeUInt32LE(header.length);
  header.copy(bytes, 4);
  const gzip = require('node:zlib').gzipSync;
  assert.equal(phraseAudio(gzip(bytes)).mix.length, 100);
  assert.throws(() => phraseAudio(gzip(bytes.subarray(0, -2))));
});

test('review limits retries, caches accepted and rejected decisions and isolates peer changes', async t => {
  const fs = require('node:fs/promises');
  const dir = await fs.mkdtemp(require('node:path').join(require('node:os').tmpdir(), 'review-'));
  t.after(() => fs.rm(dir, { recursive: true, force: true }));
  let loads = 0, tries = 0;
  const run = async (saved, candidate, scope = 'scope') => {
    const parts = phraseParts(rest);
    await reviewPhrases(parts, ['hard'], saved, { hard: {} }, dir, scope,
      async () => { loads++; return evidence(); },
      async () => { tries++; return phraseParts(candidate); }, () => {});
    return parts.get('HardSingle');
  };
  assert.equal(await run({ expert: [1] }, passage), rest);
  assert.equal(loads, 0);
  const saved = { expert: active };
  const first = await run(saved, passage);
  assert.notEqual(first, rest);
  assert.equal(await run(saved, ''), first);
  const changed = { medium: active };
  assert.equal(await run(changed, ''), rest);
  assert.equal(await run(changed, passage), rest);
  assert.deepEqual([loads, tries], [2, 2]);
  assert.notEqual(await run(changed, passage, 'new'), rest);
  assert.equal(tries, 3);
});
