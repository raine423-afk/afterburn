using FluentAssertions;
using NexusMods.Sdk;

namespace NexusMods.Sdk.Tests;

/// <summary>
/// Afterburn: sign-in codes, OAuth state, download keys, tokens and API keys never reach a log.
/// </summary>
public class LogRedactorTests
{
    private const string ApiKey = "QmFzZTY0QmFzZTY0QmFzZTY0QmFzZTY0--QmFzZTY0QmFzZTY0--QmFzZTY0QmFzZTY0QmFzZTY0";

    [Test]
    public void StartupArgumentsKeepOnlyTheShapeOfLinks()
    {
        var described = LogRedactor.DescribeArguments([
            "nxm://oauth/callback?code=AUTH-CODE-123&state=STATE-456",
            "nxm://cyberpunk2077/mods/107/files/123?key=DOWNLOADKEY&expires=1700000000&user_id=42",
        ]);

        described.Should().Be("nxm://oauth/callback?<redacted> nxm://cyberpunk2077/mods/107/files/123?<redacted>");
        described.Should().NotContain("AUTH-CODE").And.NotContain("STATE-456").And.NotContain("DOWNLOADKEY").And.NotContain("42");
    }

    [Test]
    public void KeysPassedOnTheCommandLineAreHidden()
    {
        LogRedactor.DescribeArguments(["nexus-api-key", "-a", ApiKey]).Should().Be("nexus-api-key -a <redacted>");
        LogRedactor.DescribeArguments(["nexus-api-key", "--apiey=" + ApiKey]).Should().Be("nexus-api-key --apiey=<redacted>");
        LogRedactor.DescribeArguments(["something", ApiKey]).Should().Be("something <redacted>");
        LogRedactor.DescribeArguments(["--token", "abc"]).Should().Be("--token <redacted>");
    }

    [Test]
    public void OrdinaryArgumentsAreKept()
    {
        LogRedactor.DescribeArguments(["main-process", "--loadout", "7"]).Should().Be("main-process --loadout 7");
        LogRedactor.DescribeArguments([]).Should().BeEmpty();
    }

    [Test]
    public void LogLinesAreScrubbed()
    {
        var line = "Got nxm://oauth/callback?state=STATE-456&code=AUTH-CODE-123, apikey: " + ApiKey +
                   " Authorization: Bearer eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxMjM0NTYifQ.c2lnbmF0dXJlc2lnbmF0dXJl and " + ApiKey;
        var redacted = LogRedactor.Redact(line);
        redacted.Should().NotContain("STATE-456").And.NotContain("AUTH-CODE-123").And.NotContain("QmFzZTY0").And.NotContain("eyJ");
    }
}
