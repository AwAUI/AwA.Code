using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Tests;

public sealed class ExtensionLocalizationTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("awacode-extension-localization-");

    internal const string ExtensionId = "sample.localization";
    internal const string Manifest = """
        {
          "publisher":"sample", "name":"localization", "version":"1.0.0",
          "displayName":"%name%", "description":"%description%",
          "engines":{"vscode":"^1.90.0"}, "main":"./extension.cjs", "l10n":"./l10n",
          "contributes":{
            "commands":[{"command":"sample.localization.inspect", "title":"%command%", "category":"%category%", "shortTitle":"%missing%"}],
            "submenus":[{"id":"sample.menu", "label":"%command%"}],
            "viewsContainers":{"activitybar":[{"id":"sample.sidebar", "title":"%name%", "icon":"icon.svg"}]},
            "views":{"sample.sidebar":[{"id":"sample.view", "name":"%command%", "contextualTitle":"%category%", "when":"%command%"}]},
            "configuration":{"title":"%name%", "properties":{
                "sample.localization.setting":{"type":"string", "default":"%command%", "markdownDescription":"%setting%"}
            }}
          }
        }
        """;
    internal const string SourceCatalog = """
        {"name":"Localization Sample", "description":"Source description", "command":"Inspect localization", "category":{"message":"Sample category","comment":["Shown in the palette"]}, "setting":"Source setting description"}
        """;
    internal const string ChineseCatalog = """
        {"name":"本地化样例", "command":"检查本地化", "setting":"设置说明", "description":42}
        """;
    internal const string RuntimeBundle = """
        {"Hello {0}":"你好 {0}", "Name: {name}/Person":"姓名：{name}", "Invalid runtime":false, "Blank runtime":""}
        """;
    internal const string ActivationScript = """
        const vscode = require('vscode');
        exports.activate = context => {
          context.subscriptions.push(vscode.commands.registerCommand('sample.localization.inspect', async () => {
            const pkg = context.extension.packageJSON;
            const rendered = vscode.l10n.t('Hello {0}', 'World');
            await vscode.window.showInformationMessage(rendered);
            return {
              language: vscode.env.language,
              command: pkg.contributes.commands[0],
              defaultValue: pkg.contributes.configuration.properties['sample.localization.setting'].default,
              description: pkg.contributes.configuration.properties['sample.localization.setting'].markdownDescription,
              when: pkg.contributes.views['sample.sidebar'][0].when,
              runtime: rendered,
              runtimeNamed: vscode.l10n.t({ message: 'Name: {name}', args: { name: 'Ada' }, comment: ['Person'] }),
              missing: vscode.l10n.t('Missing runtime {0}', 'World'),
              invalid: vscode.l10n.t('Invalid runtime'),
              blank: vscode.l10n.t('Blank runtime'),
              uri: vscode.l10n.uri?.toString() ?? null,
              hasBundle: !!vscode.l10n.bundle,
            };
          }));
        };
        """;

    [Fact]
    public void ManifestLookupUsesLocalizedParentAndDefaultButNeverTurnsAnUnknownTokenIntoAnEmptyString()
    {
        string root = WriteUnpackedSample("./l10n");
        File.WriteAllText(Path.Combine(root, "package.nls.zh-cn.json"), "not JSON");
        File.WriteAllText(Path.Combine(root, "package.nls.zh.json"), ChineseCatalog);
        var zh = ExtensionManifestLocalization.Read(root, "zh-CN");
        Assert.True(zh.HasTranslations);
        Assert.Equal("本地化样例", zh.Translate("%name%"));
        Assert.Equal("Source description", zh.Translate("%description%"));
        Assert.Equal("Sample category", zh.Translate("%category%"));
        Assert.Equal("%missing%", zh.Translate("%missing%"));
        Assert.Equal("before %name% after", zh.Translate("before %name% after"));
        Assert.Equal("Localization Sample", ExtensionManifestLocalization.Read(root, "en").Translate("%name%"));
    }

    [ExtensionLocalizationHostTheory]
    [InlineData("zh-CN", "valid", "zh-cn", "你好 World", "姓名：Ada", true)]
    [InlineData("en", "valid", "en", "Hello World", "Name: Ada", false)]
    [InlineData("zh-CN", "missing", "zh-cn", "Hello World", "Name: Ada", false)]
    [InlineData("zh-CN", "corrupt", "zh-cn", "Hello World", "Name: Ada", false)]
    [InlineData("zh-CN", "outside", "zh-cn", "Hello World", "Name: Ada", false)]
    public async Task HostUsesTheWorkbenchLocaleAndFallsBackWithoutRewritingManifestIdentity(
        string locale, string kind, string language, string rendered, string named, bool hasBundle)
    {
        string root = WriteUnpackedSample(kind == "outside" ? "../l10n" : "./l10n");
        if (kind != "missing")
        {
            var directory = Directory.CreateDirectory(Path.Combine(kind == "outside" ? temp.FullName : root, "l10n"));
            File.WriteAllText(Path.Combine(directory.FullName, "bundle.l10n.zh-cn.json"), kind == "corrupt" ? "[1]" : RuntimeBundle);
        }

        await using var client = CreateClient(locale, [root]);
        var messages = new ConcurrentQueue<ExtensionMessageRequest>();
        client.MessageRequestHandler = (req, _) => { messages.Enqueue(req); return Task.FromResult<int?>(null); };
        await client.StartAsync();
        var result = (await client.ExecuteCommandAsync("sample.localization.inspect")).Result;
        bool chinese = language == "zh-cn";
        var command = result.GetProperty("command");
        Assert.Equal(language, result.GetProperty("language").GetString());
        Assert.Equal("sample.localization.inspect", command.GetProperty("command").GetString());
        Assert.Equal(chinese ? "检查本地化" : "Inspect localization", command.GetProperty("title").GetString());
        Assert.Equal("Sample category", command.GetProperty("category").GetString());
        Assert.Equal("%missing%", command.GetProperty("shortTitle").GetString());
        Assert.Equal("%command%", result.GetProperty("defaultValue").GetString());
        Assert.Equal("%command%", result.GetProperty("when").GetString());
        Assert.Equal(chinese ? "设置说明" : "Source setting description", result.GetProperty("description").GetString());
        Assert.Equal(rendered, result.GetProperty("runtime").GetString());
        Assert.Equal(named, result.GetProperty("runtimeNamed").GetString());
        Assert.Equal("Missing runtime World", result.GetProperty("missing").GetString());
        Assert.Equal("Invalid runtime", result.GetProperty("invalid").GetString());
        Assert.Equal("Blank runtime", result.GetProperty("blank").GetString());
        Assert.Equal(hasBundle, result.GetProperty("hasBundle").GetBoolean());
        if (hasBundle)
            Assert.EndsWith("/l10n/bundle.l10n.zh-cn.json", result.GetProperty("uri").GetString(), StringComparison.Ordinal);
        else
            Assert.Equal(JsonValueKind.Null, result.GetProperty("uri").ValueKind);
        Assert.Equal(rendered, Assert.Single(messages).Message);
        var shutdown = await client.ShutdownAsync();
        Assert.Equal(0, shutdown.ExtHostExitCode);
        Assert.DoesNotContain("MainThreadLocalization.$fetchBundleContents", shutdown.UnsupportedMainThreadCalls);
        Assert.Equal(hasBundle, shutdown.ObservedMainThreadCalls.Contains("MainThreadLocalization.$fetchBundleContents", StringComparer.Ordinal));
    }

    [ExtensionLocalizationHostFact]
    public async Task BundlePathCannotFollowASymlinkOutsideTheExtension()
    {
        if (OperatingSystem.IsWindows()) // Windows project CI may not grant the symlink privilege.
            return;

        string root = WriteUnpackedSample("./l10n");
        string assets = Directory.CreateDirectory(Path.Combine(temp.FullName, "outside")).FullName;
        File.WriteAllText(Path.Combine(assets, "bundle.l10n.zh-cn.json"), RuntimeBundle);
        Directory.CreateSymbolicLink(Path.Combine(root, "l10n"), assets);

        await using var client = CreateClient("zh-CN", [root]);
        await client.StartAsync();
        var result = (await client.ExecuteCommandAsync("sample.localization.inspect")).Result;
        Assert.False(result.GetProperty("hasBundle").GetBoolean());
        Assert.Equal("Hello World", result.GetProperty("runtime").GetString());
        Assert.Equal(0, (await client.ShutdownAsync()).ExtHostExitCode);
    }

    [ExternalLocalizationVsixFact("AWACODE_YAML_LOCALIZATION_VSIX")]
    public async Task UnmodifiedYamlVsixLoadsItsPublishedChineseRuntimeBundleThroughCodeOss()
    {
        string path = Environment.GetEnvironmentVariable("AWACODE_YAML_LOCALIZATION_VSIX")!;
        using (var stream = File.OpenRead(path))
            Assert.Equal("2444cd02a7a401eb1528790e6073152d3cc3da5c7c4ddd08140a034d21168a08",
                Convert.ToHexStringLower(SHA256.HashData(stream)));
        using var manager = new LocalVsixExtensionManager(new VsixProfileOptions
        {
            ProfileDirectory = Path.Combine(temp.FullName, "yaml-profile"),
        });
        var installed = await manager.InstallAsync(path);
        Assert.True(installed.Succeeded, installed.FailureMessage);
        Assert.Equal("redhat.vscode-yaml", installed.Extension!.ExtensionId);
        Assert.Equal("1.20.0", installed.Extension.Version);

        // The companion requests activation through the public extension API. It does not patch the VSIX,
        // declare a runtime translation bundle of its own or execute any YAML document.
        string probe = Directory.CreateDirectory(Path.Combine(temp.FullName, "activate-probe")).FullName;
        File.WriteAllText(Path.Combine(probe, "package.json"), """
            {"publisher":"sample","name":"activate-yaml","version":"1.0.0","engines":{"vscode":"^1.90.0"},
             "main":"./probe.cjs","contributes":{"commands":[{"command":"sample.activateYaml","title":"Activate YAML"}]}}
            """);
        File.WriteAllText(Path.Combine(probe, "probe.cjs"), """
            const vscode = require('vscode');
            exports.activate = context => context.subscriptions.push(vscode.commands.registerCommand('sample.activateYaml', async () => {
              const extension = vscode.extensions.getExtension('redhat.vscode-yaml');
              await extension.activate();
              return { active: extension.isActive, language: vscode.env.language };
            }));
            """);
        await using var client = CreateClient("zh-CN", [installed.Extension.EntryDirectory, probe]);
        await client.StartAsync();
        var activated = (await client.ExecuteCommandAsync("sample.activateYaml")).Result;
        Assert.True(activated.GetProperty("active").GetBoolean());
        Assert.Equal("zh-cn", activated.GetProperty("language").GetString());
        var shutdown = await client.ShutdownAsync();
        Assert.Equal(0, shutdown.ExtHostExitCode);
        Assert.Contains("MainThreadLocalization.$fetchBundleContents", shutdown.ObservedMainThreadCalls);
        Assert.DoesNotContain("MainThreadLocalization.$fetchBundleContents", shutdown.UnsupportedMainThreadCalls);
    }

    internal static void WriteSampleVsix(string archivePath)
    {
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        Write("extension/package.json", Manifest);
        Write("extension/package.nls.json", SourceCatalog);
        Write("extension/package.nls.zh-cn.json", ChineseCatalog);
        Write("extension/extension.cjs", ActivationScript);
        Write("extension/l10n/bundle.l10n.zh-cn.json", RuntimeBundle);
        Write("extension/icon.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>");

        void Write(string name, string text)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }
    }

    private string WriteUnpackedSample(string l10nPath)
    {
        string root = Directory.CreateDirectory(Path.Combine(temp.FullName, "sample")).FullName;
        File.WriteAllText(Path.Combine(root, "package.json"), Manifest.Replace("./l10n", l10nPath, StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(root, "package.nls.json"), SourceCatalog);
        File.WriteAllText(Path.Combine(root, "package.nls.zh-cn.json"), ChineseCatalog);
        File.WriteAllText(Path.Combine(root, "extension.cjs"), ActivationScript);
        return root;
    }

    private ExtensionHostClient CreateClient(string locale, string[] paths)
    {
        var bundle = LocateHost();
        return new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = paths,
            UiLocale = locale,
            RequiredCapabilities = [.. ExtensionHostCapabilities.CoreV2, ExtensionHostCapabilities.ExtensionLocalization],
            WorkspaceFolder = temp.FullName,
            DataDirectory = Path.Combine(temp.FullName, "host-data"),
        });
    }

    internal static ExtensionHostBundleLocation LocateHost() => TryLocateHost(out var bundle) && bundle is not null
        ? bundle : throw new InvalidOperationException("Build the repository Code OSS host bundle or set AWACODE_EXTHOST_DIR.");

    internal static bool TryLocateHost(out ExtensionHostBundleLocation? bundle)
    {
        if (Environment.GetEnvironmentVariable("AWACODE_EXTHOST_DIR") is { Length: > 0 } directory)
            return ExtensionHostLocator.TryLocate(out bundle, directory);
        // Tests run outside the Desktop output; do not silently select a stale machine-wide build.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var stage = Path.Combine(dir.FullName, "src", "AwA.Code.ExtensionHost", "obj", "dist");
            if (ExtensionHostLocator.TryLocate(out bundle, stage))
                return true;
        }
        return ExtensionHostLocator.TryLocate(out bundle, Path.Combine(AppContext.BaseDirectory, "extension-host"));
    }

    internal const string MissingHost = "Build the repository Code OSS host bundle or set AWACODE_EXTHOST_DIR.";
    internal static bool AllowSkipMissingHost => Environment.GetEnvironmentVariable("AWACODE_RUN_REAL_HOST_TESTS") != "1";

    public void Dispose() => temp.Delete(recursive: true);
}

internal sealed class ExternalLocalizationVsixFactAttribute : FactAttribute
{
    public ExternalLocalizationVsixFactAttribute(string variable)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            Skip = $"Set {variable} to the pinned, unmodified Open VSX archive to run this acceptance check.";
    }
}

internal sealed class ExtensionLocalizationHostFactAttribute : FactAttribute
{
    public ExtensionLocalizationHostFactAttribute()
    {
        if (ExtensionLocalizationTests.AllowSkipMissingHost && !ExtensionLocalizationTests.TryLocateHost(out _))
            Skip = ExtensionLocalizationTests.MissingHost;
    }
}

internal sealed class ExtensionLocalizationHostTheoryAttribute : TheoryAttribute
{
    public ExtensionLocalizationHostTheoryAttribute()
    {
        if (ExtensionLocalizationTests.AllowSkipMissingHost && !ExtensionLocalizationTests.TryLocateHost(out _))
            Skip = ExtensionLocalizationTests.MissingHost;
    }
}
