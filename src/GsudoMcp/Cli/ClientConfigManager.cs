using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GsudoMcp.Config;

namespace GsudoMcp.Cli;

public enum AgentClient
{
    Antigravity,
    Claude,
    Cursor,
    VsCode,
    Codex
}

public sealed record InstallOptions(
    string Command,
    string? GsudoPath,
    PolicyMode Mode,
    string? PolicyPath = null,
    string? AuditLogPath = null);

public sealed record ClientConfigResult(
    AgentClient Client,
    string ConfigPath,
    string Action,
    string? PreviewContent = null);

public static class ClientConfigManager
{
    public const string ServerKey = "gsudo";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonDocumentOptions LenientJsonReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions PrettyJsonWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex TomlSectionHeaderRegex = new(
        @"^\s*\[([^\]]+)\]\s*(?:#.*)?$",
        RegexOptions.Compiled);

    public static IReadOnlyList<AgentClient> AllClients { get; } =
    [
        AgentClient.Antigravity,
        AgentClient.Claude,
        AgentClient.Cursor,
        AgentClient.VsCode,
        AgentClient.Codex
    ];

    public static string ToCliName(AgentClient client) => client switch
    {
        AgentClient.Antigravity => "antigravity",
        AgentClient.Claude => "claude",
        AgentClient.Cursor => "cursor",
        AgentClient.VsCode => "vscode",
        AgentClient.Codex => "codex",
        _ => throw new ArgumentOutOfRangeException(nameof(client), client, null)
    };

