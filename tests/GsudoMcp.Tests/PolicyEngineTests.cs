using System.Text.RegularExpressions;
using GsudoMcp.Config;
using GsudoMcp.Policy;
using Xunit;

namespace GsudoMcp.Tests;

public sealed class PolicyEngineTests
{
    private static RuntimeConfig MakeConfig(
        PolicyMode mode = PolicyMode.Guarded,
        IReadOnlyList<string>? allowExecutables = null,
        IReadOnlyList<string>? extraAllowExecutables = null,
        IReadOnlyList<Regex>? extraDenyPatterns = null)
    {
        return new RuntimeConfig
        {
            GsudoPath = @"C:\Tools\gsudo\gsudo.exe",
            Mode = mode,
            AllowExecutables = allowExecutables ?? ["sc", "whoami"],
            ExtraAllowExecutables = extraAllowExecutables ?? [],
            ExtraDenyPatterns = extraDenyPatterns ?? [],
            MaxCacheDurationSec = 600,
            DefaultCacheDurationSec = 300,
            MaxTimeoutSec = 120,
            DefaultTimeoutSec = 30,
            MaxOutputBytes = 65536,
            AuditLogPath = @"C:\Temp\audit.jsonl"
        };
    }

    [Fact]
    public void HardBlocksNestedGsudoDashPrefixAndControlChars()
    {
        var cfg = MakeConfig();

        Assert.False(PolicyEngine.EvaluateRunPolicy(new("gsudo", ["--system", "cmd"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new(@"C:\Tools\sudo.exe", ["-k"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("-system", []), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("/c", ["whoami"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("sc query", []), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("sc", ["query\nwhoami"]), cfg).Allowed);
    }

    [Fact]
    public void HardBlocksDestructiveCommandsEvenInStrictAllowlist()
    {
        var cfg = MakeConfig(
            mode: PolicyMode.Strict,
            allowExecutables: ["format", "diskpart", "powershell", "pwsh", "bcdedit", "reg", "icacls", "certutil", "vssadmin"]);

        Assert.False(PolicyEngine.EvaluateRunPolicy(new("format", ["D:"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("diskpart", []), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("powershell", ["-EncodedCommand", "QQ=="]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("pwsh", ["-enc", "QQ=="]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("powershell", ["-Command", "Set-MpPreference -DisableRealtimeMonitoring $true"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("bcdedit", ["/delete", "{current}"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("reg", ["add", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "/v", "EnableLUA", "/d", "0"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("icacls", [@"C:\Windows", "/T"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("certutil", ["-urlcache", "-split", "-f", "http://x"]), cfg).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("vssadmin", ["delete", "shadows", "/all"]), cfg).Allowed);
    }

    [Fact]
    public void BlocksShellChainingTokensForNonShellExecutables()
    {
        var cfg = MakeConfig();
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("sc", ["query", "&&", "whoami"]), cfg).Allowed);
    }

    [Fact]
    public void EnforcesGuardedVsStrictAllowlistsAndExtraDenyPatterns()
    {
        var guarded = MakeConfig(
            mode: PolicyMode.Guarded,
            extraAllowExecutables: ["handle64"],
            extraDenyPatterns: [new Regex(@"\bnet\s+user\b", RegexOptions.IgnoreCase)]);

        Assert.True(PolicyEngine.EvaluateRunPolicy(new("handle64", ["-p", "1234"]), guarded).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("unknown_tool", []), guarded).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("net", ["user", "admin", "/add"]), guarded).Allowed);

        var strict = MakeConfig(
            mode: PolicyMode.Strict,
            allowExecutables: ["sc", @"C:\Windows\System32\fltmc.exe"]);

        Assert.True(PolicyEngine.EvaluateRunPolicy(new("sc.exe", ["query", "wuauserv"]), strict).Allowed);
        Assert.True(PolicyEngine.EvaluateRunPolicy(new(@"C:\Windows\System32\fltmc.exe", ["filters"]), strict).Allowed);
        Assert.False(PolicyEngine.EvaluateRunPolicy(new("netsh", ["advfirewall", "show", "allprofiles"]), strict).Allowed);
    }

    [Fact]
    public void ClassifiesReadonlyVsStandardTiers()
    {
        var cfg = MakeConfig();

        Assert.Equal(PolicyTier.Readonly, PolicyEngine.EvaluateRunPolicy(new("sc", ["query", "wuauserv"]), cfg).Tier);
        Assert.Equal(PolicyTier.Standard, PolicyEngine.EvaluateRunPolicy(new("sc", ["stop", "wuauserv"]), cfg).Tier);
        Assert.Equal(PolicyTier.Readonly, PolicyEngine.EvaluateRunPolicy(new("reg", ["query", @"HKLM\SOFTWARE"]), cfg).Tier);
        Assert.Equal(PolicyTier.Standard, PolicyEngine.EvaluateRunPolicy(new("reg", ["add", @"HKLM\SOFTWARE\Test"]), cfg).Tier);
        Assert.Equal(PolicyTier.Readonly, PolicyEngine.EvaluateRunPolicy(new("icacls", [@"C:\Temp"]), cfg).Tier);
        Assert.Equal(PolicyTier.Standard, PolicyEngine.EvaluateRunPolicy(new("icacls", [@"C:\Temp", "/grant", "Users:R"]), cfg).Tier);
    }

    [Fact]
    public void ValidatesCacheDurationAndTimeoutBounds()
    {
        var cfg = MakeConfig();

        Assert.Equal("00:05:00", PolicyEngine.FormatDurationHms(300));
        var dDefault = PolicyEngine.ValidateCacheDuration(null, cfg);
        Assert.True(dDefault.Ok);
        Assert.Equal("00:05:00", dDefault.Formatted);
        Assert.False(PolicyEngine.ValidateCacheDuration(10, cfg).Ok);
        Assert.False(PolicyEngine.ValidateCacheDuration(601, cfg).Ok);

        var tDefault = PolicyEngine.ValidateTimeoutSec(null, cfg);
        Assert.True(tDefault.Ok);
        Assert.Equal(30, tDefault.TimeoutSec);
        Assert.False(PolicyEngine.ValidateTimeoutSec(0, cfg).Ok);
        Assert.False(PolicyEngine.ValidateTimeoutSec(121, cfg).Ok);
    }
}
