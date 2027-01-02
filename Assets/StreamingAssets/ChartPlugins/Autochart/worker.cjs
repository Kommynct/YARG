// SPDX-License-Identifier: MIT
// Independent process adapter. Autochart source and weights are installed separately.
'use strict';
const fs = require('node:fs');
const fsp = require('node:fs/promises');
const path = require('node:path');
const crypto = require('node:crypto');
const { spawn } = require('node:child_process');
const readline = require('node:readline');
const PIN = '31ba09e5d1fd87e257517067206e44a0ba4ee0ad';
// 0.3.1 and 0.3.2 have the identical engine tree (fd672c2c).
const SAME_ENGINE_PIN = '2c9adde3331a6979a804334607b4171f286c5645';
const PREVIOUS_PIN = '9e919e149f23c3f2cb4d9353e366cc9448e4d1eb';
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
    try { if (fs.lstatSync(current).isSymbolicLink()) throw Error('Symbolic link refused.'); }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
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
  if (head === PREVIOUS_PIN) {
    progress('runtime-source-update');
    await run('git', ['fetch', '--depth=1', 'https://github.com/dvar0/autochart.git', PIN], UPSTREAM);
    await run('git', ['checkout', '--detach', PIN], UPSTREAM);
  } else if (head !== PIN && head !== SAME_ENGINE_PIN) throw Error('Autochart source revision mismatch. Remove runtime and reinstall the pinned source.');
  await fsp.writeFile(path.join(ROOT, 'package.json'), JSON.stringify({private: true, dependencies: {
    'onnxruntime-node': '1.27.0', 'tar': '8.1.5', 'yauzl': '3.4.0'
  }}));
  progress('runtime-dependencies');
  const npm = process.env.YARG_NPM_PATH || (process.platform === 'win32' ? 'npm.cmd' : 'npm');
  await run(npm, ['install', '--omit=dev', '--no-audit', '--no-fund'], ROOT, null, { ONNXRUNTIME_NODE_INSTALL_CUDA: 'skip' });
  return { installed: true, sourceRevision: head === PREVIOUS_PIN ? PIN : head };
}
function runtimeReady() {
  if (Number(process.versions.node.split('.')[0]) < 24) return false;
  try {
    if (![PIN, SAME_ENGINE_PIN].includes(fs.readFileSync(path.join(UPSTREAM, '.git', 'HEAD'), 'utf8').trim())) return false;
    return Object.entries({ 'onnxruntime-node': '1.27.0', tar: '8.1.5', yauzl: '3.4.0' }).every(([name, version]) =>
      JSON.parse(fs.readFileSync(path.join(ROOT, 'node_modules', name, 'package.json'), 'utf8')).version === version);
  } catch { return false; }
}
function pinnedSource(relative, blob) {
  let bytes = fs.readFileSync(contained(UPSTREAM, relative));
  const identity = value => crypto.createHash('sha1').update('blob ' + value.length + '\0').update(value).digest('hex');
  if (identity(bytes) !== blob && process.platform === 'win32')
    bytes = Buffer.from(bytes.toString('utf8').replace(/\r\n/g, '\n'));
  if (identity(bytes) !== blob) throw Error('Pinned Autochart source file changed: ' + relative);
  return bytes.toString('utf8');
}
function pinnedJson(relative, blob) { return JSON.parse(pinnedSource(relative, blob)); }
function source() {
  if (!fs.existsSync(path.join(UPSTREAM, 'engine', 'manifest.json'))) throw Error('Install the Autochart runtime first.');
  const head = fs.readFileSync(path.join(UPSTREAM, '.git', 'HEAD'), 'utf8').trim();
  if (head !== PIN && head !== SAME_ENGINE_PIN) throw Error('Unrecognized Autochart source revision.');
  return {
    pin: head, engine: pinnedJson('engine/manifest.json', 'afa447b39b434edeeaf0361accb69a5e5c4389c5'),
    catalog: pinnedJson('engine/catalog.json', '900f558654ff24960ee24398d9091fc4ce6171af')
  };
}
const supportedModel = generator => generator.id === 'autochart.fretformer.v3-guitar-onnx';
function requiredComponents(catalog, component) {
  const result = new Map();
  function visit(entry) {
    if (!entry) throw Error('Missing required catalog component.');
    if (result.has(entry.id)) return;
    result.set(entry.id, entry);
    for (const id of entry.requires || []) visit(catalog.components.find(c => c.id === id));
  }
  visit(component);
  return [...result.values()];
}
function componentFor(modelId, catalog) {
  const component = catalog.components.find(c => c.generatorIds?.includes(modelId));
  if (!component) throw Error('Unknown model id.');
  return component;
}
function componentPresent(root, component) {
  return component.files.every(entry => {
    try {
      const stat = fs.lstatSync(contained(root, entry.path));
      return stat.isFile() && stat.size === entry.size;
    } catch { return false; }
  });
}
function selectedComponentCatalog(catalog, component, pack) {
  if (pack.components.length === 1) return { catalog, packId: pack.id };
  const files = component.files.filter(file => file.source === 'remote');
  const scoped = { ...pack, id: 'yarg-' + component.id, defaultGeneratorId: component.generatorIds[0],
    label: pack.label + ' (chart generation only)', components: [component.id],
    downloadBytes: files.reduce((sum, file) => sum + file.size, 0), downloadFileCount: files.length };
  return { catalog: { ...catalog, packs: [...catalog.packs, scoped] }, packId: scoped.id };
}
async function models(p, install) {
  if (install) {
    if (!supportedModel({ id: p.modelId })) throw Error('Unsupported model.');
    if (p.licenseAccepted !== true)
      throw Error('Accept and comply with the model licenses before installing. See bundled notices and the upstream catalog.');
    if (!runtimeReady()) await installRuntime();
  } else if (!runtimeReady()) {
    const manifest = JSON.parse(await fsp.readFile(path.join(__dirname, 'plugin.json'), 'utf8'));
    return { models: manifest.Models.map(model => ({ id: model.Id, revision: model.Revision, installed: false })) };
  }
  const { engine, catalog } = source();
  if (!install) return { models: engine.generators.filter(supportedModel).map(g => {
    const component = componentFor(g.id, catalog);
    return { id: g.id, revision: component.version, installed: requiredComponents(catalog, component).every(c => componentPresent(p.modelRoot, c)) };
  }) };
  if (!engine.generators.some(g => g.id === p.modelId && supportedModel(g))) throw Error('Unsupported model.');
  const component = componentFor(p.modelId, catalog);
  const pack = catalog.packs.find(pack => pack.components?.includes(component.id));
  if (!pack) throw Error('No model pack provides this model.');
  if (p.modelRevision != null && p.modelRevision !== component.version)
    throw Error('Requested model revision differs from pinned catalog.');
  const { installAssets } = require(path.join(UPSTREAM, 'electron', 'assetInstaller.cjs'));
  const selected = selectedComponentCatalog(catalog, component, pack);
  // Use the upstream installer's supported catalog-path option. All original
  // component URLs, checksums, licenses and attribution remain unchanged.
  const staging = await fsp.mkdtemp(path.join(ROOT, 'catalog-'));
  try {
    const catalogPath = path.join(staging, 'catalog.json');
    await fsp.writeFile(catalogPath, JSON.stringify(selected.catalog));
    await installAssets({ modelsFolder: p.modelRoot }, { packId: selected.packId, pinnedCatalogPath: catalogPath,
      onProgress: event => progress(event.phase || event.stage || 'model-install',
        event.totalBytes ? event.downloadedBytes / event.totalBytes : 0) });
  } finally { await fsp.rm(staging, { recursive: true, force: true }); }
  return { installed: true, modelId: p.modelId, revision: component.version };
}
async function verifyModel(p, component) {
  if (p.modelRevision !== component.version) throw Error('Requested model revision differs from pinned catalog.');
  for (const entry of component.files) {
    const file = contained(p.modelRoot, entry.path);
    const stat = await fsp.lstat(file);
    if (!stat.isFile() || stat.size !== entry.size || await hashFile(file) !== entry.sha256) {
      const error = Error('Model integrity mismatch: ' + entry.path);
      error.code = 'model_integrity';
      throw error;
    }
  }
}
async function prepareGenerationModel(p) {
  if (!supportedModel({ id: p.modelId })) throw Error('Unsupported model.');
  if (!runtimeReady()) await models(p, true);
  const { pin, engine, catalog } = source();
  const component = componentFor(p.modelId, catalog);
  if (p.modelRevision !== component.version) throw Error('Requested model revision differs from pinned catalog.');
  const required = requiredComponents(catalog, component);
  if (!required.every(c => componentPresent(p.modelRoot, c))) await models(p, true);
  return { pin, engine, component, required };
}
async function verifyGenerationModel(p, required) {
  progress('verifying-model');
  try { for (const entry of required) await verifyModel({ ...p, modelRevision: entry.version }, entry); }
  catch (error) {
    if (p.licenseAccepted !== true || !['model_integrity', 'ENOENT'].includes(error.code)) throw error;
    progress('Repairing corrupt model files');
    await models(p, true);
    for (const entry of required) await verifyModel({ ...p, modelRevision: entry.version }, entry);
  }
}
const MAX_CACHE_BYTES = 768 * 1024 * 1024;
const MAX_CHART_BYTES = 16 * 1024 * 1024;
const hashText = value => crypto.createHash('sha256').update(value).digest('hex');
async function hashFile(file) {
  const hash = crypto.createHash('sha256');
  for await (const data of fs.createReadStream(file, { highWaterMark: 1024 * 1024 })) hash.update(data);
  return hash.digest('hex');
}
async function atomicJson(file, data) {
  const temp = file + '.tmp-' + crypto.randomUUID();
  try {
    await fsp.writeFile(temp, JSON.stringify(data), { flag: 'wx' });
    await fsp.rename(temp, file);
  } finally { await fsp.rm(temp, { force: true }); }
}
async function cacheFiles(root) {
  let bytes = 0, count = 0;
  const hashes = Object.create(null);
  async function walk(directory) {
    const entries = await fsp.readdir(directory, { withFileTypes: true });
    entries.sort((a, b) => a.name.localeCompare(b.name));
    for (const entry of entries) {
      if (++count > 2048) throw Error('Inference cache has too many entries.');
      const file = contained(root, path.relative(root, path.join(directory, entry.name)));
      if (entry.isDirectory()) await walk(file);
      else if (entry.isFile()) {
        const stat = await fsp.stat(file);
        bytes += stat.size;
        if (bytes > MAX_CACHE_BYTES) throw Error('Inference cache exceeds retention limit.');
        hashes[path.relative(root, file).split(path.sep).join('/')] = await hashFile(file);
      } else throw Error('Unsafe inference cache entry.');
    }
  }
  await walk(root);
  return hashes;
}
async function readJsonBounded(file, max = 1024 * 1024) {
  const stat = await fsp.lstat(file);
  if (!stat.isFile() || stat.size > max) throw Error('Invalid cache metadata.');
  return JSON.parse(await fsp.readFile(file, 'utf8'));
}
async function openPreprocessingCache(root, key, previousKeys = []) {
  const directory = contained(root, 'preprocessing');
  const receipt = contained(root, 'preprocessing.json');
  let reusable = false;
  try {
    const saved = await readJsonBounded(receipt);
    reusable = (saved.key === key || previousKeys.includes(saved.key)) &&
      JSON.stringify(await cacheFiles(directory)) === JSON.stringify(saved.files);
  } catch {}
  if (!reusable) {
    await fsp.rm(receipt, { force: true });
    await fsp.rm(directory, { recursive: true, force: true });
  }
  await fsp.mkdir(directory, { recursive: true });
  return { directory, receipt, key, reusable };
}
async function sealPreprocessingCache(cache) {
  try {
    await atomicJson(cache.receipt, { key: cache.key, files: await cacheFiles(cache.directory) });
  } catch {
    await fsp.rm(cache.receipt, { force: true });
  }
}
// Each stage emits completion after its files have been atomically published.
// Hash those files during the next stage so an interruption can resume there.
// Never let an older snapshot overwrite a newer receipt.
function preprocessingCheckpoints(cache) {
  let pending = Promise.resolve();
  return {
    observe(event) {
      if (event.type !== 'stage' || event.status !== 'completed' || event.cacheHit ||
          (event.stage !== 'demucs' && event.stage !== 'timing')) return;
      pending = pending.then(() => sealPreprocessingCache(cache)).catch(() => {});
    },
    drain() { return pending; },
  };
}
// Auto uses the normal upstream provider probe. Only a completely CPU-backed
// first run may pass its live sessions to the next difficulty.
function reusableAutoSession(runtime) {
  return runtime?.autoResolvedDevice === 'cpu' && runtime.executionProvider === 'cpu' &&
    runtime.devices?.transcriber === 'cpu' && Object.values(runtime.devices).every(d => d == null || d === 'cpu');
}
function autoResolvedToCpu(event, override) {
  // The pinned engine resolves Auto once, before the mel-stems stage, and
  // keeps that choice for its lifetime. Its transcriber has a separate override.
  return event.type === 'stage' && event.stage === 'demucs' && event.requestedDevice === 'cpu' &&
    (!override || override.trim().toLowerCase() === 'cpu');
}
async function readCachedChart(root, key, difficulty) {
  try {
    const saved = await readJsonBounded(contained(root, key + '.json'), MAX_CHART_BYTES + 1024 * 1024);
    if (saved.key !== key || typeof saved.chart !== 'string' || Buffer.byteLength(saved.chart) > MAX_CHART_BYTES ||
        saved.sha256 !== hashText(JSON.stringify([saved.chart, saved.beatTimes]))) return null;
    const parts = blocks(saved.chart);
    const name = trackName(difficulty);
    return parts.has('Song') && parts.has('SyncTrack') && parts.has(name) ? { parts, beatTimes: saved.beatTimes } : null;
  } catch { return null; }
}
async function saveCachedChart(root, key, chart, beatTimes = null) {
  if (Buffer.byteLength(chart) > MAX_CHART_BYTES) return;
  const sha256 = hashText(JSON.stringify([chart, beatTimes]));
  await atomicJson(contained(root, key + '.json'), { key, sha256, chart, beatTimes });
}
function blocks(chart) {
  const result = new Map();
  for (const match of chart.matchAll(/\[([^\]\r\n]+)\]\s*\{([^}]*)\}/g)) result.set(match[1], match[2]);
  return result;
}
function resolveGeneration(options, generator, difficulty) {
  const timingDetector = generator.capabilities.mdTiming ? 'md_beat_this' : 'beat_this_custom_timing';
  const resolved = { difficulty, seed: options.Seed, timingDetector,
    detector: timingDetector, timingRaw: true, bpmTolerance: 0, temperature: 0.95, topP: 0.98,
    guidanceScale: 2, ...(generator.capabilities.npsKnob ? { nps: null } : {}), timingSmoothing: { enabled: true }, stripSustains: false };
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
      (controls.AutoByDifficulty !== undefined && (typeof controls.AutoByDifficulty !== 'boolean' ||
        (controls.AutoByDifficulty && !supportedModel(generator)))) ||
      (controls.SkipPhraseReview !== undefined && typeof controls.SkipPhraseReview !== 'boolean') ||
      (controls.PreciseTiming !== undefined && typeof controls.PreciseTiming !== 'boolean') ||
      !range(controls.Temperature, 0.05, 2) || !range(controls.TopP, 0.01, 1) ||
      (controls.GuidanceScale != null && !range(controls.GuidanceScale, 1, 8)) ||
      (controls.Nps != null && (!generator.capabilities.npsKnob || !range(controls.Nps, 1, 12))) || typeof controls.TimingSmoothing !== 'boolean' ||
      typeof controls.Solos !== 'boolean' || typeof controls.ForceSolo !== 'boolean' ||
      (controls.ForceSolo && (!controls.Solos || !soloMarkers)) || (!controls.Solos && !soloMarkers) ||
      !controls.Knobs || typeof controls.Knobs !== 'object' || Array.isArray(controls.Knobs) ||
      Object.entries(controls.Knobs).some(([name, value]) => !names.includes(name) || !Number.isInteger(value) || value < 0 || value > 6))
    throw Error('Unsupported Autochart generation controls.');
  if (controls.AutoByDifficulty) {
    // Keep manual values stored in the UI, apart from shared timing and markers.
    return { ...resolved, timingSmoothing: { enabled: controls.TimingSmoothing }, knobs: {},
      solos: controls.Solos, forceSolo: false };
  }
  const guidanceScale = controls.GuidanceScale ?? (Object.keys(controls.Knobs).length || controls.Nps == null ? 2 : 1.5);
  return { ...resolved, temperature: controls.Temperature, topP: controls.TopP,
    guidanceScale, ...(generator.capabilities.npsKnob ? { nps: controls.Nps ?? null } : {}), timingSmoothing: { enabled: controls.TimingSmoothing },
    knobs: controls.Knobs, ...(soloMarkers ? { solos: controls.Solos, forceSolo: controls.ForceSolo } : {}) };
}
// Only apply these playing constraints to the requested Fretformer 3 track.
// The model is still run at the native difficulty and keeps its own attacks,
// tempo, phrases and sustains. Manual settings and Expert pass through.
const PROFILES = {
  easy:   { frets: 3, chordSize: 1, reach: 0, minGap: 0.26 },
  medium: { frets: 4, chordSize: 2, reach: 2, minGap: 0.14 },
  hard:   { frets: 5, chordSize: 2, reach: 3, minGap: 0 }
};

