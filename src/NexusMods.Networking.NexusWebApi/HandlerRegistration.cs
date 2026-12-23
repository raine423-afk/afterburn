using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexusMods.Sdk;
using NexusMods.Sdk.Settings;

namespace NexusMods.Networking.NexusWebApi;

internal class HandlerRegistration : BackgroundService
{
    private readonly ILogger _logger;
    private readonly IOSInterop _osInterop;
    private readonly ISettingsManager? _settingsManager;

    public HandlerRegistration(
        ILogger<HandlerRegistration> logger,
        IOSInterop osInterop,
        ISettingsManager? settingsManager = null)
    {
        _logger = logger;
        _osInterop = osInterop;
        _settingsManager = settingsManager;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Afterburn: don't take nxm:// links (downloads and sign-in replies) away from another mod manager, such
            // as the official Nexus Mods app, every time Afterburn starts. Afterburn takes them only when no other
            // program has them, or when the user signs in through Afterburn (OAuth.AuthorizeRequest), or runs
            // `associate-nxm`.
            // Afterburn: unless the user switched on "Always open Nexus Mods download links in Afterburn".
            var always = _settingsManager?.Get<NxmLinkSettings>().AlwaysOpenNxmLinks ?? false;
            var other = always ? null : await _osInterop.GetOtherUriSchemeHandler("nxm", stoppingToken);
            if (other is not null)
            {
                _logger.LogInformation("nxm:// links currently open {Program}, so Afterburn leaves them alone. Turn on \"Always open Nexus Mods download links in Afterburn\" in Settings, or sign in through Afterburn, to make Afterburn open them", other);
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
