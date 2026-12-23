using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexusMods.Sdk;

namespace NexusMods.Networking.NexusWebApi;

internal class HandlerRegistration : BackgroundService
{
    private readonly ILogger _logger;
    private readonly IOSInterop _osInterop;

    public HandlerRegistration(
        ILogger<HandlerRegistration> logger,
        IOSInterop osInterop)
    {
        _logger = logger;
        _osInterop = osInterop;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Afterburn: don't take nxm:// links (downloads and sign-in replies) away from another mod manager, such
            // as the official Nexus Mods app, every time Afterburn starts. Afterburn takes them only when no other
            // program has them, or when the user signs in through Afterburn (OAuth.AuthorizeRequest), or runs
            // `associate-nxm`.
            var other = await _osInterop.GetOtherUriSchemeHandler("nxm", stoppingToken);
            if (other is not null)
            {
                _logger.LogInformation("nxm:// links currently open {Program}, so Afterburn leaves them alone. Signing in through Afterburn, or running `Afterburn associate-nxm`, makes Afterburn open them", other);
                return;
            }

            await _osInterop.RegisterUriSchemeHandler(scheme: "nxm", cancellationToken: stoppingToken);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while registering handler for nxm links");
        }
    }
}
