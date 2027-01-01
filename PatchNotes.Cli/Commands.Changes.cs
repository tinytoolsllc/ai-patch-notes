using System.CommandLine;
using System.Net;
using System.Text.Json.Nodes;

namespace PatchNotes.Cli;

/// <summary>The commands that change something. Those that cannot be undone ask first.</summary>
internal sealed partial class Commands
{
    private Command AddPackage()
    {
        var repository = new Argument<string>("repository") { Description = "owner/repo, or its GitHub address" };
        var name = new Option<string>("--name") { Description = "Display name (default: the repository's name)" };
        var npmName = new Option<string>("--npm-name") { Description = "Name on npm" };
        var tagPrefix = TagPrefix();
        var command = new Command("add", "Track a GitHub repository") { repository, name, npmName, tagPrefix };
        Run(command, async (result, ct) =>
        {
            var (owner, repo) = ParseRepository(result.GetValue(repository)!);
            var package = await api.SendAsync(HttpMethod.Post, "/api/packages", [], Body(
                ("owner", owner), ("repo", repo), ("name", result.GetValue(name)),
                ("npmName", result.GetValue(npmName)), ("tagPrefix", result.GetValue(tagPrefix))), ct);
            Done(result, package, $"Added {owner}/{repo} with id {package!["id"]}. The next scheduled sync fetches its "
                + $"releases; to do it now, run: patchnotes sync trigger {package["id"]}");
        });
        return command;
    }

    private Command UpdatePackage()
    {
        var id = Id();
        var name = new Option<string>("--name") { Description = "Display name" };
        var npmName = new Option<string>("--npm-name") { Description = "Name on npm" };
        var tagPrefix = TagPrefix();
        var command = new Command("update", "Change a package's details") { id, name, npmName, tagPrefix };
        RequireAny(command, name, npmName, tagPrefix);
        Run(command, async (result, ct) =>
        {
            var package = await api.SendAsync(HttpMethod.Patch, $"/api/packages/{Path(result, id)}", [], Body(
                ("name", result.GetValue(name)), ("npmName", result.GetValue(npmName)),
                ("tagPrefix", result.GetValue(tagPrefix))), ct);
            Done(result, package, $"Updated {Output.Cell(package!["name"])}.");
        });
        return command;
    }

    private Command DeletePackage() => PackageAction(
        "delete", "Stop tracking a package and delete its data", HttpMethod.Delete, "/api/packages/{0}",
        "Deleted {0}.",
        "Delete {0}? This also deletes its releases and summaries, and removes it from users' watchlists and templates.");

    private Command TriggerSync() => PackageAction(
        "trigger", "Fetch a package's releases now", HttpMethod.Post, "/api/admin/packages/{0}/trigger-sync",
        "Sync requested. To see when it has run, use: patchnotes sync status");

    private Command ResetSync() => PackageAction(
        "reset", "Clear a package's failures and switch its sync back on", HttpMethod.Post,
        "/api/admin/packages/{0}/reset-sync", "Failures cleared and sync switched on.");

    private Command DisableSync() => PackageAction(
        "disable", "Stop syncing a package", HttpMethod.Post, "/api/admin/packages/{0}/disable-sync",
        "Sync switched off. To switch it back on, run: patchnotes sync reset <id>");

    private Command ResetSummaries() => PackageAction(
        "reset", "Delete a package's summaries and write them again", HttpMethod.Post,
        "/api/admin/packages/{0}/reset-summaries", "Summaries of {0} deleted and queued to be written again.",
        "Delete every summary of {0}? None are shown until they have been written again.");

    private Command ResetReleases() => PackageAction(
        "reset", "Delete a package's releases and summaries and fetch them again", HttpMethod.Post,
        "/api/admin/packages/{0}/reset-releases", "Releases and summaries of {0} deleted. The next sync fetches the releases again.",
        "Delete every release and summary of {0}? None are shown until the next sync has fetched them again.");

