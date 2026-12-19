#!/usr/bin/env node
// Production builder for the locked MIT Code OSS 1.150.0 Extension Host and
// matching TypeScript RPC compatibility bridge (Protocol v2).
// Self-contained under src/AwA.Code.ExtensionHost/ with zero dependency on design/.
// Reuses verified local cache when present without requiring network access.

import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import {
	copyFileSync,
	cpSync,
	existsSync,
	lstatSync,
	mkdirSync,
	readdirSync,
	readFileSync,
	realpathSync,
	rmSync,
	symlinkSync,
	writeFileSync,
} from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const PROTOCOL_VERSION = 2;
const UPSTREAM_REPO = 'https://github.com/microsoft/vscode.git';

const here = fileURLToPath(new URL('.', import.meta.url));
const baselinePath = resolve(here, 'baseline.json');
const baseline = JSON.parse(readFileSync(baselinePath, 'utf8'));

function parseArgs(argv) {
	let outDir = process.env.AWACODE_EXTHOST_OUT || '';
	let cacheOverride = process.env.AWACODE_EXTHOST_CACHE || '';
	let offline = process.env.AWACODE_EXTHOST_OFFLINE === '1';
	let standalone = process.env.AWACODE_EXTHOST_STANDALONE === '1';
	let chatStageB = false;

	for (let i = 0; i < argv.length; i++) {
		const arg = argv[i];
		if (arg === '--out' && argv[i + 1]) {
			outDir = argv[++i];
		} else if (arg === '--cache' && argv[i + 1]) {
			cacheOverride = argv[++i];
		} else if (arg === '--offline') {
			offline = true;
		} else if (arg === '--chat-stage-b-probe') {
			chatStageB = true;
		} else if (arg === '--standalone') {
			standalone = true;
		}
	}

	if (chatStageB && !outDir) throw new Error('The chat probe requires a separate --out directory.');
	return { outDir, cacheOverride, offline, standalone, chatStageB };
}

const cli = parseArgs(process.argv.slice(2));
const rawCacheRoot = resolve(
	cli.cacheOverride || join(tmpdir(), `awacode-code-oss-${baseline.commit.slice(0, 12)}`)
);
mkdirSync(rawCacheRoot, { recursive: true });
const cacheRoot = realpathSync(rawCacheRoot);
const vscodeDir = join(cacheRoot, 'vscode');
const runtimeDir = join(cacheRoot, 'runtime');
const distDir = cli.outDir ? resolve(cli.outDir) : join(cacheRoot, 'dist');
const distNodeModules = join(distDir, 'node_modules');

function sha256File(filePath) {
	return createHash('sha256').update(readFileSync(filePath)).digest('hex');
}

function sha256FileNormalizedLf(filePath) {
	const raw = readFileSync(filePath);
	const normalized = Buffer.from(raw.toString('utf8').replace(/\r\n/g, '\n'), 'utf8');
	return createHash('sha256').update(normalized).digest('hex');
}

function configureLfCheckout(repoDir) {
	run('git', ['config', 'core.autocrlf', 'false'], repoDir);
	run('git', ['config', 'core.eol', 'lf'], repoDir);
}

function run(cmd, args, cwd) {
	const useShell = process.platform === 'win32' && (cmd === 'npm' || cmd === 'npx');
	const result = spawnSync(cmd, args, { cwd, stdio: 'inherit', env: process.env, shell: useShell });
	if (result.error) {
		throw result.error;
	}
	if (result.status !== 0) {
		throw new Error(`Command failed (${result.status}): ${cmd} ${args.join(' ')}`);
	}
}

function ensureUpstreamSource() {
	mkdirSync(cacheRoot, { recursive: true });
	const headFile = join(vscodeDir, '.awacode-checked-out-commit');
	if (existsSync(headFile) && readFileSync(headFile, 'utf8').trim() === baseline.commit) {
		console.log(`[build] Reusing verified Code OSS source at ${vscodeDir} (${baseline.commit})`);
		return;
	}

	if (cli.offline) {
		throw new Error(
			`Offline build requested but verified Code OSS cache for commit ${baseline.commit} was not found at ${vscodeDir}.`
		);
	}

	mkdirSync(vscodeDir, { recursive: true });
	if (!existsSync(join(vscodeDir, '.git'))) {
		console.log(`[build] Sparse-fetching MIT Code OSS ${baseline.commit} from ${UPSTREAM_REPO}...`);
		run('git', ['init', '-q'], vscodeDir);
		configureLfCheckout(vscodeDir);
		run('git', ['remote', 'add', 'origin', UPSTREAM_REPO], vscodeDir);
		run('git', ['sparse-checkout', 'init', '--cone'], vscodeDir);
		run('git', ['sparse-checkout', 'set', 'src/vs', 'src/vscode-dts'], vscodeDir);
	} else {
		configureLfCheckout(vscodeDir);
	}
	run('git', ['fetch', '--depth=1', '--filter=blob:none', 'origin', baseline.commit], vscodeDir);
	run('git', ['-c', 'core.autocrlf=false', '-c', 'core.eol=lf', 'checkout', '-q', '--force', 'FETCH_HEAD'], vscodeDir);
	writeFileSync(headFile, `${baseline.commit}\n`, 'utf8');
}

