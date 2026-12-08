using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GsudoMcp.Audit;
using GsudoMcp.Cli;
using GsudoMcp.Config;
using GsudoMcp.Process;
using GsudoMcp.Resources;
using GsudoMcp.Serialization;
using GsudoMcp.Tools;
using Microsoft.Extensions.AI;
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
var schemaOptions = AppJsonOptions.CreatePortableSchemaOptions();

var mcpBuilder = builder.Services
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
    .WithResources<PolicyResources>();

RegisterPortableTools<UacTools>(mcpBuilder, serializerOptions, schemaOptions);

await builder.Build().RunAsync();

static void RegisterPortableTools<[DynamicallyAccessedMembers(
    DynamicallyAccessedMemberTypes.PublicMethods |
    DynamicallyAccessedMemberTypes.NonPublicMethods |
    DynamicallyAccessedMemberTypes.PublicConstructors)] TToolType>(
    IMcpServerBuilder builder,
    JsonSerializerOptions serializerOptions,
    AIJsonSchemaCreateOptions schemaOptions)
{
    foreach (var method in typeof(TToolType).GetMethods(
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
    {
        if (method.GetCustomAttribute<McpServerToolAttribute>() is null)
        {
            continue;
        }

        builder.Services.AddSingleton<McpServerTool>(services =>
        {
            var createOptions = new McpServerToolCreateOptions
            {
                Services = services,
                SerializerOptions = serializerOptions,
                SchemaCreateOptions = schemaOptions
            };

            return method.IsStatic
                ? McpServerTool.Create(method, target: null, createOptions)
                : McpServerTool.Create(method, static r => (object)ActivatorUtilities.CreateInstance<TToolType>(r.Services!)!, createOptions);
        });
    }
}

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
