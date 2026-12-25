using System.Text;
using System.Text.Json;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Languages;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwA.Code.Desktop.LanguageServices;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issue77And79RegressionTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-issue77-79-");

    // ---- Issue #77: Settings discovery, title disambiguation, and fine-grained Roslyn inlay hint mapping ----

    [Fact]
    public void EditorInlayHintsEnabled_IsRegisteredInBuiltInSchemaAndSettingsUi()
    {
        var schemaDef = BuiltInConfigurationDefinitions.All.FirstOrDefault(
            static d => string.Equals(d.Key, "editor.inlayHints.enabled", StringComparison.Ordinal));
        Assert.NotNull(schemaDef);
        Assert.Equal("on", schemaDef!.DefaultValue?.GetString());
        Assert.NotNull(schemaDef.EnumValues);
        var enumStrings = schemaDef.EnumValues!.Select(static e => e.GetString()).ToArray();
        Assert.Contains("on", enumStrings);
        Assert.Contains("off", enumStrings);
        Assert.Contains("offUnlessPressed", enumStrings);
        Assert.Contains("onUnlessPressed", enumStrings);
    }

    [Fact]
    public void FormatDynamicSettingTitle_PreservesSubNamespacesToPreventTitleCollisions()
    {
        var topLevel = Workbench.FormatDynamicSettingTitle("awacode.csharp.enableInlayHintsForParameters", "awacode.csharp");
        var nested = Workbench.FormatDynamicSettingTitle("awacode.csharp.inlayHints.enableInlayHintsForParameters", "awacode.csharp");
        var serverBackend = Workbench.FormatDynamicSettingTitle("awacode.csharp.server.backend", "awacode.csharp");
        var thirdParty = Workbench.FormatDynamicSettingTitle("python.analysis.typeCheckingMode", "ms-python.python");

        Assert.Equal("Enable Inlay Hints For Parameters", topLevel);
        Assert.Equal("Inlay Hints: Enable Inlay Hints For Parameters", nested);
        Assert.NotEqual(topLevel, nested);
        Assert.Equal("Server: Backend", serverBackend);
        Assert.Equal("Analysis: Type Checking Mode", thirdParty);
    }

    [Fact]
    public async Task RoslynHarmonizedInlayHints_HonorsFineGrainedAndLegacySettings()
    {
        var profileDir = Path.Combine(tempRoot.FullName, "prof-roslyn");
        Directory.CreateDirectory(profileDir);
        File.WriteAllText(
            Path.Combine(profileDir, "settings.json"),
            """
            {
              "awacode.csharp.inlayHints.enableInlayHintsForParameters": true,
              "awacode.csharp.inlayHints.enableInlayHintsForLiteralParameters": false,
              "awacode.csharp.inlayHints.enableInlayHintsForObjectCreationParameters": true,
              "awacode.csharp.inlayHints.enableInlayHintsForTypes": true,
              "awacode.csharp.inlayHints.enableInlayHintsForImplicitVariableTypes": true,
              "awacode.csharp.inlayHints.enableInlayHintsForLambdaParameterTypes": false
            }
            """,
            new UTF8Encoding(false));

        await using var cfg = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = EmptyWorkspaceConfigurationTarget.Instance,
            InitialWorkspaceEpoch = 1,
            IsWorkspaceTrusted = true,
            Diagnostics = NullDiagnosticSink.Instance,
        });
        var snap = await cfg.LoadAsync(startWatching: false);

        Assert.True(WorkspaceLanguageServiceManager.TryResolveHarmonizedRoslynSetting(
            snap, "csharp|inlay_hints.dotnet_enable_inlay_hints_for_parameters", null, out var paramsAll));
        Assert.True(paramsAll.GetBoolean());

        Assert.True(WorkspaceLanguageServiceManager.TryResolveHarmonizedRoslynSetting(
            snap, "csharp|inlay_hints.dotnet_enable_inlay_hints_for_literal_parameters", null, out var literalParams));
        Assert.False(literalParams.GetBoolean());

        Assert.True(WorkspaceLanguageServiceManager.TryResolveHarmonizedRoslynSetting(
            snap, "csharp|inlay_hints.dotnet_enable_inlay_hints_for_object_creation_parameters", null, out var objCreationParams));
        Assert.True(objCreationParams.GetBoolean());

        Assert.True(WorkspaceLanguageServiceManager.TryResolveHarmonizedRoslynSetting(
            snap, "csharp|inlay_hints.csharp_enable_inlay_hints_for_implicit_variable_types", null, out var varTypes));
        Assert.True(varTypes.GetBoolean());

        Assert.True(WorkspaceLanguageServiceManager.TryResolveHarmonizedRoslynSetting(
            snap, "csharp|inlay_hints.csharp_enable_inlay_hints_for_lambda_parameter_types", null, out var lambdaTypes));
        Assert.False(lambdaTypes.GetBoolean());

        // Master switch set to false overrides fine-grained true settings.
        File.WriteAllText(
            Path.Combine(profileDir, "settings.json"),
            """
            {
              "awacode.csharp.inlayHints.enableInlayHintsForTypes": false,
              "awacode.csharp.inlayHints.enableInlayHintsForImplicitVariableTypes": true,
              "awacode.csharp.enableInlayHintsForParameters": false
            }
            """,
            new UTF8Encoding(false));
        snap = await cfg.ReloadAsync();

        Assert.True(WorkspaceLanguageServiceManager.TryResolveHarmonizedRoslynSetting(
            snap, "csharp|inlay_hints.csharp_enable_inlay_hints_for_implicit_variable_types", null, out var varTypesDisabled));
        Assert.False(varTypesDisabled.GetBoolean());

        // Legacy top-level key still honored for backward compatibility.
        Assert.True(WorkspaceLanguageServiceManager.TryResolveHarmonizedRoslynSetting(
            snap, "csharp|inlay_hints.dotnet_enable_inlay_hints_for_parameters", null, out var legacyParamsDisabled));
        Assert.False(legacyParamsDisabled.GetBoolean());
    }

    // ---- Issue #79: Plugin languages, grammars, semanticTokenTypes, and Extension Host SemanticTokens ----

    [Fact]
    public void VsixPackageInspector_ParsesSasLanguagesGrammarsAndSemanticTokenTypes()
    {
        const string sasManifestJson = """
            {
              "publisher": "SAS",
              "name": "sas-lsp",
              "version": "1.22.0",
              "engines": { "vscode": "^1.89.0" },
              "contributes": {
                "languages": [
                  {
                    "id": "sas",
                    "aliases": ["SAS"],
                    "extensions": [".sas"],
                    "configuration": "./language-configuration.json"
                  },
                  { "id": "sas-log" }
                ],
                "grammars": [
                  {
                    "scopeName": "source.sassql",
                    "path": "./syntaxes/sassql.tmLanguage.json",
                    "injectTo": ["source.sas"]
                  },
                  {
                    "language": "sas",
                    "scopeName": "source.sas",
                    "path": "./syntaxes/sas.tmLanguage.json",
                    "embeddedLanguages": {
                      "source.python": "python",
                      "source.sql": "sql"
                    }
                  }
                ],
                "semanticTokenTypes": [
                  { "id": "numeric", "superType": "number" },
                  { "id": "date", "superType": "numeric" },
                  { "id": "sec-keyword", "superType": "function" },
                  { "id": "macro-keyword", "superType": "keyword" }
                ]
              }
            }
            """;

        bool ok = ExtensionLanguageManifestParser.TryParseFromPackageJsonBytes(
            Encoding.UTF8.GetBytes(sasManifestJson),
            "SAS.sas-lsp",
            out var parsed,
            out var error);

        Assert.True(ok, error);
        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.Languages.Count);
        Assert.Equal("sas", parsed.Languages[0].Id);
        Assert.Contains(".sas", parsed.Languages[0].Extensions);
        Assert.Equal("./language-configuration.json", parsed.Languages[0].ConfigurationPath);

        Assert.Equal(2, parsed.Grammars.Count);
        Assert.Equal("source.sassql", parsed.Grammars[0].ScopeName);
        Assert.Contains("source.sas", parsed.Grammars[0].InjectTo);
        Assert.Equal("sas", parsed.Grammars[1].LanguageId);
        Assert.Equal("python", parsed.Grammars[1].EmbeddedLanguages!["source.python"]);

        Assert.Equal(4, parsed.SemanticTokenTypes.Count);
        Assert.Equal("numeric", parsed.SemanticTokenTypes[1].SuperType);
    }

    [Fact]
    public void LanguageRegistry_AndExtensionSynchronizer_RegisterSasLanguageResolveFilesAndSuperTypes()
    {
        // Before registering SAS extension, `.sas` falls back to plaintext.
        Assert.Equal(LanguageRegistry.PlaintextId, LanguageRegistry.ResolveLanguageId("D:\\sas coding\\DM002_ADSL\\F1.sas"));

        var extDir = Path.Combine(tempRoot.FullName, "ext-sas", "extension");
        Directory.CreateDirectory(Path.Combine(extDir, "syntaxes"));
        File.WriteAllText(Path.Combine(extDir, "language-configuration.json"), """{"comments":{"blockComment":["/*","*/"]}}""");
        File.WriteAllText(Path.Combine(extDir, "syntaxes", "sas.tmLanguage.json"), """{"scopeName":"source.sas","patterns":[]}""");
        File.WriteAllText(Path.Combine(extDir, "syntaxes", "sassql.tmLanguage.json"), """{"scopeName":"source.sassql","patterns":[]}""");
        File.WriteAllText(Path.Combine(extDir, "package.json"), """
            {
              "publisher": "SAS",
              "name": "sas-lsp",
              "version": "1.22.0",
              "contributes": {
                "languages": [
                  { "id": "sas", "aliases": ["SAS"], "extensions": [".sas"], "configuration": "./language-configuration.json" }
                ],
                "grammars": [
                  { "scopeName": "source.sassql", "path": "./syntaxes/sassql.tmLanguage.json", "injectTo": ["source.sas"] },
                  { "language": "sas", "scopeName": "source.sas", "path": "./syntaxes/sas.tmLanguage.json" }
                ],
                "semanticTokenTypes": [
                  { "id": "numeric", "superType": "number" },
                  { "id": "date", "superType": "numeric" },
                  { "id": "sec-keyword", "superType": "function" },
                  { "id": "macro-comment", "superType": "comment" }
                ]
              }
            }
            """);

        var manifest = new ExtensionManifestInfo(
            ExtensionId: "sas.sas-lsp",
            Publisher: "SAS",
            Name: "sas-lsp",
            Version: "1.22.0",
            DisplayName: "SAS",
            Description: "Official SAS Language Extension",
            EngineVscodeRange: "^1.89.0",
            TargetPlatform: "universal",
            Main: null,
            Browser: null,
            EntryPointKind: ExtensionEntryPointKind.DeclarativeOnly,
            ActivationEvents: ["onLanguage:sas"],
            ExtensionKinds: ["workspace"],
            ExtensionDependencies: [],
            ExtensionPack: [],
            EnabledApiProposals: [],
            Commands: [],
            ContributedSections: ["grammars", "languages", "semanticTokenTypes"],
            HasVsixManifest: true);

        var descriptor = new InstalledExtensionDescriptor(
            ExtensionId: "sas.sas-lsp",
            Publisher: "SAS",
            Name: "sas-lsp",
            Version: "1.22.0",
            DisplayName: "SAS",
            PackageSha256: "deadbeef",
            InstallDirectory: Path.GetDirectoryName(extDir)!,
            EntryDirectory: extDir,
            ResolvedMainEntryPath: null,
            ResolvedBrowserEntryPath: null,
            EntryPointKind: ExtensionEntryPointKind.DeclarativeOnly,
            Manifest: manifest,
            Commands: [],
            IsEnabled: true,
            Generation: 1,
            Availability: ExtensionAvailabilityStatus.Available,
            AvailabilityReasons: [],
            RollbackTarget: null,
            InstalledAtUtc: DateTimeOffset.UtcNow,
            UpdatedAtUtc: DateTimeOffset.UtcNow);

        var catalog = new ExtensionCatalogSnapshot(
            ProfileDirectory: tempRoot.FullName,
            CatalogVersion: 1,
            HostEnvironment: new VsixHostEnvironment(),
            Extensions: [descriptor],
            AvailableExtensions: [descriptor],
            ActivatableNodeExtensions: [],
            AvailableCommands: [],
            RecoveryNotices: []);

        using var sync = new ExtensionLanguageAndGrammarSynchronizer(NullDiagnosticSink.Instance, "test");
        Assert.True(sync.Sync(catalog, static _ => true));

        // `.sas` is now recognized as `sas` with display name `SAS`, including legacy disk hydration!
        Assert.Equal("sas", LanguageRegistry.ResolveLanguageId("D:\\sas coding\\DM002_ADSL\\F1.sas"));
        Assert.Equal("SAS", LanguageRegistry.GetDisplayName("sas"));
        Assert.Contains(LanguageRegistry.All, static l => string.Equals(l.Id, "sas", StringComparison.Ordinal));

        // Active grammars catalog resolves both primary grammar and injectTo grammar inside extension directory.
        var grammars = sync.GetActiveGrammarsSnapshot();
        Assert.Equal(2, grammars.Count);
        var sasGrammar = Assert.Single(grammars, static g => g.ScopeName == "source.sas");
        Assert.Equal("sas", sasGrammar.LanguageId);
        Assert.NotNull(sasGrammar.LanguageConfigurationFilePath);

        // Transitive semanticTokenTypes superType resolution works (date -> numeric -> number).
        Assert.Equal("number", sync.ResolveSemanticTokenType("date"));
        Assert.Equal("function", sync.ResolveSemanticTokenType("sec-keyword"));
        Assert.Equal("comment", sync.ResolveSemanticTokenType("macro-comment"));
        Assert.Equal("keyword", sync.ResolveSemanticTokenType("keyword"));

        // Disposing synchronizer revokes dynamic language cleanly.
        sync.Dispose();
        Assert.Equal(LanguageRegistry.PlaintextId, LanguageRegistry.ResolveLanguageId("F1.sas"));
    }

    [Fact]
    public void ExtensionHostClient_ParsesDocumentSemanticTokensRegistrationAndData()
    {
        using var regDoc = JsonDocument.Parse("""
            {
              "handle": 42,
              "kind": "documentSemanticTokens",
              "selectors": [{ "language": "sas", "scheme": "file" }],
              "triggerCharacters": [],
              "displayName": null,
              "supportsResolve": false,
              "semanticTokensLegend": {
                "tokenTypes": ["sec-keyword", "proc-name", "macro-keyword"],
                "tokenModifiers": ["declaration"]
              }
            }
            """);

        var reg = ExtensionHostClient.ParseLanguageFeatureRegistration(regDoc.RootElement);
        Assert.NotNull(reg);
        Assert.Equal(ExtensionLanguageFeatureKind.DocumentSemanticTokens, reg!.Kind);
        Assert.NotNull(reg.SemanticTokensLegend);
        Assert.Equal(["sec-keyword", "proc-name", "macro-keyword"], reg.SemanticTokensLegend!.TokenTypes);
        Assert.Equal(["declaration"], reg.SemanticTokensLegend.TokenModifiers);

        using var tokDoc = JsonDocument.Parse("""{"resultId":"7","data":[0,0,4,0,0,0,5,7,1,0]}""");
        var (data, resultId) = ExtensionHostClient.ParseDocumentSemanticTokens(tokDoc.RootElement);
        Assert.Equal("7", resultId);
        Assert.Equal([0u, 0u, 4u, 0u, 0u, 0u, 5u, 7u, 1u, 0u], data);
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch { }
    }
}