function readGuitarTrack(body, parts) {
  const resolution = Number(parts.get('Song')?.match(/^\s*Resolution\s*=\s*(\d+)/m)?.[1]);
  const tempo = [...parts.get('SyncTrack').matchAll(/^\s*(\d+)\s*=\s*B\s+(\d+)/gm)]
    .map(m => ({ tick: +m[1], bpm: +m[2] }));
  if (!resolution || !tempo.length || tempo[0].tick !== 0 || tempo.some(t => !t.bpm)) return null;
  const groups = new Map();
  const lines = body.split('\n');
  const protectedStarts = [];
  for (const [i, line] of lines.entries()) {
    const phrase = line.match(/^\s*(\d+)\s*=\s*S\s+2\s+(\d+)/);
    if (phrase) protectedStarts.push({ start: +phrase[1], end: +phrase[1] + +phrase[2] });
    const m = line.match(/^\s*(\d+)\s*=\s*N\s+([0-7])\s+(\d+)\s*$/);
    if (!m) continue;
    const tick = +m[1], lane = +m[2], length = +m[3];
    if (!groups.has(tick)) groups.set(tick, { tick, gems: [], markers: [] });
    const group = groups.get(tick);
    if (lane === 5 || lane === 6) group.markers.push(i);
    else group.gems.push({ i, lane, length });
  }
  const notes = [...groups.values()].filter(n => n.gems.length).sort((a, b) => a.tick - b.tick);
  if (!notes.length) return null;
  const offset = Number(parts.get('Song').match(/^\s*Offset\s*=\s*([^\r\n]+)/m)?.[1] ?? 0);
  let grid = 0, seconds = 0, phrase = 0;
  const rate = () => 60000 / (resolution * tempo[grid].bpm);
  for (const n of notes) {
    while (grid + 1 < tempo.length && tempo[grid + 1].tick <= n.tick) {
      seconds += (tempo[grid + 1].tick - tempo[grid].tick) * rate();
      grid++;
    }
    n.time = seconds + (n.tick - tempo[grid].tick) * rate();
    n.beat = n.tick % resolution === 0;
    n.priority = n.beat ? 2 : (2 * n.tick) % resolution === 0 ? 1 : 0;
    // Never erase the entrance, ending, a held note or a star power phrase.
    n.keep = n === notes[0] || n === notes[notes.length - 1] || n.gems.some(g => g.length > 0);
    while (phrase < protectedStarts.length && protectedStarts[phrase].start <= n.tick) {
      if (protectedStarts[phrase++].end > n.tick) {
        n.entrance = true;
        n.keep = true;
      }
    }
  }
  // Queries for phrase boundaries may be out of order.
  const clock = tick => {
    let seconds = offset, start = 0, bpm = tempo[0].bpm;
    for (const change of tempo) {
      if (change.tick > tick) break;
      seconds += (change.tick - start) * 60000 / (resolution * bpm);
      start = change.tick;
      bpm = change.bpm;
    }
    return seconds + (tick - start) * 60000 / (resolution * bpm);
  };
  return { resolution, notes, lines, body, clock, offset };
}

