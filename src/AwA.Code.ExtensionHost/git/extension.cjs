'use strict';

// AwA Code built-in vscode.git API v1 compatibility extension.
// Bridges AwA.Code's native Git/SCM workbench state and operations into the standard
// VS Code Git Extension API v1 so extensions like WTF Commit, Commit Sage, GitLens, etc. work natively.
const { execFile } = require('node:child_process');
const path = require('node:path');
const vscode = require('vscode');

const Status = Object.freeze({
	INDEX_MODIFIED: 0,
	INDEX_ADDED: 1,
	INDEX_DELETED: 2,
	INDEX_RENAMED: 3,
	INDEX_COPIED: 4,
	MODIFIED: 5,
	DELETED: 6,
	UNTRACKED: 7,
	IGNORED: 8,
	INTENT_TO_ADD: 9,
	INTENT_TO_RENAME: 10,
	TYPE_CHANGED: 11,
	ADDED_BY_US: 12,
	ADDED_BY_THEM: 13,
	DELETED_BY_US: 14,
	DELETED_BY_THEM: 15,
	BOTH_DELETED: 16,
	BOTH_ADDED: 17,
	BOTH_MODIFIED: 18,
});

const RefType = Object.freeze({
	Head: 0,
	RemoteHead: 1,
	Tag: 2,
});

const ForcePushMode = Object.freeze({
	Force: 0,
	ForceWithLease: 1,
	ForceWithLeaseIfIncludes: 2,
});

const isWindows = process.platform === 'win32';

function normalizeRepoKey(fsPath) {
	if (!fsPath || typeof fsPath !== 'string') return '';
	let resolved = path.resolve(fsPath);
	while (resolved.length > 1 && (resolved.endsWith(path.sep) || resolved.endsWith('/'))) {
		if (isWindows && /^[A-Za-z]:\\$/.test(resolved)) break;
		resolved = resolved.slice(0, -1);
	}
	return isWindows ? resolved.toLowerCase() : resolved;
}

function isPathInsideOrEqual(candidatePath, rootPath) {
	const candidate = normalizeRepoKey(candidatePath);
	const root = normalizeRepoKey(rootPath);
	if (!candidate || !root) return false;
	if (candidate === root) return true;
	const sep = root.endsWith(path.sep) ? '' : path.sep;
	return candidate.startsWith(root + sep);
}

function toRepoRelativePath(repoRoot, inputPath) {
	if (!inputPath || typeof inputPath !== 'string') return '';
	const fsPath = inputPath.startsWith('file://') ? vscode.Uri.parse(inputPath).fsPath : inputPath;
	if (!path.isAbsolute(fsPath)) {
		return fsPath.replace(/\\/g, '/');
	}
	const rel = path.relative(repoRoot, fsPath);
	return rel.replace(/\\/g, '/');
}

function parseUpstream(upstreamBranch) {
	if (!upstreamBranch || typeof upstreamBranch !== 'string') return undefined;
	const slash = upstreamBranch.indexOf('/');
	if (slash <= 0 || slash === upstreamBranch.length - 1) return undefined;
	return {
		remote: upstreamBranch.slice(0, slash),
		name: upstreamBranch.slice(slash + 1),
	};
}

function createGitError(command, args, exitCode, stderr, stdout, message) {
	const err = new Error(message || (stderr && stderr.trim()) || `git ${command} failed with exit code ${exitCode}`);
	err.gitCommand = command;
	err.gitArgs = args;
	err.exitCode = exitCode;
	err.stderr = stderr || '';
	err.stdout = stdout || '';
	return err;
}

function execGit(gitPath, cwd, args, options = {}) {
	const command = args[0] || '';
	const bin = gitPath || 'git';
	return new Promise((resolve, reject) => {
		const child = execFile(
			bin,
			args,
			{
				cwd,
				maxBuffer: 32 * 1024 * 1024,
				windowsHide: true,
				encoding: options.buffer ? 'buffer' : 'utf8',
				env: {
					...process.env,
					GIT_TERMINAL_PROMPT: '0',
					LC_ALL: 'C',
				},
			},
			(err, stdout, stderr) => {
				if (err) {
					const stderrStr = Buffer.isBuffer(stderr) ? stderr.toString('utf8') : String(stderr || '');
					const stdoutStr = Buffer.isBuffer(stdout) ? stdout.toString('utf8') : String(stdout || '');
					const exitCode = typeof err.code === 'number' ? err.code : 1;
					reject(createGitError(command, args, exitCode, stderrStr, stdoutStr, stderrStr.trim() || err.message));
					return;
				}
				resolve(stdout);
			}
		);
		if (options.stdin !== undefined && child.stdin) {
			child.stdin.end(options.stdin, 'utf8');
		}
	});
}

function mapPorcelainIndexStatus(code) {
	switch (code) {
		case 'M': return Status.INDEX_MODIFIED;
		case 'A': return Status.INDEX_ADDED;
		case 'D': return Status.INDEX_DELETED;
		case 'R': return Status.INDEX_RENAMED;
		case 'C': return Status.INDEX_COPIED;
		case 'T': return Status.TYPE_CHANGED;
		default: return Status.INDEX_MODIFIED;
	}
}

