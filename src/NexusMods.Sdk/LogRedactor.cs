using System.Text.RegularExpressions;

namespace NexusMods.Sdk;

/// <summary>
/// Afterburn: removes personal details and secrets from text that may leave the PC (crash logs, the game-logs
/// bundle, reports users paste into public GitHub issues).
/// </summary>
public static class LogRedactor
{
    // key=…, token=…, code=… and similar in links: nxm download keys, CDN signatures, sign-in codes.
    private static readonly Regex SecretQuery = new(
        @"(?<=[?&#](?:key|apikey|api_key|token|access_token|refresh_token|id_token|code|state|code_verifier|md5|signature|sig|expires|user_id|session|sessionid|auth|password|secret)=)[^&\s""'<>`)]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Headers or fields that hold a secret: "apikey: …", "Authorization: Bearer …", "refresh_token": "…".
    private static readonly Regex SecretField = new(
        @"(?<=\b(?:apikey|api_key|authorization|access_token|refresh_token|id_token|client_secret|password)[""']?\s*[:=]\s*[""']?(?:bearer\s+)?)[A-Za-z0-9\-_=+/.~]{8,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // JSON web tokens (three base64url parts), wherever they appear.
    private static readonly Regex Jwt = new(
        @"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Nexus Mods personal API keys: base64 parts joined with "--".
    private static readonly Regex NexusApiKey = new(
        @"[A-Za-z0-9+/=]{16,}--[A-Za-z0-9+/=]{8,}(?:--[A-Za-z0-9+/=]{8,})*",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Redacts secrets and the user's home folder name.</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            text = SecretQuery.Replace(text, "<redacted>");
            text = SecretField.Replace(text, "<redacted>");
            text = Jwt.Replace(text, "<redacted-token>");
            text = NexusApiKey.Replace(text, "<redacted-key>");
            return RedactUser(text);
        }
        catch
        {
            return text;
        }
    }

    /// <summary>
    /// Afterburn: a command line that is safe to log. Links keep only their scheme, host and path (no query, where
    /// nxm:// links carry download keys, sign-in codes and OAuth state); the value after an option that takes a key,
    /// token or password is replaced; anything that looks like a key or token is replaced; home-folder names are
    /// removed.
    /// </summary>
    public static string DescribeArguments(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0) return string.Empty;
        var parts = new List<string>(args.Count);
        var hideNext = false;
        foreach (var arg in args)
        {
            if (hideNext)
            {
                parts.Add("<redacted>");
                hideNext = false;
                continue;
            }

            if (arg.Contains("://", StringComparison.Ordinal))
            {
                parts.Add(StripLink(arg));
                continue;
            }

            if (arg.StartsWith('-'))
            {
                var option = arg.TrimStart('-');
                var eq = option.IndexOf('=');
                var optionName = eq >= 0 ? option[..eq] : option;
                var secretOption = SecretOptionNames.Any(n => optionName.Contains(n, StringComparison.OrdinalIgnoreCase))
                                   || optionName is "a"; // nexus-api-key -a <key>
                if (secretOption)
                {
                    if (eq >= 0) parts.Add(arg[..(arg.IndexOf('=') + 1)] + "<redacted>");
                    else
                    {
                        parts.Add(arg);
                        hideNext = true;
                    }
                    continue;
                }
            }

            parts.Add(LooksLikeSecret(arg) ? "<redacted>" : Redact(arg));
        }

        return string.Join(" ", parts);
    }

    private static readonly string[] SecretOptionNames = ["key", "apiey", "token", "password", "secret", "code", "state"];

    private static string StripLink(string link)
    {
        var cut = link.IndexOfAny(['?', '#']);
        return RedactUser(cut >= 0 ? link[..cut] + "?<redacted>" : link);
    }

    // A long single word made only of key/token characters, with both letters and digits. Errs on the side of hiding.
    private static bool LooksLikeSecret(string arg) =>
        arg.Length >= 24
        && !arg.StartsWith('/') && !arg.StartsWith('.')
        && arg.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=' or '+' or '.' or '~' or '/')
        && arg.Any(char.IsAsciiDigit) && arg.Any(char.IsAsciiLetter);

    /// <summary>
    /// Replaces the user name only where it is part of a home-folder path, so a short or common user name never
    /// mangles the rest of the text.
    /// </summary>
    public static string RedactUser(string text)
    {
        try
        {
            var user = Environment.UserName;
            if (string.IsNullOrWhiteSpace(user)) return text;
            var escaped = Regex.Escape(user);
            return Regex.Replace(
                text,
                @"(?<=(?:[\\/]Users[\\/]|[\\/]home[\\/]))" + escaped + @"(?=[\\/""'\s]|$)",
                "<user>",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);
        }
        catch
        {
            return text;
        }
    }
}
