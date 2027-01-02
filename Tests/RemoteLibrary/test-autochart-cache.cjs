// SPDX-License-Identifier: MIT
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { contained, generationDirectories, openPreprocessingCache, sealPreprocessingCache, readCachedChart, saveCachedChart,
  preprocessingCheckpoints, reusableAutoSession, autoResolvedToCpu } =
  require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');

test('only a CPU choice for the full pipeline releases the gameplay GPU guard', () => {
  const event = { type: 'stage', stage: 'demucs', requestedDevice: 'cpu' };
  assert.ok(autoResolvedToCpu(event));
  assert.ok(autoResolvedToCpu({ ...event, cacheHit: true }, ' CPU '));
  assert.equal(autoResolvedToCpu(event, 'webgpu'), false);
  assert.equal(autoResolvedToCpu(event, 'CUDA'), false);
  assert.equal(autoResolvedToCpu({ ...event, requestedDevice: 'webgpu', device: 'cpu' }), false);
  assert.equal(autoResolvedToCpu({ ...event, stage: 'timing' }), false);
});

test('only confirmed CPU-only Auto runs can keep sessions for another difficulty', () => {
  const devices = { demucs: 'cpu', timing: 'cpu', transcriber: 'cpu' };
  const cpu = { autoResolvedDevice: 'cpu', executionProvider: 'cpu', devices };
  assert.ok(reusableAutoSession(cpu));
  assert.ok(reusableAutoSession({ ...cpu, devices: { demucs: null, timing: null, transcriber: 'cpu' } }));
  for (const changed of [{ autoResolvedDevice: 'webgpu' }, { executionProvider: 'cuda' },
    { devices: undefined }, { devices: { ...devices, timing: 'webgpu' } }, { autoResolvedDevice: null }])
    assert.equal(reusableAutoSession({ ...cpu, ...changed }), false);
  assert.equal(reusableAutoSession(null), false);
});

test('pause after each completed preprocessing stage preserves verified progress only', async t => {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'yarg-stage-test-'));
  t.after(() => fs.rm(root, { recursive: true, force: true }));
  const cache = await openPreprocessingCache(root, 'job');
  const checkpoints = preprocessingCheckpoints(cache);
  const file = name => path.join(cache.directory, name);
  await fs.writeFile(file('mel-tables.bin'), 'features');
  checkpoints.observe({ type: 'stage', stage: 'demucs', status: 'running' });
  checkpoints.observe({ type: 'stage', stage: 'timing', status: 'failed' });
  await checkpoints.drain();
  await assert.rejects(fs.stat(cache.receipt), { code: 'ENOENT' });
  checkpoints.observe({ type: 'stage', stage: 'demucs', status: 'completed' });
  await checkpoints.drain();
  assert.ok((await openPreprocessingCache(root, 'job')).reusable);
  await fs.writeFile(file('beats.json'), 'grid');
  checkpoints.observe({ type: 'stage', stage: 'timing', status: 'completed' });
  await checkpoints.drain();
  assert.ok((await openPreprocessingCache(root, 'job')).reusable);
  assert.ok((await openPreprocessingCache(root, 'new', ['earlier', 'job'])).reusable);
  await fs.writeFile(file('beats.json'), 'changed');
  assert.equal((await openPreprocessingCache(root, 'new', ['job'])).reusable, false);
  assert.deepEqual(await fs.readdir(cache.directory), []);
});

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

const { softwareOnlyLinux, graphicsBudget, canOverlap, prepareTogether } =
  require('../../Assets/StreamingAssets/ChartPlugins/Autochart/worker.cjs');

test('Auto avoids software Vulkan on Linux without excluding accessible GPU devices', () => {
  const io = (dev, dri = []) => ({ readdirSync: dir => dir === '/dev' ? dev : dri });
  assert.ok(softwareOnlyLinux('linux', {}, io([])));
  assert.ok(softwareOnlyLinux('linux', {}, { readdirSync() { throw Object.assign(Error(), { code: 'ENOENT' }); } }));
  assert.equal(softwareOnlyLinux('linux', {}, io([], ['renderD128'])), false);
  assert.equal(softwareOnlyLinux('linux', {}, io(['nvidia0'])), false);
  assert.equal(softwareOnlyLinux('linux', {}, io(['dxg'])), false);
  assert.equal(softwareOnlyLinux('win32', {}, io([])), false);
  assert.ok(softwareOnlyLinux('linux', { VK_DRIVER_FILES: '/lib/lvp_icd.x86_64.json' }, io([], ['card1'])));
  assert.equal(softwareOnlyLinux('linux', { VK_ICD_FILENAMES: '/lib/lvp_icd.json:/lib/radeon_icd.json' },
    io([], ['card1', 'renderD128'])), false);
});

test('live VRAM and known resource limits gate independent GPU work', () => {
  const io = { readdirSync: () => ['card0', 'renderD128'],
    readFileSync: p => String((p.endsWith('_used') ? 2048 : 8192) * 1024 ** 2) };
  const budget = graphicsBudget(0, 'linux', io);
  assert.deepEqual(budget, { total: 8192, free: 6144 });
  const normal = { cores: 8, available: 6144, device: 'auto', duration: 210, budget };
  for (const deny of [{ device: 'cpu' }, { device: 'cuda' }, { available: 1024 }, { cores: 2 },
    { disabled: true }, { override: 'cpu' }, { duration: 0 }, { duration: 361 },
    { imported: true }, { reusable: true }, { budget: null }, { budget: { total: 8192, free: 1500 } },
    { budget: graphicsBudget(8192, 'win32') }]) assert.equal(canOverlap({ ...normal, ...deny }), false);
  assert.ok(canOverlap(normal));
  assert.ok(canOverlap({ ...normal, device: 'webgpu', budget: graphicsBudget(16384, 'win32') }));
  assert.equal(graphicsBudget(16384, 'linux', { readdirSync: () => ['renderD129', 'renderD128'] }), null);
  assert.equal(graphicsBudget(16384, 'linux', { ...io, readFileSync() { return 'unknown'; } }), null);
});

test('a CPU result starts no second process and two GPU stages report one progress value', async () => {
  const cpu = { async run() {} };
  assert.equal(await prepareTogether(cpu, 'p', () => assert.fail(), () => assert.fail()), false);
  const values = [];
  const engine = {
    async run(file, send, phase) {
      assert.equal(phase, 'prepare');
      send('', { type: 'yarg_separate' });
      send('', { type: 'yarg_separate' });
      send('', { type: 'stage', stage: 'timing', status: 'completed' });
    }
  };
  let count = 0;
  const split = await prepareTogether(engine, 'p', async send => {
    count++;
    send('', { type: 'stage', stage: 'demucs', progress: 0.5 });
    await Promise.resolve();
    send('', { type: 'stage', stage: 'demucs', status: 'completed' });
  }, fraction => values.push(fraction));
  assert.ok(split);
  assert.equal(count, 1);
  assert.deepEqual(values, [0.25, 0.75, 1]);
});

test('a failed parallel stage settles both helpers before a sequential retry', async () => {
  for (const failure of ['timing', 'stems']) {
    const settled = [];
    const engine = { async run(file, send) {
      send('', { type: 'yarg_separate' });
      settled.push('timing');
      if (failure === 'timing') throw Error(failure);
    } };
    await assert.rejects(prepareTogether(engine, 'p', async () => {
      await new Promise(resolve => setImmediate(resolve));
      settled.push('stems');
      if (failure === 'stems') throw Error(failure);
    }, () => {}), new RegExp(failure));
    assert.deepEqual(settled, ['timing', 'stems']);
  }
});
