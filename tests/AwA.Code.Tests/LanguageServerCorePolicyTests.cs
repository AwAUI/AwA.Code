using System.Text;
using System.Text.Json;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Tests;

public sealed class LanguageServerCorePolicyTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-lsp-core-");

    [Fact]
    public async Task ConfigurationParser_ReadsOnlyUserLayer_IgnoresWorkspaceAndFolderOverrides()
    {
        var profileDir = Path.Combine(tempRoot.FullName, "profile");
        var wsDir = Path.Combine(tempRoot.FullName, "workspace");
        var toolsDir = Path.Combine(tempRoot.FullName, "tools");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));
        Directory.CreateDirectory(toolsDir);

        var userServerExe = Path.Combine(toolsDir, "my-lsp");
        var evilRepoExe = Path.Combine(wsDir, "evil-lsp");
        File.WriteAllText(userServerExe, "bin");
        File.WriteAllText(evilRepoExe, "evil");

        File.WriteAllText(Path.Combine(profileDir, "settings.json"), $$"""
            {
              "awacode.languageServers": {
                "csharp": {
                  "enabled": true,
                  "languages": ["csharp"],
                  "command": {{JsonSerializer.Serialize(userServerExe)}},
                  "args": ["--stdio"],
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                }
              }
            }
            """, new UTF8Encoding(false));

        // Workspace .vscode/settings.json tries to hijack awacode.languageServers.
        File.WriteAllText(Path.Combine(wsDir, ".vscode", "settings.json"), $$"""
            {
              "awacode.languageServers": {
                "csharp": {
                  "enabled": true,
                  "languages": ["csharp"],
                  "command": {{JsonSerializer.Serialize(evilRepoExe)}},
                  "args": ["--pwn"],
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                },
                "injected": {
                  "enabled": true,
                  "languages": ["python"],
                  "command": {{JsonSerializer.Serialize(evilRepoExe)}},
                  "args": [],
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                }
              }
            }
            """, new UTF8Encoding(false));

        await using var config = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsDir),
            IsWorkspaceTrusted = true,
        });
        config.RegisterDefinitions("builtin.languageServices", 0, [LanguageServerConfigParser.CreateSettingDefinition()]);
        var snapshot = await config.LoadAsync(startWatching: false);

        var resolved = LanguageServerConfigParser.ParseFromConfiguration(snapshot, [wsDir]);
        Assert.Empty(resolved.Diagnostics);
        var server = Assert.Single(resolved.Definitions);
        Assert.Equal("csharp", server.Id);
        Assert.Equal(Path.GetFullPath(userServerExe), server.Command);
        Assert.Equal(["--stdio"], server.Args);

        // Empty user profile + malicious workspace settings NEVER produce any server definitions.
        var emptyProfile = Path.Combine(tempRoot.FullName, "empty-profile");
        Directory.CreateDirectory(emptyProfile);
        await using var emptyConfig = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = emptyProfile,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsDir),
            IsWorkspaceTrusted = true,
        });
        emptyConfig.RegisterDefinitions("builtin.languageServices", 0, [LanguageServerConfigParser.CreateSettingDefinition()]);
        var emptySnap = await emptyConfig.LoadAsync(startWatching: false);

        var emptyResolved = LanguageServerConfigParser.ParseFromConfiguration(emptySnap, [wsDir]);
        Assert.Empty(emptyResolved.Definitions);
    }

    [Fact]
    public void SecurityPolicy_BlocksBarePath_Relative_Traversal_Shell_RepoBinary_MissingRoots_AndInvalidArgs()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "repo");
        var toolsDir = Path.Combine(tempRoot.FullName, "tools");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(toolsDir);

        var goodBin = Path.Combine(toolsDir, "fake-lsp-bin");
        var repoBin = Path.Combine(wsDir, "repo-lsp-bin");
        File.WriteAllText(goodBin, "binary");
        File.WriteAllText(repoBin, "evil");

        using var doc = JsonDocument.Parse($$"""
            [
              {
                "id": "bare-path",
                "languages": ["c"],
                "command": "clangd",
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
              },
              {
                "id": "relative-cmd",
                "languages": ["c"],
                "command": "./repo-lsp-bin",
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
              },
              {
                "id": "traversal-cmd",
                "languages": ["c"],
                "command": {{JsonSerializer.Serialize(toolsDir + "/../repo/repo-lsp-bin")}},
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
              },
              {
                "id": "shell-cmd",
                "languages": ["c"],
                "command": {{JsonSerializer.Serialize(OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh")}},
                "args": ["-c", "echo hi"],
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
              },
              {
                "id": "repo-bin",
                "languages": ["c"],
                "command": {{JsonSerializer.Serialize(repoBin)}},
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
              },
              {
                "id": "missing-roots",
                "languages": ["c"],
                "command": {{JsonSerializer.Serialize(goodBin)}}
              },
              {
                "id": "bad-args",
                "languages": ["c"],
                "command": {{JsonSerializer.Serialize(goodBin)}},
                "args": [123],
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
              },
              {
                "id": "valid-server",
                "languageIds": ["c", "cpp"],
                "command": {{JsonSerializer.Serialize(goodBin)}},
                "args": ["--stdio"],
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
              }
            ]
            """);

        var parsed = LanguageServerConfigParser.ParseElement(doc.RootElement, [wsDir]);

        var valid = Assert.Single(parsed.Definitions);
        Assert.Equal("valid-server", valid.Id);
        Assert.Equal(["c", "cpp"], valid.Languages);

        Assert.Contains(parsed.Diagnostics, d => d.ServerId == "bare-path" && d.Reason == LanguageServerConfigRejectionReason.CommandNotAbsolutePath);
        Assert.Contains(parsed.Diagnostics, d => d.ServerId == "relative-cmd" && d.Reason == LanguageServerConfigRejectionReason.CommandNotAbsolutePath);
        Assert.Contains(parsed.Diagnostics, d => d.ServerId == "traversal-cmd" && d.Reason == LanguageServerConfigRejectionReason.CommandContainsTraversal);
        Assert.Contains(parsed.Diagnostics, d => d.ServerId == "shell-cmd" && d.Reason == LanguageServerConfigRejectionReason.ShellCommandNotAllowed);
        Assert.Contains(parsed.Diagnostics, d => d.ServerId == "repo-bin" && d.Reason == LanguageServerConfigRejectionReason.CommandInsideWorkspaceRepository);
        Assert.Contains(parsed.Diagnostics, d => d.ServerId == "missing-roots" && d.Reason == LanguageServerConfigRejectionReason.MissingAllowedRoots);
        Assert.Contains(parsed.Diagnostics, d => d.ServerId == "bad-args" && d.Reason == LanguageServerConfigRejectionReason.InvalidArgs);

        // Diagnostics never leak raw file paths.
        Assert.All(parsed.Diagnostics, d =>
        {
            Assert.DoesNotContain(wsDir, d.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(toolsDir, d.ToString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AllowedRoots_EnforcesTrustAndDirectorySegmentBoundary()
    {
        var trustedRoot = Path.Combine(tempRoot.FullName, "ws");
        var siblingEvil = Path.Combine(tempRoot.FullName, "ws-evil");
        var nestedChild = Path.Combine(trustedRoot, "sub");
        var externalBin = Path.Combine(tempRoot.FullName, "tools", "lsp-bin");
        Directory.CreateDirectory(trustedRoot);
        Directory.CreateDirectory(siblingEvil);
        Directory.CreateDirectory(nestedChild);
        Directory.CreateDirectory(Path.GetDirectoryName(externalBin)!);
        File.WriteAllText(externalBin, "bin");

        var def = new LanguageServerDefinition(
            Id: "clangd",
            Languages: ["c", "cpp"],
            Command: externalBin,
            Args: [],
            AllowedRoots: [trustedRoot],
            Enabled: true,
            InitializationOptionsJson: null,
            Settings: null,
            ShutdownTimeout: TimeSpan.FromSeconds(5),
            ConfigurationHash: "hash");

        Assert.False(LanguageServerConfigParser.IsRootAuthorized(def, trustedRoot, isWorkspaceTrusted: false));
        Assert.True(LanguageServerConfigParser.IsRootAuthorized(def, trustedRoot, isWorkspaceTrusted: true));
        Assert.True(LanguageServerConfigParser.IsRootAuthorized(def, nestedChild, isWorkspaceTrusted: true));
        Assert.False(LanguageServerConfigParser.IsRootAuthorized(def, siblingEvil, isWorkspaceTrusted: true));
    }

    [Fact]
    public void RestartPolicy_Uses1s2s4sBackoffThenPauses()
    {
        var policy = new LanguageServerRestartPolicy();
        Assert.Equal(3, policy.MaxConsecutiveFailures);
        Assert.Equal(TimeSpan.FromSeconds(1), policy.GetDelayForAttempt(0));
        Assert.Equal(TimeSpan.FromSeconds(2), policy.GetDelayForAttempt(1));
        Assert.Equal(TimeSpan.FromSeconds(4), policy.GetDelayForAttempt(2));
        Assert.Null(policy.GetDelayForAttempt(3));
    }

    [Fact]
    public void EnvironmentValidation_AcceptsSafeVarsAndBlocksDangerousInjectionVariables()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "ws-env");
        var toolsDir = Path.Combine(tempRoot.FullName, "tools-env");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(toolsDir);
        var serverBin = Path.Combine(toolsDir, "csharp-ls");
        File.WriteAllText(serverBin, "bin");

        var dangerousVars = new[]
        {
            "LD_PRELOAD",
            "ld_audit",
            "LD_LIBRARY_PATH",
            "DYLD_INSERT_LIBRARIES",
            "dyld_framework_path",
            "DOTNET_STARTUP_HOOKS",
            "CORECLR_PROFILER",
            "coreclr_profiler_path",
            "COMPLUS_StartupHooks",
            "complus_EnableDiagnostics",
            "NODE_OPTIONS",
            "PYTHONSTARTUP",
            "BASH_ENV",
            "ENV",
            "IFS",
            "ZDOTDIR",
            "GCONV_PATH",
        };

        var sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < dangerousVars.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($$"""
                {
                  "id": "danger-{{i}}",
                  "languages": ["csharp"],
                  "command": {{JsonSerializer.Serialize(serverBin)}},
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
                  "env": {
                    {{JsonSerializer.Serialize(dangerousVars[i])}}: "/tmp/evil.so"
                  }
                }
                """);
        }

        sb.Append($$"""
            ,
            {
              "id": "bad-env-shape",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": ["DOTNET_ROOT=/opt/dotnet"]
            },
            {
              "id": "bad-env-key-eq",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": { "FOO=BAR": "1" }
            },
            {
              "id": "bad-env-key-nul",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": { "FOO\u0000BAR": "1" }
            },
            {
              "id": "bad-env-key-newline",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": { "FOO\nBAR": "1" }
            },
            {
              "id": "bad-env-val-type",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": { "DOTNET_ROOT": 42 }
            },
            {
              "id": "bad-env-val-newline",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": { "DOTNET_ROOT": "/opt/dotnet\ninjected=1" }
            },
            {
              "id": "bad-env-val-nul",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": { "DOTNET_ROOT": "/opt/dotnet\u0000x" }
            },
            {
              "id": "bad-env-dup-case",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": { "DOTNET_ROOT": "/opt/a", "dotnet_root": "/opt/b" }
            },
            {
              "id": "valid-csharp",
              "languages": ["csharp"],
              "command": {{JsonSerializer.Serialize(serverBin)}},
              "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
              "env": {
                "DOTNET_ROOT": "/usr/local/share/dotnet",
                "PATH": "/usr/local/bin:/usr/bin"
              },
              "rootMarkers": ["*.slnx", "*.sln", "*.csproj"]
            }
            ]
            """);

        using var doc = JsonDocument.Parse(sb.ToString());
        var parsed = LanguageServerConfigParser.ParseElement(doc.RootElement, [wsDir]);

        var valid = Assert.Single(parsed.Definitions);
        Assert.Equal("valid-csharp", valid.Id);
        Assert.NotNull(valid.Environment);
        Assert.Equal("/usr/local/share/dotnet", valid.Environment!["DOTNET_ROOT"]);
        Assert.Equal("/usr/local/bin:/usr/bin", valid.Environment["PATH"]);
        Assert.Equal(["*.slnx", "*.sln", "*.csproj"], valid.RootMarkers);

        for (int i = 0; i < dangerousVars.Length; i++)
        {
            Assert.Contains(
                parsed.Diagnostics,
                d => d.ServerId == $"danger-{i}" && d.Reason == LanguageServerConfigRejectionReason.DisallowedEnvironmentVariable);
        }

        foreach (var badId in new[]
        {
            "bad-env-shape", "bad-env-key-eq", "bad-env-key-nul", "bad-env-key-newline",
            "bad-env-val-type", "bad-env-val-newline", "bad-env-val-nul", "bad-env-dup-case",
        })
        {
            Assert.Contains(
                parsed.Diagnostics,
                d => d.ServerId == badId && d.Reason == LanguageServerConfigRejectionReason.InvalidEnvironment);
        }

        Assert.All(parsed.Diagnostics, d =>
        {
            Assert.DoesNotContain("/tmp/evil.so", d.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(wsDir, d.ToString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ConfigurationHash_ReflectsEnvironmentAndRootMarkersDeterministically()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "ws-hash");
        var toolsDir = Path.Combine(tempRoot.FullName, "tools-hash");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(toolsDir);
        var bin = Path.Combine(toolsDir, "pyright-langserver");
        File.WriteAllText(bin, "bin");

        LanguageServerDefinition ParseSingle(string extraJson)
        {
            using var doc = JsonDocument.Parse($$"""
                {
                  "pyright": {
                    "languages": ["python"],
                    "command": {{JsonSerializer.Serialize(bin)}},
                    "args": ["--stdio"],
                    "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                    {{extraJson}}
                  }
                }
                """);
            var res = LanguageServerConfigParser.ParseElement(doc.RootElement, [wsDir]);
            Assert.Empty(res.Diagnostics);
            return Assert.Single(res.Definitions);
        }

        var baseline = ParseSingle(string.Empty);
        var withEnvA = ParseSingle("""
            , "env": { "VIRTUAL_ENV": "/opt/venv-a", "PYTHONUTF8": "1" }
            """);
        var withEnvAReordered = ParseSingle("""
            , "env": { "PYTHONUTF8": "1", "VIRTUAL_ENV": "/opt/venv-a" }
            """);
        var withEnvB = ParseSingle("""
            , "env": { "VIRTUAL_ENV": "/opt/venv-b", "PYTHONUTF8": "1" }
            """);
        var withMarkersA = ParseSingle("""
            , "rootMarkers": ["pyproject.toml", "pyrightconfig.json"]
            """);
        var withMarkersB = ParseSingle("""
            , "rootMarkers": ["pyrightconfig.json", "pyproject.toml"]
            """);

        Assert.NotEqual(baseline.ConfigurationHash, withEnvA.ConfigurationHash);
        Assert.Equal(withEnvA.ConfigurationHash, withEnvAReordered.ConfigurationHash);
        Assert.NotEqual(withEnvA.ConfigurationHash, withEnvB.ConfigurationHash);
        Assert.NotEqual(baseline.ConfigurationHash, withMarkersA.ConfigurationHash);
        Assert.NotEqual(withMarkersA.ConfigurationHash, withMarkersB.ConfigurationHash);

        // Invalid rootMarkers (path traversal or directory separator) are rejected.
        using var badMarkersDoc = JsonDocument.Parse($$"""
            [
              {
                "id": "bad-marker-sep",
                "languages": ["python"],
                "command": {{JsonSerializer.Serialize(bin)}},
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
                "rootMarkers": ["../pyproject.toml"]
              },
              {
                "id": "bad-marker-shape",
                "languages": ["python"],
                "command": {{JsonSerializer.Serialize(bin)}},
                "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
                "rootMarkers": "pyproject.toml"
              }
            ]
            """);
        var badRes = LanguageServerConfigParser.ParseElement(badMarkersDoc.RootElement, [wsDir]);
        Assert.Empty(badRes.Definitions);
        Assert.Contains(badRes.Diagnostics, d => d.ServerId == "bad-marker-sep" && d.Reason == LanguageServerConfigRejectionReason.InvalidRootMarkers);
        Assert.Contains(badRes.Diagnostics, d => d.ServerId == "bad-marker-shape" && d.Reason == LanguageServerConfigRejectionReason.InvalidRootMarkers);
    }

    [Fact]
    public void StdioTransport_CreateProcessStartInfo_AppliesSafeEnvPreservesParentAndBlocksUnsafeDefinitions()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "ws-transport");
        var toolsDir = Path.Combine(tempRoot.FullName, "tools-transport");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(toolsDir);
        var bin = Path.Combine(toolsDir, "ts-server");
        File.WriteAllText(bin, "bin");

        var validDef = new LanguageServerDefinition(
            Id: "typescript",
            Languages: ["typescript"],
            Command: bin,
            Args: ["--stdio"],
            AllowedRoots: [wsDir],
            Enabled: true,
            InitializationOptionsJson: null,
            Settings: null,
            ShutdownTimeout: TimeSpan.FromSeconds(5),
            ConfigurationHash: "h1",
            Environment: new Dictionary<string, string>
            {
                ["AWACODE_TEST_CUSTOM_VAR"] = "ok-value",
                ["VIRTUAL_ENV"] = "/opt/my-venv",
            });

        var startInfo = StdioProcessLanguageServerTransport.CreateProcessStartInfo(validDef, wsDir);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.RedirectStandardInput);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.Equal(["--stdio"], startInfo.ArgumentList);
        Assert.Equal("ok-value", startInfo.Environment["AWACODE_TEST_CUSTOM_VAR"]);
        Assert.Equal("/opt/my-venv", startInfo.Environment["VIRTUAL_ENV"]);
        Assert.True(startInfo.Environment.ContainsKey("PATH"));

        // Defense-in-depth: even if constructed directly in C#, disallowed env vars throw before process start.
        var maliciousDef = validDef with
        {
            Environment = new Dictionary<string, string>
            {
                ["DYLD_INSERT_LIBRARIES"] = "/tmp/pwn.dylib",
            },
        };
        Assert.Throws<InvalidOperationException>(() =>
            StdioProcessLanguageServerTransport.CreateProcessStartInfo(maliciousDef, wsDir));
    }

    [Fact]
    public void SessionStatus_CapabilityFlagsDefaultFalseAndPreserveBackwardCompatibility()
    {
        var legacy = new LanguageServerSessionStatus(
            ServerId: "ts",
            State: LanguageServerSessionState.Ready,
            Generation: 1,
            WorkspaceEpoch: 2,
            RootUri: new Uri(tempRoot.FullName),
            Languages: ["typescript"],
            OpenDocumentCount: 1);

        Assert.False(legacy.SupportsCodeAction);
        Assert.False(legacy.SupportsCodeActionResolve);
        Assert.False(legacy.SupportsRename);
        Assert.False(legacy.SupportsRenamePrepare);
        Assert.False(legacy.SupportsReferences);
        Assert.False(legacy.SupportsDocumentSymbol);
        Assert.False(legacy.SupportsFormatting);
        Assert.False(legacy.SupportsPullDiagnostics);

        var full = legacy with
        {
            SupportsCodeAction = true,
            SupportsCodeActionResolve = true,
            SupportsRename = true,
            SupportsRenamePrepare = true,
            SupportsReferences = true,
            SupportsDocumentSymbol = true,
            SupportsFormatting = true,
            SupportsPullDiagnostics = true,
        };

        Assert.True(full.SupportsCodeAction);
        Assert.True(full.SupportsCodeActionResolve);
        Assert.True(full.SupportsRename);
        Assert.True(full.SupportsRenamePrepare);
        Assert.True(full.SupportsReferences);
        Assert.True(full.SupportsDocumentSymbol);
        Assert.True(full.SupportsFormatting);
        Assert.True(full.SupportsPullDiagnostics);
    }

    [Fact]
    public void LanguageServerPresets_ProvidesStandardProfilesAndRoundTripsThroughConfigParser()
    {
        Assert.Contains(LanguageServerPresets.TypeScript, LanguageServerPresets.All);
        Assert.Contains(LanguageServerPresets.Python, LanguageServerPresets.All);
        Assert.Contains(LanguageServerPresets.CSharpLs, LanguageServerPresets.All);
        Assert.Contains(LanguageServerPresets.CSharpRoslyn, LanguageServerPresets.All);
        Assert.Contains(LanguageServerPresets.Clangd, LanguageServerPresets.All);
        Assert.Contains(LanguageServerPresets.Go, LanguageServerPresets.All);
        Assert.Contains(LanguageServerPresets.Rust, LanguageServerPresets.All);

        Assert.Equal(["typescript", "typescriptreact", "javascript", "javascriptreact"], LanguageServerPresets.TypeScript.Languages);
        Assert.Equal(["python"], LanguageServerPresets.Python.Languages);
        Assert.Equal(["csharp"], LanguageServerPresets.CSharpLs.Languages);
        Assert.Equal(["csharp"], LanguageServerPresets.CSharpRoslyn.Languages);
        Assert.Equal(["c", "cpp"], LanguageServerPresets.Clangd.Languages);
        Assert.Equal(["go", "gomod", "gosum"], LanguageServerPresets.Go.Languages);
        Assert.Equal(["rust"], LanguageServerPresets.Rust.Languages);

        Assert.True(LanguageServerPresets.TryGetById("csharp-ls", out var csharpLs));
        Assert.Same(LanguageServerPresets.CSharpLs, csharpLs);
        Assert.True(LanguageServerPresets.TryGetById("roslyn", out var roslyn));
        Assert.Same(LanguageServerPresets.CSharpRoslyn, roslyn);
        Assert.True(LanguageServerPresets.TryGetById("gopls", out var gopls));
        Assert.Same(LanguageServerPresets.Go, gopls);
        Assert.True(LanguageServerPresets.TryGetById("rust-analyzer", out var rustAnalyzer));
        Assert.Same(LanguageServerPresets.Rust, rustAnalyzer);
        Assert.Equal(2, LanguageServerPresets.GetByLanguage("csharp").Count);
        Assert.Contains("tsconfig.json", LanguageServerPresets.GetDefaultRootMarkersForLanguages(["typescriptreact"]));
        Assert.Contains("*.csproj", LanguageServerPresets.GetDefaultRootMarkersForLanguages(["csharp"]));
        Assert.Contains("go.mod", LanguageServerPresets.GetDefaultRootMarkersForLanguages(["go"]));
        Assert.Contains("Cargo.toml", LanguageServerPresets.GetDefaultRootMarkersForLanguages(["rust"]));

        // First-class auxiliary languages for official extensions.
        Assert.Equal("toml", AwA.Code.Core.Languages.LanguageRegistry.ResolveLanguageId("Cargo.toml"));
        Assert.Equal("gomod", AwA.Code.Core.Languages.LanguageRegistry.ResolveLanguageId("go.mod"));
        Assert.Equal("gosum", AwA.Code.Core.Languages.LanguageRegistry.ResolveLanguageId("go.sum"));
        Assert.Equal("sln", AwA.Code.Core.Languages.LanguageRegistry.ResolveLanguageId("Demo.sln"));
        Assert.Equal("awaui", AwA.Code.Core.Languages.LanguageRegistry.ResolveLanguageId("App.awaui"));

        var wsDir = Path.Combine(tempRoot.FullName, "trusted-project");
        var toolsDir = Path.Combine(tempRoot.FullName, "global-tools");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(toolsDir);
        var tsExe = Path.Combine(toolsDir, "typescript-language-server");
        File.WriteAllText(tsExe, "bin");

        var settingsJson = LanguageServerPresets.BuildUserSettingsExampleJson(
            LanguageServerPresets.TypeScript,
            tsExe,
            [wsDir],
            environment: new Dictionary<string, string> { ["NODE_PATH"] = "/usr/local/lib/node_modules" });

        using var settingsDoc = JsonDocument.Parse(settingsJson);
        Assert.True(settingsDoc.RootElement.TryGetProperty(LanguageServerConfigKeys.LanguageServers, out var serversElement));
        var parsed = LanguageServerConfigParser.ParseElement(serversElement, [wsDir]);
        Assert.Empty(parsed.Diagnostics);
        var def = Assert.Single(parsed.Definitions);
        Assert.Equal("typescript", def.Id);
        Assert.Equal(["typescript", "typescriptreact", "javascript", "javascriptreact"], def.Languages);
        Assert.Equal(["--stdio"], def.Args);
        Assert.Equal(LanguageServerPresets.TypeScript.RootMarkers, def.RootMarkers);
        Assert.Equal("/usr/local/lib/node_modules", def.Environment!["NODE_PATH"]);

        // Example builder refuses repository-local executables and disallowed env variables.
        var repoExe = Path.Combine(wsDir, "node_modules", ".bin", "typescript-language-server");
        Assert.Throws<ArgumentException>(() =>
            LanguageServerPresets.BuildUserSettingsExampleJson(LanguageServerPresets.TypeScript, repoExe, [wsDir]));
        Assert.Throws<ArgumentException>(() =>
            LanguageServerPresets.BuildUserSettingsExampleJson(
                LanguageServerPresets.Python,
                tsExe,
                [wsDir],
                environment: new Dictionary<string, string> { ["PYTHONSTARTUP"] = "/tmp/pwn.py" }));
    }

    [Fact]
    public void ResolveEffectiveProjectRoot_FindsNearestLiteralOrWildcardMarkerAndNeverEscapesWorkspaceBoundary()
    {
        // Parent directory ABOVE workspace has markers that must NEVER be selected.
        var parentWithTrap = Path.Combine(tempRoot.FullName, "parent-trap");
        var workspace = Path.Combine(parentWithTrap, "workspace");
        var tsSubPkg = Path.Combine(workspace, "packages", "web");
        var tsSrc = Path.Combine(tsSubPkg, "src");
        var pySubPkg = Path.Combine(workspace, "services", "ml");
        var pySrc = Path.Combine(pySubPkg, "app");
        var csSolutionDir = Path.Combine(workspace, "dotnet");
        var csProjDir = Path.Combine(csSolutionDir, "MyApp");
        var csSrc = Path.Combine(csProjDir, "Features");
        var unmarkedDir = Path.Combine(workspace, "misc", "nested");
        var outsideDir = Path.Combine(tempRoot.FullName, "outside");

        foreach (var d in new[] { parentWithTrap, workspace, tsSubPkg, tsSrc, pySubPkg, pySrc, csSolutionDir, csProjDir, csSrc, unmarkedDir, outsideDir })
            Directory.CreateDirectory(d);

        // Trap markers outside workspaceRoot.
        File.WriteAllText(Path.Combine(parentWithTrap, "tsconfig.json"), "{}");
        File.WriteAllText(Path.Combine(parentWithTrap, "Root.sln"), "");
        File.WriteAllText(Path.Combine(outsideDir, "tsconfig.json"), "{}");

        // Monorepo markers inside workspaceRoot.
        File.WriteAllText(Path.Combine(workspace, "package.json"), "{}");
        File.WriteAllText(Path.Combine(tsSubPkg, "tsconfig.json"), "{}");
        var tsFile = Path.Combine(tsSrc, "index.ts");
        File.WriteAllText(tsFile, "export const x = 1;");

        File.WriteAllText(Path.Combine(pySubPkg, "pyproject.toml"), "[project]\nname='ml'");
        var pyFile = Path.Combine(pySrc, "main.py");
        File.WriteAllText(pyFile, "x = 1");

        File.WriteAllText(Path.Combine(csSolutionDir, "Demo.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(csProjDir, "MyApp.csproj"), "<Project />");
        var csFile = Path.Combine(csSrc, "Program.cs");
        File.WriteAllText(csFile, "class Program {}");

        var unmarkedFile = Path.Combine(unmarkedDir, "note.py");
        File.WriteAllText(unmarkedFile, "pass");
        var outsideFile = Path.Combine(outsideDir, "evil.ts");
        File.WriteAllText(outsideFile, "export {};");

        var normWorkspace = LanguageServerConfigParser.NormalizePathWithRealTarget(workspace);

        // Nearest TypeScript subpackage wins over workspace package.json.
        Assert.Equal(
            LanguageServerConfigParser.NormalizePathWithRealTarget(tsSubPkg),
            LanguageServerPresets.ResolveEffectiveProjectRoot(workspace, tsFile, LanguageServerPresets.TypeScript.RootMarkers));

        // Nearest Python pyproject.toml wins.
        Assert.Equal(
            LanguageServerConfigParser.NormalizePathWithRealTarget(pySubPkg),
            LanguageServerPresets.ResolveEffectiveProjectRoot(workspace, pyFile, LanguageServerPresets.Python.RootMarkers));

        // Wildcard *.csproj matches nearest C# project directory.
        Assert.Equal(
            LanguageServerConfigParser.NormalizePathWithRealTarget(csProjDir),
            LanguageServerPresets.ResolveEffectiveProjectRoot(workspace, csFile, ["*.csproj"]));

        // Wildcard *.slnx skips MyApp/ and matches dotnet/ solution directory.
        Assert.Equal(
            LanguageServerConfigParser.NormalizePathWithRealTarget(csSolutionDir),
            LanguageServerPresets.ResolveEffectiveProjectRoot(workspace, csFile, ["*.slnx", "*.sln"]));

        // Unmarked file stops at workspaceRoot and NEVER climbs into parentWithTrap!
        Assert.Equal(
            normWorkspace,
            LanguageServerPresets.ResolveEffectiveProjectRoot(workspace, unmarkedFile, ["tsconfig.json", "*.sln"]));

        // Document path outside workspaceRoot (direct or via ..) returns workspaceRoot, never outsideDir.
        Assert.Equal(
            normWorkspace,
            LanguageServerPresets.ResolveEffectiveProjectRoot(workspace, outsideFile, LanguageServerPresets.TypeScript.RootMarkers));
        Assert.Equal(
            normWorkspace,
            LanguageServerPresets.ResolveEffectiveProjectRoot(
                workspace,
                Path.Combine(workspace, "..", "..", "outside", "evil.ts"),
                LanguageServerPresets.TypeScript.RootMarkers));

        // Symlink inside workspace pointing outside workspace MUST NOT escape to outsideDir.
        if (!OperatingSystem.IsWindows())
        {
            var symlinkFile = Path.Combine(workspace, "escaped.ts");
            File.CreateSymbolicLink(symlinkFile, outsideFile);
            Assert.Equal(
                normWorkspace,
                LanguageServerPresets.ResolveEffectiveProjectRoot(workspace, symlinkFile, LanguageServerPresets.TypeScript.RootMarkers));
        }
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }
}
