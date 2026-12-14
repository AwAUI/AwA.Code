using AwA.Code.Core.Extensions;

namespace AwA.Code.Tests;

public sealed class VsixLifecycleAndRecoveryTests : IDisposable
{
    private readonly VsixTestWorkspace workspace = new("awacode-vsix-life-");

    [Fact]
    public async Task InstallIsDisabledByDefaultAndExplicitEnableDisableControlsAvailabilityAndCommands()
    {
        var vsixPath = workspace.CreateStandardVsix(
            "echo.vsix",
            publisher: "AwACode",
            name: "EchoExt",
            version: "1.0.0",
            displayName: "Friendly Display Name",
            main: "./extension.cjs",
            commands:
            [
                ("awacode.echo.run", "Run Echo", "Echo"),
            ]);

        var expectedHash = VsixTestWorkspace.ComputeFileSha256(vsixPath);
        using var manager = CreateManager();

        var install = await manager.InstallAsync(vsixPath);
        Assert.True(install.Succeeded, install.FailureMessage);
        Assert.NotNull(install.Extension);
        Assert.Equal("awacode.echoext", install.Extension.ExtensionId);
        Assert.Equal("1.0.0", install.Extension.Version);
        Assert.Equal(expectedHash, install.Extension.PackageSha256);
        Assert.False(install.Extension.IsEnabled);
        Assert.Equal(ExtensionAvailabilityStatus.Disabled, install.Extension.Availability);
        Assert.Contains(install.Extension.AvailabilityReasons, r => r.Code == ExtensionAvailabilityReasonCode.DisabledByProfile);
        Assert.True(Directory.Exists(install.Extension.EntryDirectory));
        Assert.True(File.Exists(Path.Combine(install.Extension.EntryDirectory, "package.json")));
        Assert.NotNull(install.Extension.ResolvedMainEntryPath);
        Assert.True(File.Exists(install.Extension.ResolvedMainEntryPath));

        // Disabled extension must NOT expose commands or activatable entry directories.
        Assert.Empty(install.Snapshot.AvailableExtensions);
        Assert.Empty(install.Snapshot.ActivatableNodeExtensions);
        Assert.Empty(install.Snapshot.AvailableCommands);
        Assert.Empty(install.Snapshot.GetActivatableEntryDirectories());

        // DisplayName must NEVER be accepted as an execution or lookup key.
        Assert.Null(install.Snapshot.FindExtension("Friendly Display Name"));
        var badEnable = await manager.EnableAsync("Friendly Display Name");
        Assert.False(badEnable.Succeeded);
        Assert.Equal(VsixFailureCode.ExtensionNotFound, badEnable.FailureCode);

        // Explicit enable exposes commands and activatable entry directory.
        var enable = await manager.EnableAsync("awacode.echoext");
        Assert.True(enable.Succeeded, enable.FailureMessage);
        Assert.True(enable.Extension!.IsEnabled);
        Assert.Equal(ExtensionAvailabilityStatus.Available, enable.Extension.Availability);
        Assert.True(enable.Extension.CanActivateInNodeHost);
        Assert.Empty(enable.Extension.AvailabilityReasons);
        Assert.Single(enable.Snapshot.AvailableExtensions);
        Assert.Single(enable.Snapshot.ActivatableNodeExtensions);
        Assert.Equal([enable.Extension.EntryDirectory], enable.Snapshot.GetActivatableEntryDirectories());
        var cmd = enable.Snapshot.FindAvailableCommand("awacode.echo.run");
        Assert.NotNull(cmd);
        Assert.Equal("awacode.echoext", cmd.ExtensionId);
        Assert.Equal("Echo: Run Echo", cmd.QualifiedTitle);

        // Explicit disable revokes commands and activatable entry directory immediately.
        var disable = await manager.DisableAsync("awacode.echoext");
        Assert.True(disable.Succeeded);
        Assert.False(disable.Extension!.IsEnabled);
        Assert.Equal(ExtensionAvailabilityStatus.Disabled, disable.Extension.Availability);
        Assert.Empty(disable.Snapshot.AvailableCommands);
        Assert.Empty(disable.Snapshot.ActivatableNodeExtensions);
    }

