using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace GsudoMcp.Tests;

public sealed class StdioIntegrationTests
{
    [Fact]
    public async Task StdioServerExposesUacToolsAndRespondsToReadOnlyStatusWithoutUacPrompt()
    {
        var tempDir = Directory.CreateTempSubdirectory("gsudo-mcp-stdio-");
        var auditPath = Path.Combine(tempDir.FullName, "audit.jsonl");

        try
        {
            var serverExePath = Path.Combine(AppContext.BaseDirectory, "gsudo-mcp.exe");
            Assert.True(File.Exists(serverExePath), $"Expected server binary at {serverExePath}");

            var stderrLines = new List<string>();
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "gsudo-mcp-test",
                Command = serverExePath,
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["GSUDO_MCP_AUDIT_LOG"] = auditPath
                },
                StandardErrorLines = line => stderrLines.Add(line)
            });

            await using var client = await McpClient.CreateAsync(transport);

            var tools = await client.ListToolsAsync();
            var names = tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(["uac_cache_start", "uac_cache_stop", "uac_run", "uac_status"], names);

            foreach (var tool in tools)
            {
                Assert.Contains("NEVER use this to bypass an AI agent sandbox", tool.Description, StringComparison.OrdinalIgnoreCase);
            }

            var statusResult = await client.CallToolAsync("uac_status", new Dictionary<string, object?>());
            var textBlock = Assert.IsType<TextContentBlock>(statusResult.Content[0]);
            Assert.True(statusResult.IsError != true, $"uac_status returned error: {textBlock.Text}");
            using var doc = JsonDocument.Parse(textBlock.Text);
            var root = doc.RootElement;

            Assert.True(root.GetProperty("serverPid").GetInt32() > 0);
            Assert.Equal(root.GetProperty("serverPid").GetInt32(), root.GetProperty("callerPid").GetInt32());
            Assert.True(root.GetProperty("isElevated").ValueKind is JsonValueKind.True or JsonValueKind.False);
            Assert.EndsWith("gsudo.exe", root.GetProperty("gsudoPath").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("guarded", root.GetProperty("policyMode").GetString());
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
