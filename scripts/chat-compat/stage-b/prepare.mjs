import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { cp, mkdir, mkdtemp, readFile, realpath, rm, stat, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';

const here = dirname(fileURLToPath(import.meta.url));
const lock = JSON.parse(await readFile(join(here, '..', 'codex.lock.json'), 'utf8'));
assert.equal(process.platform, 'darwin');
assert.equal(process.arch, 'arm64');
const [archiveParam, bundleParam] = process.argv.slice(2);
assert.ok(archiveParam && bundleParam, 'Usage: node prepare.mjs <locked.vsix> <probe-bundle>');
const archive = await realpath(archiveParam);
const bundle = await realpath(bundleParam);
const manifest = JSON.parse(await readFile(join(bundle, 'manifest.json'), 'utf8'));
assert.equal(manifest.experimentalProbe, 'chat-stage-b');
assert.equal(manifest.source.commit, lock.reference.commit);
const root = await mkdtemp(join(tmpdir(), 'awa-chat-stage-b-'));
try {
  // Verify a private snapshot before passing it on to the unpacker.
  const snapshot = join(root, 'verified.vsix');
  await cp(archive, snapshot, { errorOnExist: true, force: false });
  assert.equal((await stat(snapshot)).size, lock.archive.bytes);
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(snapshot)) hash.update(chunk);
  assert.equal(hash.digest('hex'), lock.archive.sha256);
  const destination = join(root, 'extension-extract');
  const extracted = spawnSync('/usr/bin/unzip', ['-q', snapshot, 'extension/*', '-d', destination], { timeout: 180_000 });
  assert.equal(extracted.status, 0, 'Failed to extract the hash-locked bundle');
  const { rename } = await import('node:fs/promises');
  for (const path of ['extensions', 'workspace', 'profile/host-data', 'home', 'codex-home']) await mkdir(join(root, path), { recursive: true });
  await rename(join(destination, 'extension'), join(root, 'extensions', 'codex'));
  await cp(join(here, 'fixture'), join(root, 'extensions', 'fixture'), { recursive: true });
  // Preserve the probe module dependency link to the verified offline cache.
  await cp(bundle, join(root, 'bundle'), { recursive: true, verbatimSymlinks: true, filter: source => source !== join(bundle, 'desktop') });
  await writeFile(join(root, 'codex-home', 'config.toml'), 'cli_auth_credentials_store = "file"\n');
  await writeFile(join(root, 'isolated-chat-stage-b'), lock.archive.sha256);
  await rm(snapshot);
  console.log(root);
} catch (error) {
  await rm(root, { recursive: true, force: true });
  throw error;
}
