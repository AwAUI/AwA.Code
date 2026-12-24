#!/usr/bin/env node
// Cross-platform Native AOT release packager & update-manifest generator for AwA.Code.
// Produces both native platform installers (.dmg, Inno Setup .exe, .deb, .rpm, .AppImage) and
// archive payloads (.zip / .tar.gz) consumed by the built-in in-app auto-updater.
// Zero external npm dependencies (Node.js 20+ built-ins only).

import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import {
  chmodSync,
  cpSync,
  existsSync,
  mkdirSync,
  readdirSync,
  readFileSync,
  rmSync,
  statSync,
  symlinkSync,
  writeFileSync,
} from 'node:fs';
import { basename, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = fileURLToPath(new URL('.', import.meta.url));
const repoRoot = resolve(here, '..');
const assetsDir = join(repoRoot, 'assets');
const defaultMacEntitlements = join(assetsDir, 'macos', 'entitlements.plist');
const defaultWinIss = join(assetsDir, 'windows', 'AwACodeSetup.iss');

function parseArgs(argv) {
  const args = { _: [] };
  for (let i = 0; i < argv.length; i++) {
    const token = argv[i];
    if (token.startsWith('--')) {
      const key = token.slice(2);
      const next = argv[i + 1];
      if (next !== undefined && !next.startsWith('--')) {
        args[key] = next;
        i++;
      } else {
        args[key] = true;
      }
    } else {
      args._.push(token);
    }
  }
  return args;
}

function formatArgsForLog(cmdArgs) {
  const redacted = [];
  for (let i = 0; i < cmdArgs.length; i++) {
    const arg = cmdArgs[i];
    redacted.push(arg);
    if (arg === '--password' || arg === '-P') {
      if (i + 1 < cmdArgs.length) {
        redacted.push('***');
        i++;
      }
    }
  }
  return redacted.join(' ');
}

function run(cmd, cmdArgs, cwd = repoRoot) {
  console.log(`[release] $ ${cmd} ${formatArgsForLog(cmdArgs)}`);
  const res = spawnSync(cmd, cmdArgs, { cwd, stdio: 'inherit', env: process.env });
  if (res.error) throw res.error;
  if (res.status !== 0) {
    throw new Error(`Command failed (${res.status}): ${cmd} ${formatArgsForLog(cmdArgs)}`);
  }
}

function sleepSync(ms) {
  Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
}

function walkFiles(dir, out = []) {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name);
    if (entry.isDirectory()) {
      walkFiles(full, out);
    } else if (entry.isFile()) {
      out.push(full);
    }
  }
  return out;
}

function computeDirectorySizeKiB(dir) {
  let totalBytes = 0;
  for (const file of walkFiles(dir)) {
    totalBytes += statSync(file).size;
  }
  return Math.max(1, Math.ceil(totalBytes / 1024));
}

function signMacAppBundle(appDir, exePath, signIdentity, entitlementsPath, cwd) {
  const isDeveloperId = signIdentity !== '-';
  const baseFlags = ['--force', '--sign', signIdentity];
  if (isDeveloperId) {
    baseFlags.push('--options', 'runtime', '--timestamp');
    if (entitlementsPath && existsSync(entitlementsPath)) {
      baseFlags.push('--entitlements', entitlementsPath);
    }
  }

  // Sign nested dynamic libraries / Mach-O native addons inside-out across Contents/ before sealing the .app bundle.
  const contentsDir = join(appDir, 'Contents');
  const nestedBinaries = walkFiles(contentsDir).filter((filePath) => {
    if (filePath === exePath) return false;
    return filePath.endsWith('.dylib') || filePath.endsWith('.so') || filePath.endsWith('.node');
  });

  for (const bin of nestedBinaries) {
    run('codesign', [...baseFlags, bin], cwd);
  }

  run('codesign', [...baseFlags, appDir], cwd);
  run('codesign', ['--verify', '--deep', '--strict', '--verbose=2', appDir], cwd);
}

function notarizeAndStapleMacApp(appDir, stageRoot, appleId, teamId, appPassword) {
  const submitZip = join(stageRoot, 'notarize-submit.zip');
  rmSync(submitZip, { force: true });
  run('ditto', ['-c', '-k', '--sequesterRsrc', '--keepParent', basename(appDir), submitZip], stageRoot);
  try {
    run(
      'xcrun',
      [
        'notarytool',
        'submit',
        submitZip,
        '--apple-id',
        appleId,
        '--team-id',
        teamId,
        '--password',
        appPassword,
        '--wait',
      ],
      stageRoot
    );
    run('xcrun', ['stapler', 'staple', appDir], stageRoot);
    run('xcrun', ['stapler', 'validate', appDir], stageRoot);
  } finally {
    rmSync(submitZip, { force: true });
  }
}

