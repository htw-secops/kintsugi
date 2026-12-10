using System.Reflection;
using Kintsugi.Application.UpgradePaths.Commands.SignServerWrittenScripts;
using MediatR;

namespace Kintsugi.WebApi.UpgradePathScanning;

/// <summary>A minute after the server starts, and every six hours after, takes and signs this build's
/// package-manager scripts wherever an earlier build's script is the one signed
/// (<see cref="SignServerWrittenScriptsCommand"/>). A new script only ever arrives with a deploy, so the
/// first pass does the work; the later ones cover a first pass the database refused.</summary>
public class ServerWrittenScriptSignBackgroundService : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ServerWrittenScriptSignBackgroundService> _logger;

    public ServerWrittenScriptSignBackgroundService(IServiceScopeFactory scopeFactory, ILogger<ServerWrittenScriptSignBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The version the sidebar shows (SERVER_VERSION, see AdminServerController), so the approval names the build.
        var version = typeof(ServerWrittenScriptSignBackgroundService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        var signedBy = $"Kintsugi server {version} (its own server-written script)";
        var delay = FirstRun;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken);
                delay = Interval;

                using var scope = _scopeFactory.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>()
                    .Send(new SignServerWrittenScriptsCommand(signedBy), stoppingToken);
                foreach (var platform in result.Signed)
                {
                    _logger.LogInformation("Took and signed this build's script for {Platform}", platform);
                }

                foreach (var note in result.Notes)
                {
                    _logger.LogWarning("Server-written script left for a person: {Note}", note);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Signing this build's server-written scripts failed");
            }
        }
    }
}