function mapPorcelainWorkTreeStatus(code) {
	switch (code) {
		case 'M': return Status.MODIFIED;
		case 'D': return Status.DELETED;
		case 'A': return Status.INTENT_TO_ADD;
		case 'R': return Status.INTENT_TO_RENAME;
		case 'T': return Status.TYPE_CHANGED;
		default: return Status.MODIFIED;
	}
}

function mapUnmergedStatus(xy) {
	switch (xy) {
		case 'DD': return Status.BOTH_DELETED;
		case 'AU': return Status.ADDED_BY_US;
		case 'UD': return Status.DELETED_BY_THEM;
		case 'UA': return Status.ADDED_BY_THEM;
		case 'DU': return Status.DELETED_BY_US;
		case 'AA': return Status.BOTH_ADDED;
		case 'UU': return Status.BOTH_MODIFIED;
		default: return Status.BOTH_MODIFIED;
	}
}

function parsePorcelainV2Status(repoRoot, rawOutput) {
	let headOid = undefined;
	let branchName = undefined;
	let upstreamBranch = undefined;
	let aheadCount = 0;
	let behindCount = 0;
	let isDetachedHead = false;
	const indexChanges = [];
	const workingTreeChanges = [];
	const untrackedChanges = [];
	const mergeChanges = [];

	const tokens = rawOutput.split('\0');
	for (let i = 0; i < tokens.length; i++) {
		const entry = tokens[i];
		if (!entry) continue;
		if (entry.startsWith('# ')) {
			if (entry.startsWith('# branch.oid ')) {
				const oid = entry.slice('# branch.oid '.length).trim();
				if (oid && oid !== '(initial)') headOid = oid;
			} else if (entry.startsWith('# branch.head ')) {
				const head = entry.slice('# branch.head '.length).trim();
				if (head === '(detached)') {
					isDetachedHead = true;
				} else if (head) {
					branchName = head;
				}
			} else if (entry.startsWith('# branch.upstream ')) {
				upstreamBranch = entry.slice('# branch.upstream '.length).trim() || undefined;
			} else if (entry.startsWith('# branch.ab ')) {
				const match = /\+(\d+)\s+-(\d+)/.exec(entry);
				if (match) {
					aheadCount = Number.parseInt(match[1], 10) || 0;
					behindCount = Number.parseInt(match[2], 10) || 0;
				}
			}
			continue;
		}

		const kind = entry[0];
		if (kind === '?' && entry[1] === ' ') {
			const relPath = entry.slice(2);
			untrackedChanges.push({
				relativePath: relPath,
				fullPath: path.resolve(repoRoot, relPath),
				originalRelativePath: null,
				status: Status.UNTRACKED,
				isStaged: false,
				isUntracked: true,
				isConflict: false,
			});
		} else if (kind === '1' && entry[1] === ' ') {
			const xy = entry.slice(2, 4);
			// 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
			let spaces = 0;
			let pathStart = -1;
			for (let j = 0; j < entry.length; j++) {
				if (entry[j] === ' ') {
					spaces++;
					if (spaces === 8) {
						pathStart = j + 1;
						break;
					}
				}
			}
			if (pathStart < 0) continue;
			const relPath = entry.slice(pathStart);
			const fullPath = path.resolve(repoRoot, relPath);
			if (xy[0] !== '.') {
				indexChanges.push({
					relativePath: relPath,
					fullPath,
					originalRelativePath: null,
					status: mapPorcelainIndexStatus(xy[0]),
					isStaged: true,
					isUntracked: false,
					isConflict: false,
				});
			}
			if (xy[1] !== '.') {
				workingTreeChanges.push({
					relativePath: relPath,
					fullPath,
					originalRelativePath: null,
					status: mapPorcelainWorkTreeStatus(xy[1]),
					isStaged: false,
					isUntracked: false,
					isConflict: false,
				});
			}
		} else if (kind === '2' && entry[1] === ' ') {
			const xy = entry.slice(2, 4);
			let spaces = 0;
			let pathStart = -1;
			for (let j = 0; j < entry.length; j++) {
				if (entry[j] === ' ') {
					spaces++;
					if (spaces === 9) {
						pathStart = j + 1;
						break;
					}
				}
			}
			const origPath = tokens[++i] || null;
			if (pathStart < 0) continue;
			const relPath = entry.slice(pathStart);
			const fullPath = path.resolve(repoRoot, relPath);
			if (xy[0] !== '.') {
				indexChanges.push({
					relativePath: relPath,
					fullPath,
					originalRelativePath: origPath,
					status: mapPorcelainIndexStatus(xy[0]),
					isStaged: true,
					isUntracked: false,
					isConflict: false,
				});
			}
			if (xy[1] !== '.') {
				workingTreeChanges.push({
					relativePath: relPath,
					fullPath,
					originalRelativePath: origPath,
					status: mapPorcelainWorkTreeStatus(xy[1]),
					isStaged: false,
					isUntracked: false,
					isConflict: false,
				});
			}
		} else if (kind === 'u' && entry[1] === ' ') {
			const xy = entry.slice(2, 4);
			let spaces = 0;
			let pathStart = -1;
			for (let j = 0; j < entry.length; j++) {
				if (entry[j] === ' ') {
					spaces++;
					if (spaces === 10) {
						pathStart = j + 1;
						break;
					}
				}
			}
			if (pathStart < 0) continue;
			const relPath = entry.slice(pathStart);
			mergeChanges.push({
				relativePath: relPath,
				fullPath: path.resolve(repoRoot, relPath),
				originalRelativePath: null,
				status: mapUnmergedStatus(xy),
				isStaged: false,
				isUntracked: false,
				isConflict: true,
			});
		}
	}

	return {
		rootPath: repoRoot,
		branchName,
		headOid,
		upstreamBranch,
		aheadCount,
		behindCount,
		isDetachedHead,
		indexChanges,
		workingTreeChanges,
		untrackedChanges,
		mergeChanges,
	};
}

