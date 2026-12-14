using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Debug;

/// <summary>
/// Context used to expand VS Code variables inside <c>.vscode/launch.json</c>.
/// </summary>
public sealed record LaunchJsonVariableContext(
    string? WorkspaceFolder = null,
    string? ActiveFilePath = null,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    Func<string, string?>? EnvironmentLookup = null);

/// <summary>
/// Pure, reflection-free parser for <c>.vscode/launch.json</c> (JSONC).
/// Extracts core launch/attach fields, expands supported workspace/file/env variables,
/// enforces Core environment variable security rules, and preserves all adapter-specific
/// extension fields in <see cref="LaunchConfiguration.RawArguments"/>.
/// </summary>
public static class LaunchJsonParser
{
    public static LaunchJsonParseResult ParseFile(
        string filePath,
        LaunchJsonVariableContext? context = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var bytes = File.ReadAllBytes(filePath);
        var anonId = DiagnosticSanitizer.AnonymizePath(filePath);
        var jsonc = JsoncParser.ParseBytes(bytes, anonId);
        return ParseJsoncResult(jsonc, context);
    }

    public static LaunchJsonParseResult Parse(
        string jsoncText,
        LaunchJsonVariableContext? context = null,
        string? anonymousSourceId = null)
    {
        ArgumentNullException.ThrowIfNull(jsoncText);
        var jsonc = JsoncParser.Parse(jsoncText, anonymousSourceId);
        return ParseJsoncResult(jsonc, context);
    }

    /// <summary>
    /// Expands <c>${workspaceFolder}</c>, <c>${workspaceFolderBasename}</c>, <c>${file}</c>,
    /// <c>${fileDirname}</c>, <c>${fileBasename}</c>, and <c>${env:NAME}</c> in a single string.
    /// </summary>
    public static string ExpandVariables(
        string input,
        LaunchJsonVariableContext? context,
        List<string>? unresolvedTokens = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.Contains("${", StringComparison.Ordinal))
            return input;

        var sb = new StringBuilder(input.Length);
        int i = 0;
        while (i < input.Length)
        {
            int start = input.IndexOf("${", i, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(input, i, input.Length - i);
                break;
            }

            sb.Append(input, i, start - i);
            int end = input.IndexOf('}', start + 2);
            if (end < 0)
            {
                sb.Append(input, start, input.Length - start);
                break;
            }

            var token = input.Substring(start + 2, end - (start + 2));
            if (TryResolveVariable(token, context, out var replacement))
            {
                sb.Append(replacement);
            }
            else
            {
                unresolvedTokens?.Add(token);
                sb.Append(input, start, end - start + 1);
            }

            i = end + 1;
        }

