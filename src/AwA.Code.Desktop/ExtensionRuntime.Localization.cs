using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Desktop;

internal sealed partial class ExtensionRuntime
{
    // Every catalog generation creates new descriptor instances, so a per-instance cache would re-read each
    // extension's package.nls*.json and package.json on every install/enable/update. An installed package is
    // immutable per (directory, digest), and the display locale is fixed for the process, so key on that and
    // prune to the installed set. Descriptors without a digest keep the old per-instance behavior.
    private readonly ConcurrentDictionary<(string EntryDirectory, string PackageSha256), ExtensionManifestLocalization> packageLocalizations = new();
    private readonly ConditionalWeakTable<InstalledExtensionDescriptor, ExtensionManifestLocalization> manifestLocalizations = new();
    private readonly ConditionalWeakTable<ExtensionCatalogSnapshot, ExtensionCatalogSnapshot> displayCatalogs = new();

    internal ExtensionManifestLocalization GetManifestLocalization(InstalledExtensionDescriptor extension) =>
        string.IsNullOrEmpty(extension.PackageSha256)
            ? manifestLocalizations.GetValue(extension, ReadManifestLocalization)
            : packageLocalizations.GetOrAdd((extension.EntryDirectory, extension.PackageSha256),
                static (_, state) => state.Runtime.ReadManifestLocalization(state.Extension), (Runtime: this, Extension: extension));

    private ExtensionManifestLocalization ReadManifestLocalization(InstalledExtensionDescriptor extension) =>
        ExtensionManifestLocalization.Read(extension.EntryDirectory, owner.DisplayLocale.EffectiveLanguage);

    private void PrunePackageLocalizations(ExtensionCatalogSnapshot snapshot)
    {
        if (packageLocalizations.Count <= snapshot.Extensions.Count)
            return;
        var installed = new HashSet<(string, string)>();
        foreach (var ext in snapshot.Extensions)
            installed.Add((ext.EntryDirectory, ext.PackageSha256));
        foreach (var key in packageLocalizations.Keys)
            if (!installed.Contains(key))
                packageLocalizations.TryRemove(key, out _);
    }

    internal ExtensionCatalogSnapshot ProjectDisplayCatalog(ExtensionCatalogSnapshot snapshot) =>
        displayCatalogs.GetValue(snapshot, BuildDisplayCatalog);

    private ExtensionCatalogSnapshot BuildDisplayCatalog(ExtensionCatalogSnapshot snapshot)
    {
        PrunePackageLocalizations(snapshot);
        var localized = new Dictionary<string, InstalledExtensionDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in snapshot.Extensions)
        {
            var text = GetManifestLocalization(ext);
            if (!text.HasTranslations)
                continue;

            var commands = ext.Commands.Select(c => Translate(c, text)).ToArray();
            var submenus = ext.Submenus.Select(s => Translate(s, text)).ToArray();
            var manifest = ext.Manifest;
            var copy = ext with
            {
                DisplayName = text.Translate(ext.DisplayName),
                Commands = commands,
                Submenus = submenus,
                Manifest = manifest with
                {
                    DisplayName = text.Translate(manifest.DisplayName),
                    Description = text.Translate(manifest.Description),
                    Commands = manifest.Commands.Select(c => Translate(c, text)).ToArray(),
                    Submenus = manifest.Submenus.Select(s => Translate(s, text)).ToArray(),
                    ViewContainers = manifest.ViewContainers.Select(c => c with { Title = text.Translate(c.Title)! }).ToArray(),
                    Views = manifest.Views.Select(v => v with
                    {
                        Name = text.Translate(v.Name)!,
                        ContextualTitle = text.Translate(v.ContextualTitle),
                    }).ToArray(),
                    LanguageServers = manifest.LanguageServers.Select(s => s with { DisplayName = text.Translate(s.DisplayName) }).ToArray(),
                },
            };
            if (string.IsNullOrEmpty(copy.PackageSha256))
                manifestLocalizations.AddOrUpdate(copy, text);
            localized.Add(copy.ExtensionId, copy);
        }
        if (localized.Count == 0)
            return snapshot;

        return snapshot with
        {
            Extensions = snapshot.Extensions.Select(Display).ToArray(),
            AvailableExtensions = snapshot.AvailableExtensions.Select(Display).ToArray(),
            ActivatableNodeExtensions = snapshot.ActivatableNodeExtensions.Select(Display).ToArray(),
            AvailableCommands = snapshot.AvailableCommands.Select(c => localized.TryGetValue(c.ExtensionId, out var ext)
                ? Translate(c, GetManifestLocalization(ext)) : c).ToArray(),
            AvailableSubmenus = snapshot.AvailableSubmenus.Select(s => localized.TryGetValue(s.ExtensionId, out var ext)
                ? Translate(s, GetManifestLocalization(ext)) : s).ToArray(),
        };

        InstalledExtensionDescriptor Display(InstalledExtensionDescriptor original) =>
            localized.GetValueOrDefault(original.ExtensionId, original);
    }

    private static ExtensionCommandContribution Translate(ExtensionCommandContribution command, ExtensionManifestLocalization text) =>
        command with
        {
            Title = text.Translate(command.Title)!,
            Category = text.Translate(command.Category),
            ShortTitle = text.Translate(command.ShortTitle),
        };

    private static ExtensionSubmenuContribution Translate(ExtensionSubmenuContribution submenu, ExtensionManifestLocalization text) =>
        submenu with { Label = text.Translate(submenu.Label)! };
}