function createSignedMacDmg({
  appDir,
  stageRoot,
  dmgPath,
  version,
  signIdentity,
  shouldNotarize,
  appleId,
  teamId,
  appPassword,
}) {
  const dmgRoot = join(stageRoot, 'dmg-root');
  rmSync(dmgRoot, { recursive: true, force: true });
  mkdirSync(dmgRoot, { recursive: true });
  rmSync(dmgPath, { force: true });

  // Use ditto so macOS extended attributes, code signature, and stapled ticket are preserved verbatim.
  run('ditto', [appDir, join(dmgRoot, basename(appDir))], stageRoot);
  symlinkSync('/Applications', join(dmgRoot, 'Applications'));

  const volName = `AwA Code ${version}`;
  let created = false;
  for (let attempt = 1; attempt <= 3; attempt++) {
    try {
      run(
        'hdiutil',
        [
          'create',
          '-volname',
          volName,
          '-srcfolder',
          dmgRoot,
          '-ov',
          '-format',
          'UDZO',
          '-imagekey',
          'zlib-level=9',
          dmgPath,
        ],
        stageRoot
      );
      created = true;
      break;
    } catch (err) {
      if (attempt === 3) throw err;
      console.warn(`[release] hdiutil attempt ${attempt} failed, retrying after 2s: ${err.message}`);
      rmSync(dmgPath, { force: true });
      sleepSync(2000);
    }
  }
  if (!created || !existsSync(dmgPath)) {
    throw new Error(`Failed to create macOS DMG: ${dmgPath}`);
  }

  if (signIdentity !== '-') {
    run('codesign', ['--force', '--sign', signIdentity, '--timestamp', dmgPath], stageRoot);
    run('codesign', ['--verify', '--verbose=2', dmgPath], stageRoot);
    if (shouldNotarize) {
      run(
        'xcrun',
        [
          'notarytool',
          'submit',
          dmgPath,
          '--apple-id',
          appleId,
          '--team-id',
          teamId,
          '--password',
          appPassword,
          '--wait',
        ],
        stageRoot
      );
      run('xcrun', ['stapler', 'staple', dmgPath], stageRoot);
      run('xcrun', ['stapler', 'validate', dmgPath], stageRoot);
    }
  }
}

function sha256File(filePath) {
  return createHash('sha256').update(readFileSync(filePath)).digest('hex');
}

function recordAssetArtifact(filePath, format) {
  const fileName = basename(filePath);
  const sha256 = sha256File(filePath);
  const size = statSync(filePath).size;
  writeFileSync(`${filePath}.sha256`, `${sha256}  ${fileName}\n`, 'utf8');
  console.log(`[release] Packaged ${fileName} (${size} bytes, sha256=${sha256})`);
  return { fileName, size, sha256, format };
}

function copyPublishedFiles(srcDir, dstDir, { excludeExtensionHost = false } = {}) {
  mkdirSync(dstDir, { recursive: true });
  for (const entry of readdirSync(srcDir, { withFileTypes: true })) {
    const name = entry.name;
    // Exclude debug symbols & macOS AppleDouble files from end-user archives
    if (
      name.endsWith('.pdb') ||
      name.endsWith('.dbg') ||
      name.endsWith('.dSYM') ||
      name.startsWith('._') ||
      name === '.DS_Store' ||
      (excludeExtensionHost && name === 'extension-host')
    ) {
      continue;
    }
    cpSync(join(srcDir, name), join(dstDir, name), { recursive: true });
  }
}

function copyExtensionHostIfPresent(extHostDir, targetDir) {
  if (!extHostDir || !existsSync(extHostDir)) return;
  const bridge = join(extHostDir, 'bridge.mjs');
  const extHost = join(extHostDir, 'extHostProcess.mjs');
  if (!existsSync(bridge) || !existsSync(extHost)) {
    throw new Error(`Extension host directory '${extHostDir}' is missing bridge.mjs or extHostProcess.mjs`);
  }
  cpSync(extHostDir, join(targetDir, 'extension-host'), { recursive: true });
}

function resolveEffectiveExtHostDir(explicitExtHostDir, publishDir) {
  if (explicitExtHostDir) return explicitExtHostDir;
  const publishedExtHost = join(publishDir, 'extension-host');
  return existsSync(join(publishedExtHost, 'bridge.mjs')) ? publishedExtHost : '';
}

function escapeXml(value) {
  return String(value)
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&apos;');
}

function toNumericFourPartVersion(version) {
  const base = String(version).split('-')[0].split('+')[0];
  const parts = base.split('.').map((p) => {
    const n = Number.parseInt(p, 10);
    return Number.isFinite(n) && n >= 0 ? n : 0;
  });
  while (parts.length < 4) parts.push(0);
  return parts.slice(0, 4).join('.');
}

function toDebVersion(version) {
  const dash = version.indexOf('-');
  return dash >= 0 ? `${version.slice(0, dash)}~${version.slice(dash + 1)}` : version;
}

function toRpmVersionAndRelease(version) {
  const dash = version.indexOf('-');
  if (dash < 0) {
    return { rpmVersion: version, rpmRelease: '1' };
  }
  const base = version.slice(0, dash);
  const pre = version.slice(dash + 1).replace(/[^0-9A-Za-z.]/g, '.');
  return { rpmVersion: base, rpmRelease: `0.1.${pre}` };
}

function buildInfoPlist(version) {
  const shortVersion = escapeXml(version.split('-')[0]);
  const fullVersion = escapeXml(version);
  return `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key>
  <string>en</string>
  <key>CFBundleLocalizations</key>
  <array><string>en</string><string>zh-Hans</string></array>
  <key>CFBundleDisplayName</key>
  <string>AwA Code</string>
  <key>CFBundleExecutable</key>
  <string>AwA Code</string>
  <key>CFBundleIconFile</key>
  <string>app-icon.icns</string>
  <key>CFBundleIconName</key>
  <string>AppIcon</string>
  <key>CFBundleIdentifier</key>
  <string>com.awa.code</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleName</key>
  <string>AwA Code</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${shortVersion}</string>
  <key>CFBundleVersion</key>
  <string>${fullVersion}</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>NSSupportsAutomaticGraphicsSwitching</key>
  <true/>
  <key>CFBundleDocumentTypes</key>
  <array>
    <dict>
      <key>CFBundleTypeName</key>
      <string>Source Code</string>
      <key>CFBundleTypeRole</key>
      <string>Editor</string>
      <key>LSItemContentTypes</key>
      <array>
        <string>public.source-code</string>
        <string>public.text</string>
        <string>public.plain-text</string>
        <string>net.daringfireball.markdown</string>
        <string>public.json</string>
        <string>public.xml</string>
        <string>public.folder</string>
      </array>
    </dict>
    <dict>
      <key>CFBundleTypeName</key>
      <string>AwA Code Workspace</string>
      <key>CFBundleTypeRole</key>
      <string>Editor</string>
      <key>CFBundleTypeExtensions</key>
      <array>
        <string>code-workspace</string>
      </array>
    </dict>
  </array>
</dict>
</plist>
`;
}

