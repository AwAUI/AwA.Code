using System.IO.Compression;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Localization;
using AwA.Code.Desktop.Localization;

namespace AwA.Code.Tests;

public sealed class WorkbenchLanguagePackTests : IDisposable
{
    internal const string ExtensionId = "community.japanese";
    private const string Json = """
        {
          "explorer.title": "エクスプローラー",
          "settings.title": "設定",
          "settings.results": "検索結果 ({0})",
          "outline.line": "第 {2} 行: {0} {1}",
          "settings.noResults": "引数の数が違う {0} {1}",
          "settings.restrictedHint": "安全な作業領域",
          "trust.startupTitle": "このフォルダーを信頼する必要があります",
          "explorer.deleteWarning": "元に戻せます",
          "locale.title": "管理できません",
          "languagePack.enable": "この翻訳を削除できません",
          "unknown.key": "不明なキー"
        }
        """;

    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("awacode-language-packs-");
    private string Profile => Path.Combine(root.FullName, "profile");
    private LocalVsixExtensionManager CreateManager() => new(new VsixProfileOptions { ProfileDirectory = Profile });

    [Fact]
    public async Task InstallEnableAndAutoMatchFallBackPerKeyAndKeepProtectedMessagesBuiltIn()
    {
        using var manager = CreateManager();
        var result = await manager.InstallAsync(WriteVsix(root.FullName), new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(result.Succeeded, result.FailureMessage);
        var ext = Assert.IsType<InstalledExtensionDescriptor>(result.Extension);
        Assert.True(ext.IsLanguagePack);
        Assert.False(ext.IsEnabled);
        Assert.Equal(ExtensionEntryPointKind.DeclarativeOnly, ext.Manifest.EntryPointKind);
        Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(Profile));
        Assert.Equal("en", WorkbenchLocalization.Create(Profile, null, ["ja-JP", "en-US"]).Locale.EffectiveLanguage);
        Assert.False((await manager.EnableAsync(ext.ExtensionId)).Succeeded);
        Assert.Equal(VsixFailureCode.VsixManifestMismatch, (await manager.EnableLanguagePackAsync(ext.ExtensionId, new string('0', 64))).FailureCode);

        var enabled = await manager.EnableLanguagePackAsync(ext.ExtensionId, ext.PackageSha256);
        Assert.True(enabled.Succeeded, enabled.FailureMessage);
        Assert.Empty(enabled.Snapshot.ActivatableNodeExtensions);
        Assert.Empty(enabled.Snapshot.AvailableCommands);
        var pack = Assert.Single(WorkbenchLanguagePackStore.ReadEnabled(Profile));
        Assert.Equal("ja", pack.Pack.Locale);

        int ignored = 0;
        var localizer = WorkbenchLocalization.Create(Profile, null, ["ja-JP", "en-US"], count => ignored = count);
        Assert.Equal(7, ignored);
        Assert.Equal(new UiLocaleSnapshot("auto", "ja-JP", "ja", UiLocaleSource.System, UiLocaleFallback.None), localizer.Locale);
        Assert.Equal("エクスプローラー", localizer.Get("explorer.title"));
        Assert.Equal("設定", localizer.Get("settings.title"));
        Assert.Equal("Timeline", localizer.Get("timeline.title"));
        Assert.Equal("検索結果 (3)", localizer.Format("settings.results", 3));
        Assert.Equal("第 8 行: func greet", localizer.Format("outline.line", "func", "greet", 8));
        foreach (string key in new[] { "settings.noResults", "settings.restrictedHint", "trust.startupTitle", "explorer.deleteWarning", "locale.title", "languagePack.enable" })
            Assert.Equal(localizer.GetEnglish(key), localizer.Get(key));

        Assert.Equal("资源管理器", WorkbenchLocalization.Create(Profile, "zh-CN", ["ja-JP"]).Get("explorer.title"));
        UiLocalePreferenceStore.Write(Profile, "ja-JP");
        Assert.Equal("ja", WorkbenchLocalization.Create(Profile, null, ["en-US"]).Locale.EffectiveLanguage);
        Assert.True((await manager.DisableAsync(ext.ExtensionId)).Succeeded);
        Assert.Equal("ja", localizer.Locale.EffectiveLanguage); // Startup snapshot does not change until relaunch.
        var disabled = WorkbenchLocalization.Create(Profile, null, ["ja-JP", "zh-CN"]);
        Assert.Equal("ja-JP", disabled.Locale.Selection);
        Assert.Equal("en", disabled.Locale.EffectiveLanguage);
        Assert.Equal(UiLocaleFallback.RequestedLanguageUnavailable, disabled.Locale.Fallback);
    }

