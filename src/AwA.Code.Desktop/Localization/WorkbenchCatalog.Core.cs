using System.Collections.Frozen;

namespace AwA.Code.Desktop.Localization;

/// <summary>
/// User-visible text produced by AwA.Code.Core services, resolved through the <c>UiLocalizer</c> injected by the
/// desktop composition root (see <c>UiLocalizerExtensions.Text</c>). Keys use the <c>core.&lt;area&gt;.</c> prefix;
/// each area lives in its own <c>WorkbenchCatalog.Core.&lt;Area&gt;.cs</c> file.
/// </summary>
internal sealed partial class WorkbenchCatalog
{
    private static class CoreHolder
    {
        internal static readonly FrozenDictionary<string, (string En, string Zh)> Map = Build(144, static map =>
        {
            AddCoreUpdateMessages(map);
            AddCoreShellMessages(map);
            AddCoreDebugMessages(map);
            AddCoreWorkspaceMessages(map);
            AddCoreMiscMessages(map);
        });
    }

    static partial void AddCoreUpdateMessages(Dictionary<string, (string, string)> map);
    static partial void AddCoreShellMessages(Dictionary<string, (string, string)> map);
    static partial void AddCoreDebugMessages(Dictionary<string, (string, string)> map);
    static partial void AddCoreWorkspaceMessages(Dictionary<string, (string, string)> map);
    static partial void AddCoreMiscMessages(Dictionary<string, (string, string)> map);
}
