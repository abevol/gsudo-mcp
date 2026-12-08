using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GsudoMcp.Config;

public enum PolicyMode
{
    Guarded,
    Strict
}

public sealed record PolicyFileConfig
{
    [JsonPropertyName("mode")]
    public string? Mode { get; init; }

    [JsonPropertyName("allowExecutables")]
    public string[]? AllowExecutables { get; init; }

    [JsonPropertyName("extraAllowExecutables")]
    public string[]? ExtraAllowExecutables { get; init; }

    [JsonPropertyName("extraDenyPatterns")]
    public string[]? ExtraDenyPatterns { get; init; }

    [JsonPropertyName("maxCacheDurationSec")]
    public int? MaxCacheDurationSec { get; init; }

    [JsonPropertyName("defaultCacheDurationSec")]
    public int? DefaultCacheDurationSec { get; init; }

    [JsonPropertyName("maxTimeoutSec")]
    public int? MaxTimeoutSec { get; init; }

    [JsonPropertyName("defaultTimeoutSec")]
    public int? DefaultTimeoutSec { get; init; }

    [JsonPropertyName("maxOutputBytes")]
    public int? MaxOutputBytes { get; init; }

    [JsonPropertyName("auditLogPath")]
    public string? AuditLogPath { get; init; }
}

public sealed record RuntimeConfig
{
    public required string GsudoPath { get; init; }
    public required PolicyMode Mode { get; init; }
    public required IReadOnlyList<string> AllowExecutables { get; init; }
    public required IReadOnlyList<string> ExtraAllowExecutables { get; init; }
    public required IReadOnlyList<Regex> ExtraDenyPatterns { get; init; }
    public required int MaxCacheDurationSec { get; init; }
    public required int DefaultCacheDurationSec { get; init; }
    public required int MaxTimeoutSec { get; init; }
    public required int DefaultTimeoutSec { get; init; }
    public required int MaxOutputBytes { get; init; }
    public required string AuditLogPath { get; init; }
}

public static class RuntimeConfigLoader
{
    private const int HardMaxCacheSec = 1800;

    private static readonly JsonSerializerOptions PolicyJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Resolve gsudo.exe across GSUDO_PATH, Scoop install path, PATH, and standard Program Files paths.
    /// </summary>
    public static string ResolveGsudoPath(
        Func<string, string?>? getEnv = null,
        Func<string, bool>? fileExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;

        var candidates = new List<string>();

        var envOverride = getEnv("GSUDO_PATH")?.Trim();
        if (!string.IsNullOrEmpty(envOverride))
        {
            candidates.Add(envOverride);
        }

        var userProfile = getEnv("USERPROFILE")?.Trim();
        if (!string.IsNullOrEmpty(userProfile))
        {
            candidates.Add(Path.Combine(userProfile, "scoop", "apps", "gsudo", "current", "gsudo.exe"));
        }

        var pathEnv = getEnv("PATH") ?? getEnv("Path") ?? string.Empty;
        foreach (var entry in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var trimmed = entry.Trim('"');
            if (!string.IsNullOrEmpty(trimmed))
            {
                candidates.Add(Path.Combine(trimmed, "gsudo.exe"));
            }
        }

        var localAppData = getEnv("LOCALAPPDATA")?.Trim();
        if (!string.IsNullOrEmpty(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "gsudo.exe"));
        }

        candidates.Add(@"C:\tools\gsudo\Current\gsudo.exe");
        candidates.Add(@"C:\ProgramData\chocolatey\bin\gsudo.exe");
        candidates.Add(@"C:\Program Files\gsudo\Current\gsudo.exe");
        candidates.Add(@"C:\Program Files (x86)\gsudo\Current\gsudo.exe");

        foreach (var candidate in candidates)
        {
            if (fileExists(candidate))
            {
                return candidate;
            }
        }

