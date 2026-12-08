using System.Text.Json.Nodes;
using GsudoMcp.Cli;
using GsudoMcp.Config;
using Xunit;

namespace GsudoMcp.Tests;

public sealed class ClientConfigManagerTests
{
    private static Func<string, string?> MakeEnv(string rootDir) => key => key switch
    {
        "USERPROFILE" => Path.Combine(rootDir, "user"),
        "APPDATA" => Path.Combine(rootDir, "appdata"),
        "LOCALAPPDATA" => Path.Combine(rootDir, "localappdata"),
        _ => null
    };

    [Fact]
    public void InstallPreservesExistingJsonServersAndSupportsVsCodeSchema()
    {
        var tempDir = Directory.CreateTempSubdirectory("gsudo-mcp-cfg-");
        try
        {
            var env = MakeEnv(tempDir.FullName);
            var agyPath = ClientConfigManager.GetConfigPath(AgentClient.Antigravity, env);
            Directory.CreateDirectory(Path.GetDirectoryName(agyPath)!);
            File.WriteAllText(
                agyPath,
                """
                {
                  // Existing comment should be tolerated
                  "mcpServers": {
                    "other": {
                      "command": "other.exe"
                    }
                  },
                }
                """);

            var options = new InstallOptions(
                Command: @"C:\Tools\gsudo-mcp.exe",
                GsudoPath: @"C:\Tools\gsudo.exe",
                Mode: PolicyMode.Strict);

            var dryRes = ClientConfigManager.Install(AgentClient.Antigravity, options, dryRun: true, env);
            Assert.Equal("dry-run:updated", dryRes.Action);
            Assert.DoesNotContain("gsudo-mcp.exe", File.ReadAllText(agyPath));

            var agyRes = ClientConfigManager.Install(AgentClient.Antigravity, options, dryRun: false, env);
            Assert.Equal("updated", agyRes.Action);

            var agyRoot = JsonNode.Parse(File.ReadAllText(agyPath))!.AsObject();
            var servers = agyRoot["mcpServers"]!.AsObject();
            Assert.True(servers.ContainsKey("other"));
            Assert.Equal(@"C:\Tools\gsudo-mcp.exe", servers["gsudo"]!["command"]!.GetValue<string>());
            Assert.Equal("strict", servers["gsudo"]!["env"]!["GSUDO_MCP_MODE"]!.GetValue<string>());
            Assert.Equal(@"C:\Tools\gsudo.exe", servers["gsudo"]!["env"]!["GSUDO_PATH"]!.GetValue<string>());

            var vsRes = ClientConfigManager.Install(AgentClient.VsCode, options, dryRun: false, env);
            Assert.Equal("created", vsRes.Action);
            var vsRoot = JsonNode.Parse(File.ReadAllText(vsRes.ConfigPath))!.AsObject();
            var vsGsudo = vsRoot["servers"]!["gsudo"]!.AsObject();
            Assert.Equal("stdio", vsGsudo["type"]!.GetValue<string>());
            Assert.Equal(@"C:\Tools\gsudo-mcp.exe", vsGsudo["command"]!.GetValue<string>());

            Assert.True(ClientConfigManager.IsConfigured(AgentClient.Antigravity, env));
            Assert.True(ClientConfigManager.IsConfigured(AgentClient.VsCode, env));

            var uninstallRes = ClientConfigManager.Uninstall(AgentClient.Antigravity, dryRun: false, env);
            Assert.Equal("removed", uninstallRes.Action);
            Assert.False(ClientConfigManager.IsConfigured(AgentClient.Antigravity, env));
            var afterUninstall = JsonNode.Parse(File.ReadAllText(agyPath))!.AsObject();
            Assert.True(afterUninstall["mcpServers"]!.AsObject().ContainsKey("other"));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void InstallAndUninstallCodexTomlPreservesOtherSectionsIdempotently()
    {
        var tempDir = Directory.CreateTempSubdirectory("gsudo-mcp-toml-");
        try
        {
            var env = MakeEnv(tempDir.FullName);
            var codexPath = ClientConfigManager.GetConfigPath(AgentClient.Codex, env);
            Directory.CreateDirectory(Path.GetDirectoryName(codexPath)!);
            File.WriteAllText(
                codexPath,
                """
                model = "gpt-5"

                [mcp_servers.gsudo]
                command = "old.exe"

                [mcp_servers.gsudo.env]
                GSUDO_MCP_MODE = "guarded"

                [mcp_servers.other]
                command = "other.exe"
                """);

            var options = new InstallOptions(
                Command: @"C:\Tools\gsudo-mcp.exe",
                GsudoPath: @"C:\Tools\gsudo.exe",
                Mode: PolicyMode.Guarded);

            var res = ClientConfigManager.Install(AgentClient.Codex, options, dryRun: false, env);
            Assert.Equal("updated", res.Action);
            var content = File.ReadAllText(codexPath);

            Assert.Contains("model = \"gpt-5\"", content);
            Assert.Contains("[mcp_servers.other]", content);
            Assert.DoesNotContain("old.exe", content);
            Assert.Contains(@"command = ""C:\\Tools\\gsudo-mcp.exe""", content);
            Assert.True(ClientConfigManager.IsConfigured(AgentClient.Codex, env));

            var uninstallRes = ClientConfigManager.Uninstall(AgentClient.Codex, dryRun: false, env);
            Assert.Equal("removed", uninstallRes.Action);
            var afterRemove = File.ReadAllText(codexPath);
            Assert.Contains("[mcp_servers.other]", afterRemove);
            Assert.DoesNotContain("[mcp_servers.gsudo]", afterRemove);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CliDispatcherHandlesHelpVersionConfigDryRunAndUnknownCommand()
    {
        var tempDir = Directory.CreateTempSubdirectory("gsudo-mcp-cli-");
        try
        {
            var env = MakeEnv(tempDir.FullName);

            Assert.Null(await CliDispatcher.TryDispatchAsync([], TextWriter.Null, TextWriter.Null, env));

            var helpOut = new StringWriter();
            var helpCode = await CliDispatcher.TryDispatchAsync(["--help"], helpOut, TextWriter.Null, env);
            Assert.Equal(0, helpCode);
            Assert.Contains("gsudo-mcp install", helpOut.ToString());

            var verOut = new StringWriter();
            var verCode = await CliDispatcher.TryDispatchAsync(["--version"], verOut, TextWriter.Null, env);
            Assert.Equal(0, verCode);
            Assert.Contains(CliDispatcher.AppVersion, verOut.ToString());

            var cfgOut = new StringWriter();
            var cfgCode = await CliDispatcher.TryDispatchAsync(
                ["config", "--client", "codex", "--command", @"C:\Bin\gsudo-mcp.exe", "--mode", "strict"],
                cfgOut,
                TextWriter.Null,
                env);
            Assert.Equal(0, cfgCode);
            Assert.Contains("[mcp_servers.gsudo]", cfgOut.ToString());
            Assert.Contains("GSUDO_MCP_MODE = \"strict\"", cfgOut.ToString());

            var dryOut = new StringWriter();
            var dryCode = await CliDispatcher.TryDispatchAsync(
                ["install", "--client", "cursor", "--dry-run", "--command", @"C:\Bin\gsudo-mcp.exe"],
                dryOut,
                TextWriter.Null,
                env);
            Assert.Equal(0, dryCode);
            Assert.Contains("[dry-run:created] cursor", dryOut.ToString());
            Assert.False(File.Exists(ClientConfigManager.GetConfigPath(AgentClient.Cursor, env)));

            var badErr = new StringWriter();
            var badCode = await CliDispatcher.TryDispatchAsync(["unknown-subcmd"], TextWriter.Null, badErr, env);
            Assert.Equal(2, badCode);
            Assert.Contains("Unknown command", badErr.ToString());
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