function toChangeObject(repoRoot, item) {
	const fullPath = item.fullPath || path.resolve(repoRoot, item.relativePath || '');
	const uri = vscode.Uri.file(fullPath);
	const originalUri = item.originalRelativePath
		? vscode.Uri.file(path.resolve(repoRoot, item.originalRelativePath))
		: uri;
	return {
		uri,
		originalUri,
		renameUri: uri,
		status: typeof item.status === 'number' ? item.status : Status.MODIFIED,
	};
}

class BuiltinGitRepository {
	constructor(rootPath, getGitPath, applyHostSnapshot) {
		this._rootPath = path.resolve(rootPath);
		this._getGitPath = getGitPath;
		this._applyHostSnapshot = applyHostSnapshot;
		this.rootUri = vscode.Uri.file(this._rootPath);

		this._inputBoxValue = '';
		this._inputBoxPendingSync = false;
		this._inputBoxSending = false;
		this._inputBoxDirtyLocal = false;

		this._onDidChangeState = new vscode.EventEmitter();
		this._onDidChangeUi = new vscode.EventEmitter();
		this._onDidCommit = new vscode.EventEmitter();
		this._onDidCheckout = new vscode.EventEmitter();

		this._selected = false;

		this.inputBox = {
			get value() {
				return self._inputBoxValue;
			},
			set value(next) {
				const str = next == null ? '' : String(next);
				if (str === self._inputBoxValue && !self._inputBoxPendingSync) {
					return;
				}
				self._inputBoxValue = str;
				self._inputBoxDirtyLocal = true;
				self._scheduleInputBoxSync();
			},
		};

		const self = this;
		this.state = {
			HEAD: undefined,
			get upstream() {
				return this.HEAD ? this.HEAD.upstream : undefined;
			},
			refs: [],
			remotes: [],
			submodules: [],
			rebaseCommit: undefined,
			mergeChanges: [],
			indexChanges: [],
			workingTreeChanges: [],
			untrackedChanges: [],
			onDidChange: this._onDidChangeState.event,
		};

		this.ui = {
			get selected() {
				return self._selected;
			},
			onDidChange: this._onDidChangeUi.event,
		};

		this.onDidCommit = this._onDidCommit.event;
		this.onDidCheckout = this._onDidCheckout.event;
	}

	_scheduleInputBoxSync() {
		this._inputBoxPendingSync = true;
		if (this._inputBoxSending) return;
		this._inputBoxSending = true;
		void this._flushInputBoxSync();
	}

	async _flushInputBoxSync() {
		try {
			while (this._inputBoxPendingSync) {
				this._inputBoxPendingSync = false;
				const valueToSend = this._inputBoxValue;
				try {
					await vscode.commands.executeCommand('_awacode.git.setInputBox', this._rootPath, valueToSend);
				} catch {
					// Standalone extension host tests without a workbench callback handler ignore this.
				}
			}
		} finally {
			this._inputBoxSending = false;
			this._inputBoxDirtyLocal = false;
		}
	}

