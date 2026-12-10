namespace NexusMods.Abstractions.Loadouts.Exceptions;

/// <summary>
/// Afterburn: a game tool Afterburn runs (for example REDmod's deploy step during Apply) finished with an error.
/// Carries what the tool itself printed, so the user sees the tool's reason instead of a bare crash report.
/// </summary>
public class ToolFailedException : Exception, NexusMods.Sdk.IUserFacingException
{
    /// <summary>Name shown to the user, e.g. "REDmod".</summary>
    public string ToolName { get; }

    /// <summary>The tool's exit code, if it ran.</summary>
    public int? ExitCode { get; }

    /// <summary>The last lines the tool printed (errors first), already trimmed to a readable length.</summary>
    public string Output { get; }

    /// <summary>What the user can try, in plain words.</summary>
    public string Advice { get; }

    /// <summary>Folder where the tool's full output was saved, if any.</summary>
    public string? LogFolder { get; }

    public ToolFailedException(string toolName, int? exitCode, string output, string advice, string? logFolder, Exception? innerException = null)
        : base(BuildMessage(toolName, exitCode, output), innerException)
    {
        ToolName = toolName;
        ExitCode = exitCode;
        Output = output;
        Advice = advice;
        LogFolder = logFolder;
    }

    private static string BuildMessage(string toolName, int? exitCode, string output)
    {
        var code = exitCode is { } c ? $" (exit code {c})" : string.Empty;
        return string.IsNullOrWhiteSpace(output)
            ? $"{toolName} failed{code} without saying why."
            : $"{toolName} failed{code}:\n{output}";
    }
}
