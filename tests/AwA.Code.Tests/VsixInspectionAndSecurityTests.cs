using System.Text;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Tests;

public sealed class VsixInspectionAndSecurityTests : IDisposable
{
    private readonly VsixTestWorkspace workspace = new("awacode-vsix-sec-");

    [Fact]
    public void SemVerAndVsCodeEngineRangesEvaluateAccurately()
    {
        Assert.True(SemVer.TryParse("1.150.0", out var v1150));
        Assert.True(SemVer.TryParse("1.150.0-insider.1", out var vInsider));
        Assert.True(v1150.CompareTo(vInsider) > 0);
        Assert.False(SemVer.TryParse("01.2.3", out _));
        Assert.False(SemVer.TryParse("1.2", out _));

        Assert.True(VsCodeEngineRange.TryParse("^1.150.0", out var caret));
        Assert.True(caret!.IsSatisfiedBy(v1150));
        Assert.True(caret.IsSatisfiedBy(new SemVer(1, 199, 5)));
        Assert.False(caret.IsSatisfiedBy(new SemVer(1, 149, 9)));
        Assert.False(caret.IsSatisfiedBy(new SemVer(2, 0, 0)));

        Assert.True(VsCodeEngineRange.TryParse("~1.150.0", out var tilde));
        Assert.True(tilde!.IsSatisfiedBy(new SemVer(1, 150, 9)));
        Assert.False(tilde.IsSatisfiedBy(new SemVer(1, 151, 0)));

        Assert.True(VsCodeEngineRange.TryParse(">=1.140.0 <1.151.0", out var compound));
        Assert.True(compound!.IsSatisfiedBy(v1150));
        Assert.False(compound.IsSatisfiedBy(new SemVer(1, 151, 0)));

        Assert.True(VsCodeEngineRange.TryParse("^1.140.0 || ^1.150.0", out var orRange));
        Assert.True(orRange!.IsSatisfiedBy(v1150));

        Assert.True(VsCodeEngineRange.TryParse("1.145.0 - 1.150.0", out var hyphen));
        Assert.True(hyphen!.IsSatisfiedBy(v1150));
        Assert.False(hyphen.IsSatisfiedBy(new SemVer(1, 150, 1)));

        Assert.True(VsCodeEngineRange.TryParse("*", out var any));
        Assert.True(any!.IsSatisfiedBy(v1150));

        Assert.False(VsCodeEngineRange.TryParse("not-a-range", out _));
        Assert.False(VsCodeEngineRange.TryParse(">=", out _));
    }

    [Fact]
    public async Task InspectParsesRealVsixManifestCommandsHashAndCompatibility()
    {
        var vsixPath = workspace.CreateStandardVsix(
            "demo.vsix",
            publisher: "AwACodeCompat",
            name: "Contract-Probe",
            version: "1.2.3",
            engineVscode: "^1.150.0",
            displayName: "Contract Probe Display",
            main: "./extension.cjs",
            targetPlatform: "darwin-arm64",
            commands:
            [
                ("awacodecompat.echo", "Echo contract probe", "AwA.Code"),
                ("awacodecompat.ping", "Ping probe", null),
            ],
            extensionDependencies: ["Acme.Core"],
            extensionPack: ["Acme.OptionalPack"]);

        using var manager = CreateManager(targetPlatform: "darwin-arm64", vscodeVersion: "1.150.0");
        var result = await manager.InspectVsixAsync(vsixPath);

        Assert.True(result.Succeeded, result.FailureMessage);
        Assert.Equal(VsixFailureCode.None, result.FailureCode);
        Assert.Equal(VsixTestWorkspace.ComputeFileSha256(vsixPath), result.PackageSha256);
        Assert.True(result.IsCompatibleWithHost);
        Assert.Empty(result.CompatibilityIssues);
        Assert.NotNull(result.Metrics);
        Assert.True(result.Metrics.EntryCount >= 4);
        Assert.NotNull(result.Manifest);

        var m = result.Manifest;
        Assert.Equal("awacodecompat.contract-probe", m.ExtensionId);
        Assert.Equal("AwACodeCompat", m.Publisher);
        Assert.Equal("Contract-Probe", m.Name);
        Assert.Equal("1.2.3", m.Version);
        Assert.Equal("Contract Probe Display", m.DisplayName);
        Assert.Equal("darwin-arm64", m.TargetPlatform);
        Assert.Equal("./extension.cjs", m.Main);
        Assert.Equal(ExtensionEntryPointKind.NodeMain, m.EntryPointKind);
        Assert.True(m.HasVsixManifest);
        Assert.Equal(["acme.core"], m.ExtensionDependencies);
        Assert.Equal(["acme.optionalpack"], m.ExtensionPack);
        Assert.Equal(2, m.Commands.Count);
        Assert.Equal("awacodecompat.echo", m.Commands[0].CommandId);
        Assert.Equal("AwA.Code: Echo contract probe", m.Commands[0].QualifiedTitle);
        Assert.Equal("awacodecompat.contract-probe", m.Commands[0].ExtensionId);
    }

