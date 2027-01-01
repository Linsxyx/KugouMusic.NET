using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services.Startup;

internal interface IStartupActivationService
{
    Task HandleAsync(StartupActivationRequest request, CancellationToken cancellationToken);
}

internal sealed class StartupActivationService(
    ILogger<StartupActivationService> logger,
    IMainWindowService mainWindowService) : IStartupActivationService
{
    private readonly ILogger<StartupActivationService> _logger = logger;

    public Task HandleAsync(StartupActivationRequest request, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Handling startup activation request. Kind: {Kind}, ArgsCount: {ArgsCount}, HasActivationToken: {HasToken}",
            request.Kind,
            request.Args.Length,
            !string.IsNullOrWhiteSpace(request.ActivationToken));

        if (!string.Equals(request.Kind, StartupActivationConstants.ActivateKind, StringComparison.Ordinal))
        {
            _logger.LogWarning("Ignoring unsupported startup activation kind: {Kind}", request.Kind);
            return Task.CompletedTask;
        }

        if (request.Args.Length > 0)
        {
            _logger.LogInformation(
                "Startup activation request carries extra args ({ArgsCount}); activating main window while reserving args handling.",
                request.Args.Length);
        }

        mainWindowService.ShowMainWindow();
        return Task.CompletedTask;
    }
}
