// Run only with an explicitly selected test mode and the original, hash-locked VSIX.
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { mkdir, mkdtemp, readFile, realpath, rm, stat, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';
import { once } from 'node:events';
import responseFixture from './stage-b/fixture/responses-fixture.cjs';

const here = dirname(fileURLToPath(import.meta.url));
const lock = JSON.parse(await readFile(join(here, 'codex.lock.json'), 'utf8'));
const [mode, vsixPath, reportPath] = process.argv.slice(2);
assert.ok(['contract', 'fixture', 'responses'].includes(mode) && vsixPath && reportPath,
  'Usage: node scripts/chat-compat/reference.mjs contract|fixture|responses <original.vsix> <new-report.json>');
assert.ok(process.platform === 'darwin' && process.arch === 'arm64', 'Only darwin-arm64 is locked');
const archive = await realpath(vsixPath);
assert.equal((await stat(archive)).size, lock.archive.bytes, 'VSIX size differs from the lock');
const sha256 = createHash('sha256');
for await (const chunk of createReadStream(archive)) sha256.update(chunk);
assert.equal(sha256.digest('hex'), lock.archive.sha256, 'VSIX hash differs from the lock');

const app = resolve(process.env.AWA_CHAT_VSCODE_APP ?? '/Applications/Visual Studio Code.app');
const product = JSON.parse(await readFile(join(app, 'Contents', 'Resources', 'app', 'product.json'), 'utf8'));
assert.equal(product.commit, lock.reference.commit, 'Wrong VS Code commit');
assert.equal(product.version, lock.reference.version, 'Wrong VS Code version');
const endpointText = process.env.AWA_CHAT_RESPONSES_URL;
assert.ok(mode !== 'responses' || (endpointText && URL.canParse(endpointText)), 'Set an explicit AWA_CHAT_RESPONSES_URL');
const endpoint = mode === 'responses' ? new URL(endpointText) : undefined;
const upstreamKey = mode === 'responses' ? process.env.AWA_CHAT_RESPONSES_KEY : undefined;
const model = mode === 'responses' ? process.env.AWA_CHAT_RESPONSES_MODEL : undefined;
if (endpoint) {
  assert.ok(endpoint.protocol === 'https:' && endpoint.pathname.endsWith('/responses') && !endpoint.username && !endpoint.password && !endpoint.search && !endpoint.hash,
    'Use a dedicated HTTPS Responses endpoint without URL credentials, query, or fragment');
  assert.ok(upstreamKey && model, 'Explicit AWA_CHAT_RESPONSES_KEY and AWA_CHAT_RESPONSES_MODEL are required');
}
const fixtureText = 'AWA_PROXY_FIXTURE_OK';
const dir = await mkdtemp(join(tmpdir(), 'awa-chat-a-'));
const profile = join(dir, 'profile');
const extensions = join(dir, 'extensions');
const workspace = join(dir, 'workspace');
const codexHome = join(dir, 'codex-home');
const counters = { authenticatedRequests: 0, rejectedRequests: 0, completedStreams: 0, failedRequests: 0 };
const codexKey = randomBytes(32).toString('hex');
const probeKey = randomBytes(32).toString('hex');
const server = createServer(handleRequest);
let child;
let exit;
let interrupted = false;
let outcome = 'failed';
let events = [];
const interrupt = () => { interrupted = true; };
process.on('SIGINT', interrupt);
process.on('SIGTERM', interrupt);
const routes = new Set(['/v1/responses', '/responses', '//responses']);
const port = await start();
const loopback = `http://127.0.0.1:${port}`;
const passthrough = ['PATH', 'HOME', 'USER', 'LOGNAME', 'SHELL', 'TMPDIR', 'LANG', 'LC_ALL', '__CF_USER_TEXT_ENCODING'];
const env = Object.fromEntries(passthrough.filter(key => process.env[key] !== undefined).map(key => [key, process.env[key]]));
Object.assign(env, { AWA_CHAT_RUN_DIR: dir, CODEX_HOME: codexHome });
const cli = join(app, 'Contents', 'Resources', 'app', 'bin', 'code');
const baseArgs = ['--user-data-dir', profile, '--extensions-dir', extensions, '--force-disable-user-env',
  '--disable-extension', 'github.copilot-chat', '--disable-extension', 'github.copilot'];
const probe = join(here, 'probe');
try {
  for (const folder of [extensions, workspace, codexHome, join(profile, 'User', 'globalStorage')]) await mkdir(folder, { recursive: true });
  await writeFile(join(codexHome, 'config.toml'), 'cli_auth_credentials_store = "file"\n');
  await writeFile(join(profile, 'User', 'settings.json'), JSON.stringify({
    'security.workspace.trust.enabled': false, 'telemetry.telemetryLevel': 'off', 'update.mode': 'none',
    'extensions.autoUpdate': false, 'extensions.autoCheckUpdates': false, 'workbench.enableExperiments': false,
  }));
  await writeFile(join(dir, 'lease.json'), JSON.stringify({ uri: loopback + '/', codexKey, probeKey, version: lock.extension.version, mode }), { mode: 0o600 });
  if (mode !== 'contract') {
    // Select the test mode Codex normally stores from the UI; do not edit the VSIX or any existing profile.
    const seed = spawnSync('/usr/bin/sqlite3', [join(profile, 'User', 'globalStorage', 'state.vscdb'),
      `CREATE TABLE ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB); INSERT INTO ItemTable VALUES ('openai.chatgpt', '{"use-copilot-auth-if-available":true}');`], { env });
    assert.equal(seed.status, 0, 'Could not seed the isolated Codex inference preference');
  }
  await runCli([...baseArgs, '--install-extension', archive, '--force', '--do-not-include-pack-dependencies'], 180_000);
  assert.ok(!interrupted, 'Interrupted');
  const args = [...baseArgs, '--skip-welcome', '--skip-release-notes', '--new-window',
    '--enable-proposed-api=awacode.chat-compat-probe', `--extensionDevelopmentPath=${probe}`,
    `--extensionTestsPath=${join(probe, 'reference.cjs')}`, workspace];
  [child, exit] = launch(join(app, 'Contents', 'MacOS', 'Code'), args);
  if (mode !== 'contract') {
    console.log(`In the isolated VS Code window, select the Codex provider option if prompted, then submit one test prompt (e.g. "Reply with OK only"). ${mode === 'fixture' ? `Expected fixture text: ${fixtureText}.` : 'The configured backend will be billed normally.'}`);
  }
  const deadline = Date.now() + (mode === 'contract' ? 60_000 : 240_000);
  let finished = false;
  while (!interrupted && !exit.done && Date.now() < deadline) {
    if (mode === 'contract' && (await readEvents()).some(e => e.event === 'probeFinished')) break;
    if (!finished && mode !== 'contract' && counters.completedStreams > 0) {
      finished = true;
      if (process.stdin.isTTY) {
        console.log('A stream completed. Verify the reply in the Codex UI, then press Enter (or Ctrl+C to stop).');
        process.stdin.resume();
        process.stdin.once('data', () => void finish());
      } else {
        await finish();
      }
    }
    await delay(200);
  }
  process.stdin.pause();
  events = await readEvents();
  assert.ok(events.some(e => e.event === 'samePackageInstalled'), 'Pinned VSIX was not observed by the reference host');
  assert.ok(events.some(e => e.event === 'thirdPartyProxyContractPassed'), 'Third-party registration contract did not complete');
  assert.ok(events.some(e => e.event === 'chatProvidersRegistered'), 'Chat registration contract did not complete');
  if (mode === 'contract') {
    assert.ok(events.some(e => e.event === 'probeFinished') && (!exit.done || exit.code === 0), 'Reference probe did not finish successfully');
    outcome = 'reference-contract-passed';
  } else {
    assert.ok(events.some(e => e.event === 'codexLeaseRequested'), 'The unmodified Codex extension did not request the third-party lease');
    assert.ok(counters.completedStreams > 0, 'No authenticated Codex call completed a Responses stream');
    // Network evidence only. UI rendering is observed separately and is not inferred from a completed stream.
    outcome = mode === 'fixture' ? 'codex-fixture-stream-completed' : 'codex-live-stream-completed';
  }
} catch (error) {
  console.error(error instanceof assert.AssertionError ? error.message : 'Reference runner failed before completing the comparison.');
  process.exitCode = 1;
} finally {
  process.stdin.removeAllListeners('data');
  await stop(child, exit);
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  events = await readEvents();
  await rm(dir, { recursive: true, force: true, maxRetries: 3 });
  await writeFile(reportPath, JSON.stringify({ mode, outcome, archiveSha256: lock.archive.sha256,
    referenceCommit: product.commit, events, counters }, null, 2) + '\n', { flag: 'wx' });
}

async function start() {
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  return server.address().port;
}

function launch(exe, args) {
  const proc = spawn(exe, args, { env, detached: true, stdio: 'ignore' });
  const state = { done: false, code: null };
  proc.on('error', () => { state.done = true; });
  proc.on('exit', code => { state.done = true; state.code = code; });
  return [proc, state];
}

async function runCli(args, timeout) {
  const [proc, state] = launch(cli, args);
  const deadline = Date.now() + timeout;
  try {
    while (!interrupted && !state.done && Date.now() < deadline) await delay(200);
    assert.ok(state.done && state.code === 0, 'VS Code CLI could not install the verified archive');
  } finally { await stop(proc, state); }
}

async function stop(proc, state) {
  if (!proc?.pid) return;
  try { process.kill(-proc.pid, 'SIGTERM'); } catch (error) { if (error.code === 'ESRCH') return; throw error; }
  for (let i = 0; i < 20; i++) {
    try { process.kill(-proc.pid, 0); } catch (error) { if (error.code === 'ESRCH') return; throw error; }
    await delay(100);
  }
  try { process.kill(-proc.pid, 'SIGKILL'); } catch (error) { if (error.code !== 'ESRCH') throw error; }
  if (!state.done) await once(proc, 'exit');
}

async function readEvents() {
  let text;
  try { text = await readFile(join(dir, 'reference.ndjson'), 'utf8'); } catch (error) { if (error.code === 'ENOENT') return []; throw error; }
  return text.split('\n').slice(0, -1).map(line => JSON.parse(line));
}

async function finish() { await writeFile(join(dir, 'finish'), ''); }

async function handleRequest(req, res) {
  if (req.method !== 'POST' || !routes.has(req.url) || req.headers.host !== `127.0.0.1:${port}` || req.headers.origin) {
    counters.rejectedRequests++;
    res.writeHead(404).end();
    return;
  }
  const expected = Buffer.from(`Bearer ${codexKey}`);
  const actual = Buffer.from(req.headers.authorization ?? '');
  if (actual.length !== expected.length || !timingSafeEqual(expected, actual) || mode === 'contract') {
    counters.rejectedRequests++;
    res.writeHead(401).end();
    return;
  }
  counters.authenticatedRequests++;
  const cancel = new AbortController();
  res.on('close', () => cancel.abort());
  try {
    const chunks = [];
    let size = 0;
    for await (const chunk of req) {
      size += chunk.length;
      if (size > 2 * 1024 * 1024) { res.writeHead(413).end(); return; }
      chunks.push(chunk);
    }
    const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    assert.ok(body && typeof body === 'object' && !Array.isArray(body));
    if (mode === 'fixture') {
      res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-store' });
      res.end(responseFixture(body.model, fixtureText));
      counters.completedStreams++;
      return;
    }
    const response = await fetch(endpoint, { method: 'POST', redirect: 'error', signal: AbortSignal.any([cancel.signal, AbortSignal.timeout(90_000)]),
      headers: { authorization: `Bearer ${upstreamKey}`, 'content-type': 'application/json' },
      body: JSON.stringify({ ...body, model, stream: true }) });
    if (!response.ok || !response.body || !response.headers.get('content-type')?.includes('text/event-stream')) {
      await response.body?.cancel();
      counters.failedRequests++;
      res.writeHead(response.ok ? 502 : response.status).end();
      return;
    }
    res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-store' });
    let pending = '';
    let completed = false;
    for await (const bytes of response.body) {
      const text = pending + Buffer.from(bytes).toString('latin1');
      const lines = text.split('\n');
      pending = lines.pop().slice(-1024);
      if (lines.some(line => line.trimEnd() === 'event: response.completed')) completed = true;
      if (!res.write(bytes)) await once(res, 'drain', { signal: cancel.signal });
    }
    res.end();
    if (completed) counters.completedStreams++;
  } catch {
    if (!cancel.signal.aborted) counters.failedRequests++;
    if (!res.headersSent) res.writeHead(502);
    res.end();
  }
}