    [Fact]
    public async Task InspectDetectsVsixManifestMismatchAndProhibitsXxeDtd()
    {
        var mismatchVsix = workspace.CreateStandardVsix(
            "mismatch.vsix",
            publisher: "Acme",
            name: "Demo",
            version: "1.0.0",
            vsixManifestOverrideXml:
            """
            <?xml version="1.0" encoding="utf-8"?>
            <PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
              <Metadata>
                <Identity Language="en-US" Id="Demo" Version="9.9.9" Publisher="Acme" />
              </Metadata>
            </PackageManifest>
            """);

        var xxeVsix = workspace.CreateStandardVsix(
            "xxe.vsix",
            publisher: "Acme",
            name: "Demo",
            version: "1.0.0",
            vsixManifestOverrideXml:
            """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE foo [ <!ENTITY xxe SYSTEM "file:///etc/passwd"> ]>
            <PackageManifest Version="2.0.0">
              <Metadata><Identity Id="Demo" Version="1.0.0" Publisher="Acme" /></Metadata>
            </PackageManifest>
            """);

        using var manager = CreateManager();

        var mismatch = await manager.InspectVsixAsync(mismatchVsix);
        Assert.False(mismatch.Succeeded);
        Assert.Equal(VsixFailureCode.VsixManifestMismatch, mismatch.FailureCode);

        var xxe = await manager.InspectVsixAsync(xxeVsix);
        Assert.False(xxe.Succeeded);
        Assert.Equal(VsixFailureCode.InvalidVsixManifest, xxe.FailureCode);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("extension/../../escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData(@"extension\..\..\escape.txt")]
    [InlineData("C:/windows/evil.dll")]
    public async Task SecurityRejectsPathTraversalEntries(string maliciousEntryPath)
    {
        var vsixPath = workspace.CreateRawZip($"traversal-{Guid.NewGuid():N}.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "evil"));
            VsixTestWorkspace.WriteTextEntry(zip, maliciousEntryPath, "pwned");
        });

        using var manager = CreateManager();
        var inspect = await manager.InspectVsixAsync(vsixPath);
        Assert.False(inspect.Succeeded);
        Assert.Equal(VsixFailureCode.PathTraversalDetected, inspect.FailureCode);

        var install = await manager.InstallAsync(vsixPath);
        Assert.False(install.Succeeded);
        Assert.Equal(VsixFailureCode.PathTraversalDetected, install.FailureCode);
        Assert.Empty(manager.GetSnapshot().Extensions);
    }

    [Fact]
    public async Task SecurityRejectsUnixSymlinkSpecialDeviceAndWindowsReparseEntries()
    {
        // POSIX symlink: S_IFLNK (0xA000) | 0777 => 0xA1FF in upper 16 bits.
        var symlinkVsix = workspace.CreateRawZip("symlink.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "sym"));
            VsixTestWorkspace.WriteTextEntry(zip, "extension/link.js", "/etc/passwd", externalAttributes: 0xA1FF << 16);
        });

        // POSIX FIFO: S_IFIFO (0x1000) | 0644 => 0x11A4 in upper 16 bits.
        var fifoVsix = workspace.CreateRawZip("fifo.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "fifo"));
            VsixTestWorkspace.WriteTextEntry(zip, "extension/pipe", string.Empty, externalAttributes: 0x11A4 << 16);
        });

