// AwA Code's narrow TypeScript host for Vue. This is not the VS Code JS/TS extension.
const { fork } = require('node:child_process');
const { existsSync } = require('node:fs');
const { join } = require('node:path');
const vscode = require('vscode');

const kinds = {
	method: 'Method', function: 'Function', constructor: 'Constructor', property: 'Property',
	getter: 'Property', setter: 'Property', var: 'Variable', let: 'Variable', const: 'Constant',
	class: 'Class', interface: 'Interface', enum: 'Enum', 'enum member': 'EnumMember',
	module: 'Module', keyword: 'Keyword', alias: 'Reference', type: 'TypeParameter',
};
const scriptKinds = new Map([
	['javascript', 'JS'], ['javascriptreact', 'JSX'], ['typescript', 'TS'], ['typescriptreact', 'TSX'],
]);
const fileName = uri => uri.fsPath.replace(/\\/g, '/');
const position = point => new vscode.Position(point.line - 1, point.offset - 1);
const point = pos => ({ line: pos.line + 1, offset: pos.character + 1 });

class TypeScriptSession {
	constructor(vuePath) {
		const preload = [join(__dirname, 'tsserver-lifetime.cjs')];
		const vuePatch = join(vuePath, 'dist', 'patch-tsserver.js');
		if (existsSync(vuePatch)) preload.push(vuePatch);
		const plugins = ['vue-typescript-plugin-pack'];
		if (existsSync(join(vuePath, 'node_modules', 'vue-reactivity-analysis-plugin-pack', 'index.js'))) {
			plugins.push('vue-reactivity-analysis-plugin-pack');
		}
		this.child = fork(require.resolve('../../node_modules/typescript/lib/tsserver.js'), [
			'--useNodeIpc', '--synchronousPluginLoading', '--disableAutomaticTypingAcquisition',
			'--globalPlugins', plugins.join(','), '--pluginProbeLocations', vuePath,
		], { execArgv: preload.flatMap(path => ['--require', path]), stdio: ['ignore', 'ignore', 'inherit', 'ipc'] });
		this.sequence = 0;
		this.pending = new Map();
		this.documents = new Map();
		this.child.on('message', response => {
			if (response?.type !== 'response') return;
			this.pending.get(response.request_seq)?.(response.success ? response : undefined);
		});
		for (const event of ['error', 'disconnect', 'exit']) this.child.once(event, () => this.dispose());
	}

	dispose() {
		if (this.closed) return;
		this.closed = true;
		if (this.child.connected) this.child.disconnect();
		this.child.kill();
		for (const finish of this.pending.values()) finish(undefined);
		this.documents.clear();
	}

	send(command, args, wait = false) {
		if (this.closed || !this.child.connected || (wait && this.pending.size >= 256)) return Promise.resolve(undefined);
		const seq = ++this.sequence;
		const done = wait ? new Promise(resolve => {
			const timeout = setTimeout(() => this.pending.get(seq)?.(undefined), 10000);
			this.pending.set(seq, result => {
				clearTimeout(timeout);
				this.pending.delete(seq);
				resolve(result);
			});
		}) : Promise.resolve(undefined);
		this.child.send({ seq, type: 'request', command, arguments: args }, err => {
			if (err) this.dispose();
		});
		return done;
	}

	sync(document, vueLanguages) {
		if (document.uri.scheme !== 'file') return;
		const scriptKindName = scriptKinds.get(document.languageId) ?? (vueLanguages.has(document.languageId) ? 'Deferred' : undefined);
		if (!scriptKindName) return;
		const file = fileName(document.uri);
		const previous = this.documents.get(file);
		if (previous?.version === document.version) return;
		const lastLine = document.lineAt(document.lineCount - 1);
		const end = { line: document.lineCount, offset: lastLine.text.length + 1 };
		const text = document.getText();
		if (!previous) {
			const folder = vscode.workspace.getWorkspaceFolder(document.uri);
			this.send('open', { file, fileContent: text, scriptKindName, projectRootPath: folder && fileName(folder.uri) });
		} else {
			this.send('change', { file, line: 1, offset: 1, endLine: previous.end.line, endOffset: previous.end.offset, insertString: text });
		}
		this.documents.set(file, { version: document.version, end });
	}

