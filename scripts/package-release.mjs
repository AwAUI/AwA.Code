#!/usr/bin/env node
// Cross-platform Native AOT release packager & update-manifest generator for AwA.Code.
// Zero external dependencies (Node.js 20+ built-ins only).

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
  writeFileSync,
} from 'node:fs';
import { basename, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = fileURLToPath(new URL('.', import.meta.url));
const repoRoot = resolve(here, '..');
const assetsDir = join(repoRoot, 'assets');
const defaultMacEntitlements = join(assetsDir, 'macos', 'entitlements.plist');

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

function sha256File(filePath) {
  return createHash('sha256').update(readFileSync(filePath)).digest('hex');
}

function copyPublishedFiles(srcDir, dstDir) {
  mkdirSync(dstDir, { recursive: true });
  for (const entry of readdirSync(srcDir, { withFileTypes: true })) {
    const name = entry.name;
    // Exclude debug symbols & macOS AppleDouble files from end-user archives
    if (
      name.endsWith('.pdb') ||
      name.endsWith('.dbg') ||
      name.endsWith('.dSYM') ||
      name.startsWith('._') ||
      name === '.DS_Store'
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

function escapeXml(value) {
  return String(value)
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&apos;');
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
  <key>CFBundleDisplayName</key>
  <string>AwA Code</string>
  <key>CFBundleExecutable</key>
  <string>AwA Code</string>
  <key>CFBundleIconFile</key>
  <string>app-icon.icns</string>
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
        <string>public.folder</string>
      </array>
    </dict>
  </array>
</dict>
</plist>
`;
}

function buildLinuxDesktopEntry() {
  return `[Desktop Entry]
Name=AwA Code
Comment=Native .NET desktop code editor built with AwAUI and AwA.Arc
Exec="AwA Code" %F
Icon=app-icon-256
Terminal=false
Type=Application
Categories=Development;IDE;TextEditor;
StartupWMClass=com.awa.code
`;
}

function packagePlatform(args) {
  const rid = args.rid;
  const version = args.version;
  const publishDir = resolve(args['publish-dir'] || '');
  const outDir = resolve(args['out-dir'] || 'artifacts/release');
  const extHostDir = args['ext-host-dir'] ? resolve(args['ext-host-dir']) : '';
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

  let archiveFileName;
  let archivePath;
  let format;

  if (rid.startsWith('osx-')) {
    format = 'zip';
    archiveFileName = `AwA.Code-${version}-${rid}.zip`;
    archivePath = join(outDir, archiveFileName);
    rmSync(archivePath, { force: true });

    const appDir = join(stageRoot, 'AwA Code.app');
    const contentsDir = join(appDir, 'Contents');
    const macOsDir = join(contentsDir, 'MacOS');
    const resourcesDir = join(contentsDir, 'Resources');
    mkdirSync(macOsDir, { recursive: true });
    mkdirSync(resourcesDir, { recursive: true });

    writeFileSync(join(contentsDir, 'Info.plist'), buildInfoPlist(version), 'utf8');
    copyPublishedFiles(publishDir, macOsDir);
    // Keep Contents/MacOS strictly for executables; macOS codesign requires non-code assets like
    // extension-host (JS/JSON/LICENSE/node_modules) to live under Contents/Resources/.
    copyExtensionHostIfPresent(extHostDir, resourcesDir);

    const icnsSrc = join(assetsDir, 'app-icon.icns');
    if (existsSync(icnsSrc)) {
      cpSync(icnsSrc, join(resourcesDir, 'app-icon.icns'));
    }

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
      run('ditto', ['-c', '-k', '--sequesterRsrc', '--keepParent', 'AwA Code.app', archivePath], stageRoot);
    } else {
      run('zip', ['-r', '-y', archivePath, 'AwA Code.app'], stageRoot);
    }
  } else if (rid.startsWith('win-')) {
    format = 'zip';
    archiveFileName = `AwA.Code-${version}-${rid}.zip`;
    archivePath = join(outDir, archiveFileName);
    rmSync(archivePath, { force: true });

    const bundleDir = join(stageRoot, `AwA.Code-${version}-${rid}`);
    copyPublishedFiles(publishDir, bundleDir);
    copyExtensionHostIfPresent(extHostDir, bundleDir);

    const exePath = join(bundleDir, 'AwA Code.exe');
    if (!existsSync(exePath)) {
      throw new Error(`Expected Windows executable not found: ${exePath}`);
    }

    if (process.platform === 'win32') {
      run('powershell.exe', [
        '-NoProfile',
        '-NonInteractive',
        '-Command',
        `Compress-Archive -Path '${bundleDir.replaceAll("'", "''")}\\*' -DestinationPath '${archivePath.replaceAll("'", "''")}' -Force`,
      ]);
    } else {
      run('zip', ['-r', archivePath, '.'], bundleDir);
    }
  } else if (rid.startsWith('linux-')) {
    format = 'tar.gz';
    archiveFileName = `AwA.Code-${version}-${rid}.tar.gz`;
    archivePath = join(outDir, archiveFileName);
    rmSync(archivePath, { force: true });

    const bundleName = `AwA.Code-${version}-${rid}`;
    const bundleDir = join(stageRoot, bundleName);
    copyPublishedFiles(publishDir, bundleDir);
    copyExtensionHostIfPresent(extHostDir, bundleDir);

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

    run('tar', ['-czf', archivePath, '-C', stageRoot, bundleName], stageRoot);
  } else {
    throw new Error(`Unsupported RID: ${rid}`);
  }

  rmSync(stageRoot, { recursive: true, force: true });

  const sha256 = sha256File(archivePath);
  const size = statSync(archivePath).size;
  writeFileSync(`${archivePath}.sha256`, `${sha256}  ${archiveFileName}\n`, 'utf8');

  const meta = {
    rid,
    fileName: archiveFileName,
    size,
    sha256,
    format,
  };
  writeFileSync(join(outDir, `asset-${rid}.json`), `${JSON.stringify(meta, null, 2)}\n`, 'utf8');
  console.log(`[release] Packaged ${archiveFileName} (${size} bytes, sha256=${sha256})`);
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

  for (const metaFile of metaFiles) {
    const meta = JSON.parse(readFileSync(join(inputDir, metaFile), 'utf8'));
    const archivePath = join(inputDir, meta.fileName);
    if (!existsSync(archivePath)) {
      throw new Error(`Missing release archive referenced by ${metaFile}: ${archivePath}`);
    }

    const actualSha = sha256File(archivePath);
    if (actualSha !== meta.sha256) {
      throw new Error(`SHA-256 mismatch for ${meta.fileName}: metadata=${meta.sha256}, actual=${actualSha}`);
    }
    const actualSize = statSync(archivePath).size;

    const downloadUrl = `https://github.com/${repo}/releases/download/${tag}/${meta.fileName}`;
    platforms[meta.rid] = {
      fileName: meta.fileName,
      url: downloadUrl,
      size: actualSize,
      sha256: actualSha,
      format: meta.format,
    };
    checksumLines.push(`${actualSha}  ${meta.fileName}`);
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

  console.log(`[release] Generated ${basename(manifestPath)} and ${basename(sumsPath)} for ${Object.keys(platforms).length} platform(s).`);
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
