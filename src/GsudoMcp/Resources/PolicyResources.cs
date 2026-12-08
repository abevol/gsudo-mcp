using System.ComponentModel;
using System.Text.Json;
using GsudoMcp.Config;
using GsudoMcp.Policy;
using GsudoMcp.Serialization;
using ModelContextProtocol.Server;

namespace GsudoMcp.Resources;

public static class ServerGuidance
{
    public const string Instructions =
        """
        gsudo-mcp provides controlled Windows Administrator (High Integrity / UAC) execution via gsudo.

        Scope & Boundaries:
        - Use uac_* tools ONLY for tasks that require Windows Administrator privileges (services, firewall rules, drivers, symlinks, HKLM registry, system diagnostics).
        - NEVER use uac_* tools to bypass an AI agent's regular user sandbox or run ordinary unelevated commands.

        Recommended Workflow:
        1. Call `uac_status` first to inspect current integrity level and whether a scoped UAC cache is already active.
        2. If multiple elevated commands are needed and `cacheAvailable` is false, inform the user that a Windows UAC desktop prompt will appear, then call `uac_cache_start`.
        3. Call `uac_run` with structured `executable` and `args[]` (no shell chaining). For multi-line PowerShell, write a plain `.ps1` file first and run `-NoProfile -ExecutionPolicy Bypass -File <path>`; `-EncodedCommand` is blocked.
        4. Call `uac_cache_stop` once elevated work is complete (the server also clears its PID-scoped cache automatically on shutdown).

        Policy Inspection:
        - Read the `gsudo://policy` resource before retrying blocked commands to inspect the active mode (`guarded` or `strict`), allowed executables, and hard-blocked rules.
        """;
}

[McpServerResourceType]
public sealed class PolicyResources
{
    private static readonly IReadOnlyList<string> HardBlockedSummary =
    [
        "Nested gsudo/sudo invocation (--system, --ti, -p 0, config)",
        "Dash/slash-prefixed executables, whitespace/control chars, shell chaining tokens on non-shell executables",
        "format, diskpart, cipher /w",
        "PowerShell -EncodedCommand / -enc and Defender/UAC/disk-wipe commands",
        "bcdedit /delete, /deletevalue, /import",
        "reg modifications under Policies\\System (UAC) or Windows Defender policy keys",
        "vssadmin delete shadows",
        "certutil -urlcache, -split, -f, -decode",
        "Recursive icacls/takeown (/T, /R) on system root directories (C:\\, C:\\Windows, C:\\Windows\\System32)"
    ];

    private readonly RuntimeConfig _config;

    public PolicyResources(RuntimeConfig config)
    {
        _config = config;
    }

    [McpServerResource(
        UriTemplate = "gsudo://policy",
        Name = "Effective UAC Policy",
        MimeType = "application/json")]
    [Description("Read-only snapshot of the active gsudo-mcp safety policy, allowed executables, custom deny patterns, and cache/timeout bounds.")]
    public string GetPolicy()
    {
        IReadOnlyList<string> allowedExecutables = _config.Mode == PolicyMode.Strict
            ? _config.AllowExecutables
            : PolicyEngine.DefaultGuardedAllowlist
                .Concat(_config.ExtraAllowExecutables)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        var snapshot = new EffectivePolicySnapshot(
            Mode: _config.Mode.ToString().ToLowerInvariant(),
            AllowedExecutables: allowedExecutables,
            ExtraDenyPatterns: _config.ExtraDenyPatterns.Select(r => r.ToString()).ToArray(),
            HardBlockedSummary: HardBlockedSummary,
            DefaultCacheDurationSec: _config.DefaultCacheDurationSec,
            MaxCacheDurationSec: _config.MaxCacheDurationSec,
            DefaultTimeoutSec: _config.DefaultTimeoutSec,
            MaxTimeoutSec: _config.MaxTimeoutSec,
            MaxOutputBytes: _config.MaxOutputBytes);

        return JsonSerializer.Serialize(snapshot, ToolJsonContext.Default.EffectivePolicySnapshot);
    }
}