function applyDifficultyProfile(body, difficulty, parts) {
  const profile = PROFILES[difficulty];
  if (!profile) return body;
  const track = readGuitarTrack(body, parts);
  if (!track) return body;
  const { resolution, notes, lines } = track;
  const kept = [];
  for (const [index, n] of notes.entries()) {
    const prev = kept.at(-1);
    if (prev && n.time - prev.time < profile.minGap && !(prev.keep && n.keep)) {
      // Allow isolated pairs with room to recover, especially syncopated pickups.
      const before = kept.at(-2), after = notes[index + 1];
      if (n.time - prev.time >= 0.8 * profile.minGap &&
          (!before || prev.time - before.time >= 1.5 * profile.minGap) &&
          (!after || after.time - n.time >= 1.5 * profile.minGap)) {
        kept.push(n);
        continue;
      }
      if (prev.keep || (!n.keep && prev.priority >= n.priority)) continue;
      kept.pop();
    }
    kept.push(n);
  }
  const remove = new Set();
  const retained = new Set(kept);
  for (const n of notes) {
    if (retained.has(n)) continue;
    for (const g of n.gems) remove.add(g.i);
    for (const i of n.markers) remove.add(i);
  }
  for (const [index, n] of kept.entries()) {
    const prev = kept[index - 1];
    // Keep chord changes and held accents. Use the lead fret on lighter
    // repetitions. Hard retains isolated pairs and full downbeats.
    const same = other => other && n.gems.length === other.gems.length &&
      n.gems.every(g => other.gems.some(p => p.lane === g.lane));
    const repeated = same(prev) && n.time - prev.time < 0.75;
    const lighter = difficulty === 'medium'
      ? n.tick % (2 * resolution) !== 0
      : difficulty === 'hard' && !n.beat && n.time - (prev?.time ?? 0) < 0.36 &&
        (same(kept[index - 2]) || same(kept[index + 1]));
    const size = !n.keep && repeated && lighter ? 1 : profile.chordSize;
    let changed = false;
    const ordered = n.gems.slice().sort((a, b) => b.length - a.length || b.lane - a.lane);
    const lanes = [];
    for (const g of ordered) {
      const lane = g.lane === 7 ? (difficulty === 'hard' && n.gems.length === 1 ? 7 : 0) : Math.min(g.lane, profile.frets - 1);
      if (lanes.length >= size || lanes.includes(lane) || lanes.some(l => Math.abs(l - lane) > profile.reach)) {
        remove.add(g.i);
        continue;
      }
      lanes.push(lane);
      if (lane !== g.lane) changed = true;
      g.outputLane = lane;
    }
    // A forced HOPO is relative to the original shape. Preserve tap passages
    // across simplified chords so the player isn't made to strum in the middle.
    for (const i of n.markers) {
      if (difficulty === 'easy' || ((changed || lanes.length !== n.gems.length) && /=\s*N\s+5\s/.test(lines[i])))
        remove.add(i);
    }
  }
  // Avoid asking a player to strike a held fret again. On Easy and Medium
  // also give the hand time to release before changing shapes. On Hard,
  // preserve extended sustains across unrelated frets.
  const nextAttack = new Map();
  for (let i = kept.length - 1; i >= 0; i--) {
    const n = kept[i];
    for (const g of n.gems) {
      if (g.outputLane === undefined) continue;
      const next = difficulty === 'hard' ? nextAttack.get(g.outputLane) : kept[i + 1]?.tick;
      nextAttack.set(g.outputLane, n.tick);
      let length = g.length;
      if (next != null && n.tick + length > next)
        length = Math.max(1, next - n.tick - Math.round(resolution / 8));
      if (g.outputLane !== g.lane || length !== g.length)
        lines[g.i] = '  ' + n.tick + ' = N ' + g.outputLane + ' ' + length;
    }
  }
  return lines.filter((_, i) => !remove.has(i)).join('\n');
}

// The review runs on the playable part, after the ordinary difficulty profile.
// Keep the original notes around each phrase. Only the worker sees the other
// parts' activity; the model receives just the generated part being retried.
const trackName = level => level[0].toUpperCase() + level.slice(1) + 'Single';
const guitarLevels = ['easy', 'medium', 'hard', 'expert'];
function easeChordRuns(track, level) {
  const { notes, lines, resolution } = track;
  if (level === 'easy') return 0;
  const mask = note => note.gems.reduce((m, g) => m | (1 << g.lane), 0);
  const remove = new Set();
  let count = 0;
  for (let i = 0; i < notes.length;) {
    if (notes[i].gems.length < 2) { i++; continue; }
    const start = i++;
    while (i < notes.length && notes[i].gems.length >= 2 && notes[i].time - notes[i - 1].time <= 0.75) i++;
    let previous = -2;
    for (let j = start; j < i;) {
      const shape = mask(notes[j]);
      const first = j++;
      while (j < i && mask(notes[j]) === shape) j++;
      // In a continuous chord passage allow the repeated second strum of
      // a pair to relax. Keep every chord change and the final accent.
      const mixedRun = (level === 'hard' && i - start >= 8) || (level === 'medium' && i - start >= 5);
      const minRun = { medium: 3, hard: 4, expert: 8 }[level];
      if (j - first < (mixedRun ? 2 : minRun)) continue;
      for (let k = first + 1; k < (mixedRun ? Math.min(j, i - 1) : j - 1); k++) {
        const n = notes[k];
        if (n.entrance || n.markers.some(index => /=\s*N\s+5\s/.test(lines[index])) || previous === k - 1 ||
            n.tick % (resolution * (level === 'expert' ? 1 : 2)) === 0) continue;
        // On Medium a short offbeat pair with identical releases can be
        // played as one held note of exactly the original duration.
        if (n.keep && !(level === 'medium' && !n.beat &&
            n.gems.every(g => g.length === n.gems[0].length && g.length < resolution))) continue;
        const lead = Math.max(...n.gems.map(g => g.lane));
        for (const g of n.gems) if (g.lane !== lead) remove.add(g.i);
        previous = k;
        count++;
      }
    }
  }
  if (count) track.body = lines.filter((_, i) => !remove.has(i)).join('\n');
  return count;
}

function phraseGaps(tracks, saved = {}) {
  const activity = new Map();
  for (const level of guitarLevels) {
    const track = tracks.get(level);
    if (track) {
      const beats = [];
      for (const n of track.notes) {
        const b = Math.floor(n.tick / track.resolution);
        if (b >= 16384) break;
        beats[b] = (beats[b] || 0) + 1;
      }
      activity.set(level, beats);
    } else if (Array.isArray(saved[level]) && saved[level].length <= 16384 &&
        saved[level].every(n => Number.isSafeInteger(n) && n >= 0)) activity.set(level, saved[level]);
  }
  const gaps = [];
  for (const [level, track] of tracks) {
    const { notes, resolution } = track;
    const peers = [...activity].filter(([k]) => k !== level).map(([, a]) => a);
    let release = 0;
    for (let i = 1; i < notes.length; i++) {
      const l = notes[i - 1], r = notes[i];
      release = Math.max(release, ...l.gems.map(g => l.tick + g.length));
      if (r.time - l.time < 4 || release >= r.tick || r.time + track.offset - track.clock(release) < 4) continue;
      const start = Math.floor(release / resolution) + 1;
      const end = Math.floor(r.tick / resolution);
      if (end - start < 4 || end - start > 48 || end > 16384) continue;
      // Evidence must span the rest. A single busy burst by itself is weak.
      const counts = [];
      for (const beats of peers) {
        let total = 0, occupied = 0;
        for (let b = start; b < end; b++) {
          if (beats[b]) { total += beats[b]; occupied++; }
        }
        if (total >= 4 && occupied >= 0.45 * (end - start)) counts.push(total);
      }
      // Never turn a shared rest into a solo. A lone newly generated
      // difficulty requires stronger, continuous guitar evidence below.
      if (peers.length && !counts.length) continue;
      gaps.push({ level, track, i, startTick: start * resolution, endTick: end * resolution,
        peers, votes: counts.length, maxCount: counts.length ? Math.max(...counts) : 0 });
    }
  }
  return gaps;
}

// Fretformer already has a separated, 80-band mel spectrogram at this point.
// Reduce it to energy and spectral rises in the guitar and the whole mix.
// The bounded reader handles only the pinned mel-stems format. Missing or
// unfamiliar data means keeping the model's first take.
const frameRate = 22050 / 512;
function phraseAudio(compressed) {
  const data = require('node:zlib').gunzipSync(compressed, { maxOutputLength: 96 * 1024 * 1024 });
  const size = data.readUInt32LE(0);
  if (!size || size > 8192) throw Error('Invalid mel header.');
  const info = JSON.parse(data.toString('utf8', 4, 4 + size));
  const frames = info.shapes?.[0]?.[1];
  let at = 4 + size + size % 2;
  if (info.format !== 'autochart-mel-tables' || info.version !== 1 ||
      !info.recipe?.startsWith('transcriber-mel-80+mel-stems-') ||
      !Array.isArray(info.channels) || !info.channels.includes('guitar') ||
      !Number.isSafeInteger(frames) || frames < 2 || info.shapes.length !== info.channels.length ||
      !info.shapes.every(([bins, n]) => bins === 80 && n === frames) ||
      data.length !== at + info.channels.length * 80 * frames * 2) throw Error('Unknown mel tables.');
  const mix = new Float64Array(frames), leads = new Map();
  const attack = new Float64Array(frames);
  const power = Float64Array.from({ length: 80 * 256 + 1 }, (_, n) => 10 ** ((n / 256 - 80) / 10));
  const log = power.map(p => Math.log1p(p * 1e5));
  for (const stem of info.channels) {
    const lead = ['guitar', 'piano', 'other'].includes(stem);
    const powerByFrame = lead && new Float64Array(frames);
    const rises = lead && new Float64Array(frames);
    if (lead) leads.set(stem, { energy: powerByFrame, rises });
    for (let bin = 0; bin < 80; bin++) {
      let prev = 0;
      for (let t = 0; t < frames; t++, at += 2) {
        const n = (prev + data.readUInt16LE(at)) & 65535;
        if (n >= power.length) throw Error('Out of range mel value.');
        const rise = Math.max(0, log[n] - log[prev]);
        mix[t] += power[n];
        attack[t] += rise;
        if (lead) { powerByFrame[t] += power[n]; rises[t] += rise; }
        prev = n;
      }
    }
  }
  const mean = values => values.reduce((a, b) => a + b, 0) / frames;
  for (const lead of leads.values()) lead.mean = mean(lead.energy);
  return { mix, attack, leads, meanMix: mean(mix) };
}