	_applyWireState(wire, isActive) {
		const upstream = parseUpstream(wire.upstreamBranch);
		const hasHead = Boolean(wire.branchName || wire.headOid || wire.isDetachedHead);
		this.state.HEAD = hasHead
			? {
				type: RefType.Head,
				name: wire.isDetachedHead ? undefined : (wire.branchName || undefined),
				commit: wire.headOid || undefined,
				upstream,
				ahead: typeof wire.aheadCount === 'number' ? wire.aheadCount : 0,
				behind: typeof wire.behindCount === 'number' ? wire.behindCount : 0,
			}
			: undefined;

		this.state.indexChanges = Array.isArray(wire.indexChanges)
			? wire.indexChanges.map(c => toChangeObject(this._rootPath, c))
			: [];
		this.state.workingTreeChanges = Array.isArray(wire.workingTreeChanges)
			? wire.workingTreeChanges.map(c => toChangeObject(this._rootPath, c))
			: [];
		this.state.untrackedChanges = Array.isArray(wire.untrackedChanges)
			? wire.untrackedChanges.map(c => toChangeObject(this._rootPath, c))
			: [];
		this.state.mergeChanges = Array.isArray(wire.mergeChanges)
			? wire.mergeChanges.map(c => toChangeObject(this._rootPath, c))
			: [];

		if (typeof wire.inputBoxValue === 'string' && !this._inputBoxDirtyLocal && !this._inputBoxSending) {
			this._inputBoxValue = wire.inputBoxValue;
		}

		if (typeof isActive === 'boolean' && this._selected !== isActive) {
			this._selected = isActive;
			this._onDidChangeUi.fire();
		}

		this._onDidChangeState.fire();
	}

	async _tryHostAction(action, paths = [], message = null, refName = null, flag = false) {
		try {
			const res = await vscode.commands.executeCommand('_awacode.git.executeAction', {
				rootPath: this._rootPath,
				action,
				paths,
				message,
				refName,
				flag,
			});
			if (res && res.handled) {
				if (res.updatedState) {
					this._applyHostSnapshot(res.updatedState);
				}
				return res;
			}
		} catch {
			// Fall through to local git CLI execution.
		}
		return null;
	}

	async status() {
		const hostRes = await this._tryHostAction('status');
		if (hostRes && hostRes.succeeded) return;
		const out = await execGit(this._getGitPath(), this._rootPath, [
			'status', '--porcelain=v2', '--branch', '-z', '--untracked-files=all',
		]);
		const parsed = parsePorcelainV2Status(this._rootPath, out);
		this._applyWireState(parsed);
	}

	async diff(cached = false) {
		const args = ['diff', '-M', '--no-ext-diff', '--no-color'];
		if (cached) args.push('--cached');
		return await execGit(this._getGitPath(), this._rootPath, args);
	}

	async diffWithHEAD(filePath) {
		if (!filePath) return this.diff(false);
		const rel = toRepoRelativePath(this._rootPath, filePath);
		return await execGit(this._getGitPath(), this._rootPath, ['diff', 'HEAD', '--no-ext-diff', '--no-color', '--', rel]);
	}

	async diffWith(ref, filePath) {
		const args = ['diff', String(ref), '--no-ext-diff', '--no-color'];
		if (filePath) args.push('--', toRepoRelativePath(this._rootPath, filePath));
		return await execGit(this._getGitPath(), this._rootPath, args);
	}

	async diffIndexWithHEAD(filePath) {
		const args = ['diff', '--cached', '--no-ext-diff', '--no-color'];
		if (filePath) args.push('--', toRepoRelativePath(this._rootPath, filePath));
		return await execGit(this._getGitPath(), this._rootPath, args);
	}

	async diffIndexWith(ref, filePath) {
		const args = ['diff', '--cached', String(ref), '--no-ext-diff', '--no-color'];
		if (filePath) args.push('--', toRepoRelativePath(this._rootPath, filePath));
		return await execGit(this._getGitPath(), this._rootPath, args);
	}

	async diffBetween(ref1, ref2, filePath) {
		const args = ['diff', String(ref1), String(ref2), '--no-ext-diff', '--no-color'];
		if (filePath) args.push('--', toRepoRelativePath(this._rootPath, filePath));
		return await execGit(this._getGitPath(), this._rootPath, args);
	}

	async add(paths) {
		const list = Array.isArray(paths) ? paths : [];
		if (list.length === 0) return;
		const relPaths = list.map(p => toRepoRelativePath(this._rootPath, p)).filter(Boolean);
		if (relPaths.length === 0) return;

		const hostRes = await this._tryHostAction('stage', relPaths);
		if (hostRes) {
			if (!hostRes.succeeded) {
				throw createGitError('add', ['add', '--', ...relPaths], 1, hostRes.errorMessage || 'Failed to stage files.');
			}
			return;
		}
		await execGit(this._getGitPath(), this._rootPath, ['add', '-A', '--', ...relPaths]);
		await this.status();
	}

	async revert(paths) {
		const list = Array.isArray(paths) ? paths : [];
		if (list.length === 0) return;
		const relPaths = list.map(p => toRepoRelativePath(this._rootPath, p)).filter(Boolean);
		if (relPaths.length === 0) return;

		const hostRes = await this._tryHostAction('unstage', relPaths);
		if (hostRes) {
			if (!hostRes.succeeded) {
				throw createGitError('reset', ['reset', 'HEAD', '--', ...relPaths], 1, hostRes.errorMessage || 'Failed to revert files.');
			}
			return;
		}
		await execGit(this._getGitPath(), this._rootPath, ['reset', 'HEAD', '--', ...relPaths]);
		await this.status();
	}