    public static bool TryParseClient(string raw, out AgentClient client)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "antigravity":
            case "agy":
                client = AgentClient.Antigravity;
                return true;
            case "claude":
            case "claude-code":
                client = AgentClient.Claude;
                return true;
            case "cursor":
                client = AgentClient.Cursor;
                return true;
            case "vscode":
            case "vs-code":
            case "code":
                client = AgentClient.VsCode;
                return true;
            case "codex":
                client = AgentClient.Codex;
                return true;
            default:
                client = default;
                return false;
        }
    }

    public static string GetConfigPath(AgentClient client, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var userProfile = getEnv("USERPROFILE")?.Trim();
        if (string.IsNullOrEmpty(userProfile))
        {
            userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        var appData = getEnv("APPDATA")?.Trim();
        if (string.IsNullOrEmpty(appData))
        {
            appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }

        return client switch
        {
            AgentClient.Antigravity => Path.Combine(userProfile, ".gemini", "config", "mcp_config.json"),
            AgentClient.Claude => Path.Combine(userProfile, ".claude.json"),
            AgentClient.Cursor => Path.Combine(userProfile, ".cursor", "mcp.json"),
            AgentClient.VsCode => Path.Combine(appData, "Code", "User", "mcp.json"),
            AgentClient.Codex => Path.Combine(userProfile, ".codex", "config.toml"),
            _ => throw new ArgumentOutOfRangeException(nameof(client), client, null)
        };
    }

    public static IReadOnlyList<AgentClient> DetectClients(
        Func<string, string?>? getEnv = null,
        Func<string, bool>? dirExists = null,
        Func<string, bool>? fileExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        dirExists ??= Directory.Exists;
        fileExists ??= File.Exists;

        var detected = new List<AgentClient>();
        foreach (var client in AllClients)
        {
            var configPath = GetConfigPath(client, getEnv);
            var parentDir = Path.GetDirectoryName(configPath);
            if (fileExists(configPath) || (!string.IsNullOrEmpty(parentDir) && dirExists(parentDir)))
            {
                // For Claude (~/.claude.json sits directly in USERPROFILE), require ~/.claude.json or ~/.claude dir.
                if (client == AgentClient.Claude && !fileExists(configPath))
                {
                    var userProfile = Path.GetDirectoryName(configPath) ?? string.Empty;
                    if (!dirExists(Path.Combine(userProfile, ".claude")))
                    {
                        continue;
                    }
                }
                detected.Add(client);
            }
        }
        return detected;
    }

    public static bool IsConfigured(
        AgentClient client,
        Func<string, string?>? getEnv = null,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var configPath = GetConfigPath(client, getEnv);
        if (!fileExists(configPath))
        {
            return false;
        }

        var content = File.ReadAllText(configPath, Encoding.UTF8);
        if (client == AgentClient.Codex)
        {
            return ContainsTomlGsudoSection(content);
        }

        try
        {
            var root = JsonNode.Parse(content, documentOptions: LenientJsonReadOptions) as JsonObject;
            var rootKey = GetJsonRootKey(client);
            return root?[rootKey] is JsonObject servers && servers.ContainsKey(ServerKey);
        }
        catch
        {
            return false;
        }
    }

    public static string BuildSnippet(AgentClient client, InstallOptions options)
    {
        if (client == AgentClient.Codex)
        {
            return BuildCodexTomlBlock(options);
        }

        var root = new JsonObject();
        var rootKey = GetJsonRootKey(client);
        var servers = new JsonObject
        {
            [ServerKey] = BuildJsonServerEntry(client, options)
        };
        root[rootKey] = servers;
        return root.ToJsonString(PrettyJsonWriteOptions) + Environment.NewLine;
    }

    public static ClientConfigResult Install(
        AgentClient client,
        InstallOptions options,
        bool dryRun = false,
        Func<string, string?>? getEnv = null)
    {
        var configPath = GetConfigPath(client, getEnv);
        var existing = File.Exists(configPath) ? File.ReadAllText(configPath, Encoding.UTF8) : null;

        var updatedContent = client == AgentClient.Codex
            ? MergeCodexToml(existing ?? string.Empty, options)
            : MergeJsonConfig(existing, client, options);

        var action = existing is null ? "created" : "updated";
        if (dryRun)
        {
            return new ClientConfigResult(client, configPath, $"dry-run:{action}", updatedContent);
        }

        var parentDir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        File.WriteAllText(configPath, updatedContent, Utf8NoBom);
        return new ClientConfigResult(client, configPath, action, updatedContent);
    }

    public static ClientConfigResult Uninstall(
        AgentClient client,
        bool dryRun = false,
        Func<string, string?>? getEnv = null)
    {
        var configPath = GetConfigPath(client, getEnv);
        if (!File.Exists(configPath))
        {
            return new ClientConfigResult(client, configPath, "skipped:not-found");
        }

        var existing = File.ReadAllText(configPath, Encoding.UTF8);
        string updatedContent;
        bool removed;

        if (client == AgentClient.Codex)
        {
            (updatedContent, removed) = RemoveCodexTomlSection(existing);
        }
        else
        {
            (updatedContent, removed) = RemoveJsonConfigEntry(existing, client);
        }

        if (!removed)
        {
            return new ClientConfigResult(client, configPath, "skipped:not-configured");
        }

        if (dryRun)
        {
            return new ClientConfigResult(client, configPath, "dry-run:removed", updatedContent);
        }

        File.WriteAllText(configPath, updatedContent, Utf8NoBom);
        return new ClientConfigResult(client, configPath, "removed", updatedContent);
    }

    private static string GetJsonRootKey(AgentClient client) =>
        client == AgentClient.VsCode ? "servers" : "mcpServers";

    private static JsonObject BuildJsonServerEntry(AgentClient client, InstallOptions options)
    {
        var entry = new JsonObject();
        if (client == AgentClient.VsCode)
        {
            entry["type"] = "stdio";
        }

        entry["command"] = options.Command;
        entry["env"] = BuildEnvObject(options);
        return entry;
    }

    private static JsonObject BuildEnvObject(InstallOptions options)
    {
        var env = new JsonObject
        {
            ["GSUDO_MCP_MODE"] = options.Mode.ToString().ToLowerInvariant()
        };

        if (!string.IsNullOrWhiteSpace(options.GsudoPath))
        {
            env["GSUDO_PATH"] = options.GsudoPath.Trim();
        }
        if (!string.IsNullOrWhiteSpace(options.PolicyPath))
        {
            env["GSUDO_MCP_POLICY"] = options.PolicyPath.Trim();
        }
        if (!string.IsNullOrWhiteSpace(options.AuditLogPath))
        {
            env["GSUDO_MCP_AUDIT_LOG"] = options.AuditLogPath.Trim();
        }

        return env;
    }

    private static string MergeJsonConfig(string? existingJson, AgentClient client, InstallOptions options)
    {
        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            root = new JsonObject();
        }
        else
        {
            var parsed = JsonNode.Parse(existingJson, documentOptions: LenientJsonReadOptions);
            root = parsed as JsonObject
                ?? throw new InvalidOperationException($"Expected top-level JSON object in {ToCliName(client)} config.");
        }

        var rootKey = GetJsonRootKey(client);
        JsonObject servers;
        if (root[rootKey] is JsonObject existingServers)
        {
            servers = existingServers;
        }
        else
        {
            servers = new JsonObject();
            root[rootKey] = servers;
        }

        servers[ServerKey] = BuildJsonServerEntry(client, options);
        return root.ToJsonString(PrettyJsonWriteOptions) + Environment.NewLine;
    }

    private static (string Content, bool Removed) RemoveJsonConfigEntry(string existingJson, AgentClient client)
    {
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            return (existingJson, false);
        }

        var root = JsonNode.Parse(existingJson, documentOptions: LenientJsonReadOptions) as JsonObject
            ?? throw new InvalidOperationException($"Expected top-level JSON object in {ToCliName(client)} config.");

        var rootKey = GetJsonRootKey(client);
        if (root[rootKey] is not JsonObject servers || !servers.ContainsKey(ServerKey))
        {
            return (existingJson, false);
        }

        servers.Remove(ServerKey);
        return (root.ToJsonString(PrettyJsonWriteOptions) + Environment.NewLine, true);
    }

    private static string BuildCodexTomlBlock(InstallOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[mcp_servers.gsudo]");
        sb.Append("command = ").AppendLine(FormatTomlString(options.Command));
        sb.AppendLine();
        sb.AppendLine("[mcp_servers.gsudo.env]");
        sb.Append("GSUDO_MCP_MODE = ").AppendLine(FormatTomlString(options.Mode.ToString().ToLowerInvariant()));

        if (!string.IsNullOrWhiteSpace(options.GsudoPath))
        {
            sb.Append("GSUDO_PATH = ").AppendLine(FormatTomlString(options.GsudoPath.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(options.PolicyPath))
        {
            sb.Append("GSUDO_MCP_POLICY = ").AppendLine(FormatTomlString(options.PolicyPath.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(options.AuditLogPath))
        {
            sb.Append("GSUDO_MCP_AUDIT_LOG = ").AppendLine(FormatTomlString(options.AuditLogPath.Trim()));
        }

        return sb.ToString();
    }

    private static string MergeCodexToml(string existingToml, InstallOptions options)
    {
        var (cleaned, _) = RemoveCodexTomlSection(existingToml);
        var block = BuildCodexTomlBlock(options);

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return block;
        }

        return cleaned.TrimEnd() + Environment.NewLine + Environment.NewLine + block;
    }

    private static (string Content, bool Removed) RemoveCodexTomlSection(string existingToml)
    {
        if (string.IsNullOrWhiteSpace(existingToml))
        {
            return (string.Empty, false);
        }

        var lines = existingToml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var kept = new List<string>(lines.Length);
        var skipping = false;
        var removed = false;

        foreach (var line in lines)
        {
            var match = TomlSectionHeaderRegex.Match(line);
            if (match.Success)
            {
                var sectionName = match.Groups[1].Value.Trim();
                if (IsGsudoTomlSection(sectionName))
                {
                    skipping = true;
                    removed = true;
                    continue;
                }

                skipping = false;
            }

            if (!skipping)
            {
                kept.Add(line);
            }
        }

        var joined = string.Join(Environment.NewLine, kept).TrimEnd();
        return (joined.Length == 0 ? string.Empty : joined + Environment.NewLine, removed);
    }

    private static bool ContainsTomlGsudoSection(string toml)
    {
        var lines = toml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (var line in lines)
        {
            var match = TomlSectionHeaderRegex.Match(line);
            if (match.Success && IsGsudoTomlSection(match.Groups[1].Value.Trim()))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsGsudoTomlSection(string sectionName) =>
        sectionName.Equals("mcp_servers.gsudo", StringComparison.OrdinalIgnoreCase) ||
        sectionName.StartsWith("mcp_servers.gsudo.", StringComparison.OrdinalIgnoreCase);

    private static string FormatTomlString(string value)
    {
        var escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }
}
