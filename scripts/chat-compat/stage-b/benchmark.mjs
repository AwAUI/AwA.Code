// Run only against prepared Stage B profiles. AwAUI input is restricted to our window.
import assert from 'node:assert/strict';
import { spawn, execFile as execFileCallback } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { readFile, unlink, writeFile } from 'node:fs/promises';
import { once } from 'node:events';
import { performance } from 'node:perf_hooks';
import { basename, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';

const exec = promisify(execFileCallback);
const [rootArg, desktopArg, outArg, rowsText = '2048', cyclesText = '8', ...flags] = process.argv.slice(2);
assert.ok(rootArg && desktopArg && outArg && flags.every(flag => ['--verify-windowed', '--desktop-memory', '--scroll-series'].includes(flag)),
  'Usage: node benchmark.mjs <prepared-root> <probe desktop> <new-report.json> [rows] [cycles] [--verify-windowed] [--desktop-memory] [--scroll-series]');
const scrollSeries = flags.includes('--scroll-series');
const verify = flags.includes('--verify-windowed');
const profileMemory = flags.includes('--desktop-memory');
const root = resolve(rootArg);
const desktop = resolve(desktopArg);
const rows = Number(rowsText);
const cycles = Number(cyclesText);
assert.ok(Number.isInteger(rows) && rows >= 100 && rows <= 3000 && Number.isInteger(cycles) && cycles >= 2 && cycles <= 64);
assert.ok(process.platform === 'darwin' && process.arch === 'arm64' && basename(root).startsWith('awa-chat-stage-b-'));
const lock = JSON.parse(await readFile(new URL('../codex.lock.json', import.meta.url), 'utf8'));
const archiveSha256 = (await readFile(join(root, 'isolated-chat-stage-b'), 'utf8')).trim();
assert.equal(archiveSha256, lock.archive.sha256);
const prior = await processes();
const webkitBefore = new Set(prior.filter(isWebKit).map(x => x.pid));
const manifest = JSON.parse(await readFile(join(root, 'bundle', 'manifest.json'), 'utf8'));
const report = { arch: process.arch, platform: process.platform, os: (await exec('/usr/bin/sw_vers', ['-productVersion'])).stdout.trim(), archiveSha256, rows, cycles,
  bridgeSha256: await sha256(join(root, 'bundle', 'bridge.mjs')), desktopSha256: await sha256(desktop),
  referenceCommit: manifest.source.commit, samples: [], list: [] };
assert.equal(manifest.experimentalProbe, 'chat-stage-b');
assert.equal(manifest.source.commit, lock.reference.commit);
const marker = join(root, 'extensions', 'fixture', 'benchmark-rows');
await writeFile(marker, String(rows), { flag: 'wx' });
const child = spawn(process.execPath, [fileURLToPath(new URL('./launch.mjs', import.meta.url)), root, desktop, '--agent', '--fixture-controls'],
  { stdio: ['ignore', 'pipe', 'pipe'] });
const closed = once(child, 'close');
let appPid;
let session;
let exit = false;
const stop = () => child.kill('SIGTERM');
process.once('SIGINT', stop);
process.once('SIGTERM', stop);
child.on('close', () => { exit = true; });
child.stdout.on('data', data => {
  const m = /Isolated Sessions window PID: (\d+)/.exec(String(data));
  if (m) appPid = Number(m[1]);
});
// Consume output without persisting payloads or setup paths.
child.stderr.resume();
const started = performance.now();
try {
  await until(async () => {
    if (exit) throw new Error('Probe desktop exited before automation connected');
    if (!appPid) return false;
    const reply = await cli(['sessions']);
    session = reply.sessions.find(s => s.pid === appPid)?.session;
    return !!session;
  }, 30_000, 'probe window');
  const test = '[aria-label="Provider: Test sessions"]';
  const newSession = '[aria-label="New session"]';
  const codexClose = '[aria-label="关闭 Codex"]';
  // Keep the cold catalog startup outside the timed sequence.
  if (scrollSeries) {
    await delay(4500);
    // A cold host may not have supplied the catalog on the first request.
    // Retry discovery through this window's normal toolbar before timing.
    const refresh = '[aria-label="Refresh sessions"]';
    if (!await present(test) && await present(refresh)) {
      await replay([{ op: 'click', target: refresh }]);
      report.catalogRetried = true;
    }
  }
  await until(() => present(test), 45_000, 'probe catalog');
  // Let the normal five-second post-startup trim run before measuring the idle floor.
  if (profileMemory) await delay(6500);
  const initial = await cli(['metrics', '--session', session]);
  report.initialMetrics = initial.metrics;
  await sample('idle-before-webview');
  for (let i = 1; i <= cycles; i++) {
    await replay([{ op: 'click', target: newSession }, { op: 'wait', target: codexClose }]);
    await until(() => present('native-view-host'), 8_000, 'native editor WebView');
    await delay(350);
    await sample('open', i);
    await replay([{ op: 'click', target: codexClose }]);
    await until(async () => !await present('native-view-host'), 5_000, 'editor WebView removed');
    await delay(450);
    await sample('closed', i);
  }
  await delay(4000);
  await sample('closed-quiescent', cycles);
  if (profileMemory) {
    await delay(26000);
    await sample('closed-30s', cycles);
  }
  await replay([{ op: 'click', target: test }]);
  const tree = '.wb-secondary-view-sessions .wb-tree';
  for (let i = 1; i <= 3; i++) {
    const label = `[aria-label="Open session: Benchmark ${i} session 0001"]`;
    const before = performance.now();
    const creation = await replay([{ op: 'click', target: newSession }, { op: 'wait', target: label }]);
    const elapsed = performance.now() - before;
    const rss = await sample('large-list', i);
    // Use fixed deltas in both directions. Event replay captures native frame totals, not RPC wall time.
    const steps = Array.from({ length: 12 }, (_, j) => ({ op: 'scroll', target: tree, deltaY: j < 6 ? -360 : 360 }));
    const scroll = await replay(steps);
    const scrollRuns = scrollSeries ? [scroll] : undefined;
    if (scrollRuns) {
      for (let pass = 1; pass < 5; pass++) scrollRuns.push(await replay(steps));
      assert.ok(scrollRuns.every(run => run.frames > 0), 'Missing scroll frame samples');
    }
    const metrics = (await cli(['metrics', '--session', session])).metrics;
    report.list.push({ iteration: i, actionWallMs: elapsed, creation, scroll, scrollRuns, treeWorkingSetRssKiB: rss.desktopTreeRssKiB, memory: metrics?.memory });
  }
  if (verify) {
    const label = `Benchmark 3 session ${String(rows).padStart(4, '0')}`;
    const last = `[aria-label="Open session: ${label}"]`;
    assert.ok(!await present(last), 'The tail row must not be mounted at the top');
    const steps = Array.from({ length: Math.ceil(rows * 22 / 4000) + 2 }, () => ({ op: 'scroll', target: tree, deltaY: -4000 }));
    await replay([...steps, { op: 'wait', target: last }]);
    const close = `[aria-label="关闭 ${label}"]`;
    for (let i = 0; i < 2; i++) {
      await replay([{ op: 'click', target: last }, { op: 'wait', target: close }]);
      await until(() => present('native-view-host'), 8_000, 'fixture WebView');
      await replay([{ op: 'click', target: close }]);
      await until(async () => !await present('native-view-host'), 5_000, 'fixture WebView removed');
    }
    await replay([...steps.map(step => ({ ...step, deltaY: 4000 })), { op: 'wait', target: '[aria-label="Open session: Benchmark 3 session 0001"]' }]);
    report.windowedTailOpenCloseReopen = true;
  }
  report.outcome = 'completed';
} catch (error) {
  report.outcome = 'incomplete';
  report.error = error.message;
  console.error(error.message);
  process.exitCode = 1;
} finally {
  stop();
  await closed;
  process.removeListener('SIGINT', stop);
  process.removeListener('SIGTERM', stop);
  await unlink(marker);
  const after = await processes();
  report.webkitCandidatesGoneAfterAppExit = [...new Set(report.samples.flatMap(x => x.webkitCandidates.map(p => p.pid)))].filter(pid => !after.some(p => p.pid === pid));
  report.elapsedSeconds = (performance.now() - started) / 1000;
  await writeFile(outArg, JSON.stringify(report, null, 2) + '\n', { flag: 'wx' });
}

async function cli(args) {
  try { return JSON.parse((await exec('awaui', ['debug', ...args, '--json'], { timeout: 30000 })).stdout); }
  catch (error) {
    const text = error.stdout?.toString();
    if (text) return JSON.parse(text);
    throw error;
  }
}

async function present(selector) {
  const snapshot = await cli(['snapshot', selector, '--session', session]);
  return !snapshot.error && snapshot.nodes?.length > 0;
}

async function replay(steps) {
  const file = join(root, 'benchmark-replay.json');
  await writeFile(file, JSON.stringify({ steps }));
  const answer = await cli(['replay', file, '--session', session, '--timeout', '22000']);
  assert.ok(answer.result?.passed, answer.error ?? 'Benchmark replay failed');
  const { frames, p95Ms, maxMs, droppedFrames } = answer.result;
  return { frames, p95Ms, maxMs, droppedFrames };
}

async function until(predicate, timeout, label) {
  const end = performance.now() + timeout;
  do {
    if (await predicate()) return;
    await delay(100);
  } while (performance.now() < end);
  throw new Error(`Timed out waiting for ${label}`);
}

async function sha256(file) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(file)) hash.update(chunk);
  return hash.digest('hex');
}