	async clean(paths) {
		const list = Array.isArray(paths) ? paths : [];
		if (list.length === 0) return;
		const relPaths = list.map(p => toRepoRelativePath(this._rootPath, p)).filter(Boolean);
		if (relPaths.length === 0) return;
		await execGit(this._getGitPath(), this._rootPath, ['clean', '-f', '-q', '--', ...relPaths]);
		await this.status();
	}

	async commit(message, opts = {}) {
		const msg = typeof message === 'string' ? message : '';
		const hasCustomOpts = Boolean(
			opts && (opts.all || opts.amend || opts.signoff || opts.signCommit || opts.empty || opts.noVerify || opts.requireUserConfig === false)
		);

		if (!hasCustomOpts) {
			const hostRes = await this._tryHostAction('commit', [], msg);
			if (hostRes) {
				if (!hostRes.succeeded) {
					throw createGitError('commit', ['commit', '-m', msg], 1, hostRes.errorMessage || 'Git commit failed.');
				}
				this._inputBoxValue = '';
				this._inputBoxDirtyLocal = false;
				this._onDidCommit.fire();
				return;
			}
		}

		const args = ['commit'];
		if (opts.all === true || opts.all === 'tracked') args.push('--all');
		if (opts.amend) args.push('--amend');
		if (opts.signoff) args.push('--signoff');
		if (opts.signCommit) args.push('-S');
		if (opts.empty) args.push('--allow-empty');
		if (opts.noVerify) args.push('--no-verify');
		args.push('-F', '-');

		await execGit(this._getGitPath(), this._rootPath, args, { stdin: msg });
		this._inputBoxValue = '';
		this._inputBoxDirtyLocal = true;
		this._scheduleInputBoxSync();
		await this.status();
		this._onDidCommit.fire();
	}

	async push(remoteName, branchName, setUpstream = false, forcePush) {
		const hasCustomTarget = Boolean(remoteName || branchName || forcePush !== undefined);
		if (!hasCustomTarget) {
			const hostRes = await this._tryHostAction('push', [], null, null, Boolean(setUpstream));
			if (hostRes) {
				if (!hostRes.succeeded) {
					throw createGitError('push', ['push'], 1, hostRes.errorMessage || 'Git push failed.');
				}
				return;
			}
		}

		const args = ['push'];
		if (setUpstream) args.push('--set-upstream');
		if (forcePush === ForcePushMode.Force) args.push('--force');
		else if (forcePush === ForcePushMode.ForceWithLease) args.push('--force-with-lease');
		else if (forcePush === ForcePushMode.ForceWithLeaseIfIncludes) args.push('--force-with-lease', '--force-if-includes');
		if (remoteName) args.push(remoteName);
		if (branchName) args.push(branchName);
		await execGit(this._getGitPath(), this._rootPath, args);
		await this.status();
	}

	async pull(unshallow = false) {
		if (!unshallow) {
			const hostRes = await this._tryHostAction('pull');
			if (hostRes) {
				if (!hostRes.succeeded) {
					throw createGitError('pull', ['pull'], 1, hostRes.errorMessage || 'Git pull failed.');
				}
				return;
			}
		}
		const args = ['pull'];
		if (unshallow) args.push('--unshallow');
		await execGit(this._getGitPath(), this._rootPath, args);
		await this.status();
	}

	async fetch(optionsOrRemote, ref, depth) {
		if (optionsOrRemote === undefined && ref === undefined && depth === undefined) {
			const hostRes = await this._tryHostAction('fetch');
			if (hostRes) {
				if (!hostRes.succeeded) {
					throw createGitError('fetch', ['fetch'], 1, hostRes.errorMessage || 'Git fetch failed.');
				}
				return;
			}
		}
		const args = ['fetch'];
		if (typeof optionsOrRemote === 'object' && optionsOrRemote !== null) {
			if (optionsOrRemote.prune) args.push('--prune');
			if (optionsOrRemote.all) args.push('--all');
			if (optionsOrRemote.depth) args.push(`--depth=${optionsOrRemote.depth}`);
			if (optionsOrRemote.remote) args.push(optionsOrRemote.remote);
			if (optionsOrRemote.ref) args.push(optionsOrRemote.ref);
		} else {
			if (depth) args.push(`--depth=${depth}`);
			if (typeof optionsOrRemote === 'string' && optionsOrRemote) args.push(optionsOrRemote);
			if (typeof ref === 'string' && ref) args.push(ref);
		}
		await execGit(this._getGitPath(), this._rootPath, args);
		await this.status();
	}

	async checkout(treeish) {
		const target = String(treeish);
		const hostRes = await this._tryHostAction('checkout', [], null, target);
		if (hostRes) {
			if (!hostRes.succeeded) {
				throw createGitError('checkout', ['checkout', target], 1, hostRes.errorMessage || 'Git checkout failed.');
			}
			this._onDidCheckout.fire();
			return;
		}
		await execGit(this._getGitPath(), this._rootPath, ['checkout', target]);
		await this.status();
		this._onDidCheckout.fire();
	}