    [Fact]
    public async Task PublisherConflictUpdateRollbackAndUninstallNeverSilentlySwitchProviders()
    {
        using var manager = CreateManager();
        var first = (await manager.InstallAsync(WriteVsix(root.FullName))).Extension!;
        var other = (await manager.InstallAsync(WriteVsix(root.FullName, publisher: "other"))).Extension!;
        Assert.True((await manager.EnableLanguagePackAsync(first.ExtensionId, first.PackageSha256)).Succeeded);
        Assert.Equal(VsixFailureCode.LanguagePackConflict, (await manager.EnableLanguagePackAsync(other.ExtensionId, other.PackageSha256)).FailureCode);

        var updated = await manager.UpgradeAsync(first.ExtensionId, WriteVsix(root.FullName, version: "2.0.0"),
            new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(updated.Succeeded, updated.FailureMessage);
        Assert.False(updated.Extension!.IsEnabled);
        Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(Profile));
        Assert.True((await manager.RollbackAsync(first.ExtensionId)).Extension!.IsEnabled);
        Assert.Equal(first.ExtensionId, Assert.Single(WorkbenchLanguagePackStore.ReadEnabled(Profile)).ExtensionId);

        Assert.True((await manager.UpgradeAsync(first.ExtensionId, WriteVsix(root.FullName, version: "2.0.0"))).Succeeded);
        Assert.True((await manager.EnableLanguagePackAsync(other.ExtensionId, other.PackageSha256)).Succeeded);
        Assert.False((await manager.RollbackAsync(first.ExtensionId)).Extension!.IsEnabled);
        Assert.Equal(other.ExtensionId, Assert.Single(WorkbenchLanguagePackStore.ReadEnabled(Profile)).ExtensionId);
        Assert.True((await manager.UninstallAsync(other.ExtensionId)).Succeeded);
        Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(Profile));
    }

    [Fact]
    public async Task UpgradeCannotCrossBetweenRegularExtensionsAndPacks()
    {
        using var manager = CreateManager();
        var ext = (await manager.InstallAsync(WriteVsix(root.FullName))).Extension!;
        Assert.True((await manager.EnableLanguagePackAsync(ext.ExtensionId, ext.PackageSha256)).Succeeded);
        string next = WriteVsix(root.FullName, manifestOverride: """
            {"publisher":"community","name":"japanese","version":"2.0.0","engines":{"vscode":"^1.100.0"}}
            """);
        var result = await manager.UpgradeAsync(ext.ExtensionId, next);
        Assert.Equal(VsixFailureCode.InvalidLanguagePack, result.FailureCode);
        Assert.Equal(ext.PackageSha256, manager.GetSnapshot().FindExtension(ext.ExtensionId)!.PackageSha256);
        Assert.Equal(ext.ExtensionId, Assert.Single(WorkbenchLanguagePackStore.ReadEnabled(Profile)).ExtensionId);
        Assert.Single(Directory.GetDirectories(Path.Combine(Profile, "packages", ext.ExtensionId)));
    }

    [Fact]
    public async Task ExactLocaleFallsBackToTheEnabledParentCatalogBeforeEnglish()
    {
        using var manager = CreateManager();
        var parent = (await manager.InstallAsync(WriteVsix(root.FullName))).Extension!;
        var regional = (await manager.InstallAsync(WriteVsix(root.FullName, publisher: "regional", locale: "ja-JP",
            translations: """{"explorer.title":"エクスプローラー (日本)"}"""))).Extension!;
        Assert.True((await manager.EnableLanguagePackAsync(parent.ExtensionId, parent.PackageSha256)).Succeeded);
        Assert.True((await manager.EnableLanguagePackAsync(regional.ExtensionId, regional.PackageSha256)).Succeeded);
        var localizer = WorkbenchLocalization.Create(Profile, null, ["ja-JP"]);
        Assert.Equal("ja-JP", localizer.Locale.EffectiveLanguage);
        Assert.Equal("エクスプローラー (日本)", localizer.Get("explorer.title"));
        Assert.Equal("設定", localizer.Get("settings.title"));
        Assert.Equal("Timeline", localizer.Get("timeline.title"));
    }

    [Fact]
    public async Task CorruptOrLinkedCatalogAndBrokenStateIndexFallBackWithoutRecoveringAtStartup()
    {
        using var manager = CreateManager();
        var ext = (await manager.InstallAsync(WriteVsix(root.FullName))).Extension!;
        Assert.True((await manager.EnableLanguagePackAsync(ext.ExtensionId, ext.PackageSha256)).Succeeded);
        string path = Path.Combine(ext.EntryDirectory, "translations", "ja.json");
        var original = await File.ReadAllBytesAsync(path);
        await File.WriteAllTextAsync(path, """{"explorer.title":"Override"}""");
        Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(Profile));
        Assert.Equal("zh-CN", WorkbenchLocalization.Create(Profile, null, ["ja-JP", "zh-CN"]).Locale.EffectiveLanguage);
        if (!OperatingSystem.IsWindows())
        {
            var copy = Path.Combine(root.FullName, "catalog.json");
            await File.WriteAllBytesAsync(copy, original);
            File.Delete(path);
            File.CreateSymbolicLink(path, copy);
            Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(Profile));
            File.Delete(path);
        }
        await File.WriteAllBytesAsync(path, original);
        Assert.Single(WorkbenchLanguagePackStore.ReadEnabled(Profile));
        string statePath = Path.Combine(Profile, "state.json");
        const string broken = """{"schemaVersion":2,"workbenchLanguagePacks":[""";
        await File.WriteAllTextAsync(statePath, broken);
        Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(Profile));
        Assert.Equal(broken, await File.ReadAllTextAsync(statePath));
    }

    [Fact]
    public async Task AValidCatalogWithOnlyProtectedKeysDoesNotBecomeASelectableLanguage()
    {
        using var manager = CreateManager();
        var ext = (await manager.InstallAsync(WriteVsix(root.FullName, translations: """{"settings.restricted":"not restricted"}"""))).Extension!;
        Assert.True((await manager.EnableLanguagePackAsync(ext.ExtensionId, ext.PackageSha256)).Succeeded);
        Assert.DoesNotContain(WorkbenchLocalization.LoadCatalog(Profile).Languages, language => language.Tag == "ja");
        Assert.Equal("en", WorkbenchLocalization.Create(Profile, null, ["ja-JP"]).Locale.EffectiveLanguage);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("en-US")]
    [InlineData("zh")]
    [InlineData("zh-CN")]
    [InlineData("zh-Hans-SG")]
    [InlineData("ar")]
    public async Task ReservedAndUnsupportedLocalesCannotInstall(string tag)
    {
        using var manager = CreateManager();
        var result = await manager.InstallAsync(WriteVsix(root.FullName, locale: tag));
        Assert.Equal(VsixFailureCode.InvalidLanguagePack, result.FailureCode);
    }

    [Theory]
    [InlineData("\"main\":\"./entry.cjs\",", "", false)]
    [InlineData("\"browser\":null,", "", false)]
    [InlineData("\"extensionDependencies\":[],", "", false)]
    [InlineData("\"activationEvents\":[],", "", false)]
    [InlineData("", "\"commands\":[],", false)]
    [InlineData("", "", true)]
    [InlineData("\"contributes\":{},", "", false)]
    public async Task MixedCodeAndDataPackagesAreRejected(string additionalFields, string additionalContributions, bool executableFile)
    {
        using var manager = CreateManager();
        var result = await manager.InstallAsync(WriteVsix(root.FullName, additionalFields: additionalFields,
            additionalContributions: additionalContributions, executableFile: executableFile));
        Assert.Equal(VsixFailureCode.InvalidLanguagePack, result.FailureCode);
        Assert.Empty(manager.GetSnapshot().Extensions);
    }

    [Theory]
    [InlineData("../outside.json", 1, "{}")]
    [InlineData("https://example.org/ja.json", 1, "{}")]
    [InlineData("translations/ja.json", 0, "{\"explorer.title\":\"Explorer\"}")]
    [InlineData("translations/ja.json", 1, "{\"x\":\"<b>bad</b>\"}")]
    [InlineData("translations/ja.json", 1, "{\"x\":\"\\u202e malicious format\"}")]
    [InlineData("translations/ja.json", 1, "{\"x\":\"\\uD800\"}")]
    [InlineData("translations/ja.json", 1, "{\"x\":{\"value\":\"not flat\"}}")]
    [InlineData("translations/ja.json", 1, "{\"x\":\"first\",\"x\":\"second\"}")]
    public async Task InvalidPathsVersionsAndCatalogsFailInspection(string path, int apiVersion, string translations)
    {
        using var manager = CreateManager();
        var result = await manager.InstallAsync(WriteVsix(root.FullName, path: path, apiVersion: apiVersion, translations: translations));
        Assert.Equal(VsixFailureCode.InvalidLanguagePack, result.FailureCode);
    }

    [Fact]
    public async Task IncompatiblePackCannotBeEnabledEvenIfInstalled()
    {
        using var manager = CreateManager();
        var result = await manager.InstallAsync(WriteVsix(root.FullName, engine: "^99.0.0"), new VsixInstallOptions { AllowIncompatible = true });
        Assert.True(result.Succeeded, result.FailureMessage);
        var ext = Assert.IsType<InstalledExtensionDescriptor>(result.Extension);
        Assert.Equal(VsixFailureCode.InvalidLanguagePack, (await manager.EnableLanguagePackAsync(ext.ExtensionId, ext.PackageSha256)).FailureCode);
        Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(Profile));
    }

    internal static string WriteVsix(string directory, string publisher = "community", string version = "1.0.0", string locale = "ja",
        string path = "./translations/ja.json", int apiVersion = 1, string translations = Json, string additionalFields = "",
        string additionalContributions = "", bool executableFile = false, string engine = "^1.100.0", string? manifestOverride = null)
    {
        string vsix = Path.Combine(directory, $"{Guid.NewGuid():N}.vsix");
        using var zip = ZipFile.Open(vsix, ZipArchiveMode.Create);
        Add("extension/package.json", manifestOverride ?? $$"""
            {
              "publisher": "{{publisher}}", "name": "japanese", "version": "{{version}}", "engines": { "vscode": "{{engine}}" },
              {{additionalFields}}
              "contributes": {
                {{additionalContributions}}
                "awacode.languagePacks": [{ "locale": "{{locale}}", "languageName": "Japanese", "localizedLanguageName": "日本語",
                  "catalogApiVersion": {{apiVersion}}, "path": "{{path}}" }]
              }
            }
            """);
        if (manifestOverride is null)
            Add("extension/translations/ja.json", translations);
        if (executableFile)
            Add("extension/entry.cjs", "exports.activate = () => {};");
        return vsix;

        void Add(string name, string content)
        {
            using var stream = zip.CreateEntry(name).Open();
            using var writer = new StreamWriter(stream);
            writer.Write(content);
        }
    }

    public void Dispose() => root.Delete(true);
}
