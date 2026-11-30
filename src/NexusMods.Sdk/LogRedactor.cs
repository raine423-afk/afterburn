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

    /// <summary>Redacts secrets and the user's home folder name.</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            text = SecretQuery.Replace(text, "<redacted>");
            text = SecretField.Replace(text, "<redacted>");
            text = Jwt.Replace(text, "<redacted-token>");
            return RedactUser(text);
        }
        catch
        {
            return text;
        }
    }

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
