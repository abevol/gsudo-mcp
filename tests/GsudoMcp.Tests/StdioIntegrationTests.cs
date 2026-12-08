using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace GsudoMcp.Tests;

public sealed class StdioIntegrationTests
{
    [Fact]
    public async Task StdioServerExposesUacToolsInstructionsAndPolicyResourceWithoutUacPrompt()
    {
        var tempDir = Directory.CreateTempSubdirectory("gsudo-mcp-stdio-");
        var auditPath = Path.Combine(tempDir.FullName, "audit.jsonl");

        try
        {
            var overrideBinary = Environment.GetEnvironmentVariable("GSUDO_MCP_TEST_BINARY")?.Trim();
            var serverExePath = !string.IsNullOrEmpty(overrideBinary)
                ? overrideBinary
                : Path.Combine(AppContext.BaseDirectory, "gsudo-mcp.exe");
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

            Assert.False(string.IsNullOrWhiteSpace(client.ServerInstructions));
            Assert.Contains("NEVER use uac_* tools to bypass", client.ServerInstructions, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("gsudo://policy", client.ServerInstructions, StringComparison.OrdinalIgnoreCase);

            var tools = await client.ListToolsAsync();
            var names = tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(["uac_cache_start", "uac_cache_stop", "uac_run", "uac_status"], names);

            foreach (var tool in tools)
            {
                Assert.Contains("NEVER use this to bypass an AI agent sandbox", tool.Description, StringComparison.OrdinalIgnoreCase);
            }

            var resources = await client.ListResourcesAsync();
            Assert.Contains(resources, r => r.Uri == "gsudo://policy");

            var policyRead = await client.ReadResourceAsync("gsudo://policy");
            var policyContent = Assert.IsType<TextResourceContents>(policyRead.Contents[0]);
            Assert.Equal("application/json", policyContent.MimeType);
            using var policyDoc = JsonDocument.Parse(policyContent.Text);
            var policyRoot = policyDoc.RootElement;
            Assert.Equal("guarded", policyRoot.GetProperty("mode").GetString());
            Assert.Contains(
                policyRoot.GetProperty("allowedExecutables").EnumerateArray().Select(e => e.GetString()),
                exe => exe == "sc");
            Assert.True(policyRoot.GetProperty("hardBlockedSummary").GetArrayLength() > 0);
            Assert.Equal(600, policyRoot.GetProperty("maxCacheDurationSec").GetInt32());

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

            // Verify tool argument deserialization + deterministic policy blocking without UAC prompt.
            var blockedResult = await client.CallToolAsync(
                "uac_run",
                new Dictionary<string, object?>
                {
                    ["executable"] = "gsudo",
                    ["args"] = new[] { "--system", "whoami" },
                    ["reason"] = "Integration test verifying policy block"
                });
            Assert.True(blockedResult.IsError);
            var blockedText = Assert.IsType<TextContentBlock>(blockedResult.Content[0]).Text;
            Assert.Contains("nested gsudo/sudo invocation is forbidden", blockedText);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
