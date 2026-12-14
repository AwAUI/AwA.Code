using System.Text;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Desktop.Configuration;

/// <summary>
/// Immutable change payload for <c>profile/keybindings.json</c> published by P1-A's single canonical watcher
/// for P1-B's <c>ApplyUserKeybindingsFileChange</c> adapter without duplicating <see cref="FileSystemWatcher"/> instances.
/// </summary>
public sealed record UserKeybindingsFileChange(
    string FilePath,
    string? RawJsoncContent,
    bool Exists,
    long Revision,
    string? ContentFingerprint,
    FileReloadReason Reason = FileReloadReason.ExplicitReload,
    string? AnonymousSourceId = null);

/// <summary>
/// Single canonical watcher for <c>profile/keybindings.json</c> built on S's <see cref="ReliableFileWatcher"/>.
/// Handles missing parent directories without creating them, atomic rename/replace, delete/recreate,
/// overflow recovery, debounce, content-fingerprint deduplication, and clean async disposal.
/// </summary>
internal sealed class ProfileKeybindingsWatcher : IAsyncDisposable
{
    private const int MaxKeybindingsBytes = 2 * 1024 * 1024;

    private readonly string filePath;
    private readonly WindowScope windowScope;
    private readonly IDiagnosticSink diagnostics;
    private readonly Action<UserKeybindingsFileChange> onChanged;
    private readonly ReliableFileWatcher watcher;
    private readonly Lock stateGate = new();

    private string? lastFingerprint;
    private bool hasEmittedInitial;
    private long lastDeliveredGeneration;
    private UserKeybindingsFileChange? latestChange;
    private bool disposed;

    public ProfileKeybindingsWatcher(
        string profileDirectory,
        WindowScope windowScope,
        IDiagnosticSink diagnostics,
        Action<UserKeybindingsFileChange> onChanged,
        TimeSpan? debounceWindow = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        this.windowScope = windowScope ?? throw new ArgumentNullException(nameof(windowScope));
        this.diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        this.onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

        filePath = Path.Combine(Path.GetFullPath(profileDirectory), "keybindings.json");
        watcher = new ReliableFileWatcher(
            filePath,
            HandleFileContentAsync,
            new ReliableFileWatcherOptions
            {
                DebounceDelay = debounceWindow ?? TimeSpan.FromMilliseconds(80),
                MaxFileBytes = MaxKeybindingsBytes,
                Diagnostics = diagnostics,
                DiagnosticCategory = DiagnosticCategories.Commands,
                ScopeId = windowScope.ScopeId,
                Epoch = windowScope.WindowEpoch,
            });
    }

    public string FilePath => filePath;

    public UserKeybindingsFileChange? LatestChange
    {
        get
        {
            lock (stateGate)
                return latestChange;
        }
    }

    public async Task<UserKeybindingsFileChange?> StartAsync(bool startWatching = true, CancellationToken cancellation = default)
    {
        if (Volatile.Read(ref disposed) || windowScope.IsDisposingOrDisposed)
            return null;

        if (startWatching)
            watcher.Start();
        await watcher.TriggerImmediateReloadAsync(FileReloadReason.InitialLoad, cancellation).ConfigureAwait(false);
        return LatestChange;
    }

    public async Task<UserKeybindingsFileChange?> ReloadNowAsync(CancellationToken cancellation = default)
    {
        if (Volatile.Read(ref disposed) || windowScope.IsDisposingOrDisposed)
            return null;

        await watcher.TriggerImmediateReloadAsync(FileReloadReason.ExplicitReload, cancellation).ConfigureAwait(false);
        return LatestChange;
    }

    private ValueTask HandleFileContentAsync(FileContentSnapshot raw, CancellationToken cancellation)
    {
        if (Volatile.Read(ref disposed) || windowScope.IsDisposingOrDisposed || cancellation.IsCancellationRequested)
            return ValueTask.CompletedTask;

        string? text = raw.Exists && raw.Utf8Bytes is not null
            ? DecodeUtf8(raw.Utf8Bytes)
            : null;

        UserKeybindingsFileChange change;
        bool shouldEmit;
        lock (stateGate)
        {
            if (disposed || windowScope.IsDisposingOrDisposed)
                return ValueTask.CompletedTask;

            // Enforce monotonic generation ordering so a slow older read can never overwrite a newer reload.
            if (raw.Generation < lastDeliveredGeneration)
                return ValueTask.CompletedTask;

            shouldEmit = !hasEmittedInitial
                || raw.Reason == FileReloadReason.ExplicitReload
                || !string.Equals(lastFingerprint, raw.ContentFingerprint, StringComparison.Ordinal);

            change = new UserKeybindingsFileChange(
                FilePath: filePath,
                RawJsoncContent: text,
                Exists: raw.Exists,
                Revision: raw.Generation,
                ContentFingerprint: raw.Exists ? raw.ContentFingerprint : null,
                Reason: raw.Reason,
                AnonymousSourceId: raw.AnonymousSourceId);

            hasEmittedInitial = true;
            lastDeliveredGeneration = raw.Generation;
            lastFingerprint = raw.ContentFingerprint;
            latestChange = change;
        }

        if (!shouldEmit)
            return ValueTask.CompletedTask;

        diagnostics.RecordEvent(
            DiagnosticCategories.Commands,
            raw.Exists ? "keybindings.file_loaded" : "keybindings.file_missing",
            DiagnosticSeverity.Debug,
            windowScope.ScopeId,
            windowScope.WindowEpoch,
            anonymousTargetId: raw.AnonymousSourceId);

        try
        {
            onChanged(change);
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(
                DiagnosticCategories.Commands,
                "keybindings.callback_failed",
                ex,
                windowScope.ScopeId,
                windowScope.WindowEpoch,
                anonymousTargetId: raw.AnonymousSourceId);
        }

        return ValueTask.CompletedTask;
    }

    private static string DecodeUtf8(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.UTF8.GetString(bytes);
    }

    public ValueTask DisposeAsync()
    {
        lock (stateGate)
        {
            if (disposed)
                return ValueTask.CompletedTask;
            disposed = true;
        }

        return watcher.DisposeAsync();
    }
}
