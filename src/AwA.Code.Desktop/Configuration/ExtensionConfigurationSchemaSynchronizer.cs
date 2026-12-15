using System.Text.Json;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Desktop.Configuration;

/// <summary>
/// Synchronizes enabled + trusted extensions' <c>contributes.configuration</c> and
/// <c>contributes.configurationDefaults</c> into <see cref="IConfigurationService"/> with
/// generation-safe registration and automatic revocation on disable/untrust/upgrade/uninstall.
/// </summary>
internal sealed class ExtensionConfigurationSchemaSynchronizer : IDisposable
{
    private const int MaxManifestBytes = 2 * 1024 * 1024;

    private sealed record ActiveRegistration(
        string ExtensionId,
        string PackageSha256,
        string EntryDirectory,
        long OwnerGeneration,
        IDisposable Handle);

    private readonly IConfigurationService configurationService;
    private readonly IDiagnosticSink diagnostics;
    private readonly string scopeId;
    private readonly Func<InstalledExtensionDescriptor, ExtensionManifestLocalization>? getLocalization;
    private readonly Lock gate = new();
    private readonly Dictionary<string, ActiveRegistration> activeByExtensionId = new(StringComparer.OrdinalIgnoreCase);
    private long nextGeneration;
    private bool disposed;

    public ExtensionConfigurationSchemaSynchronizer(
        IConfigurationService configurationService,
        IDiagnosticSink diagnostics,
        string scopeId,
        Func<InstalledExtensionDescriptor, ExtensionManifestLocalization>? getLocalization = null)
    {
        this.configurationService = configurationService ?? throw new ArgumentNullException(nameof(configurationService));
        this.diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        this.scopeId = scopeId;
        this.getLocalization = getLocalization;
    }

    public bool Sync(ExtensionCatalogSnapshot snapshot, Func<InstalledExtensionDescriptor, bool> isTrusted)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(isTrusted);

        var desired = new Dictionary<string, InstalledExtensionDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in snapshot.Extensions)
        {
            if (ext.IsEnabled && !ext.IsLanguagePack && isTrusted(ext))
                desired[ext.ExtensionId] = ext;
        }

        List<IDisposable> handlesToDispose = [];
        bool changed = false;

        lock (gate)
        {
            if (disposed)
                return false;

            // 1. Revoke removed, disabled, untrusted, or upgraded/changed extensions.
            foreach (var (extId, existing) in activeByExtensionId.ToArray())
            {
                if (!desired.TryGetValue(extId, out var target) ||
                    !string.Equals(existing.PackageSha256, target.PackageSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(existing.EntryDirectory, target.EntryDirectory, StringComparison.Ordinal))
                {
                    activeByExtensionId.Remove(extId);
                    handlesToDispose.Add(existing.Handle);
                    changed = true;
                }
            }
        }

        for (int i = 0; i < handlesToDispose.Count; i++)
        {
            try { handlesToDispose[i].Dispose(); } catch { }
        }

        // 2. Parse & register newly active extensions outside the lock.
        foreach (var (extId, ext) in desired)
        {
            lock (gate)
            {
                if (disposed)
                    return changed;
                if (activeByExtensionId.ContainsKey(extId))
                    continue;
            }

            var gen = Interlocked.Increment(ref nextGeneration);
            var parsed = TryParseExtensionManifest(ext, gen);
            if (parsed is null || (parsed.Definitions.Count == 0 && parsed.DefaultLanguageOverrides.Count == 0))
                continue;

            var handle = configurationService.RegisterDefinitions(
                ext.ExtensionId,
                gen,
                parsed.Definitions,
                parsed.DefaultLanguageOverrides);

            bool keep = false;
            lock (gate)
            {
                if (!disposed && !activeByExtensionId.ContainsKey(extId))
                {
                    activeByExtensionId[extId] = new ActiveRegistration(
                        ext.ExtensionId,
                        ext.PackageSha256,
                        ext.EntryDirectory,
                        gen,
                        handle);
                    keep = true;
                    changed = true;
                }
            }

            if (!keep)
            {
                try { handle.Dispose(); } catch { }
            }
        }

        return changed;
    }

    private ParsedExtensionConfiguration? TryParseExtensionManifest(InstalledExtensionDescriptor ext, long generation)
    {
        var manifestPath = Path.Combine(ext.EntryDirectory, "package.json");
        try
        {
            var info = new FileInfo(manifestPath);
            if (!info.Exists || info.Length > MaxManifestBytes)
                return null;

            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = 64,
            });

            var localization = getLocalization?.Invoke(ext);
            return ConfigurationSchemaParser.ParseExtensionManifest(ext.ExtensionId, doc.RootElement, generation,
                localization is { HasTranslations: true } ? localization.Translate : null);
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(
                DiagnosticCategories.ExtensionHost,
                "configuration.extension_schema_parse_failed",
                ex,
                scopeId,
                generation,
                anonymousTargetId: DiagnosticSanitizer.SanitizeToken(ext.ExtensionId));
            return null;
        }
    }

    public void Dispose()
    {
        List<IDisposable> handles;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            handles = [.. activeByExtensionId.Values.Select(static r => r.Handle)];
            activeByExtensionId.Clear();
        }

        for (int i = handles.Count - 1; i >= 0; i--)
        {
            try { handles[i].Dispose(); } catch { }
        }
    }
}
