using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Updates;

/// <summary>
/// Evaluates the current AwA.Code installation layout and orchestrates atomic, rollback-capable
/// out-of-process self-update handoff across macOS (<c>.app</c> bundle), Windows, and Linux.
/// </summary>
public static class UpdateInstaller
{
    public static UpdateInstallTarget EvaluateInstallTarget(
        string? processPathOverride = null,
        string? baseDirectoryOverride = null,
        OSPlatform? osOverride = null,
        UiLocalizer? localizer = null)
    {
        bool isMac = osOverride.HasValue ? osOverride.Value == OSPlatform.OSX : OperatingSystem.IsMacOS();
        bool isWindows = osOverride.HasValue ? osOverride.Value == OSPlatform.Windows : OperatingSystem.IsWindows();

        var rawProcessPath = !string.IsNullOrWhiteSpace(processPathOverride)
            ? processPathOverride
            : Environment.ProcessPath;
        var rawBaseDir = !string.IsNullOrWhiteSpace(baseDirectoryOverride)
            ? baseDirectoryOverride
            : AppContext.BaseDirectory;

        if (string.IsNullOrWhiteSpace(rawProcessPath) && string.IsNullOrWhiteSpace(rawBaseDir))
        {
            return new UpdateInstallTarget(
                UpdateInstallTargetKind.Unknown,
                string.Empty,
                string.Empty,
                localizer.Text("core.update.installPathUnknown", "Unable to determine the installation path of the current application."));
        }

        var processPath = !string.IsNullOrWhiteSpace(rawProcessPath)
            ? Path.GetFullPath(rawProcessPath)
            : string.Empty;
        var baseDir = !string.IsNullOrWhiteSpace(rawBaseDir)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawBaseDir))
            : (Path.GetDirectoryName(processPath) ?? string.Empty);

        // Detect running via `dotnet` CLI host or directly from a build output tree (bin/Debug or bin/Release).
        var processFileName = Path.GetFileName(processPath);
        bool isDotnetHost = string.Equals(processFileName, "dotnet", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(processFileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(processFileName, "testhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(processFileName, "testhost.exe", StringComparison.OrdinalIgnoreCase);

        if (isDotnetHost || LooksLikeDevelopmentBuildDirectory(baseDir) || LooksLikeDevelopmentBuildDirectory(processPath))
        {
            return new UpdateInstallTarget(
                UpdateInstallTargetKind.DevelopmentBuild,
                baseDir,
                processPath,
                localizer.Text(
                    "core.update.developmentBuild",
                    "This is a development build, so automatic updates won't overwrite the build output directory. The update package has been downloaded and verified and can be installed manually."));
        }

        // macOS .app bundle detection: <parent>/AwA Code.app/Contents/MacOS/<exe>
        if (isMac && TryLocateEnclosingMacAppBundle(processPath, out var appBundlePath))
        {
            var bundleParent = Path.GetDirectoryName(appBundlePath);
            if (string.IsNullOrWhiteSpace(bundleParent) || !CanWriteToDirectory(bundleParent))
            {
                return new UpdateInstallTarget(
                    UpdateInstallTargetKind.ReadOnlyLocation,
                    appBundlePath,
                    processPath,
                    localizer.Text(
                        "core.update.bundleParentNotWritable",
                        "No permission to write to '{0}'. Replace the app manually or install it from the releases page.",
                        bundleParent));
            }

            return new UpdateInstallTarget(
                UpdateInstallTargetKind.MacOsAppBundle,
                appBundlePath,
                processPath);
        }

        // Portable / standalone install directory (Windows / Linux / standalone macOS binary)
        var targetDir = !string.IsNullOrWhiteSpace(baseDir)
            ? baseDir
            : (Path.GetDirectoryName(processPath) ?? string.Empty);

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return new UpdateInstallTarget(
                UpdateInstallTargetKind.Unknown,
                string.Empty,
                processPath,
                localizer.Text("core.update.installDirUnresolved", "Unable to resolve the installation directory."));
        }

        var parentDir = Path.GetDirectoryName(targetDir);
        bool writable = CanWriteToDirectory(targetDir) &&
            (string.IsNullOrWhiteSpace(parentDir) || CanWriteToDirectory(parentDir));

        if (!writable)
        {
            return new UpdateInstallTarget(
                UpdateInstallTargetKind.ReadOnlyLocation,
                targetDir,
                processPath,
                localizer.Text(
                    "core.update.installDirNotWritable",
                    "The installation directory '{0}' is not writable. Download the new installer from the releases page to upgrade.",
                    targetDir));
        }

        var effectiveExe = !string.IsNullOrWhiteSpace(processPath)
            ? processPath
            : Path.Combine(targetDir, isWindows ? "AwA Code.exe" : "AwA Code");

        return new UpdateInstallTarget(
            UpdateInstallTargetKind.PortableDirectory,
            targetDir,
            effectiveExe);
    }

    public static UpdateApplyResult LaunchSelfUpdateHandoff(
        UpdateInstallTarget target,
        string stagedPayloadDirectory,
        string stagingRootDirectory,
        int currentProcessId,
        string? relaunchWorkspacePath = null,
        OSPlatform? osOverride = null,
        Func<ProcessStartInfo, bool>? processStarter = null,
        UiLocalizer? localizer = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagedPayloadDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRootDirectory);

        if (!target.CanSelfUpdateInPlace)
        {
            return new UpdateApplyResult(
                Succeeded: false,
                ShouldExitApplication: false,
                HelperScriptPath: null,
                Message: target.Reason ?? localizer.Text(
                    "core.update.inPlaceUpdateUnsupported",
                    "The current installation method does not support automatic in-place updates."),
                TargetKind: target.Kind);
        }

        if (!Directory.Exists(stagedPayloadDirectory))
        {
            return new UpdateApplyResult(
                Succeeded: false,
                ShouldExitApplication: false,
                HelperScriptPath: null,
                Message: localizer.Text(
                    "core.update.stagedPayloadMissing",
                    "The extracted update directory could not be found: {0}",
                    stagedPayloadDirectory),
                TargetKind: target.Kind);
        }

        bool isWindows = osOverride.HasValue ? osOverride.Value == OSPlatform.Windows : OperatingSystem.IsWindows();
        bool isMac = osOverride.HasValue ? osOverride.Value == OSPlatform.OSX : OperatingSystem.IsMacOS();

        var fullStagingRoot = Path.GetFullPath(stagingRootDirectory);
        Directory.CreateDirectory(fullStagingRoot);

        string scriptPath;
        ProcessStartInfo psi;

        if (isWindows)
        {
            scriptPath = Path.Combine(fullStagingRoot, $"apply-update-{Guid.NewGuid():N}.ps1");
            var scriptContent = BuildWindowsPowerShellScript(
                currentProcessId,
                stagedPayloadDirectory,
                target.InstallPath,
                target.ExecutablePath,
                relaunchWorkspacePath);
            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = fullStagingRoot,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
        }
        else
        {
            scriptPath = Path.Combine(fullStagingRoot, $"apply-update-{Guid.NewGuid():N}.sh");
            var scriptContent = BuildPosixShellScript(
                currentProcessId,
                stagedPayloadDirectory,
                target,
                isMac,
                relaunchWorkspacePath);
            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(
                        scriptPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch
                {
                    // Best-effort chmod.
                }
            }

            psi = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = fullStagingRoot,
            };
            psi.ArgumentList.Add(scriptPath);
        }

        bool started;
        if (processStarter is not null)
        {
            started = processStarter(psi);
        }
        else
        {
            using var proc = Process.Start(psi);
            started = proc is not null;
        }

        if (!started)
        {
            return new UpdateApplyResult(
                Succeeded: false,
                ShouldExitApplication: false,
                HelperScriptPath: scriptPath,
                Message: localizer.Text("core.update.helperStartFailed", "Unable to start the update installer helper process."),
                TargetKind: target.Kind);
        }

        return new UpdateApplyResult(
            Succeeded: true,
            ShouldExitApplication: true,
            HelperScriptPath: scriptPath,
            Message: "Update installer started; exiting and restarting the app…",
            TargetKind: target.Kind);
    }

    internal static string BuildPosixShellScript(
        int pid,
        string stagedPayloadDir,
        UpdateInstallTarget target,
        bool isMac,
        string? relaunchWorkspacePath)
    {
        var sb = new StringBuilder(2048);
        sb.Append("#!/bin/sh\n");
        sb.Append("set -eu\n");
        sb.Append("PID=").Append(pid.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("STAGED=").Append(QuotePosix(Path.GetFullPath(stagedPayloadDir))).Append('\n');
        sb.Append("TARGET=").Append(QuotePosix(Path.GetFullPath(target.InstallPath))).Append('\n');
        sb.Append("EXEC_PATH=").Append(QuotePosix(Path.GetFullPath(target.ExecutablePath))).Append('\n');
        sb.Append("BACKUP=\"${TARGET}.awa-update-backup\"\n");
        sb.Append("NEW_STAGE=\"${TARGET}.awa-update-new\"\n");
        sb.Append("SELF=\"$0\"\n");
        if (!string.IsNullOrWhiteSpace(relaunchWorkspacePath))
            sb.Append("RELAUNCH_ARG=").Append(QuotePosix(Path.GetFullPath(relaunchWorkspacePath))).Append('\n');
        else
            sb.Append("RELAUNCH_ARG=''\n");

        // Wait up to 60 seconds for the current AwA.Code process to exit cleanly.
        sb.Append("i=0\n");
        sb.Append("while [ \"$i\" -lt 300 ]; do\n");
        sb.Append("  if ! kill -0 \"$PID\" 2>/dev/null; then\n");
        sb.Append("    break\n");
        sb.Append("  fi\n");
        sb.Append("  sleep 0.2\n");
        sb.Append("  i=$((i + 1))\n");
        sb.Append("done\n");
        sb.Append("if kill -0 \"$PID\" 2>/dev/null; then\n");
        sb.Append("  exit 1\n");
        sb.Append("fi\n");

        if (isMac)
        {
            sb.Append("xattr -dr com.apple.quarantine \"$STAGED\" 2>/dev/null || true\n");
        }

        // Stage onto the same filesystem as $TARGET first so the final swap is always atomic even across volumes.
        sb.Append("rm -rf \"$BACKUP\" \"$NEW_STAGE\" 2>/dev/null || true\n");
        if (isMac)
            sb.Append("ditto \"$STAGED\" \"$NEW_STAGE\"\n");
        else
            sb.Append("cp -Rp \"$STAGED\" \"$NEW_STAGE\"\n");

        if (target.Kind == UpdateInstallTargetKind.MacOsAppBundle)
        {
            sb.Append("mv \"$TARGET\" \"$BACKUP\"\n");
            sb.Append("if ! mv \"$NEW_STAGE\" \"$TARGET\"; then\n");
            sb.Append("  rm -rf \"$TARGET\" 2>/dev/null || true\n");
            sb.Append("  mv \"$BACKUP\" \"$TARGET\" 2>/dev/null || true\n");
            sb.Append("  rm -rf \"$NEW_STAGE\" 2>/dev/null || true\n");
            sb.Append("  exit 1\n");
            sb.Append("fi\n");
            sb.Append("rm -rf \"$BACKUP\" \"$STAGED\" 2>/dev/null || true\n");
            sb.Append("if [ -n \"$RELAUNCH_ARG\" ]; then\n");
            sb.Append("  open -n \"$TARGET\" --args \"$RELAUNCH_ARG\" >/dev/null 2>&1 || true\n");
            sb.Append("else\n");
            sb.Append("  open -n \"$TARGET\" >/dev/null 2>&1 || true\n");
            sb.Append("fi\n");
        }
        else
        {
            sb.Append("mv \"$TARGET\" \"$BACKUP\"\n");
            sb.Append("if ! mv \"$NEW_STAGE\" \"$TARGET\"; then\n");
            sb.Append("  rm -rf \"$TARGET\" 2>/dev/null || true\n");
            sb.Append("  mv \"$BACKUP\" \"$TARGET\" 2>/dev/null || true\n");
            sb.Append("  rm -rf \"$NEW_STAGE\" 2>/dev/null || true\n");
            sb.Append("  exit 1\n");
            sb.Append("fi\n");
            sb.Append("chmod +x \"$EXEC_PATH\" 2>/dev/null || true\n");
            sb.Append("rm -rf \"$BACKUP\" \"$STAGED\" 2>/dev/null || true\n");
            sb.Append("if [ -n \"$RELAUNCH_ARG\" ]; then\n");
            sb.Append("  nohup \"$EXEC_PATH\" \"$RELAUNCH_ARG\" >/dev/null 2>&1 &\n");
            sb.Append("else\n");
            sb.Append("  nohup \"$EXEC_PATH\" >/dev/null 2>&1 &\n");
            sb.Append("fi\n");
        }

        sb.Append("rm -f \"$SELF\" 2>/dev/null || true\n");
        return sb.ToString();
    }

    internal static string BuildWindowsPowerShellScript(
        int pid,
        string stagedPayloadDir,
        string targetDir,
        string executablePath,
        string? relaunchWorkspacePath)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.Append("$pidToWait = ").AppendLine(pid.ToString(CultureInfo.InvariantCulture));
        sb.Append("$staged = ").AppendLine(QuotePowerShell(Path.GetFullPath(stagedPayloadDir)));
        sb.Append("$target = ").AppendLine(QuotePowerShell(Path.GetFullPath(targetDir)));
        sb.Append("$exePath = ").AppendLine(QuotePowerShell(Path.GetFullPath(executablePath)));
        sb.AppendLine("$backup = \"$target.awa-update-backup\"");
        sb.AppendLine("$newStage = \"$target.awa-update-new\"");
        sb.Append("$relaunchArg = ").AppendLine(
            string.IsNullOrWhiteSpace(relaunchWorkspacePath)
                ? "''"
                : QuotePowerShell(Path.GetFullPath(relaunchWorkspacePath)));

        sb.AppendLine("for ($i = 0; $i -lt 300; $i++) {");
        sb.AppendLine("  if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("  Start-Sleep -Milliseconds 200");
        sb.AppendLine("}");
        sb.AppendLine("if (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) { exit 1 }");
        sb.AppendLine("Start-Sleep -Milliseconds 300");

        sb.AppendLine("if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("if (Test-Path -LiteralPath $newStage) { Remove-Item -LiteralPath $newStage -Recurse -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("try {");
        sb.AppendLine("  Copy-Item -LiteralPath $staged -Destination $newStage -Recurse -Force");
        sb.AppendLine("  # Preserve Inno Setup User-Setup uninstaller metadata (unins000.exe/dat) across in-place self-updates.");
        sb.AppendLine("  Get-ChildItem -LiteralPath $target -Filter 'unins*' -File -ErrorAction SilentlyContinue | ForEach-Object {");
        sb.AppendLine("    $destUnins = Join-Path $newStage $_.Name");
        sb.AppendLine("    if (-not (Test-Path -LiteralPath $destUnins)) { Copy-Item -LiteralPath $_.FullName -Destination $destUnins -Force }");
        sb.AppendLine("  }");
        sb.AppendLine("  $moved = $false");
        sb.AppendLine("  for ($attempt = 0; $attempt -lt 6; $attempt++) {");
        sb.AppendLine("    try {");
        sb.AppendLine("      Move-Item -LiteralPath $target -Destination $backup -Force");
        sb.AppendLine("      $moved = $true");
        sb.AppendLine("      break");
        sb.AppendLine("    } catch {");
        sb.AppendLine("      if ($attempt -eq 5) { throw }");
        sb.AppendLine("      Start-Sleep -Milliseconds 350");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("  if (-not $moved) { throw 'Failed to move existing install directory.' }");
        sb.AppendLine("  Move-Item -LiteralPath $newStage -Destination $target -Force");
        sb.AppendLine("  Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("  Remove-Item -LiteralPath $staged -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("} catch {");
        sb.AppendLine("  if (-not (Test-Path -LiteralPath $target) -and (Test-Path -LiteralPath $backup)) {");
        sb.AppendLine("    Move-Item -LiteralPath $backup -Destination $target -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("  }");
        sb.AppendLine("  if (Test-Path -LiteralPath $newStage) { Remove-Item -LiteralPath $newStage -Recurse -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("  exit 1");
        sb.AppendLine("}");

        sb.AppendLine("if (-not (Test-Path -LiteralPath $exePath)) {");
        sb.AppendLine("  $candidate = Join-Path $target 'AwA Code.exe'");
        sb.AppendLine("  if (Test-Path -LiteralPath $candidate) { $exePath = $candidate }");
        sb.AppendLine("}");
        sb.AppendLine("if (Test-Path -LiteralPath $exePath) {");
        sb.AppendLine("  if ($relaunchArg -ne '') { Start-Process -FilePath $exePath -ArgumentList @($relaunchArg) }");
        sb.AppendLine("  else { Start-Process -FilePath $exePath }");
        sb.AppendLine("}");
        sb.AppendLine("Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue");
        return sb.ToString();
    }

    internal static bool TryLocateEnclosingMacAppBundle(string path, out string appBundlePath)
    {
        appBundlePath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var current = Path.GetDirectoryName(path);
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (current.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                appBundlePath = current;
                return true;
            }
            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }

        return false;
    }

    internal static bool LooksLikeDevelopmentBuildDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/Debug/", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("/bin/Release/", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/bin/Debug", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/bin/Release", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanWriteToDirectory(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
                return false;

            var probe = Path.Combine(directoryPath, $".awa-write-probe-{Guid.NewGuid():N}");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string QuotePosix(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string QuotePowerShell(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
