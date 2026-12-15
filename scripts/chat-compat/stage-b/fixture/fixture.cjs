const vscode = require('vscode');
const { createServer } = require('node:http');
const { randomBytes, timingSafeEqual } = require('node:crypto');
const { once } = require('node:events');
const fs = require('node:fs');
const { join } = require('node:path');
const fixture = require('./responses-fixture.cjs');

exports.activate = async function activate(context) {
  const { subscriptions } = context;
  const state = { open: 0, close: 0, resolve: 0, tabs: [] };
  const controller = vscode.chat.createChatSessionItemController('awa-stage-b', async () => {});
  subscriptions.push(controller);
  const benchmarkFile = join(__dirname, 'benchmark-rows');
  const benchmarkRows = fs.existsSync(benchmarkFile) ? Number(fs.readFileSync(benchmarkFile, 'utf8')) : 0;
  let benchmarkWave = 0;
  subscriptions.push(vscode.commands.registerCommand('awacode.stageB.new', () => {
    if (Number.isInteger(benchmarkRows) && benchmarkRows > 0 && benchmarkRows <= 3000) {
      const wave = ++benchmarkWave;
      const items = Array.from({ length: benchmarkRows }, (_, i) => {
        const n = String(i + 1).padStart(4, '0');
        return controller.createChatSessionItem(vscode.Uri.parse(`awa-stage-b://fixture/run-${wave}/session-${n}`), `Benchmark ${wave} session ${n}`);
      });
      controller.items.replace(items);
      return;
    }
    const resource = vscode.Uri.parse('awa-stage-b://fixture/session-' + (controller.items.size + 1) + '?variant=one#message');
    controller.items.add(controller.createChatSessionItem(resource, 'Fixture conversation'));
  }));
  subscriptions.push(vscode.commands.registerCommand('awacode.stageB.observe', () => state));
  controller.resolveChatSessionItem = async item => { state.resolve++; item.description = 'Resolved by the real extension host'; };
  subscriptions.push(vscode.window.registerCustomEditorProvider('awacode.stageBEditor', {
    openCustomDocument(uri) {
      state.open++;
      return { uri, dispose() { state.close++; } };
    },
    resolveCustomEditor(_document, panel) { panel.webview.html = '<!doctype html><h1>Read-only fixture document</h1>'; },
  }));
  subscriptions.push(vscode.window.tabGroups.onDidChangeTabs(e => {
    for (const [action, tabs] of [['open', e.opened], ['close', e.closed]])
      for (const tab of tabs) if (tab.input instanceof vscode.TabInputCustom)
        state.tabs.push({ action, viewType: tab.input.viewType, uri: tab.input.uri.toString() });
  }));

  // Optional data-plane fixture for the unmodified Codex package. No upstream or real credentials.
  const observations = process.env.AWA_STAGE_B_MODEL_REPORT;
  if (!observations) return;
  const key = randomBytes(32).toString('hex');
  const report = event => fs.appendFileSync(observations, JSON.stringify({ event }) + '\n');
  const server = createServer(async (req, res) => {
    const actual = Buffer.from(req.headers.authorization ?? '');
    const expected = Buffer.from(`Bearer ${key}`);
    if (req.method !== 'POST' || !['/responses', '/v1/responses', '//responses'].includes(req.url) ||
      req.headers.host !== `127.0.0.1:${server.address().port}` || req.headers.origin ||
      actual.length !== expected.length || !timingSafeEqual(expected, actual)) {
      res.writeHead(401).end();
      return;
    }
    let size = 0;
    const chunks = [];
    try {
      for await (const chunk of req) {
        if ((size += chunk.length) > 2 * 1024 * 1024) { res.writeHead(413).end(); return; }
        chunks.push(chunk);
      }
      const model = JSON.parse(Buffer.concat(chunks).toString('utf8')).model;
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      res.end(fixture(model, 'AWA_STAGE_B_SESSION_READY'));
      report('codexFixtureStreamCompleted');
    } catch { if (!res.headersSent) res.writeHead(500); res.end(); }
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  subscriptions.push({ dispose() { server.closeAllConnections(); server.close(); } });
  subscriptions.push(vscode.lm.registerLanguageModelProxyProvider({
    provideModelProxy(consumer) {
      if (consumer !== 'openai.chatgpt') return undefined;
      report('codexLeaseRequested');
      return { uri: vscode.Uri.parse(`http://127.0.0.1:${server.address().port}/`), key, dispose() {} };
    },
  }));
  report('fixtureProviderRegistered');
}
