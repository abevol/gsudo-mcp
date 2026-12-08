using System.Diagnostics;
using System.Text;

namespace GsudoMcp.Process;

public sealed record ProcessRunRequest(
    string Command,
    IReadOnlyList<string> Args,
    string? Cwd,
    int TimeoutMs,
    int MaxOutputBytes);

public sealed record ProcessRunResult(
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool StdoutTruncated,
    bool StderrTruncated,
    bool TimedOut,
    long DurationMs);

public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default);
}

public sealed class SystemProcessRunner : IProcessRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public async Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = request.Command,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        if (!string.IsNullOrEmpty(request.Cwd))
        {
            psi.WorkingDirectory = request.Cwd;
        }

        foreach (var arg in request.Args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new System.Diagnostics.Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process \"{request.Command}\".");
        }

        // Immediately close stdin so non-interactive elevated processes never hang waiting for input.
        process.StandardInput.Close();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(request.TimeoutMs);

        var stdoutTask = ReadBoundedAsync(process.StandardOutput.BaseStream, request.MaxOutputBytes);
        var stderrTask = ReadBoundedAsync(process.StandardError.BaseStream, request.MaxOutputBytes);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            TryKillTree(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch
            {
                // Best-effort wait after kill.
            }
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);
            throw;
        }

        var (stdout, stdoutTruncated) = await stdoutTask;
        var (stderr, stderrTruncated) = await stderrTask;
        sw.Stop();

        int? exitCode = null;
        if (process.HasExited)
        {
            exitCode = process.ExitCode;
        }

        return new ProcessRunResult(
            ExitCode: exitCode,
            Stdout: stdout,
            Stderr: stderr,
            StdoutTruncated: stdoutTruncated,
            StderrTruncated: stderrTruncated,
            TimedOut: timedOut,
            DurationMs: sw.ElapsedMilliseconds);
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
        var buffer = new byte[4096];
        var totalCollected = 0;
        var truncated = false;

        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0)
            {
                break;
            }

            if (totalCollected < maxBytes)
            {
                var toCopy = Math.Min(read, maxBytes - totalCollected);
                ms.Write(buffer, 0, toCopy);
                totalCollected += toCopy;
                if (toCopy < read)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        return (Utf8NoBom.GetString(ms.GetBuffer(), 0, (int)ms.Length), truncated);
    }

    private static void TryKillTree(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore race if process exited concurrently.
        }
    }
}