        // Windows ReparsePoint attribute: 0x0400 in lower 16 bits.
        var reparseVsix = workspace.CreateRawZip("reparse.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "reparse"));
            VsixTestWorkspace.WriteTextEntry(zip, "extension/junction.js", "target", externalAttributes: 0x0400);
        });

        using var manager = CreateManager();

        foreach (var path in new[] { symlinkVsix, fifoVsix, reparseVsix })
        {
            var res = await manager.InstallAsync(path);
            Assert.False(res.Succeeded);
            Assert.Equal(VsixFailureCode.SymlinkOrSpecialEntryDetected, res.FailureCode);
        }
    }

    [Fact]
    public async Task SecurityRejectsDuplicateCaseConflictingAndFileDirectoryCollidingEntries()
    {
        var exactDupVsix = workspace.CreateRawZip("exact-dup.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "dup1"));
            VsixTestWorkspace.WriteTextEntry(zip, "extension/a.txt", "first");
            VsixTestWorkspace.WriteTextEntry(zip, "extension/a.txt", "second");
        });

        var caseCollisionVsix = workspace.CreateRawZip("case-dup.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "dup2"));
            VsixTestWorkspace.WriteTextEntry(zip, "extension/Readme.md", "upper");
            VsixTestWorkspace.WriteTextEntry(zip, "extension/readme.md", "lower");
        });

        var fileDirConflictVsix = workspace.CreateRawZip("file-dir-conflict.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "dup3"));
            VsixTestWorkspace.WriteTextEntry(zip, "extension/sub", "file");
            VsixTestWorkspace.WriteTextEntry(zip, "extension/sub/child.txt", "nested");
        });

        using var manager = CreateManager();
        foreach (var path in new[] { exactDupVsix, caseCollisionVsix, fileDirConflictVsix })
        {
            var res = await manager.InstallAsync(path);
            Assert.False(res.Succeeded);
            Assert.Equal(VsixFailureCode.DuplicateOrConflictingEntry, res.FailureCode);
        }
    }

    [Fact]
    public async Task SecurityEnforcesEntryCountActualTotalSizeAndArchiveSizeLimits()
    {
        var manyEntriesVsix = workspace.CreateRawZip("many.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "many"));
            for (int i = 0; i < 6; i++)
                VsixTestWorkspace.WriteTextEntry(zip, $"extension/f{i}.txt", "ok");
        });

        // Multiple highly compressible entries whose sum exceeds the extraction budget.
        var bigTotalVsix = workspace.CreateRawZip("big-total.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "total"));
            VsixTestWorkspace.WriteBinaryEntry(zip, "extension/a.bin", new byte[3000]);
            VsixTestWorkspace.WriteBinaryEntry(zip, "extension/b.bin", new byte[3000]);
            VsixTestWorkspace.WriteBinaryEntry(zip, "extension/c.bin", new byte[3000]);
        });

        using var countLimited = CreateManager(limits: new VsixSecurityLimits { MaxEntryCount = 5 });
        var countRes = await countLimited.InstallAsync(manyEntriesVsix);
        Assert.False(countRes.Succeeded);
        Assert.Equal(VsixFailureCode.TooManyEntries, countRes.FailureCode);

        using var totalSizeLimited = CreateManager(limits: new VsixSecurityLimits { MaxTotalUncompressedBytes = 7000 });
        var totalRes = await totalSizeLimited.InstallAsync(bigTotalVsix);
        Assert.False(totalRes.Succeeded);
        Assert.Equal(VsixFailureCode.TotalUncompressedSizeExceeded, totalRes.FailureCode);
        Assert.Contains("total decompressed size", totalRes.FailureMessage);

        using var archiveSizeLimited = CreateManager(limits: new VsixSecurityLimits { MaxArchiveBytes = 100 });
        var archiveRes = await archiveSizeLimited.InstallAsync(bigTotalVsix);
        Assert.False(archiveRes.Succeeded);
        Assert.Equal(VsixFailureCode.ArchiveTooLarge, archiveRes.FailureCode);
    }

    [Fact]
    public async Task DefaultLimitsAcceptLargeRealWorldEntryCountAndStayAlignedWithOpenVsx()
    {
        var defaults = new VsixSecurityLimits();
        Assert.Equal(OpenVsxRegistryOptions.DefaultMaxPackageBytes, defaults.MaxArchiveBytes);
        Assert.True(defaults.MaxEntryCount >= 50_000);
        Assert.Equal(2L * 1024 * 1024 * 1024, defaults.MaxTotalUncompressedBytes);

        var realWorldSizedVsix = workspace.CreateRawZip("many-icons.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "iconpack"));
            for (int i = 0; i < 6_500; i++)
                VsixTestWorkspace.WriteTextEntry(zip, $"extension/icons/icon-{i}.svg", "<svg/>");
        });

        using var manager = CreateManager();
        var inspection = await manager.InspectVsixAsync(realWorldSizedVsix);
        Assert.True(inspection.Succeeded, inspection.FailureMessage);
        Assert.Equal(6_501, inspection.Metrics!.EntryCount);
    }

    [Fact]
    public async Task DefaultLimitsInstallVsixWithFileLargerThanFormerEntryLimit()
    {
        const int nativeBinarySize = 513 * 1024 * 1024;
        var vsixPath = workspace.CreateRawZip("native-tool.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "native-tool"));
            using var stream = zip.CreateEntry("extension/resources/native-binary/tool").Open();
            var buffer = new byte[64 * 1024];
            int remaining = nativeBinarySize;
            while (remaining > 0)
            {
                int count = Math.Min(remaining, buffer.Length);
                stream.Write(buffer.AsSpan(0, count));
                remaining -= count;
            }
        });

        using var manager = CreateManager();
        var result = await manager.InstallAsync(vsixPath);
        Assert.True(result.Succeeded, result.FailureMessage);
        var installedTool = new FileInfo(Path.Combine(result.Extension!.EntryDirectory, "resources", "native-binary", "tool"));
        Assert.Equal(nativeBinarySize, installedTool.Length);
    }

    [Fact]
    public async Task ExtractionEnforcesActualByteBudgetAndCleansUpPartialFiles()
    {
        const int payloadSize = 2 * 1024 * 1024;
        const int budget = 1024 * 1024;
        var vsixPath = workspace.CreateRawZip("staging-budget.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", ValidPackageJson("acme", "staging-budget"));
            VsixTestWorkspace.WriteBinaryEntry(zip, "extension/zeros.bin", new byte[payloadSize]);
        });

        var limits = new VsixSecurityLimits();
        var captured = await VsixPackageInspector.CaptureSnapshotAsync(vsixPath, workspace.Root.FullName, limits, default);
        Assert.NotNull(captured.Snapshot);
        await using var snapshot = captured.Snapshot;
        var inspected = await VsixPackageInspector.InspectSnapshotAsync(snapshot, new VsixHostEnvironment(), limits, default);
        Assert.NotNull(inspected.Package);

        var stagingRoot = workspace.PathInRoot("staging");
        var extracted = await VsixPackageInspector.ExtractSnapshotToStagingAsync(
            snapshot, inspected.Package, stagingRoot, limits with { MaxTotalUncompressedBytes = budget }, default);
        Assert.Null(extracted.Extraction);
        Assert.Equal(VsixFailureCode.TotalUncompressedSizeExceeded, extracted.FailureCode);
        Assert.Contains("Total extracted VSIX size", extracted.FailureMessage);
        Assert.Empty(Directory.EnumerateFileSystemEntries(stagingRoot));
    }

    [Theory]
    [InlineData("extension/package.json", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("extension.vsixmanifest", VsixFailureCode.InvalidVsixManifest)]
    public async Task ManifestSizeLimitStillApplies(string manifestPath, VsixFailureCode expected)
    {
        const int manifestLimit = 1024;
        var vsixPath = workspace.CreateRawZip("large-manifest.vsix", zip =>
        {
            var packageJson = ValidPackageJson("acme", "large-manifest");
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                manifestPath == "extension/package.json" ? packageJson.PadRight(manifestLimit + 1) : packageJson);
            if (manifestPath == "extension.vsixmanifest")
                VsixTestWorkspace.WriteTextEntry(zip, manifestPath, new string(' ', manifestLimit + 1));
        });

        using var manager = CreateManager(limits: new VsixSecurityLimits { MaxManifestBytes = manifestLimit });
        var result = await manager.InstallAsync(vsixPath);
        Assert.False(result.Succeeded);
        Assert.Equal(expected, result.FailureCode);
        Assert.Contains("exceeds maximum manifest size", result.FailureMessage);
    }

    [Fact]
    public async Task ManifestValidationRejectsOutOfBoundsEntryMissingEntryAndDuplicateCommands()
    {
        var escapedMainVsix = workspace.CreateRawZip("escaped-main.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "badmain",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "main": "../../outside.cjs"
                }
                """);
        });

        var missingMainVsix = workspace.CreateRawZip("missing-main.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "missingmain",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "main": "./dist/missing.cjs"
                }
                """);
        });

        var dupCmdVsix = workspace.CreateStandardVsix(
            "dup-cmd.vsix",
            publisher: "acme",
            name: "dupcmd",
            commands:
            [
                ("acme.same", "Title 1", null),
                ("acme.same", "Title 2", null),
            ]);

        using var manager = CreateManager();

        var r1 = await manager.InspectVsixAsync(escapedMainVsix);
        Assert.False(r1.Succeeded);
        Assert.Equal(VsixFailureCode.EntryPointOutOfBounds, r1.FailureCode);

        var r2 = await manager.InspectVsixAsync(missingMainVsix);
        Assert.False(r2.Succeeded);
        Assert.Equal(VsixFailureCode.EntryPointMissing, r2.FailureCode);

        var r3 = await manager.InspectVsixAsync(dupCmdVsix);
        Assert.False(r3.Succeeded);
        Assert.Equal(VsixFailureCode.DuplicateCommandContribution, r3.FailureCode);
    }

    [Fact]
    public async Task InspectResolvesExtensionlessNodeMainAndDualBrowserEntryPointsAndRejectsCorruptArchive()
    {
        var dualVsix = workspace.CreateRawZip("dual.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "dual",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "main": "./out/extension",
                  "browser": "./web/worker"
                }
                """);
            VsixTestWorkspace.WriteTextEntry(zip, "extension/out/extension.js", "exports.activate = () => {};");
            VsixTestWorkspace.WriteTextEntry(zip, "extension/web/worker.mjs", "export function activate() {}");
        });

        var corruptPath = workspace.PathInRoot("corrupt.vsix");
        await File.WriteAllTextAsync(corruptPath, "definitely-not-a-zip-archive");

        using var manager = CreateManager();

        var dual = await manager.InstallAsync(dualVsix, new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(dual.Succeeded, dual.FailureMessage);
        Assert.Equal(ExtensionEntryPointKind.Dual, dual.Extension!.EntryPointKind);
        Assert.Equal("./out/extension.js", dual.Extension.Manifest.Main);
        Assert.Equal("./web/worker.mjs", dual.Extension.Manifest.Browser);
        Assert.True(File.Exists(dual.Extension.ResolvedMainEntryPath));
        Assert.True(File.Exists(dual.Extension.ResolvedBrowserEntryPath));

        var corrupt = await manager.InspectVsixAsync(corruptPath);
        Assert.False(corrupt.Succeeded);
        Assert.Equal(VsixFailureCode.InvalidArchive, corrupt.FailureCode);
        Assert.NotNull(corrupt.PackageSha256);

        var missing = await manager.InspectVsixAsync(workspace.PathInRoot("does-not-exist.vsix"));
        Assert.False(missing.Succeeded);
        Assert.Equal(VsixFailureCode.ArchiveNotFound, missing.FailureCode);
    }

    [Fact]
    public async Task LifecycleNeverExecutesPackageCode()
    {
        var markerPath = workspace.PathInRoot("executed-marker.txt");
        var script = $"require('fs').writeFileSync({System.Text.Json.JsonSerializer.Serialize(markerPath)}, 'EXECUTED');\n";

        var v1 = workspace.CreateStandardVsix("noexec-v1.vsix", publisher: "acme", name: "noexec", version: "1.0.0", mainScriptContent: script);
        var v2 = workspace.CreateStandardVsix("noexec-v2.vsix", publisher: "acme", name: "noexec", version: "2.0.0", mainScriptContent: script);

        using var manager = CreateManager();
        Assert.True((await manager.InspectVsixAsync(v1)).Succeeded);
        Assert.True((await manager.InstallAsync(v1)).Succeeded);
        Assert.True((await manager.EnableAsync("acme.noexec")).Succeeded);
        Assert.True((await manager.UpgradeAsync("acme.noexec", v2)).Succeeded);
        Assert.True((await manager.RollbackAsync("acme.noexec")).Succeeded);
        Assert.True((await manager.DisableAsync("acme.noexec")).Succeeded);
        Assert.True((await manager.UninstallAsync("acme.noexec")).Succeeded);

        Assert.False(File.Exists(markerPath));
    }

    private LocalVsixExtensionManager CreateManager(
        string? profileName = null,
        string vscodeVersion = "1.150.0",
        string targetPlatform = "darwin-arm64",
        VsixSecurityLimits? limits = null)
    {
        return new LocalVsixExtensionManager(new VsixProfileOptions
        {
            ProfileDirectory = workspace.CreateProfileDirectory(profileName ?? $"profile-{Guid.NewGuid():N}"),
            HostEnvironment = new VsixHostEnvironment
            {
                VscodeVersion = vscodeVersion,
                TargetPlatform = targetPlatform,
            },
            SecurityLimits = limits ?? new VsixSecurityLimits(),
        });
    }

    private static string ValidPackageJson(string publisher, string name) =>
        $$"""
        {
          "publisher": "{{publisher}}",
          "name": "{{name}}",
          "version": "1.0.0",
          "engines": { "vscode": "^1.150.0" }
        }
        """;

    public void Dispose() => workspace.Dispose();
}
