namespace PatchNotes.Cli;

internal static class ExitCodes
{
    public const int Error = 1;
    public const int NotSignedIn = 3;
    public const int Forbidden = 4;
    public const int NotFound = 5;
}

/// <summary>A failure with a message meant for the user.</summary>
internal sealed class CliException(string message, int exitCode = ExitCodes.Error) : Exception(message)
{
    public int ExitCode { get; } = exitCode;

    public static CliException NotSignedIn(string reason = "You are not signed in.") =>
        new($"{reason} Run: patchnotes auth login", ExitCodes.NotSignedIn);
}
