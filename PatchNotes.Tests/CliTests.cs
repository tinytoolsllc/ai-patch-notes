using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using PatchNotes.Api.Stytch;
using PatchNotes.Cli;
using PatchNotes.Data;

namespace PatchNotes.Tests;

/// <summary>Runs the real CLI against the real API, with only Stytch and the browser faked.</summary>
public partial class CliTests : IAsyncLifetime
{
    private const string StytchUrl = "https://test.customers.stytch.dev";
    private const string ClientId = "connected-app-test-cli";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"patchnotes-cli-{Guid.NewGuid():N}");
    private readonly PatchNotesApiFixture _fixture = new();
    private readonly CliTokenAuthTests.SigningKey _key = new("key-1");
    private FakeStytch _stytch = null!;
    private Router _router = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _fixture.ConfigureSettings(builder =>
        {
            builder.UseSetting("Stytch:ProjectDomain", StytchUrl);
            builder.UseSetting("Stytch:CliClientId", ClientId);
        });
        _fixture.ConfigureServices(services =>
        {
            services.RemoveAll<CliTokenValidator>();
            services.AddSingleton<CliTokenValidator>(sp =>
            {
                var validator = ActivatorUtilities.CreateInstance<CliTokenAuthTests.StubValidator>(sp);
                validator.Keys = [_key];
                return validator;
            });
        });
        await _fixture.InitializeAsync();
        _stytch = new FakeStytch(_key);
        _router = new Router(_stytch, _fixture.Server.CreateHandler());
        _http = new HttpClient(_router);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _fixture.DisposeAsync();
        _fixture.Dispose();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Login_ThenACommand_Works()
    {
        var login = await RunAsync("auth", "login");
        login.ExitCode.Should().Be(0, login.Error);
        login.Output.Should().Contain("test@example.com");

        var list = await RunAsync("users", "list");
        list.ExitCode.Should().Be(0, list.Error);
    }

    [Theory]
    [InlineData("packages list")]
    [InlineData("packages list --limit 5 --offset 1")]
    [InlineData("sync status")]
    [InlineData("sync status --failing")]
    [InlineData("summaries list --package-id abc")]
    [InlineData("summaries queue --out-of-window")]
    [InlineData("releases list --package-id abc --days 5")]
    [InlineData("users list --search a --pro --sort lastLoginAt")]
    [InlineData("digest-emails list --status failed --since 2027-01-01 --user-id abc")]
    [InlineData("webhook-events list --since 2027-01-01")]
    public async Task EveryReadCommand_SucceedsInBothFormats(string command)
    {
        await RunAsync("auth", "login");

        var table = await RunAsync(command.Split(' '));
        table.ExitCode.Should().Be(0, table.Error);

        var json = await RunAsync([.. command.Split(' '), "--json"]);
        json.ExitCode.Should().Be(0, json.Error);
        FluentActions.Invoking(() => JsonDocument.Parse(json.Output)).Should().NotThrow();
    }

    [Fact]
    public async Task Filters_ReachTheApi()
    {
        await SeedAsync(db =>
        {
            db.ProcessedWebhookEvents.Add(new ProcessedWebhookEvent
                { EventId = "evt_old", EventType = "invoice.paid", ProcessedAt = DateTimeOffset.Parse("2026-01-01Z") });
            db.ProcessedWebhookEvents.Add(new ProcessedWebhookEvent
                { EventId = "evt_new", EventType = "user.CREATE", ProcessedAt = DateTimeOffset.Parse("2026-06-01Z") });
        });
        await RunAsync("auth", "login");

        var result = await RunAsync("webhook-events", "list", "--since", "2026-03-01");

        result.Output.Should().Contain("evt_new").And.Contain("user.CREATE").And.NotContain("evt_old");
    }

    [Fact]
    public async Task SyncStatus_Failing_HidesHealthyPackages()
    {
        await SeedAsync(db =>
        {
            db.Packages.Add(new PatchNotes.Data.Package { Name = "healthy", Url = "u", GithubOwner = "o", GithubRepo = "a" });
            db.Packages.Add(new PatchNotes.Data.Package
                { Name = "broken", Url = "u", GithubOwner = "o", GithubRepo = "b", ConsecutiveFailures = 3, LastFailureMessage = "boom" });
        });
        await RunAsync("auth", "login");

        (await RunAsync("sync", "status")).Output.Should().Contain("healthy").And.Contain("broken");
        (await RunAsync("sync", "status", "--failing")).Output.Should().Contain("boom").And.NotContain("healthy");
    }

    [Fact]
    public async Task NotSignedIn_HasItsOwnExitCode()
    {
        var result = await RunAsync("users", "list");

        result.ExitCode.Should().Be(ExitCodes.NotSignedIn);
        result.Error.Should().Contain("patchnotes auth login");
    }

    [Fact]
    public async Task NonAdmin_IsTold()
    {
        _stytch.UserId = PatchNotesApiFixture.NonAdminUserId;
        await RunAsync("auth", "login");

        var result = await RunAsync("users", "list", "--json");

        result.ExitCode.Should().Be(ExitCodes.Forbidden);
        JsonDocument.Parse(result.Error).RootElement.GetProperty("error").GetString().Should().Contain("not an admin");
    }

    [Fact]
    public async Task UnknownId_IsNotFound()
    {
        await RunAsync("auth", "login");

        (await RunAsync("users", "show", "aaaaaaaaaaaaaaaaaaaaa")).ExitCode.Should().Be(ExitCodes.NotFound);
    }

    [Fact]
    public async Task ExpiredToken_IsRenewedOnce_EvenWithCommandsInParallel()
    {
        _stytch.ExpiresIn = 30; // within the renewal margin, so the next command renews
        await RunAsync("auth", "login");
        _stytch.ExpiresIn = 3600;

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RunAsync("users", "list")));

        results.Should().OnlyContain(r => r.ExitCode == 0);
        _stytch.Refreshes.Should().Be(1);
    }

    [Fact]
    public async Task Logout_RevokesAndForgets()
    {
        await RunAsync("auth", "login");

        (await RunAsync("auth", "logout")).ExitCode.Should().Be(0);

        _stytch.Revoked.Should().BeTrue();
        (await RunAsync("auth", "status")).ExitCode.Should().Be(ExitCodes.NotSignedIn);
    }

    [Fact]
    public async Task Tokens_AreNotSentToAnotherApi()
    {
        await RunAsync("auth", "login");

        var result = await RunAsync(Settings() with { ApiUrl = new Uri("https://evil.example") }, Approve, "users", "list");

        result.ExitCode.Should().Be(ExitCodes.NotSignedIn);
    }

    [Fact]
    public async Task Login_IgnoresACallbackWithTheWrongState()
    {
        var result = await RunAsync(Settings(), async url =>
        {
            var redirect = HttpUtility.ParseQueryString(url.Query)["redirect_uri"];
            using var browser = new HttpClient();
            (await browser.GetAsync($"{redirect}?code=attacker&state=wrong")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            await ApproveAsync(url);
        }, "auth", "login");

        result.ExitCode.Should().Be(0, result.Error);
    }

    [Fact]
    public async Task Login_ReportsARefusalInTheBrowser()
    {
        var result = await RunAsync(Settings(), async url =>
        {
            var query = HttpUtility.ParseQueryString(url.Query);
            using var browser = new HttpClient();
            await browser.GetAsync($"{query["redirect_uri"]}?error=access_denied&state={Uri.EscapeDataString(query["state"]!)}");
        }, "auth", "login");

        result.ExitCode.Should().Be(ExitCodes.Error);
        result.Error.Should().Contain("denied");
    }

    [Fact]
    public async Task StoredTokens_AreNotReadableOnDisk()
    {
        await RunAsync("auth", "login");

        var file = Path.Combine(_directory, "credentials");
        if (OperatingSystem.IsWindows())
            Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)).Should().NotContain("RefreshToken");
        else
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void Cell_RemovesTerminalControlCharacters()
    {
        Output.Cell("a\u001b[31mred\u0007").Should().Be("a [31mred ");
    }

    private CliSettings Settings() => new(
        new Uri("https://api.test"), new Uri("https://www.test/oauth/authorize"), new Uri(StytchUrl), ClientId, _directory);

    private Task<Result> RunAsync(params string[] args) => RunAsync(Settings(), Approve, args);

    private Task<Result> RunAsync(CliSettings settings, Func<Uri, Task> browser, params string[] args) =>
        RunAsync(settings, browser, null, args);

    private async Task<Result> RunAsync(CliSettings settings, Func<Uri, Task> browser, string? answer, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await EntryPoint.Create(settings, _http, url => _ = browser(url), output, error,
                answer is null ? null : new StringReader(answer))
            .Build().Parse(args).InvokeAsync();
        return new Result(exitCode, output.ToString(), error.ToString());
    }

    private Task Approve(Uri url) => ApproveAsync(url);

    private async Task ApproveAsync(Uri url)
    {
        var query = HttpUtility.ParseQueryString(url.Query);
        query["code_challenge_method"].Should().Be("S256");
        var code = _stytch.Authorize(query["code_challenge"]!, query["redirect_uri"]!);
        using var browser = new HttpClient();
        await browser.GetAsync($"{query["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(query["state"]!)}");
    }

    private async Task SeedAsync(Action<PatchNotesDbContext> seed)
    {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PatchNotesDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private sealed record Result(int ExitCode, string Output, string Error);

    private sealed class Router(FakeStytch stytch, HttpMessageHandler api) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _api = new(api);

        public bool FailApi { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.Host switch
            {
                "test.customers.stytch.dev" => stytch.HandleAsync(request),
                "api.test" when FailApi => throw new HttpRequestException("connection reset"),
                "api.test" => _api.SendAsync(request, ct),
                _ => throw new InvalidOperationException($"Unexpected request to {request.RequestUri}"),
            };
    }

    /// <summary>Checks PKCE and rotates refresh tokens the way Stytch documents for public clients.</summary>
    private sealed class FakeStytch(CliTokenAuthTests.SigningKey key)
    {
        private (string Code, string Challenge, string RedirectUri)? _pending;
        private string? _refreshToken;

        public string UserId { get; set; } = PatchNotesApiFixture.TestUserId;
        public int ExpiresIn { get; set; } = 3600;
        public int Refreshes { get; private set; }
        public bool Revoked { get; private set; }

        public string Authorize(string challenge, string redirectUri)
        {
            _pending = (Guid.NewGuid().ToString("N"), challenge, redirectUri);
            return _pending.Value.Code;
        }

        public async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request)
        {
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync());
            form["client_id"].Should().Be(ClientId);
            form["client_secret"].Should().BeNull();

            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/revoke")
            {
                Revoked = form["token"] == _refreshToken;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            request.RequestUri.AbsolutePath.Should().Be("/v1/oauth2/token");
            var valid = form["grant_type"] switch
            {
                "authorization_code" => _pending is { } p
                    && form["code"] == p.Code
                    && form["redirect_uri"] == p.RedirectUri
                    && Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!))) == p.Challenge,
                "refresh_token" => form["refresh_token"] == _refreshToken,
                _ => false,
            };
            if (!valid) return new HttpResponseMessage(HttpStatusCode.BadRequest);

            if (form["grant_type"] == "refresh_token") Refreshes++;
            _pending = null;
            _refreshToken = Guid.NewGuid().ToString("N");

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    access_token = Token(new() { ["sub"] = UserId, ["client_id"] = ClientId }),
                    id_token = Token(new() { ["sub"] = UserId, ["email"] = "test@example.com" }),
                    refresh_token = _refreshToken,
                    expires_in = ExpiresIn,
                })),
            };
        }

        private string Token(Dictionary<string, object> claims) => new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = StytchUrl,
                Audience = "test-project-id",
                Claims = claims,
                Expires = DateTime.UtcNow.AddMinutes(30),
                SigningCredentials = new SigningCredentials(key.Security, SecurityAlgorithms.RsaSha256),
            });
    }
}
