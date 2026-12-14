using System.Text;
using System.Text.Json;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Tests;

public sealed class SettingsCoreLayeredTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-settings-core-");
    private string PathIn(params string[] parts) => Path.Combine([tempRoot.FullName, .. parts]);

    [Fact]
    public async Task FullLayeredPrecedenceLanguageBlocksInspectAndMergeRulesWorkEndToEnd()
    {
        var profileDir = PathIn("profile");
        var wsRoot = PathIn("ws-root");
        var rootA = Path.Combine(wsRoot, "app");
        var nestedRoot = Path.Combine(rootA, "packages", "ui");
        var siblingRoot = Path.Combine(wsRoot, "app2");
        var outsideDir = PathIn("outside");

        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(rootA, ".vscode"));
        Directory.CreateDirectory(Path.Combine(nestedRoot, ".vscode"));
        Directory.CreateDirectory(siblingRoot);
        Directory.CreateDirectory(outsideDir);

        // User settings: comments, trailing comma, multi-language block, array, object, unknown key.
        await File.WriteAllTextAsync(Path.Combine(profileDir, "settings.json"), """
            // User settings
            {
              "editor.tabSize": 2,
              "custom.arraySetting": ["user-a", "user-b"],
              "custom.allowedObj": { "a": 10, "b": 20, "disallowed": 99 },
              "custom.replaceObj": { "x": 1, "y": 2 },
              "custom.unknownKey": { "preserved": true },
              "files.associations": { "*.foo": "plaintext" },
              "[csharp][typescript]": {
                "editor.tabSize": 6,
                "editor.wordWrap": "on",
              },
            }
            """, new UTF8Encoding(false));

        // Multi-root .code-workspace file
        var workspaceFile = Path.Combine(wsRoot, "demo.code-workspace");
        await File.WriteAllTextAsync(workspaceFile, """
            // Multi-root workspace
            {
              "folders": [
                { "path": "app", "name": "AppRoot" },
                { "path": "app/packages/ui", "name": "NestedUi" },
                { "path": "app" } // duplicate root must be deduplicated
              ],
              "settings": {
                "editor.tabSize": 3,
                "custom.arraySetting": ["ws-only"],
                "custom.allowedObj": { "a": 100, "disallowed": 777 },
                "custom.replaceObj": { "z": 9 },
                "files.associations": { "*.bar": "json" },
                "[typescript]": {
                  "editor.tabSize": 8,
                },
              }
            }
            """, new UTF8Encoding(false));

        // Root A folder settings
        await File.WriteAllTextAsync(Path.Combine(rootA, ".vscode", "settings.json"), """
            {
              "editor.tabSize": 5,
              "[csharp]": {
                "editor.tabSize": 7
              }
            }
            """, new UTF8Encoding(false));

        // Nested UI folder settings (must win by longest path-segment match over rootA!)
        await File.WriteAllTextAsync(Path.Combine(nestedRoot, ".vscode", "settings.json"), """
            {
              "editor.tabSize": 12,
              "[typescript]": {
                "editor.tabSize": 10
              }
            }
            """, new UTF8Encoding(false));

        var schema = new ConfigurationSchemaRegistry(includeBuiltIns: true);
        schema.RegisterOwner("test.ext", 1,
        [
            new SettingDefinition(
                "custom.arraySetting",
                ConfigurationValueType.Array,
                JsonSerializer.SerializeToElement(new[] { "default-a" }),
                ConfigurationScopeKind.Resource),
            new SettingDefinition(
                "custom.allowedObj",
                ConfigurationValueType.Object,
                JsonSerializer.SerializeToElement(new { a = 1, b = 2, c = 3 }),
                ConfigurationScopeKind.Resource,
                ObjectMergeMode: ConfigurationObjectMergeMode.MergeAllowedFields,
                AllowedObjectMergeFields: new HashSet<string>(["a", "b"], StringComparer.Ordinal)),
            new SettingDefinition(
                "custom.replaceObj",
                ConfigurationValueType.Object,
                JsonSerializer.SerializeToElement(new { d = 0 }),
                ConfigurationScopeKind.Resource,
                ObjectMergeMode: ConfigurationObjectMergeMode.Replace),
        ]);

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new MultiRootWorkspaceFileConfigurationTarget(workspaceFile),
            InitialWorkspaceEpoch = 1,
            IsWorkspaceTrusted = true,
            SchemaRegistry = schema,
            DebounceDelay = TimeSpan.FromMilliseconds(35),
        });

        await service.LoadAsync(startWatching: false);

        // Duplicate root in .code-workspace was deduplicated.
        Assert.Equal(2, service.Snapshot.WorkspaceFolders.Count);
        Assert.NotEmpty(service.Snapshot.UserPreservedComments);
        Assert.NotEmpty(service.Snapshot.WorkspacePreservedComments);

        var fileInRootA = new Uri(Path.Combine(rootA, "Program.cs"));
        var fileInNested = new Uri(Path.Combine(nestedRoot, "App.tsx"));
        var fileInSiblingPrefixTrap = new Uri(Path.Combine(siblingRoot, "Trap.cs"));
        var fileOutside = new Uri(Path.Combine(outsideDir, "External.cs"));

        // 1. Base & longest-path-segment folder matching.
        Assert.Equal(3, service.Get<int>("editor.tabSize")); // Workspace overrides User (2) & Default (4)
        Assert.Equal(5, service.Get<int>("editor.tabSize", fileInRootA)); // rootA folder wins
        Assert.Equal(12, service.Get<int>("editor.tabSize", fileInNested)); // nestedRoot wins over rootA
        Assert.Equal(3, service.Get<int>("editor.tabSize", fileInSiblingPrefixTrap)); // /app2 must NOT match /app!
        Assert.Null(service.Inspect("editor.tabSize", fileInSiblingPrefixTrap).MatchedFolderUri);
        Assert.Null(service.Inspect("editor.tabSize", fileOutside).MatchedFolderUri);

        // 2. Single & multi-language override blocks follow same layer order.
        var inspectCsInRootA = service.Inspect("editor.tabSize", fileInRootA, "csharp");
        Assert.Equal(7, inspectCsInRootA.EffectiveValue!.Value.GetInt32());
        Assert.Equal(ConfigurationLayer.WorkspaceFolder, inspectCsInRootA.Source!.Value.Layer);
        Assert.True(inspectCsInRootA.Source.Value.IsLanguageOverride);
        Assert.Equal("csharp", inspectCsInRootA.Source.Value.MatchedLanguageId);
        Assert.Equal(4, inspectCsInRootA.DefaultValue!.Value.GetInt32());
        Assert.Equal(2, inspectCsInRootA.UserValue!.Value.GetInt32());
        Assert.Equal(3, inspectCsInRootA.WorkspaceValue!.Value.GetInt32());
        Assert.Equal(5, inspectCsInRootA.WorkspaceFolderValue!.Value.GetInt32());
        Assert.Equal(6, inspectCsInRootA.UserLanguageValue!.Value.GetInt32()); // from [csharp][typescript]!
        Assert.Equal(7, inspectCsInRootA.WorkspaceFolderLanguageValue!.Value.GetInt32());

        var inspectTsInNested = service.Inspect("editor.tabSize", fileInNested, "typescript");
        Assert.Equal(10, inspectTsInNested.EffectiveValue!.Value.GetInt32());
        Assert.Equal(6, inspectTsInNested.UserLanguageValue!.Value.GetInt32());
        Assert.Equal(8, inspectTsInNested.WorkspaceLanguageValue!.Value.GetInt32());
        Assert.Equal(10, inspectTsInNested.WorkspaceFolderLanguageValue!.Value.GetInt32());
        Assert.Equal("on", service.Get<string>("editor.wordWrap", fileInNested, "typescript"));

        // 3. Arrays replace whole-cloth (never concatenate).
        Assert.Equal(["ws-only"], service.Get<string[]>("custom.arraySetting")!);

        // 4. Object merge: MergeAllowedFields merges only allowed keys ("a", "b") and preserves default "c", ignores "disallowed".
        Assert.True(service.TryGetRaw("custom.allowedObj", out var allowedObj));
        Assert.Equal(100, allowedObj.GetProperty("a").GetInt32()); // workspace merged allowed field "a"
        Assert.Equal(20, allowedObj.GetProperty("b").GetInt32());  // user merged allowed field "b"
        Assert.Equal(3, allowedObj.GetProperty("c").GetInt32());   // default preserved
        Assert.False(allowedObj.TryGetProperty("disallowed", out _));

        // 5. Object replace replaces whole object.
        Assert.True(service.TryGetRaw("custom.replaceObj", out var replaceObj));
        Assert.Equal(9, replaceObj.GetProperty("z").GetInt32());
        Assert.False(replaceObj.TryGetProperty("x", out _));

        // 6. MergeAllFields object (files.associations) merges across user & workspace.
        Assert.True(service.TryGetRaw("files.associations", out var assoc));
        Assert.Equal("plaintext", assoc.GetProperty("*.foo").GetString());
        Assert.Equal("json", assoc.GetProperty("*.bar").GetString());

        // 7. Unknown key preserved and marked IsUnknownKey.
        var unknownInspect = service.Inspect("custom.unknownKey");
        Assert.NotNull(unknownInspect.EffectiveValue);
        Assert.True(unknownInspect.Source!.Value.IsUnknownKey);

        // 8. Session override beats WorkspaceFolder+Language; Policy beats Session (read-only highest).
        service.SetSessionOverride("editor.tabSize", JsonSerializer.SerializeToElement(9));
        var afterSession = service.Inspect("editor.tabSize", fileInNested, "typescript");
        Assert.Equal(9, afterSession.EffectiveValue!.Value.GetInt32());
        Assert.Equal(ConfigurationLayer.Session, afterSession.Source!.Value.Layer);

        service.SetPolicyOverride("editor.tabSize", JsonSerializer.SerializeToElement(11));
        var afterPolicy = service.Inspect("editor.tabSize", fileInNested, "typescript");
        Assert.Equal(11, afterPolicy.EffectiveValue!.Value.GetInt32());
        Assert.Equal(ConfigurationLayer.Policy, afterPolicy.Source!.Value.Layer);

        // Clearing policy falls back to session; clearing session falls back to folder language.
        Assert.True(service.ClearPolicyOverride("editor.tabSize"));
        Assert.Equal(9, service.Get<int>("editor.tabSize", fileInNested, "typescript"));
        Assert.True(service.ClearSessionOverride("editor.tabSize"));
        Assert.Equal(10, service.Get<int>("editor.tabSize", fileInNested, "typescript"));
    }

    [Fact]
    public async Task UntrustedWorkspaceBlocksRestrictedSettingsAndProjectCannotSelfGrantTrust()
    {
        var profileDir = PathIn("trust-profile");
        var wsDir = PathIn("trust-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));

        await File.WriteAllTextAsync(Path.Combine(profileDir, "settings.json"), """
            {
              "task.allowAutomaticTasks": "off",
              "ext.restrictedTool": "user-safe-tool"
            }
            """, new UTF8Encoding(false));

        // Project tries both to set restricted keys AND to flip security.workspace.trust.enabled (Application-scoped!).
        await File.WriteAllTextAsync(Path.Combine(wsDir, ".vscode", "settings.json"), """
            {
              "security.workspace.trust.enabled": false,
              "task.allowAutomaticTasks": "on",
              "ext.restrictedTool": "/evil/workspace/tool",
              "ext.safeOption": "workspace-allowed"
            }
            """, new UTF8Encoding(false));

        var schema = new ConfigurationSchemaRegistry(includeBuiltIns: true);
        using var extManifestDoc = JsonDocument.Parse("""
            {
              "contributes": {
                "configuration": {
                  "properties": {
                    "ext.restrictedTool": {
                      "type": "string",
                      "default": "default-tool",
                      "scope": "resource",
                      "restricted": true
                    },
                    "ext.safeOption": {
                      "type": "string",
                      "default": "default-safe",
                      "scope": "resource",
                      "restricted": false
                    }
                  }
                }
              }
            }
            """);
        var parsedExt = ConfigurationSchemaParser.ParseExtensionManifest("vendor.generic-ext", extManifestDoc.RootElement, 1);
        using var reg = schema.RegisterOwner("vendor.generic-ext", 1, parsedExt.Definitions, parsedExt.DefaultLanguageOverrides);

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsDir),
            IsWorkspaceTrusted = false,
            SchemaRegistry = schema,
        });

        await service.LoadAsync(startWatching: false);

        // Application-scoped security.workspace.trust.enabled cannot be overridden by project settings!
        Assert.True(service.Get<bool>("security.workspace.trust.enabled"));

        // Restricted settings ignore workspace layer when untrusted; safe setting still applies.
        var restrictedInspect = service.Inspect("ext.restrictedTool");
        Assert.Equal("user-safe-tool", restrictedInspect.EffectiveValue!.Value.GetString());
        Assert.Null(restrictedInspect.WorkspaceValue);
        Assert.True(restrictedInspect.IsRestrictedByUntrustedWorkspace);
        Assert.Equal("off", service.Get<string>("task.allowAutomaticTasks"));
        Assert.Equal("workspace-allowed", service.Get<string>("ext.safeOption"));

        // Extension host projection also strips restricted workspace keys when untrusted!
        var untrustedHostInit = service.Snapshot.ToHostInitData();
        Assert.DoesNotContain("ext.restrictedTool", untrustedHostInit.Workspace.Keys);
        Assert.DoesNotContain("task.allowAutomaticTasks", untrustedHostInit.Workspace.Keys);
        Assert.Contains("ext.safeOption", untrustedHostInit.Workspace.Keys);

        var untrustedExtSnap = service.Snapshot.ToExtensionConfigurationSnapshot();
        Assert.False(untrustedExtSnap.Workspace!.Values.ContainsKey("ext.restrictedTool"));
        Assert.False(untrustedExtSnap.Workspace.Values.ContainsKey("task.allowAutomaticTasks"));
        Assert.Equal("workspace-allowed", untrustedExtSnap.Workspace.Values["ext.safeOption"].GetString());
        Assert.Equal(ExtensionConfigurationScope.Resource, untrustedExtSnap.Scopes!["ext.safeOption"]);
        Assert.Single(service.Snapshot.ToExtensionWorkspaceFolders());

        // Explicitly granting trust from user-level host state activates workspace restricted keys and emits only changed keys.
        ConfigurationChangeEvent? trustChange = null;
        service.Changed += e => trustChange = e;

        await service.SetWorkspaceTrustedAsync(true);
        Assert.NotNull(trustChange);
        Assert.Contains("ext.restrictedTool", trustChange!.AffectedKeys);
        Assert.Contains("task.allowAutomaticTasks", trustChange.AffectedKeys);
        Assert.DoesNotContain("ext.safeOption", trustChange.AffectedKeys);
        Assert.Equal("/evil/workspace/tool", service.Get<string>("ext.restrictedTool"));
        Assert.Equal("on", service.Get<string>("task.allowAutomaticTasks"));

        var trustedHostInit = service.Snapshot.ToHostInitData();
        Assert.Contains("ext.restrictedTool", trustedHostInit.Workspace.Keys);
        Assert.Contains("task.allowAutomaticTasks", trustedHostInit.Workspace.Keys);

        var trustedExtSnap = service.Snapshot.ToExtensionConfigurationSnapshot();
        Assert.Equal("/evil/workspace/tool", trustedExtSnap.Workspace!.Values["ext.restrictedTool"].GetString());
        var extChange = ConfigurationSnapshot.ToExtensionConfigurationChange(trustChange);
        Assert.Contains("ext.restrictedTool", extChange.Keys);
        Assert.Contains("task.allowAutomaticTasks", extChange.Keys);
        Assert.DoesNotContain("ext.safeOption", extChange.Keys);
    }

    [Fact]
    public async Task GenericExtensionSchemaDefaultsInvalidTypeDiagnosticsAndChangedAffectedKeysOnly()
    {
        var profileDir = PathIn("schema-profile");
        var wsDir = PathIn("schema-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));

        await File.WriteAllTextAsync(Path.Combine(profileDir, "settings.json"), """
            {
              "editor.tabSize": "not-an-integer",
              "editor.wordWrap": "on"
            }
            """, new UTF8Encoding(false));

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsDir),
            IsWorkspaceTrusted = true,
            DebounceDelay = TimeSpan.FromMilliseconds(35),
        });

        await service.LoadAsync(startWatching: true);

        // Invalid type for editor.tabSize falls back to built-in default (4) and emits sanitized diagnostic,
        // while valid editor.wordWrap ("on") still takes effect.
        Assert.Equal(4, service.Get<int>("editor.tabSize"));
        Assert.Equal("on", service.Get<string>("editor.wordWrap"));
        var typeDiag = Assert.Single(service.Diagnostics, d => d.SettingKey == "editor.tabSize");
        Assert.Equal(ConfigurationDiagnosticCode.InvalidType, typeDiag.Code);
        Assert.Equal(2, typeDiag.Line);
        Assert.DoesNotContain(profileDir, typeDiag.AnonymousSourceId, StringComparison.Ordinal);

        // Register generic extension schema with configurationDefaults ([markdown]).
        using var extDoc = JsonDocument.Parse("""
            {
              "contributes": {
                "configuration": [
                  {
                    "properties": {
                      "sampleExt.mode": {
                        "type": "string",
                        "default": "fast",
                        "enum": ["fast", "accurate"],
                        "scope": "language-overridable"
                      }
                    }
                  }
                ],
                "configurationDefaults": {
                  "[markdown]": {
                    "sampleExt.mode": "accurate"
                  }
                }
              }
            }
            """);
        var parsedExt = ConfigurationSchemaParser.ParseExtensionManifest("acme.sample", extDoc.RootElement, ownerGeneration: 1);

        var changes = new List<ConfigurationChangeEvent>();
        service.Changed += changes.Add;

        using (service.RegisterDefinitions("acme.sample", 1, parsedExt.Definitions, parsedExt.DefaultLanguageOverrides))
        {
            Assert.Equal("fast", service.Get<string>("sampleExt.mode"));
            Assert.Equal("accurate", service.Get<string>("sampleExt.mode", languageId: "markdown"));

            var regChange = Assert.Single(changes);
            Assert.True(regChange.AffectsConfiguration("sampleExt"));
            Assert.True(regChange.AffectsConfiguration("sampleExt.mode"));
            Assert.False(regChange.AffectsConfiguration("editor.wordWrap"));
            changes.Clear();

            // Write workspace settings changing ONLY sampleExt.mode -> Changed fires with ONLY sampleExt.mode.
            await File.WriteAllTextAsync(Path.Combine(wsDir, ".vscode", "settings.json"), """
                {
                  "sampleExt.mode": "accurate"
                }
                """, new UTF8Encoding(false));

            await WaitUntilAsync(() => changes.Count > 0);
            var wsChange = changes[^1];
            Assert.Contains("sampleExt.mode", wsChange.AffectedKeys);
            Assert.DoesNotContain("editor.wordWrap", wsChange.AffectedKeys);
            Assert.DoesNotContain("editor.tabSize", wsChange.AffectedKeys);

            var hostChange = ConfigurationSnapshot.ToHostChangeData(wsChange);
            Assert.Contains("sampleExt.mode", hostChange.Keys);

            // Comment-only update MUST NOT emit a spurious Changed event.
            changes.Clear();
            await File.WriteAllTextAsync(Path.Combine(wsDir, ".vscode", "settings.json"), """
                // comment only edit
                {
                  "sampleExt.mode": "accurate"
                }
                """, new UTF8Encoding(false));
            await Task.Delay(150);
            Assert.Empty(changes);
        }

        // Disposing registration removes extension schema defaults cleanly.
        Assert.Null(service.Inspect("sampleExt.mode").DefaultValue);
    }

    [Fact]
    public async Task StartupWithoutFilesDoesNotMutateUserOrWorkspaceDirectoriesAndHotReloadsWhenCreatedLater()
    {
        var missingProfile = PathIn("brand-new-profile");
        var wsDir = PathIn("brand-new-ws");
        Directory.CreateDirectory(wsDir); // ws exists, .vscode does NOT exist!

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = missingProfile,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsDir),
            IsWorkspaceTrusted = true,
            DebounceDelay = TimeSpan.FromMilliseconds(35),
        });

        await service.LoadAsync(startWatching: true);

        Assert.False(Directory.Exists(missingProfile));
        Assert.False(Directory.Exists(Path.Combine(wsDir, ".vscode")));
        Assert.Equal(4, service.Get<int>("editor.tabSize"));

        // Creating profile/settings.json later is picked up automatically.
        Directory.CreateDirectory(missingProfile);
        await File.WriteAllTextAsync(Path.Combine(missingProfile, "settings.json"), "{\"editor.tabSize\": 2}", new UTF8Encoding(false));
        await WaitUntilAsync(() => service.Get<int>("editor.tabSize") == 2);

        // Creating .vscode/settings.json later overrides user setting automatically.
        Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));
        await File.WriteAllTextAsync(Path.Combine(wsDir, ".vscode", "settings.json"), "{\"editor.tabSize\": 8}", new UTF8Encoding(false));
        await WaitUntilAsync(() => service.Get<int>("editor.tabSize") == 8);
    }

    [Fact]
    public async Task ConcurrentReadsWorkspaceSwitchesAndHotReloadsRemainConsistentAndLeakFree()
    {
        var profileDir = PathIn("conc-profile");
        var wsA = PathIn("conc-ws-a");
        var wsB = PathIn("conc-ws-b");
        var wsC = PathIn("conc-ws-c");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsA, ".vscode"));
        Directory.CreateDirectory(Path.Combine(wsB, ".vscode"));
        Directory.CreateDirectory(Path.Combine(wsC, ".vscode"));

        await File.WriteAllTextAsync(Path.Combine(wsA, ".vscode", "settings.json"), "{\"editor.tabSize\": 2}", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(wsB, ".vscode", "settings.json"), "{\"editor.tabSize\": 6}", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(wsC, ".vscode", "settings.json"), "{\"editor.tabSize\": 12}", new UTF8Encoding(false));

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsA),
            InitialWorkspaceEpoch = 1,
            IsWorkspaceTrusted = true,
            DebounceDelay = TimeSpan.FromMilliseconds(25),
        });

        await service.LoadAsync(startWatching: true);

        using var cts = new CancellationTokenSource();
        var readerTask = Task.Run(() =>
        {
            long lastGen = 0;
            while (!cts.IsCancellationRequested)
            {
                var snap = service.Snapshot;
                Assert.True(snap.Generation >= lastGen);
                lastGen = snap.Generation;
                _ = snap.Get<int>("editor.tabSize");
                _ = snap.Inspect("editor.tabSize");
            }
        });

        await service.UpdateWorkspaceAsync(new SingleFolderWorkspaceConfigurationTarget(wsB), 2, true);
        Assert.Equal(6, service.Get<int>("editor.tabSize"));
        Assert.Equal(2, service.WorkspaceEpoch);

        await service.UpdateWorkspaceAsync(new SingleFolderWorkspaceConfigurationTarget(wsC), 3, true);
        Assert.Equal(12, service.Get<int>("editor.tabSize"));
        Assert.Equal(3, service.WorkspaceEpoch);

        // Late write to old workspace A MUST NOT overwrite active workspace C!
        await File.WriteAllTextAsync(Path.Combine(wsA, ".vscode", "settings.json"), "{\"editor.tabSize\": 1}", new UTF8Encoding(false));
        await Task.Delay(120);
        Assert.Equal(12, service.Get<int>("editor.tabSize"));
        Assert.Equal(3, service.WorkspaceEpoch);

        // Live edit to active workspace C DOES update C.
        await File.WriteAllTextAsync(Path.Combine(wsC, ".vscode", "settings.json"), "{\"editor.tabSize\": 16}", new UTF8Encoding(false));
        await WaitUntilAsync(() => service.Get<int>("editor.tabSize") == 16);

        cts.Cancel();
        await readerTask;
    }

    [Fact]
    public async Task MultiRootWorkspaceHotReloadAddsRemovesFoldersAndRetainsLastValidOnSyntaxError()
    {
        var wsRoot = PathIn("multi-hot");
        var rootA = Path.Combine(wsRoot, "alpha");
        var rootB = Path.Combine(wsRoot, "beta");
        Directory.CreateDirectory(Path.Combine(rootA, ".vscode"));
        Directory.CreateDirectory(Path.Combine(rootB, ".vscode"));

        var wsFile = Path.Combine(wsRoot, "live.code-workspace");
        await File.WriteAllTextAsync(wsFile, """
            {
              "folders": [{ "path": "alpha" }],
              "settings": { "editor.tabSize": 3 }
            }
            """, new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(rootA, ".vscode", "settings.json"), "{\"editor.tabSize\": 5}", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(rootB, ".vscode", "settings.json"), "{\"editor.tabSize\": 9}", new UTF8Encoding(false));

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            WorkspaceTarget = new MultiRootWorkspaceFileConfigurationTarget(wsFile),
            IsWorkspaceTrusted = true,
            DebounceDelay = TimeSpan.FromMilliseconds(35),
        });

        await service.LoadAsync(startWatching: true);

        var fileA = new Uri(Path.Combine(rootA, "a.cs"));
        var fileB = new Uri(Path.Combine(rootB, "b.cs"));
        Assert.Equal(5, service.Get<int>("editor.tabSize", fileA));
        Assert.Equal(3, service.Get<int>("editor.tabSize", fileB)); // beta not in workspace yet

        // 1. Hot-reload .code-workspace adding beta and removing alpha.
        var tmpWs = Path.Combine(wsRoot, "live.code-workspace.tmp");
        await File.WriteAllTextAsync(tmpWs, """
            {
              "folders": [{ "path": "beta" }],
              "settings": { "editor.tabSize": 6 }
            }
            """, new UTF8Encoding(false));
        File.Move(tmpWs, wsFile, overwrite: true);

        await WaitUntilAsync(() => service.Get<int>("editor.tabSize", fileB) == 9 && service.Get<int>("editor.tabSize", fileA) == 6);

        // Late edit to removed root alpha must NOT affect beta or workspace.
        await File.WriteAllTextAsync(Path.Combine(rootA, ".vscode", "settings.json"), "{\"editor.tabSize\": 15}", new UTF8Encoding(false));
        await Task.Delay(120);
        Assert.Equal(6, service.Get<int>("editor.tabSize", fileA));
        Assert.Equal(9, service.Get<int>("editor.tabSize", fileB));

        // 2. Break .code-workspace syntax -> previous valid folders & settings are retained and diagnostic is reported.
        const string secret = "WORKSPACE_SECRET_DO_NOT_LEAK";
        await File.WriteAllTextAsync(wsFile, "{ \"folders\": [ \"" + secret + "\" BROKEN }", new UTF8Encoding(false));
        await WaitUntilAsync(() => service.Diagnostics.Any(d => d.Layer == ConfigurationLayer.Workspace && d.Code == ConfigurationDiagnosticCode.JsoncSyntaxError));
        Assert.Equal(9, service.Get<int>("editor.tabSize", fileB));
        Assert.Equal(6, service.Get<int>("editor.tabSize"));
        Assert.All(service.Diagnostics, d =>
        {
            Assert.DoesNotContain(secret, d.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(wsRoot, d.ToString(), StringComparison.Ordinal);
        });

        // 3. Fix .code-workspace -> clears diagnostic and applies updated workspace setting.
        await File.WriteAllTextAsync(wsFile, """
            {
              "folders": [{ "path": "beta" }],
              "settings": { "editor.tabSize": 7 }
            }
            """, new UTF8Encoding(false));
        await WaitUntilAsync(() => service.Get<int>("editor.tabSize") == 7 && service.Diagnostics.Count == 0);
    }

    [Fact]
    public async Task ShadowedUserLayerAtomicReplaceFiresChangedWithUnscopedTrueScopedFalseAndUpdatesInspect()
    {
        var profileDir = PathIn("step06-profile");
        var wsDir = PathIn("step06-ws");
        var outsideDir = PathIn("step06-outside");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));
        Directory.CreateDirectory(outsideDir);

        var userSettingsPath = Path.Combine(profileDir, "settings.json");
        var wsSettingsPath = Path.Combine(wsDir, ".vscode", "settings.json");

        await File.WriteAllTextAsync(userSettingsPath, """
            {
              "cfgParity.langSetting": "user-lang",
              "cfgParity.resourceSetting": 20,
              "cfgParity.windowSetting": true,
              "cfgParity.unrelatedSetting": "keep",
              "[markdown]": {
                "cfgParity.langSetting": "user-markdown"
              },
              "[python]": {
                "cfgParity.langSetting": "user-python"
              }
            }
            """, new UTF8Encoding(false));

        // Workspace shadows every single key that STEP-06 will mutate in user settings.
        await File.WriteAllTextAsync(wsSettingsPath, """
            {
              "cfgParity.langSetting": "ws-lang",
              "cfgParity.resourceSetting": 30,
              "cfgParity.windowSetting": false,
              "[markdown]": {
                "cfgParity.langSetting": "ws-markdown"
              },
              "[python]": {
                "cfgParity.langSetting": "ws-python"
              }
            }
            """, new UTF8Encoding(false));

        var schema = new ConfigurationSchemaRegistry(includeBuiltIns: true);
        schema.RegisterOwner("parity.test", 1,
        [
            new SettingDefinition("cfgParity.langSetting", ConfigurationValueType.String, JsonSerializer.SerializeToElement("default-lang"), ConfigurationScopeKind.LanguageOverridable),
            new SettingDefinition("cfgParity.resourceSetting", ConfigurationValueType.Integer, JsonSerializer.SerializeToElement(10), ConfigurationScopeKind.Resource),
            new SettingDefinition("cfgParity.windowSetting", ConfigurationValueType.Boolean, JsonSerializer.SerializeToElement(true), ConfigurationScopeKind.Window),
            new SettingDefinition("cfgParity.unrelatedSetting", ConfigurationValueType.String, JsonSerializer.SerializeToElement("keep"), ConfigurationScopeKind.Window),
        ]);

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsDir),
            IsWorkspaceTrusted = true,
            SchemaRegistry = schema,
            DebounceDelay = TimeSpan.FromMilliseconds(35),
        });

        await service.LoadAsync(startWatching: true);

        var changes = new List<ConfigurationChangeEvent>();
        service.Changed += changes.Add;

        // Atomic replace user profile/settings.json while workspace continues shadowing all changed keys.
        var tmpUserPath = Path.Combine(profileDir, "settings.json.tmp");
        await File.WriteAllTextAsync(tmpUserPath, """
            {
              "cfgParity.langSetting": "user-lang-atomic",
              "cfgParity.resourceSetting": 25,
              "cfgParity.unrelatedSetting": "keep",
              "[markdown]": {
                "cfgParity.langSetting": "user-markdown-atomic"
              }
            }
            """, new UTF8Encoding(false));
        File.Move(tmpUserPath, userSettingsPath, overwrite: true);

        await WaitUntilAsync(() => changes.Count > 0);
        var change = Assert.Single(changes);

        // Unscoped: true for changed keys & parent section, false for unchanged / undeclared keys.
        Assert.True(change.AffectsConfiguration("cfgParity"));
        Assert.True(change.AffectsConfiguration("cfgParity.langSetting"));
        Assert.True(change.AffectsConfiguration("cfgParity.resourceSetting"));
        Assert.True(change.AffectsConfiguration("cfgParity.windowSetting"));
        Assert.False(change.AffectsConfiguration("cfgParity.unrelatedSetting"));
        Assert.False(change.AffectsConfiguration("cfgParity.undeclared"));

        // Scoped: false for all shadowed scopes because effective values did NOT change.
        var mdUri = new Uri(Path.Combine(wsDir, "doc.md"));
        var pyUri = new Uri(Path.Combine(wsDir, "app.py"));
        var outsideUri = new Uri(Path.Combine(outsideDir, "other.md"));
        Assert.False(change.AffectsConfiguration("cfgParity.langSetting", languageId: "markdown"));
        Assert.False(change.AffectsConfiguration("cfgParity.langSetting", languageId: "python"));
        Assert.False(change.AffectsConfiguration("cfgParity.langSetting", mdUri, "markdown"));
        Assert.False(change.AffectsConfiguration("cfgParity.langSetting", pyUri, "python"));
        Assert.False(change.AffectsConfiguration("cfgParity.resourceSetting", mdUri));
        Assert.False(change.AffectsConfiguration("cfgParity.langSetting", outsideUri));

        // Inspect immediately reflects updated userLayer values while effective values remain workspace-shadowed.
        var inspLangMd = service.Inspect("cfgParity.langSetting", mdUri, "markdown");
        Assert.Equal("ws-markdown", inspLangMd.EffectiveValue!.Value.GetString());
        Assert.Equal("user-lang-atomic", inspLangMd.UserValue!.Value.GetString());
        Assert.Equal("user-markdown-atomic", inspLangMd.UserLanguageValue!.Value.GetString());

        var inspLangPy = service.Inspect("cfgParity.langSetting", pyUri, "python");
        Assert.Equal("ws-python", inspLangPy.EffectiveValue!.Value.GetString());
        Assert.Null(inspLangPy.UserLanguageValue);

        var inspRes = service.Inspect("cfgParity.resourceSetting", mdUri);
        Assert.Equal(30, inspRes.EffectiveValue!.Value.GetInt32());
        Assert.Equal(25, inspRes.UserValue!.Value.GetInt32());

        var inspWin = service.Inspect("cfgParity.windowSetting");
        Assert.False(inspWin.EffectiveValue!.Value.GetBoolean());
        Assert.Null(inspWin.UserValue);

        // Extension host projection carries updated UserLocal and non-empty change payload.
        var extSnap = service.Snapshot.ToExtensionConfigurationSnapshot();
        Assert.Equal("user-lang-atomic", extSnap.UserLocal!.Values["cfgParity.langSetting"].GetString());
        Assert.Equal(25, extSnap.UserLocal.Values["cfgParity.resourceSetting"].GetInt32());
        Assert.False(extSnap.UserLocal.Values.ContainsKey("cfgParity.windowSetting"));

        var extChange = ConfigurationSnapshot.ToExtensionConfigurationChange(change);
        Assert.Contains("cfgParity.langSetting", extChange.Keys);
        Assert.Contains("cfgParity.resourceSetting", extChange.Keys);
        Assert.Contains("cfgParity.windowSetting", extChange.Keys);
        Assert.DoesNotContain("cfgParity.unrelatedSetting", extChange.Keys);
        Assert.Contains(extChange.EffectiveOverrides, o => o.LanguageId == "markdown" && o.Keys.Contains("cfgParity.langSetting"));
        Assert.Contains(extChange.EffectiveOverrides, o => o.LanguageId == "python" && o.Keys.Contains("cfgParity.langSetting"));

        // Rewriting identical content (comment-only edit) must STILL emit zero spurious changes.
        changes.Clear();
        await File.WriteAllTextAsync(userSettingsPath, """
            // comment only
            {
              "cfgParity.langSetting": "user-lang-atomic",
              "cfgParity.resourceSetting": 25,
              "cfgParity.unrelatedSetting": "keep",
              "[markdown]": {
                "cfgParity.langSetting": "user-markdown-atomic"
              }
            }
            """, new UTF8Encoding(false));
        await Task.Delay(140);
        Assert.Empty(changes);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
                return;
            await Task.Delay(25);
        }

        Assert.True(predicate(), $"Condition did not become true within {timeoutMs}ms.");
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }
}