function buildLinuxDesktopEntry({ execPath = '"AwA Code" %F', iconName = 'app-icon-256' } = {}) {
  return `[Desktop Entry]
Name=AwA Code
Comment=Native .NET desktop code editor built with AwAUI and AwA.Arc
Exec=${execPath}
Icon=${iconName}
Terminal=false
Type=Application
Categories=Development;IDE;TextEditor;
MimeType=text/plain;inode/directory;
StartupNotify=true
StartupWMClass=com.awa.code
`;
}

function buildWindowsCliShim() {
  return (
    '@echo off\r\n' +
    'setlocal\r\n' +
    'for %%A in (%*) do (\r\n' +
    '  if /I "%%~A"=="-h" goto :fg\r\n' +
    '  if /I "%%~A"=="--help" goto :fg\r\n' +
    '  if /I "%%~A"=="-v" goto :fg\r\n' +
    '  if /I "%%~A"=="--version" goto :fg\r\n' +
    '  if /I "%%~A"=="-w" goto :fg\r\n' +
    '  if /I "%%~A"=="--wait" goto :fg\r\n' +
    ')\r\n' +
    'start "" "%~dp0..\\AwA Code.exe" %*\r\n' +
    'exit /b 0\r\n' +
    ':fg\r\n' +
    '"%~dp0..\\AwA Code.exe" %*\r\n' +
    'exit /b %ERRORLEVEL%\r\n'
  );
}

function buildWindowsGitBashShim() {
  return `#!/bin/sh
# AwA.Code CLI launcher
DIR="$(CDPATH= cd -- "$(dirname -- "$0")" && pwd -P)"
EXE="$DIR/../AwA Code.exe"
WAIT=0
for arg in "$@"; do
  case "$arg" in
    -h|--help|-v|--version|-w|--wait) WAIT=1 ;;
  esac
done
if [ "$WAIT" = "1" ]; then
  exec "$EXE" "$@"
else
  "$EXE" "$@" >/dev/null 2>&1 &
fi
`;
}

function buildMacCliShim() {
  return `#!/bin/sh
# AwA.Code CLI launcher
SELF="$0"
while [ -L "$SELF" ]; do
  DIR="$(CDPATH= cd -- "$(dirname -- "$SELF")" && pwd -P)"
  TARGET="$(readlink "$SELF")"
  case "$TARGET" in
    /*) SELF="$TARGET" ;;
    *) SELF="$DIR/$TARGET" ;;
  esac
done
BIN_DIR="$(CDPATH= cd -- "$(dirname -- "$SELF")" && pwd -P)"
CONTENTS_DIR="$(CDPATH= cd -- "$BIN_DIR/../.." && pwd -P)"
EXE="$CONTENTS_DIR/MacOS/AwA Code"
if [ ! -x "$EXE" ]; then
  echo "awacode: executable not found at $EXE" >&2
  exit 1
fi
WAIT=0
for arg in "$@"; do
  case "$arg" in
    -h|--help|-v|--version|-w|--wait) WAIT=1 ;;
  esac
done
if [ "$WAIT" = "1" ]; then
  exec "$EXE" "$@"
else
  nohup "$EXE" "$@" >/dev/null 2>&1 </dev/null &
fi
`;
}

function buildLinuxCliShim(execTarget = '/opt/awa-code/AwA Code') {
  return `#!/bin/sh
# AwA.Code CLI launcher
EXE="${execTarget}"
WAIT=0
for arg in "$@"; do
  case "$arg" in
    -h|--help|-v|--version|-w|--wait) WAIT=1 ;;
  esac
done
if [ "$WAIT" = "1" ]; then
  exec "$EXE" "$@"
else
  nohup "$EXE" "$@" >/dev/null 2>&1 </dev/null &
fi
`;
}

function buildLinuxPortableCliShim() {
  return `#!/bin/sh
# AwA.Code CLI launcher
SELF="$0"
while [ -L "$SELF" ]; do
  DIR="$(CDPATH= cd -- "$(dirname -- "$SELF")" && pwd -P)"
  TARGET="$(readlink "$SELF")"
  case "$TARGET" in
    /*) SELF="$TARGET" ;;
    *) SELF="$DIR/$TARGET" ;;
  esac
done
BIN_DIR="$(CDPATH= cd -- "$(dirname -- "$SELF")" && pwd -P)"
EXE="$BIN_DIR/../AwA Code"
WAIT=0
for arg in "$@"; do
  case "$arg" in
    -h|--help|-v|--version|-w|--wait) WAIT=1 ;;
  esac
done
if [ "$WAIT" = "1" ]; then
  exec "$EXE" "$@"
else
  nohup "$EXE" "$@" >/dev/null 2>&1 </dev/null &
fi
`;
}

