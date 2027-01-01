using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PatchNotes.Cli;
using PatchNotes.Data;
using Package = PatchNotes.Data.Package;

namespace PatchNotes.Tests;

/// <summary>The commands that change something.</summary>
public partial class CliTests
{
    [Theory]
    [InlineData("prettier/prettier")]
    [InlineData("https://github.com/prettier/prettier/")]
    public async Task AddPackage_ThenUpdate(string repository)
    {
        await RunAsync("auth", "login");

        var added = await RunAsync("packages", "add", repository, "--npm-name", "prettier", "--json");
        added.ExitCode.Should().Be(0, added.Error);
        var id = JsonDocument.Parse(added.Output).RootElement.GetProperty("id").GetString()!;

        var updated = await RunAsync("packages", "update", id, "--name", "Prettier", "--tag-prefix", "v");
        updated.ExitCode.Should().Be(0, updated.Error);

        var package = await QueryAsync(db => db.Packages.SingleAsync(p => p.Id == id));
        package.Should().BeEquivalentTo(new
        {
            GithubOwner = "prettier", GithubRepo = "prettier", NpmName = "prettier", Name = "Prettier", TagPrefix = "v",
        });

        // An empty prefix clears it; everything not mentioned stays
        (await RunAsync("packages", "update", id, "--tag-prefix", "")).ExitCode.Should().Be(0);
        package = await QueryAsync(db => db.Packages.SingleAsync(p => p.Id == id));
        package.TagPrefix.Should().BeNull();
        package.Name.Should().Be("Prettier");
    }

    [Fact]
    public async Task AddPackage_Twice_ShowsTheApisReason()
    {
        await RunAsync("auth", "login");
        await RunAsync("packages", "add", "a/b");

        var result = await RunAsync("packages", "add", "a/b");

        result.ExitCode.Should().Be(ExitCodes.Error);
        result.Error.Should().Contain("already tracked");
    }

    [Theory]
    [InlineData("packages delete {0}", "a/b")]
    [InlineData("summaries reset {0}", "a/b")]
    [InlineData("releases reset {0}", "a/b")]
    [InlineData("summaries regenerate-all", "1 summaries")]
    [InlineData("summaries drain --all", "whole summary queue")]
    [InlineData("summaries drain --package-id {0}", "a/b")]
    public async Task DestructiveCommands_ChangeNothingWithoutAYes(string command, string named)
    {
        var id = await SeedPackageAsync();
        await RunAsync("auth", "login");
        var args = string.Format(command, id).Split(' ');

        foreach (var answer in new[] { "n\n", "\n", "" })
        {
            var declined = await AnswerAsync(answer, args);
            declined.ExitCode.Should().Be(ExitCodes.Error);
            declined.Error.Should().Contain(named).And.Contain("Nothing was changed");
        }

        var script = await RunAsync(args);
        script.ExitCode.Should().Be(ExitCodes.Error);
        script.Error.Should().Contain("--yes");

        (await CountsAsync()).Should().Be((1, 2, 1, 2));
    }

    [Theory]
    [InlineData("packages delete {0}", 0, 0, 0, 0)]
    [InlineData("summaries reset {0}", 1, 2, 0, 2)]
    [InlineData("releases reset {0}", 1, 0, 0, 0)]
    [InlineData("summaries regenerate-all", 1, 2, 0, 2)]
    [InlineData("summaries drain --all", 1, 2, 1, 0)]
    [InlineData("summaries drain --package-id {0}", 1, 2, 1, 0)]
    public async Task DestructiveCommands_WorkAfterAYes(
        string command, int packages, int releases, int summaries, int stale)
    {
        await RunAsync("auth", "login");

        var id = await SeedPackageAsync();
        var answered = await AnswerAsync("y\n", string.Format(command, id).Split(' '));
        answered.ExitCode.Should().Be(0, answered.Error);
        (await CountsAsync()).Should().Be((packages, releases, summaries, stale));

        await QueryAsync(db => db.Packages.ExecuteDeleteAsync());
        id = await SeedPackageAsync();
        var scripted = await RunAsync([.. string.Format(command, id).Split(' '), "--yes", "--json"]);
        scripted.ExitCode.Should().Be(0, scripted.Error);
        JsonDocument.Parse(scripted.Output);
        (await CountsAsync()).Should().Be((packages, releases, summaries, stale));
    }

    [Fact]
    public async Task DrainOutOfWindow_KeepsWhatStillMatters_AndDoesNotAsk()
    {
        await SeedPackageAsync();
        await RunAsync("auth", "login");

        var result = await RunAsync("summaries", "drain", "--out-of-window");

        result.ExitCode.Should().Be(0, result.Error);
        (await CountsAsync()).Should().Be((1, 2, 1, 1));
    }

