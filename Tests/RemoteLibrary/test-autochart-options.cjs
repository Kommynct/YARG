// SPDX-License-Identifier: MIT
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { resolveGeneration, importedTiming } = require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');

const v1 = { capabilities: { descriptorKnobs: true } };
const v2 = { capabilities: { descriptorKnobs: ['speed', 'chords', 'hopos', 'taps', 'movement'], structureMarkers: ['solos', 'sections'] } };
const advanced = () => ({
  Temperature: 1, TopP: 0.98, GuidanceScale: 3, TimingSmoothing: false,
  Solos: true, ForceSolo: false, Knobs: { speed: 6, hopos: 2 }
});

test('absent advanced controls retain the original adapter values', () => {
  assert.deepEqual(resolveGeneration({ Seed: 12345 }, v2, 'expert'), {
    difficulty: 'expert', seed: 12345, timingDetector: 'beat_this_custom_timing',
    detector: 'beat_this_custom_timing', timingRaw: true, bpmTolerance: 0,
    temperature: 0.9, topP: 0.95, guidanceScale: 2.5, stripSustains: false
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
  assert.deepEqual(synced, { ...settings, timingDetector: 'source_chart_sync', detector: 'source_chart', timingSmoothing: { enabled: false } });
});
