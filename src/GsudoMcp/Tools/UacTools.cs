using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using GsudoMcp.Audit;
using GsudoMcp.Config;
using GsudoMcp.Policy;
using GsudoMcp.Process;
using GsudoMcp.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GsudoMcp.Tools;

[McpServerToolType]
public sealed class UacTools
{
    private const string UacBoundaryPrefix =
        "ONLY for system-level operations requiring Windows Administrator (High Integrity / UAC) privilege (e.g., Windows services, firewall rules, drivers, symlinks, HKLM registry). NEVER use this to bypass an AI agent sandbox or run ordinary unelevated user commands.";

    private readonly RuntimeConfig _config;
    private readonly GsudoClient _gsudo;
    private readonly AuditLogger _audit;

    public UacTools(RuntimeConfig config, GsudoClient gsudo, AuditLogger audit)
    {
        _config = config;
        _gsudo = gsudo;
        _audit = audit;
    }

    [McpServerTool(
        Name = "uac_status",
        Title = "Windows UAC & gsudo Status",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description($"{UacBoundaryPrefix} Read-only inspection of current Windows integrity level, admin membership, gsudo path, policy mode, and scoped UAC cache session availability.")]
    public async Task<CallToolResult> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await _gsudo.GetStatusAsync(cancellationToken: cancellationToken);
            var payload = new UacStatusResponse(
                CallerPid: status.CallerPid,
                UserName: status.UserName,
                IsElevated: status.IsElevated,
                IsAdminMember: status.IsAdminMember,
                IntegrityLevel: status.IntegrityLevel,
                CacheMode: status.CacheMode,
                CacheAvailable: status.CacheAvailable,
                CacheSessionsCount: status.CacheSessionsCount,
                IsRedirected: status.IsRedirected,
                GsudoPath: status.GsudoPath,
                ServerPid: status.ServerPid,
                PolicyMode: _config.Mode.ToString().ToLowerInvariant(),
                MaxCacheDurationSec: _config.MaxCacheDurationSec,
                MaxTimeoutSec: _config.MaxTimeoutSec,
                AuditLogPath: _audit.LogPath);

            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_status",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "allowed",
                    Tier = "readonly",
                    ExitCode = 0
                },
                cancellationToken);

            return JsonResult(payload, ToolJsonContext.Default.UacStatusResponse);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_status",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "allowed",
                    Tier = "readonly",
                    Error = ex.Message
                },
                cancellationToken);

            return JsonResult(
                new UacStatusErrorResponse(
                    Error: ex.Message,
                    GsudoPath: _gsudo.GsudoPath,
                    ServerPid: _gsudo.OwnerPid,
                    PolicyMode: _config.Mode.ToString().ToLowerInvariant()),
                ToolJsonContext.Default.UacStatusErrorResponse,
                isError: true);
        }
    }

    [McpServerTool(
        Name = "uac_cache_start",
        Title = "Start Scoped Windows UAC Cache Session",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false)]
    [Description($"{UacBoundaryPrefix} Starts a time-bounded gsudo credentials cache pinned strictly to this MCP server PID. Triggers one interactive Windows UAC prompt on the desktop; subsequent uac_run calls from this MCP server avoid repeated UAC prompts until idle timeout or uac_cache_stop.")]
    public async Task<CallToolResult> StartCacheAsync(
        [Description("Idle timeout in seconds before the scoped cache expires automatically (30-1800, default 300).")]
        int? durationSec = null,
        [Description("How long to wait in seconds for the user to approve the Windows UAC desktop prompt (10-120, default 45).")]
        int? uacWaitTimeoutSec = null,
        CancellationToken cancellationToken = default)
    {
        var durationCheck = PolicyEngine.ValidateCacheDuration(durationSec, _config);
        if (!durationCheck.Ok)
        {
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_cache_start",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "blocked",
                    Tier = "blocked",
                    Reason = durationCheck.Reason
                },
                cancellationToken);

            return JsonResult(
                new UacErrorResponse(durationCheck.Reason ?? "Invalid cache duration."),
                ToolJsonContext.Default.UacErrorResponse,
                isError: true);
        }

        var waitTimeout = Math.Clamp(uacWaitTimeoutSec ?? 45, 10, 120);

        try
        {
            var runRes = await _gsudo.StartCacheAsync(durationCheck.Formatted, waitTimeout, cancellationToken);
            GsudoStatus? statusAfter = null;
            try
            {
                statusAfter = await _gsudo.GetStatusAsync(cancellationToken: cancellationToken);
            }
            catch
            {
                // Best-effort status check.
            }

            var failed = runRes.TimedOut || runRes.ExitCode != 0;
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_cache_start",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "allowed",
                    DurationSec = durationCheck.DurationSec,
                    ExitCode = runRes.ExitCode,
                    TimedOut = runRes.TimedOut,
                    DurationMs = runRes.DurationMs
                },
                cancellationToken);

            if (failed)
            {
                return JsonResult(
                    new UacCacheStartFailureResponse(
                        Started: false,
                        ServerPid: _gsudo.OwnerPid,
                        RequestedDuration: durationCheck.Formatted,
                        TimedOut: runRes.TimedOut,
                        ExitCode: runRes.ExitCode,
                        Stdout: runRes.Stdout.Trim(),
                        Stderr: runRes.Stderr.Trim(),
                        Hint: runRes.TimedOut
                            ? "Timed out waiting for Windows UAC confirmation on the desktop. Ask the user to approve the UAC prompt or retry."
                            : "UAC prompt was canceled or gsudo failed to start the scoped cache session.",
                        Status: statusAfter),
                    ToolJsonContext.Default.UacCacheStartFailureResponse,
                    isError: true);
            }

            return JsonResult(
                new UacCacheStartSuccessResponse(
                    Started: true,
                    ServerPid: _gsudo.OwnerPid,
                    DurationSec: durationCheck.DurationSec,
                    DurationFormatted: durationCheck.Formatted,
                    DurationMs: runRes.DurationMs,
                    Status: statusAfter),
                ToolJsonContext.Default.UacCacheStartSuccessResponse);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_cache_start",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "allowed",
                    DurationSec = durationCheck.DurationSec,
                    Error = ex.Message
                },
                cancellationToken);

            return JsonResult(
                new UacCacheStartExceptionResponse(false, ex.Message),
                ToolJsonContext.Default.UacCacheStartExceptionResponse,
                isError: true);
        }
    }

    [McpServerTool(
        Name = "uac_run",
        Title = "Run Command with Windows UAC Administrator Privilege",
        ReadOnly = false,
        Destructive = true,
        Idempotent = false,
        OpenWorld = true)]
    [Description($"{UacBoundaryPrefix} Executes a structured command (executable + args array, UseShellExecute=false, --direct --disableInput) as Windows Administrator via gsudo after safety policy checks.")]
    public async Task<CallToolResult> RunAsync(
        [Description("Executable name or full path (must not start with '-' or '/').")]
        string executable,
        [Description("Concise explanation of why Windows Administrator privilege is required; written to audit log.")]
        string reason,
        [Description("Structured argument array passed directly without shell interpolation.")]
        string[]? args = null,
        [Description("Optional existing working directory for the elevated process.")]
        string? cwd = null,
        [Description("Command timeout in seconds (bounded by server policy).")]
        int? timeoutSec = null,
        CancellationToken cancellationToken = default)
    {
        var safeArgs = args ?? [];
        if (string.IsNullOrWhiteSpace(reason))
        {
            const string msg = "reason must not be empty.";
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_run",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "blocked",
                    Tier = "blocked",
                    Executable = executable,
                    Args = safeArgs,
                    Cwd = cwd,
                    Reason = msg
                },
                cancellationToken);

            return JsonResult(new UacErrorResponse(msg), ToolJsonContext.Default.UacErrorResponse, isError: true);
        }

        var timeoutCheck = PolicyEngine.ValidateTimeoutSec(timeoutSec, _config);
        if (!timeoutCheck.Ok)
        {
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_run",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "blocked",
                    Tier = "blocked",
                    Executable = executable,
                    Args = safeArgs,
                    Cwd = cwd,
                    Reason = $"{reason} | blocked: {timeoutCheck.Reason}"
                },
                cancellationToken);

            return JsonResult(
                new UacErrorResponse(timeoutCheck.Reason ?? "Invalid timeoutSec."),
                ToolJsonContext.Default.UacErrorResponse,
                isError: true);
        }

        var decision = PolicyEngine.EvaluateRunPolicy(
            new RunPolicyRequest(executable, safeArgs, cwd, timeoutCheck.TimeoutSec),
            _config);

        if (!decision.Allowed)
        {
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_run",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "blocked",
                    Tier = "blocked",
                    Executable = executable,
                    Args = safeArgs,
                    Cwd = cwd,
                    Reason = $"{reason} | blocked: {decision.Reason}"
                },
                cancellationToken);

            return JsonResult(
                new UacBlockedResponse(
                    Blocked: true,
                    Executable: executable,
                    NormalizedExecutable: decision.NormalizedExecutable,
                    Reason: decision.Reason),
                ToolJsonContext.Default.UacBlockedResponse,
                isError: true);
        }

        if (!string.IsNullOrWhiteSpace(cwd) && !Directory.Exists(cwd))
        {
            var msg = $"cwd \"{cwd}\" does not exist or is not a directory.";
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_run",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "blocked",
                    Tier = "blocked",
                    Executable = executable,
                    Args = safeArgs,
                    Cwd = cwd,
                    Reason = $"{reason} | blocked: {msg}"
                },
                cancellationToken);

            return JsonResult(new UacErrorResponse(msg), ToolJsonContext.Default.UacErrorResponse, isError: true);
        }

        try
        {
            var result = await _gsudo.RunElevatedAsync(
                executable,
                safeArgs,
                string.IsNullOrWhiteSpace(cwd) ? null : cwd,
                timeoutCheck.TimeoutSec,
                cancellationToken);

            var tierString = decision.Tier.ToString().ToLowerInvariant();
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_run",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "allowed",
                    Tier = tierString,
                    Executable = executable,
                    Args = safeArgs,
                    Cwd = cwd,
                    Reason = reason,
                    ExitCode = result.ExitCode,
                    TimedOut = result.TimedOut,
                    DurationMs = result.DurationMs
                },
                cancellationToken);

            var failed = result.TimedOut || result.ExitCode != 0;
            return JsonResult(
                new UacRunResponse(
                    Executable: executable,
                    NormalizedExecutable: decision.NormalizedExecutable,
                    Tier: tierString,
                    ExitCode: result.ExitCode,
                    TimedOut: result.TimedOut,
                    DurationMs: result.DurationMs,
                    Stdout: result.Stdout,
                    Stderr: result.Stderr,
                    StdoutTruncated: result.StdoutTruncated,
                    StderrTruncated: result.StderrTruncated),
                ToolJsonContext.Default.UacRunResponse,
                isError: failed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_run",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "allowed",
                    Tier = decision.Tier.ToString().ToLowerInvariant(),
                    Executable = executable,
                    Args = safeArgs,
                    Cwd = cwd,
                    Reason = reason,
                    Error = ex.Message
                },
                cancellationToken);

            return JsonResult(new UacErrorResponse(ex.Message), ToolJsonContext.Default.UacErrorResponse, isError: true);
        }
    }

    [McpServerTool(
        Name = "uac_cache_stop",
        Title = "Stop Windows UAC Cache Session",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description($"{UacBoundaryPrefix} Immediately closes the gsudo credentials cache bound to this MCP server PID or clears all active gsudo caches when all=true.")]
    public async Task<CallToolResult> StopCacheAsync(
        [Description("If true, executes \"gsudo -k\" to clear all active gsudo cache sessions on this host.")]
        bool all = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var res = await _gsudo.StopCacheAsync(all, cancellationToken: cancellationToken);
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_cache_stop",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "allowed",
                    Reason = all ? "stop all cache sessions (-k)" : $"stop cache for pid {_gsudo.OwnerPid}",
                    ExitCode = res.ExitCode,
                    TimedOut = res.TimedOut,
                    DurationMs = res.DurationMs
                },
                cancellationToken);

            return JsonResult(
                new UacCacheStopSuccessResponse(
                    Stopped: true,
                    Scope: all ? "all" : $"pid:{_gsudo.OwnerPid}",
                    ExitCode: res.ExitCode,
                    Stdout: res.Stdout.Trim(),
                    Stderr: res.Stderr.Trim()),
                ToolJsonContext.Default.UacCacheStopSuccessResponse);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _audit.LogAsync(
                new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Tool = "uac_cache_stop",
                    ServerPid = _gsudo.OwnerPid,
                    Decision = "allowed",
                    Error = ex.Message
                },
                cancellationToken);

            return JsonResult(
                new UacCacheStopErrorResponse(false, ex.Message),
                ToolJsonContext.Default.UacCacheStopErrorResponse,
                isError: true);
        }
    }

    private static CallToolResult JsonResult<T>(T payload, JsonTypeInfo<T> typeInfo, bool isError = false)
    {
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(payload, typeInfo) }],
            IsError = isError
        };
    }
}
