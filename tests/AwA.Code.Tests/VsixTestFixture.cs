using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AwA.Code.Tests;

internal sealed class VsixTestWorkspace : IDisposable
{
    public VsixTestWorkspace(string prefix = "awacode-vsix-")
    {
        Root = Directory.CreateTempSubdirectory(prefix);
    }

    public DirectoryInfo Root { get; }

    public string CreateProfileDirectory(string name = "profile")
    {
        var dir = Path.Combine(Root.FullName, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string PathInRoot(string relative) => Path.Combine(Root.FullName, relative);

    public string CreateStandardVsix(
        string fileName,
        string publisher = "Acme",
        string name = "DemoExt",
        string version = "1.0.0",
        string engineVscode = "^1.150.0",
        string? displayName = "Acme Demo Extension",
        string? main = "./extension.cjs",
        string? browser = null,
        string? targetPlatform = null,
        IReadOnlyList<(string Command, string Title, string? Category)>? commands = null,
        IReadOnlyList<string>? activationEvents = null,
        IReadOnlyList<string>? extensionDependencies = null,
        IReadOnlyList<string>? extensionPack = null,
        IReadOnlyList<string>? enabledApiProposals = null,
        bool includeVsixManifest = true,
        string? vsixManifestOverrideXml = null,
        string? mainScriptContent = null,
        IReadOnlyDictionary<string, byte[]>? extraFiles = null)
    {
        var vsixPath = Path.Combine(Root.FullName, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(vsixPath)!);

        var packageObj = new Dictionary<string, object?>
        {
            ["publisher"] = publisher,
            ["name"] = name,
            ["version"] = version,
            ["engines"] = new Dictionary<string, string> { ["vscode"] = engineVscode },
        };

        if (displayName is not null)
            packageObj["displayName"] = displayName;
        if (main is not null)
            packageObj["main"] = main;
        if (browser is not null)
            packageObj["browser"] = browser;
        if (activationEvents is not null)
            packageObj["activationEvents"] = activationEvents;
        if (extensionDependencies is not null)
            packageObj["extensionDependencies"] = extensionDependencies;
        if (extensionPack is not null)
            packageObj["extensionPack"] = extensionPack;
        if (enabledApiProposals is not null)
            packageObj["enabledApiProposals"] = enabledApiProposals;

        if (commands is not null)
        {
            packageObj["contributes"] = new Dictionary<string, object?>
            {
                ["commands"] = commands.Select(c =>
                {
                    var item = new Dictionary<string, object?>
                    {
                        ["command"] = c.Command,
                        ["title"] = c.Title,
                    };
                    if (c.Category is not null)
                        item["category"] = c.Category;
                    return item;
                }).ToArray(),
            };
        }

        var packageJson = JsonSerializer.Serialize(packageObj, new JsonSerializerOptions { WriteIndented = true });

        using var fs = new FileStream(vsixPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);

        WriteTextEntry(zip, "[Content_Types].xml",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension=".json" ContentType="application/json"/>
              <Default Extension=".vsixmanifest" ContentType="text/xml"/>
              <Default Extension=".cjs" ContentType="application/javascript"/>
              <Default Extension=".js" ContentType="application/javascript"/>
            </Types>
            """);

        if (includeVsixManifest)
        {
            var platformAttr = string.IsNullOrWhiteSpace(targetPlatform)
                ? string.Empty
                : $" TargetPlatform=\"{targetPlatform}\"";

            var xml = vsixManifestOverrideXml ??
                $"""
                <?xml version="1.0" encoding="utf-8"?>
                <PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
                  <Metadata>
                    <Identity Language="en-US" Id="{name}" Version="{version}" Publisher="{publisher}"{platformAttr} />
                    <DisplayName>{displayName ?? name}</DisplayName>
                  </Metadata>
                  <Assets>
                    <Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true" />
                  </Assets>
                </PackageManifest>
                """;
            WriteTextEntry(zip, "extension.vsixmanifest", xml);
        }

        WriteTextEntry(zip, "extension/package.json", packageJson);

        if (main is not null && (extraFiles is null || !extraFiles.ContainsKey(NormalizeExtensionEntry(main))))
        {
            var rel = NormalizeExtensionEntry(main);
            WriteTextEntry(zip, rel, mainScriptContent ?? "exports.activate = function() {}; exports.deactivate = function() {};\n");
        }

        if (browser is not null && (extraFiles is null || !extraFiles.ContainsKey(NormalizeExtensionEntry(browser))))
        {
            var rel = NormalizeExtensionEntry(browser);
            WriteTextEntry(zip, rel, "exports.activate = function() {};\n");
        }

        if (extraFiles is not null)
        {
            foreach (var (entryName, bytes) in extraFiles)
                WriteBinaryEntry(zip, entryName, bytes);
        }

        return vsixPath;
    }

    public string CreateRawZip(string fileName, Action<ZipArchive> populate)
    {
        var path = Path.Combine(Root.FullName, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
        populate(zip);
        return path;
    }

    public static void WriteTextEntry(ZipArchive zip, string entryName, string text, int? externalAttributes = null)
    {
        WriteBinaryEntry(zip, entryName, Encoding.UTF8.GetBytes(text), externalAttributes);
    }

    public static void WriteBinaryEntry(ZipArchive zip, string entryName, byte[] data, int? externalAttributes = null)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        if (externalAttributes.HasValue)
            entry.ExternalAttributes = externalAttributes.Value;
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    public static string ComputeFileSha256(string path)
        => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string NormalizeExtensionEntry(string relPath)
    {
        var trimmed = relPath.Trim().Replace('\\', '/');
        if (trimmed.StartsWith("./", StringComparison.Ordinal))
            trimmed = trimmed[2..];
        return $"extension/{trimmed}";
    }

    public void Dispose()
    {
        try
        {
            if (Root.Exists)
                Root.Delete(recursive: true);
        }
        catch
        {
            // Ignore cleanup errors on temp directories.
        }
    }
}