function verifySourceHashes(allowCrlfRepair = true) {
	const verified = {};
	const lockedEntries = [
		...Object.entries(baseline.sources ?? {}),
		...Object.entries(baseline.auditedHostFiles ?? {}),
	];
	for (const [relPath, expectedHash] of lockedEntries) {
		const fullPath = join(vscodeDir, relPath);
		if (!existsSync(fullPath)) {
			throw new Error(`Missing locked upstream file: ${fullPath}`);
		}
		const actualHash = sha256File(fullPath);
		if (actualHash !== expectedHash) {
			if (
				allowCrlfRepair &&
				existsSync(join(vscodeDir, '.git')) &&
				sha256FileNormalizedLf(fullPath) === expectedHash
			) {
				console.log(
					`[build] Detected CRLF line endings in cached upstream file (${relPath}); re-checking out with LF...`
				);
				configureLfCheckout(vscodeDir);
				run('git', ['-c', 'core.autocrlf=false', '-c', 'core.eol=lf', 'checkout-index', '--force', '--all'], vscodeDir);
				return verifySourceHashes(false);
			}
			throw new Error(`SHA-256 mismatch for ${relPath}: expected ${expectedHash}, got ${actualHash}`);
		}
		verified[relPath] = actualHash;
	}

	for (const relPath of ['LICENSE.txt', 'package.json', 'product.json']) {
		const fullPath = join(vscodeDir, relPath);
		if (!existsSync(fullPath)) {
			throw new Error(`Missing upstream metadata file: ${fullPath}`);
		}
		verified[relPath] = sha256File(fullPath);
	}

	console.log(`[build] Verified SHA-256 for ${lockedEntries.length} locked upstream files.`);
	return verified;
}

function ensureMinimalDependencies() {
	const upstreamPkg = JSON.parse(readFileSync(join(vscodeDir, 'package.json'), 'utf8'));
	const requiredRuntime = ['minimist', 'vscode-regexpp', '@vscode/proxy-agent', 'typescript'];
	const deps = {};
	for (const name of requiredRuntime) {
		const version = name === 'typescript' ? '6.0.3' : upstreamPkg.dependencies?.[name];
		if (!version) {
			throw new Error(`Expected dependency '${name}' in upstream package.json`);
		}
		deps[name] = version;
	}

	mkdirSync(runtimeDir, { recursive: true });
	const pkgJson = {
		name: 'awacode-code-oss-exthost-runtime',
		private: true,
		type: 'module',
		dependencies: deps,
		devDependencies: {
			esbuild: '0.28.2',
		},
	};
	const pkgPath = join(runtimeDir, 'package.json');
	const desired = JSON.stringify(pkgJson, null, 2) + '\n';
	const needsInstall =
		!existsSync(pkgPath) ||
		readFileSync(pkgPath, 'utf8') !== desired ||
		!existsSync(join(runtimeDir, 'node_modules', 'esbuild', 'package.json')) ||
		requiredRuntime.some(name => !existsSync(join(runtimeDir, 'node_modules', name, 'package.json')));

	if (needsInstall) {
		if (cli.offline) {
			throw new Error(`Offline build requested but runtime dependencies are missing in ${runtimeDir}.`);
		}
		writeFileSync(pkgPath, desired, 'utf8');
		console.log(`[build] Installing minimal runtime deps (${Object.keys(deps).join(', ')}, esbuild) into ${runtimeDir}...`);
		run('npm', ['install', '--no-audit', '--no-fund'], runtimeDir);
	} else {
		console.log(`[build] Reusing minimal runtime deps in ${runtimeDir}`);
	}

	return deps;
}