function resolveInnoSetupCompiler(explicitPath) {
  const candidates = [];
  if (explicitPath) candidates.push(explicitPath);
  if (process.env.ISCC_PATH) candidates.push(process.env.ISCC_PATH);
  if (process.env['ProgramFiles(x86)']) {
    candidates.push(join(process.env['ProgramFiles(x86)'], 'Inno Setup 6', 'ISCC.exe'));
  }
  if (process.env.ProgramFiles) {
    candidates.push(join(process.env.ProgramFiles, 'Inno Setup 6', 'ISCC.exe'));
  }
  if (process.env.LOCALAPPDATA) {
    candidates.push(join(process.env.LOCALAPPDATA, 'Programs', 'Inno Setup 6', 'ISCC.exe'));
  }

  for (const candidate of candidates) {
    if (candidate && existsSync(candidate)) return candidate;
  }

  const probe = spawnSync('where', ['ISCC.exe'], { encoding: 'utf8' });
  if (probe.status === 0 && probe.stdout) {
    const first = probe.stdout.split(/\r?\n/).map((s) => s.trim()).find(Boolean);
    if (first && existsSync(first)) return first;
  }

  return '';
}

function detectInnoSetupArchForX64(isccPath) {
  const probe = spawnSync(isccPath, ['/?'], { encoding: 'utf8' });
  const text = `${probe.stdout || ''}\n${probe.stderr || ''}`;
  const match = text.match(/Inno Setup\s+(\d+)\.(\d+)/i);
  if (match) {
    const major = Number.parseInt(match[1], 10);
    const minor = Number.parseInt(match[2], 10);
    if (major < 6 || (major === 6 && minor < 3)) {
      return 'x64';
    }
  }
  return 'x64compatible';
}

function createWindowsInnoInstaller({ bundleDir, outDir, rid, version, isccOverride }) {
  const isccPath = resolveInnoSetupCompiler(isccOverride);
  if (!isccPath) {
    throw new Error(
      'Inno Setup compiler (ISCC.exe) not found. Install Inno Setup 6 or pass --iscc <path> / --skip-installers.'
    );
  }
  if (!existsSync(defaultWinIss)) {
    throw new Error(`Inno Setup script not found: ${defaultWinIss}`);
  }

  const baseName = `AwA.Code-Setup-${version}-${rid}`;
  const exePath = join(outDir, `${baseName}.exe`);
  rmSync(exePath, { force: true });

  const archAllowed = rid === 'win-arm64' ? 'arm64' : detectInnoSetupArchForX64(isccPath);
  const numericVersion = toNumericFourPartVersion(version);
  const icoSrc = join(assetsDir, 'app-icon.ico');

  const isccArgs = [
    `/DAppVersion=${version}`,
    `/DAppNumericVersion=${numericVersion}`,
    `/DArchAllowed=${archAllowed}`,
    `/DSourceDir=${bundleDir}`,
    `/DOutputDir=${outDir}`,
    `/DOutputBaseFilename=${baseName}`,
  ];
  if (existsSync(icoSrc)) {
    isccArgs.push(`/DIconFile=${icoSrc}`);
  }
  isccArgs.push(defaultWinIss);

  run(isccPath, isccArgs, repoRoot);

  if (!existsSync(exePath)) {
    throw new Error(`Expected Windows installer not produced: ${exePath}`);
  }
  return exePath;
}

function buildLinuxInstallTree(bundleDir, treeRoot) {
  rmSync(treeRoot, { recursive: true, force: true });
  const optAppDir = join(treeRoot, 'opt', 'awa-code');
  const usrBinDir = join(treeRoot, 'usr', 'bin');
  const applicationsDir = join(treeRoot, 'usr', 'share', 'applications');
  const hicolorDir = join(treeRoot, 'usr', 'share', 'icons', 'hicolor', '256x256', 'apps');
  const pixmapsDir = join(treeRoot, 'usr', 'share', 'pixmaps');

  mkdirSync(optAppDir, { recursive: true });
  mkdirSync(usrBinDir, { recursive: true });
  mkdirSync(applicationsDir, { recursive: true });
  mkdirSync(hicolorDir, { recursive: true });
  mkdirSync(pixmapsDir, { recursive: true });

  for (const entry of readdirSync(bundleDir, { withFileTypes: true })) {
    if (entry.name === 'awa-code.desktop' || entry.name === 'app-icon-256.png') {
      continue;
    }
    cpSync(join(bundleDir, entry.name), join(optAppDir, entry.name), { recursive: true });
  }
  chmodSync(join(optAppDir, 'AwA Code'), 0o755);

  const linuxCliScript = buildLinuxCliShim('/opt/awa-code/AwA Code');
  const primaryCliPath = join(usrBinDir, 'awacode');
  writeFileSync(primaryCliPath, linuxCliScript, 'utf8');
  chmodSync(primaryCliPath, 0o755);

  const legacyCliPath = join(usrBinDir, 'awa-code');
  writeFileSync(legacyCliPath, linuxCliScript, 'utf8');
  chmodSync(legacyCliPath, 0o755);

  const desktopPath = join(applicationsDir, 'awa-code.desktop');
  writeFileSync(
    desktopPath,
    buildLinuxDesktopEntry({ execPath: '"/opt/awa-code/AwA Code" %F', iconName: 'awa-code' }),
    'utf8'
  );
  chmodSync(desktopPath, 0o644);

  const iconSrc = join(assetsDir, 'app-icon-256.png');
  if (existsSync(iconSrc)) {
    const hicolorIcon = join(hicolorDir, 'awa-code.png');
    const pixmapIcon = join(pixmapsDir, 'awa-code.png');
    cpSync(iconSrc, hicolorIcon);
    cpSync(iconSrc, pixmapIcon);
    chmodSync(hicolorIcon, 0o644);
    chmodSync(pixmapIcon, 0o644);
  }
}

