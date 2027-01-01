using System.CommandLine;
using System.Text.Json.Nodes;

namespace PatchNotes.Cli;

internal sealed partial class Commands(
    ApiClient api, LoginFlow login, StytchOAuth oauth, TokenStore store, TextWriter output, TextWriter error,
    TextReader? input)
{
    private readonly Option<bool> _json = new("--json") { Description = "Print the API's response as JSON", Recursive = true };
    private readonly Option<bool> _quiet = new("--quiet", "-q") { Description = "Print errors only", Recursive = true };

    public RootCommand Build()
    {
        var root = new RootCommand("Manage PatchNotes from the terminal") { Auth(), Packages(), Sync(), Summaries() };
        root.Add(Releases());
        root.Add(Users());
        root.Add(Templates());
        root.Add(Email());
        root.Add(new Command("digest-emails", "Digest emails that were sent") { DigestEmails() });
        root.Add(new Command("webhook-events", "Stripe and Stytch events that were processed") { WebhookEvents() });
        root.Add(_json);
        root.Add(_quiet);
        return root;
    }

    private Command Auth()
    {
        var signIn = new Command("login", "Sign in with your browser");
        Run(signIn, async (result, ct) =>
        {
            var tokens = await login.RunAsync(ct);
            store.Save(tokens);
            Status(result, tokens);
        });

        var status = new Command("status", "Show who is signed in");
        Run(status, async (result, ct) => Status(result, await api.GetTokensAsync(ct)));

        var signOut = new Command("logout", "Sign out and forget the stored tokens");
        Run(signOut, async (result, ct) =>
        {
            using (await store.LockAsync(ct))
            {
                var tokens = store.Load();
                store.Delete();
                if (tokens is not null && !await oauth.RevokeAsync(tokens, ct))
                    error.WriteLine("Signed out here, but Stytch could not be told to revoke the session.");
            }

            Print(result, new JsonObject { ["signedIn"] = false }, () => output.WriteLine("Signed out."));
        });

        return new Command("auth", "Sign in and out") { signIn, status, signOut };
    }

    private void Status(ParseResult result, StoredTokens tokens) => Print(
        result,
        new JsonObject
        {
            ["signedIn"] = true,
            ["email"] = tokens.Email,
            ["apiUrl"] = tokens.ApiUrl,
            ["accessTokenExpiresAt"] = tokens.ExpiresAt,
        },
        () => output.WriteLine($"Signed in to {tokens.ApiUrl} as {Output.Cell(tokens.Email, 200)}"));

    private Command Packages()
    {
        var search = new Command("search", "Search GitHub for a repository to track");
        var query = new Argument<string>("query");
        search.Add(query);
        Run(search, async (result, ct) => PrintTable(
            result,
            await api.GetAsync("/api/github/search", [("q", result.GetValue(query))], ct),
            [new("Owner", "owner"), new("Repo", "repo"), new("Stars", "starCount"), new("Description", "description")]));

        return new Command("packages", "Tracked packages")
        {
            List("list", "List tracked packages", "/api/packages", [], [
                new("Id", "id"), new("Name", "name"), new("Owner", "githubOwner"), new("Repo", "githubRepo"),
                new("npm", "npmName"), new("Last fetched", "lastFetchedAt")]),
            Show("Show one package", "/api/packages/"),
            search,
            AddPackage(),
            UpdatePackage(),
            DeletePackage(),
        };
    }

    private Command Sync()
    {
        var failing = new Option<bool>("--failing") { Description = "Only packages that are failing or disabled" };
        var status = new Command("status", "Show how syncing is going for each package") { failing };
        Run(status, async (result, ct) =>
        {
            var packages = (await api.GetAsync("/api/admin/packages/health", [], ct)).AsArray();
            if (result.GetValue(failing))
            {
                packages = new JsonArray(packages
                    .Where(p => (bool)p!["isSyncDisabled"]! || (int)p["consecutiveFailures"]! > 0)
                    .Select(p => p!.DeepClone()).ToArray());
            }

            PrintTable(result, packages, [
                new("Id", "id"), new("Name", "name"), new("Failures", "consecutiveFailures"),
                new("Disabled", "isSyncDisabled"), new("Last fetched", "lastFetchedAt"), new("Last error", "lastFailureMessage")]);
        });

        return new Command("sync", "Fetching releases from GitHub") { status, TriggerSync(), ResetSync(), DisableSync() };
    }

    private Command Summaries()
    {
        var outOfWindow = new Option<bool>("--out-of-window")
        {
            Description = "Only entries too old to change any summary",
        };
        var (queue, limit, offset) = Paged("queue", "Show what is waiting for a summary, and why");
        queue.Add(outOfWindow);
        Run(queue, async (result, ct) =>
        {
            var response = await api.GetAsync("/api/admin/summaries/queue", [
                ("outOfWindowOnly", result.GetValue(outOfWindow) ? true : null),
                ("limit", result.GetValue(limit)), ("offset", result.GetValue(offset))], ct);

            PrintTable(result, response, [
                new("Package id", "packageId"), new("Package", "packageName"), new("Reason", "reason"),
                new("Stale", "staleReleaseCount"), new("Queued since", "queuedSince"), new("Out of window", "outOfWindow")],
                () => output.WriteLine(
                    $"{response["totalStaleReleases"]} stale releases in the whole queue; "
                    + $"{response["outOfWindowPackages"]} packages cannot change a summary."));
        });

        return new Command("summaries", "AI summaries")
        {
            List("list", "List summaries", "/api/admin/summaries", [PackageId()], [
                new("Package id", "packageId"), new("Package", "packageName"), new("Major", "majorVersion"),
                new("Prerelease", "isPrerelease"), new("Has summary", "hasSummary"), new("Stale", "staleReleaseCount"),
                new("Updated", "updatedAt")]),
            queue,
            ResetSummaries(),
            RegenerateAllSummaries(),
            DrainSummaries(),
        };
    }

    private Command Releases()
    {
        // Without a package the API answers with a watchlist, which would pass for the full list here.
        var package = new Option<string>("--package-id") { Description = "Package to list releases for", Required = true };
        var days = new Option<int>("--days") { Description = "How far back to look", DefaultValueFactory = _ => 30 };
        var (list, limit, offset) = Paged("list", "List a package's releases");
        list.Add(package);
        list.Add(days);
        Run(list, async (result, ct) => PrintTable(
            result,
            await api.GetAsync("/api/releases", [
                ("packages", result.GetValue(package)), ("days", result.GetValue(days)),
                ("limit", result.GetValue(limit)), ("offset", result.GetValue(offset))], ct),
            [new("Id", "id"), new("Tag", "tag"), new("Title", "title"), new("Published", "publishedAt"), new("Fetched", "fetchedAt")]));

        return new Command("releases", "Releases") { list, ResetReleases() };
    }

    private Command Users()
    {
        var sort = new Option<string>("--sort") { Description = "Newest first by this date" };
        sort.AcceptOnlyFromAmong("createdAt", "lastLoginAt");

        return new Command("users", "User accounts")
        {
            List("list", "List users", "/api/admin/users", [
                ("search", new Option<string>("--search") { Description = "Part of a name or email" }),
                ("pro", new Option<bool?>("--pro") { Description = "Only users with an active subscription" }),
                ("sort", sort)], [
                new("Id", "id"), new("Email", "email"), new("Name", "name"), new("Subscription", "subscriptionStatus"),
                new("Watching", "watchlistCount"), new("Last login", "lastLoginAt"), new("Created", "createdAt")]),
            Show("Show one user, with subscription and watchlist", "/api/admin/users/"),
        };
    }

    private Command DigestEmails()
    {
        var status = new Option<string>("--status") { Description = "Only emails with this status" };
        status.AcceptOnlyFromAmong("pending", "sent", "failed");

        return List("list", "List digest emails", "/api/admin/digest-emails", [
            ("userId", new Option<string>("--user-id") { Description = "Only emails to this user" }),
            ("status", status),
            ("since", Since())], [
            new("Sent", "sentAt"), new("To", "recipientEmail"), new("Status", "status"), new("Subject", "subject"),
            new("Error", "errorMessage")]);
    }

    private Command WebhookEvents() => List(
        "list", "List processed webhook events", "/api/admin/webhook-events", [("since", Since())],
        [new("Processed", "processedAt"), new("Type", "eventType"), new("Event id", "eventId")]);

    private static (string, Option) PackageId() =>
        ("packageId", new Option<string>("--package-id") { Description = "Only this package" });

    private static Option Since()
    {
        var since = new Option<string>("--since") { Description = "Only since this date, such as 2027-01-31" };
        since.Validators.Add(result =>
        {
            if (!DateTimeOffset.TryParse(result.GetValueOrDefault<string>(), out _))
                result.AddError("--since must be a date, such as 2027-01-31.");
        });
        return since;
    }

    private Command List(
        string name, string description, string path, (string Parameter, Option Option)[] filters, Column[] columns)
    {
        var (command, limit, offset) = Paged(name, description);
        foreach (var (_, option) in filters) command.Add(option);

        Run(command, async (result, ct) => PrintTable(
            result,
            await api.GetAsync(path, [
                .. filters.Select(f => (f.Parameter, result.GetResult(f.Option)?.GetValueOrDefault<object?>())),
                ("limit", result.GetValue(limit)), ("offset", result.GetValue(offset))], ct),
            columns));
        return command;
    }

    private static (Command, Option<int>, Option<int>) Paged(string name, string description)
    {
        var limit = new Option<int>("--limit") { Description = "Rows to return", DefaultValueFactory = _ => 50 };
        var offset = new Option<int>("--offset") { Description = "Rows to skip" };
        return (new Command(name, description) { limit, offset }, limit, offset);
    }

    private Command Show(string description, string path)
    {
        var id = new Argument<string>("id");
        var command = new Command("show", description) { id };
        Run(command, async (result, ct) =>
        {
            var item = await api.GetAsync(path + Uri.EscapeDataString(result.GetValue(id)!), [], ct);
            Print(result, item, () => Output.Details(output, item.AsObject()));
        });
        return command;
    }

    private void PrintTable(ParseResult result, JsonNode response, Column[] columns, Action? footer = null) =>
        Print(result, response, () =>
        {
            var items = response as JsonArray ?? response["items"]!.AsArray();
            Output.Table(output, items, columns);
            if (response is JsonObject && (int)response["total"]! > items.Count)
                output.WriteLine($"{items.Count} of {response["total"]}. Use --limit and --offset for more.");
            footer?.Invoke();
        });

    private void Print(ParseResult result, JsonNode json, Action text)
    {
        if (result.GetValue(_quiet)) return;
        if (result.GetValue(_json)) Output.Json(output, json);
        else text();
    }

    private void Run(Command command, Func<ParseResult, CancellationToken, Task> action) =>
        command.SetAction(async (result, ct) =>
        {
            try
            {
                await action(result, ct);
                return 0;
            }
            catch (CliException ex)
            {
                return Fail(result, ex.Message, ex.ExitCode);
            }
            catch (HttpRequestException ex)
            {
                return Fail(result, $"Could not connect: {ex.Message}", ExitCodes.Error);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return Fail(result, "The request timed out.", ExitCodes.Error);
            }
        });

    private int Fail(ParseResult result, string message, int exitCode)
    {
        if (result.GetValue(_json)) Output.Json(error, new JsonObject { ["error"] = message, ["exitCode"] = exitCode });
        else error.WriteLine(message);
        return exitCode;
    }
}
