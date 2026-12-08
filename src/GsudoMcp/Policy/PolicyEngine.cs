using System.Text.RegularExpressions;
using GsudoMcp.Config;

namespace GsudoMcp.Policy;

public enum PolicyTier
{
    Readonly,
    Standard,
    Blocked
}

public sealed record PolicyDecision(
    bool Allowed,
    PolicyTier Tier,
    string NormalizedExecutable,
    string? Reason = null);

public sealed record RunPolicyRequest(
    string Executable,
    IReadOnlyList<string> Args,
    string? Cwd = null,
    int? TimeoutSec = null);

public static class PolicyEngine
{
    public static readonly IReadOnlyList<string> DefaultGuardedAllowlist =
    [
        "sc", "netsh", "fltmc", "wevtutil", "bcdedit", "pnputil", "dism", "sfc",
        "chkdsk", "fsutil", "tasklist", "taskkill", "takeown", "icacls", "reg",
        "mklink", "winget", "choco", "msiexec", "net", "route", "arp", "ipconfig",
        "whoami", "hostname", "systeminfo", "driverquery", "openfiles", "powercfg",
        "vssadmin", "auditpol", "secedit", "powershell", "pwsh", "cmd", "wmic",
        "certutil"
    ];

    private static readonly HashSet<string> GuardedSet = new(DefaultGuardedAllowlist, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AlwaysBlockedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "gsudo",
        "sudo",
        "format",
        "diskpart"
    };

