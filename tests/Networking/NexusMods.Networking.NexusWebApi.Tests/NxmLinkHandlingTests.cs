using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Sdk;
using NexusMods.Sdk.Settings;
using NSubstitute;

namespace NexusMods.Networking.NexusWebApi.Tests;

/// <summary>
/// Afterburn: nxm:// links aren't taken from another mod manager unless the user asks.
/// </summary>
public class NxmLinkHandlingTests
{
    private static async Task<IOSInterop> Start(string? otherProgram, bool alwaysOpen)
    {
        var os = Substitute.For<IOSInterop>();
        os.GetOtherUriSchemeHandler("nxm", Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(otherProgram));
        var settings = Substitute.For<ISettingsManager>();
        settings.Get<NxmLinkSettings>().Returns(new NxmLinkSettings { AlwaysOpenNxmLinks = alwaysOpen });

        var registration = new HandlerRegistration(NullLogger<HandlerRegistration>.Instance, os, settings);
        await registration.StartAsync(CancellationToken.None);
        await registration.ExecuteTask!;
        return os;
    }

    [Fact]
    public async Task LinksAnotherProgramHasAreLeftAlone()
    {
        var os = await Start(otherProgram: @"C:\Program Files\Vortex\Vortex.exe", alwaysOpen: false);
        await os.DidNotReceive().RegisterUriSchemeHandler("nxm", Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinksNoProgramHasAreTaken()
    {
        var os = await Start(otherProgram: null, alwaysOpen: false);
        await os.Received(1).RegisterUriSchemeHandler("nxm", Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithTheSwitchOnAfterburnAlwaysTakesThem()
    {
        var os = await Start(otherProgram: @"C:\Program Files\Vortex\Vortex.exe", alwaysOpen: true);
        await os.Received(1).RegisterUriSchemeHandler("nxm", Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await os.DidNotReceive().GetOtherUriSchemeHandler("nxm", Arg.Any<CancellationToken>());
    }
}
