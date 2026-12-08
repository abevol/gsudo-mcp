using System.Text.Json;

namespace GsudoMcp.Process;

public sealed record GsudoStatus(
    int CallerPid,
    string UserName,
    bool IsElevated,
    bool IsAdminMember,
    string IntegrityLevel,
    string CacheMode,
    bool CacheAvailable,
    int CacheSessionsCount,
    bool IsRedirected,
    string GsudoPath,
    int ServerPid);

public sealed class GsudoClient
{
    private readonly string _gsudoPath;
    private readonly int _ownerPid;
    private readonly int _maxOutputBytes;
    private readonly IProcessRunner _runner;

    public GsudoClient(string gsudoPath, int ownerPid, int maxOutputBytes, IProcessRunner runner)
    {
        _gsudoPath = gsudoPath;
        _ownerPid = ownerPid;
        _maxOutputBytes = maxOutputBytes;
        _runner = runner;
    }

    public int OwnerPid => _ownerPid;
    public string GsudoPath => _gsudoPath;

    public async Task<GsudoStatus> GetStatusAsync(int timeoutSec = 10, CancellationToken cancellationToken = default)
    {
        var res = await _runner.RunAsync(
            new ProcessRunRequest(_gsudoPath, ["status", "--json"], null, timeoutSec * 1000, _maxOutputBytes),
            cancellationToken);

        if (res.TimedOut)
        {
            throw new TimeoutException($"gsudo status --json timed out after {timeoutSec}s.");
        }

        if (res.ExitCode != 0 && string.IsNullOrWhiteSpace(res.Stdout))
        {
            throw new InvalidOperationException($"gsudo status --json failed (exit {res.ExitCode}): {res.Stderr.Trim()}");
        }

        using var doc = JsonDocument.Parse(res.Stdout);
        var root = doc.RootElement;

        return new GsudoStatus(
            CallerPid: GetInt(root, "CallerPid"),
            UserName: GetString(root, "UserName"),
            IsElevated: GetBool(root, "IsElevated"),
            IsAdminMember: GetBool(root, "IsAdminMember"),
            IntegrityLevel: GetString(root, "IntegrityLevel", "Unknown"),
            CacheMode: GetString(root, "CacheMode", "Unknown"),
            CacheAvailable: GetBool(root, "CacheAvailable"),
            CacheSessionsCount: GetInt(root, "CacheSessionsCount"),
            IsRedirected: GetBool(root, "IsRedirected"),
            GsudoPath: _gsudoPath,
            ServerPid: _ownerPid);
    }

    public Task<ProcessRunResult> StartCacheAsync(
        string durationFormatted,
        int timeoutSec = 45,
        CancellationToken cancellationToken = default)
    {
        return _runner.RunAsync(
            new ProcessRunRequest(
                _gsudoPath,
                ["cache", "on", "-p", _ownerPid.ToString(), "-d", durationFormatted],
                null,
                timeoutSec * 1000,
                _maxOutputBytes),
            cancellationToken);
    }

    public Task<ProcessRunResult> StopCacheAsync(
        bool all = false,
        int timeoutSec = 10,
        CancellationToken cancellationToken = default)
    {
        string[] args = all
            ? ["-k"]
            : ["cache", "off", "-p", _ownerPid.ToString()];

        return _runner.RunAsync(
            new ProcessRunRequest(_gsudoPath, args, null, timeoutSec * 1000, _maxOutputBytes),
            cancellationToken);
    }

    public Task<ProcessRunResult> RunElevatedAsync(
        string executable,
        IReadOnlyList<string> args,
        string? cwd,
        int timeoutSec,
        CancellationToken cancellationToken = default)
    {
        // gsudo 2.6.1 stops parsing options at the first non-option token and does not accept "--".
        var gsudoArgs = new List<string>(6 + args.Count)
        {
            "--direct",
            "--disableInput",
            "--loglevel",
            "Error"
        };

        if (!string.IsNullOrEmpty(cwd))
        {
            gsudoArgs.Add("--chdir");
            gsudoArgs.Add(cwd);
        }

        gsudoArgs.Add(executable);
        gsudoArgs.AddRange(args);

        return _runner.RunAsync(
            new ProcessRunRequest(_gsudoPath, gsudoArgs, cwd, timeoutSec * 1000, _maxOutputBytes),
            cancellationToken);
    }

    private static int GetInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : 0;

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False && prop.GetBoolean();

    private static string GetString(JsonElement root, string name, string fallback = "") =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? fallback
            : fallback;
}
