namespace PatchNotes.Cli;

/// <summary>Where the CLI connects. Nothing here is secret: a public client ID identifies, it does not authorize.</summary>
internal sealed record CliSettings(Uri ApiUrl, Uri AuthorizeUrl, Uri StytchUrl, string ClientId, string ConfigDirectory)
{
    public static CliSettings FromEnvironment() => new(
        ReadUrl("PATCHNOTES_API_URL", "https://api.myreleasenotes.ai"),
        ReadUrl("PATCHNOTES_AUTHORIZE_URL", "https://www.myreleasenotes.ai/oauth/authorize"),
        ReadUrl("PATCHNOTES_STYTCH_URL", "https://blend-ozraraptor-1072.customers.stytch.com"),
        // Set the default once the CLI is registered as a public app in the Stytch dashboard.
        Environment.GetEnvironmentVariable("PATCHNOTES_CLIENT_ID") ?? "",
        Environment.GetEnvironmentVariable("PATCHNOTES_CONFIG_DIR") ?? DefaultConfigDirectory());

    private static Uri ReadUrl(string variable, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable) ?? fallback;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new CliException($"{variable} must be an https URL (http is allowed for localhost only).");
        }

        return uri;
    }

    private static string DefaultConfigDirectory() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "patchnotes")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "patchnotes");
}