function createLinuxDebPackage({ installTreeRoot, stageRoot, outDir, rid, version }) {
  const debArch = rid === 'linux-arm64' ? 'arm64' : 'amd64';
  const debVersion = toDebVersion(version);
  const debRoot = join(stageRoot, 'deb-root');
  rmSync(debRoot, { recursive: true, force: true });
  cpSync(installTreeRoot, debRoot, { recursive: true });

  const installedSizeKiB = computeDirectorySizeKiB(debRoot);
  const debianDir = join(debRoot, 'DEBIAN');
  mkdirSync(debianDir, { recursive: true });
  chmodSync(debianDir, 0o755);

  const control = `Package: awa-code
Version: ${debVersion}
Section: devel
Priority: optional
Architecture: ${debArch}
Installed-Size: ${installedSizeKiB}
Maintainer: AwAUI <support@awaui.com>
Homepage: https://github.com/AwAUI/AwA.Code
Depends: libx11-6, zlib1g, libstdc++6
Description: AwA Code - Native .NET desktop code editor
 Native cross-platform desktop code editor built with .NET 11, AwAUI, and AwA.Arc.
`;
  const controlPath = join(debianDir, 'control');
  writeFileSync(controlPath, control, 'utf8');
  chmodSync(controlPath, 0o644);

  const debPath = join(outDir, `AwA.Code-${version}-${rid}.deb`);
  rmSync(debPath, { force: true });
  run('dpkg-deb', ['--root-owner-group', '--build', debRoot, debPath], stageRoot);
  return debPath;
}

function createLinuxRpmPackage({ installTreeRoot, stageRoot, outDir, rid, version }) {
  const rpmArch = rid === 'linux-arm64' ? 'aarch64' : 'x86_64';
  const { rpmVersion, rpmRelease } = toRpmVersionAndRelease(version);
  const rpmTopDir = join(stageRoot, 'rpmbuild');
  rmSync(rpmTopDir, { recursive: true, force: true });
  for (const sub of ['BUILD', 'BUILDROOT', 'RPMS', 'SOURCES', 'SPECS', 'SRPMS']) {
    mkdirSync(join(rpmTopDir, sub), { recursive: true });
  }

  const hasIcon = existsSync(join(installTreeRoot, 'usr', 'share', 'icons', 'hicolor', '256x256', 'apps', 'awa-code.png'));
  const iconFilesBlock = hasIcon
    ? '/usr/share/icons/hicolor/256x256/apps/awa-code.png\n/usr/share/pixmaps/awa-code.png\n'
    : '';

  const specContent = `%global debug_package %{nil}
%global _build_id_links none
%global __os_install_post %{nil}
%global __brp_strip %{nil}
%global __brp_strip_comment_note %{nil}

Name:           awa-code
Version:        ${rpmVersion}
Release:        ${rpmRelease}
Summary:        Native .NET desktop code editor built with AwAUI and AwA.Arc
License:        MIT
URL:            https://github.com/AwAUI/AwA.Code
BuildArch:      ${rpmArch}
AutoReqProv:    no

%description
Native cross-platform desktop code editor built with .NET 11, AwAUI, and AwA.Arc.

%install
rm -rf %{buildroot}
mkdir -p %{buildroot}
cp -a "${installTreeRoot}/opt" %{buildroot}/
cp -a "${installTreeRoot}/usr" %{buildroot}/

%files
%defattr(-,root,root,-)
/opt/awa-code
%attr(0755,root,root) /usr/bin/awacode
%attr(0755,root,root) /usr/bin/awa-code
/usr/share/applications/awa-code.desktop
${iconFilesBlock}`;

  const specPath = join(rpmTopDir, 'SPECS', 'awa-code.spec');
  writeFileSync(specPath, specContent, 'utf8');

  run(
    'rpmbuild',
    ['-bb', '--define', `_topdir ${rpmTopDir}`, '--target', rpmArch, specPath],
    stageRoot
  );

  const rpmArchDir = join(rpmTopDir, 'RPMS', rpmArch);
  const builtRpms = existsSync(rpmArchDir)
    ? readdirSync(rpmArchDir).filter((f) => f.endsWith('.rpm'))
    : [];
  if (builtRpms.length === 0) {
    throw new Error(`Expected RPM output not found under ${rpmArchDir}`);
  }

  const rpmPath = join(outDir, `AwA.Code-${version}-${rid}.rpm`);
  rmSync(rpmPath, { force: true });
  cpSync(join(rpmArchDir, builtRpms[0]), rpmPath);
  return rpmPath;
}

function resolveAppImageTool(explicitPath) {
  const candidates = [];
  if (explicitPath) candidates.push(explicitPath);
  if (process.env.APPIMAGETOOL) candidates.push(process.env.APPIMAGETOOL);
  for (const candidate of candidates) {
    if (candidate && existsSync(candidate)) return candidate;
  }

  for (const name of ['appimagetool', 'appimagetool-x86_64.AppImage', 'appimagetool-aarch64.AppImage']) {
    const probe = spawnSync('which', [name], { encoding: 'utf8' });
    if (probe.status === 0 && probe.stdout) {
      const found = probe.stdout.trim().split(/\r?\n/)[0];
      if (found && existsSync(found)) return found;
    }
  }
  return '';
}

