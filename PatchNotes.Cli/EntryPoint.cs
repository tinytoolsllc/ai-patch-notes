namespace PatchNotes.Cli;

internal static class EntryPoint
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var settings = CliSettings.FromEnvironment();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            return await Create(settings, http, LoginFlow.OpenBrowser, Console.Out, Console.Error)
                .Build().Parse(args).InvokeAsync();
        }
        catch (CliException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ex.ExitCode;
        }
    }

    internal static Commands Create(
        CliSettings settings, HttpClient http, Action<Uri> openBrowser, TextWriter output, TextWriter error)
    {
        var store = new TokenStore(settings.ConfigDirectory);
        var oauth = new StytchOAuth(http, settings);
        return new Commands(
            new ApiClient(http, settings, store, oauth), new LoginFlow(settings, oauth, openBrowser), oauth, store, output, error);
    }
}
