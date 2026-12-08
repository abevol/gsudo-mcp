using System.Text.Json;
using GsudoMcp.Audit;
using GsudoMcp.Config;
using GsudoMcp.Process;
using GsudoMcp.Tools;
using ModelContextProtocol.Protocol;
using Xunit;

namespace GsudoMcp.Tests;

public sealed class UacToolsTests
{
    [Fact]
    public async Task ToolsEnforcePolicyRedactAuditLogsAndPassExpectedGsudoArgs()
    {
        var tempDir = Directory.CreateTempSubdirectory("gsudo-mcp-unit-");
        var auditPath = Path.Combine(tempDir.FullName, "audit.jsonl");

        try
        {
            var runner = new FakeProcessRunner(req =>
            {
                if (req.Args.Count > 0 && req.Args[0] == "status")
                {
                    return new ProcessRunResult(
                        0,
                        JsonSerializer.Serialize(new
                        {
                            CallerPid = 7777,
                            UserName = @"TEST-PC\alice",
                            IsElevated = false,
                            IsAdminMember = true,
                            IntegrityLevel = "Medium",
                            CacheMode = "Explicit",
                            CacheAvailable = false,
                            CacheSessionsCount = 0,
                            IsRedirected = true
                        }),
                        string.Empty,
                        false,
                        false,
                        false,
                        4);
                }

                return new ProcessRunResult(0, "SERVICE_NAME: wuauserv", string.Empty, false, false, false, 10);
            });

            var config = new RuntimeConfig
            {
                GsudoPath = @"C:\gsudo\gsudo.exe",
                Mode = PolicyMode.Guarded,
                AllowExecutables = [],
                ExtraAllowExecutables = [],
                ExtraDenyPatterns = [],
                MaxCacheDurationSec = 600,
                DefaultCacheDurationSec = 300,
                MaxTimeoutSec = 300,
                DefaultTimeoutSec = 60,
                MaxOutputBytes = 65536,
                AuditLogPath = auditPath
            };

            using var audit = new AuditLogger(auditPath);
            var gsudo = new GsudoClient(config.GsudoPath, 7777, config.MaxOutputBytes, runner);
            var tools = new UacTools(config, gsudo, audit);

            var statusRes = await tools.GetStatusAsync();
            Assert.NotEqual(true, statusRes.IsError);
            var statusJson = Assert.IsType<TextContentBlock>(statusRes.Content[0]).Text;
            Assert.Contains("\"serverPid\": 7777", statusJson);

            var blockedRes = await tools.RunAsync("gsudo", "Attempt forbidden nesting", ["--system", "whoami"]);
            Assert.True(blockedRes.IsError);
            Assert.Single(runner.Calls);

            var allowedRes = await tools.RunAsync("sc", "Inspect service state", ["query", "wuauserv", "--token", "secret123"]);
            Assert.NotEqual(true, allowedRes.IsError);
            Assert.Equal(2, runner.Calls.Count);
            Assert.Equal(["--direct", "--disableInput", "--loglevel", "Error", "sc", "query", "wuauserv", "--token", "secret123"], runner.Calls[1].Args);

            await tools.StartCacheAsync(durationSec: 180);
            Assert.Equal(["cache", "on", "-p", "7777", "-d", "00:03:00"], runner.Calls[2].Args);

            await tools.StopCacheAsync();
            Assert.Equal(["cache", "off", "-p", "7777"], runner.Calls[4].Args);

            var auditLines = await File.ReadAllLinesAsync(auditPath);
            Assert.Contains(auditLines, l => l.Contains("\"decision\":\"blocked\""));
            Assert.Contains(auditLines, l => l.Contains("\"decision\":\"allowed\""));
            Assert.DoesNotContain(auditLines, l => l.Contains("secret123"));
            Assert.Contains(auditLines, l => l.Contains("***"));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