function peakMatch(rise, seconds) {
  const t = Math.round(seconds * frameRate);
  if (t < 3 || t + 3 >= rise.length) return false;
  let local = 0, count = 0;
  for (let i = Math.max(0, t - 14); i <= Math.min(rise.length - 1, t + 14); i++) {
    local += rise[i];
    count++;
  }
  const threshold = 1.4 * local / count;
  for (let i = t - 2; i <= t + 2; i++)
    if (rise[i] > threshold && rise[i] >= rise[i - 1] && rise[i] > rise[i + 1]) return true;
  return false;
}

function inspectGap(gap, audio) {
  const { track, startTick, endTick, votes, i } = gap;
  const start = track.clock(startTick), end = track.clock(endTick);
  const duration = end - start;
  const a = Math.round(start * frameRate), b = Math.round(end * frameRate);
  if (duration < 2.5 || a < 0 || b > audio.mix.length) return null;
  // Compare the lead with the surrounding music as well as the track. A loud
  // drum or vocal entrance alone must not trigger guitar generation.
  const mean = (x, from, to) => {
    const window = x.subarray(Math.max(0, from), to);
    return window.reduce((m, n) => m + n, 0) / Math.max(1, window.length);
  };
  const mix = mean(audio.mix, a, b);
  if (mix < audio.meanMix * 0.04) return null;
  const context = Math.round(8 * frameRate);
  const neighbors = track.notes.slice(Math.max(0, i - 12), i + 12);
  for (const stem of ['guitar', 'piano', 'other']) {
    const lead = audio.leads.get(stem);
    if (!lead) continue;
    const energy = mean(lead.energy, a, b);
    const nearby = (mean(lead.energy, a - context, a) + mean(lead.energy, b, b + context)) / 2;
    if (energy < lead.mean * 0.025 || energy < nearby * 0.015 || energy < mix * 0.001) continue;
    // A melodic handoff needs independent support from two other parts.
    // Never follow the drum, vocal or bass channel simply because it is loud.
    if (stem !== 'guitar' && (votes < 2 || energy < 0.015 * mix)) continue;
    const support = neighbors.filter(n => peakMatch(lead.rises, n.time + track.offset)).length / neighbors.length;
    if (stem === 'other' && (support < 0.5 || nearby < energy * 0.2)) continue;
    let active = 0;
    for (let t = a; t < b; t++) if (lead.energy[t] >= lead.mean * 0.01) active++;
    const fraction = active / (b - a);
    if (fraction < 0.4) continue;
    if (!votes && (duration < 5 || fraction < 0.8 || energy < 0.35 * lead.mean ||
        energy < 0.08 * mix || support < 0.55)) continue;
    return { ...gap, duration, stem, lead, support, rank: 2 * votes + fraction + support };
  }
  return null;
}

// Never accept a whole replacement chart. Extract only new note lines inside
// the empty beats, re-apply the difficulty limits and check both boundaries.
function acceptFill(parts, retry, gap, audio) {
  const { level, startTick, endTick, track, i, peers, votes, duration, maxCount, lead } = gap;
  const name = trackName(level);
  if (!retry.has(name) || !retry.has('Song') ||
      retry.get('SyncTrack')?.replace(/\s/g, '') !== parts.get('SyncTrack').replace(/\s/g, '')) return null;
  const inside = [];
  let lastTick = startTick;
  for (const line of retry.get(name).split('\n')) {
    const m = /^\s*(\d+)\s*=\s*N\s+([0-7])\s+(\d+)\s*$/.exec(line);
    if (!m || +m[1] < startTick || +m[1] >= endTick) continue;
    if (+m[1] < lastTick || +m[1] + +m[3] > endTick) return null;
    lastTick = +m[1];
    inside.push(line);
  }
  if (!inside.length) return null;
  const phrase = readGuitarTrack(applyDifficultyProfile(inside.join('\n'), level, parts), retry);
  if (!phrase || phrase.resolution !== track.resolution || phrase.offset !== track.offset) return null;
  const notes = phrase.notes;
  const limits = { easy: 3, medium: 4.5, hard: 6.5, expert: 10 };
  if (notes.length < Math.max(4, duration * 0.75) || notes.length > duration * limits[level] ||
      (votes && notes.length > maxCount * 1.6) ||
      notes.at(-1).time - notes[0].time < duration * 0.5) return null;
  const minSpacing = PROFILES[level]?.minGap || 0.065;
  let prev = track.notes[i - 1].time, aligned = 0, supported = 0, agreed = 0;
  for (const n of notes) {
    if (n.time - prev < minSpacing * 0.8 ||
        new Set(n.gems.map(g => g.lane)).size !== n.gems.length ||
        (n.gems.length > 1 && n.gems.some(g => g.lane === 7))) return null;
    const t = n.time + track.offset;
    if (peakMatch(audio.attack, t)) aligned++;
    if (peakMatch(lead.rises, t)) supported++;
    if (peers.some(beats => beats[Math.floor(n.tick / track.resolution)])) agreed++;
    prev = n.time;
  }
  if (track.notes[i].time - prev < minSpacing * 0.8 ||
      aligned < notes.length * 0.65 || supported < notes.length * (votes ? 0.60 : 0.75) ||
      (votes && agreed < notes.length * 0.70)) return null;
  easeChordRuns(phrase, level);
  // Merge by tick so existing star power and event lines stay in order.
  const lines = track.lines;
  const extra = phrase.body.split('\n');
  const tick = line => Number(line.match(/^\s*(\d+)\s*=/)?.[1]);
  let cursor = 0;
  const merged = [];
  for (const line of lines) {
    while (cursor < extra.length && tick(extra[cursor]) < tick(line)) merged.push(extra[cursor++]);
    merged.push(line);
  }
  if (cursor !== extra.length) return null;
  return { body: merged.join('\n'), added: notes.length, stem: gap.stem };
}

// Keep successful checks and rejected takes separate from raw inference.
// Review depends on all the playable parts and any saved beat counts.
async function reviewPhrases(parts, levels, saved, coverage, charts, scope, loadAudio, retry, report) {
  const tracks = new Map();
  for (const level of levels) {
    const name = trackName(level);
    const track = readGuitarTrack(parts.get(name), parts);
    if (!track) continue;
    const eased = easeChordRuns(track, level);
    if (eased) {
      coverage[level].lighterChords = eased;
      parts.set(name, track.body);
      track.lines = track.body.split('\n');
    }
    tracks.set(level, track);
  }
  const gaps = phraseGaps(tracks, saved);
  if (!gaps.length) return;
  const key = hashText(JSON.stringify([scope, [...parts], saved]));
  const file = contained(charts, 'review-' + key + '.json');
  let decision;
  try {
    const item = await readJsonBounded(file, MAX_CHART_BYTES);
    if (item.sha256 === hashText(JSON.stringify([key, item.decision])) &&
        (item.decision?.status !== 'filled' || typeof item.decision.body === 'string')) decision = item.decision;
  } catch {}
  if (!decision) {
    const audio = await loadAudio();
    if (!audio) return;
    const eligible = gaps.map(g => inspectGap(g, audio)).filter(Boolean).sort((a, b) => b.rank - a.rank);
    decision = { status: 'rest' };
    if (eligible.length) {
      const gap = eligible[0];
      const level = gap.level;
      report('Reviewing ' + level + ' passage against ' + gap.stem);
      const result = await retry(gap);
      const fill = acceptFill(parts, result, gap, audio);
      decision = fill ? { status: 'filled', level, ...fill } : { status: 'retained', level };
    }
    const sha256 = hashText(JSON.stringify([key, decision]));
    await atomicJson(file, { decision, sha256 }).catch(() => {});
  }
  if (decision.level && tracks.has(decision.level)) {
    const { level, body, status, added, stem } = decision;
    if (status === 'filled') parts.set(trackName(level), body);
    coverage[level].phraseCheck = { status, added, stem };
    report(status === 'filled' ? 'Recovered ' + added + ' ' + level + ' attacks' : 'Kept original ' + level + ' passage');
  }
}

// Predictions are relative to the detector's beat zero. On an unsmoothed
// take that beat can be seconds into the audio. Store its absolute time as
// the song offset, then express every following beat relative to that offset.
// This only replaces generated timing. Imported sync always passes through.
function alignGeneratedGrid(parts, beats) {
  const song = parts.get('Song');
  const sync = parts.get('SyncTrack');
  const resolution = Number(song?.match(/^\s*Resolution\s*=\s*(\d+)\s*$/m)?.[1]);
  const offset = /^([ \t]*Offset[ \t]*=[ \t]*)([^\r\n]+)$/m;
  if (!Number.isSafeInteger(resolution) || resolution < 1 || !sync ||
      Number(song.match(offset)?.[2]) !== 0 || !Array.isArray(beats) || beats.length < 2 ||
      !Number.isFinite(beats[0]) || beats[0] < 0 || beats[0] > 86400)
    throw Error('Invalid generated beat grid.');
  const other = sync.split(/\r?\n/).filter(line => line.trim() && !/^\s*\d+\s*=\s*B\s/.test(line));
  if (other.some(line => !/^\s*0\s*=\s*TS\s+\d+(?:\s+\d+)?\s*$/.test(line)))
    throw Error('Unexpected events in generated timing.');
  // Core converts Offset to whole milliseconds by truncation. Avoid losing
  // a millisecond to floating point when parsing the decimal value.
  const ms = Math.round(beats[0] * 1000);
  const seconds = ms / 1000;
  const encoded = seconds * 1000 < ms ? seconds + 1e-9 : seconds;
  let clock = seconds, previous = 0;
  for (let i = 1; i < beats.length; i++) {
    const time = beats[i];
    if (!Number.isFinite(time) || time <= beats[i - 1] || time <= clock)
      throw Error('Non-increasing generated beat time.');
    // Reuse the current BPM through a steady passage if the next beat
    // stays within 25 microseconds. Correct residual error at every change.
    const bpm = previous && Math.abs(clock + 60000 / previous - time) <= 0.000025
      ? previous : Math.round(60000 / (time - clock));
    if (bpm < 1 || bpm > 2147483647 || Math.abs(clock + 60000 / bpm - time) > 0.001)
      throw Error('Generated beat cannot be represented accurately.');
    if (previous !== bpm) other.push('  ' + (i - 1) * resolution + ' = B ' + bpm);
    previous = bpm;
    clock += 60000 / bpm;
  }
  parts.set('Song', song.replace(offset, (_, prefix) => prefix + encoded));
  parts.set('SyncTrack', '\n' + other.join('\n') + '\n');
}

