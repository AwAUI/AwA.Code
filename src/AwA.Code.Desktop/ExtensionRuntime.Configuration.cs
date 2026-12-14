using AwA.Code.Core;

namespace AwA.Code.Desktop;

/// <summary>
/// P1-A configuration partial hook for <see cref="ExtensionRuntime"/>.
/// Supplies the active layered <see cref="ExtensionConfigurationSnapshot"/> during host startup/restart
/// without modifying H's <c>ExtensionRuntime.cs</c>.
/// </summary>
internal sealed partial class ExtensionRuntime
{
    partial void CollectInitialConfiguration(ref ExtensionConfigurationSnapshot? snapshot)
    {
        var current = owner.CaptureHostConfigurationSnapshot();
        if (current is not null)
            snapshot = current;
    }
}
