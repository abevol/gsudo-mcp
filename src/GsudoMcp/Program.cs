using System.Text;
using GsudoMcp.Audit;
using GsudoMcp.Cli;
using GsudoMcp.Config;
using GsudoMcp.Process;
using GsudoMcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.InputEncoding = utf8NoBom;
Console.OutputEncoding = utf8NoBom;

var cliExitCode = await CliDispatcher.TryDispatchAsync(args, Console.Out, Console.Error);
if (cliExitCode.HasValue)
{
    Environment.ExitCode = cliExitCode.Value;
    return;
}

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

var runtimeConfig = RuntimeConfigLoader.Load();
builder.Services.AddSingleton(runtimeConfig);
builder.Services.AddSingleton(_ => new AuditLogger(runtimeConfig.AuditLogPath));
builder.Services.AddSingleton<IProcessRunner, SystemProcessRunner>();
builder.Services.AddSingleton(sp => new GsudoClient(
    runtimeConfig.GsudoPath,
    Environment.ProcessId,
    runtimeConfig.MaxOutputBytes,
    sp.GetRequiredService<IProcessRunner>()));
builder.Services.AddHostedService<CacheCleanupHostedService>();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "gsudo",
            Version = "0.1.0"
        };
    })
    .WithStdioServerTransport()
    .WithTools<UacTools>();

await builder.Build().RunAsync();

public sealed class CacheCleanupHostedService(GsudoClient gsudo, ILogger<CacheCleanupHostedService> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            await gsudo.StopCacheAsync(all: false, timeoutSec: 5, timeoutCts.Token);
            logger.LogInformation("Scoped gsudo cache cleanup complete for PID {Pid}.", gsudo.OwnerPid);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Best-effort gsudo cache cleanup ignored during shutdown.");
        }
    }
}