    private static readonly HashSet<string> ShellExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell",
        "pwsh",
        "cmd"
    };

    private static readonly HashSet<string> ChainTokens = new(StringComparer.Ordinal)
    {
        "&&", "||", "|", "&", ">", ">>", "<"
    };

    private static readonly Regex ShellMetacharsRegex = new(@"[&|;<>`$^]", RegexOptions.Compiled);
    private static readonly Regex PowerShellEncodedFlagRegex = new(
        @"^-(?:e|ec|en|enc|enco|encod|encode|encoded|encodedc|encodedco|encodedcom|encodedcomm|encodedcomma|encodedcomman|encodedcommand)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex[] PowerShellDangerousCommandPatterns =
    [
        new(@"DisableRealtimeMonitoring", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"EnableLUA", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"Remove-Item\b[^\r\n]*-Recurse\b[^\r\n]*C:\\Windows", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"Format-Volume", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"Clear-Disk", RegexOptions.IgnoreCase | RegexOptions.Compiled)
    ];

    private static readonly Regex PoliciesSystemRegex = new(@"\\policies\\system", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DefenderPolicyRegex = new(@"\\policies\\microsoft\\windows defender", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DeleteWordRegex = new(@"\bdelete\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ShadowsWordRegex = new(@"\bshadows\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CriticalRootRegex = new(@"^(?:[a-z]:\\?|[a-z]:\\windows(?:\\system32)?\\?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string NormalizeExecutableName(string executable)
    {
        var trimmed = executable.Trim();
        var lastSlash = trimmed.LastIndexOfAny(['\\', '/']);
        var baseName = (lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed).ToLowerInvariant();
        return baseName.EndsWith(".exe", StringComparison.Ordinal) ? baseName[..^4] : baseName;
    }

    public static PolicyDecision EvaluateRunPolicy(RunPolicyRequest request, RuntimeConfig config)
    {
        var rawExecutable = request.Executable;
        var normalizedExecutable = NormalizeExecutableName(rawExecutable);

        var hardBlockReason = CheckHardBlocks(rawExecutable, normalizedExecutable, request.Args);
        if (hardBlockReason is not null)
        {
            return new PolicyDecision(false, PolicyTier.Blocked, normalizedExecutable, hardBlockReason);
        }

        if (config.Mode == PolicyMode.Strict)
        {
            if (!MatchesAllowlist(rawExecutable, normalizedExecutable, config.AllowExecutables))
            {
                return new PolicyDecision(
                    false,
                    PolicyTier.Blocked,
                    normalizedExecutable,
                    $"executable \"{rawExecutable}\" is not in strict mode allowExecutables.");
            }
        }
        else
        {
            var inDefault = GuardedSet.Contains(normalizedExecutable);
            var inExtra = MatchesAllowlist(rawExecutable, normalizedExecutable, config.ExtraAllowExecutables);
            if (!inDefault && !inExtra)
            {
                return new PolicyDecision(
                    false,
                    PolicyTier.Blocked,
                    normalizedExecutable,
                    $"executable \"{rawExecutable}\" is not in guarded allowlist (configure extraAllowExecutables to permit it).");
            }
        }

        var fullLine = $"{rawExecutable} {string.Join(' ', request.Args)}";
        foreach (var denyPattern in config.ExtraDenyPatterns)
        {
            if (denyPattern.IsMatch(fullLine))
            {
                return new PolicyDecision(
                    false,
                    PolicyTier.Blocked,
                    normalizedExecutable,
                    $"command matched configured extraDenyPatterns ({denyPattern}).");
            }
        }

        return new PolicyDecision(
            true,
            ClassifyReadonlyTier(normalizedExecutable, request.Args),
            normalizedExecutable);
    }

    public static string FormatDurationHms(int totalSeconds)
    {
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return $"{hours:D2}:{minutes:D2}:{seconds:D2}";
    }

    public static (bool Ok, int DurationSec, string Formatted, string? Reason) ValidateCacheDuration(
        int? durationSec,
        RuntimeConfig config)
    {
        var resolved = durationSec ?? config.DefaultCacheDurationSec;
        if (resolved < 30 || resolved > config.MaxCacheDurationSec)
        {
            return (false, 0, string.Empty, $"durationSec must be an integer between 30 and {config.MaxCacheDurationSec}.");
        }
        return (true, resolved, FormatDurationHms(resolved), null);
    }

    public static (bool Ok, int TimeoutSec, string? Reason) ValidateTimeoutSec(
        int? timeoutSec,
        RuntimeConfig config)
    {
        var resolved = timeoutSec ?? config.DefaultTimeoutSec;
        if (resolved < 1 || resolved > config.MaxTimeoutSec)
        {
            return (false, 0, $"timeoutSec must be an integer between 1 and {config.MaxTimeoutSec}.");
        }
        return (true, resolved, null);
    }

    private static string? CheckHardBlocks(string rawExecutable, string normalizedName, IReadOnlyList<string> args)
    {
        if (string.IsNullOrWhiteSpace(rawExecutable))
        {
            return "executable must not be empty.";
        }

        foreach (var ch in rawExecutable)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return "executable must not contain whitespace or control characters.";
            }
        }

        if (rawExecutable.StartsWith('-') || rawExecutable.StartsWith('/'))
        {
            return "executable must not start with \"-\" or \"/\" to avoid gsudo option confusion.";
        }

        if (ShellMetacharsRegex.IsMatch(rawExecutable))
        {
            return "executable must not contain shell metacharacters.";
        }

        if (AlwaysBlockedExecutables.Contains(normalizedName))
        {
            if (normalizedName is "gsudo" or "sudo")
            {
                return "nested gsudo/sudo invocation is forbidden.";
            }
            return $"executable \"{normalizedName}\" is permanently blocked by safety policy.";
        }

        foreach (var arg in args)
        {
            if (arg.Contains('\r') || arg.Contains('\n') || arg.Contains('\0'))
            {
                return "arguments must not contain CR, LF, or NUL characters.";
            }
        }

        if (!ShellExecutables.Contains(normalizedName))
        {
            foreach (var arg in args)
            {
                if (ChainTokens.Contains(arg.Trim()))
                {
                    return $"shell chaining token \"{arg}\" is not allowed for non-shell executable \"{normalizedName}\".";
                }
            }
        }

        var lowerArgs = args.Select(a => a.ToLowerInvariant()).ToArray();
        var joinedArgs = string.Join(' ', args);

        if (normalizedName == "cipher" && lowerArgs.Any(a => a == "/w" || a.StartsWith("/w:", StringComparison.Ordinal)))
        {
            return "cipher /w wipe operations are blocked.";
        }

        if (normalizedName is "powershell" or "pwsh")
        {
            foreach (var arg in args)
            {
                if (PowerShellEncodedFlagRegex.IsMatch(arg.Trim()))
                {
                    return "PowerShell encoded commands (-EncodedCommand / -enc) are blocked for auditability.";
                }
            }
            foreach (var pattern in PowerShellDangerousCommandPatterns)
            {
                if (pattern.IsMatch(joinedArgs))
                {
                    return $"PowerShell command matched blocked safety pattern ({pattern}).";
                }
            }
        }

        if (normalizedName == "bcdedit" && lowerArgs.Any(a => a is "/delete" or "/deletevalue" or "/import"))
        {
            return "bcdedit /delete, /deletevalue, and /import are blocked to protect boot configuration.";
        }

        if (normalizedName == "reg" && (PoliciesSystemRegex.IsMatch(joinedArgs) || DefenderPolicyRegex.IsMatch(joinedArgs)))
        {
            return "modifying UAC or Windows Defender policy registry keys is blocked.";
        }

        if (normalizedName == "vssadmin" && DeleteWordRegex.IsMatch(joinedArgs) && ShadowsWordRegex.IsMatch(joinedArgs))
        {
            return "vssadmin delete shadows is blocked.";
        }

        if (normalizedName == "certutil" && lowerArgs.Any(a => a is "-urlcache" or "/urlcache" or "-split" or "-f" or "-decode"))
        {
            return "certutil download/decode flags (-urlcache, -split, -f, -decode) are blocked.";
        }

        if (normalizedName is "icacls" or "takeown")
        {
            var hasRecursive = lowerArgs.Any(a => a is "/t" or "/r");
            var targetsCriticalRoot = args.Any(a => CriticalRootRegex.IsMatch(a.Trim().Trim('"')));
            if (hasRecursive && targetsCriticalRoot)
            {
                return $"recursive {normalizedName} on system root directories is blocked.";
            }
        }

        return null;
    }

    private static bool MatchesAllowlist(string rawExecutable, string normalizedName, IReadOnlyList<string> allowList)
    {
        var normalizedPath = NormalizePathSafe(rawExecutable);
        foreach (var item in allowList)
        {
            var trimmed = item.Trim();
            if (trimmed.Contains('\\') || trimmed.Contains('/'))
            {
                if (string.Equals(normalizedPath, NormalizePathSafe(trimmed), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(normalizedName, NormalizeExecutableName(trimmed), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string NormalizePathSafe(string rawPath)
    {
        var trimmed = rawPath.Trim().Replace('/', '\\');
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    private static PolicyTier ClassifyReadonlyTier(string normalizedName, IReadOnlyList<string> args)
    {
        var lowerArgs = args.Select(a => a.ToLowerInvariant()).ToArray();
        var firstArg = lowerArgs.Length > 0 ? lowerArgs[0] : string.Empty;

        return normalizedName switch
        {
            "whoami" or "hostname" or "systeminfo" or "driverquery" or "tasklist" or "ipconfig" => PolicyTier.Readonly,
            "sc" => firstArg is "query" or "queryex" or "qc" or "qdescription" or "qfailure" or "sdshow"
                ? PolicyTier.Readonly
                : PolicyTier.Standard,
            "netsh" => lowerArgs.Contains("show") ? PolicyTier.Readonly : PolicyTier.Standard,
            "fltmc" => args.Count == 0 || firstArg is "filters" or "instances" or "volumes"
                ? PolicyTier.Readonly
                : PolicyTier.Standard,
            "bcdedit" => args.Count == 0 || firstArg == "/enum" ? PolicyTier.Readonly : PolicyTier.Standard,
            "route" => firstArg == "print" ? PolicyTier.Readonly : PolicyTier.Standard,
            "arp" => firstArg is "-a" or "-g" ? PolicyTier.Readonly : PolicyTier.Standard,
            "reg" => firstArg == "query" ? PolicyTier.Readonly : PolicyTier.Standard,
            "icacls" => lowerArgs.Any(a =>
                a.StartsWith("/grant", StringComparison.Ordinal) ||
                a.StartsWith("/deny", StringComparison.Ordinal) ||
                a.StartsWith("/remove", StringComparison.Ordinal) ||
                a.StartsWith("/setowner", StringComparison.Ordinal) ||
                a.StartsWith("/inheritance", StringComparison.Ordinal) ||
                a.StartsWith("/reset", StringComparison.Ordinal) ||
                a.StartsWith("/restore", StringComparison.Ordinal) ||
                a.StartsWith("/substitute", StringComparison.Ordinal))
                ? PolicyTier.Standard
                : PolicyTier.Readonly,
            "wevtutil" => firstArg is "el" or "enum-logs" or "gli" or "get-log-info" or "qe" or "query-events"
                ? PolicyTier.Readonly
                : PolicyTier.Standard,
            _ => PolicyTier.Standard
        };
    }
}