	async createBranch(name, checkout, ref) {
		const args = checkout ? ['checkout', '-b', name] : ['branch', name];
		if (ref) args.push(ref);
		await execGit(this._getGitPath(), this._rootPath, args);
		await this.status();
		if (checkout) this._onDidCheckout.fire();
	}

	async deleteBranch(name, force = false) {
		await execGit(this._getGitPath(), this._rootPath, ['branch', force ? '-D' : '-d', name]);
		await this.status();
	}

	async getBranch(name) {
		const out = await execGit(this._getGitPath(), this._rootPath, [
			'for-each-ref',
			'--format=%(refname:short)%00%(objectname)%00%(upstream:short)%00%(upstream:track)',
			`refs/heads/${name}`,
		]);
		const line = out.trim();
		if (!line) throw createGitError('for-each-ref', ['for-each-ref'], 1, `Branch '${name}' not found.`);
		const [shortName, commit, upstreamStr] = line.split('\0');
		return {
			type: RefType.Head,
			name: shortName,
			commit: commit || undefined,
			upstream: parseUpstream(upstreamStr),
		};
	}

	async getBranches(query = {}) {
		const refSpecs = [];
		if (!query.remote) refSpecs.push('refs/heads');
		if (query.remote !== false) refSpecs.push('refs/remotes');
		const args = ['for-each-ref', '--format=%(refname)%00%(refname:short)%00%(objectname)%00%(upstream:short)'];
		if (query.sort) args.push(`--sort=${query.sort}`);
		if (typeof query.count === 'number' && query.count > 0) args.push(`--count=${query.count}`);
		args.push(...refSpecs);
		const out = await execGit(this._getGitPath(), this._rootPath, args);
		const results = [];
		for (const line of out.split(/\r?\n/)) {
			if (!line) continue;
			const [fullRef, shortName, commit, upstreamStr] = line.split('\0');
			if (query.pattern && !shortName.includes(query.pattern)) continue;
			const isRemote = fullRef.startsWith('refs/remotes/');
			results.push({
				type: isRemote ? RefType.RemoteHead : RefType.Head,
				name: shortName,
				commit: commit || undefined,
				remote: isRemote ? shortName.split('/')[0] : undefined,
				upstream: parseUpstream(upstreamStr),
			});
		}
		return results;
	}

	async getBranchBase() {
		return undefined;
	}

	async log(options = {}) {
		const maxEntries = typeof options.maxEntries === 'number' && options.maxEntries > 0 ? options.maxEntries : 32;
		const args = ['log', `-n${maxEntries}`, '--format=%H%x00%P%x00%an%x00%ae%x00%aI%x00%cI%x00%B%x1e'];
		if (options.reverse) args.push('--reverse');
		if (options.range) args.push(options.range);
		if (options.path) args.push('--', toRepoRelativePath(this._rootPath, options.path));
		const out = await execGit(this._getGitPath(), this._rootPath, args);
		const commits = [];
		for (const raw of out.split('\x1e')) {
			const record = raw.trim();
			if (!record) continue;
			const [hash, parentsStr, authorName, authorEmail, authorDateStr, commitDateStr, message] = record.split('\0');
			commits.push({
				hash,
				message: (message || '').trimEnd(),
				parents: parentsStr ? parentsStr.split(' ').filter(Boolean) : [],
				authorDate: authorDateStr ? new Date(authorDateStr) : undefined,
				authorName: authorName || undefined,
				authorEmail: authorEmail || undefined,
				commitDate: commitDateStr ? new Date(commitDateStr) : undefined,
			});
		}
		return commits;
	}

	async getCommit(ref) {
		const commits = await this.log({ maxEntries: 1, range: String(ref) });
		if (commits.length === 0) throw createGitError('log', ['log', String(ref)], 1, `Commit '${ref}' not found.`);
		return commits[0];
	}

	async show(ref, filePath) {
		const rel = toRepoRelativePath(this._rootPath, filePath);
		return await execGit(this._getGitPath(), this._rootPath, ['show', `${ref}:${rel}`]);
	}

	async buffer(ref, filePath) {
		const rel = toRepoRelativePath(this._rootPath, filePath);
		return await execGit(this._getGitPath(), this._rootPath, ['show', `${ref}:${rel}`], { buffer: true });
	}

	async blame(filePath) {
		const rel = toRepoRelativePath(this._rootPath, filePath);
		return await execGit(this._getGitPath(), this._rootPath, ['blame', '--', rel]);
	}

	async getConfig(key) {
		try {
			const out = await execGit(this._getGitPath(), this._rootPath, ['config', '--get', key]);
			return out.replace(/\r?\n$/, '');
		} catch {
			return '';
		}
	}

	async setConfig(key, value) {
		const prev = await this.getConfig(key);
		await execGit(this._getGitPath(), this._rootPath, ['config', key, String(value)]);
		return prev;
	}

