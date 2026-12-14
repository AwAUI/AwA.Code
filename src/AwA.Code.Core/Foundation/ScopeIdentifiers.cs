using System.Security.Cryptography;
using System.Text;

namespace AwA.Code.Core.Foundation;

public readonly record struct ApplicationId(string Value)
{
    public static ApplicationId CreateNew() => new($"app-{Guid.NewGuid():N}");
    public override string ToString() => Value;
}

public readonly record struct ProfileId(string Value)
{
    public static ProfileId CreateNew() => new($"profile-{Guid.NewGuid():N}");
    public static ProfileId FromKey(string profileKey) => new($"profile-{DiagnosticSanitizer.ComputeShortHash(profileKey)}");
    public override string ToString() => Value;
}

public readonly record struct WorkspaceId(string Value)
{
    public static WorkspaceId CreateNew() => new($"ws-{Guid.NewGuid():N}");
    public static WorkspaceId FromCanonicalKey(string canonicalKey) => new($"ws-{DiagnosticSanitizer.ComputeShortHash(canonicalKey)}");
    public override string ToString() => Value;
}

public readonly record struct WindowId(string Value)
{
    public static WindowId CreateNew() => new($"win-{Guid.NewGuid():N}");
    public override string ToString() => Value;
}

public readonly record struct OperationId(string Value)
{
    public static OperationId CreateNew() => new($"op-{Guid.NewGuid():N}");
    public override string ToString() => Value;
}

/// <summary>
/// Sanitizes and anonymizes diagnostic metadata so file paths, document contents,
/// terminal output, and extension arguments never enter logs or diagnostic sinks.
/// </summary>
public static class DiagnosticSanitizer
{
    private const int MaxSafeTokenLength = 64;

    public static string ComputeShortHash(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes.AsSpan(0, 8));
    }

    public static string? AnonymizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        return $"path:{ComputeShortHash(path)}";
    }

    public static string? AnonymizeUri(Uri? uri)
    {
        if (uri is null)
            return null;
        return $"uri:{ComputeShortHash(uri.AbsoluteUri)}";
    }

    public static string? AnonymizeOpaque(string? value, string prefix = "id")
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var safePrefix = IsSafeAsciiToken(prefix) ? prefix : "id";
        return $"{safePrefix}:{ComputeShortHash(value)}";
    }

    /// <summary>
    /// Classifies an exception using only its type name (never <see cref="Exception.Message"/>
    /// or stack trace text, which may embed file paths or user input).
    /// </summary>
    public static string ClassifyError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var effective = exception is AggregateException agg && agg.InnerExceptions.Count == 1
            ? agg.InnerExceptions[0]
            : exception;
        return SanitizeToken(effective.GetType().Name) ?? "Exception";
    }

    /// <summary>
    /// Allows only short safe ASCII tokens without path separators or whitespace.
    /// Any other string (including file paths, sentences, or user data) is replaced with a one-way hash.
    /// </summary>
    public static string? SanitizeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;
        if (IsSafeAsciiToken(token))
            return token;
        return $"tok:{ComputeShortHash(token)}";
    }

    private static bool IsSafeAsciiToken(string value)
    {
        if (value.Length == 0 || value.Length > MaxSafeTokenLength)
            return false;
        if (value.Contains("..", StringComparison.Ordinal))
            return false;

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool ok = (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || (c >= '0' && c <= '9')
                || c is '.' or '_' or '-' or ':';
            if (!ok)
                return false;
        }

        // Guard against drive prefixes or file-like names with common path markers.
        if (value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':')
            return false;

        return true;
    }
}