async function processes() {
  const { stdout } = await exec('/bin/ps', ['-axo', 'pid=,ppid=,rss=,comm=']);
  return stdout.split('\n').flatMap(row => {
    const match = /^\s*(\d+)\s+(\d+)\s+(\d+)\s+(.+)$/.exec(row);
    return match ? [{ pid: Number(match[1]), ppid: Number(match[2]), rssKiB: Number(match[3]), name: match[4].split('/').at(-1) }] : [];
  });
}

function isWebKit(p) { return /^com\.apple\.WebKit\.(?:WebContent|Networking|GPU)(?:\.Development)?$/.test(p.name); }

async function sample(phase, cycle) {
  const all = await processes();
  const descendants = new Set([appPid]);
  for (let size = -1; size !== descendants.size;) {
    size = descendants.size;
    for (const p of all) if (descendants.has(p.ppid)) descendants.add(p.pid);
  }
  const tree = all.filter(p => descendants.has(p.pid));
  const sample = { phase, cycle, desktopRssKiB: tree.find(p => p.pid === appPid)?.rssKiB ?? null,
    desktopTreeRssKiB: tree.reduce((sum, p) => sum + p.rssKiB, 0), children: tree.filter(p => p.pid !== appPid).map(({ name, rssKiB }) => ({ name, rssKiB })),
    webkitCandidates: all.filter(p => isWebKit(p) && !webkitBefore.has(p.pid) && !descendants.has(p.pid)).map(({ pid, name, rssKiB }) => ({ pid, name, rssKiB })) };
  if (profileMemory && phase !== 'large-list' && (phase !== 'open' || cycle === 1)) {
    assert.ok(sample.desktopRssKiB, 'Desktop no longer running');
    sample.desktopMemory = (await cli(['metrics', '--session', session])).metrics.memory;
    if (phase !== 'closed' || cycle === cycles || (cycle & (cycle - 1)) === 0) {
      // Query our desktop PID only. Do not persist vmmap output (paths, addresses, module names).
      const { stdout } = await exec('/usr/bin/vmmap', ['-summary', String(appPid)], { timeout: 8000 });
      const match = /^Physical footprint:\s*([\d.]+)([KMGT])\b/m.exec(stdout);
      assert.ok(match, 'vmmap did not return a physical footprint for the Stage B desktop');
      sample.desktopFootprintKiB = Math.round(Number(match[1]) * 1024 ** 'KMGT'.indexOf(match[2]));
    }
  }
  report.samples.push(sample);
  return sample;
}