    private Command RegenerateAllSummaries()
    {
        var yes = Yes();
        var command = new Command("regenerate-all", "Delete every summary of every package and write them again") { yes };
        Run(command, async (result, ct) =>
        {
            const string path = "/api/admin/summaries/regenerate-all";
            await ConfirmAsync(result, yes, async () =>
            {
                // Without confirm=true the API changes nothing and reports what it would do.
                var plan = await api.SendAsync(HttpMethod.Post, path, [], null, ct, alsoAccept: HttpStatusCode.BadRequest);
                return $"Delete all {plan!["summariesDeleted"]} summaries and queue {plan["totalReleases"]} releases? No summary "
                    + "is shown anywhere until it has been written again, and the AI provider charges for writing them.";
            });
            var response = await api.SendAsync(HttpMethod.Post, path, [("confirm", true)], null, ct);
            Done(result, response, $"Deleted {response!["summariesDeleted"]} summaries. "
                + $"{response["totalReleases"]} releases are queued.");
        });
        return command;
    }

    private Command DrainSummaries()
    {
        var outOfWindow = new Option<bool>("--out-of-window") { Description = "Entries too old to change any summary" };
        var package = new Option<string>("--package-id") { Description = "Every entry of this package" };
        var all = new Option<bool>("--all") { Description = "The whole queue" };
        var yes = Yes();
        var command = new Command("drain", "Clear entries from the summary queue") { outOfWindow, package, all, yes };
        command.Validators.Add(result =>
        {
            if (new Option[] { outOfWindow, package, all }.Count(o => result.GetResult(o) is { Implicit: false }) != 1)
                result.AddError("Choose one of --out-of-window, --package-id or --all.");
        });
        Run(command, async (result, ct) =>
        {
            var id = result.GetValue(package);
            var scope = result.GetValue(all) ? "all" : id is not null ? "package" : "out-of-window";

            // Out-of-window entries cannot change a summary, so clearing them loses nothing.
            if (scope != "out-of-window")
            {
                await ConfirmAsync(result, yes, async () =>
                    $"Clear {(id is null ? "the whole summary queue" : $"the summary queue of {await DescribePackageAsync(id, ct)}")}? "
                    + "Releases waiting there won't be included in a summary unless they are queued again.");
            }

            var response = await api.SendAsync(
                HttpMethod.Delete, "/api/admin/summaries/queue", [("scope", scope), ("packageId", id)], null, ct);
            Done(result, response, $"Cleared {response!["releasesCleared"]} releases and "
                + $"{response["emptySummariesDeleted"]} empty summaries from the queue.");
        });
        return command;
    }

    private Command Templates()
    {
        const string path = "/api/watchlist/templates";

        var list = new Command("list", "List templates");
        Run(list, async (result, ct) =>
        {
            var templates = (await api.GetAsync(path, [], ct)).AsArray();
            Print(result, templates, () => Output.Table(
                output,
                // "Empty" is built into the API and cannot be changed.
                templates.Where(t => (string?)t!["id"] != "empty"),
                [new("Id", "id"), new("Name", "name"), new("Order", "sortOrder"), new("Packages", "packages"), new("Description", "description")]));
        });

        var newName = new Argument<string>("name");
        var (description, sortOrder) = TemplateOptions();
        var create = new Command("create", "Create a template") { newName, description, sortOrder };
        Run(create, async (result, ct) =>
        {
            var template = await api.SendAsync(HttpMethod.Post, path, [], Body(
                ("name", result.GetValue(newName)), ("description", result.GetValue(description)),
                ("sortOrder", result.GetValue(sortOrder))), ct);
            Done(result, template, $"Created {Output.Cell(template!["name"])} with id {template["id"]}.");
        });

        var updateId = Id();
        var name = new Option<string>("--name") { Description = "Name" };
        var (updateDescription, updateSortOrder) = TemplateOptions();
        var update = new Command("update", "Change a template's details") { updateId, name, updateDescription, updateSortOrder };
        RequireAny(update, name, updateDescription, updateSortOrder);
        Run(update, async (result, ct) =>
        {
            var template = await api.SendAsync(HttpMethod.Patch, $"{path}/{Path(result, updateId)}", [], Body(
                ("name", result.GetValue(name)), ("description", result.GetValue(updateDescription)),
                ("sortOrder", result.GetValue(updateSortOrder))), ct);
            Done(result, template, $"Updated {Output.Cell(template!["name"])}.");
        });

        var deleteId = Id();
        var deleteYes = Yes();
        var delete = new Command("delete", "Delete a template") { deleteId, deleteYes };
        Run(delete, async (result, ct) =>
        {
            await ConfirmAsync(result, deleteYes, () => Task.FromResult(
                $"Delete template {result.GetValue(deleteId)}? Users who already chose it keep their watchlist."));
            Done(result, await api.SendAsync(HttpMethod.Delete, $"{path}/{Path(result, deleteId)}", [], null, ct), "Template deleted.");
        });

        var packagesId = Id();
        var packages = new Option<string>("--packages") { Description = "Package ids, separated by commas", Required = true };
        var packagesYes = Yes();
        var setPackages = new Command("set-packages", "Replace the packages in a template") { packagesId, packages, packagesYes };
        Run(setPackages, async (result, ct) =>
        {
            var ids = result.GetValue(packages)!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            await ConfirmAsync(result, packagesYes, () => Task.FromResult(
                $"Replace every package in template {result.GetValue(packagesId)} with the {ids.Length} given?"));
            var response = await api.SendAsync(HttpMethod.Put, $"{path}/{Path(result, packagesId)}/packages", [],
                new JsonObject { ["packageIds"] = new JsonArray([.. ids.Select(i => (JsonNode)i)]) }, ct);
            Done(result, response, $"The template now has {response!["packageCount"]} packages.");
        });

        return new Command("templates", "Watchlist templates offered to new users") { list, create, update, delete, setPackages };
    }