function createCodeOssResolverPlugin(srcRoot, externalPackages) {
	return {
		name: 'code-oss-resolver',
		setup(build) {
			build.onResolve({ filter: /^@code-oss\// }, args => {
				const rel = args.path.slice('@code-oss/'.length).replace(/\.js$/, '.ts');
				return { path: join(srcRoot, rel) };
			});
			build.onResolve({ filter: /^[^./]/ }, args => {
				if (args.kind === 'entry-point' || isAbsolute(args.path)) {
					return null;
				}
				if (args.path.startsWith('node:')) {
					return { external: true };
				}
				if (externalPackages.has(args.path)) {
					return { external: true };
				}
				return { external: true };
			});
			build.onResolve({ filter: /\.css$/ }, args => ({
				path: args.path,
				namespace: 'empty-css',
			}));
			build.onLoad({ filter: /.*/, namespace: 'empty-css' }, () => ({ contents: '' }));
		},
	};
}

function copyStandaloneRuntimeNodeModules(sourceNodeModules, destNodeModules) {
	rmSync(destNodeModules, { recursive: true, force: true });
	mkdirSync(destNodeModules, { recursive: true });
	const excludedTopLevel = new Set(['esbuild', '@esbuild', 'typescript', '.bin', '.package-lock.json']);
	for (const entry of readdirSync(sourceNodeModules, { withFileTypes: true })) {
		if (excludedTopLevel.has(entry.name)) {
			continue;
		}
		cpSync(join(sourceNodeModules, entry.name), join(destNodeModules, entry.name), {
			recursive: true,
			dereference: true,
		});
	}
}

function ensureDistNodeModulesLink() {
	const target = join(runtimeDir, 'node_modules');
	if (cli.standalone) {
		copyStandaloneRuntimeNodeModules(target, distNodeModules);
		return;
	}
	try {
		const stat = lstatSync(distNodeModules);
		if (stat.isSymbolicLink() && realpathSync(distNodeModules) === realpathSync(target)) {
			return;
		}
		rmSync(distNodeModules, { recursive: true, force: true });
	} catch {
		// Does not exist yet.
	}
	try {
		symlinkSync(target, distNodeModules, process.platform === 'win32' ? 'junction' : 'dir');
	} catch {
		copyStandaloneRuntimeNodeModules(target, distNodeModules);
	}
}

// The desktop engine has a private URL handler per controller, not VS Code's
// renderer service worker. Change URL generation, never rewrite extension HTML.
function desktopWebviewUrls() {
	return {
		name: 'awacode-webview-urls',
		setup(build) {
			build.onLoad({ filter: /[\\/]api[\\/]common[\\/]extHostWebview\.ts$/ }, ({ path }) => {
				const input = readFileSync(path, 'utf8');
				const uri = 'return asWebviewUri(resource, this.#remoteInfo);';
				const csp = 'return webviewGenericCspSource;';
				if (!input.includes(uri) || !input.includes(csp)) {
					throw new Error('Code OSS Webview URL API changed; check the desktop resource adapter.');
				}
				const contents = input.replace(uri, [
					"if (resource.scheme === 'file' && !resource.authority) {",
					"  return resource.with({ scheme: 'awaview', authority: 'wv-' + this.#handle.toLowerCase(), path: '/file' + resource.path });",
					"}", uri,
				].join('\n')).replace(csp, "return \"'self' awaview://wv-\" + this.#handle.toLowerCase();");
				return { contents, loader: 'ts' };
			});
		},
	};
}