        return !string.IsNullOrEmpty(envOverride) ? envOverride : "gsudo.exe";
    }

    public static RuntimeConfig Load(
        Func<string, string?>? getEnv = null,
        Func<string, bool>? fileExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;

        var policyFilePath = getEnv("GSUDO_MCP_POLICY")?.Trim();
        var fileConfig = !string.IsNullOrEmpty(policyFilePath)
            ? LoadPolicyFile(policyFilePath)
            : new PolicyFileConfig();

        var mode = ParseMode(getEnv("GSUDO_MCP_MODE"), fileConfig.Mode);

        var maxCacheDurationSec =
            ParseBoundedEnvInt(getEnv("GSUDO_MCP_MAX_CACHE_SEC"), "GSUDO_MCP_MAX_CACHE_SEC", 30, HardMaxCacheSec)
            ?? ValidateRange(fileConfig.MaxCacheDurationSec, "maxCacheDurationSec", 30, HardMaxCacheSec)
            ?? 600;

        var rawDefaultCache =
            ValidateRange(fileConfig.DefaultCacheDurationSec, "defaultCacheDurationSec", 30, HardMaxCacheSec)
            ?? 300;
        var defaultCacheDurationSec = Math.Min(rawDefaultCache, maxCacheDurationSec);

        var maxTimeoutSec =
            ParseBoundedEnvInt(getEnv("GSUDO_MCP_MAX_TIMEOUT_SEC"), "GSUDO_MCP_MAX_TIMEOUT_SEC", 1, 1800)
            ?? ValidateRange(fileConfig.MaxTimeoutSec, "maxTimeoutSec", 1, 1800)
            ?? 300;

        var rawDefaultTimeout =
            ValidateRange(fileConfig.DefaultTimeoutSec, "defaultTimeoutSec", 1, 1800)
            ?? 60;
        var defaultTimeoutSec = Math.Min(rawDefaultTimeout, maxTimeoutSec);

        var maxOutputBytes =
            ParseBoundedEnvInt(getEnv("GSUDO_MCP_MAX_OUTPUT_BYTES"), "GSUDO_MCP_MAX_OUTPUT_BYTES", 1024, 1048576)
            ?? ValidateRange(fileConfig.MaxOutputBytes, "maxOutputBytes", 1024, 1048576)
            ?? 65536;

        var auditLogPath = getEnv("GSUDO_MCP_AUDIT_LOG")?.Trim();
        if (string.IsNullOrEmpty(auditLogPath))
        {
            auditLogPath = fileConfig.AuditLogPath?.Trim();
        }
        if (string.IsNullOrEmpty(auditLogPath))
        {
            auditLogPath = DefaultAuditLogPath(getEnv);
        }

        var extraDenyPatterns = new List<Regex>();
        if (fileConfig.ExtraDenyPatterns is not null)
        {
            foreach (var pattern in fileConfig.ExtraDenyPatterns)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    throw new InvalidOperationException("extraDenyPatterns must not contain empty patterns.");
                }
                try
                {
                    extraDenyPatterns.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled));
                }
                catch (ArgumentException ex)
                {
                    throw new InvalidOperationException($"Invalid regex in extraDenyPatterns \"{pattern}\": {ex.Message}", ex);
                }
            }
        }

        return new RuntimeConfig
        {
            GsudoPath = ResolveGsudoPath(getEnv, fileExists),
            Mode = mode,
            AllowExecutables = ValidateNonEmptyList(fileConfig.AllowExecutables, "allowExecutables"),
            ExtraAllowExecutables = ValidateNonEmptyList(fileConfig.ExtraAllowExecutables, "extraAllowExecutables"),
            ExtraDenyPatterns = extraDenyPatterns,
            MaxCacheDurationSec = maxCacheDurationSec,
            DefaultCacheDurationSec = defaultCacheDurationSec,
            MaxTimeoutSec = maxTimeoutSec,
            DefaultTimeoutSec = defaultTimeoutSec,
            MaxOutputBytes = maxOutputBytes,
            AuditLogPath = auditLogPath
        };
    }

    private static PolicyFileConfig LoadPolicyFile(string policyFilePath)
    {
        var raw = File.ReadAllText(policyFilePath);
        try
        {
            return JsonSerializer.Deserialize<PolicyFileConfig>(raw, PolicyJsonOptions)
                ?? throw new InvalidOperationException($"Policy file \"{policyFilePath}\" deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse policy JSON file \"{policyFilePath}\": {ex.Message}", ex);
        }
    }

    private static PolicyMode ParseMode(string? envMode, string? fileMode)
    {
        var raw = !string.IsNullOrWhiteSpace(envMode) ? envMode.Trim() : fileMode?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return PolicyMode.Guarded;
        }
        if (raw.Equals("guarded", StringComparison.OrdinalIgnoreCase))
        {
            return PolicyMode.Guarded;
        }
        if (raw.Equals("strict", StringComparison.OrdinalIgnoreCase))
        {
            return PolicyMode.Strict;
        }
        throw new InvalidOperationException($"Invalid policy mode \"{raw}\": expected \"guarded\" or \"strict\".");
    }

    private static int? ParseBoundedEnvInt(string? raw, string name, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        if (!int.TryParse(raw.Trim(), out var value) || value < min || value > max)
        {
            throw new InvalidOperationException($"Invalid environment variable {name}=\"{raw}\": expected integer in [{min}, {max}].");
        }
        return value;
    }

    private static int? ValidateRange(int? value, string name, int min, int max)
    {
        if (value is null)
        {
            return null;
        }
        if (value < min || value > max)
        {
            throw new InvalidOperationException($"Invalid policy config {name}={value}: expected integer in [{min}, {max}].");
        }
        return value;
    }

    private static string[] ValidateNonEmptyList(string[]? values, string name)
    {
        if (values is null)
        {
            return [];
        }
        foreach (var item in values)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                throw new InvalidOperationException($"{name} must not contain empty executable entries.");
            }
        }
        return values;
    }

    private static string DefaultAuditLogPath(Func<string, string?> getEnv)
    {
        var localAppData = getEnv("LOCALAPPDATA")?.Trim();
        if (!string.IsNullOrEmpty(localAppData))
        {
            return Path.Combine(localAppData, "gsudo-mcp", "audit.jsonl");
        }
        return Path.Combine(Directory.GetCurrentDirectory(), "logs", "audit.jsonl");
    }
}