	change({ document, contentChanges }, vueLanguages) {
		if (document.uri.scheme !== 'file' || !contentChanges.length) return;
		const file = fileName(document.uri);
		const previous = this.documents.get(file);
		if (previous?.version === document.version) return;
		if (!previous || document.version !== previous.version + 1) {
			this.sync(document, vueLanguages);
			return;
		}
		// Ranges refer to the previous snapshot, so apply edits from end to start.
		for (const change of [...contentChanges].sort((a, b) => b.rangeOffset - a.rangeOffset)) {
			const end = point(change.range.end);
			this.send('change', { file, ...point(change.range.start), endLine: end.line, endOffset: end.offset, insertString: change.text });
		}
		previous.version = document.version;
		previous.end = { line: document.lineCount, offset: document.lineAt(document.lineCount - 1).text.length + 1 };
	}

	close(document) {
		const file = fileName(document.uri);
		if (this.documents.delete(file)) this.send('close', { file });
	}
}

function activate(context) {
	const volar = vscode.extensions.getExtension('Vue.volar');
	const configuredLanguages = vscode.workspace.getConfiguration('vue.server').get('includeLanguages');
	const vueLanguages = new Set(Array.isArray(configuredLanguages) ? configuredLanguages.filter(id => typeof id === 'string') : ['vue']);
	const isVueFile = doc => doc.uri.scheme === 'file' && vueLanguages.has(doc.languageId);
	let session;
	function stop() {
		session?.dispose();
		session = undefined;
	}
	function ensureSession() {
		if (!vscode.workspace.isTrusted || !volar || vscode.workspace.getConfiguration('vue').get('syntaxHighlightingOnly')) return;
		if (!session || session.closed) {
			const plugin = join(volar.extensionPath, 'node_modules', 'vue-typescript-plugin-pack', 'index.js');
			if (!existsSync(plugin)) return;
			session = new TypeScriptSession(volar.extensionPath);
			for (const doc of vscode.workspace.textDocuments) session.sync(doc, vueLanguages);
		}
		return session;
	}
	function request(command, args) {
		return ensureSession()?.send(command, args, true);
	}
	function startForOpenVueFiles() {
		if (vscode.workspace.textDocuments.some(isVueFile)) ensureSession();
	}
	const selector = [...vueLanguages].map(language => ({ scheme: 'file', language }));
	context.subscriptions.push(
		new vscode.Disposable(stop),
		vscode.workspace.onDidOpenTextDocument(doc => (isVueFile(doc) ? ensureSession() : session)?.sync(doc, vueLanguages)),
		vscode.workspace.onDidGrantWorkspaceTrust(startForOpenVueFiles),
		vscode.workspace.onDidChangeTextDocument(event => session?.change(event, vueLanguages)),
		vscode.workspace.onDidCloseTextDocument(doc => session?.close(doc)),
		vscode.commands.registerCommand('typescript.restartTsServer', stop),
		vscode.commands.registerCommand('typescript.tsserverRequest', (command, args) => {
			if (typeof command === 'string' && command.startsWith('_vue:')) return request(command, args);
		}),
		vscode.languages.registerCompletionItemProvider(selector, {
			async provideCompletionItems(doc, pos) {
				const response = await request('completionInfo', {
					file: fileName(doc.uri), line: pos.line + 1, offset: pos.character + 1,
					includeCompletionsWithInsertText: true,
				});
				if (!response?.body?.entries) return;
				return new vscode.CompletionList(response.body.entries.map(entry => {
					const item = new vscode.CompletionItem(entry.name, vscode.CompletionItemKind[kinds[entry.kind]] ?? vscode.CompletionItemKind.Text);
					item.sortText = entry.sortText;
					if (entry.insertText && !entry.isSnippet) item.insertText = entry.insertText;
					return item;
				}), response.body.isIncomplete);
			},
		}, '.'),
		vscode.languages.registerDefinitionProvider(selector, {
			async provideDefinition(doc, pos) {
				const response = await request('definition', { file: fileName(doc.uri), line: pos.line + 1, offset: pos.character + 1 });
				return response?.body?.map(entry => new vscode.Location(vscode.Uri.file(entry.file),
					new vscode.Range(position(entry.start), position(entry.end))));
			},
		}),
	);
	startForOpenVueFiles();
}

module.exports = { activate };
