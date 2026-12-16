using System.Runtime.CompilerServices;
using AwA.Arc;

namespace AwA.Code.Tests;

internal static class TestUiBootstrap
{
    // Arc creates process-wide reactive theme state on first use. Initialize it
    // before a short-lived test window installs its thread-local dispatcher.
    [ModuleInitializer]
    internal static void InitializeTheme() => _ = ArcThemeManager.Peek();
}
