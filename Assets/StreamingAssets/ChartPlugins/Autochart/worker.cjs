// SPDX-License-Identifier: MIT
// Independent process adapter. Autochart source and weights are installed separately.
'use strict';
const fs = require('node:fs');
const fsp = require('node:fs/promises');
const path = require('node:path');
const crypto = require('node:crypto');
const { spawn } = require('node:child_process');
const readline = require('node:readline');
const PIN = '9e919e149f23c3f2cb4d9353e366cc9448e4d1eb';
const ROOT = path.join(__dirname, 'runtime');
const UPSTREAM = path.join(ROOT, 'autochart');
const children = new Set();
let request;
const emit = data => process.stdout.write(JSON.stringify({ protocolVersion: 1, id: request.id, ...data }) + '\n');
function progress(stage, fraction = 0) { emit({ type: 'progress', stage, fraction }); }
function stop() {
  for (const child of children) {
    try { child.kill('SIGKILL'); } catch {}
  }
  process.exit(130);
}
process.on('SIGTERM', stop); process.on('SIGINT', stop);
process.stdin.on('close', () => {});
function contained(root, relative) {
  if (typeof relative !== 'string' || path.isAbsolute(relative)) throw Error('Expected relative path.');
  const result = path.resolve(root, relative);
  if (!result.startsWith(path.resolve(root) + path.sep)) throw Error('Path traversal.');
  let current = path.resolve(root);
  for (const component of path.relative(current, result).split(path.sep)) {
    current = path.join(current, component);
    if (fs.existsSync(current) && fs.lstatSync(current).isSymbolicLink()) throw Error('Symbolic link refused.');
  }
  return result;
}
function run(bin, args, cwd, onLine, env = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(bin, args, { cwd, detached: false,
      env: { ...process.env, ...env }, stdio: ['ignore', 'pipe', 'pipe'] });
    children.add(child);
    let tail = '';
    const output = readline.createInterface({ input: child.stdout });
    output.on('line', line => { tail = (tail + '\n' + line).slice(-8192); if (onLine) onLine(line); });
    child.stderr.on('data', data => { tail = (tail + data).slice(-8192); });
    child.on('error', reject);
    child.on('close', code => { children.delete(child); code === 0 ? resolve() : reject(Error(`Process failed (${code}): ${tail}`)); });
  });
}
async function installRuntime() {
  if (Number(process.versions.node.split('.')[0]) < 24) throw Error('Autochart requires standalone Node 24 or newer.');
  await fsp.mkdir(ROOT, { recursive: true });
  if (!fs.existsSync(path.join(UPSTREAM, '.git'))) {
    progress('runtime-source');
    const staging = await fsp.mkdtemp(path.join(ROOT, 'source-'));
    try {
      await run('git', ['clone', '--filter=blob:none', '--no-checkout', 'https://github.com/dvar0/autochart.git', staging], ROOT);
      await run('git', ['checkout', '--detach', PIN], staging);
      await fsp.rename(staging, UPSTREAM);
    } finally {
      await fsp.rm(staging, { recursive: true, force: true });
    }
  }
  const head = fs.readFileSync(path.join(UPSTREAM, '.git', 'HEAD'), 'utf8').trim();
  if (head !== PIN) throw Error('Autochart source revision mismatch. Remove runtime and reinstall the pinned source.');
  await fsp.writeFile(path.join(ROOT, 'package.json'), JSON.stringify({private: true, dependencies: {
    'onnxruntime-node': '1.27.0', 'tar': '7.5.22', 'yauzl': '3.2.0'
  }}));
  progress('runtime-dependencies');
  const npm = process.env.YARG_NPM_PATH || (process.platform === 'win32' ? 'npm.cmd' : 'npm');
  await run(npm, ['install', '--omit=dev', '--no-audit', '--no-fund'], ROOT, null, { ONNXRUNTIME_NODE_INSTALL_CUDA: 'skip' });
  return { installed: true, sourceRevision: PIN };
}
function source() {
  if (!fs.existsSync(path.join(UPSTREAM, 'engine', 'manifest.json'))) throw Error('Install the Autochart runtime first.');
  const head = fs.readFileSync(path.join(UPSTREAM, '.git', 'HEAD'), 'utf8').trim();
  if (head !== PIN) throw Error('Unrecognized Autochart source revision.');
  return {
    engine: JSON.parse(fs.readFileSync(path.join(UPSTREAM, 'engine', 'manifest.json'))),
    catalog: JSON.parse(fs.readFileSync(path.join(UPSTREAM, 'engine', 'catalog.json')))
  };
}
function componentFor(modelId, catalog) {
  const component = catalog.components.find(c => c.generatorIds?.includes(modelId));
  if (!component) throw Error('Unknown model id.');
  return component;
}
async function models(p, install) {
  if (install) {
    if (p.licenseAccepted !== true)
      throw Error('Accept and comply with the model licenses before installing. See bundled notices and the upstream catalog.');
    if (!fs.existsSync(path.join(UPSTREAM, 'engine', 'manifest.json')) ||
        !fs.existsSync(path.join(ROOT, 'node_modules', 'onnxruntime-node', 'package.json')))
      await installRuntime();
  } else if (!fs.existsSync(path.join(UPSTREAM, 'engine', 'manifest.json'))) {
    const manifest = JSON.parse(await fsp.readFile(path.join(__dirname, 'plugin.json'), 'utf8'));
    return { models: manifest.Models.map(model => ({ id: model.Id, revision: model.Revision, installed: false })) };
  }
  const { engine, catalog } = source();
  if (!install) return { models: engine.generators.filter(g => !g.capabilities?.inpaint).map(g => {
    const component = componentFor(g.id, catalog);
    return { id: g.id, revision: component.version, installed: component.files.every(f => fs.existsSync(contained(p.modelRoot, f.path))) };
  }) };
  const component = componentFor(p.modelId, catalog);
  const pack = catalog.packs.find(pack => pack.components?.includes(component.id));
  if (!pack) throw Error('No model pack provides this model.');
  const { installAssets } = require(path.join(UPSTREAM, 'electron', 'assetInstaller.cjs'));
  await installAssets({ modelsFolder: p.modelRoot }, { packId: pack.id,
    onProgress: event => progress(event.phase || event.stage || 'model-install',
      event.totalBytes ? event.downloadedBytes / event.totalBytes : 0) });
  return { installed: true, modelId: p.modelId, revision: component.version };
}
async function verifyModel(p, component) {
  if (p.modelRevision !== component.version) throw Error('Requested model revision differs from pinned catalog.');
  for (const entry of component.files.filter(f => f.source === 'remote')) {
    const file = contained(p.modelRoot, entry.path);
    const stat = await fsp.stat(file);
    if (stat.size !== entry.size) throw Error('Model size mismatch: ' + entry.path);
    const hash = crypto.createHash('sha256');
    for await (const data of fs.createReadStream(file)) hash.update(data);
    if (hash.digest('hex') !== entry.sha256) throw Error('Model hash mismatch: ' + entry.path);
  }
}
function blocks(chart) {
  const result = new Map();
  for (const match of chart.matchAll(/\[([^\]\r\n]+)\]\s*\{([^}]*)\}/g)) result.set(match[1], match[2]);
  return result;
}
function resolveGeneration(options, generator, difficulty) {
  const resolved = { difficulty, seed: options.Seed, timingDetector: 'beat_this_custom_timing',
    detector: 'beat_this_custom_timing', timingRaw: true, bpmTolerance: 0, temperature: 0.9, topP: 0.95,
    guidanceScale: 2.5, stripSustains: false };
  if (!Number.isInteger(resolved.seed) || resolved.seed < 0 || resolved.seed > 2147483646)
    throw Error('Invalid generation seed.');
  const controls = options.Autochart;
  if (controls == null) return resolved;
  const range = (value, min, max) => typeof value === 'number' && Number.isFinite(value) && value >= min && value <= max;
  const names = generator.capabilities.descriptorKnobs === true
    ? ['speed', 'chords', 'technique', 'movement', 'repetition']
    : generator.capabilities.descriptorKnobs || [];
  const soloMarkers = generator.capabilities.structureMarkers?.includes('solos') === true;
  if (typeof controls !== 'object' || Array.isArray(controls) ||
      !range(controls.Temperature, 0.05, 2) || !range(controls.TopP, 0.01, 1) ||
      !range(controls.GuidanceScale, 1, 8) || typeof controls.TimingSmoothing !== 'boolean' ||
      typeof controls.Solos !== 'boolean' || typeof controls.ForceSolo !== 'boolean' ||
      (controls.ForceSolo && (!controls.Solos || !soloMarkers)) || (!controls.Solos && !soloMarkers) ||
      !controls.Knobs || typeof controls.Knobs !== 'object' || Array.isArray(controls.Knobs) ||
      Object.entries(controls.Knobs).some(([name, value]) => !names.includes(name) || !Number.isInteger(value) || value < 0 || value > 6))
    throw Error('Unsupported Autochart generation controls.');
  return { ...resolved, temperature: controls.Temperature, topP: controls.TopP,
    guidanceScale: controls.GuidanceScale, timingSmoothing: { enabled: controls.TimingSmoothing },
    knobs: controls.Knobs, ...(soloMarkers ? { solos: controls.Solos, forceSolo: controls.ForceSolo } : {}) };
}
async function generate(p) {
  const { engine, catalog } = source();
  const generator = engine.generators.find(g => g.id === p.modelId && !g.capabilities?.inpaint);
  if (!generator) throw Error('Selected model does not support generation from audio.');
  const options = p.options;
  if (!Array.isArray(options.Instruments) || options.Instruments.length !== 1 || options.Instruments[0] !== 'five-fret-guitar')
    throw Error('Autochart only generates five-fret lead guitar.');
  if (!Array.isArray(options.Difficulties) || !options.Difficulties.length ||
      options.Difficulties.some(d => !generator.capabilities.difficulties.includes(d))) throw Error('Unsupported difficulty.');
  if (!['auto', 'cpu', 'webgpu', 'cuda'].includes(options.Device)) throw Error('Unsupported device.');
  if (!fs.existsSync(p.audioPath)) throw Error('Input audio missing.');
  for (const difficulty of options.Difficulties) resolveGeneration(options, generator, difficulty);
  progress('verifying-model');
  await verifyModel(p, componentFor(p.modelId, catalog));
  const all = new Map();
  const workspace = contained(p.outputDirectory, 'engine-work');
  await fsp.mkdir(workspace, { recursive: true });
  const audioSha256 = crypto.createHash('sha256');
  for await (const data of fs.createReadStream(p.audioPath)) audioSha256.update(data);
  const digest = audioSha256.digest('hex');
  const cacheDir = contained(workspace, 'cache');
  const demucsSafety = require(path.join(UPSTREAM, 'electron/demucsWorkspace.cjs'));
  const demucsWorkspace = await demucsSafety.resolveDemucsWorkspace(cacheDir, digest, 'demucs_default');
  for (const [index, difficulty] of options.Difficulties.entries()) {
    const out = contained(workspace, difficulty);
    await fsp.mkdir(out, { recursive: true });
    const job = { schemaVersion: 1, jobId: request.id + '-' + difficulty, generatorId: generator.id,
      generator, engineVersion: engine.engineVersion, audioPath: p.audioPath, audioSha256: digest,
      originalAudioSha256: digest, outputDir: out, cacheDir,
      demucsWorkspace, title: p.track.Title,
      metadata: { title: p.track.Title, artist: p.track.Artist, charter: 'Autochart' }, difficulty,
      hardwareMode: options.Device, sourceTransform: { kind: 'original', leadInSilenceSeconds: 0 },
      generation: { resolved: resolveGeneration(options, generator, difficulty) },
      engine: { modelsFolder: p.modelRoot }, createdAt: Date.now() };
    const jobPath = contained(out, 'job.json');
    await fsp.writeFile(jobPath, JSON.stringify(job));
    await run(process.execPath, [path.join(UPSTREAM, 'engine/bin/autochart-engine.cjs'), 'generate', '--job', jobPath], UPSTREAM,
      line => { try {
        const event = JSON.parse(line);
        if (event.type === 'runtime_fallback') {
          progress(difficulty + ': ' + String(event.from || 'GPU') + ' → CPU (runtime fallback)', index / options.Difficulties.length);
          return;
        }
        if (event.type === 'stage') progress(difficulty + ': ' + (event.stage || event.type) +
          (Number.isFinite(event.progress) ? ' ' + Math.round(event.progress * 100) + '%' : ''), index / options.Difficulties.length);
      } catch {} },
      { AUTOCHART_FFMPEG_PATH: p.ffmpegPath || 'ffmpeg' });
    const result = JSON.parse(await fsp.readFile(contained(out, 'result.json'), 'utf8'));
    if (result.status !== 'completed') throw Error(result.error?.message || 'Autochart did not complete.');
    const chartPath = result.chartPath;
    if (typeof chartPath !== 'string' || !path.resolve(chartPath).startsWith(path.resolve(out) + path.sep)) throw Error('Engine chart path escaped job.');
    const parts = blocks(await fsp.readFile(chartPath, 'utf8'));
    if (!all.size) for (const name of ['Song', 'SyncTrack', 'Events']) if (parts.has(name)) all.set(name, parts.get(name));
    else if (name === 'SyncTrack') throw Error('Missing chart timing.');
    if (all.get('SyncTrack') !== parts.get('SyncTrack')) throw Error('Difficulties have inconsistent timing; refusing to merge.');
    const name = difficulty[0].toUpperCase() + difficulty.slice(1) + 'Single';
    if (!parts.has(name)) throw Error('Engine omitted requested difficulty.');
    all.set(name, parts.get(name));
    progress(difficulty + ': completed', (index + 1) / options.Difficulties.length);
  }
  if (!all.has('Song') || !all.has('SyncTrack')) throw Error('Invalid chart sections.');
  all.set('Song', all.get('Song').replace(/^\s*(MusicStream|GuitarStream|BassStream|RhythmStream|DrumStream)\s*=.*$/gm, '') + '\n  MusicStream = "song.ogg"\n');
  const output = contained(p.outputDirectory, 'notes.chart');
  await fsp.writeFile(output, [...all].map(([name, body]) => `[${name}]\n{${body}}\n`).join('\n'));
  // Keep generated packages small. Persist reports/provenance in metadata.json, not inference scratch tensors.
  await fsp.rm(workspace, { recursive: true, force: true });
  return { chartPath: 'notes.chart', format: 'chart', modelRevision: p.modelRevision };
}
async function dispatch(req) {
  request = req;
  if (req.protocolVersion !== 1 || typeof req.id !== 'string' || !req.params) throw Error('Invalid protocol envelope.');
  switch (req.method) {
    case 'installRuntime': return installRuntime();
    case 'listModels': return models(req.params, false);
    case 'installModel': case 'updateModel': return models(req.params, true);
    case 'generate': return generate(req.params);
    default: throw Error('Unsupported method: ' + req.method);
  }
}
async function main() {
  let input = '';
  for await (const chunk of process.stdin) {
    input += chunk;
    if (input.length > 1024 * 1024) throw Error('Request too large.');
  }
  const req = JSON.parse(input);
  try { const result = await dispatch(req); emit({ type: 'result', result }); }
  catch (error) { emit({ type: 'error', message: String(error.message || error), code: 'autochart_failure' }); }
}
if (require.main === module) main().catch(error => { process.stderr.write(error.message + '\n'); process.exitCode = 1; });
module.exports = { contained, blocks, resolveGeneration };
