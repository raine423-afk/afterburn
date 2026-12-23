using NLog;
using NLog.LayoutRenderers;
using NLog.LayoutRenderers.Wrappers;

namespace NexusMods.App;

/// <summary>
/// Afterburn: <c>${redact:inner=...}</c> runs every log line through <see cref="NexusMods.Sdk.LogRedactor"/> before it
/// is written, so sign-in codes, OAuth state, download keys, tokens and API keys never reach a log file, whatever
/// code logged them.
/// </summary>
[LayoutRenderer("redact")]
public sealed class RedactLayoutRenderer : WrapperLayoutRendererBase
{
    /// <inheritdoc />
    protected override string Transform(string text) => NexusMods.Sdk.LogRedactor.Redact(text);

    /// <summary>Registers the renderer with NLog. Call before building the logging configuration.</summary>
    public static void Register() =>
        NLog.LogManager.Setup().SetupExtensions(extensions => extensions.RegisterLayoutRenderer<RedactLayoutRenderer>("redact"));
}
