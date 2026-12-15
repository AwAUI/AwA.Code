using System.Globalization;
using AwA.Code.Core.Localization;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Localization;

namespace AwA.Code.Tests;

public sealed class UiLocalizationTests
{
    private static IReadOnlyList<UiLanguage> BuiltIns => WorkbenchCatalog.Instance.Languages;

    [Theory]
    [InlineData("zh-Hans-SG", "en-US", "zh-CN")]
    [InlineData("zh_TW", "zh-Hans-CN", "zh-CN")]
    [InlineData("zh-Hant-CN", "en-US", "en")]
    [InlineData("zh-HK", "en-US", "en")]
    [InlineData("zh-MO", "en-US", "en")]
    [InlineData("zh", "en-US", "zh-CN")]
    [InlineData("zh-SG", "en-US", "zh-CN")]
    [InlineData("en-GB-u-nu-arab", "zh-CN", "en")]
    public void FollowsOrderedSystemLanguagesWithoutCrossingChineseScripts(string first, string second, string expected)
    {
        var result = UiLocaleResolver.Resolve(null, default, [first, second], BuiltIns);
        Assert.Equal(expected, result.EffectiveLanguage);
        Assert.Equal(UiLocaleFallback.None, result.Fallback);
        Assert.Equal(UiLocaleSource.System, result.Source);
    }

    [Fact]
    public void HonorsExplicitPrecedenceAndDoesNotUseSystemForAnUnavailableExplicitLanguage()
    {
        Assert.Equal("en", UiLocaleResolver.Resolve(null, new("en"), ["zh-CN"], BuiltIns).EffectiveLanguage);
        var cli = UiLocaleResolver.Resolve("auto", new("en"), ["zh-CN"], BuiltIns);
        Assert.Equal("zh-CN", cli.EffectiveLanguage);
        Assert.Equal(UiLocaleSource.CommandLine, cli.Source);

        var missing = UiLocaleResolver.Resolve(null, new("ja"), ["zh-CN"], BuiltIns);
        Assert.Equal("ja", missing.Selection);
        Assert.Equal("en", missing.EffectiveLanguage);
        Assert.Equal(UiLocaleFallback.RequestedLanguageUnavailable, missing.Fallback);

        var withPack = UiLocaleResolver.Resolve(null, new("JA-jp"), [], [.. BuiltIns, new("ja", "日本語")]);
        Assert.Equal("ja-JP", withPack.Selection);
        Assert.Equal("ja", withPack.EffectiveLanguage);

        var noMatch = UiLocaleResolver.Resolve(null, default, ["fr-CA", "zh-TW"], BuiltIns);
        Assert.Equal("en", noMatch.EffectiveLanguage);
        Assert.Equal(UiLocaleFallback.NoSupportedSystemLanguage, noMatch.Fallback);
    }

    [Fact]
    public void StoresOnlyManualPreferenceAndRecoversFromCorruptionWithoutOverwritingIt()
    {
        var profile = Directory.CreateTempSubdirectory("awa-ui-locale-");
        try
        {
            var path = Path.Combine(profile.FullName, "locale.json");
            Assert.Equal(default, UiLocalePreferenceStore.Read(profile.FullName));
            UiLocalePreferenceStore.Write(profile.FullName, "ZH_cn");
            Assert.Equal(new UiLocalePreference("zh-CN"), UiLocalePreferenceStore.Read(profile.FullName));
            UiLocalePreferenceStore.Write(profile.FullName, "auto");
            Assert.Equal(new UiLocalePreference("auto"), UiLocalePreferenceStore.Read(profile.FullName));
            Assert.Single(profile.GetFiles());

            foreach (var corrupt in new[] { "{", "{\"locale\": 1}", "{\"locale\": \"en-\"}", new string(' ', 4097) })
            {
                File.WriteAllText(path, corrupt);
                var preference = UiLocalePreferenceStore.Read(profile.FullName);
                var result = UiLocaleResolver.Resolve(null, preference, ["zh-SG"], BuiltIns);
                Assert.True(result.InvalidProfilePreference);
                Assert.Equal("zh-CN", result.EffectiveLanguage);
                Assert.Equal(corrupt, File.ReadAllText(path));
            }
        }
        finally { profile.Delete(recursive: true); }
    }

    [Fact]
    public void PosixMessagesLanguageUsesOrderedOverridesButNotInInvariantMode()
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LC_MESSAGES"] = "en_GB.UTF-8",
            ["LANG"] = "zh_TW.UTF-8",
            ["LANGUAGE"] = "ja:zh_CN:sr_RS.UTF-8@latin",
        };
        Assert.Equal(["ja", "zh-CN", "sr-Latn-RS", "en-GB"], SystemUiLanguages.ReadPosix(variables.GetValueOrDefault));
        variables["LC_ALL"] = "C.UTF-8";
        Assert.Equal(["en"], SystemUiLanguages.ReadPosix(variables.GetValueOrDefault));
    }

    [Fact]
    public void CliDoesNotConsumeWorkspacePathsAfterEndOfOptionsAndRejectsBadLocaleValues()
    {
        Assert.Equal("zh-CN", WorkbenchOptions.FromArgs(["--locale=ZH_cn"]).DisplayLocaleOverride);
        Assert.Equal("auto", WorkbenchOptions.FromArgs(["--locale", "AUTO"]).DisplayLocaleOverride);
        Assert.Null(WorkbenchOptions.FromArgs(["--", "--locale=en"]).DisplayLocaleOverride);
        Assert.True(WorkbenchOptions.FromArgs(["--locale", "--no-ext-host"]).InvalidDisplayLocaleArgument);
        Assert.True(WorkbenchOptions.FromArgs(["--locale=../en"]).InvalidDisplayLocaleArgument);
    }

    [Fact]
    public void MessageFallsBackFromBadOrMissingTranslationButKeepsRegionalFormatting()
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        var localizer = new UiLocalizer(UiLocaleResolver.Resolve("zh-CN", default, [], BuiltIns), new ProbeCatalog());
        Assert.Equal(1234.5.ToString("N1", culture), localizer.Format("invalid", 1234.5));
        Assert.Equal("English fallback", localizer.Get("missing"));
        Assert.Same(culture, CultureInfo.CurrentCulture);
        Assert.Same(uiCulture, CultureInfo.CurrentUICulture);
    }

    private sealed class ProbeCatalog : IUiLanguageCatalog
    {
        public IReadOnlyList<UiLanguage> Languages => BuiltIns;
        public bool TryGetMessage(string locale, string key, out string? message)
        {
            message = (locale, key) switch
            {
                ("zh-CN", "invalid") => "{2}",
                ("en", "invalid") => "{0:N1}",
                ("en", "missing") => "English fallback",
                _ => null,
            };
            return message is not null;
        }
    }
}
