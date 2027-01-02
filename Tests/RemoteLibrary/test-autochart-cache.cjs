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
    assert.ok((await readCachedChart(root, 'exact', 'expert')).parts.has('ExpertSingle'));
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

test('Auto retries a persisted WebGPU timing failure once in a fresh CPU process', async t => {
  const { runIsolated } = require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');
  const outputDir = await fs.mkdtemp(path.join(os.tmpdir(), 'yarg-retry-'));
  t.after(() => fs.rm(outputDir, { recursive: true, force: true }));
  const jobPath = path.join(outputDir, 'job.json');
  const resultPath = path.join(outputDir, 'result.json');
  const job = { jobId: 'test-medium', outputDir, hardwareMode: 'auto', generation: { resolved: { seed: 42 } } };
  await fs.writeFile(jobPath, JSON.stringify(job));
  const attempts = [];
  let notifications = 0;
  const result = await runIsolated(job, jobPath, async () => {
    const current = JSON.parse(await fs.readFile(jobPath, 'utf8'));
    attempts.push(current.hardwareMode);
    if (attempts.length === 1) {
      await fs.writeFile(resultPath, JSON.stringify({ jobId: job.jobId, status: 'failed', failedStage: 'timing',
        error: 'WebGPU validation failed. [Invalid Buffer (unlabeled)] is invalid' }));
      throw Error('Process failed (1)');
    }
    await assert.rejects(fs.stat(resultPath), { code: 'ENOENT' });
    assert.equal(current.requestedHardwareMode, 'auto');
    assert.equal(current.generation.resolved.seed, 42);
    await fs.writeFile(resultPath, JSON.stringify({ jobId: job.jobId, status: 'completed' }));
  }, () => notifications++);
  assert.deepEqual(attempts, ['auto', 'cpu']);
  assert.equal(notifications, 1);
  assert.equal(result.status, 'completed');
});

test('CPU retries are bounded and respect explicit devices and unrelated errors', async t => {
  const { runIsolated } = require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');
  const outputDir = await fs.mkdtemp(path.join(os.tmpdir(), 'yarg-devices-'));
  t.after(() => fs.rm(outputDir, { recursive: true, force: true }));
  const jobPath = path.join(outputDir, 'job.json');
  for (const [hardwareMode, jobId, error, expected] of [
    ['auto', 'test', 'WebGPU validation failed', 2],
    ['cpu', 'test', 'WebGPU validation failed', 1],
    ['webgpu', 'test', 'WebGPU validation failed', 1],
    ['cuda', 'test', 'WebGPU validation failed', 1],
    ['auto', 'other', 'WebGPU validation failed', 1],
    ['auto', 'test', 'Input audio missing', 1]
  ]) {
    let attempts = 0;
    const result = await runIsolated({ jobId: 'test', hardwareMode, outputDir }, jobPath, async () => {
      if (++attempts > expected) throw Error('unexpected retry');
      await fs.writeFile(path.join(outputDir, 'result.json'), JSON.stringify({ jobId, status: 'failed', error }));
    }, () => {});
    assert.equal(attempts, expected);
    assert.equal(result.error, error);
  }
});

test('the chart checksum covers the precise beat times used on a warm run', async () => {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'yarg-grid-test-'));
  try {
    const chart = '[Song]\n{\n Resolution = 192\n}\n[SyncTrack]\n{\n 0 = B 120000\n}\n[HardSingle]\n{\n 0 = N 0 0\n}';
    await saveCachedChart(root, 'grid', chart, [0.12, 0.62]);
    assert.deepEqual((await readCachedChart(root, 'grid', 'hard')).beatTimes, [0.12, 0.62]);
    const file = path.join(root, 'grid.json');
    const data = JSON.parse(await fs.readFile(file, 'utf8'));
    data.beatTimes[0] = 0;
    await fs.writeFile(file, JSON.stringify(data));
    assert.equal(await readCachedChart(root, 'grid', 'hard'), null);
  } finally { await fs.rm(root, { recursive: true, force: true }); }
});