function createLinuxAppImagePackage({ bundleDir, stageRoot, outDir, rid, version, appImageToolPath }) {
  const appImageArch = rid === 'linux-arm64' ? 'aarch64' : 'x86_64';
  const appDir = join(stageRoot, 'AwA.Code.AppDir');
  rmSync(appDir, { recursive: true, force: true });

  const optAppDir = join(appDir, 'opt', 'awa-code');
  const hicolorDir = join(appDir, 'usr', 'share', 'icons', 'hicolor', '256x256', 'apps');
  const applicationsDir = join(appDir, 'usr', 'share', 'applications');
  mkdirSync(optAppDir, { recursive: true });
  mkdirSync(hicolorDir, { recursive: true });
  mkdirSync(applicationsDir, { recursive: true });

  for (const entry of readdirSync(bundleDir, { withFileTypes: true })) {
    if (entry.name === 'awa-code.desktop' || entry.name === 'app-icon-256.png') {
      continue;
    }
    cpSync(join(bundleDir, entry.name), join(optAppDir, entry.name), { recursive: true });
  }
  chmodSync(join(optAppDir, 'AwA Code'), 0o755);

  const appRunContent = `#!/bin/sh
HERE="$(CDPATH= cd -- "$(dirname -- "$0")" && pwd -P)"
exec "$HERE/opt/awa-code/AwA Code" "$@"
`;
  const appRunPath = join(appDir, 'AppRun');
  writeFileSync(appRunPath, appRunContent, 'utf8');
  chmodSync(appRunPath, 0o755);

  const desktopContent = buildLinuxDesktopEntry({ execPath: 'AppRun %F', iconName: 'awa-code' });
  const rootDesktopPath = join(appDir, 'awa-code.desktop');
  const shareDesktopPath = join(applicationsDir, 'awa-code.desktop');
  writeFileSync(rootDesktopPath, desktopContent, 'utf8');
  writeFileSync(shareDesktopPath, desktopContent, 'utf8');
  chmodSync(rootDesktopPath, 0o644);
  chmodSync(shareDesktopPath, 0o644);

  const iconSrc = join(assetsDir, 'app-icon-256.png');
  if (existsSync(iconSrc)) {
    const rootIcon = join(appDir, 'awa-code.png');
    const dirIcon = join(appDir, '.DirIcon');
    const hicolorIcon = join(hicolorDir, 'awa-code.png');
    cpSync(iconSrc, rootIcon);
    cpSync(iconSrc, dirIcon);
    cpSync(iconSrc, hicolorIcon);
    chmodSync(rootIcon, 0o644);
    chmodSync(dirIcon, 0o644);
    chmodSync(hicolorIcon, 0o644);
  }

  const appImagePath = join(outDir, `AwA.Code-${version}-${rid}.AppImage`);
  rmSync(appImagePath, { force: true });

  const toolArgs = appImageToolPath.endsWith('.AppImage')
    ? ['--appimage-extract-and-run', '--no-appstream', appDir, appImagePath]
    : ['--no-appstream', appDir, appImagePath];

  console.log(`[release] $ ARCH=${appImageArch} ${appImageToolPath} ${formatArgsForLog(toolArgs)}`);
  const res = spawnSync(appImageToolPath, toolArgs, {
    cwd: stageRoot,
    stdio: 'inherit',
    env: { ...process.env, ARCH: appImageArch },
  });
  if (res.error) throw res.error;
  if (res.status !== 0) {
    throw new Error(`Command failed (${res.status}): ${appImageToolPath} ${formatArgsForLog(toolArgs)}`);
  }

  if (!existsSync(appImagePath)) {
    throw new Error(`Expected Linux AppImage not produced: ${appImagePath}`);
  }
  chmodSync(appImagePath, 0o755);
  return appImagePath;
}

