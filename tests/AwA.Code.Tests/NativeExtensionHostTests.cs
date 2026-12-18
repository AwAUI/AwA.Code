using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using Sdk = AwA.Code.Extensibility;

namespace AwA.Code.Tests;

/// <summary>
/// Native (C# NativeAOT) extension host P1: <c>awa.nativeMain</c> manifest parsing, SDK protocol behavior, and the
/// <see cref="ExtensionHostClient"/> native launcher driving the real hello-native sample process.
/// </summary>
public sealed class NativeExtensionHostTests : IDisposable
{
    private const string SampleExtensionId = "awacode-samples.hello-native";
    private readonly VsixTestWorkspace workspace = new("awacode-native-ext-");

    public void Dispose() => workspace.Dispose();

    // ---------------------------------------------------------------- manifest

    [Fact]
    public async Task NativeOnlyExtensionInstallsWithResolvedExecutableAndExecuteBit()
    {
        var vsix = CreateNativeVsix("native-only.vsix", "\"dist/hello\"", ("extension/dist/hello", MachO(arm64: true)));
        using var manager = CreateManager("darwin-arm64");

        var install = await manager.InstallAsync(vsix, new VsixInstallOptions { EnableOnInstall = true });

        Assert.True(install.Succeeded, install.FailureMessage);
        var ext = install.Extension!;
        Assert.False(ext.HasNodeMainEntry);
        Assert.True(ext.HasNativeMainEntry);
        Assert.True(ext.CanActivateInNativeHost);
        Assert.False(ext.CanActivateInNodeHost);
        Assert.Equal(Path.Combine(Path.GetFullPath(ext.EntryDirectory), "dist", "hello"), ext.ResolvedNativeEntryPath);
        Assert.Equal("none", ext.Manifest.NativeMain!.DocumentSync);
        Assert.DoesNotContain(install.Snapshot.ActivatableNodeExtensions, e => e.ExtensionId == ext.ExtensionId);
        if (!OperatingSystem.IsWindows())
            Assert.True(File.GetUnixFileMode(ext.ResolvedNativeEntryPath!).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public async Task PerPlatformPathMapPicksHostPlatformAndKeepsNodeEntry()
    {
        var vsix = CreateNativeVsix(
            "dual.vsix",
            """{ "path": { "darwin-arm64": "dist/arm/hello", "darwin-x64": "dist/x64/hello" }, "protocol": 2, "documentSync": "none", "dev": { "command": "dotnet", "args": ["run"] } }""",
            ("extension/dist/arm/hello", MachO(arm64: true)),
            ("extension/dist/x64/hello", MachO(arm64: false)),
            ("extension/extension.cjs", "exports.activate = () => {};"u8.ToArray()),
            main: "./extension.cjs");
        using var manager = CreateManager("darwin-x64");

        var install = await manager.InstallAsync(vsix, new VsixInstallOptions { EnableOnInstall = true });

        Assert.True(install.Succeeded, install.FailureMessage);
        var ext = install.Extension!;
        Assert.True(ext.HasNodeMainEntry);
        Assert.EndsWith(Path.Combine("dist", "x64", "hello"), ext.ResolvedNativeEntryPath, StringComparison.Ordinal);
        var native = ext.Manifest.NativeMain!;
        Assert.Equal(2, native.Executables.Count);
        Assert.Equal("dotnet", native.DevCommand);
        Assert.Equal(["run"], native.DevArguments);
    }

    [Theory]
    [InlineData("\"dist/hello\"", "darwin-arm64")]
    [InlineData("""{ "path": { "darwin-arm64": "dist/hello" } }""", null)]
    public async Task WrongArchitectureBinaryIsRejectedAtInstall(string nativeMainJson, string? packageTargetPlatform)
    {
        var vsix = CreateNativeVsix("wrong-arch.vsix", nativeMainJson, [("extension/dist/hello", MachO(arm64: false))], main: null, packageTargetPlatform);
        using var manager = CreateManager("darwin-arm64");

        var install = await manager.InstallAsync(vsix, new VsixInstallOptions { EnableOnInstall = true });

        Assert.False(install.Succeeded);
        Assert.Null(manager.GetSnapshot().FindExtension("acme.native-demo"));
    }

    [Theory]
    [InlineData("\"dist/missing\"")]
    [InlineData("\"../escape\"")]
    [InlineData("\"/abs/hello\"")]
    [InlineData("""{ "path": "dist/hello", "protocol": 99 }""")]
    [InlineData("""{ "path": "dist/hello", "documentSync": "sometimes" }""")]
    [InlineData("""{ "protocol": 2 }""")]
    public async Task InvalidNativeMainIsRejectedAtInspection(string nativeMainJson)
    {
        var vsix = CreateNativeVsix("invalid.vsix", nativeMainJson, ("extension/dist/hello", MachO(arm64: true)));
        using var manager = CreateManager("darwin-arm64");

        var result = await manager.InspectVsixAsync(vsix);

        Assert.False(result.Succeeded);
        Assert.Contains("nativeMain", result.FailureMessage, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- SDK protocol (in-process)

    [Fact]
    public async Task SdkQuickPickCallbackPrecedesItemsEventAndCommandsAutoActivate()
    {
        await using var harness = await SdkHarness.StartAsync(() => new QuickPickProbeExtension());

        var init = await harness.RequestAsync("initialize", w =>
        {
            w.WriteNumber("clientProtocolVersion", 2);
            w.WriteNumber("generation", 7);
            w.WriteStartArray("requiredCapabilities");
            w.WriteStringValue("explicitActivation");
            w.WriteEndArray();
            w.WriteStartArray("extensionPaths");
            w.WriteStringValue(harness.ExtensionDirectory);
            w.WriteEndArray();
        });
        Assert.Equal("native", init.GetProperty("hostKind").GetString());
        Assert.Contains("explicitActivation", init.GetProperty("capabilities").EnumerateArray().Select(static c => c.GetString()));

        // Not activated yet: executeCommand activates with onCommand:<id>, which registers the command first.
        var execute = harness.SendRequest("executeCommand", w =>
        {
            w.WriteString("command", "probe.pick");
            w.WriteStartArray("args");
            w.WriteEndArray();
        });

        var callback = await harness.NextAsync(m => m.GetProperty("kind").GetString() == "callback");
        Assert.Equal("showQuickPick", callback.GetProperty("method").GetString());
        int instance = callback.GetProperty("params").GetProperty("instance").GetInt32();

        var items = await harness.NextAsync(m => m.GetProperty("kind").GetString() == "event" && m.GetProperty("event").GetString() == "quickPickItems");
        // Wire order: the callback must precede its items event, or AwA.Code would drop the items for an unknown instance.
        Assert.True(
            harness.Seen.FindIndex(m => m.GetRawText() == callback.GetRawText()) <
            harness.Seen.FindIndex(m => m.GetRawText() == items.GetRawText()));
        var itemParams = items.GetProperty("params");
        Assert.Equal(instance, itemParams.GetProperty("instance").GetInt32());
        var second = itemParams.GetProperty("items")[1];
        Assert.Equal("beta", second.GetProperty("label").GetString());

        harness.SendCallbackResponse(callback.GetProperty("id").GetInt32(), w =>
        {
            w.WriteBoolean("accepted", true);
            w.WriteNumber("selectedHandle", second.GetProperty("handle").GetInt32());
        });

        var result = await execute;
        Assert.Equal("beta|onCommand:probe.pick", result.GetProperty("result").GetString());
        Assert.Contains(harness.Seen, m => m.GetProperty("kind").GetString() == "event" &&
            m.GetProperty("event").GetString() == "commandRegistered");

        await harness.RequestAsync("shutdown", static _ => { });
    }

    [Fact]
    public async Task SdkRejectsUnknownMethodAndRequestsBeforeInitialize()
    {
        await using var harness = await SdkHarness.StartAsync(() => new QuickPickProbeExtension());

        var early = await harness.RequestRawAsync("activate", static w => w.WriteString("reason", "*"));
        Assert.False(early.GetProperty("ok").GetBoolean());
        Assert.Equal("NOT_INITIALIZED", early.GetProperty("error").GetProperty("code").GetString());

        await harness.RequestAsync("initialize", w => w.WriteNumber("clientProtocolVersion", 2));
        var unknown = await harness.RequestRawAsync("treeView/getChildren", static _ => { });
        Assert.False(unknown.GetProperty("ok").GetBoolean());
        Assert.Equal("UNSUPPORTED_METHOD", unknown.GetProperty("error").GetProperty("code").GetString());

        await harness.RequestAsync("shutdown", static _ => { });
    }

    // ---------------------------------------------------------------- ExtensionHostClient + real process

    [Fact]
    public async Task ClientDrivesSampleNativeProcessEndToEnd()
    {
        var sample = LocateSampleBuild();
        var statusEntries = new List<ExtensionStatusBarEntry>();
        var outputs = new List<ExtensionOutputChannelUpdate>();
        ExtensionMessageRequest? message = null;

        var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            Native = new NativeExtensionHostLaunch(SampleExtensionId, sample.Executable, [], sample.ExtensionDirectory, IsDevelopment: false),
            ExtensionPaths = [sample.ExtensionDirectory],
            RequiredCapabilities = ExtensionHostCapabilities.NativeRequired,
            DataDirectory = workspace.PathInRoot("native-data"),
            StartupTimeout = TimeSpan.FromSeconds(30),
            IsWorkspaceTrusted = true,
        });
        client.StatusBarEntryChanged += e => { lock (statusEntries) statusEntries.Add(e); };
        client.OutputChannelUpdated += u => { lock (outputs) outputs.Add(u); };
        client.MessageRequestHandler = (req, _) =>
        {
            message = req;
            return Task.FromResult<int?>(req.Actions.First(a => a.Title == "Dismiss").Handle);
        };

        int pid;
        await using (client)
        {
            var info = await client.StartAsync();
            pid = info.HostPid;
            Assert.Equal(ExtensionHostKind.Native, info.HostKind);
            Assert.Equal(ExtensionHostKind.Native, client.HostKind);
            Assert.False(string.IsNullOrEmpty(info.SdkVersion));

            var registered = await client.ActivateAsync("onStartupFinished");
            Assert.Contains("helloNative.echo", registered);
            Assert.Contains("helloNative.pickColor", registered);

            var echo = await client.ExecuteCommandAsync("helloNative.echo", [42, "two"]);
            Assert.Equal(42, echo.Result.GetProperty("args")[0].GetInt32());
            Assert.Equal("two", echo.Result.GetProperty("args")[1].GetString());
            Assert.Equal("onStartupFinished", echo.Result.GetProperty("activationReason").GetString());
            Assert.Equal(SampleExtensionId, echo.Result.GetProperty("extensionId").GetString());

            await client.ExecuteCommandAsync("helloNative.sayHello");
            Assert.NotNull(message);
            Assert.Equal(ExtensionMessageSeverity.Info, message!.Severity);
            Assert.Contains("NativeAOT", message.Message, StringComparison.Ordinal);

            lock (statusEntries)
            {
                var entry = Assert.Single(statusEntries.Where(static e => e.EntryId == SampleExtensionId + ".hello").Take(1));
                Assert.Equal("helloNative.pickColor", entry.CommandId);
                Assert.Equal(ExtensionStatusBarAlignment.Right, entry.Alignment);
            }
            lock (outputs)
            {
                Assert.Contains(outputs, static u => u.Kind == "register" && u.Label == "Hello Native");
                Assert.Contains(outputs, static u => u.Kind == "append" && (u.Content ?? "").Contains("sayHello → Dismiss", StringComparison.Ordinal));
            }
        }

        Assert.False(client.IsConnected);
        AssertProcessExited(pid);
    }

    [Fact]
    public async Task ClientRejectsNodeBridgeThatClaimsNativeKind()
    {
        // A native launch whose process reports hostKind "node" must fail the handshake (HOST_KIND_MISMATCH).
        var script = workspace.PathInRoot("fake-host.sh");
        if (OperatingSystem.IsWindows())
            return;
        File.WriteAllText(script,
            "#!/bin/sh\nread line\n" +
            "id=$(printf '%s' \"$line\" | sed -E 's/.*\"id\":([0-9]+).*/\\1/')\n" +
            "gen=$(printf '%s' \"$line\" | sed -E 's/.*\"generation\":([0-9]+).*/\\1/')\n" +
            "printf '{\"kind\":\"response\",\"generation\":%s,\"id\":%s,\"ok\":true,\"result\":{\"protocolVersion\":2,\"generation\":%s,\"hostKind\":\"node\",\"capabilities\":[\"bidirectionalCallbacks\",\"commandLifecycleEvents\",\"requestCancellation\",\"explicitActivation\"],\"hostPid\":1,\"bridgePid\":1,\"commit\":\"x\",\"version\":\"x\",\"nodeVersion\":\"\",\"nodeModulesAbi\":\"\",\"proxyIdentifierCount\":0,\"observedMainThreadCalls\":[],\"unsupportedMainThreadCalls\":[]}}\\n' \"$gen\" \"$id\" \"$gen\"\n" +
            "sleep 5\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            Native = new NativeExtensionHostLaunch("acme.fake", script, [], workspace.Root.FullName, IsDevelopment: false),
            RequiredCapabilities = ExtensionHostCapabilities.NativeRequired,
            StartupTimeout = TimeSpan.FromSeconds(10),
        });

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.StartAsync());
        Assert.Contains("HOST_KIND_MISMATCH", ex.ToString(), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- helpers

    internal sealed record SampleBuild(string ExtensionDirectory, string Executable, string OutputDirectory);

    /// <summary>
    /// Locates the hello-native sample build (built through the test project's non-referencing ProjectReference).
    /// The sample's package.json directory doubles as the extension directory.
    /// </summary>
    internal static SampleBuild LocateSampleBuild()
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string tfm = baseDir.Name;
        string configuration = baseDir.Parent!.Name;
        var repo = baseDir;
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "AwA.Code.slnx")))
            repo = repo.Parent;
        Assert.NotNull(repo);

        var sampleDir = Path.Combine(repo!.FullName, "samples", "native-extensions", "hello-native");
        var outDir = Path.Combine(sampleDir, "bin", configuration, tfm);
        var exe = Path.Combine(outDir, OperatingSystem.IsWindows() ? "hello-native.exe" : "hello-native");
        Assert.True(File.Exists(exe), $"hello-native sample build not found at {exe}.");
        return new SampleBuild(sampleDir, exe, outDir);
    }

    internal static void AssertProcessExited(int pid)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited)
                    return;
            }
            catch (ArgumentException)
            {
                return;
            }
            Thread.Sleep(50);
        }
        Assert.Fail($"Native extension host process {pid} is still running.");
    }

    private LocalVsixExtensionManager CreateManager(string targetPlatform) =>
        new(new VsixProfileOptions
        {
            ProfileDirectory = workspace.CreateProfileDirectory($"profile-{Guid.NewGuid():N}"),
            HostEnvironment = new VsixHostEnvironment { VscodeVersion = "1.150.0", TargetPlatform = targetPlatform },
        });

    private string CreateNativeVsix(string fileName, string nativeMainJson, params (string Entry, byte[] Bytes)[] files) =>
        CreateNativeVsix(fileName, nativeMainJson, files, main: null);

    private string CreateNativeVsix(string fileName, string nativeMainJson, (string, byte[]) f1, (string, byte[]) f2, (string, byte[]) f3, string main) =>
        CreateNativeVsix(fileName, nativeMainJson, [f1, f2, f3], main);

    private string CreateNativeVsix(
        string fileName,
        string nativeMainJson,
        IReadOnlyList<(string Entry, byte[] Bytes)> files,
        string? main,
        string? targetPlatform = null)
    {
        string mainProp = (main is null ? "" : $"\"main\": \"{main}\",") +
                          (targetPlatform is null ? "" : $"\"targetPlatform\": \"{targetPlatform}\",");
        string packageJson = $$"""
            {
              "publisher": "acme",
              "name": "native-demo",
              "version": "1.0.0",
              "engines": { "vscode": "^1.90.0" },
              {{mainProp}}
              "activationEvents": ["onCommand:acme.hello"],
              "awa": { "nativeMain": {{nativeMainJson}} },
              "contributes": { "commands": [ { "command": "acme.hello", "title": "Hello" } ] }
            }
            """;
        return workspace.CreateRawZip(fileName, zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", packageJson);
            foreach (var (entry, bytes) in files)
                VsixTestWorkspace.WriteBinaryEntry(zip, entry, bytes);
        });
    }

    /// <summary>Minimal 64-bit Mach-O header (enough for the platform check, not runnable).</summary>
    internal static byte[] MachO(bool arm64)
    {
        var bytes = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0xFEEDFACF);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), arm64 ? 0x0100000Cu : 0x01000007u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), 2); // MH_EXECUTE
        return bytes;
    }

    /// <summary>Test extension: a command that shows a two-item QuickPick and returns "label|activationReason".</summary>
    private sealed class QuickPickProbeExtension : Sdk.IAwaExtension
    {
        public Task ActivateAsync(Sdk.ExtensionContext context, CancellationToken cancellation)
        {
            context.Commands.Register("probe.pick", async (Sdk.CommandArgs _, CancellationToken ct) =>
            {
                var picked = await context.Window.ShowQuickPickAsync(["alpha", "beta"], new Sdk.QuickPickOptions { Title = "probe" }, ct);
                return (JsonNode?)JsonValue.Create($"{picked}|{context.ActivationReason}");
            });
            return Task.CompletedTask;
        }
    }

    /// <summary>Runs <see cref="Sdk.NativeHostRuntime"/> in-process over anonymous pipes and records every frame it writes.</summary>
    private sealed class SdkHarness : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream toHost;
        private readonly AnonymousPipeClientStream hostIn;
        private readonly AnonymousPipeServerStream fromHost;
        private readonly AnonymousPipeClientStream hostOut;
        private readonly StreamWriter writer;
        private readonly StreamReader reader;
        private readonly Task<int> run;
        private readonly List<JsonElement> pending = [];
        private readonly Thread pump;
        private TaskCompletionSource frameArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool pumpEnded;
        private int nextId;

        private SdkHarness(Func<Sdk.IAwaExtension> factory, string extensionDirectory)
        {
            ExtensionDirectory = extensionDirectory;
            toHost = new AnonymousPipeServerStream(PipeDirection.Out);
            hostIn = new AnonymousPipeClientStream(PipeDirection.In, toHost.ClientSafePipeHandle);
            fromHost = new AnonymousPipeServerStream(PipeDirection.In);
            hostOut = new AnonymousPipeClientStream(PipeDirection.Out, fromHost.ClientSafePipeHandle);
            writer = new StreamWriter(toHost, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            reader = new StreamReader(fromHost, new UTF8Encoding(false));

            var connection = new Sdk.HostConnection(hostOut, new StreamReader(hostIn, new UTF8Encoding(false)));
            var runtime = new Sdk.NativeHostRuntime(connection, factory);
            run = Task.Run(runtime.RunAsync);
            pump = new Thread(Pump) { IsBackground = true, Name = "native-sdk-test-pump" };
            pump.Start();
        }

        public string ExtensionDirectory { get; }
        public List<JsonElement> Seen { get; } = [];

        public static Task<SdkHarness> StartAsync(Func<Sdk.IAwaExtension> factory)
        {
            var dir = Directory.CreateTempSubdirectory("awacode-native-sdk-").FullName;
            File.WriteAllText(Path.Combine(dir, "package.json"), """{ "publisher": "probe", "name": "sdk", "version": "1.0.0" }""");
            return Task.FromResult(new SdkHarness(factory, dir));
        }

        public Task<JsonElement> SendRequest(string method, Action<Utf8JsonWriter> writeParams)
        {
            int id = Interlocked.Increment(ref nextId);
            Write(w =>
            {
                w.WriteString("kind", "request");
                w.WriteNumber("generation", 7);
                w.WriteNumber("id", id);
                w.WriteString("method", method);
                w.WriteStartObject("params");
                writeParams(w);
                w.WriteEndObject();
            });
            return AwaitResultAsync(id);
        }

        private async Task<JsonElement> AwaitResultAsync(int id)
        {
            var response = await NextAsync(m => m.GetProperty("kind").GetString() == "response" && m.GetProperty("id").GetInt32() == id);
            Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
            return response.TryGetProperty("result", out var result) ? result : default;
        }

        public Task<JsonElement> RequestAsync(string method, Action<Utf8JsonWriter> writeParams) =>
            SendRequest(method, writeParams).WaitAsync(TimeSpan.FromSeconds(10));

        public async Task<JsonElement> RequestRawAsync(string method, Action<Utf8JsonWriter> writeParams)
        {
            int id = Interlocked.Increment(ref nextId);
            Write(w =>
            {
                w.WriteString("kind", "request");
                w.WriteNumber("generation", 7);
                w.WriteNumber("id", id);
                w.WriteString("method", method);
                w.WriteStartObject("params");
                writeParams(w);
                w.WriteEndObject();
            });
            return await NextAsync(m => m.GetProperty("kind").GetString() == "response" && m.GetProperty("id").GetInt32() == id);
        }

        public void SendCallbackResponse(int id, Action<Utf8JsonWriter> writeResult) =>
            Write(w =>
            {
                w.WriteString("kind", "callbackResponse");
                w.WriteNumber("generation", 7);
                w.WriteNumber("id", id);
                w.WriteBoolean("ok", true);
                w.WriteStartObject("result");
                writeResult(w);
                w.WriteEndObject();
            });

        /// <summary>Returns the first frame (in wire order) matching <paramref name="predicate"/> that was not consumed yet.</summary>
        public async Task<JsonElement> NextAsync(Func<JsonElement, bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (true)
            {
                Task changed;
                lock (pending)
                {
                    int index = pending.FindIndex(m => predicate(m));
                    if (index >= 0)
                    {
                        var match = pending[index];
                        pending.RemoveAt(index);
                        return match;
                    }
                    if (pumpEnded)
                        throw new EndOfStreamException("Native host closed its output.");
                    changed = frameArrived.Task;
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("Timed out waiting for a native host frame.");
                await changed.WaitAsync(remaining);
            }
        }

        /// <summary>Single reader: moves every frame the host writes into <see cref="pending"/>.</summary>
        private void Pump()
        {
            try
            {
                while (reader.ReadLine() is { } line)
                {
                    var element = JsonDocument.Parse(line).RootElement.Clone();
                    lock (pending)
                    {
                        pending.Add(element);
                        Seen.Add(element);
                        frameArrived.TrySetResult();
                        frameArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
            }
            catch (IOException)
            {
            }
            finally
            {
                lock (pending)
                {
                    pumpEnded = true;
                    frameArrived.TrySetResult();
                }
            }
        }

        private void Write(Action<Utf8JsonWriter> body)
        {
            var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                body(w);
                w.WriteEndObject();
            }
            lock (writer)
                writer.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
        }

        public async ValueTask DisposeAsync()
        {
            try { toHost.Dispose(); } catch { }
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            hostIn.Dispose();
            hostOut.Dispose();
            pump.Join(TimeSpan.FromSeconds(5));
            fromHost.Dispose();
            try { Directory.Delete(ExtensionDirectory, recursive: true); } catch { }
        }
    }
}
