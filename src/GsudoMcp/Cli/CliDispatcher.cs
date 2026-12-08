using GsudoMcp.Config;
using GsudoMcp.Process;

namespace GsudoMcp.Cli;

public static class CliDispatcher
{
    public const string AppVersion = "0.1.0";

    /// <summary>
    /// Dispatches CLI subcommands when arguments are present; returns null when no args are given (Stdio MCP server mode).
    /// </summary>
    public static async Task<int?> TryDispatchAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?>? getEnv = null,
        IProcessRunner? processRunner = null,
        CancellationToken cancellationToken = default)
    {
        if (args.Length == 0)
        {
            return null;
        }

        getEnv ??= Environment.GetEnvironmentVariable;
        processRunner ??= new SystemProcessRunner();

        var subcommand = args[0].Trim().ToLowerInvariant();
        var rest = args[1..];

        switch (subcommand)
        {
            case "--help":
            case "-h":
            case "help":
                await PrintHelpAsync(stdout);
                return 0;

            case "--version":
            case "-v":
                await stdout.WriteLineAsync($"gsudo-mcp {AppVersion}");
                return 0;

            case "config":
            case "snippet":
                return await HandleConfigAsync(rest, stdout, stderr, getEnv);

            case "install":
                return await HandleInstallAsync(rest, stdout, stderr, getEnv);

            case "uninstall":
                return await HandleUninstallAsync(rest, stdout, stderr, getEnv);

            case "doctor":
                return await HandleDoctorAsync(rest, stdout, stderr, getEnv, processRunner, cancellationToken);

            default:
                await stderr.WriteLineAsync($"Unknown command: \"{args[0]}\". Run \"gsudo-mcp --help\" for usage.");
                return 2;
        }
    }

    private static async Task PrintHelpAsync(TextWriter stdout)
    {
        await stdout.WriteLineAsync(
            """
            gsudo-mcp - Controlled Windows UAC elevation MCP server

            Usage:
              gsudo-mcp                           Start MCP server over stdio (used by AI agents)
              gsudo-mcp install [options]         Register gsudo-mcp in local AI agent configs
              gsudo-mcp uninstall [options]       Remove gsudo-mcp from local AI agent configs
              gsudo-mcp config [options]          Print copy-ready MCP config snippet
              gsudo-mcp doctor                    Check gsudo binary, UAC cache mode, and client status
              gsudo-mcp --help | --version        Show help or version

            Options:
              --client <list>       auto | all | antigravity | claude | cursor | vscode | codex
              --mode <mode>         guarded (default) | strict
              --gsudo-path <path>   Explicit path to gsudo.exe (auto-detected by default)
              --policy <path>       Optional custom policy JSON file path
              --audit-log <path>    Optional audit JSONL file path
              --command <path>      Override MCP command executable in generated config
              --dry-run             Preview changes without modifying files
            """);
    }

    private static async Task<int> HandleConfigAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv)
    {
        if (!TryParseFlags(args, out var flags, out var error))
        {
            await stderr.WriteLineAsync(error);
            return 2;
        }

        var clientRaw = flags.GetValueOrDefault("client", "antigravity");
        if (!ClientConfigManager.TryParseClient(clientRaw, out var client))
        {
            await stderr.WriteLineAsync($"Invalid --client \"{clientRaw}\". Expected: antigravity, claude, cursor, vscode, codex.");
            return 2;
        }

        if (!TryBuildInstallOptions(flags, getEnv, out var options, out var optError))
        {
            await stderr.WriteLineAsync(optError);
            return 2;
        }

        var snippet = ClientConfigManager.BuildSnippet(client, options);
        await stdout.WriteAsync(snippet);
        return 0;
    }

    private static async Task<int> HandleInstallAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv)
    {
        if (!TryParseFlags(args, out var flags, out var error))
        {
            await stderr.WriteLineAsync(error);
            return 2;
        }

        var dryRun = flags.ContainsKey("dry-run");
        var clientSpec = flags.GetValueOrDefault("client", "auto");

        if (!TryResolveTargetClients(clientSpec, allowAuto: true, getEnv, out var targets, out var targetError))
        {
            await stderr.WriteLineAsync(targetError);
            return 2;
        }

        if (targets.Count == 0)
        {
            await stderr.WriteLineAsync(
                "No supported AI agent configuration directory was detected automatically. " +
                "Specify one explicitly with: --client antigravity|claude|cursor|vscode|codex|all");
            return 1;
        }

        if (!TryBuildInstallOptions(flags, getEnv, out var options, out var optError))
        {
            await stderr.WriteLineAsync(optError);
            return 2;
        }

        if (IsDotnetHost(options.Command))
        {
            await stderr.WriteLineAsync(
                "Warning: current process host is dotnet.exe. Publish first (dotnet publish -c Release -o publish) or pass --command <path-to-gsudo-mcp.exe>.");
        }

        foreach (var target in targets)
        {
            var result = ClientConfigManager.Install(target, options, dryRun, getEnv);
            await stdout.WriteLineAsync($"[{result.Action}] {ClientConfigManager.ToCliName(result.Client)} -> {result.ConfigPath}");
            if (dryRun && result.PreviewContent is not null)
            {
                await stdout.WriteLineAsync(result.PreviewContent.TrimEnd());
                await stdout.WriteLineAsync();
            }
        }

        if (!dryRun)
        {
            await stdout.WriteLineAsync("Done. Restart your AI agent client(s) to load the \"gsudo\" MCP server.");
        }
        return 0;
    }

    private static async Task<int> HandleUninstallAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv)
    {
        if (!TryParseFlags(args, out var flags, out var error))
        {
            await stderr.WriteLineAsync(error);
            return 2;
        }

        var dryRun = flags.ContainsKey("dry-run");
        var clientSpec = flags.GetValueOrDefault("client", "all");

        if (!TryResolveTargetClients(clientSpec, allowAuto: false, getEnv, out var targets, out var targetError))
        {
            await stderr.WriteLineAsync(targetError);
            return 2;
        }

        foreach (var target in targets)
        {
            var result = ClientConfigManager.Uninstall(target, dryRun, getEnv);
            await stdout.WriteLineAsync($"[{result.Action}] {ClientConfigManager.ToCliName(result.Client)} -> {result.ConfigPath}");
        }

        return 0;
    }

    private static async Task<int> HandleDoctorAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv,
        IProcessRunner runner,
        CancellationToken cancellationToken)
    {
        if (args.Length > 0)
        {
            await stderr.WriteLineAsync($"\"doctor\" does not accept arguments (got \"{args[0]}\").");
            return 2;
        }

        var config = RuntimeConfigLoader.Load(getEnv);
        var gsudoExists = File.Exists(config.GsudoPath);

        await stdout.WriteLineAsync($"gsudo-mcp version : {AppVersion}");
        await stdout.WriteLineAsync($"Command path      : {ResolveDefaultCommand(getEnv)}");
        await stdout.WriteLineAsync($"gsudo.exe path    : {config.GsudoPath} ({(gsudoExists ? "found" : "NOT FOUND")})");
        await stdout.WriteLineAsync($"Policy mode       : {config.Mode.ToString().ToLowerInvariant()}");
        await stdout.WriteLineAsync($"Audit log path    : {config.AuditLogPath}");

        if (gsudoExists)
        {
            try
            {
                var client = new GsudoClient(config.GsudoPath, Environment.ProcessId, config.MaxOutputBytes, runner);
                var status = await client.GetStatusAsync(cancellationToken: cancellationToken);
                await stdout.WriteLineAsync($"Current user      : {status.UserName} (AdminMember={status.IsAdminMember}, Integrity={status.IntegrityLevel})");
                await stdout.WriteLineAsync($"gsudo CacheMode   : {status.CacheMode} (ActiveSessions={status.CacheSessionsCount})");
                if (status.CacheMode.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                {
                    await stdout.WriteLineAsync("Recommendation    : Switch gsudo CacheMode from Auto to Explicit for tighter UAC isolation:");
                    await stdout.WriteLineAsync($"                    \"{config.GsudoPath}\" config CacheMode Explicit");
                }
            }
            catch (Exception ex)
            {
                await stdout.WriteLineAsync($"gsudo status error: {ex.Message}");
            }
        }
        else
        {
            await stdout.WriteLineAsync("Recommendation    : Install gsudo (scoop install gsudo) or set GSUDO_PATH.");
        }

        await stdout.WriteLineAsync("Agent clients:");
        var detected = new HashSet<AgentClient>(ClientConfigManager.DetectClients(getEnv));
        foreach (var agent in ClientConfigManager.AllClients)
        {
            var cfgPath = ClientConfigManager.GetConfigPath(agent, getEnv);
            var configured = ClientConfigManager.IsConfigured(agent, getEnv);
            var state = configured ? "configured" : (detected.Contains(agent) ? "detected (not configured)" : "not detected");
            await stdout.WriteLineAsync($"  - {ClientConfigManager.ToCliName(agent),-12}: {state} ({cfgPath})");
        }

        return gsudoExists ? 0 : 1;
    }

    private static bool TryBuildInstallOptions(
        Dictionary<string, string> flags,
        Func<string, string?> getEnv,
        out InstallOptions options,
        out string error)
    {
        error = string.Empty;
        var modeRaw = flags.GetValueOrDefault("mode", "guarded").Trim().ToLowerInvariant();
        if (modeRaw is not ("guarded" or "strict"))
        {
            options = default!;
            error = $"Invalid --mode \"{modeRaw}\". Expected: guarded or strict.";
            return false;
        }

        var mode = modeRaw == "strict" ? PolicyMode.Strict : PolicyMode.Guarded;
        var command = flags.TryGetValue("command", out var explicitCmd) && !string.IsNullOrWhiteSpace(explicitCmd)
            ? explicitCmd.Trim()
            : ResolveDefaultCommand(getEnv);

        string? gsudoPath = null;
        if (flags.TryGetValue("gsudo-path", out var explicitGsudo))
        {
            gsudoPath = explicitGsudo.Trim();
        }
        else
        {
            var resolved = RuntimeConfigLoader.ResolveGsudoPath(getEnv);
            if (Path.IsPathRooted(resolved) && File.Exists(resolved))
            {
                gsudoPath = resolved;
            }
        }

        flags.TryGetValue("policy", out var policyPath);
        flags.TryGetValue("audit-log", out var auditLogPath);

        options = new InstallOptions(command, gsudoPath, mode, policyPath, auditLogPath);
        return true;
    }

    private static bool TryResolveTargetClients(
        string clientSpec,
        bool allowAuto,
        Func<string, string?> getEnv,
        out List<AgentClient> targets,
        out string error)
    {
        targets = [];
        error = string.Empty;
        var normalized = clientSpec.Trim().ToLowerInvariant();

        if (normalized == "auto")
        {
            if (!allowAuto)
            {
                error = "--client auto is only supported for install.";
                return false;
            }
            targets.AddRange(ClientConfigManager.DetectClients(getEnv));
            return true;
        }

        if (normalized == "all")
        {
            targets.AddRange(ClientConfigManager.AllClients);
            return true;
        }

        var seen = new HashSet<AgentClient>();
        foreach (var token in clientSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ClientConfigManager.TryParseClient(token, out var client))
            {
                error = $"Unknown client \"{token}\". Valid clients: antigravity, claude, cursor, vscode, codex, all" +
                        (allowAuto ? ", auto." : ".");
                return false;
            }
            if (seen.Add(client))
            {
                targets.Add(client);
            }
        }

        if (targets.Count == 0)
        {
            error = "No valid client specified in --client.";
            return false;
        }
        return true;
    }

    private static bool TryParseFlags(string[] args, out Dictionary<string, string> flags, out string error)
    {
        flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = string.Empty;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                error = $"Unexpected positional argument \"{token}\". Run \"gsudo-mcp --help\" for usage.";
                return false;
            }

            var key = token[2..];
            if (string.IsNullOrWhiteSpace(key))
            {
                error = "Invalid empty flag \"--\".";
                return false;
            }

            if (key.Equals("dry-run", StringComparison.OrdinalIgnoreCase))
            {
                flags["dry-run"] = "true";
                continue;
            }

            if (i + 1 >= args.Length)
            {
                error = $"Missing value for option \"--{key}\".";
                return false;
            }

            var value = args[++i];
            flags[key] = value;
        }

        return true;
    }

    private static string ResolveDefaultCommand(Func<string, string?> getEnv)
    {
        var currentExe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(currentExe) && !IsDotnetHost(currentExe))
        {
            return currentExe;
        }

        var localAppData = getEnv("LOCALAPPDATA")?.Trim();
        if (!string.IsNullOrEmpty(localAppData))
        {
            var installed = Path.Combine(localAppData, "gsudo-mcp", "bin", "gsudo-mcp.exe");
            if (File.Exists(installed))
            {
                return installed;
            }
        }

        return currentExe ?? "gsudo-mcp";
    }

    private static bool IsDotnetHost(string commandPath) =>
        Path.GetFileName(commandPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase);
}
