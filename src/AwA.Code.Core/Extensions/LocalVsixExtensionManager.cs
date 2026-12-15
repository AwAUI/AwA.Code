using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Extensions;

public sealed class VsixProfileStateException(VsixFailureCode failureCode, string message)
    : Exception($"{failureCode}: {message}")
{
    public VsixFailureCode FailureCode { get; } = failureCode;
}

public sealed class LocalVsixExtensionManager : ILocalExtensionManager, IDisposable
{
    private readonly VsixSecurityLimits securityLimits;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Lock snapshotLock = new();

    private ProfileStateDocument state = ProfileStateDocument.Empty;
    private ExtensionCatalogSnapshot currentSnapshot;
    private bool loaded;
    private bool disposed;

    public LocalVsixExtensionManager(VsixProfileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ProfileDirectory))
            throw new ArgumentException("ProfileDirectory is required.", nameof(options));

        ProfileDirectory = Path.GetFullPath(options.ProfileDirectory);
        HostEnvironment = options.HostEnvironment ?? new VsixHostEnvironment();
        securityLimits = options.SecurityLimits ?? new VsixSecurityLimits();
        currentSnapshot = ExtensionAvailabilityEvaluator.BuildSnapshot(ProfileDirectory, state, HostEnvironment);
    }

    public string ProfileDirectory { get; }
    public VsixHostEnvironment HostEnvironment { get; }

    public event Action<ExtensionCatalogSnapshot>? CatalogChanged;

    public ExtensionCatalogSnapshot GetSnapshot()
    {
        lock (snapshotLock)
            return currentSnapshot;
    }

    public async Task<ExtensionCatalogSnapshot> LoadAsync(CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        ExtensionCatalogSnapshot snapshot;
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var load = await ProfileStateStore.LoadAndRecoverAsync(ProfileDirectory, cancellation).ConfigureAwait(false);
            if (!load.Succeeded)
                throw new VsixProfileStateException(load.FailureCode, load.FailureMessage ?? "Failed to load profile state.");

            state = load.State;
            loaded = true;
            snapshot = ExtensionAvailabilityEvaluator.BuildSnapshot(ProfileDirectory, state, HostEnvironment, load.RecoveryNotices);
            PublishSnapshot(snapshot);
        }
        finally
        {
            gate.Release();
        }

        NotifyCatalogChanged(snapshot);
        return snapshot;
    }

    public async Task<VsixInspectionResult> InspectVsixAsync(string vsixPath, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var (validated, failureCode, failureMessage, sha256, metrics) = await VsixPackageInspector
            .InspectAsync(vsixPath, HostEnvironment, securityLimits, cancellation)
            .ConfigureAwait(false);

        var normalizedPath = string.IsNullOrWhiteSpace(vsixPath) ? string.Empty : Path.GetFullPath(vsixPath);

        if (validated is null)
        {
            return new VsixInspectionResult(
                Succeeded: false,
                FailureCode: failureCode,
                FailureMessage: failureMessage,
                SourcePath: normalizedPath,
                PackageSha256: sha256,
                Metrics: metrics,
                Manifest: null,
                IsCompatibleWithHost: false,
                CompatibilityIssues: []);
        }

        return new VsixInspectionResult(
            Succeeded: true,
            FailureCode: VsixFailureCode.None,
            FailureMessage: null,
            SourcePath: validated.SourcePath,
            PackageSha256: validated.PackageSha256,
            Metrics: validated.Metrics,
            Manifest: validated.Manifest,
            IsCompatibleWithHost: validated.IsCompatibleWithHost,
            CompatibilityIssues: validated.CompatibilityIssues);
    }

    public Task<VsixOperationResult> InstallAsync(
        string vsixPath,
        VsixInstallOptions? options = null,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return InstallCoreAsync(vsixPath, options ?? new VsixInstallOptions(), requireExisting: false, cancellation);
    }

    public Task<VsixOperationResult> UpgradeAsync(
        string extensionId,
        string vsixPath,
        VsixInstallOptions? options = null,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(extensionId))
        {
            var snap = GetSnapshot();
            return Task.FromResult(new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.ExtensionNotFound,
                FailureMessage: "Extension ID is required for upgrade.",
                Extension: null,
                Snapshot: snap));
        }

        var merged = (options ?? new VsixInstallOptions()) with
        {
            AllowUpgrade = true,
            ExpectedExtensionId = extensionId.Trim(),
        };

        return InstallCoreAsync(vsixPath, merged, requireExisting: true, cancellation);
    }

    public async Task<VsixOperationResult> EnableAsync(string extensionId, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return await SetEnabledCoreAsync(extensionId, enabled: true, cancellation).ConfigureAwait(false);
    }

    public Task<VsixOperationResult> EnableLanguagePackAsync(string extensionId, string expectedPackageSha256,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPackageSha256);
        return SetEnabledCoreAsync(extensionId, enabled: true, cancellation, expectedPackageSha256);
    }

    public async Task<VsixOperationResult> DisableAsync(string extensionId, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return await SetEnabledCoreAsync(extensionId, enabled: false, cancellation).ConfigureAwait(false);
    }

    public async Task<VsixOperationResult> RollbackAsync(string extensionId, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        ExtensionCatalogSnapshot? notifySnapshot = null;
        VsixOperationResult result;

        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(cancellation).ConfigureAwait(false);
            var existing = FindRecord(extensionId);
            if (existing is null)
            {
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.ExtensionNotFound,
                    FailureMessage: $"Extension '{extensionId}' is not installed in this profile.",
                    Extension: null,
                    Snapshot: GetSnapshot());
            }

            if (existing.RollbackTarget is null)
            {
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.RollbackNotAvailable,
                    FailureMessage: $"Extension '{existing.ExtensionId}' has no retained previous version to roll back to.",
                    Extension: GetSnapshot().FindExtension(existing.ExtensionId),
                    Snapshot: GetSnapshot());
            }

            var rb = existing.RollbackTarget;
            var rbInstallDir = ProfileStateStore.ResolveContainedDirectory(ProfileDirectory, rb.RelativeInstallDirectory);
            var rbEntryDir = rbInstallDir is null ? null : Path.Combine(rbInstallDir, "extension");
            if (rbInstallDir is null || rbEntryDir is null || !File.Exists(Path.Combine(rbEntryDir, "package.json")))
            {
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.RollbackNotAvailable,
                    FailureMessage: $"Retained rollback files for '{existing.ExtensionId}' ({rb.Version}) are missing on disk.",
                    Extension: GetSnapshot().FindExtension(existing.ExtensionId),
                    Snapshot: GetSnapshot());
            }

            long nextEnableOrder = state.NextEnableOrder;
            bool restoreEnabled = rb.WasEnabled && (rb.Manifest.LanguagePack is not { } rollbackPack ||
                (CanEnablePackLocale(rollbackPack.Locale, existing.ExtensionId) && HasCapacityForEnabledPack(existing.ExtensionId) &&
                 WorkbenchLanguagePackFormat.TryReadInstalledFile(ProfileDirectory,
                     new(existing.ExtensionId, rb.Version, rb.PackageSha256, rb.Manifest.EngineVscodeRange, rollbackPack), out _)));
            long enableOrder = restoreEnabled
                ? (existing.EnableOrder > 0 ? existing.EnableOrder : nextEnableOrder++)
                : 0;

            var restored = new PersistedExtensionRecord(
                ExtensionId: existing.ExtensionId,
                Version: rb.Version,
                PackageSha256: rb.PackageSha256,
                RelativeInstallDirectory: rb.RelativeInstallDirectory,
                RelativeMainEntry: rb.RelativeMainEntry,
                RelativeBrowserEntry: rb.RelativeBrowserEntry,
                IsEnabled: restoreEnabled,
                EnableOrder: enableOrder,
                Generation: existing.Generation + 1,
                InstalledAtUtc: rb.InstalledAtUtc,
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                Manifest: rb.Manifest,
                RollbackTarget: null);

            var nextExtensions = state.Extensions
                .Select(e => string.Equals(e.ExtensionId, existing.ExtensionId, StringComparison.OrdinalIgnoreCase) ? restored : e)
                .ToArray();

            var nextState = state with
            {
                CatalogVersion = state.CatalogVersion + 1,
                NextEnableOrder = nextEnableOrder,
                Extensions = nextExtensions,
            };

            await ProfileStateStore.SaveAtomicAsync(ProfileDirectory, nextState, cancellation).ConfigureAwait(false);

            state = nextState;
            var nextSnapshot = ExtensionAvailabilityEvaluator.BuildSnapshot(ProfileDirectory, state, HostEnvironment);
            PublishSnapshot(nextSnapshot);
            notifySnapshot = nextSnapshot;

            // Remove the failed newer version directory if distinct from restored directory.
            if (!string.Equals(existing.RelativeInstallDirectory, rb.RelativeInstallDirectory, StringComparison.OrdinalIgnoreCase))
            {
                var failedInstallDir = ProfileStateStore.ResolveContainedDirectory(ProfileDirectory, existing.RelativeInstallDirectory);
                if (failedInstallDir is not null)
                    VsixPackageInspector.SafeDeleteDirectory(failedInstallDir);
            }

            result = new VsixOperationResult(
                Succeeded: true,
                FailureCode: VsixFailureCode.None,
                FailureMessage: null,
                Extension: nextSnapshot.FindExtension(restored.ExtensionId),
                Snapshot: nextSnapshot,
                WasUpgrade: false,
                RolledBack: true,
                PreviousVersion: existing.Version);
        }
        finally
        {
            gate.Release();
        }

        if (notifySnapshot is not null)
            NotifyCatalogChanged(notifySnapshot);

        return result;
    }

    public async Task<VsixOperationResult> UninstallAsync(
        string extensionId,
        VsixUninstallOptions? options = null,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var opts = options ?? new VsixUninstallOptions();

        ExtensionCatalogSnapshot? notifySnapshot = null;
        VsixOperationResult result;

        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(cancellation).ConfigureAwait(false);
            var existing = FindRecord(extensionId);
            if (existing is null)
            {
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.ExtensionNotFound,
                    FailureMessage: $"Extension '{extensionId}' is not installed in this profile.",
                    Extension: null,
                    Snapshot: GetSnapshot());
            }

            if (!opts.ForceIfDependedOn)
            {
                var dependents = state.Extensions
                    .Where(e => !string.Equals(e.ExtensionId, existing.ExtensionId, StringComparison.OrdinalIgnoreCase) &&
                                e.IsEnabled &&
                                e.Manifest.ExtensionDependencies.Contains(existing.ExtensionId, StringComparer.OrdinalIgnoreCase))
                    .Select(static e => e.ExtensionId)
                    .OrderBy(static id => id, StringComparer.Ordinal)
                    .ToArray();

                if (dependents.Length > 0)
                {
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: VsixFailureCode.DependencyInUse,
                        FailureMessage: $"Cannot uninstall '{existing.ExtensionId}' because enabled extension(s) depend on it: {string.Join(", ", dependents)}.",
                        Extension: GetSnapshot().FindExtension(existing.ExtensionId),
                        Snapshot: GetSnapshot(),
                        Issues:
                        [
                            new ExtensionAvailabilityReason(
                                ExtensionAvailabilityReasonCode.DependencyUnavailable,
                                $"Enabled extension(s) depend on '{existing.ExtensionId}'.",
                                RelatedExtensionIds: dependents,
                                Detail: existing.ExtensionId),
                        ]);
                }
            }

            var priorDescriptor = GetSnapshot().FindExtension(existing.ExtensionId);
            var nextExtensions = state.Extensions
                .Where(e => !string.Equals(e.ExtensionId, existing.ExtensionId, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var nextState = state with
            {
                CatalogVersion = state.CatalogVersion + 1,
                Extensions = nextExtensions,
            };

            // Persist removal before deleting files so crashes never leave dangling references.
            await ProfileStateStore.SaveAtomicAsync(ProfileDirectory, nextState, cancellation).ConfigureAwait(false);

            state = nextState;
            var nextSnapshot = ExtensionAvailabilityEvaluator.BuildSnapshot(ProfileDirectory, state, HostEnvironment);
            PublishSnapshot(nextSnapshot);
            notifySnapshot = nextSnapshot;

            CleanupExtensionPackageDirectories(existing);

            result = new VsixOperationResult(
                Succeeded: true,
                FailureCode: VsixFailureCode.None,
                FailureMessage: null,
                Extension: priorDescriptor,
                Snapshot: nextSnapshot,
                PreviousVersion: existing.Version);
        }
        finally
        {
            gate.Release();
        }

        if (notifySnapshot is not null)
            NotifyCatalogChanged(notifySnapshot);

        return result;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        gate.Dispose();
    }

    private async Task<VsixOperationResult> InstallCoreAsync(
        string vsixPath,
        VsixInstallOptions opts,
        bool requireExisting,
        CancellationToken cancellation)
    {
        ExtensionCatalogSnapshot? notifySnapshot = null;
        VsixOperationResult result;

        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(cancellation).ConfigureAwait(false);

            PersistedExtensionRecord? expectedExisting = null;
            if (!string.IsNullOrWhiteSpace(opts.ExpectedExtensionId))
            {
                expectedExisting = FindRecord(opts.ExpectedExtensionId);
                if (requireExisting && expectedExisting is null)
                {
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: VsixFailureCode.ExtensionNotFound,
                        FailureMessage: $"Cannot upgrade '{opts.ExpectedExtensionId}': extension is not installed.",
                        Extension: null,
                        Snapshot: GetSnapshot());
                }
            }

            // Capture a single bounded isolated snapshot of the source archive under .staging/
            // so SHA-256, manifest parsing, compatibility checks, and extraction all read the exact same bytes.
            var stagingRoot = ProfileStateStore.GetStagingDirectory(ProfileDirectory);
            var (archiveSnapshot, snapFailure, snapError) = await VsixPackageInspector
                .CaptureSnapshotAsync(vsixPath, stagingRoot, securityLimits, cancellation)
                .ConfigureAwait(false);

            if (archiveSnapshot is null)
            {
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: snapFailure,
                    FailureMessage: snapError,
                    Extension: expectedExisting is null ? null : GetSnapshot().FindExtension(expectedExisting.ExtensionId),
                    Snapshot: GetSnapshot(),
                    WasUpgrade: expectedExisting is not null,
                    RolledBack: false,
                    PreviousVersion: expectedExisting?.Version);
            }

            ValidatedVsixPackage? validated;
            VsixFailureCode inspectFailure;
            string? inspectError;
            StagedVsixExtraction? staged;
            VsixFailureCode extractFailure;
            string? extractError;
            PersistedExtensionRecord? existing;
            ExtensionManifestInfo manifest;

            await using (archiveSnapshot)
            {
                (validated, inspectFailure, inspectError, _, _) = await VsixPackageInspector
                    .InspectSnapshotAsync(archiveSnapshot, HostEnvironment, securityLimits, cancellation)
                    .ConfigureAwait(false);

                if (validated is null)
                {
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: inspectFailure,
                        FailureMessage: inspectError,
                        Extension: expectedExisting is null ? null : GetSnapshot().FindExtension(expectedExisting.ExtensionId),
                        Snapshot: GetSnapshot(),
                        WasUpgrade: expectedExisting is not null,
                        RolledBack: false,
                        PreviousVersion: expectedExisting?.Version);
                }

                manifest = validated.Manifest;
                if (!string.IsNullOrWhiteSpace(opts.ExpectedExtensionId) &&
                    !string.Equals(manifest.ExtensionId, opts.ExpectedExtensionId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: VsixFailureCode.ExtensionIdMismatch,
                        FailureMessage: $"Expected VSIX for extension '{opts.ExpectedExtensionId.Trim()}', but archive declares '{manifest.ExtensionId}'.",
                        Extension: expectedExisting is null ? null : GetSnapshot().FindExtension(expectedExisting.ExtensionId),
                        Snapshot: GetSnapshot(),
                        WasUpgrade: expectedExisting is not null,
                        RolledBack: false,
                        PreviousVersion: expectedExisting?.Version);
                }

                if ((opts.ExpectedPackageSha256 is not null &&
                     !string.Equals(opts.ExpectedPackageSha256, validated.PackageSha256, StringComparison.OrdinalIgnoreCase)) ||
                    (opts.ExpectedVersion is not null && !string.Equals(opts.ExpectedVersion, manifest.Version, StringComparison.Ordinal)))
                    return new VsixOperationResult(false, VsixFailureCode.VsixManifestMismatch,
                        "The VSIX digest or version does not match the selected download.",
                        GetSnapshot().FindExtension(manifest.ExtensionId), GetSnapshot());

                if (opts.RequireWorkbenchLanguagePack && manifest.LanguagePack is null)
                    return new VsixOperationResult(false, VsixFailureCode.InvalidLanguagePack,
                        "The downloaded VSIX is not a data-only AwA.Code workbench language pack.",
                        GetSnapshot().FindExtension(manifest.ExtensionId), GetSnapshot());

                existing = FindRecord(manifest.ExtensionId);
                if (requireExisting && existing is null)
                {
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: VsixFailureCode.ExtensionNotFound,
                        FailureMessage: $"Cannot upgrade '{manifest.ExtensionId}': extension is not installed.",
                        Extension: null,
                        Snapshot: GetSnapshot());
                }

                if (existing is not null && !opts.AllowUpgrade)
                {
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: VsixFailureCode.AlreadyInstalled,
                        FailureMessage: $"Extension '{manifest.ExtensionId}' ({existing.Version}) is already installed and AllowUpgrade is false.",
                        Extension: GetSnapshot().FindExtension(existing.ExtensionId),
                        Snapshot: GetSnapshot(),
                        WasUpgrade: false,
                        PreviousVersion: existing.Version);
                }

                if (existing is not null && (existing.Manifest.LanguagePack is null) != (manifest.LanguagePack is null))
                    return new VsixOperationResult(false, VsixFailureCode.InvalidLanguagePack,
                        "An update cannot change between a language pack and a regular extension. Uninstall the original package first.",
                        GetSnapshot().FindExtension(existing.ExtensionId), GetSnapshot());

                if (!validated.IsCompatibleWithHost && !opts.AllowIncompatible)
                {
                    var firstIssue = validated.CompatibilityIssues[0];
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: MapCompatibilityReasonToFailureCode(firstIssue.Code),
                        FailureMessage: firstIssue.Message,
                        Extension: existing is null ? null : GetSnapshot().FindExtension(existing.ExtensionId),
                        Snapshot: GetSnapshot(),
                        WasUpgrade: existing is not null,
                        RolledBack: false,
                        PreviousVersion: existing?.Version,
                        Issues: validated.CompatibilityIssues);
                }

                // Extract directly from the exact same isolated archive snapshot into a fresh staging directory.
                (staged, extractFailure, extractError) = await VsixPackageInspector
                    .ExtractSnapshotToStagingAsync(archiveSnapshot, validated, stagingRoot, securityLimits, cancellation)
                    .ConfigureAwait(false);
            }

            if (staged is null)
            {
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: extractFailure,
                    FailureMessage: extractError,
                    Extension: existing is null ? null : GetSnapshot().FindExtension(existing.ExtensionId),
                    Snapshot: GetSnapshot(),
                    WasUpgrade: existing is not null,
                    RolledBack: existing is not null,
                    PreviousVersion: existing?.Version);
            }

            var targetRelDir = ProfileStateStore.BuildRelativePackageDirectory(manifest.ExtensionId, manifest.Version, validated.PackageSha256);
            var targetFullDir = ProfileStateStore.ResolveContainedDirectory(ProfileDirectory, targetRelDir)
                ?? throw new InvalidOperationException("Target package directory escaped profile directory.");

            bool createdNewPackageDir = false;
            try
            {
                var targetEntryManifest = Path.Combine(targetFullDir, "extension", "package.json");
                bool isReferencedByExisting = existing is not null &&
                    (string.Equals(existing.RelativeInstallDirectory, targetRelDir, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(existing.RollbackTarget?.RelativeInstallDirectory, targetRelDir, StringComparison.OrdinalIgnoreCase));

                if (Directory.Exists(targetFullDir) && isReferencedByExisting && File.Exists(targetEntryManifest))
                {
                    // Identical immutable content-addressed version already present and verified; drop staging copy.
                    VsixPackageInspector.SafeDeleteDirectory(staged.StagingDirectory);
                }
                else
                {
                    if (Directory.Exists(targetFullDir))
                        VsixPackageInspector.SafeDeleteDirectory(targetFullDir);

                    var parentDir = Path.GetDirectoryName(targetFullDir)!;
                    Directory.CreateDirectory(parentDir);
                    Directory.Move(staged.StagingDirectory, targetFullDir);
                    createdNewPackageDir = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                VsixPackageInspector.SafeDeleteDirectory(staged.StagingDirectory);
                if (createdNewPackageDir)
                    VsixPackageInspector.SafeDeleteDirectory(targetFullDir);

                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.IoError,
                    FailureMessage: $"Failed to publish staged package into profile directory: {ex.Message}",
                    Extension: existing is null ? null : GetSnapshot().FindExtension(existing.ExtensionId),
                    Snapshot: GetSnapshot(),
                    WasUpgrade: existing is not null,
                    RolledBack: existing is not null,
                    PreviousVersion: existing?.Version);
            }

            // Build candidate state & snapshot before atomic commit.
            // Security invariant: changing the package SHA-256 NEVER inherits execution authorization
            // from the previous code version; explicit re-enablement (or explicit EnableOnInstall) is required.
            bool isUpgrade = existing is not null;
            bool packageHashChanged = existing is null ||
                !string.Equals(existing.PackageSha256, validated.PackageSha256, StringComparison.OrdinalIgnoreCase);

            var now = DateTimeOffset.UtcNow;
            long nextEnableOrder = state.NextEnableOrder;
            bool nextEnabled = manifest.LanguagePack is not null
                ? !packageHashChanged && existing!.IsEnabled
                : packageHashChanged ? opts.EnableOnInstall : existing!.IsEnabled || opts.EnableOnInstall;
            long enableOrder = nextEnabled
                ? (existing is not null && existing.EnableOrder > 0 ? existing.EnableOrder : nextEnableOrder++)
                : 0;

            PersistedRollbackRecord? nextRollback = null;
            string? supersededRollbackRelDir = null;

            if (isUpgrade)
            {
                if (!string.Equals(existing!.RelativeInstallDirectory, targetRelDir, StringComparison.OrdinalIgnoreCase))
                {
                    nextRollback = new PersistedRollbackRecord(
                        existing.Version,
                        existing.PackageSha256,
                        existing.RelativeInstallDirectory,
                        existing.RelativeMainEntry,
                        existing.RelativeBrowserEntry,
                        existing.IsEnabled,
                        existing.InstalledAtUtc,
                        existing.Manifest);

                    if (existing.RollbackTarget is not null &&
                        !string.Equals(existing.RollbackTarget.RelativeInstallDirectory, targetRelDir, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(existing.RollbackTarget.RelativeInstallDirectory, existing.RelativeInstallDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        supersededRollbackRelDir = existing.RollbackTarget.RelativeInstallDirectory;
                    }
                }
                else
                {
                    nextRollback = existing.RollbackTarget;
                }
            }

            var newRecord = new PersistedExtensionRecord(
                ExtensionId: manifest.ExtensionId,
                Version: manifest.Version,
                PackageSha256: validated.PackageSha256,
                RelativeInstallDirectory: targetRelDir,
                RelativeMainEntry: validated.ResolvedRelativeMainEntry,
                RelativeBrowserEntry: validated.ResolvedRelativeBrowserEntry,
                IsEnabled: nextEnabled,
                EnableOrder: enableOrder,
                Generation: (existing?.Generation ?? 0) + 1,
                InstalledAtUtc: now,
                UpdatedAtUtc: now,
                Manifest: manifest,
                RollbackTarget: nextRollback);

            var nextExtensions = isUpgrade
                ? state.Extensions.Select(e => string.Equals(e.ExtensionId, manifest.ExtensionId, StringComparison.OrdinalIgnoreCase) ? newRecord : e).ToArray()
                : [.. state.Extensions, newRecord];

            var candidateState = state with
            {
                CatalogVersion = state.CatalogVersion + 1,
                NextEnableOrder = nextEnableOrder,
                Extensions = nextExtensions,
            };

            var candidateSnapshot = ExtensionAvailabilityEvaluator.BuildSnapshot(ProfileDirectory, candidateState, HostEnvironment);
            var candidateDescriptor = candidateSnapshot.FindExtension(manifest.ExtensionId)!;

            // Execute optional pre-commit verification hook; any error rolls back cleanly.
            if (opts.BeforeCommitAsync is not null)
            {
                try
                {
                    await opts.BeforeCommitAsync(candidateDescriptor, cancellation).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    if (createdNewPackageDir)
                        VsixPackageInspector.SafeDeleteDirectory(targetFullDir);
                    throw;
                }
                catch (Exception ex)
                {
                    if (createdNewPackageDir)
                        VsixPackageInspector.SafeDeleteDirectory(targetFullDir);

                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: VsixFailureCode.UpgradeCommitFailed,
                        FailureMessage: $"Pre-commit verification failed and changes were rolled back: {ex.Message}",
                        Extension: existing is null ? null : GetSnapshot().FindExtension(existing.ExtensionId),
                        Snapshot: GetSnapshot(),
                        WasUpgrade: isUpgrade,
                        RolledBack: true,
                        PreviousVersion: existing?.Version);
                }
            }

            // Atomic state persistence; any failure rolls back cleanly.
            try
            {
                await ProfileStateStore.SaveAtomicAsync(ProfileDirectory, candidateState, cancellation).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (createdNewPackageDir)
                    VsixPackageInspector.SafeDeleteDirectory(targetFullDir);

                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.UpgradeCommitFailed,
                    FailureMessage: $"Failed to persist profile state and changes were rolled back: {ex.Message}",
                    Extension: existing is null ? null : GetSnapshot().FindExtension(existing.ExtensionId),
                    Snapshot: GetSnapshot(),
                    WasUpgrade: isUpgrade,
                    RolledBack: true,
                    PreviousVersion: existing?.Version);
            }

            // Commit in memory.
            state = candidateState;
            PublishSnapshot(candidateSnapshot);
            notifySnapshot = candidateSnapshot;

            // Safe post-commit cleanup of any older superseded rollback directory.
            if (supersededRollbackRelDir is not null)
            {
                var oldRbFull = ProfileStateStore.ResolveContainedDirectory(ProfileDirectory, supersededRollbackRelDir);
                if (oldRbFull is not null)
                    VsixPackageInspector.SafeDeleteDirectory(oldRbFull);
            }

            result = new VsixOperationResult(
                Succeeded: true,
                FailureCode: VsixFailureCode.None,
                FailureMessage: null,
                Extension: candidateDescriptor,
                Snapshot: candidateSnapshot,
                WasUpgrade: isUpgrade,
                RolledBack: false,
                PreviousVersion: existing?.Version,
                Issues: candidateDescriptor.AvailabilityReasons);
        }
        finally
        {
            gate.Release();
        }

        if (notifySnapshot is not null)
            NotifyCatalogChanged(notifySnapshot);

        return result;
    }

    private bool CanEnablePackLocale(string locale, string exceptExtensionId) => !state.Extensions.Any(e =>
        e.IsEnabled && e.Manifest.LanguagePack is { } pack && string.Equals(locale, pack.Locale, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(e.ExtensionId, exceptExtensionId, StringComparison.OrdinalIgnoreCase));

    private bool HasCapacityForEnabledPack(string exceptExtensionId) => state.Extensions.Count(e =>
        e.IsEnabled && e.Manifest.LanguagePack is not null &&
        !string.Equals(e.ExtensionId, exceptExtensionId, StringComparison.OrdinalIgnoreCase)) < WorkbenchLanguagePackFormat.MaxEnabledPacks;

    private async Task<VsixOperationResult> SetEnabledCoreAsync(string extensionId, bool enabled, CancellationToken cancellation,
        string? expectedLanguagePackSha256 = null)
    {
        ExtensionCatalogSnapshot? notifySnapshot = null;
        VsixOperationResult result;

        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(cancellation).ConfigureAwait(false);
            var existing = FindRecord(extensionId);
            if (existing is null)
            {
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.ExtensionNotFound,
                    FailureMessage: $"Extension '{extensionId}' is not installed in this profile.",
                    Extension: null,
                    Snapshot: GetSnapshot());
            }

            if (expectedLanguagePackSha256 is not null && (existing.Manifest.LanguagePack is null ||
                !string.Equals(expectedLanguagePackSha256, existing.PackageSha256, StringComparison.OrdinalIgnoreCase)))
                return new VsixOperationResult(false, VsixFailureCode.VsixManifestMismatch,
                    "The language pack changed. Confirm the installed version again.", GetSnapshot().FindExtension(extensionId), GetSnapshot());

            if (enabled && existing.Manifest.LanguagePack is { } languagePack)
            {
                if (expectedLanguagePackSha256 is null)
                    return new VsixOperationResult(false, VsixFailureCode.InvalidLanguagePack,
                        "Enabling a language pack requires confirming its installed digest.",
                        GetSnapshot().FindExtension(extensionId), GetSnapshot());

                if (!CanEnablePackLocale(languagePack.Locale, existing.ExtensionId))
                    return new VsixOperationResult(false, VsixFailureCode.LanguagePackConflict,
                        $"A language pack for '{languagePack.Locale}' is already enabled. Disable that provider first.",
                        GetSnapshot().FindExtension(extensionId), GetSnapshot());

                if (!HasCapacityForEnabledPack(existing.ExtensionId) ||
                    existing.RelativeMainEntry is not null || existing.RelativeBrowserEntry is not null ||
                    !WorkbenchLanguagePackFormat.TryReadInstalledFile(ProfileDirectory,
                        new(existing.ExtensionId, existing.Version, existing.PackageSha256, existing.Manifest.EngineVscodeRange, languagePack), out _))
                    return new VsixOperationResult(false, VsixFailureCode.InvalidLanguagePack,
                        "The installed language pack is invalid, incompatible, or the enabled-pack limit has been reached.",
                        GetSnapshot().FindExtension(extensionId), GetSnapshot());
            }

            if (existing.IsEnabled == enabled)
            {
                var snap = GetSnapshot();
                var currentDesc = snap.FindExtension(existing.ExtensionId);
                return new VsixOperationResult(
                    Succeeded: true,
                    FailureCode: VsixFailureCode.None,
                    FailureMessage: null,
                    Extension: currentDesc,
                    Snapshot: snap,
                    Issues: currentDesc?.AvailabilityReasons);
            }

            long nextEnableOrder = state.NextEnableOrder;
            long enableOrder = enabled ? nextEnableOrder++ : 0;

            var updated = existing with
            {
                IsEnabled = enabled,
                EnableOrder = enableOrder,
                Generation = existing.Generation + 1,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };

            var nextExtensions = state.Extensions
                .Select(e => string.Equals(e.ExtensionId, existing.ExtensionId, StringComparison.OrdinalIgnoreCase) ? updated : e)
                .ToArray();

            var nextState = state with
            {
                CatalogVersion = state.CatalogVersion + 1,
                NextEnableOrder = nextEnableOrder,
                Extensions = nextExtensions,
            };

            await ProfileStateStore.SaveAtomicAsync(ProfileDirectory, nextState, cancellation).ConfigureAwait(false);

            state = nextState;
            var nextSnapshot = ExtensionAvailabilityEvaluator.BuildSnapshot(ProfileDirectory, state, HostEnvironment);
            PublishSnapshot(nextSnapshot);
            notifySnapshot = nextSnapshot;

            var descriptor = nextSnapshot.FindExtension(updated.ExtensionId);
            result = new VsixOperationResult(
                Succeeded: true,
                FailureCode: VsixFailureCode.None,
                FailureMessage: null,
                Extension: descriptor,
                Snapshot: nextSnapshot,
                Issues: descriptor?.AvailabilityReasons);
        }
        finally
        {
            gate.Release();
        }

        if (notifySnapshot is not null)
            NotifyCatalogChanged(notifySnapshot);

        return result;
    }

    private async Task EnsureLoadedLockedAsync(CancellationToken cancellation)
    {
        if (loaded)
            return;

        var load = await ProfileStateStore.LoadAndRecoverAsync(ProfileDirectory, cancellation).ConfigureAwait(false);
        if (!load.Succeeded)
            throw new VsixProfileStateException(load.FailureCode, load.FailureMessage ?? "Failed to load profile state.");

        state = load.State;
        loaded = true;
        PublishSnapshot(ExtensionAvailabilityEvaluator.BuildSnapshot(ProfileDirectory, state, HostEnvironment, load.RecoveryNotices));
    }

    private PersistedExtensionRecord? FindRecord(string? extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
            return null;
        var trimmed = extensionId.Trim();
        foreach (var ext in state.Extensions)
        {
            if (string.Equals(ext.ExtensionId, trimmed, StringComparison.OrdinalIgnoreCase))
                return ext;
        }
        return null;
    }

    private void PublishSnapshot(ExtensionCatalogSnapshot snapshot)
    {
        lock (snapshotLock)
            currentSnapshot = snapshot;
    }

    private void NotifyCatalogChanged(ExtensionCatalogSnapshot snapshot)
    {
        var handlers = CatalogChanged;
        if (handlers is null)
            return;

        foreach (var single in handlers.GetInvocationList())
        {
            try
            {
                ((Action<ExtensionCatalogSnapshot>)single).Invoke(snapshot);
            }
            catch
            {
                // Committed state changes must never be rolled back by subscriber exceptions.
            }
        }
    }

    private void CleanupExtensionPackageDirectories(PersistedExtensionRecord removed)
    {
        var installFull = ProfileStateStore.ResolveContainedDirectory(ProfileDirectory, removed.RelativeInstallDirectory);
        if (installFull is not null)
            VsixPackageInspector.SafeDeleteDirectory(installFull);

        if (removed.RollbackTarget is not null)
        {
            var rbFull = ProfileStateStore.ResolveContainedDirectory(ProfileDirectory, removed.RollbackTarget.RelativeInstallDirectory);
            if (rbFull is not null)
                VsixPackageInspector.SafeDeleteDirectory(rbFull);
        }

        if (installFull is not null)
        {
            var extParent = Path.GetDirectoryName(installFull);
            if (!string.IsNullOrEmpty(extParent) && Directory.Exists(extParent))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(extParent).Any())
                        Directory.Delete(extParent, recursive: false);
                }
                catch
                {
                    // Best effort cleanup.
                }
            }
        }
    }

    private static VsixFailureCode MapCompatibilityReasonToFailureCode(ExtensionAvailabilityReasonCode code) => code switch
    {
        ExtensionAvailabilityReasonCode.EngineRangeInvalid => VsixFailureCode.EngineRangeInvalid,
        ExtensionAvailabilityReasonCode.EngineIncompatible => VsixFailureCode.EngineIncompatible,
        ExtensionAvailabilityReasonCode.PlatformIncompatible => VsixFailureCode.PlatformIncompatible,
        ExtensionAvailabilityReasonCode.ProposedApiUnsupported => VsixFailureCode.ProposedApiUnsupported,
        _ => VsixFailureCode.InvalidPackageManifest,
    };
}
