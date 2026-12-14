using AwA.Arc.Tests;
using AwA.Code.Desktop;

namespace AwA.Code.Tests;

public sealed class AppBrandingTests
{
    [Fact]
    public void EmbeddedBrandingAssets_DecodeAndProvideValidIconBitmap()
    {
        Assert.NotNull(AppBranding.AppIconImageSource);
        Assert.NotNull(AppBranding.LogoImageSource);

        using var bitmap = AppBranding.CreateWindowIconBitmap();
        Assert.NotNull(bitmap);
        Assert.Equal(256, bitmap!.Width);
        Assert.Equal(256, bitmap.Height);

        // Outer corner of the macOS squircle icon should be transparent.
        Assert.Equal(0f, bitmap.GetPixel(0, 0).A);

        // Center of the icon should be opaque.
        Assert.Equal(1f, bitmap.GetPixel(128, 128).A);
    }

    [Fact]
    public void Workbench_RendersTitleBarAndWelcomeBrandLogos()
    {
        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        host.Frame();

        var titleLogo = host.FindAll(e => e.GetAttribute("data-slot") == "titlebar-brand-logo").FirstOrDefault();
        Assert.NotNull(titleLogo);
        Assert.Equal("AwA.Code", titleLogo!.GetAttribute("alt"));

        var welcomeLogo = host.FindAll(e => e.GetAttribute("data-slot") == "welcome-brand-logo").FirstOrDefault();
        Assert.NotNull(welcomeLogo);
        Assert.Equal("AwA.Code", welcomeLogo!.GetAttribute("alt"));
    }

    [Fact]
    public void CustomWindowChrome_MacTrafficLights_AndStateTransitions_Work()
    {
        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            UseCustomWindowChrome = true,
            UseMacWindowControlsOverride = true,
            ShowResizeGripsOverride = false,
        });
        host.Mount(shell);
        host.Frame();

        var root = host.FindAll(e => e.GetAttribute("data-window-frame") is not null).FirstOrDefault();
        Assert.NotNull(root);
        Assert.Equal("custom", root!.GetAttribute("data-window-frame"));
        Assert.Equal("true", root.GetAttribute("data-window-active"));

        Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-mac-controls"));
        Assert.Empty(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-win-controls"));
        Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-close"));
        Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-minimize"));
        var maxBtn = Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-maximize"));
        Assert.Equal("最大化窗口", maxBtn.GetAttribute("aria-label"));

        // Inactive + maximized state updates frame attributes & maximize button label.
        shell.SetWindowChromeVisualStateForTests(active: false, maximized: true);
        host.Frame();

        root = host.FindAll(e => e.GetAttribute("data-window-frame") is not null).First();
        Assert.Equal("custom-maximized", root.GetAttribute("data-window-frame"));
        Assert.Equal("false", root.GetAttribute("data-window-active"));
        maxBtn = Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-maximize"));
        Assert.Equal("还原窗口", maxBtn.GetAttribute("aria-label"));
    }

    [Fact]
    public void CustomWindowChrome_WindowsCaptionControls_AndResizeGrips_ToggleWithMaximize()
    {
        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            UseCustomWindowChrome = true,
            UseMacWindowControlsOverride = false,
            ShowResizeGripsOverride = true,
        });
        host.Mount(shell);
        host.Frame();

        Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-win-controls"));
        Assert.Empty(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-mac-controls"));

        var expectedGrips = new[]
        {
            "window-resize-n", "window-resize-s", "window-resize-w", "window-resize-e",
            "window-resize-nw", "window-resize-ne", "window-resize-sw", "window-resize-se",
        };
        foreach (var slot in expectedGrips)
            Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == slot));

        // Clicking maximize hides resize grips and switches frame to custom-maximized.
        var maxBtn = Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-maximize"));
        host.Click(maxBtn);
        host.Frame();

        foreach (var slot in expectedGrips)
            Assert.Empty(host.FindAll(e => e.GetAttribute("data-slot") == slot));

        var root = host.FindAll(e => e.GetAttribute("data-window-frame") is not null).First();
        Assert.Equal("custom-maximized", root.GetAttribute("data-window-frame"));
    }

    [Fact]
    public void WorkbenchOptions_NativeFrameFlag_DisablesCustomChrome()
    {
        var defaultOpts = WorkbenchOptions.FromArgs([]);
        Assert.True(defaultOpts.UseCustomWindowChrome);

        var nativeOpts = WorkbenchOptions.FromArgs(["--native-frame"]);
        Assert.False(nativeOpts.UseCustomWindowChrome);

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            UseCustomWindowChrome = false,
        });
        host.Mount(shell);
        host.Frame();

        var root = host.FindAll(e => e.GetAttribute("data-window-frame") is not null).First();
        Assert.Equal("system", root.GetAttribute("data-window-frame"));
        Assert.Empty(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-mac-controls"));
        Assert.Empty(host.FindAll(e => e.GetAttribute("data-slot") == "window-chrome-win-controls"));
    }
}