// Ensure the Code OSS extension host starts cleanly on Node.js 20+ (not just Node 22.10+/24):
// Code OSS 1.150.0 statically imports enableCompileCache/flushCompileCache/getCompileCacheDir
// from 'node:module' (added in Node 22.8/22.10) and uses import.meta.dirname (Node 20.11+).
function nodeRuntimeCompatibility() {
	return {
		name: 'awacode-node-runtime-compat',
		setup(build) {
			build.onLoad({ filter: /[\\/]base[\\/]node[\\/]nodeCompileCache\.ts$/ }, ({ path }) => {
				const input = readFileSync(path, 'utf8');
				const namedImport = "import { constants, enableCompileCache, flushCompileCache, getCompileCacheDir } from 'node:module';";
				const enableCall = 'const result = enableCompileCache({';
				const flushCall = 'flushCompileCache();';
				if (!input.includes(namedImport) || !input.includes(enableCall) || !input.includes(flushCall)) {
					throw new Error('Code OSS nodeCompileCache.ts API changed; check the Node runtime compatibility adapter.');
				}
				const compatImport = [
					"import * as _awaNodeModule from 'node:module';",
					"import { dirname as _awaDirname } from 'node:path';",
					"import { fileURLToPath as _awaFileURLToPath } from 'node:url';",
					"const constants: any = (_awaNodeModule as any).constants ?? {};",
					"const enableCompileCache: any = (_awaNodeModule as any).enableCompileCache;",
					"const flushCompileCache: any = (_awaNodeModule as any).flushCompileCache;",
					"const getCompileCacheDir: any = (_awaNodeModule as any).getCompileCacheDir;",
				].join('\n');
				const contents = input
					.replace(namedImport, compatImport)
					.replace(enableCall, `if (typeof enableCompileCache !== 'function') {\n\t\treturn false;\n\t}\n\t${enableCall}`)
					.replace(flushCall, 'flushCompileCache?.();')
					.replaceAll('import.meta.dirname', '(import.meta.dirname ?? _awaDirname(_awaFileURLToPath(import.meta.url)))');
				return { contents, loader: 'ts' };
			});
			build.onLoad({ filter: /[\\/]api[\\/]node[\\/]extHostExtensionService\.ts$/ }, ({ path }) => {
				const input = readFileSync(path, 'utf8');
				if (!input.includes('import.meta.dirname')) {
					return null;
				}
				const shim = "import { dirname as _awaExtDirname } from 'node:path';\nimport { fileURLToPath as _awaExtFileURLToPath } from 'node:url';\n";
				const contents = shim + input.replaceAll(
					'import.meta.dirname',
					'(import.meta.dirname ?? _awaExtDirname(_awaExtFileURLToPath(import.meta.url)))'
				);
				return { contents, loader: 'ts' };
			});
		},
	};
}

// Only the isolated probe bundle changes registration operands in the paired ExtHost.
// This transports genuine registration ownership; the bridge never guesses from active extensions.
function stageBRegistrationOperands() {
	return {
		name: 'awacode-chat-stage-b-registration',
		setup(build) {
			build.onLoad({ filter: /[\\/]api[\\/]common[\\/]extHost(ChatSessions|CustomEditors)\.ts$/ }, ({ path }) => {
				let contents = readFileSync(path, 'utf8');
				const adapt = (old, next) => {
					if (contents.split(old).length !== 2) throw new Error('Locked Stage B registration site changed: ' + path);
					contents = contents.replace(old, next);
				};
				if (path.endsWith('extHostChatSessions.ts')) {
					adapt('!!provider.resolveChatSessionItem);', '!!provider.resolveChatSessionItem, extension.identifier.value);');
					adapt('!!resolveChatSessionItemHandler);', '!!resolveChatSessionItemHandler, extension.identifier.value);');
				} else {
					adapt('}, !!options.supportsMultipleEditorsPerDocument, shouldSerializeBuffersForPostMessage(extension));',
						'}, !!options.supportsMultipleEditorsPerDocument, shouldSerializeBuffersForPostMessage(extension), !isCustomEditorProviderWithEditingCapability(provider));');
				}
				return { contents, loader: 'ts' };
			});
		},
	};
}