	async getGlobalConfig(key) {
		try {
			const out = await execGit(this._getGitPath(), this._rootPath, ['config', '--global', '--get', key]);
			return out.replace(/\r?\n$/, '');
		} catch {
			return '';
		}
	}

	async getConfigs() {
		const out = await execGit(this._getGitPath(), this._rootPath, ['config', '--list', '-z']);
		const configs = [];
		for (const item of out.split('\0')) {
			if (!item) continue;
			const nl = item.indexOf('\n');
			if (nl > 0) configs.push({ key: item.slice(0, nl), value: item.slice(nl + 1) });
		}
		return configs;
	}

	async getObjectDetails(treeish, filePath) {
		const rel = toRepoRelativePath(this._rootPath, filePath);
		const out = await execGit(this._getGitPath(), this._rootPath, ['ls-tree', '-l', treeish, '--', rel]);
		const match = /^(\d+)\s+\w+\s+([0-9a-f]+)\s+(\d+|-)\t/.exec(out.trim());
		if (!match) throw createGitError('ls-tree', ['ls-tree'], 1, `Object '${treeish}:${rel}' not found.`);
		return {
			mode: match[1],
			object: match[2],
			size: match[3] === '-' ? 0 : Number.parseInt(match[3], 10),
		};
	}

	async detectObjectType(object) {
		const mimetype = (await execGit(this._getGitPath(), this._rootPath, ['cat-file', '-t', object])).trim();
		return { mimetype };
	}

	async checkIgnore(paths) {
		const set = new Set();
		const list = Array.isArray(paths) ? paths : [...paths];
		if (list.length === 0) return set;
		const rels = list.map(p => toRepoRelativePath(this._rootPath, p)).filter(Boolean);
		try {
			const out = await execGit(this._getGitPath(), this._rootPath, ['check-ignore', '-z', '--stdin'], {
				stdin: rels.join('\0'),
			});
			for (const ignored of out.split('\0')) {
				if (ignored) set.add(path.resolve(this._rootPath, ignored));
			}
		} catch {
			// git check-ignore exits 1 when none of the paths are ignored.
		}
		return set;
	}

	dispose() {
		this._onDidChangeState.dispose();
		this._onDidChangeUi.dispose();
		this._onDidCommit.dispose();
		this._onDidCheckout.dispose();
	}
}

