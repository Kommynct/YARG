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