    [Theory]
    [InlineData("summaries drain")]
    [InlineData("summaries drain --all --out-of-window")]
    [InlineData("packages update aaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("templates update aaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("email templates update aaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("packages add not-a-repository")]
    public async Task IncompleteCommands_AreRefused(string command)
    {
        await RunAsync("auth", "login");

        (await RunAsync(command.Split(' '))).ExitCode.Should().Be(ExitCodes.Error);
    }

    [Fact]
    public async Task UnknownPackage_IsNotFound_BeforeAsking()
    {
        await RunAsync("auth", "login");

        var result = await AnswerAsync("y\n", "packages", "delete", "aaaaaaaaaaaaaaaaaaaaa");

        result.ExitCode.Should().Be(ExitCodes.NotFound);
        result.Error.Should().NotContain("[y/N]");
    }

    [Fact]
    public async Task Sync_DisableAndReset()
    {
        var id = await SeedPackageAsync();
        await RunAsync("auth", "login");

        (await RunAsync("sync", "disable", id)).ExitCode.Should().Be(0);
        (await QueryAsync(db => db.Packages.SingleAsync())).IsSyncDisabled.Should().BeTrue();

        (await RunAsync("sync", "reset", id)).ExitCode.Should().Be(0);
        (await QueryAsync(db => db.Packages.SingleAsync())).IsSyncDisabled.Should().BeFalse();

        // The test API has no sync job to call, and says so
        (await RunAsync("sync", "trigger", id)).Error.Should().Contain("Sync function URL not configured");
    }

    [Fact]
    public async Task Templates_FullCycle()
    {
        var packageId = await SeedPackageAsync();
        await RunAsync("auth", "login");

        var created = await RunAsync("templates", "create", "Web", "--description", "For the web", "--sort-order", "3", "--json");
        created.ExitCode.Should().Be(0, created.Error);
        var id = JsonDocument.Parse(created.Output).RootElement.GetProperty("id").GetString()!;

        (await RunAsync("templates", "update", id, "--name", "Frontend")).ExitCode.Should().Be(0);
        (await AnswerAsync("n\n", "templates", "set-packages", id, "--packages", packageId)).ExitCode.Should().Be(ExitCodes.Error);
        (await QueryAsync(db => db.WatchlistTemplatePackages.CountAsync())).Should().Be(0);
        (await RunAsync("templates", "set-packages", id, "--packages", packageId, "--yes")).ExitCode.Should().Be(0);

        var list = await RunAsync("templates", "list");
        list.Output.Should().Contain("Frontend").And.Contain("For the web").And.Contain("a/b").And.NotContain("Start from scratch");

        (await AnswerAsync("n\n", "templates", "delete", id)).ExitCode.Should().Be(ExitCodes.Error);
        (await QueryAsync(db => db.WatchlistTemplates.CountAsync())).Should().Be(1);
        (await AnswerAsync("y\n", "templates", "delete", id)).ExitCode.Should().Be(0);
        (await QueryAsync(db => db.WatchlistTemplates.CountAsync())).Should().Be(0);
    }

    [Fact]
    public async Task EmailTemplate_CanBeSavedEditedAndPutBack()
    {
        const string source = "<p>Héllo — “friend”</p>\n";
        var template = new EmailTemplate { Name = "welcome", Subject = "Hi", JsxSource = source };
        await SeedAsync(db => db.EmailTemplates.Add(template));
        await RunAsync("auth", "login");
        var file = Path.Combine(_directory, "welcome.tsx");

        var saved = await RunAsync("email", "templates", "show", template.Id, "--save", file);
        saved.ExitCode.Should().Be(0, saved.Error);
        (await File.ReadAllTextAsync(file)).Should().Be(source);

        // Never over a file that is already there
        (await RunAsync("email", "templates", "show", template.Id, "--save", file)).ExitCode.Should().Be(ExitCodes.Error);

        await File.WriteAllTextAsync(file, source + "<p>é</p>");
        var declined = await AnswerAsync("n\n", "email", "templates", "update", template.Id, "--file", file);
        declined.Error.Should().Contain("welcome template's source");
        (await QueryAsync(db => db.EmailTemplates.SingleAsync())).JsxSource.Should().Be(source);

        var updated = await RunAsync("email", "templates", "update", template.Id, "--file", file, "--yes");
        updated.ExitCode.Should().Be(0, updated.Error);
        var stored = await QueryAsync(db => db.EmailTemplates.SingleAsync());
        stored.JsxSource.Should().Be(source + "<p>é</p>");
        stored.Subject.Should().Be("Hi");

        (await RunAsync("email", "templates", "list")).Output.Should().Contain("welcome");
        (await RunAsync("email", "send-test", template.Id, "--to", "me@example.com"))
            .Error.Should().Contain("Email function URL not configured");
    }

    [Fact]
    public async Task LostConnectionDuringAChange_WarnsItMayHaveWorked()
    {
        var id = await SeedPackageAsync();
        await RunAsync("auth", "login");
        _router.FailApi = true;

        (await RunAsync("sync", "disable", id)).Error.Should().Contain("may still have been made");
        (await RunAsync("sync", "status")).Error.Should().Contain("Could not connect");
    }

    private Task<Result> AnswerAsync(string answer, params string[] args) => RunAsync(Settings(), Approve, answer, args);

    /// <summary>A package with one summary and two queued releases, one of them too old to matter.</summary>
    private async Task<string> SeedPackageAsync()
    {
        var package = new Package { Name = "b", Url = "u", GithubOwner = "a", GithubRepo = "b" };
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(db =>
        {
            db.Packages.Add(package);
            db.Releases.Add(new Release
                { PackageId = package.Id, Tag = "v1.1.0", MajorVersion = 1, PublishedAt = now, FetchedAt = now, SummaryStale = true });
            db.Releases.Add(new Release
            {
                PackageId = package.Id, Tag = "v1.0.0", MajorVersion = 1, PublishedAt = now.AddYears(-2), FetchedAt = now,
                SummaryStale = true,
            });
            db.ReleaseSummaries.Add(new ReleaseSummary { PackageId = package.Id, MajorVersion = 1, Summary = "text" });
        });
        return package.Id;
    }

    private Task<(int Packages, int Releases, int Summaries, int Stale)> CountsAsync() => QueryAsync(async db => (
        await db.Packages.CountAsync(), await db.Releases.CountAsync(), await db.ReleaseSummaries.CountAsync(),
        await db.Releases.CountAsync(r => r.SummaryStale)));

    private async Task<T> QueryAsync<T>(Func<PatchNotesDbContext, Task<T>> query)
    {
        using var scope = _fixture.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<PatchNotesDbContext>());
    }
}
