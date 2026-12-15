using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Code.Core.Localization;

namespace AwA.Code.Desktop.Localization;

internal static partial class SystemUiLanguages
{
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;
    private const uint MuiLanguageName = 8;

    public static IReadOnlyList<string> GetPreferred()
    {
        try
        {
            IReadOnlyList<string> languages = OperatingSystem.IsMacOS() ? ReadMac() :
                OperatingSystem.IsWindows() ? ReadWindows() : OperatingSystem.IsLinux() ?
                    ReadPosix(Environment.GetEnvironmentVariable) : [];
            if (languages.Count > 0)
                return languages;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Culture is available even when platform UI language APIs are not.
        }
        return [CultureInfo.CurrentUICulture.Name];
    }

    internal static IReadOnlyList<string> ReadPosix(Func<string, string?> env)
    {
        string? primary = NonEmpty(env("LC_ALL")) ?? NonEmpty(env("LC_MESSAGES")) ?? NonEmpty(env("LANG"));
        if (primary is null)
            return [];
        var primaryBase = primary.Split('.', '@')[0];
        if (primaryBase is "C" or "POSIX")
            return [UiLocaleResolver.English];
        var result = new List<string>();
        if (env("LANGUAGE") is { Length: > 0 } list)
        {
            foreach (var candidate in list.Split(':', 65))
                Add(candidate);
        }
        Add(primary);
        return result;

        void Add(string candidate)
        {
            string[] pieces = candidate.Trim().Split('@', 2);
            string name = pieces[0].Split('.', 2)[0].Replace('_', '-');
            if (pieces.Length > 1 && (pieces[1] is "latin" or "cyrillic"))
            {
                int sep = name.IndexOf('-');
                string script = pieces[1] == "latin" ? "Latn" : "Cyrl";
                name = sep < 0 ? $"{name}-{script}" : name.Insert(sep, $"-{script}");
            }
            if (UiLocaleResolver.TryNormalizeTag(name, out var normalized))
                result.Add(normalized);
        }

        static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static unsafe string[] ReadMac()
    {
        nint array = CFLocaleCopyPreferredLanguages();
        if (array == 0)
            return [];
        try
        {
            var languages = new List<string>();
            nint count = CFArrayGetCount(array);
            byte* buffer = stackalloc byte[128];
            for (nint i = 0; i < count && i < 64; i++)
            {
                nint value = CFArrayGetValueAtIndex(array, i);
                if (value != 0 && CFStringGetCString(value, buffer, 128, Utf8) != 0)
                {
                    var span = new ReadOnlySpan<byte>(buffer, 128);
                    int length = span.IndexOf((byte)0);
                    if (length > 0 && UiLocaleResolver.TryNormalizeTag(Encoding.UTF8.GetString(span[..length]), out var tag))
                        languages.Add(tag);
                }
            }
            return languages.ToArray();
        }
        finally { CFRelease(array); }
    }

    private static unsafe string[] ReadWindows()
    {
        uint length = 0;
        if (GetUserPreferredUILanguages(MuiLanguageName, out _, null, ref length) == 0 || length is 0 or > 8192)
            return [];
        var buffer = new char[length];
        fixed (char* ptr = buffer)
        {
            if (GetUserPreferredUILanguages(MuiLanguageName, out _, ptr, ref length) == 0)
                return [];
        }
        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    [LibraryImport(CoreFoundation)] private static partial nint CFLocaleCopyPreferredLanguages();
    [LibraryImport(CoreFoundation)] private static partial nint CFArrayGetCount(nint array);
    [LibraryImport(CoreFoundation)] private static partial nint CFArrayGetValueAtIndex(nint array, nint index);
    [LibraryImport(CoreFoundation)] private static unsafe partial byte CFStringGetCString(nint value, byte* buffer, nint length, uint encoding);
    [LibraryImport(CoreFoundation)] private static partial void CFRelease(nint value);
    [LibraryImport("kernel32.dll")] private static unsafe partial int GetUserPreferredUILanguages(uint flags, out uint count, char* buffer, ref uint length);
}
