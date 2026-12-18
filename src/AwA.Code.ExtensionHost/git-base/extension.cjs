'use strict';

const vscode = require('vscode');

function activate() {
	const providers = new Set();
	const api = {
		pickRemoteSource: async () => undefined,
		getRemoteSourceActions: async () => [],
		registerRemoteSourceProvider(provider) {
			providers.add(provider);
			return new vscode.Disposable(() => providers.delete(provider));
		},
	};

	const enablementEmitter = new vscode.EventEmitter();
	return {
		enabled: true,
		onDidChangeEnablement: enablementEmitter.event,
		getAPI(version) {
			if (version !== 1) {
				throw new Error(`Git Base API version ${version} is not supported.`);
			}
			return api;
		},
	};
}

function deactivate() {}

module.exports = { activate, deactivate };
