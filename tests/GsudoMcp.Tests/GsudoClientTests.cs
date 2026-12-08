using System.Text.Json;
using GsudoMcp.Process;
using Xunit;

namespace GsudoMcp.Tests;

internal sealed class FakeProcessRunner : IProcessRunner
{
    private readonly Func<ProcessRunRequest, ProcessRunResult> _handler;
    public List<ProcessRunRequest> Calls { get; } = [];

    public FakeProcessRunner(Func<ProcessRunRequest, ProcessRunResult>? handler = null)
    {
        _handler = handler ?? (_ => new ProcessRunResult(0, string.Empty, string.Empty, false, false, false, 5));
    }

    public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default)
    {
        Calls.Add(request);
        return Task.FromResult(_handler(request));
    }
}

public sealed class GsudoClientTests
{
    [Fact]
    public async Task RunElevatedPassesExactGsudoFlagsWithoutDoubleDash()
    {
        var runner = new FakeProcessRunner();
        var client = new GsudoClient(@"C:\gsudo\gsudo.exe", 4242, 4096, runner);

        await client.RunElevatedAsync("sc.exe", ["query", "wuauserv"], @"C:\Workspace", 25);

        Assert.Single(runner.Calls);
        var req = runner.Calls[0];
        Assert.Equal(@"C:\gsudo\gsudo.exe", req.Command);
        Assert.Equal(
            ["--direct", "--disableInput", "--loglevel", "Error", "--chdir", @"C:\Workspace", "sc.exe", "query", "wuauserv"],
            req.Args);
        Assert.DoesNotContain("--", req.Args);
        Assert.Equal(25000, req.TimeoutMs);
    }

    [Fact]
    public async Task StartCacheAndStopCacheBindToOwnerPidOrKillAll()
    {
        var runner = new FakeProcessRunner();
        var client = new GsudoClient(@"C:\gsudo\gsudo.exe", 9876, 4096, runner);

        await client.StartCacheAsync("00:05:00", 40);
        await client.StopCacheAsync();
        await client.StopCacheAsync(all: true);

        Assert.Equal(["cache", "on", "-p", "9876", "-d", "00:05:00"], runner.Calls[0].Args);
        Assert.Equal(40000, runner.Calls[0].TimeoutMs);
        Assert.Equal(["cache", "off", "-p", "9876"], runner.Calls[1].Args);
        Assert.Equal(["-k"], runner.Calls[2].Args);
    }

    [Fact]
    public async Task GetStatusParsesGsudoJson()
    {
        var runner = new FakeProcessRunner(_ => new ProcessRunResult(
            0,
            JsonSerializer.Serialize(new
            {
                CallerPid = 5555,
                UserName = @"TEST-PC\alice",
                IsElevated = false,
                IsAdminMember = true,
                IntegrityLevel = "Medium",
                CacheMode = "Explicit",
                CacheAvailable = true,
                CacheSessionsCount = 1,
                IsRedirected = true
            }),
            string.Empty,
            false,
            false,
            false,
            8));

        var client = new GsudoClient(@"C:\gsudo\gsudo.exe", 5555, 4096, runner);
        var status = await client.GetStatusAsync();

        Assert.Equal(5555, status.ServerPid);
        Assert.False(status.IsElevated);
        Assert.True(status.IsAdminMember);
        Assert.Equal("Explicit", status.CacheMode);
        Assert.True(status.CacheAvailable);
        Assert.Equal(1, status.CacheSessionsCount);
    }
}
