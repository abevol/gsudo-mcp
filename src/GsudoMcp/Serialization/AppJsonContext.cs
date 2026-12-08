using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GsudoMcp.Audit;
using GsudoMcp.Config;
using GsudoMcp.Process;
using Microsoft.Extensions.AI;
using ModelContextProtocol;

namespace GsudoMcp.Serialization;

public sealed record UacStatusResponse(
    int CallerPid,
    string UserName,
    bool IsElevated,
    bool IsAdminMember,
    string IntegrityLevel,
    string CacheMode,
    bool CacheAvailable,
    int CacheSessionsCount,
    bool IsRedirected,
    string GsudoPath,
    int ServerPid,
    string PolicyMode,
    int MaxCacheDurationSec,
    int MaxTimeoutSec,
    string AuditLogPath);

public sealed record UacStatusErrorResponse(
    string Error,
    string GsudoPath,
    int ServerPid,
    string PolicyMode);

public sealed record UacErrorResponse(string Error);

public sealed record UacCacheStartSuccessResponse(
    bool Started,
    int ServerPid,
    int DurationSec,
    string DurationFormatted,
    long DurationMs,
    GsudoStatus? Status);

public sealed record UacCacheStartFailureResponse(
    bool Started,
    int ServerPid,
    string RequestedDuration,
    bool TimedOut,
    int? ExitCode,
    string Stdout,
    string Stderr,
    string Hint,
    GsudoStatus? Status);

public sealed record UacCacheStartExceptionResponse(bool Started, string Error);

public sealed record UacBlockedResponse(
    bool Blocked,
    string Executable,
    string NormalizedExecutable,
    string? Reason);

public sealed record UacRunResponse(
    string Executable,
    string NormalizedExecutable,
    string Tier,
    int? ExitCode,
    bool TimedOut,
    long DurationMs,
    string Stdout,
    string Stderr,
    bool StdoutTruncated,
    bool StderrTruncated);

public sealed record UacCacheStopSuccessResponse(
    bool Stopped,
    string Scope,
    int? ExitCode,
    string Stdout,
    string Stderr);

public sealed record UacCacheStopErrorResponse(bool Stopped, string Error);

public sealed record EffectivePolicySnapshot(
    string Mode,
    IReadOnlyList<string> AllowedExecutables,
    IReadOnlyList<string> ExtraDenyPatterns,
    IReadOnlyList<string> HardBlockedSummary,
    int DefaultCacheDurationSec,
    int MaxCacheDurationSec,
    int DefaultTimeoutSec,
    int MaxTimeoutSec,
    int MaxOutputBytes);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(PolicyFileConfig))]
public sealed partial class PolicyJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AuditEvent))]
public sealed partial class AuditJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UacStatusResponse))]
[JsonSerializable(typeof(UacStatusErrorResponse))]
[JsonSerializable(typeof(UacErrorResponse))]
[JsonSerializable(typeof(UacCacheStartSuccessResponse))]
[JsonSerializable(typeof(UacCacheStartFailureResponse))]
[JsonSerializable(typeof(UacCacheStartExceptionResponse))]
[JsonSerializable(typeof(UacBlockedResponse))]
[JsonSerializable(typeof(UacRunResponse))]
[JsonSerializable(typeof(UacCacheStopSuccessResponse))]
[JsonSerializable(typeof(UacCacheStopErrorResponse))]
[JsonSerializable(typeof(EffectivePolicySnapshot))]
[JsonSerializable(typeof(GsudoStatus))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(bool))]
public sealed partial class ToolJsonContext : JsonSerializerContext;

public static class AppJsonOptions
{
    public static JsonSerializerOptions CreateMcpToolSerializerOptions()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
        options.TypeInfoResolverChain.Add(ToolJsonContext.Default);
        return options;
    }

    public static AIJsonSchemaCreateOptions CreatePortableSchemaOptions()
    {
        return new AIJsonSchemaCreateOptions
        {
            TransformSchemaNode = static (_, node) =>
            {
                if (node is not JsonObject obj)
                {
                    return node;
                }

                if (obj["type"] is JsonArray typeArray)
                {
                    string? primaryType = null;
                    foreach (var entry in typeArray)
                    {
                        var val = entry?.GetValue<string>();
                        if (!string.IsNullOrEmpty(val) && !val.Equals("null", StringComparison.Ordinal))
                        {
                            primaryType = val;
                            break;
                        }
                    }

                    if (primaryType is not null)
                    {
                        obj["type"] = primaryType;
                    }
                }

                if (obj.TryGetPropertyValue("default", out var defaultVal) && defaultVal is null)
                {
                    obj.Remove("default");
                }

                return node;
            }
        };
    }
}