async function bundle() {
	ensureUpstreamSource();
	const verifiedHashes = verifySourceHashes();
	const runtimeDeps = ensureMinimalDependencies();

	const esbuildUrl = pathToFileURL(join(runtimeDir, 'node_modules', 'esbuild', 'lib', 'main.js')).href;
	const esbuild = await import(esbuildUrl);

	mkdirSync(distDir, { recursive: true });
	writeFileSync(join(distDir, 'package.json'), JSON.stringify({ type: 'module' }, null, 2) + '\n', 'utf8');
	ensureDistNodeModulesLink();

	const upstreamProduct = JSON.parse(readFileSync(join(vscodeDir, 'product.json'), 'utf8'));
	const upstreamPkg = JSON.parse(readFileSync(join(vscodeDir, 'package.json'), 'utf8'));
	const ossProduct = {
		...upstreamProduct,
		version: baseline.version,
		commit: baseline.commit,
		quality: 'oss',
	};
	const ossPackage = {
		name: upstreamPkg.name,
		version: baseline.version,
		license: upstreamPkg.license,
	};

	const productBanner = [
		`// Built from MIT Code OSS with AwA.Code webview resource adaptation (microsoft/vscode@${baseline.commit}).`,
		`globalThis._VSCODE_PRODUCT_JSON = ${JSON.stringify(ossProduct)};`,
		`globalThis._VSCODE_PACKAGE_JSON = ${JSON.stringify(ossPackage)};`,
	].join('\n');

	const externals = new Set(Object.keys(runtimeDeps));
	const srcRoot = join(vscodeDir, 'src');

	const extHostOut = join(distDir, 'extHostProcess.mjs');
	const extHostResult = await esbuild.build({
		entryPoints: [join(srcRoot, 'vs/workbench/api/node/extensionHostProcess.ts')],
		bundle: true,
		platform: 'node',
		format: 'esm',
		target: 'node20',
		outfile: extHostOut,
		metafile: true,
		banner: { js: productBanner },
		plugins: [desktopWebviewUrls(), nodeRuntimeCompatibility(), ...(cli.chatStageB ? [stageBRegistrationOperands()] : []), createCodeOssResolverPlugin(srcRoot, externals)],
	});

	const bridgeOut = join(distDir, 'bridge.mjs');
	const bridgeResult = await esbuild.build({
		entryPoints: [join(here, 'bridge.ts')],
		bundle: true,
		platform: 'node',
		format: 'esm',
		target: 'node20',
		outfile: bridgeOut,
		metafile: true,
		banner: { js: productBanner },
		define: { __AWA_CHAT_STAGE_B__: String(cli.chatStageB) },
		plugins: [createCodeOssResolverPlugin(srcRoot, externals)],
	});

	// Use the SDK location that Volar resolves from vscode.env.appRoot.
	const extensionsDir = join(distDir, 'extensions');
	const sdk = join(extensionsDir, 'node_modules', 'typescript');
	mkdirSync(dirname(sdk), { recursive: true });
	rmSync(sdk, { recursive: true, force: true });
	cpSync(join(runtimeDir, 'node_modules', 'typescript'), sdk, { recursive: true });
	const typescriptExtensionSource = join(here, 'typescript-language-features');
	const typescriptExtension = join(extensionsDir, 'typescript-language-features');
	// Volar decorates this conventional Code OSS entry before TypeScript activates.
	mkdirSync(join(typescriptExtension, 'dist'), { recursive: true });
	copyFileSync(join(typescriptExtensionSource, 'package.json'), join(typescriptExtension, 'package.json'));
	copyFileSync(join(typescriptExtensionSource, 'extension.cjs'), join(typescriptExtension, 'dist', 'extension.js'));
	copyFileSync(join(typescriptExtensionSource, 'tsserver-lifetime.cjs'), join(typescriptExtension, 'dist', 'tsserver-lifetime.cjs'));

	// Bundled built-in vscode.git and vscode.git-base compatibility extensions.
	for (const builtinName of ['git-base', 'git']) {
		const srcDir = join(here, builtinName);
		const dstDir = join(extensionsDir, builtinName);
		mkdirSync(join(dstDir, 'dist'), { recursive: true });
		copyFileSync(join(srcDir, 'package.json'), join(dstDir, 'package.json'));
		copyFileSync(join(srcDir, 'extension.cjs'), join(dstDir, 'dist', 'extension.js'));
	}

	const licenseOut = join(distDir, 'CODE_OSS_LICENSE.txt');
	copyFileSync(join(vscodeDir, 'LICENSE.txt'), licenseOut);
	copyFileSync(join(here, 'THIRD_PARTY_NOTICES.md'), join(distDir, 'THIRD_PARTY_NOTICES.md'));

	const manifest = {
		protocolVersion: PROTOCOL_VERSION,
		...(cli.chatStageB ? { experimentalProbe: 'chat-stage-b' } : {}),
		source: {
			repository: UPSTREAM_REPO,
			license: 'MIT',
			version: baseline.version,
			commit: baseline.commit,
			verifiedSha256: verifiedHashes,
		},
		runtime: {
			node: process.versions.node,
			modules: process.versions.modules,
			platform: process.platform,
			arch: process.arch,
			minimalDependencies: runtimeDeps,
		},
		artifacts: {
			extHostProcess: {
				path: extHostOut,
				sha256: sha256File(extHostOut),
				bundledSourceFiles: Object.keys(extHostResult.metafile.inputs).length,
			},
			bridge: {
				path: bridgeOut,
				sha256: sha256File(bridgeOut),
				bundledSourceFiles: Object.keys(bridgeResult.metafile.inputs).length,
			},
			licenseFile: licenseOut,
		},
	};

	const manifestPath = join(distDir, 'manifest.json');
	writeFileSync(manifestPath, JSON.stringify(manifest, null, 2) + '\n', 'utf8');
	console.log(`[build] Success! Artifacts written to ${distDir}`);
	console.log(JSON.stringify(manifest, null, 2));
}

bundle().catch(err => {
	console.error(err);
	process.exit(1);
});