    private Command Email()
    {
        const string path = "/api/admin/email-templates";

        var list = new Command("list", "List email templates");
        Run(list, async (result, ct) => PrintTable(result, await api.GetAsync(path, [], ct),
            [new("Id", "id"), new("Name", "name"), new("Subject", "subject"), new("Updated", "updatedAt")]));

        var showId = Id();
        var save = new Option<FileInfo>("--save") { Description = "Write the template's source to this new file" };
        var show = new Command("show", "Show an email template") { showId, save };
        Run(show, async (result, ct) =>
        {
            var template = (await api.GetAsync($"{path}/{Path(result, showId)}", [], ct)).AsObject();
            var source = (string)template["jsxSource"]!;
            if (result.GetValue(save) is { } file)
            {
                await UseFileAsync(file, async () =>
                {
                    await using var stream = new FileStream(file.FullName, FileMode.CreateNew, FileAccess.Write);
                    await using var writer = new StreamWriter(stream);
                    await writer.WriteAsync(source);
                });
            }

            Print(result, template, () =>
            {
                var details = template.DeepClone().AsObject();
                details["jsxSource"] = $"{source.Length} characters{(result.GetValue(save) is null ? " (use --save to read it)" : "")}";
                Output.Details(output, details);
            });
        });

        var updateId = Id();
        var subject = new Option<string>("--subject") { Description = "Subject line" };
        var source = new Option<FileInfo>("--file") { Description = "File with the new source" };
        var yes = Yes();
        var update = new Command("update", "Change an email template") { updateId, subject, source, yes };
        RequireAny(update, subject, source);
        Run(update, async (result, ct) =>
        {
            string? text = null;
            if (result.GetValue(source) is { } file)
            {
                await UseFileAsync(file, async () => text = await File.ReadAllTextAsync(file.FullName, ct));
                if (string.IsNullOrWhiteSpace(text)) throw new CliException($"{file.Name} is empty.");
            }

            await ConfirmAsync(result, yes, async () =>
            {
                var current = await api.GetAsync($"{path}/{Path(result, updateId)}", [], ct);
                return $"Replace the {Output.Cell(current["name"])} template's {(text is null ? "subject" : subjectAndSource(result))}? "
                    + "The next emails use it, and the old version is not kept.";
            });
            var template = await api.SendAsync(HttpMethod.Put, $"{path}/{Path(result, updateId)}", [],
                Body(("subject", result.GetValue(subject)), ("jsxSource", text)), ct);
            Done(result, template, $"Updated {Output.Cell(template!["name"])}.");
        });
        string subjectAndSource(ParseResult result) => result.GetValue(subject) is null ? "source" : "subject and source";

        var testId = Id();
        var to = new Option<string>("--to") { Description = "Address to send it to", Required = true };
        var sendTest = new Command("send-test", "Send a template to yourself") { testId, to };
        Run(sendTest, async (result, ct) => Done(
            result,
            await api.SendAsync(HttpMethod.Post, $"{path}/{Path(result, testId)}/test", [],
                Body(("recipientEmail", result.GetValue(to))), ct),
            $"Sent to {result.GetValue(to)}."));

        return new Command("email", "Emails to users")
        {
            new Command("templates", "Email templates") { list, show, update },
            sendTest,
        };
    }