function packagePlatform(args) {
  const rid = args.rid;
  const version = args.version;
  const publishDir = resolve(args['publish-dir'] || '');
  const outDir = resolve(args['out-dir'] || 'artifacts/release');
  const extHostDir = args['ext-host-dir'] ? resolve(args['ext-host-dir']) : '';
  const skipInstallers = args['skip-installers'] === true;
  const signIdentity = args['sign-identity'] || process.env.MACOS_CODESIGN_IDENTITY || '-';
  const entitlementsPath = args.entitlements ? resolve(args.entitlements) : defaultMacEntitlements;
  const appleId = process.env.APPLE_ID || '';
  const appleTeamId = process.env.APPLE_TEAM_ID || '';
  const appleAppPassword = process.env.APPLE_APP_SPECIFIC_PASSWORD || '';
  const shouldNotarize =
    (args.notarize === true || process.env.MACOS_NOTARIZE === 'true') &&
    signIdentity !== '-' &&
    Boolean(appleId && appleTeamId && appleAppPassword);

  if (!rid || !version || !existsSync(publishDir)) {
    throw new Error('Usage: package-release.mjs package --rid <rid> --version <ver> --publish-dir <dir> --out-dir <dir>');
  }

  mkdirSync(outDir, { recursive: true });
  const stageRoot = join(outDir, `_stage-${rid}`);
  rmSync(stageRoot, { recursive: true, force: true });
  mkdirSync(stageRoot, { recursive: true });

  const effectiveExtHostDir = resolveEffectiveExtHostDir(extHostDir, publishDir);
  let primaryArchivePath;
  let primaryFormat;
  const installers = [];

  try {
    if (rid.startsWith('osx-')) {
      primaryFormat = 'zip';
      primaryArchivePath = join(outDir, `AwA.Code-${version}-${rid}.zip`);
      rmSync(primaryArchivePath, { force: true });

      const appDir = join(stageRoot, 'AwA Code.app');
      const contentsDir = join(appDir, 'Contents');
      const macOsDir = join(contentsDir, 'MacOS');
      const resourcesDir = join(contentsDir, 'Resources');
      mkdirSync(macOsDir, { recursive: true });
      mkdirSync(resourcesDir, { recursive: true });

      writeFileSync(join(contentsDir, 'Info.plist'), buildInfoPlist(version), 'utf8');
      copyPublishedFiles(publishDir, macOsDir, { excludeExtensionHost: true });
      // Keep Contents/MacOS strictly for executables; macOS codesign requires non-code assets like
      // extension-host (JS/JSON/LICENSE/node_modules) to live under Contents/Resources/.
      copyExtensionHostIfPresent(effectiveExtHostDir, resourcesDir);

      const icnsSrc = join(assetsDir, 'app-icon.icns');
      if (existsSync(icnsSrc)) {
        cpSync(icnsSrc, join(resourcesDir, 'app-icon.icns'));
      }
      const assetsCarSrc = join(assetsDir, 'Assets.car');
      if (existsSync(assetsCarSrc)) {
        cpSync(assetsCarSrc, join(resourcesDir, 'Assets.car'));
      }

      // Bundle CLI launcher at Contents/Resources/bin/awacode (outside Contents/MacOS so codesign stays strict)
      const macBinDir = join(resourcesDir, 'bin');
      mkdirSync(macBinDir, { recursive: true });
      const macCliPath = join(macBinDir, 'awacode');
      writeFileSync(macCliPath, buildMacCliShim(), 'utf8');
      chmodSync(macCliPath, 0o755);

      const exePath = join(macOsDir, 'AwA Code');
      if (!existsSync(exePath)) {
        throw new Error(`Expected macOS executable not found: ${exePath}`);
      }
      chmodSync(exePath, 0o755);

      if (process.platform === 'darwin') {
        signMacAppBundle(appDir, exePath, signIdentity, entitlementsPath, stageRoot);
        if (shouldNotarize) {
          notarizeAndStapleMacApp(appDir, stageRoot, appleId, appleTeamId, appleAppPassword);
        } else if (signIdentity !== '-') {
          console.log('[release] Developer ID signed without notarization (notarization credentials or --notarize not enabled).');
        }
        run('ditto', ['-c', '-k', '--sequesterRsrc', '--keepParent', 'AwA Code.app', primaryArchivePath], stageRoot);

        if (!skipInstallers) {
          const dmgPath = join(outDir, `AwA.Code-${version}-${rid}.dmg`);
          createSignedMacDmg({
            appDir,
            stageRoot,
            dmgPath,
            version,
            signIdentity,
            shouldNotarize,
            appleId,
            teamId: appleTeamId,
            appPassword: appleAppPassword,
          });
          installers.push(recordAssetArtifact(dmgPath, 'dmg'));
        }
      } else {
        run('zip', ['-r', '-y', primaryArchivePath, 'AwA Code.app'], stageRoot);
      }
    } else if (rid.startsWith('win-')) {
      primaryFormat = 'zip';
      primaryArchivePath = join(outDir, `AwA.Code-${version}-${rid}.zip`);
      rmSync(primaryArchivePath, { force: true });

      const bundleDir = join(stageRoot, `AwA.Code-${version}-${rid}`);
      copyPublishedFiles(publishDir, bundleDir, { excludeExtensionHost: true });
      copyExtensionHostIfPresent(effectiveExtHostDir, bundleDir);

      const exePath = join(bundleDir, 'AwA Code.exe');
      if (!existsSync(exePath)) {
        throw new Error(`Expected Windows executable not found: ${exePath}`);
      }

      // Include bin\awacode.cmd (+ Git Bash bin\awacode + legacy bin\awa-code.cmd alias)
      // in both portable .zip and Inno Setup .exe so CLI shims survive self-updates.
      const binDir = join(bundleDir, 'bin');
      mkdirSync(binDir, { recursive: true });
      const winShim = buildWindowsCliShim();
      writeFileSync(join(binDir, 'awacode.cmd'), winShim, 'utf8');
      writeFileSync(join(binDir, 'awa-code.cmd'), winShim, 'utf8');
      writeFileSync(join(binDir, 'awacode'), buildWindowsGitBashShim(), 'utf8');

      if (process.platform === 'win32') {
        run('powershell.exe', [
          '-NoProfile',
          '-NonInteractive',
          '-Command',
          `Compress-Archive -Path '${bundleDir.replaceAll("'", "''")}\\*' -DestinationPath '${primaryArchivePath.replaceAll("'", "''")}' -Force`,
        ]);

        if (!skipInstallers) {
          const setupExePath = createWindowsInnoInstaller({
            bundleDir,
            outDir,
            rid,
            version,
            isccOverride: args.iscc || '',
          });
          installers.push(recordAssetArtifact(setupExePath, 'exe'));
        }
      } else {
        run('zip', ['-r', primaryArchivePath, '.'], bundleDir);
      }
    } else if (rid.startsWith('linux-')) {
      primaryFormat = 'tar.gz';
      primaryArchivePath = join(outDir, `AwA.Code-${version}-${rid}.tar.gz`);
      rmSync(primaryArchivePath, { force: true });

      const bundleName = `AwA.Code-${version}-${rid}`;
      const bundleDir = join(stageRoot, bundleName);
      copyPublishedFiles(publishDir, bundleDir, { excludeExtensionHost: true });
      copyExtensionHostIfPresent(effectiveExtHostDir, bundleDir);

      const iconSrc = join(assetsDir, 'app-icon-256.png');
      if (existsSync(iconSrc)) {
        cpSync(iconSrc, join(bundleDir, 'app-icon-256.png'));
      }
      writeFileSync(join(bundleDir, 'awa-code.desktop'), buildLinuxDesktopEntry(), 'utf8');

      const exePath = join(bundleDir, 'AwA Code');
      if (!existsSync(exePath)) {
        throw new Error(`Expected Linux executable not found: ${exePath}`);
      }
      chmodSync(exePath, 0o755);

      const portableBinDir = join(bundleDir, 'bin');
      mkdirSync(portableBinDir, { recursive: true });
      const portableCliPath = join(portableBinDir, 'awacode');
      writeFileSync(portableCliPath, buildLinuxPortableCliShim(), 'utf8');
      chmodSync(portableCliPath, 0o755);

      run('tar', ['-czf', primaryArchivePath, '-C', stageRoot, bundleName], stageRoot);

      if (!skipInstallers && process.platform === 'linux') {
        const installTreeRoot = join(stageRoot, 'linux-tree');
        buildLinuxInstallTree(bundleDir, installTreeRoot);

        const debPath = createLinuxDebPackage({
          installTreeRoot,
          stageRoot,
          outDir,
          rid,
          version,
        });
        installers.push(recordAssetArtifact(debPath, 'deb'));

        const rpmPath = createLinuxRpmPackage({
          installTreeRoot,
          stageRoot,
          outDir,
          rid,
          version,
        });
        installers.push(recordAssetArtifact(rpmPath, 'rpm'));

        const appImageToolPath = resolveAppImageTool(args.appimagetool || '');
        if (appImageToolPath) {
          const appImagePath = createLinuxAppImagePackage({
            bundleDir,
            stageRoot,
            outDir,
            rid,
            version,
            appImageToolPath,
          });
          installers.push(recordAssetArtifact(appImagePath, 'appimage'));
        } else if (process.env.REQUIRE_APPIMAGE === 'true') {
          throw new Error('REQUIRE_APPIMAGE=true was set, but appimagetool was not found.');
        } else {
          console.warn('[release] Skipping .AppImage packaging because appimagetool is not installed.');
        }
      }
    } else {
      throw new Error(`Unsupported RID: ${rid}`);
    }
  } finally {
    rmSync(stageRoot, { recursive: true, force: true });
  }

  const primaryArtifact = recordAssetArtifact(primaryArchivePath, primaryFormat);
  const meta = {
    rid,
    ...primaryArtifact,
    installers,
  };
  writeFileSync(join(outDir, `asset-${rid}.json`), `${JSON.stringify(meta, null, 2)}\n`, 'utf8');
}

