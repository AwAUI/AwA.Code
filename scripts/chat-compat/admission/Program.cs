using System.Security.Cryptography;
using System.Text.Json;
using AwA.Code.Core.Extensions;

if (args is not [var vsixPath, var reportPath])
{
    Console.Error.WriteLine("Usage: ChatCompatibilityAdmission <original.vsix> <new-report.json>");
    return 2;
}

using var pin = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "codex.lock.json")));
var archive = pin.RootElement.GetProperty("archive");
var extension = pin.RootElement.GetProperty("extension");
var reference = pin.RootElement.GetProperty("reference");
var hostEnvironment = new VsixHostEnvironment();
Require(hostEnvironment.TargetPlatform == extension.GetProperty("targetPlatform").GetString(), "Run on the locked target platform.");
Require(hostEnvironment.VscodeVersion == reference.GetProperty("version").GetString(), "Wrong VS Code baseline.");
// Keep the opened artifact read-only and disallow writes while checking both public paths.
await using var source = File.OpenRead(vsixPath);
Require(source.Length == archive.GetProperty("bytes").GetInt64(), "VSIX size differs from the lock.");
var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(source));
Require(hash == archive.GetProperty("sha256").GetString(), "VSIX hash differs from the lock.");

var profile = Directory.CreateTempSubdirectory("awa-chat-admission-");
try
{
    using var manager = new LocalVsixExtensionManager(new VsixProfileOptions { ProfileDirectory = profile.FullName });
    var inspection = await manager.InspectVsixAsync(vsixPath);
    var install = await manager.InstallAsync(vsixPath, new VsixInstallOptions { EnableOnInstall = true });
    Require(inspection.PackageSha256 == hash, "The inspection did not use the hash-locked VSIX.");
    var inspectedId = inspection.Manifest?.ExtensionId;
    var inspectedVersion = inspection.Manifest?.Version;
    var proposals = inspection.Manifest?.EnabledApiProposals ?? [];
    var expected = extension.GetProperty("proposals").EnumerateArray().Select(static proposal => proposal.GetString());
    var noStateChange = install.Snapshot.Extensions.Count == 0 && install.Snapshot.ActivatableNodeExtensions.Count == 0;
    var passed = inspection.Succeeded && !inspection.IsCompatibleWithHost
        && inspectedId == extension.GetProperty("id").GetString()
        && inspectedVersion == extension.GetProperty("version").GetString()
        && proposals.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal))
        && inspection.CompatibilityIssues is [{ Code: ExtensionAvailabilityReasonCode.ProposedApiUnsupported }]
        && !install.Succeeded && install.FailureCode == VsixFailureCode.ProposedApiUnsupported && noStateChange;

    using var output = File.Open(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    using var json = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
    json.WriteStartObject();
    json.WriteString("outcome", passed ? "proposed-api-gate-preserved" : "unexpected-admission-result");
    json.WriteString("archiveSha256", hash);
    json.WriteString("vscodeVersion", hostEnvironment.VscodeVersion);
    json.WriteString("targetPlatform", hostEnvironment.TargetPlatform);
    json.WriteString("inspectedId", inspectedId);
    json.WriteString("inspectedVersion", inspectedVersion);
    json.WriteString("inspectionFailure", inspection.FailureCode.ToString());
    json.WriteString("installFailure", install.FailureCode.ToString());
    json.WriteBoolean("catalogUnchanged", noStateChange);
    json.WriteStartArray("proposals");
    foreach (var proposal in proposals)
        json.WriteStringValue(proposal);
    json.WriteEndArray();
    json.WriteEndObject();
    if (!passed)
        Console.Error.WriteLine(inspection.FailureMessage ?? install.FailureMessage ?? "Unexpected admission result.");
    return passed ? 0 : 1;
}
finally
{
    profile.Delete(recursive: true);
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidDataException(message);
}
