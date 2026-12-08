using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GsudoMcp.Serialization;

namespace GsudoMcp.Audit;

public sealed record AuditEvent
{
    [JsonPropertyName("timestamp")]
    public required string Timestamp { get; init; }

    [JsonPropertyName("tool")]
    public required string Tool { get; init; }

    [JsonPropertyName("serverPid")]
    public required int ServerPid { get; init; }

    [JsonPropertyName("decision")]
    public required string Decision { get; init; }

    [JsonPropertyName("tier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tier { get; init; }

    [JsonPropertyName("executable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Executable { get; init; }

    [JsonPropertyName("args")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Args { get; init; }

    [JsonPropertyName("cwd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cwd { get; init; }

    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    [JsonPropertyName("durationSec")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DurationSec { get; init; }

    [JsonPropertyName("exitCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExitCode { get; init; }

    [JsonPropertyName("timedOut")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TimedOut { get; init; }

    [JsonPropertyName("durationMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? DurationMs { get; init; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

public sealed class AuditLogger : IDisposable
{
    private static readonly HashSet<string> SensitiveFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--password", "-p", "--secret", "--token", "--apikey"
    };

    private static readonly Regex SensitiveKvRegex = new(
        @"^([^=]*(?:password|passwd|secret|token|apikey|api_key)[^=]*)=.+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _logPath;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _dirPrepared;

    public AuditLogger(string logPath)
    {
        _logPath = logPath;
    }

    public string LogPath => _logPath;

    public static IReadOnlyList<string> RedactArgs(IReadOnlyList<string> args)
    {
        var result = new List<string>(args.Count);
        var maskNext = false;

        foreach (var arg in args)
        {
            if (maskNext)
            {
                result.Add("***");
                maskNext = false;
                continue;
            }

            if (SensitiveFlags.Contains(arg))
            {
                result.Add(arg);
                maskNext = true;
                continue;
            }

            var match = SensitiveKvRegex.Match(arg);
            if (match.Success)
            {
                result.Add($"{match.Groups[1].Value}=***");
                continue;
            }

            result.Add(arg);
        }

        return result;
    }

    public async Task LogAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        var sanitized = auditEvent with
        {
            Args = auditEvent.Args is not null ? RedactArgs(auditEvent.Args) : null
        };

        var line = JsonSerializer.Serialize(sanitized, AuditJsonContext.Default.AuditEvent) + Environment.NewLine;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (!_dirPrepared)
            {
                var dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                _dirPrepared = true;
            }
            await File.AppendAllTextAsync(_logPath, line, Utf8NoBom, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Console.Error.WriteLineAsync($"[gsudo-mcp] Failed to write audit log ({_logPath}): {ex.Message}");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _writeLock.Dispose();
    }
}