function buildManifest(args) {
  const inputDir = resolve(args['assets-dir'] || '');
  const outDir = resolve(args['out-dir'] || inputDir);
  const version = args.version;
  const tag = args.tag || `v${version}`;
  const repo = args.repo || 'AwAUI/AwA.Code';
  const channel = args.channel || (version && version.includes('-') ? 'prerelease' : 'stable');
  const publishedAt = args['published-at'] || new Date().toISOString();
  const releaseNotesFile = args['release-notes-file'] ? resolve(args['release-notes-file']) : '';
  const releaseNotes = releaseNotesFile && existsSync(releaseNotesFile)
    ? readFileSync(releaseNotesFile, 'utf8').trim()
    : '';

  if (!version || !existsSync(inputDir)) {
    throw new Error('Usage: package-release.mjs manifest --assets-dir <dir> --version <ver> [--tag <tag>] [--channel <ch>] [--repo <owner/repo>] [--out-dir <dir>]');
  }

  mkdirSync(outDir, { recursive: true });

  const metaFiles = readdirSync(inputDir)
    .filter((f) => f.startsWith('asset-') && f.endsWith('.json'))
    .sort();

  if (metaFiles.length === 0) {
    throw new Error(`No asset-*.json metadata files found in ${inputDir}`);
  }

  const platforms = {};
  const checksumLines = [];

  const verifyAndRecord = (item, metaFile) => {
    const filePath = join(inputDir, item.fileName);
    if (!existsSync(filePath)) {
      throw new Error(`Missing release file referenced by ${metaFile}: ${filePath}`);
    }
    const actualSha = sha256File(filePath);
    if (actualSha !== item.sha256) {
      throw new Error(`SHA-256 mismatch for ${item.fileName}: metadata=${item.sha256}, actual=${actualSha}`);
    }
    const actualSize = statSync(filePath).size;
    checksumLines.push(`${actualSha}  ${item.fileName}`);
    return {
      fileName: item.fileName,
      url: `https://github.com/${repo}/releases/download/${tag}/${item.fileName}`,
      size: actualSize,
      sha256: actualSha,
      format: item.format,
    };
  };

  for (const metaFile of metaFiles) {
    const meta = JSON.parse(readFileSync(join(inputDir, metaFile), 'utf8'));
    const primary = verifyAndRecord(meta, metaFile);
    const verifiedInstallers = Array.isArray(meta.installers)
      ? meta.installers.map((inst) => verifyAndRecord(inst, metaFile))
      : [];

    platforms[meta.rid] = {
      ...primary,
      ...(verifiedInstallers.length > 0 ? { installers: verifiedInstallers } : {}),
    };
  }

  const manifest = {
    schemaVersion: 1,
    version,
    tag,
    name: `AwA Code v${version}`,
    channel,
    prerelease: channel === 'prerelease' || version.includes('-'),
    publishedAt,
    htmlUrl: `https://github.com/${repo}/releases/tag/${tag}`,
    releaseNotes,
    platforms,
  };

  const manifestPath = join(outDir, 'update-manifest.json');
  writeFileSync(manifestPath, `${JSON.stringify(manifest, null, 2)}\n`, 'utf8');

  checksumLines.sort();
  const sumsPath = join(outDir, 'SHA256SUMS.txt');
  writeFileSync(sumsPath, `${checksumLines.join('\n')}\n`, 'utf8');

  console.log(`[release] Generated ${basename(manifestPath)} and ${basename(sumsPath)} for ${Object.keys(platforms).length} platform(s) (${checksumLines.length} release files).`);
}

const args = parseArgs(process.argv.slice(2));
const command = args._[0];

if (command === 'package') {
  packagePlatform(args);
} else if (command === 'manifest') {
  buildManifest(args);
} else {
  console.error('Usage: node scripts/package-release.mjs <package|manifest> [options]');
  process.exit(1);
}
