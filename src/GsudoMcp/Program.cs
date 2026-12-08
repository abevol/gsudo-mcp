using System.Text;
using GsudoMcp.Audit;
using GsudoMcp.Cli;
using GsudoMcp.Config;
using GsudoMcp.Process;
using GsudoMcp.Resources;
using GsudoMcp.Serialization;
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

var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args
});

builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddProvider(new StderrLoggerProvider());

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

var serializerOptions = AppJsonOptions.CreateMcpToolSerializerOptions();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "gsudo",
            Version = CliDispatcher.AppVersion
        };
        options.ServerInstructions = ServerGuidance.Instructions;
    })
    .WithStdioServerTransport()
    .WithTools<UacTools>(serializerOptions)
    .WithResources<PolicyResources>();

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

internal sealed class StderrLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new StderrLogger(categoryName);

    public void Dispose()
    {
    }

    private sealed class StderrLogger(string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (exception is not null)
            {
                message = $"{message} {exception}";
            }
            Console.Error.WriteLine($"[{logLevel}] {categoryName}: {message}");
        }
    }
}