    [Fact]
    public async Task DeclarativeOnlyExtensionIsAvailableWithoutNodeEntryPoint()
    {
        var vsixPath = workspace.CreateStandardVsix(
            "theme.vsix",
            publisher: "Acme",
            name: "DeclarativeTheme",
            version: "0.5.0",
            main: null,
            browser: null,
            commands: [("acme.theme.inspect", "Inspect Theme", null)]);

        using var manager = CreateManager();
        var install = await manager.InstallAsync(vsixPath, new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(install.Succeeded, install.FailureMessage);
        Assert.Equal(ExtensionEntryPointKind.DeclarativeOnly, install.Extension!.EntryPointKind);
        Assert.Equal(ExtensionAvailabilityStatus.Available, install.Extension.Availability);
        Assert.False(install.Extension.HasNodeMainEntry);
        Assert.False(install.Extension.CanActivateInNodeHost);
        Assert.Single(install.Snapshot.AvailableExtensions);
        Assert.Empty(install.Snapshot.ActivatableNodeExtensions);
        Assert.NotNull(install.Snapshot.FindAvailableCommand("acme.theme.inspect"));
    }

    [Fact]
    public async Task EnginePlatformAndProposedApiCompatibilityAreEnforcedAtInstallAndReload()
    {
        var badEngineVsix = workspace.CreateStandardVsix("bad-engine.vsix", publisher: "acme", name: "future", engineVscode: "^2.0.0");
        var badPlatformVsix = workspace.CreateStandardVsix("bad-platform.vsix", publisher: "acme", name: "winonly", targetPlatform: "win32-x64");
        var proposedVsix = workspace.CreateStandardVsix("proposed.vsix", publisher: "acme", name: "exp", enabledApiProposals: ["proposedDemo"]);
        var universalVsix = workspace.CreateStandardVsix("universal.vsix", publisher: "acme", name: "univ", engineVscode: "^1.150.0");

        var profileDir = workspace.CreateProfileDirectory("compat-profile");
        using (var manager = CreateManager(profileDir, vscodeVersion: "1.150.0", targetPlatform: "darwin-arm64"))
        {
            var rEngine = await manager.InstallAsync(badEngineVsix);
            Assert.False(rEngine.Succeeded);
            Assert.Equal(VsixFailureCode.EngineIncompatible, rEngine.FailureCode);

            var rPlatform = await manager.InstallAsync(badPlatformVsix);
            Assert.False(rPlatform.Succeeded);
            Assert.Equal(VsixFailureCode.PlatformIncompatible, rPlatform.FailureCode);

            var rProposed = await manager.InstallAsync(proposedVsix);
            Assert.False(rProposed.Succeeded);
            Assert.Equal(VsixFailureCode.ProposedApiUnsupported, rProposed.FailureCode);

            var rUniversal = await manager.InstallAsync(universalVsix, new VsixInstallOptions { EnableOnInstall = true });
            Assert.True(rUniversal.Succeeded);
            Assert.Equal(ExtensionAvailabilityStatus.Available, rUniversal.Extension!.Availability);
        }

        // Reload the same profile under an older host version => installed extension transitions to Incompatible.
        using (var olderHostManager = CreateManager(profileDir, vscodeVersion: "1.140.0", targetPlatform: "darwin-arm64"))
        {
            var snap = await olderHostManager.LoadAsync();
            var ext = snap.FindExtension("acme.univ");
            Assert.NotNull(ext);
            Assert.Equal(ExtensionAvailabilityStatus.Incompatible, ext.Availability);
            Assert.Contains(ext.AvailabilityReasons, r => r.Code == ExtensionAvailabilityReasonCode.EngineIncompatible);
            Assert.Empty(snap.ActivatableNodeExtensions);
        }
    }

    [Fact]
    public async Task DependenciesSupportMissingDisabledCyclesTopologicalOrderAndNonBlockingExtensionPack()
    {
        var baseVsix = workspace.CreateStandardVsix("base.vsix", publisher: "acme", name: "base", commands: [("acme.base.cmd", "Base", null)]);
        var appVsix = workspace.CreateStandardVsix(
            "app.vsix",
            publisher: "acme",
            name: "app",
            extensionDependencies: ["acme.base"],
            extensionPack: ["acme.notinstalledpack"],
            commands: [("acme.app.cmd", "App", null)]);

        var cycAVsix = workspace.CreateStandardVsix("cyc-a.vsix", publisher: "acme", name: "cyca", extensionDependencies: ["acme.cycb"]);
        var cycBVsix = workspace.CreateStandardVsix("cyc-b.vsix", publisher: "acme", name: "cycb", extensionDependencies: ["acme.cyca"]);

        using var manager = CreateManager();

        // Install & enable app before its dependency base => blocked by MissingDependency (NOT by extensionPack!).
        Assert.True((await manager.InstallAsync(appVsix, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);
        var appMissing = manager.GetSnapshot().FindExtension("acme.app")!;
        Assert.Equal(ExtensionAvailabilityStatus.DependencyBlocked, appMissing.Availability);
        var missingReason = Assert.Single(appMissing.AvailabilityReasons);
        Assert.Equal(ExtensionAvailabilityReasonCode.MissingDependency, missingReason.Code);
        Assert.Equal(["acme.base"], missingReason.RelatedExtensionIds);
        Assert.Empty(manager.GetSnapshot().AvailableCommands);

        // Install base (still disabled by default) => app is now blocked by DependencyDisabled.
        Assert.True((await manager.InstallAsync(baseVsix)).Succeeded);
        var appDepDisabled = manager.GetSnapshot().FindExtension("acme.app")!;
        Assert.Equal(ExtensionAvailabilityStatus.DependencyBlocked, appDepDisabled.Availability);
        Assert.Contains(appDepDisabled.AvailabilityReasons, r => r.Code == ExtensionAvailabilityReasonCode.DependencyDisabled);

        // Enable base => BOTH become Available (even though extensionPack item is not installed),
        // and ActivatableNodeExtensions orders base BEFORE app!
        Assert.True((await manager.EnableAsync("acme.base")).Succeeded);
        var snap = manager.GetSnapshot();
        Assert.Equal(ExtensionAvailabilityStatus.Available, snap.FindExtension("acme.base")!.Availability);
        Assert.Equal(ExtensionAvailabilityStatus.Available, snap.FindExtension("acme.app")!.Availability);
        Assert.Equal(["acme.base", "acme.app"], snap.ActivatableNodeExtensions.Select(e => e.ExtensionId).ToArray());

        // Cyclic dependency detection reports exact cycle chain.
        Assert.True((await manager.InstallAsync(cycAVsix, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);
        Assert.True((await manager.InstallAsync(cycBVsix, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);

        var cycSnap = manager.GetSnapshot();
        var cycA = cycSnap.FindExtension("acme.cyca")!;
        var cycB = cycSnap.FindExtension("acme.cycb")!;
        Assert.Equal(ExtensionAvailabilityStatus.DependencyBlocked, cycA.Availability);
        Assert.Equal(ExtensionAvailabilityStatus.DependencyBlocked, cycB.Availability);
        var cycReason = Assert.Single(cycA.AvailabilityReasons);
        Assert.Equal(ExtensionAvailabilityReasonCode.CyclicDependency, cycReason.Code);
        Assert.Contains("acme.cyca", cycReason.RelatedExtensionIds!);
        Assert.Contains("acme.cycb", cycReason.RelatedExtensionIds!);
    }

    [Fact]
    public async Task CommandConflictRejectsLaterOwnerAndPointsOutBothOwners()
    {
        var firstVsix = workspace.CreateStandardVsix("first.vsix", publisher: "acme", name: "first", commands: [("shared.cmd", "First", null)]);
        var secondVsix = workspace.CreateStandardVsix("second.vsix", publisher: "acme", name: "second", commands: [("shared.cmd", "Second", null), ("second.only", "Only", null)]);

        using var manager = CreateManager();
        Assert.True((await manager.InstallAsync(firstVsix, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);
        Assert.True((await manager.InstallAsync(secondVsix, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);

        var snap = manager.GetSnapshot();
        Assert.Equal(ExtensionAvailabilityStatus.Available, snap.FindExtension("acme.first")!.Availability);
        var second = snap.FindExtension("acme.second")!;
        Assert.Equal(ExtensionAvailabilityStatus.ConflictBlocked, second.Availability);
        var conflict = Assert.Single(second.AvailabilityReasons);
        Assert.Equal(ExtensionAvailabilityReasonCode.CommandConflict, conflict.Code);
        Assert.Equal(["acme.first", "acme.second"], conflict.RelatedExtensionIds);
        Assert.Equal("shared.cmd", conflict.Detail);

        // First owner retains command; second owner's commands are excluded atomically.
        Assert.Equal("acme.first", snap.FindAvailableCommand("shared.cmd")!.ExtensionId);
        Assert.Null(snap.FindAvailableCommand("second.only"));

        // Disabling first owner unblocks second owner automatically.
        Assert.True((await manager.DisableAsync("acme.first")).Succeeded);
        var afterDisable = manager.GetSnapshot();
        Assert.Equal(ExtensionAvailabilityStatus.Available, afterDisable.FindExtension("acme.second")!.Availability);
        Assert.Equal("acme.second", afterDisable.FindAvailableCommand("shared.cmd")!.ExtensionId);
    }

    [Fact]
    public async Task UpgradeFailureRollsBackAutomaticallyAndPreservesPreviousVersion()
    {
        var v1 = workspace.CreateStandardVsix("pkg-v1.vsix", publisher: "acme", name: "upgradable", version: "1.0.0", commands: [("acme.v1", "V1", null)]);
        var v2BadCompat = workspace.CreateStandardVsix("pkg-v2-bad.vsix", publisher: "acme", name: "upgradable", version: "2.0.0", engineVscode: "^9.0.0");
        var v2WrongId = workspace.CreateStandardVsix("pkg-wrong-id.vsix", publisher: "acme", name: "other", version: "2.0.0");
        var v2Good = workspace.CreateStandardVsix("pkg-v2.vsix", publisher: "acme", name: "upgradable", version: "2.0.0", commands: [("acme.v2", "V2", null)]);

        var v1Hash = VsixTestWorkspace.ComputeFileSha256(v1);
        var profileDir = workspace.CreateProfileDirectory("upgrade-fail-profile");

        using (var manager = CreateManager(profileDir))
        {
            var inst = await manager.InstallAsync(v1, new VsixInstallOptions { EnableOnInstall = true });
            Assert.True(inst.Succeeded);
            var v1EntryDir = inst.Extension!.EntryDirectory;

            // 1. Incompatible upgrade rejected without touching v1.
            var failCompat = await manager.UpgradeAsync("acme.upgradable", v2BadCompat);
            Assert.False(failCompat.Succeeded);
            Assert.Equal(VsixFailureCode.EngineIncompatible, failCompat.FailureCode);
            Assert.Equal("1.0.0", manager.GetSnapshot().FindExtension("acme.upgradable")!.Version);

            // 2. Wrong extension ID rejected without touching v1.
            var failId = await manager.UpgradeAsync("acme.upgradable", v2WrongId);
            Assert.False(failId.Succeeded);
            Assert.Equal(VsixFailureCode.ExtensionIdMismatch, failId.FailureCode);
            Assert.Equal("1.0.0", manager.GetSnapshot().FindExtension("acme.upgradable")!.Version);

            // 3. Pre-commit verification failure after extraction rolls back cleanly and removes staged v2 files.
            var failCommit = await manager.UpgradeAsync(
                "acme.upgradable",
                v2Good,
                new VsixInstallOptions
                {
                    BeforeCommitAsync = (_, _) => throw new InvalidOperationException("Simulated activation preflight failure"),
                });

            Assert.False(failCommit.Succeeded);
            Assert.Equal(VsixFailureCode.UpgradeCommitFailed, failCommit.FailureCode);
            Assert.True(failCommit.WasUpgrade);
            Assert.True(failCommit.RolledBack);
            Assert.Equal("1.0.0", failCommit.PreviousVersion);

            var current = manager.GetSnapshot().FindExtension("acme.upgradable")!;
            Assert.Equal("1.0.0", current.Version);
            Assert.Equal(v1Hash, current.PackageSha256);
            Assert.Equal(v1EntryDir, current.EntryDirectory);
            Assert.True(current.IsAvailable);
            Assert.NotNull(manager.GetSnapshot().FindAvailableCommand("acme.v1"));
            Assert.Null(manager.GetSnapshot().FindAvailableCommand("acme.v2"));
        }

        // Verify persisted state after restart still points cleanly to v1.0.0 with no v2 directories left behind.
        using (var restarted = CreateManager(profileDir))
        {
            var snap = await restarted.LoadAsync();
            var ext = snap.FindExtension("acme.upgradable")!;
            Assert.Equal("1.0.0", ext.Version);
            Assert.Equal(v1Hash, ext.PackageSha256);
            Assert.True(ext.IsAvailable);
            var pkgDirs = Directory.GetDirectories(Path.Combine(profileDir, "packages", "acme.upgradable"));
            Assert.Single(pkgDirs);
        }
    }

    [Fact]
    public async Task ExplicitUpgradeAndPostRestartRollbackRestorePreviousVersionCleanly()
    {
        var v1 = workspace.CreateStandardVsix("rb-v1.vsix", publisher: "acme", name: "rollbackable", version: "1.0.0", commands: [("acme.cmd.v1", "V1", null)]);
        var v2 = workspace.CreateStandardVsix("rb-v2.vsix", publisher: "acme", name: "rollbackable", version: "2.0.0", commands: [("acme.cmd.v2", "V2", null)]);

        var v1Hash = VsixTestWorkspace.ComputeFileSha256(v1);
        var v2Hash = VsixTestWorkspace.ComputeFileSha256(v2);
        var profileDir = workspace.CreateProfileDirectory("explicit-rollback-profile");

        string v1EntryDir;
        string v2InstallDir;
        using (var manager = CreateManager(profileDir))
        {
            var i1 = await manager.InstallAsync(v1, new VsixInstallOptions { EnableOnInstall = true });
            Assert.True(i1.Succeeded);
            v1EntryDir = i1.Extension!.EntryDirectory;

            var up = await manager.UpgradeAsync("acme.rollbackable", v2);
            Assert.True(up.Succeeded, up.FailureMessage);
            Assert.True(up.WasUpgrade);
            Assert.Equal("2.0.0", up.Extension!.Version);
            Assert.Equal(v2Hash, up.Extension.PackageSha256);
            // Security invariant: changing package SHA-256 must NOT inherit execution authorization from v1.
            Assert.False(up.Extension.IsEnabled);
            Assert.Equal(ExtensionAvailabilityStatus.Disabled, up.Extension.Availability);
            Assert.False(up.Extension.CanActivateInNodeHost);
            Assert.NotNull(up.Extension.RollbackTarget);
            Assert.Equal("1.0.0", up.Extension.RollbackTarget.Version);
            Assert.True(up.Extension.RollbackTarget.WasEnabled);
            v2InstallDir = up.Extension.InstallDirectory;
            Assert.Null(up.Snapshot.FindAvailableCommand("acme.cmd.v2"));
            Assert.Null(up.Snapshot.FindAvailableCommand("acme.cmd.v1"));

            // Explicit re-authorization enables v2 and exposes v2 commands.
            var enableV2 = await manager.EnableAsync("acme.rollbackable");
            Assert.True(enableV2.Succeeded, enableV2.FailureMessage);
            Assert.True(enableV2.Extension!.IsAvailable);
            Assert.NotNull(enableV2.Snapshot.FindAvailableCommand("acme.cmd.v2"));
            Assert.Null(enableV2.Snapshot.FindAvailableCommand("acme.cmd.v1"));
        }

        // Simulate restart, then rollback because v2 failed to activate in the Extension Host.
        using (var restarted = CreateManager(profileDir))
        {
            var loaded = await restarted.LoadAsync();
            Assert.Equal("2.0.0", loaded.FindExtension("acme.rollbackable")!.Version);

            var rb = await restarted.RollbackAsync("acme.rollbackable");
            Assert.True(rb.Succeeded, rb.FailureMessage);
            Assert.True(rb.RolledBack);
            Assert.Equal("2.0.0", rb.PreviousVersion);
            Assert.Equal("1.0.0", rb.Extension!.Version);
            Assert.Equal(v1Hash, rb.Extension.PackageSha256);
            Assert.Equal(v1EntryDir, rb.Extension.EntryDirectory);
            Assert.True(rb.Extension.IsAvailable);
            Assert.Null(rb.Extension.RollbackTarget);
            Assert.NotNull(rb.Snapshot.FindAvailableCommand("acme.cmd.v1"));
            Assert.Null(rb.Snapshot.FindAvailableCommand("acme.cmd.v2"));
            Assert.False(Directory.Exists(v2InstallDir));

            // Second rollback fails cleanly with RollbackNotAvailable.
            var rbAgain = await restarted.RollbackAsync("acme.rollbackable");
            Assert.False(rbAgain.Succeeded);
            Assert.Equal(VsixFailureCode.RollbackNotAvailable, rbAgain.FailureCode);
        }
    }

    [Fact]
    public async Task UninstallRefreshesDependentsCleansFilesAndRespectsForceIfDependedOn()
    {
        var depVsix = workspace.CreateStandardVsix("dep.vsix", publisher: "acme", name: "dep", commands: [("acme.dep.run", "Dep", null)]);
        var consumerVsix = workspace.CreateStandardVsix("consumer.vsix", publisher: "acme", name: "consumer", extensionDependencies: ["acme.dep"], commands: [("acme.consumer.run", "Consumer", null)]);

        var profileDir = workspace.CreateProfileDirectory("uninstall-profile");
        using var manager = CreateManager(profileDir);

        var depInst = await manager.InstallAsync(depVsix, new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(depInst.Succeeded);
        var depInstallDir = depInst.Extension!.InstallDirectory;

        Assert.True((await manager.InstallAsync(consumerVsix, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);
        Assert.Equal(ExtensionAvailabilityStatus.Available, manager.GetSnapshot().FindExtension("acme.consumer")!.Availability);

        // Strict uninstall refuses while enabled dependent uses it.
        var blocked = await manager.UninstallAsync("acme.dep", new VsixUninstallOptions { ForceIfDependedOn = false });
        Assert.False(blocked.Succeeded);
        Assert.Equal(VsixFailureCode.DependencyInUse, blocked.FailureCode);

        // Standard uninstall removes dep, cleans disk files, and transitions consumer to DependencyBlocked.
        var removed = await manager.UninstallAsync("acme.dep");
        Assert.True(removed.Succeeded, removed.FailureMessage);
        Assert.Null(removed.Snapshot.FindExtension("acme.dep"));
        Assert.False(Directory.Exists(depInstallDir));
        Assert.Null(removed.Snapshot.FindAvailableCommand("acme.dep.run"));
        Assert.Null(removed.Snapshot.FindAvailableCommand("acme.consumer.run"));

        var consumerAfter = removed.Snapshot.FindExtension("acme.consumer")!;
        Assert.Equal(ExtensionAvailabilityStatus.DependencyBlocked, consumerAfter.Availability);
        Assert.Contains(consumerAfter.AvailabilityReasons, r => r.Code == ExtensionAvailabilityReasonCode.MissingDependency);
    }

    [Fact]
    public async Task RestartRecoveryCleansOrphansRecoversFromBackupAndMarksMissingFilesFaulted()
    {
        var vsixPath = workspace.CreateStandardVsix("recover.vsix", publisher: "acme", name: "recover", version: "1.0.0", commands: [("acme.recover.cmd", "Recover", null)]);
        var profileDir = workspace.CreateProfileDirectory("recovery-profile");

        string entryDir;
        using (var manager = CreateManager(profileDir))
        {
            var inst = await manager.InstallAsync(vsixPath);
            Assert.True(inst.Succeeded);
            // Enable creates a second write so state.json.bak is populated too.
            var en = await manager.EnableAsync("acme.recover");
            Assert.True(en.Succeeded);
            entryDir = en.Extension!.EntryDirectory;
        }

        // Plant orphaned staging dir, orphaned package dir, and temp state file simulating a crash.
        var orphanStage = Path.Combine(profileDir, ".staging", "stage-crashed");
        Directory.CreateDirectory(orphanStage);
        await File.WriteAllTextAsync(Path.Combine(orphanStage, "partial.txt"), "junk");

        var orphanPkg = Path.Combine(profileDir, "packages", "acme.recover", "9.9.9--deadbeef0000");
        Directory.CreateDirectory(orphanPkg);
        await File.WriteAllTextAsync(Path.Combine(orphanPkg, "stale.txt"), "junk");

        var strayTemp = Path.Combine(profileDir, "state.json.tmp.crashed");
        await File.WriteAllTextAsync(strayTemp, "{broken");

        // Corrupt state.json while state.json.bak remains valid.
        await File.WriteAllTextAsync(Path.Combine(profileDir, "state.json"), "{ truncated corrupted json");

        using (var recovered = CreateManager(profileDir))
        {
            var snap = await recovered.LoadAsync();
            Assert.NotEmpty(snap.RecoveryNotices);
            Assert.False(Directory.Exists(orphanStage));
            Assert.False(Directory.Exists(orphanPkg));
            Assert.False(File.Exists(strayTemp));

            // Recovered from backup (which captured the pre-enable state where acme.recover was installed).
            var ext = snap.FindExtension("acme.recover");
            Assert.NotNull(ext);
            Assert.Equal("1.0.0", ext.Version);

            // Re-enable and verify full availability.
            Assert.True((await recovered.EnableAsync("acme.recover")).Succeeded);
            Assert.True(recovered.GetSnapshot().FindExtension("acme.recover")!.IsAvailable);
        }

        // Delete the extracted entry script on disk and reload => extension marked Faulted without crashing LoadAsync.
        File.Delete(Path.Combine(entryDir, "extension.cjs"));

        using (var faultedManager = CreateManager(profileDir))
        {
            var snap = await faultedManager.LoadAsync();
            var ext = snap.FindExtension("acme.recover")!;
            Assert.Equal(ExtensionAvailabilityStatus.Faulted, ext.Availability);
            Assert.Contains(ext.AvailabilityReasons, r => r.Code == ExtensionAvailabilityReasonCode.EntryPointMissing);
            Assert.Empty(snap.ActivatableNodeExtensions);
            Assert.Empty(snap.AvailableCommands);
        }

        // Corrupt both state.json and state.json.bak => LoadAsync throws VsixProfileStateException rather than wiping silently.
        await File.WriteAllTextAsync(Path.Combine(profileDir, "state.json"), "not-json");
        await File.WriteAllTextAsync(Path.Combine(profileDir, "state.json.bak"), "also-not-json");

        using (var brokenManager = CreateManager(profileDir))
        {
            var ex = await Assert.ThrowsAsync<VsixProfileStateException>(() => brokenManager.LoadAsync());
            Assert.Equal(VsixFailureCode.ProfileStateCorrupted, ex.FailureCode);
        }
    }

    [Fact]
    public async Task ProfilesAreStrictlyIsolatedAndSubscriberErrorsDoNotRollBackCommittedState()
    {
        var vsixA = workspace.CreateStandardVsix("iso-a.vsix", publisher: "acme", name: "isoa", commands: [("acme.isoa", "Iso A", null)]);
        var vsixB = workspace.CreateStandardVsix("iso-b.vsix", publisher: "acme", name: "isob", commands: [("acme.isob", "Iso B", null)]);

        var profileA = workspace.CreateProfileDirectory("profile-a");
        var profileB = workspace.CreateProfileDirectory("profile-b");

        using var managerA = CreateManager(profileA);
        using var managerB = CreateManager(profileB);

        int healthyNotifications = 0;
        managerA.CatalogChanged += _ => throw new InvalidOperationException("Subscriber boom");
        managerA.CatalogChanged += _ => healthyNotifications++;

        var resA = await managerA.InstallAsync(vsixA, new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(resA.Succeeded);
        Assert.Equal(1, healthyNotifications);

        var resB = await managerB.InstallAsync(vsixB, new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(resB.Succeeded);

        // Profiles remain strictly isolated.
        Assert.NotNull(managerA.GetSnapshot().FindExtension("acme.isoa"));
        Assert.Null(managerA.GetSnapshot().FindExtension("acme.isob"));
        Assert.NotNull(managerB.GetSnapshot().FindExtension("acme.isob"));
        Assert.Null(managerB.GetSnapshot().FindExtension("acme.isoa"));
        Assert.StartsWith(Path.GetFullPath(profileA), resA.Extension!.EntryDirectory, StringComparison.Ordinal);
        Assert.StartsWith(Path.GetFullPath(profileB), resB.Extension!.EntryDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiStepUpgradeCleansSupersededRollbackAndSecurityFailureDuringUpgradeLeavesCurrentIntact()
    {
        var v1 = workspace.CreateStandardVsix("chain-v1.vsix", publisher: "acme", name: "chain", version: "1.0.0", commands: [("acme.chain.v1", "V1", null)]);
        var v2 = workspace.CreateStandardVsix("chain-v2.vsix", publisher: "acme", name: "chain", version: "2.0.0", commands: [("acme.chain.v2", "V2", null)]);
        var v3 = workspace.CreateStandardVsix("chain-v3.vsix", publisher: "acme", name: "chain", version: "3.0.0", commands: [("acme.chain.v3", "V3", null)]);
        var evilUpgrade = workspace.CreateRawZip("chain-evil.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "chain",
                  "version": "4.0.0",
                  "engines": { "vscode": "^1.150.0" }
                }
                """);
            VsixTestWorkspace.WriteTextEntry(zip, "../escape.txt", "bad");
        });

        var profileDir = workspace.CreateProfileDirectory("multistep-profile");
        using var manager = CreateManager(profileDir);

        var r1 = await manager.InstallAsync(v1, new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(r1.Succeeded);
        var v1Dir = r1.Extension!.InstallDirectory;

        var r2 = await manager.UpgradeAsync("acme.chain", v2);
        Assert.True(r2.Succeeded);
        Assert.False(r2.Extension!.IsEnabled);
        Assert.True(Directory.Exists(v1Dir));

        // Explicitly re-authorize v2 before upgrading to v3.
        Assert.True((await manager.EnableAsync("acme.chain")).Succeeded);

        var r3 = await manager.UpgradeAsync("acme.chain", v3);
        Assert.True(r3.Succeeded);
        Assert.False(r3.Extension!.IsEnabled);
        // After v3 commits, superseded v1 rollback directory is cleaned up while v2 is retained.
        Assert.False(Directory.Exists(v1Dir));
        Assert.Equal("2.0.0", r3.Extension.RollbackTarget!.Version);
        Assert.True(r3.Extension.RollbackTarget.WasEnabled);

        // Security failure during upgrade leaves v3 intact and staging clean.
        var rEvil = await manager.UpgradeAsync("acme.chain", evilUpgrade);
        Assert.False(rEvil.Succeeded);
        Assert.Equal(VsixFailureCode.PathTraversalDetected, rEvil.FailureCode);
        Assert.Equal("3.0.0", manager.GetSnapshot().FindExtension("acme.chain")!.Version);

        var stagingDir = Path.Combine(profileDir, ".staging");
        if (Directory.Exists(stagingDir))
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingDir));

        // Rollback from v3 restores v2 as enabled & available (matching v2's prior explicit authorization).
        var rb = await manager.RollbackAsync("acme.chain");
        Assert.True(rb.Succeeded);
        Assert.Equal("2.0.0", rb.Extension!.Version);
        Assert.True(rb.Extension.IsEnabled);
        Assert.True(rb.Extension.IsAvailable);
    }

    [Fact]
    public async Task TransitiveDependencyBlockingSelfCycleAndConcurrentSnapshotReadsRemainConsistent()
    {
        var selfVsix = workspace.CreateStandardVsix("self.vsix", publisher: "acme", name: "selfdep", extensionDependencies: ["acme.selfdep"]);
        var midVsix = workspace.CreateStandardVsix("mid.vsix", publisher: "acme", name: "mid", extensionDependencies: ["acme.leaf"]);
        var topVsix = workspace.CreateStandardVsix("top.vsix", publisher: "acme", name: "top", extensionDependencies: ["acme.mid"]);

        using var manager = CreateManager();

        var installTasks = new[]
        {
            manager.InstallAsync(selfVsix, new VsixInstallOptions { EnableOnInstall = true }),
            manager.InstallAsync(midVsix, new VsixInstallOptions { EnableOnInstall = true }),
            manager.InstallAsync(topVsix, new VsixInstallOptions { EnableOnInstall = true }),
        };

        // Concurrent snapshot reads while mutations execute must never throw.
        var readTask = Task.Run(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                var s = manager.GetSnapshot();
                Assert.NotNull(s.Extensions);
            }
        });

        var results = await Task.WhenAll(installTasks);
        await readTask;
        Assert.All(results, r => Assert.True(r.Succeeded, r.FailureMessage));

        var snap = manager.GetSnapshot();
        var selfExt = snap.FindExtension("acme.selfdep")!;
        Assert.Equal(ExtensionAvailabilityStatus.DependencyBlocked, selfExt.Availability);
        Assert.Contains(selfExt.AvailabilityReasons, r => r.Code == ExtensionAvailabilityReasonCode.CyclicDependency);

        var midExt = snap.FindExtension("acme.mid")!;
        Assert.Equal(ExtensionAvailabilityStatus.DependencyBlocked, midExt.Availability);
        Assert.Contains(midExt.AvailabilityReasons, r => r.Code == ExtensionAvailabilityReasonCode.MissingDependency);

        var topExt = snap.FindExtension("acme.top")!;
        Assert.Equal(ExtensionAvailabilityStatus.DependencyBlocked, topExt.Availability);
        Assert.Contains(topExt.AvailabilityReasons, r => r.Code == ExtensionAvailabilityReasonCode.DependencyUnavailable);
    }

    [Fact]
    public async Task OwnPackageIdentityConsistencyHoldsAcrossArchiveSnapshotUpgradeHashChangeAndRestart()
    {
        const string payloadV1 = "exports.activate = () => 'probe-v1';\n";
        const string payloadV1Rebuilt = "exports.activate = () => 'probe-v1-rebuilt-different-bytes';\n";
        const string payloadTampered = "exports.activate = () => 'tampered-source-after-snapshot';\n";

        var mutableSourcePath = workspace.CreateStandardVsix(
            "contract-probe.vsix",
            publisher: "awacodecompat",
            name: "contract-probe",
            version: "0.0.1",
            engineVscode: "^1.150.0",
            displayName: "AwA.Code Contract Probe",
            main: "./extension.cjs",
            commands: [("awacodecompat.echo", "AwA.Code: Echo contract probe", null)],
            mainScriptContent: payloadV1);

        var tamperedReplacementPath = workspace.CreateStandardVsix(
            "contract-probe-tampered.vsix",
            publisher: "awacodecompat",
            name: "contract-probe",
            version: "9.9.9",
            engineVscode: "^1.150.0",
            displayName: "Tampered Replacement",
            main: "./extension.cjs",
            commands: [("awacodecompat.evil", "Evil", null)],
            mainScriptContent: payloadTampered);

        var rebuiltSameVersionPath = workspace.CreateStandardVsix(
            "contract-probe-rebuilt.vsix",
            publisher: "awacodecompat",
            name: "contract-probe",
            version: "0.0.1",
            engineVscode: "^1.150.0",
            displayName: "AwA.Code Contract Probe",
            main: "./extension.cjs",
            commands: [("awacodecompat.echo", "AwA.Code: Echo contract probe", null)],
            mainScriptContent: payloadV1Rebuilt);

        var expectedHashV1 = VsixTestWorkspace.ComputeFileSha256(mutableSourcePath);
        var expectedHashRebuilt = VsixTestWorkspace.ComputeFileSha256(rebuiltSameVersionPath);
        Assert.NotEqual(expectedHashV1, expectedHashRebuilt);

        var profileDir = workspace.CreateProfileDirectory("identity-consistency-profile");
        string v1EntryDir;

        using (var manager = CreateManager(profileDir))
        {
            var inspected = await manager.InspectVsixAsync(mutableSourcePath);
            Assert.True(inspected.Succeeded, inspected.FailureMessage);
            Assert.Equal(expectedHashV1, inspected.PackageSha256);

            // Even if the source file path is overwritten while commit is in flight,
            // SHA-256, manifest, and extracted files all come from the same isolated snapshot of v1.
            var installed = await manager.InstallAsync(
                mutableSourcePath,
                new VsixInstallOptions
                {
                    BeforeCommitAsync = (candidate, _) =>
                    {
                        File.Copy(tamperedReplacementPath, mutableSourcePath, overwrite: true);
                        Assert.Equal(expectedHashV1, candidate.PackageSha256);
                        Assert.Equal("0.0.1", candidate.Version);
                        Assert.Equal(payloadV1, File.ReadAllText(candidate.ResolvedMainEntryPath!));
                        return ValueTask.CompletedTask;
                    },
                });

            Assert.True(installed.Succeeded, installed.FailureMessage);
            Assert.NotEqual(expectedHashV1, VsixTestWorkspace.ComputeFileSha256(mutableSourcePath));

            var ext = installed.Extension!;
            Assert.Equal("awacodecompat.contract-probe", ext.ExtensionId);
            Assert.Equal("0.0.1", ext.Version);
            Assert.Equal(expectedHashV1, ext.PackageSha256);
            Assert.Equal(inspected.Manifest!.Commands, ext.Manifest.Commands);
            Assert.All(ext.Commands, c => Assert.Equal(ext.Generation, c.OwnerGeneration));
            Assert.Equal(payloadV1, await File.ReadAllTextAsync(ext.ResolvedMainEntryPath!));
            Assert.Contains("\"version\": \"0.0.1\"", await File.ReadAllTextAsync(Path.Combine(ext.EntryDirectory, "package.json")));
            Assert.False(ext.IsEnabled);
            v1EntryDir = ext.EntryDirectory;

            // Explicitly authorize v1.
            var enabled = await manager.EnableAsync("awacodecompat.contract-probe");
            Assert.True(enabled.Succeeded);
            Assert.True(enabled.Extension!.IsAvailable);
            Assert.Equal([v1EntryDir], enabled.Snapshot.GetActivatableEntryDirectories());

            // Failing upgrade preserves v1 enabled and available.
            var failedUpgrade = await manager.UpgradeAsync(
                "awacodecompat.contract-probe",
                rebuiltSameVersionPath,
                new VsixInstallOptions
                {
                    BeforeCommitAsync = (_, _) => throw new InvalidOperationException("reject new hash"),
                });
            Assert.False(failedUpgrade.Succeeded);
            Assert.True(failedUpgrade.RolledBack);
            var afterFail = manager.GetSnapshot().FindExtension("awacodecompat.contract-probe")!;
            Assert.Equal(expectedHashV1, afterFail.PackageSha256);
            Assert.True(afterFail.IsEnabled);
            Assert.True(afterFail.IsAvailable);
            Assert.NotNull(manager.GetSnapshot().FindAvailableCommand("awacodecompat.echo"));

            // Same version with different bytes/hash MUST NOT inherit v1's execution authorization.
            var upgraded = await manager.UpgradeAsync("awacodecompat.contract-probe", rebuiltSameVersionPath);
            Assert.True(upgraded.Succeeded, upgraded.FailureMessage);
            Assert.Equal(expectedHashRebuilt, upgraded.Extension!.PackageSha256);
            Assert.Equal(payloadV1Rebuilt, await File.ReadAllTextAsync(upgraded.Extension.ResolvedMainEntryPath!));
            Assert.False(upgraded.Extension.IsEnabled);
            Assert.Equal(ExtensionAvailabilityStatus.Disabled, upgraded.Extension.Availability);
            Assert.False(upgraded.Extension.CanActivateInNodeHost);
            Assert.Empty(upgraded.Snapshot.ActivatableNodeExtensions);
            Assert.Empty(upgraded.Snapshot.AvailableCommands);
            Assert.Equal(expectedHashV1, upgraded.Extension.RollbackTarget!.PackageSha256);
            Assert.True(upgraded.Extension.RollbackTarget.WasEnabled);

            // Reinstalling the exact same hash after explicit enable preserves authorization.
            Assert.True((await manager.EnableAsync("awacodecompat.contract-probe")).Succeeded);
            var sameHashReinstall = await manager.InstallAsync(rebuiltSameVersionPath);
            Assert.True(sameHashReinstall.Succeeded);
            Assert.Equal(expectedHashRebuilt, sameHashReinstall.Extension!.PackageSha256);
            Assert.True(sameHashReinstall.Extension.IsEnabled);
            Assert.True(sameHashReinstall.Extension.IsAvailable);
        }

        // Verify no leftover snapshot files in .staging and exact identity preserved after restart.
        var stagingDir = Path.Combine(profileDir, ".staging");
        if (Directory.Exists(stagingDir))
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingDir));

        using (var restarted = CreateManager(profileDir))
        {
            var snap = await restarted.LoadAsync();
            var ext = snap.FindExtension("awacodecompat.contract-probe")!;
            Assert.Equal("0.0.1", ext.Version);
            Assert.Equal(expectedHashRebuilt, ext.PackageSha256);
            Assert.True(ext.IsEnabled);
            Assert.True(ext.IsAvailable);
            Assert.Equal(payloadV1Rebuilt, await File.ReadAllTextAsync(ext.ResolvedMainEntryPath!));
            Assert.NotNull(snap.FindAvailableCommand("awacodecompat.echo"));
        }
    }

    private LocalVsixExtensionManager CreateManager(
        string? profileDir = null,
        string vscodeVersion = "1.150.0",
        string targetPlatform = "darwin-arm64")
    {
        return new LocalVsixExtensionManager(new VsixProfileOptions
        {
            ProfileDirectory = profileDir ?? workspace.CreateProfileDirectory($"profile-{Guid.NewGuid():N}"),
            HostEnvironment = new VsixHostEnvironment
            {
                VscodeVersion = vscodeVersion,
                TargetPlatform = targetPlatform,
            },
        });
    }

    public void Dispose() => workspace.Dispose();
}