function importedTiming(resolved, sourceChart) {
  if (!sourceChart) return resolved;
  return { ...resolved, timingDetector: 'source_chart_sync', detector: 'source_chart', timingRaw: false,
    timingSmoothing: { enabled: false } };
}
// A software Vulkan driver can pass ONNX's WebGPU graph probe without any
// accessible GPU. Check this only for Auto, leaving explicit requests alone.
function softwareOnlyLinux(platform = process.platform, env = process.env, io = fs) {
  if (platform !== 'linux') return false;
  const drivers = (env.VK_DRIVER_FILES || env.VK_ICD_FILENAMES || '').split(':').filter(Boolean);
  if (drivers.length && drivers.every(file =>
    /^(?:lvp_icd|vk_swiftshader_icd)(?:[.\-_][\w-]+)*\.json$/i.test(path.basename(file)))) return true;
  try {
    if (io.readdirSync('/dev').some(name => /^(?:nvidia\d+|dxg|mali\d*|kgsl-3d0)$/.test(name))) return false;
    return !io.readdirSync('/dev/dri').some(name => /^(?:renderD|card)\d+$/.test(name));
  } catch (error) { return error.code === 'ENOENT'; }
}

function providerLabel(device) {
  return ({ cpu: 'CPU', webgpu: 'WebGPU', cuda: 'CUDA' })[device] || device;
}

// Only schedule a second GPU context after the regular Autochart probe succeeds.
// A memory hint helps on hosts that don't publish a live graphics memory budget.
const MiB = 1024 * 1024;
function graphicsBudget(hint, platform = process.platform, io = fs) {
  const reported = Number.isSafeInteger(hint) && hint > 0 ? hint : 0;
  if (platform === 'linux') {
    try {
      const cards = io.readdirSync('/sys/class/drm').filter(name => /^renderD\d+$/.test(name));
      if (cards.length > 1) return null; // We cannot identify which one WebGPU selected.
      if (cards.length === 1) {
        const base = '/sys/class/drm/' + cards[0] + '/device/mem_info_vram_';
        const total = Number(io.readFileSync(base + 'total', 'utf8'));
        const used = Number(io.readFileSync(base + 'used', 'utf8'));
        if (!Number.isSafeInteger(total) || !Number.isSafeInteger(used) || used < 0 || used > total) return null;
        return { total: total / MiB, free: (total - used) / MiB };
      }
    } catch { /* Other drivers may only expose a total to the game. */ }
  }
  return reported ? { total: reported, free: null } : null;
}

function canOverlap({ device, duration, imported, reusable, budget, cores, available, override, disabled }) {
  if (disabled || imported || reusable || override || !['auto', 'webgpu'].includes(device)) return false;
  if (!(cores >= 4 && available >= 4096 && duration > 0 && duration <= 360 && budget)) return false;
  // Leave room for the renderer. A total alone is a weaker signal.
  return budget.free === null ? budget.total >= 12000 : budget.total >= 8000 && budget.free >= 4800;
}

function overlapFor(p, cache, device) {
  const os = require('node:os');
  return canOverlap({
    device, duration: p.track.DurationSeconds, imported: !!p.sourceChartPath, reusable: cache.reusable,
    budget: graphicsBudget(p.graphicsMemoryMB), cores: os.availableParallelism(), available: os.freemem() / MiB,
    override: process.env.AUTOCHART_ONNX_TRANSCRIBER_DEVICE, disabled: process.env.YARG_AUTOCHART_OVERLAP === '0'
  });
}

function replaceOnce(source, before, after) {
  if (source.split(before).length !== 2) throw Error('Pinned Autochart source changed: ' + before);
  return source.replace(before, () => after);
}

// This helper runs in the derived ESM pipeline. Only the independent JS transform
// goes on a worker thread. ONNX sessions stay on the engine's main thread.
function earlyFeatures(left, right, recipe, Worker, os, url) {
  if (os.availableParallelism() < 4 || os.freemem() < 2 * 1024 ** 3 ||
      left.length > recipe.sampleRate * 600) return null;
  return new Promise(resolve => {
    const worker = new Worker(url, { workerData: { left, right, recipe } });
    worker.once('message', resolve);
    worker.once('error', () => resolve(null));
    worker.once('exit', () => resolve(null));
  }).catch(() => null);
}

async function derivedFeatures() {
  const banner = '// Autochart-derived code, AGPL-3.0-or-later; upstream pin ' + PIN + '\n';
  const stemSource = pinnedSource('engine/lib/onnx/melStems.mjs', 'f918aee1093c53f5c06e3e718304ecbd55b8d86c');
  let stems = replaceOnce(stemSource, 'manifest, session = null, device = "cpu", left, right, fullMel,',
    'manifest, session = null, device = "cpu", left, right, fullMel, yargFeatures = null,');
  stems = replaceOnce(stems,
    'const features = melStemsFeatures(left, right, featureFrames, recipe, inputGain);',
    `const early = await yargFeatures;
  const features = early instanceof Float32Array && early.length === 3 * recipe.inputBands * featureFrames
    ? early : melStemsFeatures(left, right, featureFrames, recipe, inputGain);`);
  await writeDerived('engine/lib/onnx/.yarg-stems-v4.mjs', banner + stems);
  await writeDerived('engine/lib/onnx/.yarg-features-v4.cjs', banner + `
const { parentPort, workerData: { left, right, recipe } } = require("node:worker_threads");
const { levelGain, melStemsFeatures } = require("./.yarg-stems-v4.mjs");
const frames = Math.max(recipe.window, Math.floor(left.length / recipe.hop) + 1);
const data = melStemsFeatures(left, right, frames, recipe, levelGain(left, right, recipe.targetRms));
parentPort.postMessage(data, [data.buffer]);
`);
  // Separation and CPU transcription use the same mel session over the same
  // mono buffer. Never substitute the rounded stem tables or a CPU result for
  // a WebGPU request. A padded or newly decoded input misses by identity.
  const melSource = pinnedSource('engine/lib/onnx/buildBeatMel.mjs', '46116a75407e7e70fdbd1203e758dc71d267cd71');
  const mel = replaceOnce(melSource, 'async function runMelGraph(session, mono) {', `
const mixMels = new WeakMap();
async function runMelGraph(session, mono) {
  const saved = mixMels.get(mono);
  if (saved?.session === session) return saved.output;
  const output = await computeMel(session, mono);
  mixMels.set(mono, { session, output });
  return output;
}
async function computeMel(session, mono) {`);
  await writeDerived('engine/lib/onnx/.yarg-mel-v4.mjs', banner + mel);
}

