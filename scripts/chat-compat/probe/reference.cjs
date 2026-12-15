// Run inside the official VS Code extension host via --extensionTestsPath.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vscode = require('vscode');

exports.run = async function run() {
  const dir = process.env.AWA_CHAT_RUN_DIR;
  const emit = (event, values = {}) => fs.appendFileSync(path.join(dir, 'reference.ndjson'),
    JSON.stringify({ event, ...values }) + '\n');
  const configuration = JSON.parse(fs.readFileSync(path.join(dir, 'lease.json'), 'utf8'));
  const codex = vscode.extensions.getExtension('openai.chatgpt');
  assert.equal(codex?.packageJSON.version, configuration.version);
  assert.ok(!vscode.extensions.getExtension('openai.codex-audio'), 'The extension pack is not part of this comparison');
  assert.deepEqual([...codex.packageJSON.enabledApiProposals].sort(), ['chatSessionsProvider', 'languageModelProxy']);
  emit('samePackageInstalled', { version: codex.packageJSON.version, vscodeVersion: vscode.version });

  const disposables = [];
  try {
    const changes = [];
    disposables.push(vscode.lm.onDidChangeModelProxyAvailability(() => changes.push(vscode.lm.isModelProxyAvailable)));
    // Fail rather than accidentally testing against the bundled Copilot provider.
    assert.equal(vscode.lm.isModelProxyAvailable, false);
    await assert.rejects(() => vscode.lm.getModelProxy());

    const provider = vscode.lm.registerLanguageModelProxyProvider({
      provideModelProxy(consumer) {
        if (consumer !== 'openai.chatgpt' && consumer !== 'awacode.chat-compat-probe') return undefined;
        emit(consumer === 'openai.chatgpt' ? 'codexLeaseRequested' : 'probeLeaseRequested');
        return {
          uri: vscode.Uri.parse(configuration.uri),
          key: consumer === 'openai.chatgpt' ? configuration.codexKey : configuration.probeKey,
          dispose() { emit(consumer === 'openai.chatgpt' ? 'codexLeaseDisposed' : 'probeLeaseDisposed'); },
        };
      },
    });
    disposables.push(provider);
    assert.equal(vscode.lm.isModelProxyAvailable, true);
    const lease = await vscode.lm.getModelProxy();
    assert.ok(lease.uri.toString() === configuration.uri && lease.key === configuration.probeKey, 'Wrong probe lease');
    lease.dispose();
    provider.dispose();
    assert.equal(vscode.lm.isModelProxyAvailable, false);
    assert.deepEqual(changes, [true, false]);
    await assert.rejects(() => vscode.lm.getModelProxy());
    emit('thirdPartyProxyContractPassed');

    const refresh = new vscode.EventEmitter();
    const commit = new vscode.EventEmitter();
    disposables.push(refresh, commit, vscode.chat.registerChatSessionItemProvider('awa-compat-legacy', {
      onDidChangeChatSessionItems: refresh.event,
      onDidCommitChatSessionItem: commit.event,
      provideChatSessionItems() { emit('legacyListRead'); return [{ resource: vscode.Uri.parse('awa-compat-legacy:/sample'), label: 'Legacy sample' }]; },
    }));
    let controller;
    controller = vscode.chat.createChatSessionItemController('awa-compat-native', async () => {
      emit('controllerRefresh');
      const item = controller.createChatSessionItem(vscode.Uri.parse('awa-compat-native:/sample'), 'Native sample');
      item.status = vscode.ChatSessionStatus.Completed;
      controller.items.replace([item]);
    });
    disposables.push(controller);
    controller.getChatSessionInputState = () => controller.createChatSessionInputState([]);
    const participant = vscode.chat.createChatParticipant('awacode.chat-compat-probe.agent', async () => ({}));
    disposables.push(participant, vscode.chat.registerChatSessionContentProvider('awa-compat-native', {
      provideChatSessionContent() { emit('nativeContentRead'); return { title: 'Native sample', history: [], requestHandler: undefined }; },
    }, participant));
    emit('chatProvidersRegistered');

    if (configuration.mode !== 'contract') {
      disposables.push(vscode.lm.registerLanguageModelProxyProvider({
        provideModelProxy(consumer) {
          if (consumer !== 'openai.chatgpt') return undefined;
          emit('codexLeaseRequested');
          return { uri: vscode.Uri.parse(configuration.uri), key: configuration.codexKey, dispose() { emit('codexLeaseDisposed'); } };
        },
      }));
      await codex.activate();
      emit('codexActivated');
      // Do not await the custom editor disappearing; the user needs it to send a prompt.
      void vscode.commands.executeCommand('chatgpt.newCodexPanel').then(() => emit('codexPanelCommandCompleted'), () => emit('codexPanelCommandFailed'));
      while (!fs.existsSync(path.join(dir, 'finish'))) await new Promise(resolve => setTimeout(resolve, 200));
    }
  } finally {
    for (const resource of disposables.reverse()) resource.dispose();
  }
  emit('probeFinished');
};
