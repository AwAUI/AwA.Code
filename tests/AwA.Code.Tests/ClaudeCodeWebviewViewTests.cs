using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwA.Code.Core;
using AwA.Code.Desktop;
using AwAUI.WebView;

namespace AwA.Code.Tests;

internal sealed class ClaudeCodeExtensionFactAttribute : FactAttribute
{
    public ClaudeCodeExtensionFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWACODE_CLAUDE_CODE_EXTENSION_DIR")))
            Skip = "Set AWACODE_CLAUDE_CODE_EXTENSION_DIR to the extracted 'extension' folder of an anthropic.claude-code VSIX.";
        else if (!ExtensionHostLocator.TryLocate(out _))
            Skip = "Real Extension Host bundle not present.";
    }
}

/// <summary>
/// Issue #15: the Claude Code Sessions view showed "Unable to load the extension view.".
/// Drives the real extension through resolveWebviewView and serves the page it returns,
/// i.e. everything up to the native WebView engine.
/// </summary>
[Trait("Category", "RealExtensionHost")]
public sealed class ClaudeCodeWebviewViewTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-claude-code-");

    public void Dispose()
    {
        try { tempRoot.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [ClaudeCodeExtensionFact]
    public async Task SessionsViewResolvesAndEveryReferencedAssetIsServed()
    {
        string extension = Path.GetFullPath(Environment.GetEnvironmentVariable("AWACODE_CLAUDE_CODE_EXTENSION_DIR")!);
        var bundle = ExtensionHostLocator.LocateOrThrow();
        var workspace = tempRoot.CreateSubdirectory("workspace").FullName;
        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath, ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extension], WorkspaceFolder = workspace,
            DataDirectory = Path.Combine(tempRoot.FullName, "data"),
        });
        var changes = new ConcurrentQueue<JsonElement>();
        client.WebviewChanged += change => changes.Enqueue(change.Clone());
        Assert.True((await client.StartAsync()).SupportsCapability(ExtensionHostCapabilities.Webviews));

        var handle = Guid.NewGuid().ToString("D");
        await client.SendWebviewActionAsync(handle, "resolve", writer =>
        {
            writer.WriteString("viewType", "claudeVSCodeSessionsList");
            writer.WriteString("title", "Sessions");
        });
        JsonElement Last(string action) => changes.Last(x =>
            x.GetProperty("handle").GetString() == handle && x.GetProperty("action").GetString() == action);
        await WaitUntilAsync(() => changes.Any(x => x.GetProperty("handle").GetString() == handle &&
            x.GetProperty("action").GetString() == "html"), 60000);

        Assert.Equal("claudeVSCodeSessionsList", Last("view").GetProperty("viewType").GetString());
        var options = changes.LastOrDefault(x => x.GetProperty("handle").GetString() == handle &&
            x.GetProperty("action").GetString() == "options");
        Assert.Equal(JsonValueKind.Object, options.ValueKind);
        Assert.True(options.GetProperty("scripts").GetBoolean());
        string[] roots = [.. options.GetProperty("roots").EnumerateArray().Select(x => x.GetString()!)];
        Assert.Contains(Path.Combine(extension, "webview"), roots);

        string html = Last("html").GetProperty("html").GetString()!;
        var resources = new WebviewResources(handle, html, roots);
        var document = await resources.HandleAsync(new WebResourceRequest(resources.Document, isMainFrame: true), default);
        using (document!.Content)
            Assert.Equal(200, document.StatusCode);

        string origin = resources.Document.GetLeftPart(UriPartial.Authority);
        Assert.Contains("'self' " + origin, html);
        var assets = Regex.Matches(html, Regex.Escape(origin) + "/file/[^\"'\\s)]+")
            .Select(m => new Uri(System.Net.WebUtility.HtmlDecode(m.Value))).Distinct().ToArray();
        Assert.Contains(assets, uri => uri.AbsolutePath.EndsWith("/webview/index.js", StringComparison.Ordinal));
        foreach (var asset in assets)
        {
            var response = await resources.HandleAsync(new WebResourceRequest(asset), default);
            using (response!.Content)
            {
                Assert.True(response.StatusCode == 200, $"{asset} -> {response.StatusCode}");
                Assert.True(response.Content.Length > 0, asset.ToString());
            }
        }

        await client.SendWebviewActionAsync(handle, "dispose");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the Claude Code webview view.");
            await Task.Delay(50);
        }
    }
}
