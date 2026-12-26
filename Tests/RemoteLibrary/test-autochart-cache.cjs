// SPDX-License-Identifier: MIT
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { contained, generationDirectories, openPreprocessingCache, sealPreprocessingCache, readCachedChart, saveCachedChart } =
  require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');

test('preprocessing is reused only for the same key and verified file contents', async () => {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'yarg-cache-test-'));
  try {
    let cache = await openPreprocessingCache(root, 'a');
    assert.equal(cache.reusable, false);
    await fs.writeFile(path.join(cache.directory, 'mel.bin'), 'verified mel');
    await sealPreprocessingCache(cache);
    cache = await openPreprocessingCache(root, 'a');
    assert.equal(cache.reusable, true);
    await fs.writeFile(path.join(cache.directory, 'mel.bin'), 'corrupted');
    cache = await openPreprocessingCache(root, 'a');
    assert.equal(cache.reusable, false);
    assert.deepEqual(await fs.readdir(cache.directory), []);
    await fs.writeFile(path.join(cache.directory, 'mel.bin'), 'verified mel');
    await sealPreprocessingCache(cache);
    cache = await openPreprocessingCache(root, 'b');
    assert.equal(cache.reusable, false);
  } finally { await fs.rm(root, { recursive: true, force: true }); }
});

test('completed difficulty cache rejects changed content and missing sections', async () => {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'yarg-chart-test-'));
  try {
    const chart = '[Song]\n{\n Resolution = 192\n}\n[SyncTrack]\n{\n 0 = B 120000\n}\n[ExpertSingle]\n{\n 192 = N 0 0\n}';
    await saveCachedChart(root, 'exact', chart);
    assert.ok((await readCachedChart(root, 'exact', 'expert')).has('ExpertSingle'));
    assert.equal(await readCachedChart(root, 'exact', 'hard'), null);
    const file = path.join(root, 'exact.json');
    const data = JSON.parse(await fs.readFile(file, 'utf8'));
    data.chart = data.chart.replace('N 0 0', 'N 1 0');
    await fs.writeFile(file, JSON.stringify(data));
    assert.equal(await readCachedChart(root, 'exact', 'expert'), null);
  } finally { await fs.rm(root, { recursive: true, force: true }); }
});

test(async function symlinkedHome(t) {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'yarg-home-'));
  t.after(() => fs.rm(root, { recursive: true, force: true }));
  const home = path.join(root, 'home');
  const real = path.join(root, 'var', 'home');
  await fs.mkdir(real, { recursive: true });
  await fs.symlink(real, home, 'junction');
  const output = path.join(home, 'package');
  const cache = path.join(home, 'cache');
  const { workspace, cacheRoot } = await generationDirectories(output, cache);
  assert.equal(workspace, await fs.realpath(path.join(output, 'engine-work')));
  assert.equal(cacheRoot, await fs.realpath(cache));
  const preprocessing = await openPreprocessingCache(cacheRoot, 'key');
  assert.equal(preprocessing.directory, await fs.realpath(preprocessing.directory));
  assert.deepEqual(await generationDirectories(output), { workspace, cacheRoot: workspace });

  const link = path.join(home, 'link');
  await fs.symlink(real, link, 'junction');
  await assert.rejects(generationDirectories(output, link), /Unsafe inference cache/);
  await fs.symlink(real, path.join(workspace, 'expert'), 'junction');
  assert.throws(() => contained(workspace, 'expert'), /Symbolic link refused/);
  const other = path.join(home, 'other');
  await fs.mkdir(other);
  await fs.symlink(real, path.join(other, 'engine-work'), 'junction');
  await assert.rejects(generationDirectories(other, cache), /Symbolic link refused/);
});
