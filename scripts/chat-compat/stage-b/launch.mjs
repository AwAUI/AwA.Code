import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { access, mkdir, readFile, realpath, unlink, writeFile } from 'node:fs/promises';
import { homedir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';

const [rootArg, desktopArg, ...flags] = process.argv.slice(2);
assert.ok(rootArg && desktopArg && flags.every(x => x === '--agent' || x === '--fixture-controls'),
  'Usage: node launch.mjs <prepared-root> <probe AwA Code.dll or AwA Code> [--agent] [--fixture-controls]');
const lock = JSON.parse(await readFile(new URL('../codex.lock.json', import.meta.url), 'utf8'));
// Preserve the launcher spelling (macOS /var can resolve to /private/var) for the probe profile check.
const root = resolve(rootArg);
const desktop = await realpath(desktopArg);
const managed = desktop.endsWith('.dll');
assert.ok(managed || (process.platform === 'darwin' && basename(desktop) === 'AwA Code'), 'Expected the Stage B desktop executable');
assert.ok(basename(root).startsWith('awa-chat-stage-b-'));
assert.equal(await readFile(join(root, 'isolated-chat-stage-b'), 'utf8'), lock.archive.sha256);
const allowed = ['PATH', 'TMPDIR', 'USER', 'LOGNAME', 'SHELL', 'LANG', 'LC_ALL', '__CF_USER_TEXT_ENCODING'];
const env = Object.fromEntries(allowed.filter(key => process.env[key] !== undefined).map(key => [key, process.env[key]]));
Object.assign(env, { HOME: join(root, 'home'), AWA_STAGE_B_MODEL_REPORT: join(root, 'model.ndjson') });
if (flags.includes('--fixture-controls')) env.AWACODE_CHAT_STAGE_B_SHOW_FIXTURE = '1';
let logFile;
if (flags.includes('--agent')) {
  const run = randomUUID().replaceAll('-', '');
  const debugDir = join(homedir(), 'Library/Application Support/AwAUI/debug-v1');
  await mkdir(debugDir, { recursive: true, mode: 0o700 });
  logFile = join(debugDir, run + '.log');
  await writeFile(logFile, '', { flag: 'wx', mode: 0o600 });
  env.AWAUI_AGENT_RUN = run;
  env.AWAUI_AGENT_INPUT = run;
  env.AWAUI_AGENT_PROJECT = resolve(dirname(fileURLToPath(import.meta.url)), '../../../src/AwA.Code.Desktop/AwA.Code.Desktop.csproj');
}
const installedDotnet = join(homedir(), '.dotnet', 'dotnet');
const dotnet = await access(installedDotnet).then(() => installedDotnet, () => 'dotnet');
const args = ['--chat-stage-b-probe', root];
if (managed) args.unshift(desktop);
const child = spawn(managed ? dotnet : desktop, args, { env, cwd: root, detached: true, stdio: 'inherit' });
console.log(`Isolated Sessions window PID: ${child.pid}`);
const relay = () => signalGroup('SIGTERM');
process.on('SIGINT', relay);
process.on('SIGTERM', relay);
try {
  const [code] = await once(child, 'exit');
  process.exitCode = code ?? 1;
} finally {
  signalGroup('SIGTERM');
  if (child.pid) {
    for (let i = 0; i < 10 && signalGroup(0); i++) await delay(50);
    signalGroup('SIGKILL');
  }
  if (logFile) await unlink(logFile);
}

function signalGroup(signal) {
  if (!child.pid) return false;
  try { process.kill(-child.pid, signal); return true; }
  catch (error) { if (error.code !== 'ESRCH') throw error; return false; }
}
