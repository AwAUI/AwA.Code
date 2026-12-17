using System.Text.RegularExpressions;
using AwA.Code.Core.Localization;
using AwA.Code.Desktop.Localization;

namespace AwA.Code.Tests;

/// <summary>
/// AwA.Code.Core has no catalog of its own: user-visible text must go through <c>UiLocalizer.Text(key, english)</c>
/// with the key registered in the desktop <see cref="WorkbenchCatalog"/>. These guards keep hardcoded Chinese out of
/// Core and keep the English fallbacks in Core in sync with the catalog.
/// </summary>
public sealed partial class CoreLocalizationGuardTests
{
    [Fact]
    public void CoreSourceHasNoChineseStringLiterals()
    {
        var offenders = new List<string>();
        foreach (var file in CoreSourceFiles())
        {
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimStart();
                if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('*'))
                    continue;
                foreach (Match literal in StringLiteral().Matches(lines[i]))
                {
                    if (Cjk().IsMatch(literal.Value))
                        offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {literal.Value}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "Hardcoded Chinese in AwA.Code.Core; use localizer.Text(key, english) + a WorkbenchCatalog entry:\n" +
            string.Join('\n', offenders));
    }

    [Fact]
    public void CoreLocalizationKeysExistInBothLanguagesAndMatchEnglishFallbacks()
    {
        var catalog = WorkbenchCatalog.Instance;
        var problems = new List<string>();
        int checkedKeys = 0;
        foreach (var file in CoreSourceFiles())
        {
            string source = File.ReadAllText(file);
            foreach (Match call in TextCall().Matches(source))
            {
                string key = call.Groups["key"].Value;
                string fallback = Regex.Unescape(call.Groups["english"].Value);
                checkedKeys++;
                if (!catalog.TryGetMessage(UiLocaleResolver.English, key, out var en) ||
                    !catalog.TryGetMessage(UiLocaleResolver.SimplifiedChinese, key, out var zh))
                {
                    problems.Add($"{Path.GetFileName(file)}: '{key}' missing from WorkbenchCatalog");
                    continue;
                }
                if (!string.Equals(en, fallback, StringComparison.Ordinal))
                    problems.Add($"{Path.GetFileName(file)}: '{key}' English fallback differs from catalog:\n  code:    {fallback}\n  catalog: {en}");
                if (!Placeholders(en!).SetEquals(Placeholders(zh!)))
                    problems.Add($"{Path.GetFileName(file)}: '{key}' placeholders differ between English and Chinese");
            }
        }

        Assert.True(checkedKeys > 100, $"Expected to find the Core localization call sites, found {checkedKeys}.");
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    private static HashSet<string> Placeholders(string text) =>
        [.. Placeholder().Matches(text).Select(static m => m.Groups[1].Value)];

    private static IEnumerable<string> CoreSourceFiles()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var core = Path.Combine(dir.FullName, "src", "AwA.Code.Core");
            if (File.Exists(Path.Combine(core, "AwA.Code.Core.csproj")))
            {
                return Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories)
                    .Where(static f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                       !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    .ToArray();
            }
        }
        throw new DirectoryNotFoundException("Could not locate src/AwA.Code.Core from the test output directory.");
    }

    [GeneratedRegex(@"""(?:[^""\\\n]|\\.)*""")]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"[一-鿿　-〿＀-￯]")]
    private static partial Regex Cjk();

    // localizer.Text("core.x", "English…") / Message("file.x", "English…") where the English fallback is a plain literal.
    [GeneratedRegex(@"(?:\.Text|\bMessage)\(\s*""(?<key>(?:core|file|encoding)\.[\w.]+)""\s*,\s*""(?<english>(?:[^""\\]|\\.)*)""")]
    private static partial Regex TextCall();

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();
}