// Local derivative of the exact pinned AGPL-3.0-or-later Autochart CLI.
// The upstream checkout remains unchanged; one derived runner lives beside it
// so relative imports and upstream session caching retain their semantics.
async function writeDerived(relative, contents) {
  const file = contained(UPSTREAM, relative);
  try { if (await fsp.readFile(file, 'utf8') === contents) return file; } catch {}
  const temp = file + '.' + crypto.randomUUID();
  try {
    await fsp.writeFile(temp, contents, { flag: 'wx' });
    await fsp.rename(temp, file);
  } finally { await fsp.rm(temp, { force: true }); }
  return file;
}
async function derivedEncoderPipeline() {
  let pipeline = pinnedSource('engine/lib/onnx/pipeline.mjs', '85d227c2e07c2f1b1a37dc2b75aebb67262d9f82');
  const swap = (before, after) => { pipeline = replaceOnce(pipeline, before, after); };
  await derivedFeatures();
  swap('from "./melStems.mjs";', 'from "./.yarg-stems-v4.mjs";');
  swap('from "./buildBeatMel.mjs";', 'from "./.yarg-mel-v4.mjs";');
  swap('const fullMono = averageMono(left, right);', `
  const yargFeatures = earlyFeatures(left, right, recipe, Worker, os,
    new URL("./.yarg-features-v4.cjs", import.meta.url));
  const fullMono = averageMono(left, right);`);
  swap('const { mels } = await separateMelStems({', 'const { mels } = await separateMelStems({ yargFeatures,');
  // YARG only consumes the beat counters, never the editor's partial note lists.
  swap('const { eventCount, noteLines = [], decodeIssues = ZERO_DECODE_ISSUES } = contentOf(progress);',
    'const eventCount = 0, noteLines = [], decodeIssues = ZERO_DECODE_ISSUES;');
  // Fretformer 3 shares the audio state across difficulty-specific diffusion
  // runs. Keep exactly one CPU result inside this batch, never across workers.
  const helper = `
import { createHash } from "node:crypto";
import { Worker } from "node:worker_threads";
import os from "node:os";
${earlyFeatures.toString()}
let yargAudioCache = null;
async function yargEncodeAudio(sessions, mel, beats, channels, log) {
  const key = createHash("sha256").update(beats + ":" + channels + ":")
    .update(Buffer.from(mel.buffer, mel.byteOffset, mel.byteLength)).digest("hex");
  if (yargAudioCache?.session === sessions.audio && yargAudioCache.key === key) {
    if (log) log("YARG encoder context reused");
    return yargAudioCache.output;
  }
  yargAudioCache = null;
  const output = await encodeAudioOutputs(sessions, mel, beats, channels);
  yargAudioCache = { session: sessions.audio, key, output };
  return output;
}
`;
  swap('async function transcribeBeatDiffusion({', helper + 'async function transcribeBeatDiffusion({');
  const call = 'await encodeAudioOutputs(model.sessions, beatMel, nBeats, channelOrder.length);';
  swap('const { states: audioStates, encoded } = ' + call,
    'const { states: audioStates, encoded } = device === "cpu" && executionProvider === "cpu" && !inpaint && ' +
    'process.env.YARG_AUTOCHART_ENCODER_CACHE !== "0"\n' +
    '    ? await yargEncodeAudio(model.sessions, beatMel, nBeats, channelOrder.length, log)\n' +
    '    : ' + call);
  await writeDerived('engine/lib/onnx/.yarg-pipeline-v4.mjs',
    '// Autochart-derived code, AGPL-3.0-or-later; upstream pin ' + PIN + '\n' + pipeline);
  await writeDerived('engine/lib/onnx/.yarg-onnx-v4.cjs',
    'module.exports = { ...require("./index.cjs"), ...require("./.yarg-pipeline-v4.mjs") };\n');
}
async function batchEnginePath() {
  const original = pinnedSource('engine/bin/autochart-engine.cjs', '62d096039600f18391da69d400348225f5c610ad');
  const anchor = 'async function main() {\n  const [command, ...args] = process.argv.slice(2);';
  if (original.split(anchor).length !== 2) throw Error('Pinned batch entry point changed.');
  await derivedEncoderPipeline();
  let modified = original.replace(anchor, 'async function main(argv) {\n  const [command, ...args] = argv;')
    .replaceAll('require("../lib/onnx")', 'require("../lib/onnx/.yarg-onnx-v4.cjs")');
  // Reuse exactly the stereo downmix that decodeFullMono would request,
  // within the same job only. Beat detection keeps its own FFmpeg mono decode.
  modified = replaceOnce(modified, 'let fullMel = null;', 'let fullMel = null, yargMix = null;');
  modified = replaceOnce(modified, 'fullMel = out.fullMel;',
    'fullMel = out.fullMel; if (recipe.sampleRate === onnxLib.TRANSCRIBER_RATE) yargMix = out.fullMono;');
  modified = replaceOnce(modified, '\n  return { ...prepareOutput, melTables, demucsModel: recipe.model, songMapShown };',
    '\n  return { ...prepareOutput, melTables, yargMix, demucsModel: recipe.model, songMapShown };');
  modified = replaceOnce(modified, 'const fullMono = decodedMix || await decodeFullMono(onnxLib, audioPath);',
    'const fullMono = demucsStage.yargMix || decodedMix || await decodeFullMono(onnxLib, audioPath);');
  modified = replaceOnce(modified,
    'onDiffusion: (detail) => emit({ type: "beat_diffusion", stage: "transcription", ...detail }),',
    'onDiffusion: null,');
  const entry = modified.lastIndexOf('if (require.main === module) main().then(');
  if (entry < 0) throw Error('Pinned CLI entry point changed.');
  const runner = '// Autochart-derived code, AGPL-3.0-or-later; upstream pin ' + PIN + '\n' +
    modified.slice(0, entry).replace(/^#![^\n]*\n/, '') + `
// Called by the derived engine. The two models read the original mix and write
// to different directories. Normal generation reopens both published results.
async function prepareParallel(jobPath) {
  const job = JSON.parse(await fs.readFile(jobPath, 'utf8'));
  const lib = loadOnnxLibrary();
  const manifest = await lib.loadModelsManifest(ENGINE_ROOT, job);
  const device = await lib.resolveDevice(resolveOnnxDevice(job), lib.graphPath(manifest, 'transcriber-mel'));
  if (device === 'webgpu') {
    emit({ type: 'yarg_separate' });
    const timing = await onnxDetectBeats(job, jobPath);
    if (timing.executionProvider !== device) throw Error('Timing device changed.');
  }
  return { status: 'completed' };
}

async function yargBatch() {
  const input = require("node:readline").createInterface({ input: process.stdin, crlfDelay: Infinity });
  for await (const line of input) {
    const command = JSON.parse(line);
    const result = command.phase === "prepare"
      ? await prepareParallel(command.jobPath)
      : await main([command.phase, "--job", command.jobPath]);
    emit({ type: "yarg_batch_result", id: command.id, status: result?.status });
    if (result?.status !== "completed") return 1;
  }
  return 0;
}
yargBatch().then(shutdownAndExit, error => {
  emit({ type: "error", message: String(error.message || error) });
  return shutdownAndExit(1);
});
`;
  return writeDerived('engine/bin/.yarg-batch-v4.cjs', runner);
}
function startBatchEngine(script, ffmpeg) {
  const child = spawn(process.execPath, [script], { cwd: UPSTREAM, detached: false,
    env: { ...process.env, AUTOCHART_FFMPEG_PATH: ffmpeg }, stdio: ['pipe', 'pipe', 'pipe'] });
  children.add(child);
  let pending = null, failure = null, tail = '';
  function fail(error) {
    failure = error;
    if (pending) { const old = pending; pending = null; old.reject(error); }
  }
  child.on('error', fail);
  child.stdin.on('error', fail);
  child.stderr.on('data', data => { tail = (tail + data).slice(-8192); });
  const output = readline.createInterface({ input: child.stdout, crlfDelay: Infinity });
  output.on('line', line => {
    let event;
    try { event = JSON.parse(line); } catch { tail = (tail + line).slice(-8192); return; }
    if (event.type === 'yarg_batch_result') {
      if (!pending || pending.id !== event.id) {
        fail(Error('Mismatched batch completion.'));
        return;
      }
      const old = pending; pending = null;
      if (event.status === 'completed') old.resolve();
      else old.reject(Error('Batch difficulty failed.'));
    } else if (pending) {
      try { pending.onLine(line, event); } catch (error) { fail(error); }
    }
  });
  const exited = new Promise(resolve => child.on('close', code => {
    children.delete(child);
    fail(Error('Batch engine exited (' + code + '): ' + tail));
    resolve(code);
  }));
  return {
    run(jobPath, onLine, phase = "generate") {
      if (failure) return Promise.reject(failure);
      if (pending) return Promise.reject(Error('Batch engine already has an active job.'));
      return new Promise((resolve, reject) => {
        const id = crypto.randomUUID();
        pending = { id, onLine, resolve, reject };
        child.stdin.write(JSON.stringify({ id, jobPath, phase }) + '\n');
      });
    },
    async close() { child.stdin.end(); return exited; },
    async abort() { try { child.kill('SIGKILL'); } catch {} return exited; },
  };
}
async function prepareStems(script, ffmpeg, job, onLine) {
  const outputDir = contained(job.outputDir, 'separation');
  await fsp.mkdir(outputDir);
  const file = contained(outputDir, 'job.json');
  await fsp.writeFile(file, JSON.stringify({ ...job, outputDir, hardwareMode: 'webgpu' }));
  const helper = startBatchEngine(script, ffmpeg);
  try {
    await helper.run(file, onLine, 'prepare-demucs');
    if (await helper.close() !== 0) throw Error('Separation helper failed.');
    const result = await readJsonBounded(contained(outputDir, 'result.json'));
    if (result.jobId !== job.jobId || result.status !== 'completed' ||
        result.provenance?.runtime?.executionProvider !== 'webgpu') throw Error('Separation device changed.');
  } catch (error) {
    await helper.abort();
    throw error;
  }
}

// Drain both processes before generation, fallback or cache cleanup. Forward
// their combined progress instead of letting two independent stage clocks jump.
async function prepareTogether(engine, jobPath, separate, report) {
  let stems, error, split = false;
  const parts = { demucs: 0, timing: 0 };
  function observe(line, e) {
    if (e.type !== 'stage' || !Object.hasOwn(parts, e.stage)) return;
    if (e.status === 'completed') parts[e.stage] = 1;
    else if (Number.isFinite(e.progress)) parts[e.stage] = e.progress;
    report((parts.demucs + parts.timing) / 2);
  }
  try {
    await engine.run(jobPath, (line, event) => {
      if (!split && event.type === 'yarg_separate') {
        split = true;
        stems = separate(observe).catch(e => { error = e; });
      } else observe(line, event);
    }, 'prepare');
  } finally { await stems; }
  if (error) throw error;
  return split;
}

async function generationDirectories(outputDirectory, cacheDirectory) {
  async function prepare(directory) {
    await fsp.mkdir(directory, { recursive: true });
    if (!(await fsp.lstat(directory)).isDirectory()) throw Error('Unsafe inference cache directory.');
    return fsp.realpath(directory);
  }
  const workspace = await prepare(contained(outputDirectory, 'engine-work'));
  const persistent = typeof cacheDirectory === 'string' && path.isAbsolute(cacheDirectory);
  const cacheRoot = persistent ? await prepare(path.resolve(cacheDirectory)) : workspace;
  return { workspace, cacheRoot };
}
// The CLI can persist a failure and exit nonzero before its runtime fallback fires.
async function runIsolated(job, jobPath, launch, onFallback) {
  for (;;) {
    const failure = await launch().then(() => null, error => error);
    let result;
    try {
      result = JSON.parse(await fsp.readFile(contained(job.outputDir, 'result.json'), 'utf8'));
    } catch (error) {
      throw failure || error;
    }
    const message = result.error?.message || result.error;
    if (job.hardwareMode !== 'auto' || result.jobId !== job.jobId ||
        result.status !== 'failed' || !/\bWebGPU\b/i.test(message)) {
      if (failure && result.status !== 'failed') throw failure;
      return result;
    }

    // Start a fresh process without the invalid GPU device. Keep the original seed,
    // source chart and preprocessing, but never accept the previous attempt's result.
    onFallback();
    job.hardwareMode = 'cpu';
    job.requestedHardwareMode = 'auto';
    await fsp.rm(contained(job.outputDir, 'result.json'));
    await fsp.writeFile(jobPath, JSON.stringify(job));
  }
}

async function generate(p) {
  let sourceChart = null;
  if (p.sourceChartPath != null) {
    const file = contained(p.outputDirectory, 'source-timing.chart');
    if (path.resolve(p.sourceChartPath) !== file) throw Error('Imported timing must be a host-owned chart snapshot.');
    const stat = await fsp.lstat(file);
    if (!stat.isFile() || stat.size > MAX_CHART_BYTES) throw Error('Invalid imported timing snapshot.');
    const data = await fsp.readFile(file);
    const parts = blocks(data.toString('utf8'));
    if (!parts.has('Song') || !parts.has('SyncTrack')) throw Error('Imported timing has no tempo map.');
    sourceChart = { data, sha256: crypto.createHash('sha256').update(data).digest('hex') };
  }
  const { pin, engine, component, required } = await prepareGenerationModel(p);
  const generator = engine.generators.find(g => g.id === p.modelId && supportedModel(g));
  if (!generator) throw Error('Selected model does not support generation from audio.');
  const options = p.options;
  if (!Array.isArray(options.Instruments) || options.Instruments.length !== 1 || options.Instruments[0] !== 'five-fret-guitar')
    throw Error('Autochart only generates five-fret lead guitar.');
  if (!Array.isArray(options.Difficulties) || !options.Difficulties.length ||
      options.Difficulties.some(d => !generator.capabilities.difficulties.includes(d))) throw Error('Unsupported difficulty.');
  if (!['auto', 'cpu', 'webgpu', 'cuda'].includes(options.Device)) throw Error('Unsupported device.');
  if (!fs.existsSync(p.audioPath)) throw Error('Input audio missing.');
  for (const difficulty of options.Difficulties) resolveGeneration(options, generator, difficulty);
  const all = new Map();
  const review = options.Autochart?.AutoByDifficulty && !options.Autochart.SkipPhraseReview;
  let reviewGrid;
  const nativeTracks = new Map();
  const coverage = Object.create(null);
  const { workspace, cacheRoot } = await generationDirectories(p.outputDirectory, p.cacheDirectory);
  const digest = await hashFile(p.audioPath);
  const runtime = JSON.parse(await fsp.readFile(path.join(ROOT, 'node_modules', 'onnxruntime-node', 'package.json'), 'utf8')).version;
  // Scope by source bytes, exact model catalog, pinned engine, runtime and adapter implementation.
  // Timing and mel-table cache entries use upstream's own setting-specific keys within this scope.
  const inferenceScope = worker => hashText(JSON.stringify(['inference-cache-v1', pin, engine.engineVersion, component, digest,
    process.platform, process.arch, process.versions.node, runtime, p.ffmpegPath || 'ffmpeg',
    worker]));
  const scope = inferenceScope(await hashFile(__filename));
  // 0.12.0 and 0.11.0 used the same predictions and preprocessing. Retain all other
  // input, engine, device, model and checksum checks when upgrading.
  const previousScopes = [
    '847f8f98979f414a85c0641bfb27de7ae976ce94b498b84bddf3e38d7d092342', // 0.12.0
    '842856ff0e8f22434ad37375450af09d3cc6e884f9cf3eed3b6ff965ba7a0c02', // 0.11.0
  ].map(inferenceScope);
  // Older Fretformer 3 workers stored identical mel tables and detector
  // results, but their chart receipts did not always include the beat grid.
  const previousFeatures = [...previousScopes, ...[
    'd34a1aa4a4958d4f9bf6236076cfb133a2f9bc1007f2ef372f1760bcc7e710db', // 0.10.0
    '6452bb91954650cfa2f1018a1bd69b1379fbed82975590d3e060dc7ead217958', // 0.9.0
    '9ade1e41269398f712f0fe384d68f8d6db986b2ecab2b25fdaf176522c54b103', // 0.8.2
    'c98855c5bbe5acf4be432750692925d50f5c56c070494cae8b3ba648110e08af', // 0.8.1
    '0893ff30dac54f0feb28596fe234440452cc317d595876216ef4ce0d13c90f63', // 0.8.0
  ].map(inferenceScope)];
  const charts = contained(cacheRoot, 'charts');
  await fsp.mkdir(charts, { recursive: true });
  // An exact chart hit uses neither weights nor mel tables. Defer reading
  // them until the first miss, before starting any inference in this job.
  let cache, demucsWorkspace, timingWorkspace;
  let hardwareMode = options.Device;
  if (hardwareMode === 'auto' && !process.env.AUTOCHART_ONNX_TRANSCRIBER_DEVICE && softwareOnlyLinux())
    hardwareMode = 'cpu';
  let batch = null, announcedCpu = false;
  async function openCache() {
    cache = await openPreprocessingCache(cacheRoot, scope, previousFeatures);
    if (cache.reusable) progress('Reusing verified inference preprocessing');
    const safety = require(path.join(UPSTREAM, 'electron/demucsWorkspace.cjs'));
    demucsWorkspace = await safety.resolveDemucsWorkspace(cache.directory, digest, generator.separation?.stemSet || 'demucs_default');
    timingWorkspace = await safety.resolveTimingWorkspace(cache.directory, digest);
  }
  function makeJob(difficulty, out, resolved) {
    return { schemaVersion: 1, jobId: request.id + '-' + difficulty, generatorId: generator.id,
      generator, engineVersion: engine.engineVersion, audioPath: p.audioPath, audioSha256: digest,
      originalAudioSha256: digest, outputDir: out, cacheDir: cache.directory,
      demucsWorkspace, timingWorkspace, title: p.track.Title,
      metadata: { title: p.track.Title, artist: p.track.Artist, charter: 'Autochart' }, difficulty,
      hardwareMode, sourceTransform: { kind: 'original', leadInSilenceSeconds: 0 },
      generation: { resolved },
      engine: { modelsFolder: p.modelRoot }, createdAt: Date.now() };
  }

  async function loadAudio() {
    if (!cache) await openCache();
    const file = contained(cache.directory, path.join(path.relative(cache.directory, demucsWorkspace),
      'stems_mel_stems', 'audio_' + digest, 'mel-tables.bin'));
    const stat = await fsp.lstat(file);
    if (!stat.isFile() || stat.size > 64 * 1024 * 1024) return null;
    return phraseAudio(await fsp.readFile(file));
  }

  async function retryPhrase({ level, startTick, endTick }) {
    if (Object.values(coverage).every(entry => entry.cached)) await verifyGenerationModel(p, required);
    const out = contained(workspace, 'phrase-' + crypto.randomUUID());
    await fsp.mkdir(out);
    const resolved = resolveGeneration(options, generator, level);
    const job = makeJob(level, out, resolved);
    job.jobId += '-phrase';
    // Only this take's original prediction supplies the model context.
    // Profile simplification would change what the model sees around the gap.
    const input = new Map(reviewGrid);
    input.set(trackName(level), nativeTracks.get(level));
    const sections = ['Song', 'SyncTrack', 'Events', trackName(level)];
    job.inpaint = {
      chartText: sections.filter(k => input.has(k)).map(k => '[' + k + ']\n{' + input.get(k) + '}\n').join('\n'),
      difficulty: level, regions: [{ startTick, endTick }], tries: 1, seed: (resolved.seed + 1) % 2147483647
    };
    const jobPath = contained(out, 'job.json');
    await fsp.writeFile(jobPath, JSON.stringify(job));
    let lastUpdate = 0;
    await run(process.execPath, [path.join(UPSTREAM, 'engine/bin/autochart-engine.cjs'), 'generate', '--job', jobPath],
      UPSTREAM, line => {
        try {
          const event = JSON.parse(line);
          if (event.type === 'inpaint_progress' && event.total > 0 && Date.now() - lastUpdate >= 500) {
            lastUpdate = Date.now();
            progress('Checking ' + level + ' passage (' + event.done + '/' + event.total + ' beats)', 0.98);
          }
        } catch {}
      }, { AUTOCHART_FFMPEG_PATH: p.ffmpegPath || 'ffmpeg' });
    const result = await readJsonBounded(contained(out, 'result.json'), MAX_CHART_BYTES);
    if (result.status !== 'completed' || result.jobId !== job.jobId) throw Error('Incomplete phrase retry.');
    const file = contained(out, 'chart/notes.chart');
    const stat = await fsp.lstat(file);
    if (!stat.isFile() || stat.size > MAX_CHART_BYTES) throw Error('Invalid retry chart.');
    return blocks(await fsp.readFile(file, 'utf8'));
  }
  const tryBatch = ['cpu', 'auto', 'webgpu'].includes(options.Device) && process.env.YARG_AUTOCHART_BATCH !== '0';
  let checkpoints;
  try {
  for (const [index, difficulty] of options.Difficulties.entries()) {
    const resolved = importedTiming(resolveGeneration(options, generator, difficulty), sourceChart);
    const keyFor = version => hashText(JSON.stringify([version, p.requestedDevice || options.Device, resolved,
      p.track.Title, p.track.Artist, sourceChart?.sha256 || null]));
    const chartKey = keyFor(scope);
    let cached = await readCachedChart(charts, chartKey, difficulty);
    for (const previous of previousScopes) {
      if (cached) break;
      cached = await readCachedChart(charts, keyFor(previous), difficulty);
    }
    let { parts, beatTimes } = cached || {};
    if (!parts) {
    if (!cache) {
      await verifyGenerationModel(p, required);
      await openCache();
      if (cacheRoot !== workspace) checkpoints = preprocessingCheckpoints(cache);
    }
    const out = contained(workspace, difficulty);
    await fsp.rm(out, { recursive: true, force: true });
    await fsp.mkdir(out, { recursive: true });
    const job = makeJob(difficulty, out, resolved);
    if (sourceChart) {
      const directory = contained(out, 'source_chart');
      await fsp.mkdir(directory);
      const chartPath = contained(directory, 'notes.chart');
      await fsp.writeFile(chartPath, sourceChart.data);
      job.sourceChart = { path: chartPath, sha256: sourceChart.sha256 };
    }
    const jobPath = contained(out, 'job.json');
    await fsp.writeFile(jobPath, JSON.stringify(job));
    let lastPartial = 0, transcriptionDevice = '', parallel = false, preparing = false;
    const onLine = (line, parsed) => { try {
      const event = parsed || JSON.parse(line);
      if (event.type === 'stage' && event.stage === 'transcription' && event.device)
        transcriptionDevice = ' (' + providerLabel(event.device) + ')';
      if (parallel && event.type === 'stage' &&
          (['queued', 'audio'].includes(event.stage) || event.cacheHit)) return;
      checkpoints?.observe(event);
      if (options.Device === 'auto' && !announcedCpu && autoResolvedToCpu(event, process.env.AUTOCHART_ONNX_TRANSCRIBER_DEVICE)) {
        announcedCpu = true;
        // Commit all future processes (fallback, later levels and phrase review)
        // to CPU before telling the host it can leave this worker running.
        hardwareMode = 'cpu';
        emit({ type: 'progress', stage: 'Auto selected CPU', remainingDevice: 'cpu',
          fraction: index / options.Difficulties.length });
      }
      if (event.type === 'log' && event.message === 'YARG encoder context reused') {
        progress(difficulty + ': reusing encoder context', index / options.Difficulties.length);
        return;
      }
      if (event.type === 'runtime_fallback') {
        progress(difficulty + ': ' + String(event.from || 'GPU') + ' → CPU (runtime fallback)', index / options.Difficulties.length);
        return;
      }
      if (event.type === 'partial_chart' && Number.isFinite(event.committedBeats) && event.totalBeats > 0 && Date.now() - lastPartial >= 500) {
        lastPartial = Date.now();
        const fraction = Math.max(0, Math.min(1, event.committedBeats / event.totalBeats));
        progress(difficulty + ': transcription' + transcriptionDevice + ' ' + Math.round(fraction * 100) + '%', (index + fraction) / options.Difficulties.length);
        return;
      }
      if (event.type === 'stage') progress(difficulty + ': ' + (event.stage || event.type) +
        (event.device ? ' (' + event.device + ')' : '') + (event.cacheHit ? ' [cached]' : '') +
        (Number.isFinite(event.progress) ? ' ' + Math.round(event.progress * 100) + '%' : ''), index / options.Difficulties.length);
    } catch {} };
    if (tryBatch && batch !== false) {
      try {
        if (!batch) {
          const script = await batchEnginePath();
          const ffmpeg = p.ffmpegPath || 'ffmpeg';
          batch = startBatchEngine(script, ffmpeg);
          if (overlapFor(p, cache, hardwareMode)) {
            preparing = true;
            parallel = await prepareTogether(batch, jobPath,
              observe => prepareStems(script, ffmpeg, job, observe),
              fraction => progress(difficulty + ': analysis (WebGPU) ' + Math.round(fraction * 100) + '%',
                index / options.Difficulties.length));
            if (parallel) await sealPreprocessingCache(cache);
            preparing = false;
          }
        }
        await batch.run(jobPath, onLine);
      } catch (error) {
        if (batch) await batch.abort();
        batch = false;
        if (preparing) {
          // Both helpers have stopped. No receipt was sealed before they
          // succeeded together, so reopening discards the incomplete attempt.
          await openCache();
          if (cacheRoot !== workspace) checkpoints = preprocessingCheckpoints(cache);
        }
        if (hardwareMode !== job.hardwareMode) {
          job.hardwareMode = hardwareMode;
          await fsp.writeFile(jobPath, JSON.stringify(job));
        }
        progress(preparing ? 'Retrying analysis sequentially' : 'Batch engine unavailable; using isolated engine');
      }
    }
    const result = batch
      ? JSON.parse(await fsp.readFile(contained(out, 'result.json'), 'utf8'))
      : await runIsolated(job, jobPath, () => run(process.execPath,
          [path.join(UPSTREAM, 'engine/bin/autochart-engine.cjs'), 'generate', '--job', jobPath], UPSTREAM,
          onLine, { AUTOCHART_FFMPEG_PATH: p.ffmpegPath || 'ffmpeg' }), () => {
          hardwareMode = 'cpu';
          progress(difficulty + ': WebGPU failed, retrying on CPU', index / options.Difficulties.length);
        });
    if (result.status !== 'completed') throw Error(result.error?.message || result.error || 'Autochart did not complete.');
    if (batch && job.hardwareMode !== 'cpu' && !reusableAutoSession(result.provenance?.runtime)) {
      const single = batch;
      batch = false;
      if (await single.close() !== 0) throw Error('Auto engine did not exit successfully.');
    }
    const metrics = result.metrics || {};
    coverage[difficulty] = {
      audioSeconds: metrics.timing?.audioDuration ?? null,
      modelBeats: metrics.tokenStats?.n_beats ?? null,
      timingBeats: metrics.timing?.nBeats ?? null,
      tokens: metrics.tokenStats?.n_tokens ?? null,
      provider: result.provenance?.runtime?.executionProvider ?? null,
      chartedUntilSeconds: metrics.chartValidation?.charted_until_seconds ?? null,
      warnings: metrics.chartValidation?.warnings || []
    };
    for (const warning of coverage[difficulty].warnings)
      progress(difficulty + ': model coverage warning: ' + warning, (index + 0.98) / options.Difficulties.length);
    const chartPath = result.chartPath;
    if (typeof chartPath !== 'string' || !path.resolve(chartPath).startsWith(path.resolve(out) + path.sep)) throw Error('Engine chart path escaped job.');
    const safeChart = contained(out, path.relative(out, path.resolve(chartPath)));
    const chartText = await fsp.readFile(safeChart, 'utf8');
    parts = blocks(chartText);
    const expectedTrack = trackName(difficulty);
    if (!parts.has('Song') || !parts.has('SyncTrack') || !parts.has(expectedTrack))
      throw Error('Engine omitted required chart sections.');
    if (!sourceChart) {
      const timing = await readJsonBounded(contained(out, 'timing.json'), MAX_CHART_BYTES);
      if (timing.audioSha256 !== digest || timing.timingMode !== (resolved.timingSmoothing.enabled ? 'smoothed' : 'raw') ||
          !Array.isArray(timing.beatTimes) || timing.beatTimes.length < 2)
        throw Error('Timing does not match the generated audio and settings.');
      beatTimes = timing.beatTimes;
    }
    await checkpoints?.drain();
    await sealPreprocessingCache(cache);
    await saveCachedChart(charts, chartKey, chartText, beatTimes);
    } else {
      coverage[difficulty] = { cached: true };
      progress(difficulty + ': reused verified chart', index / options.Difficulties.length);
    }
    const name = trackName(difficulty);
    if (!parts.has(name)) throw Error('Engine omitted requested difficulty.');
    // Keep profiles independent from the export precision. Both settings
    // reuse the same raw inference on a cold run or an exact cache hit.
    const track = options.Autochart?.AutoByDifficulty
      ? applyDifficultyProfile(parts.get(name), difficulty, parts) : parts.get(name);
    if (review && !reviewGrid) {
      reviewGrid = new Map();
      for (const k of ['Song', 'SyncTrack', 'Events']) if (parts.has(k)) reviewGrid.set(k, parts.get(k));
      // Run the same tests for both smoothed export modes.
      if (!sourceChart) alignGeneratedGrid(reviewGrid, beatTimes);
    }
    if (!sourceChart && (options.Autochart?.PreciseTiming || !resolved.timingSmoothing.enabled))
      alignGeneratedGrid(parts, beatTimes);
    if (!all.size) for (const key of ['Song', 'SyncTrack', 'Events']) if (parts.has(key)) all.set(key, parts.get(key));
    const offset = song => Number(song?.match(/^\s*Offset\s*=\s*([^\r\n]+)/m)?.[1] ?? 0);
    if (all.get('SyncTrack') !== parts.get('SyncTrack') || offset(all.get('Song')) !== offset(parts.get('Song')))
      throw Error('Difficulties have inconsistent timing; refusing to merge.');
    all.set(name, track);
    if (review) {
      nativeTracks.set(difficulty, parts.get(name));
      reviewGrid.set(name, track);
    }
    if (!review || index + 1 < options.Difficulties.length)
      progress(difficulty + ': completed', (index + 1) / options.Difficulties.length);
  }
  } finally {
    await checkpoints?.drain();
    if (batch && await batch.close() !== 0) throw Error('Batch engine did not exit successfully.');
  }
  if (!all.has('Song') || !all.has('SyncTrack')) throw Error('Invalid chart sections.');
  if (review) {
    try {
      await reviewPhrases(reviewGrid, options.Difficulties, p.phraseActivity || {}, coverage, charts,
        hashText(JSON.stringify([scope, [...nativeTracks]])), loadAudio, retryPhrase, message => progress(message, 0.98));
    } catch {
      // A failed optional check must not discard completed tracks.
      progress('Phrase check unavailable. Retaining original passage.', 0.99);
    }
    for (const d of options.Difficulties) all.set(trackName(d), reviewGrid.get(trackName(d)));
    progress(options.Difficulties.at(-1) + ': completed', 1);
  }
  all.set('Song', all.get('Song').replace(/^\s*(MusicStream|GuitarStream|BassStream|RhythmStream|DrumStream)\s*=.*$/gm, '') + '\n  MusicStream = "song.ogg"\n');
  const output = contained(p.outputDirectory, 'notes.chart');
  await fsp.writeFile(output, [...all].map(([name, body]) => `[${name}]\n{${body}}\n`).join('\n'));
  // The optional host-managed cache is separate from the publishable song.
  await fsp.rm(workspace, { recursive: true, force: true });
  return { chartPath: 'notes.chart', format: 'chart', modelRevision: p.modelRevision, coverage };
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
module.exports = { softwareOnlyLinux, graphicsBudget, canOverlap, prepareTogether, readGuitarTrack, easeChordRuns, phraseGaps, phraseAudio, inspectGap, acceptFill, reviewPhrases, alignGeneratedGrid, applyDifficultyProfile, runIsolated, contained, generationDirectories, blocks, resolveGeneration, importedTiming, openPreprocessingCache, sealPreprocessingCache, preprocessingCheckpoints, reusableAutoSession, autoResolvedToCpu, readCachedChart, saveCachedChart, selectedComponentCatalog, supportedModel, requiredComponents, batchEnginePath };
