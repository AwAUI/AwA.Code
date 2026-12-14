namespace AwA.Code.Desktop;

internal sealed partial class ExtensionRuntime
{
    partial void ResolveQuickInputUiAdapter(ref IExtensionQuickInputUiAdapter? adapter) =>
        adapter = owner;
}