    /// <param name="done">Message when it worked; {0} is the package.</param>
    /// <param name="question">Asked first if the action cannot be undone; {0} is the package.</param>
    private Command PackageAction(
        string name, string description, HttpMethod method, string path, string done, string? question = null)
    {
        var id = new Argument<string>("package-id");
        var yes = Yes();
        var command = new Command(name, description) { id };
        if (question is not null) command.Add(yes);

        Run(command, async (result, ct) =>
        {
            var package = result.GetValue(id)!;
            if (question is not null)
            {
                await ConfirmAsync(result, yes, async () =>
                {
                    package = await DescribePackageAsync(package, ct);
                    return string.Format(question, package);
                });
            }

            var response = await api.SendAsync(method, string.Format(path, Path(result, id)), [], null, ct);
            Done(result, response, string.Format(done, package));
        });
        return command;
    }

    /// <summary>Names the package in the question, so a wrong id is noticed.</summary>
    private async Task<string> DescribePackageAsync(string id, CancellationToken cancellationToken)
    {
        var package = await api.GetAsync($"/api/packages/{Uri.EscapeDataString(id)}", [], cancellationToken);
        return Output.Cell($"{package["githubOwner"]}/{package["githubRepo"]}", 200);
    }

    private async Task ConfirmAsync(ParseResult result, Option<bool> yes, Func<Task<string>> question)
    {
        if (result.GetValue(yes)) return;
        if (input is null) throw new CliException("This needs confirmation. Add --yes to run it from a script.");

        error.Write($"{await question()} [y/N] ");
        if (input.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            throw new CliException("Cancelled. Nothing was changed.");
    }

    private void Done(ParseResult result, JsonNode? response, string message) =>
        Print(result, response ?? new JsonObject { ["ok"] = true }, () => output.WriteLine(message));

    private static async Task UseFileAsync(FileInfo file, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"Could not use {file.Name}: {ex.Message}");
        }
    }

    /// <summary>Leaves out what was not given, which the API reads as "leave it alone".</summary>
    private static JsonObject Body(params (string Name, object? Value)[] fields) => new(
        fields.Where(f => f.Value is not null).Select(f => KeyValuePair.Create(f.Name, (JsonNode?)JsonValue.Create(f.Value))));

    private static void RequireAny(Command command, params Option[] options) => command.Validators.Add(result =>
    {
        if (options.All(o => result.GetResult(o) is null or { Implicit: true }))
            result.AddError($"Give at least one of {string.Join(", ", options.Select(o => o.Name))}.");
    });

    private static (string Owner, string Repo) ParseRepository(string value)
    {
        const string gitHub = "https://github.com/";
        var path = value.StartsWith(gitHub, StringComparison.OrdinalIgnoreCase) ? value[gitHub.Length..] : value;
        return path.TrimEnd('/').Split('/') is [{ Length: > 0 } owner, { Length: > 0 } repo]
            ? (owner, repo)
            : throw new CliException("The repository must look like owner/repo.");
    }

    private static string Path(ParseResult result, Argument<string> id) => Uri.EscapeDataString(result.GetValue(id)!);

    private static Argument<string> Id() => new("id");

    private static Option<bool> Yes() => new("--yes", "-y") { Description = "Don't ask for confirmation" };

    private static Option<string> TagPrefix() => new("--tag-prefix")
    {
        Description = "Only tags starting with this, for repositories with several products (\"\" for none)",
    };

    private static (Option<string>, Option<int?>) TemplateOptions() => (
        new("--description") { Description = "Description" },
        new("--sort-order") { Description = "Position in the list, lowest first" });
}
