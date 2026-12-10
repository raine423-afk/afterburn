namespace NexusMods.Sdk;

/// <summary>
/// Afterburn: marks an error that the app explains to the user in its own message (for example "the game is
/// running" or "REDmod failed"). Such errors are logged as warnings, so they don't also open the
/// "Unhandled Exception" crash window.
/// </summary>
public interface IUserFacingException
{
    /// <summary>True if <paramref name="exception"/> or anything it wraps is a user-facing error.</summary>
    public static bool IsIn(Exception? exception)
    {
        var depth = 0;
        for (var e = exception; e is not null && depth < 16; e = e.InnerException, depth++)
        {
            if (e is IUserFacingException) return true;
            if (e is AggregateException agg && agg.Flatten().InnerExceptions.Any(x => x is IUserFacingException || IsIn(x.InnerException)))
                return true;
        }

        return false;
    }
}