        return sb.ToString();
    }

    private static bool TryResolveVariable(
        string token,
        LaunchJsonVariableContext? context,
        out string replacement)
    {
        if (token.StartsWith("env:", StringComparison.Ordinal))
        {
            var envName = token[4..];
            if (string.IsNullOrEmpty(envName))
            {
                replacement = string.Empty;
                return false;
            }

            if (context?.EnvironmentVariables is not null &&
                context.EnvironmentVariables.TryGetValue(envName, out var mappedValue))
            {
                replacement = mappedValue;
                return true;
            }

            if (context?.EnvironmentLookup is not null)
            {
                var lookedUp = context.EnvironmentLookup(envName);
                if (lookedUp is not null)
                {
                    replacement = lookedUp;
                    return true;
                }
            }

            // Standard VS Code behavior: ${env:NAME} resolves to empty string if unset.
            replacement = Environment.GetEnvironmentVariable(envName) ?? string.Empty;
            return true;
        }

        switch (token)
        {
            case "workspaceFolder":
                if (!string.IsNullOrEmpty(context?.WorkspaceFolder))
                {
                    replacement = context.WorkspaceFolder;
                    return true;
                }
                replacement = string.Empty;
                return false;

            case "workspaceFolderBasename":
                if (!string.IsNullOrEmpty(context?.WorkspaceFolder))
                {
                    var trimmed = context.WorkspaceFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    replacement = Path.GetFileName(trimmed);
                    return true;
                }
                replacement = string.Empty;
                return false;

            case "file":
                if (!string.IsNullOrEmpty(context?.ActiveFilePath))
                {
                    replacement = context.ActiveFilePath;
                    return true;
                }
                replacement = string.Empty;
                return false;

            case "fileDirname":
                if (!string.IsNullOrEmpty(context?.ActiveFilePath))
                {
                    replacement = Path.GetDirectoryName(context.ActiveFilePath) ?? string.Empty;
                    return true;
                }
                replacement = string.Empty;
                return false;

            case "fileBasename":
                if (!string.IsNullOrEmpty(context?.ActiveFilePath))
                {
                    replacement = Path.GetFileName(context.ActiveFilePath);
                    return true;
                }
                replacement = string.Empty;
                return false;

            default:
                replacement = string.Empty;
                return false;
        }
    }

    private static LaunchJsonParseResult ParseJsoncResult(
        JsoncParseResult jsonc,
        LaunchJsonVariableContext? context)
    {
        var diagnostics = new List<LaunchJsonDiagnostic>();
        var configurations = new List<LaunchConfiguration>();

        if (!jsonc.Succeeded)
        {
            for (int i = 0; i < jsonc.Diagnostics.Count; i++)
            {
                var d = jsonc.Diagnostics[i];
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.JsonSyntaxError,
                    Severity: LaunchJsonDiagnosticSeverity.Error,
                    Message: $"JSONC syntax error ({d.Code}) at line {d.Line}, column {d.Column}.",
                    Line: d.Line,
                    Column: d.Column));
            }
            return new LaunchJsonParseResult(false, null, configurations, diagnostics);
        }

        if (jsonc.IsEmpty || jsonc.RootElement is not { ValueKind: JsonValueKind.Object } root)
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.InvalidRootShape,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: "launch.json root must be a JSON object."));
            return new LaunchJsonParseResult(false, null, configurations, diagnostics);
        }

        string? version = null;
        if (root.TryGetProperty("version", out var versionProp))
        {
            if (versionProp.ValueKind == JsonValueKind.String)
            {
                version = versionProp.GetString();
            }
            else if (versionProp.ValueKind != JsonValueKind.Null)
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.InvalidFieldType,
                    Severity: LaunchJsonDiagnosticSeverity.Warning,
                    Message: "Field 'version' should be a string (for example, \"0.2.0\")."));
            }
        }
        else
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.MissingVersion,
                Severity: LaunchJsonDiagnosticSeverity.Warning,
                Message: "Missing 'version' property in launch.json."));
        }

        if (!root.TryGetProperty("configurations", out var configsProp))
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.MissingConfigurations,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: "Missing required 'configurations' array in launch.json."));
            return new LaunchJsonParseResult(false, version, configurations, diagnostics);
        }

        if (configsProp.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.InvalidConfigurationsShape,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: "Field 'configurations' must be a JSON array."));
            return new LaunchJsonParseResult(false, version, configurations, diagnostics);
        }

        HashSet<string> seenNames = [with(StringComparer.OrdinalIgnoreCase)];
        int index = 0;
        foreach (var item in configsProp.EnumerateArray())
        {
            TryParseConfiguration(item, index, context, seenNames, configurations, diagnostics);
            index++;
        }

        var compounds = new List<LaunchCompoundConfiguration>();
        if (root.TryGetProperty("compounds", out var compoundsProp) && compoundsProp.ValueKind != JsonValueKind.Null)
        {
            if (compoundsProp.ValueKind != JsonValueKind.Array)
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.InvalidCompoundsShape,
                    Severity: LaunchJsonDiagnosticSeverity.Error,
                    Message: "Field 'compounds' must be a JSON array."));
            }
            else
            {
                HashSet<string> knownConfigNames = [with(StringComparer.OrdinalIgnoreCase)];
                for (int i = 0; i < configurations.Count; i++)
                    knownConfigNames.Add(configurations[i].Name);

                HashSet<string> seenCompoundNames = [with(StringComparer.OrdinalIgnoreCase)];
                int compoundIndex = 0;
                foreach (var compoundItem in compoundsProp.EnumerateArray())
                {
                    TryParseCompound(
                        compoundItem,
                        compoundIndex,
                        context,
                        knownConfigNames,
                        seenCompoundNames,
                        compounds,
                        diagnostics);
                    compoundIndex++;
                }
            }
        }

        bool hasError = false;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Severity == LaunchJsonDiagnosticSeverity.Error)
            {
                hasError = true;
                break;
            }
        }

        return new LaunchJsonParseResult(!hasError, version, configurations, diagnostics, compounds);
    }

    private static void TryParseCompound(
        JsonElement item,
        int index,
        LaunchJsonVariableContext? context,
        HashSet<string> knownConfigurationNames,
        HashSet<string> seenCompoundNames,
        List<LaunchCompoundConfiguration> compounds,
        List<LaunchJsonDiagnostic> diagnostics)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.InvalidCompoundShape,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: $"Compound configuration at index {index} must be a JSON object.",
                ConfigurationIndex: index));
            return;
        }

        bool entryHasError = false;
        var unresolved = new List<string>();

        string? name = null;
        if (!item.TryGetProperty("name", out var nameProp) ||
            nameProp.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(nameProp.GetString()))
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.MissingName,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: $"Compound configuration at index {index} is missing a non-empty 'name'.",
                ConfigurationIndex: index));
            entryHasError = true;
        }
        else
        {
            var expandedName = ExpandVariables(nameProp.GetString()!, context, unresolved).Trim();
            if (string.IsNullOrWhiteSpace(expandedName))
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.MissingName,
                    Severity: LaunchJsonDiagnosticSeverity.Error,
                    Message: $"Compound configuration at index {index} has an empty 'name'.",
                    ConfigurationIndex: index));
                entryHasError = true;
            }
            else
            {
                name = expandedName;
                if (!seenCompoundNames.Add(name))
                {
                    diagnostics.Add(new LaunchJsonDiagnostic(
                        Code: LaunchJsonDiagnosticCode.DuplicateName,
                        Severity: LaunchJsonDiagnosticSeverity.Warning,
                        Message: $"Duplicate compound launch configuration name '{name}'.",
                        ConfigurationName: name,
                        ConfigurationIndex: index));
                }
            }
        }

        var memberConfigs = new List<string>();
        if (!item.TryGetProperty("configurations", out var memberProp) ||
            memberProp.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.MissingCompoundConfigurations,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: $"Compound '{name ?? $"#{index}"}' is missing required 'configurations' array.",
                ConfigurationName: name,
                ConfigurationIndex: index));
            entryHasError = true;
        }
        else
        {
            int memberIndex = 0;
            foreach (var member in memberProp.EnumerateArray())
            {
                string? refName = null;
                if (member.ValueKind == JsonValueKind.String)
                {
                    refName = member.GetString();
                }
                else if (member.ValueKind == JsonValueKind.Object &&
                         member.TryGetProperty("name", out var refNameProp) &&
                         refNameProp.ValueKind == JsonValueKind.String)
                {
                    refName = refNameProp.GetString();
                }

                if (string.IsNullOrWhiteSpace(refName))
                {
                    diagnostics.Add(new LaunchJsonDiagnostic(
                        Code: LaunchJsonDiagnosticCode.InvalidFieldType,
                        Severity: LaunchJsonDiagnosticSeverity.Error,
                        Message: $"Compound '{name ?? $"#{index}"}' field 'configurations[{memberIndex}]' must be a non-empty string or object with 'name'.",
                        ConfigurationName: name,
                        ConfigurationIndex: index));
                    entryHasError = true;
                }
                else
                {
                    var expandedRef = ExpandVariables(refName, context, unresolved).Trim();
                    memberConfigs.Add(expandedRef);
                    if (!knownConfigurationNames.Contains(expandedRef))
                    {
                        diagnostics.Add(new LaunchJsonDiagnostic(
                            Code: LaunchJsonDiagnosticCode.UnknownCompoundConfiguration,
                            Severity: LaunchJsonDiagnosticSeverity.Warning,
                            Message: $"Compound '{name ?? $"#{index}"}' references unknown launch configuration '{expandedRef}'.",
                            ConfigurationName: name,
                            ConfigurationIndex: index));
                    }
                }
                memberIndex++;
            }

            if (memberConfigs.Count == 0 && !entryHasError)
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.MissingCompoundConfigurations,
                    Severity: LaunchJsonDiagnosticSeverity.Error,
                    Message: $"Compound '{name ?? $"#{index}"}' must list at least one configuration.",
                    ConfigurationName: name,
                    ConfigurationIndex: index));
                entryHasError = true;
            }
        }

        bool stopAll = ReadOptionalBool(item, "stopAll", name, index, diagnostics, ref entryHasError);

        string? preLaunchTask = null;
        if (item.TryGetProperty("preLaunchTask", out var preTaskProp) && preTaskProp.ValueKind != JsonValueKind.Null)
        {
            if (preTaskProp.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.InvalidFieldType,
                    Severity: LaunchJsonDiagnosticSeverity.Error,
                    Message: $"Compound '{name ?? $"#{index}"}' field 'preLaunchTask' must be a string.",
                    ConfigurationName: name,
                    ConfigurationIndex: index));
                entryHasError = true;
            }
            else
            {
                preLaunchTask = ExpandVariables(preTaskProp.GetString()!, context, unresolved);
            }
        }

        if (unresolved.Count > 0)
        {
            HashSet<string> emitted = [with(StringComparer.Ordinal)];
            for (int i = 0; i < unresolved.Count; i++)
            {
                if (emitted.Add(unresolved[i]))
                {
                    diagnostics.Add(new LaunchJsonDiagnostic(
                        Code: LaunchJsonDiagnosticCode.UnresolvedVariable,
                        Severity: LaunchJsonDiagnosticSeverity.Warning,
                        Message: $"Compound '{name ?? $"#{index}"}' contains unresolved variable '${{{unresolved[i]}}}'.",
                        ConfigurationName: name,
                        ConfigurationIndex: index));
                }
            }
        }

        if (entryHasError)
            return;

        compounds.Add(new LaunchCompoundConfiguration(
            Name: name!,
            Configurations: memberConfigs,
            StopAll: stopAll,
            PreLaunchTask: preLaunchTask));
    }

    private static void TryParseConfiguration(
        JsonElement item,
        int index,
        LaunchJsonVariableContext? context,
        HashSet<string> seenNames,
        List<LaunchConfiguration> configurations,
        List<LaunchJsonDiagnostic> diagnostics)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.InvalidConfigurationShape,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: $"Configuration at index {index} must be a JSON object.",
                ConfigurationIndex: index));
            return;
        }

        bool entryHasError = false;

        string? name = null;
        if (!item.TryGetProperty("name", out var nameProp) ||
            nameProp.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(nameProp.GetString()))
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.MissingName,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: $"Configuration at index {index} is missing a non-empty 'name'.",
                ConfigurationIndex: index));
            entryHasError = true;
        }
        else
        {
            name = nameProp.GetString()!.Trim();
            if (!seenNames.Add(name))
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.DuplicateName,
                    Severity: LaunchJsonDiagnosticSeverity.Warning,
                    Message: $"Duplicate launch configuration name '{name}'.",
                    ConfigurationName: name,
                    ConfigurationIndex: index));
            }
        }

        string? type = null;
        if (!item.TryGetProperty("type", out var typeProp) ||
            typeProp.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(typeProp.GetString()))
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.MissingType,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: $"Configuration '{name ?? $"#{index}"}' is missing a non-empty 'type'.",
                ConfigurationName: name,
                ConfigurationIndex: index));
            entryHasError = true;
        }
        else
        {
            type = typeProp.GetString()!.Trim();
        }

        string? request = null;
        if (!item.TryGetProperty("request", out var requestProp) ||
            requestProp.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(requestProp.GetString()))
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.MissingRequest,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: $"Configuration '{name ?? $"#{index}"}' is missing required 'request' ('launch' or 'attach').",
                ConfigurationName: name,
                ConfigurationIndex: index));
            entryHasError = true;
        }
        else
        {
            request = requestProp.GetString()!.Trim();
            if (request is not ("launch" or "attach"))
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.InvalidRequest,
                    Severity: LaunchJsonDiagnosticSeverity.Error,
                    Message: $"Configuration '{name ?? $"#{index}"}' has invalid request '{request}'. Expected 'launch' or 'attach'.",
                    ConfigurationName: name,
                    ConfigurationIndex: index));
                entryHasError = true;
            }
        }

        var unresolved = new List<string>();
        var rawArguments = ExpandJsonObject(item, context, unresolved);
        if (name is not null && rawArguments["name"] is JsonValue expandedNameVal &&
            expandedNameVal.TryGetValue<string>(out var expandedName) &&
            !string.IsNullOrWhiteSpace(expandedName))
        {
            name = expandedName.Trim();
        }

        if (unresolved.Count > 0)
        {
            HashSet<string> emitted = [with(StringComparer.Ordinal)];
            for (int i = 0; i < unresolved.Count; i++)
            {
                if (emitted.Add(unresolved[i]))
                {
                    diagnostics.Add(new LaunchJsonDiagnostic(
                        Code: LaunchJsonDiagnosticCode.UnresolvedVariable,
                        Severity: LaunchJsonDiagnosticSeverity.Warning,
                        Message: $"Configuration '{name ?? $"#{index}"}' contains unresolved variable '${{{unresolved[i]}}}'.",
                        ConfigurationName: name,
                        ConfigurationIndex: index));
                }
            }
        }

        string? program = ReadOptionalExpandedString(item, rawArguments, "program", name, index, diagnostics, ref entryHasError);
        string? cwd = ReadOptionalExpandedString(item, rawArguments, "cwd", name, index, diagnostics, ref entryHasError);
        string? console = ReadOptionalExpandedString(item, rawArguments, "console", name, index, diagnostics, ref entryHasError);
        string? preLaunchTask = ReadOptionalExpandedString(item, rawArguments, "preLaunchTask", name, index, diagnostics, ref entryHasError);
        string? postDebugTask = ReadOptionalExpandedString(item, rawArguments, "postDebugTask", name, index, diagnostics, ref entryHasError);

        bool stopOnEntry = ReadOptionalBool(item, "stopOnEntry", name, index, diagnostics, ref entryHasError);
        bool stopAtEntry = ReadOptionalBool(item, "stopAtEntry", name, index, diagnostics, ref entryHasError);
        stopOnEntry = stopOnEntry || stopAtEntry;
        bool noDebug = ReadOptionalBool(item, "noDebug", name, index, diagnostics, ref entryHasError);

        IReadOnlyList<string>? args = null;
        if (item.TryGetProperty("args", out var argsProp) && argsProp.ValueKind != JsonValueKind.Null)
        {
            if (argsProp.ValueKind != JsonValueKind.Array)
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.InvalidArgs,
                    Severity: LaunchJsonDiagnosticSeverity.Error,
                    Message: $"Configuration '{name ?? $"#{index}"}' field 'args' must be an array of strings.",
                    ConfigurationName: name,
                    ConfigurationIndex: index));
                entryHasError = true;
            }
            else
            {
                var argList = new List<string>();
                if (rawArguments["args"] is JsonArray expandedArgs)
                {
                    int argIndex = 0;
                    foreach (var argItem in argsProp.EnumerateArray())
                    {
                        if (argItem.ValueKind != JsonValueKind.String)
                        {
                            diagnostics.Add(new LaunchJsonDiagnostic(
                                Code: LaunchJsonDiagnosticCode.InvalidArgs,
                                Severity: LaunchJsonDiagnosticSeverity.Error,
                                Message: $"Configuration '{name ?? $"#{index}"}' field 'args[{argIndex}]' must be a string.",
                                ConfigurationName: name,
                                ConfigurationIndex: index));
                            entryHasError = true;
                        }
                        else
                        {
                            argList.Add(expandedArgs[argIndex]?.GetValue<string>() ?? string.Empty);
                        }
                        argIndex++;
                    }
                }
                args = argList;
            }
        }

        IReadOnlyDictionary<string, string>? env = null;
        if (item.TryGetProperty("env", out var envProp) && envProp.ValueKind != JsonValueKind.Null)
        {
            if (envProp.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new LaunchJsonDiagnostic(
                    Code: LaunchJsonDiagnosticCode.InvalidEnvironment,
                    Severity: LaunchJsonDiagnosticSeverity.Error,
                    Message: $"Configuration '{name ?? $"#{index}"}' field 'env' must be a JSON object.",
                    ConfigurationName: name,
                    ConfigurationIndex: index));
                entryHasError = true;
            }
            else
            {
                var envMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var expandedEnvObj = rawArguments["env"] as JsonObject;
                foreach (var envEntry in envProp.EnumerateObject())
                {
                    var key = envEntry.Name;
                    if (!LanguageServerConfigParser.IsValidEnvironmentVariableName(key))
                    {
                        diagnostics.Add(new LaunchJsonDiagnostic(
                            Code: LaunchJsonDiagnosticCode.InvalidEnvironment,
                            Severity: LaunchJsonDiagnosticSeverity.Error,
                            Message: $"Configuration '{name ?? $"#{index}"}' has invalid environment variable name '{DiagnosticSanitizer.SanitizeToken(key)}'.",
                            ConfigurationName: name,
                            ConfigurationIndex: index));
                        entryHasError = true;
                        continue;
                    }

                    if (LanguageServerConfigParser.IsDisallowedEnvironmentVariable(key))
                    {
                        diagnostics.Add(new LaunchJsonDiagnostic(
                            Code: LaunchJsonDiagnosticCode.DisallowedEnvironmentVariable,
                            Severity: LaunchJsonDiagnosticSeverity.Error,
                            Message: $"Configuration '{name ?? $"#{index}"}' specifies disallowed environment variable '{key}'.",
                            ConfigurationName: name,
                            ConfigurationIndex: index));
                        entryHasError = true;
                        continue;
                    }

                    if (envEntry.Value.ValueKind == JsonValueKind.Null)
                        continue;

                    if (envEntry.Value.ValueKind != JsonValueKind.String)
                    {
                        diagnostics.Add(new LaunchJsonDiagnostic(
                            Code: LaunchJsonDiagnosticCode.InvalidEnvironment,
                            Severity: LaunchJsonDiagnosticSeverity.Error,
                            Message: $"Configuration '{name ?? $"#{index}"}' environment variable '{key}' must have a string value.",
                            ConfigurationName: name,
                            ConfigurationIndex: index));
                        entryHasError = true;
                        continue;
                    }

                    var expandedValue = expandedEnvObj?[key]?.GetValue<string>() ?? string.Empty;
                    if (!LanguageServerConfigParser.IsValidEnvironmentVariableValue(expandedValue))
                    {
                        diagnostics.Add(new LaunchJsonDiagnostic(
                            Code: LaunchJsonDiagnosticCode.InvalidEnvironment,
                            Severity: LaunchJsonDiagnosticSeverity.Error,
                            Message: $"Configuration '{name ?? $"#{index}"}' environment variable '{key}' contains invalid control characters.",
                            ConfigurationName: name,
                            ConfigurationIndex: index));
                        entryHasError = true;
                        continue;
                    }

                    envMap[key] = expandedValue;
                }

                if (envMap.Count > 0)
                    env = envMap.AsReadOnly();
            }
        }

        if (entryHasError)
            return;

        configurations.Add(new LaunchConfiguration(
            Name: name!,
            Type: type!,
            Request: request!,
            Program: program,
            Args: args,
            Cwd: cwd,
            Env: env,
            StopOnEntry: stopOnEntry,
            Console: console,
            PreLaunchTask: preLaunchTask,
            PostDebugTask: postDebugTask,
            NoDebug: noDebug,
            RawArguments: rawArguments));
    }

    private static string? ReadOptionalExpandedString(
        JsonElement rawElement,
        JsonObject expandedObject,
        string propertyName,
        string? configName,
        int index,
        List<LaunchJsonDiagnostic> diagnostics,
        ref bool entryHasError)
    {
        if (!rawElement.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return null;

        if (prop.ValueKind != JsonValueKind.String)
        {
            diagnostics.Add(new LaunchJsonDiagnostic(
                Code: LaunchJsonDiagnosticCode.InvalidFieldType,
                Severity: LaunchJsonDiagnosticSeverity.Error,
                Message: $"Configuration '{configName ?? $"#{index}"}' field '{propertyName}' must be a string.",
                ConfigurationName: configName,
                ConfigurationIndex: index));
            entryHasError = true;
            return null;
        }

        return expandedObject[propertyName]?.GetValue<string>();
    }

    private static bool ReadOptionalBool(
        JsonElement rawElement,
        string propertyName,
        string? configName,
        int index,
        List<LaunchJsonDiagnostic> diagnostics,
        ref bool entryHasError)
    {
        if (!rawElement.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return false;

        if (prop.ValueKind == JsonValueKind.True)
            return true;
        if (prop.ValueKind == JsonValueKind.False)
            return false;

        diagnostics.Add(new LaunchJsonDiagnostic(
            Code: LaunchJsonDiagnosticCode.InvalidFieldType,
            Severity: LaunchJsonDiagnosticSeverity.Error,
            Message: $"Configuration '{configName ?? $"#{index}"}' field '{propertyName}' must be a boolean.",
            ConfigurationName: configName,
            ConfigurationIndex: index));
        entryHasError = true;
        return false;
    }

    private static JsonObject ExpandJsonObject(
        JsonElement obj,
        LaunchJsonVariableContext? context,
        List<string> unresolved)
    {
        var result = new JsonObject();
        foreach (var prop in obj.EnumerateObject())
            result[prop.Name] = ExpandJsonNode(prop.Value, context, unresolved);
        return result;
    }

    private static JsonNode? ExpandJsonNode(
        JsonElement element,
        LaunchJsonVariableContext? context,
        List<string> unresolved)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                return ExpandJsonObject(element, context, unresolved);

            case JsonValueKind.Array:
            {
                var array = new JsonArray();
                foreach (var item in element.EnumerateArray())
                    array.Add(ExpandJsonNode(item, context, unresolved));
                return array;
            }

            case JsonValueKind.String:
            {
                var raw = element.GetString() ?? string.Empty;
                var expanded = ExpandVariables(raw, context, unresolved);
                return JsonValue.Create(expanded);
            }

            default:
                return DapJsonHelpers.ToJsonNode(element);
        }
    }
}
