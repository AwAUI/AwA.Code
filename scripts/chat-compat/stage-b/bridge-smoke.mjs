import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const [bundle, optionalProductionBundle] = process.argv.slice(2).map(p => resolve(p));
assert.ok(bundle, 'Usage: node bridge-smoke.mjs <isolated-probe-bundle> [production-bundle]');
const dir = await mkdtemp(join(tmpdir(), 'awa-chat-bridge-smoke-'));
try {
  await mkdir(join(dir, 'workspace'));
  if (optionalProductionBundle) {
    await withBridge(optionalProductionBundle, async call => {
      await assert.rejects(call('initialize', initialize(optionalProductionBundle)), /requires a separate bundle/);
    });
    const extension = join(dir, 'diagnostics');
    await mkdir(extension);
    await writeFile(join(extension, 'package.json'), JSON.stringify({ publisher: 'awacode', name: 'bounded-diagnostics',
      version: '0.0.1', engines: { vscode: '^1.150.0' }, main: 'index.cjs',
      contributes: { commands: [{ command: 'awacode.diagnostics.flood', title: 'Flood diagnostics probe' }] } }));
    await writeFile(join(extension, 'index.cjs'), `const vscode = require('vscode');
      exports.activate = context => context.subscriptions.push(vscode.commands.registerCommand('awacode.diagnostics.flood', async () => {
        for (let i = 0; i < 600; i++) console.log('diagnostic-' + i);
        await new Promise(resolve => process.stderr.write('x'.repeat(512 * 1024) + 'TAIL-END', resolve));
      }));`);
    await withBridge(optionalProductionBundle, async call => {
      await call('initialize', { ...initialize(optionalProductionBundle), chatStageBProbe: false, developmentExtensionPaths: [extension] });
      await call('executeCommand', { command: 'awacode.diagnostics.flood' });
      let diagnostics;
      for (let i = 0; i < 30; i++) {
        diagnostics = await call('getDiagnostics');
        if (diagnostics.hostStderr.includes('TAIL-END') && diagnostics.droppedDiagnostics.consoleEntries > 0) break;
        await delay(50);
      }
      assert.ok(diagnostics.hostStderr.endsWith('TAIL-END'));
      assert.ok(diagnostics.hostStderr.length <= 64 * 1024 && diagnostics.droppedDiagnostics.hostStderr > 0);
      assert.ok(diagnostics.consoleEntries.length > 0 && diagnostics.consoleEntries.length <= 256);
      assert.ok(diagnostics.droppedDiagnostics.consoleEntries > 0);
      assert.equal(diagnostics.observedMainThreadCalls.filter(name => name === 'MainThreadConsole.$logExtensionHostMessage').length, 1);
      console.log(JSON.stringify({ outcome: 'bridge-diagnostic-budgets-passed', consoleRetained: diagnostics.consoleEntries.length,
        consoleDropped: diagnostics.droppedDiagnostics.consoleEntries, stderrCharsRetained: diagnostics.hostStderr.length }));
    });
  }
  await withBridge(bundle, async (call, events) => {
    await call('initialize', initialize(bundle));
    const request = (action, uri, knownRevision) => call('chatStageB', { type: 'awa-stage-b', action, uri, knownRevision });
    assert.deepEqual((await request('types')).types.map(x => x.type), ['awa-stage-b']);
    const empty = await request('refresh');
    assert.deepEqual(empty.items, []);
    assert.deepEqual(await request('refresh', undefined, empty.revision), { type: 'awa-stage-b', revision: empty.revision });
    await request('new');
    const updated = await request('refresh', undefined, empty.revision);
    assert.notEqual(updated.revision, empty.revision);
    assert.deepEqual(await request('list', undefined, updated.revision), { type: 'awa-stage-b', revision: updated.revision });
    const [{ uri, item }] = updated.items;
    assert.equal(item.label, 'Fixture conversation');
    assert.equal(uri, 'awa-stage-b://fixture/session-1?variant%3Done#message');
    await assert.rejects(request('open', 'file:///unrelated'));
    await request('resolve', uri);
    const first = await request('open', uri);
    assert.equal((await request('open', uri)).handle, first.handle);
    await call('editorTabs/sync', tabs(first));
    assert.ok(events.some(e => e.event === 'ui/webview' && e.params.handle === first.handle && e.params.action === 'html' && e.params.html.includes('Read-only fixture document')));
    await call('editorTabs/sync', tabs());
    await call('webview/action', { handle: first.handle, action: 'dispose' });
    const reopen = await request('open', uri);
    assert.notEqual(reopen.handle, first.handle);
    await call('editorTabs/sync', tabs(reopen));
    await call('editorTabs/sync', tabs());
    await call('webview/action', { handle: reopen.handle, action: 'dispose' });
    const observed = (await call('executeCommand', { command: 'awacode.stageB.observe' })).result;
    assert.deepEqual(observed, { open: 2, close: 2, resolve: 1,
      tabs: ['open', 'close', 'open', 'close'].map(action => ({ action, uri, viewType: 'awacode.stageBEditor' })) });
    console.log(JSON.stringify({ outcome: 'sessions-probe-passed', create: true, refresh: true, open: true, reopen: true,
      tabInputCustom: true, documentDisposals: observed.close, productionProbeRejected: !!optionalProductionBundle }));
  });
} finally { await rm(dir, { recursive: true, force: true }); }

function initialize(path) {
  return { clientProtocolVersion: 2, minProtocolVersion: 2, chatStageBProbe: true,
    workspaceFolder: join(dir, 'workspace'), extHostScript: join(path, 'extHostProcess.mjs'),
    dataDir: dir, developmentExtensionPaths: [join(here, 'fixture')] };
}

function tabs(editor) {
  return { groups: [{ id: 1, active: true, tabs: editor ? [{ id: editor.handle, label: 'Fixture conversation', active: true,
    viewType: editor.viewType, customResource: 'awa-stage-b://fixture/session-1?variant%3Done#message' }] : [] }] };
}

async function withBridge(path, run) {
  const child = spawn(process.execPath, [join(path, 'bridge.mjs')], { cwd: dir, stdio: ['pipe', 'pipe', 'inherit'], detached: true });
  const closed = once(child, 'close');
  const events = [];
  let id = 0;
  const pending = new Map();
  const send = msg => child.stdin.write(JSON.stringify({ ...msg, generation: 1 }) + '\n');
  createInterface({ input: child.stdout }).on('line', line => {
    const msg = JSON.parse(line);
    if (msg.kind === 'event') { events.push(msg); return; }
    if (msg.kind === 'callback') {
      send({ kind: 'callbackResponse', id: msg.id, ok: true, result: { handled: false } });
      return;
    }
    pending.get(msg.id)?.(msg);
  });
  async function call(method, params) {
    const seq = ++id;
    let timer;
    try {
      return await new Promise((resolve, reject) => {
        pending.set(seq, msg => msg.ok ? resolve(msg.result) : reject(new Error(msg.error.message)));
        timer = setTimeout(() => reject(new Error(method + ' timed out')), 20_000);
        send({ kind: 'request', id: seq, method, params });
      });
    } finally { clearTimeout(timer); pending.delete(seq); }
  }
  try { await run(call, events); }
  finally {
    try { await call('shutdown', {}); } catch { /* the process group fallback below still runs */ }
    child.stdin.end();
    if (!await Promise.race([closed.then(() => true), delay(1000, false, { ref: false })])) {
      try { process.kill(-child.pid, 'SIGKILL'); } catch (error) { if (error.code !== 'ESRCH') throw error; }
      await closed;
    }
  }
}