async function activate(context) {
	let gitPath = 'git';
	let apiState = 'uninitialized';
	const repositoriesByKey = new Map();
	const onDidOpenRepository = new vscode.EventEmitter();
	const onDidCloseRepository = new vscode.EventEmitter();
	const onDidChangeState = new vscode.EventEmitter();
	const onDidPublish = new vscode.EventEmitter();
	const onDidChangeEnablement = new vscode.EventEmitter();

	const getGitPath = () => {
		const configured = vscode.workspace.getConfiguration('git').get('path');
		if (typeof configured === 'string' && configured.trim()) return configured.trim();
		if (Array.isArray(configured) && typeof configured[0] === 'string' && configured[0].trim()) return configured[0].trim();
		return gitPath || 'git';
	};

	const applyHostSnapshot = snapshot => {
		if (!snapshot || typeof snapshot !== 'object') return;
		if (typeof snapshot.gitPath === 'string' && snapshot.gitPath.trim()) {
			gitPath = snapshot.gitPath.trim();
		}

		const activeKey = typeof snapshot.activeRepositoryRoot === 'string' && snapshot.activeRepositoryRoot
			? normalizeRepoKey(snapshot.activeRepositoryRoot)
			: '';
		const incoming = Array.isArray(snapshot.repositories) ? snapshot.repositories : [];
		const nextKeys = new Set();

		for (const wire of incoming) {
			if (!wire || typeof wire.rootPath !== 'string' || !wire.rootPath.trim()) continue;
			const key = normalizeRepoKey(wire.rootPath);
			if (!key) continue;
			nextKeys.add(key);

			let repo = repositoriesByKey.get(key);
			const isNew = !repo;
			if (!repo) {
				repo = new BuiltinGitRepository(wire.rootPath, getGitPath, applyHostSnapshot);
				repositoriesByKey.set(key, repo);
			}
			const isActive = activeKey ? key === activeKey : repositoriesByKey.size === 1;
			repo._applyWireState(wire, isActive);
			if (isNew) {
				onDidOpenRepository.fire(repo);
			}
		}

		for (const [key, repo] of [...repositoriesByKey.entries()]) {
			if (!nextKeys.has(key)) {
				repositoriesByKey.delete(key);
				onDidCloseRepository.fire(repo);
				repo.dispose();
			}
		}

		if (apiState !== 'initialized') {
			apiState = 'initialized';
			onDidChangeState.fire(apiState);
		}
	};

	const discoverLocalWorkspaceRepos = async () => {
		const folders = vscode.workspace.workspaceFolders || [];
		for (const folder of folders) {
			if (!folder?.uri || folder.uri.scheme !== 'file') continue;
			try {
				const topLevel = (await execGit(getGitPath(), folder.uri.fsPath, ['rev-parse', '--show-toplevel'])).trim();
				if (!topLevel) continue;
				const key = normalizeRepoKey(topLevel);
				if (repositoriesByKey.has(key)) continue;
				const repo = new BuiltinGitRepository(topLevel, getGitPath, applyHostSnapshot);
				repositoriesByKey.set(key, repo);
				await repo.status();
				onDidOpenRepository.fire(repo);
			} catch {
				// Not a git repository or git unavailable.
			}
		}
		if (apiState !== 'initialized') {
			apiState = 'initialized';
			onDidChangeState.fire(apiState);
		}
	};

	context.subscriptions.push(
		onDidOpenRepository,
		onDidCloseRepository,
		onDidChangeState,
		onDidPublish,
		onDidChangeEnablement,
		vscode.commands.registerCommand('_awacode.git.didChangeState', snapshot => {
			applyHostSnapshot(snapshot);
		}),
		new vscode.Disposable(() => {
			for (const repo of repositoriesByKey.values()) repo.dispose();
			repositoriesByKey.clear();
		})
	);

	// Pull initial Git state pushed by the desktop host during initialize/sync.
	let initialSnapshot = null;
	try {
		initialSnapshot = await vscode.commands.executeCommand('_awacode.git.getState');
	} catch {
		initialSnapshot = null;
	}

	if (initialSnapshot && typeof initialSnapshot === 'object') {
		applyHostSnapshot(initialSnapshot);
		if (repositoriesByKey.size === 0 && (!initialSnapshot.repositories || initialSnapshot.repositories.length === 0)) {
			// If host had not finished initial scan yet, probe workspace folders locally as a fast fallback.
			await discoverLocalWorkspaceRepos();
		}
	} else {
		await discoverLocalWorkspaceRepos();
	}

	const noopRegistration = () => new vscode.Disposable(() => {});

	const api = {
		get state() {
			return apiState;
		},
		onDidChangeState: onDidChangeState.event,
		onDidPublish: onDidPublish.event,
		git: {
			get path() {
				return getGitPath();
			},
		},
		get repositories() {
			return [...repositoriesByKey.values()];
		},
		onDidOpenRepository: onDidOpenRepository.event,
		onDidCloseRepository: onDidCloseRepository.event,
		getRepository(uri) {
			if (!uri) return null;
			const targetPath = typeof uri === 'string'
				? (uri.startsWith('file://') ? vscode.Uri.parse(uri).fsPath : uri)
				: uri.fsPath;
			if (!targetPath) return null;
			let bestRepo = null;
			let bestLen = -1;
			for (const repo of repositoriesByKey.values()) {
				if (isPathInsideOrEqual(targetPath, repo._rootPath) && repo._rootPath.length > bestLen) {
					bestRepo = repo;
					bestLen = repo._rootPath.length;
				}
			}
			return bestRepo;
		},
		async openRepository(root) {
			const fsPath = typeof root === 'string' ? root : root?.fsPath;
			if (!fsPath) return null;
			const existing = this.getRepository(vscode.Uri.file(fsPath));
			if (existing && normalizeRepoKey(existing._rootPath) === normalizeRepoKey(fsPath)) {
				return existing;
			}
			try {
				const topLevel = (await execGit(getGitPath(), fsPath, ['rev-parse', '--show-toplevel'])).trim();
				if (!topLevel) return null;
				const key = normalizeRepoKey(topLevel);
				let repo = repositoriesByKey.get(key);
				if (!repo) {
					repo = new BuiltinGitRepository(topLevel, getGitPath, applyHostSnapshot);
					repositoriesByKey.set(key, repo);
					await repo.status();
					onDidOpenRepository.fire(repo);
				}
				return repo;
			} catch {
				return null;
			}
		},
		async init(root) {
			const fsPath = typeof root === 'string' ? root : root?.fsPath;
			if (!fsPath) return null;
			await execGit(getGitPath(), fsPath, ['init']);
			return await this.openRepository(vscode.Uri.file(fsPath));
		},
		toGitUri(uri, ref) {
			return uri.with({
				scheme: 'git',
				path: uri.path,
				query: JSON.stringify({ path: uri.fsPath, ref }),
			});
		},
		registerRemoteSourcePublisher: noopRegistration,
		registerRemoteSourceProvider: noopRegistration,
		registerCredentialsProvider: noopRegistration,
		registerPostCommitCommandsProvider: noopRegistration,
		registerPushErrorHandler: noopRegistration,
		registerBranchProtectionProvider: noopRegistration,
		registerSourceControlHistoryItemDetailsProvider: noopRegistration,
	};

	return {
		enabled: true,
		onDidChangeEnablement: onDidChangeEnablement.event,
		getAPI(version) {
			if (version !== 1) {
				throw new Error(`Git API version ${version} is not supported.`);
			}
			return api;
		},
	};
}

function deactivate() {}

module.exports = {
	activate,
	deactivate,
	Status,
	RefType,
	ForcePushMode,
};
