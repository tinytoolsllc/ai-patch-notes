using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using PatchNotes.Api.Stytch;

namespace PatchNotes.Tests;

public class CliTokenAuthTests : IAsyncLifetime
{
    private const string Domain = "https://test.customers.stytch.dev";
    private const string ClientId = "connected-app-test-cli";
    private const string AdminRead = "/api/admin/users";

    private readonly SigningKey _key = new("key-1");
    private PatchNotesApiFixture _fixture = null!;
    private HttpClient _client = null!;
    private StubValidator _validator = null!;

    public async Task InitializeAsync()
    {
        _fixture = new PatchNotesApiFixture();
        _fixture.ConfigureSettings(builder =>
        {
            builder.UseSetting("Stytch:ProjectDomain", Domain);
            builder.UseSetting("Stytch:CliClientId", ClientId);
        });
        _fixture.ConfigureServices(services =>
        {
            services.RemoveAll<CliTokenValidator>();
            services.AddSingleton<CliTokenValidator>(sp => _validator = ActivatorUtilities.CreateInstance<StubValidator>(sp));
        });
        await _fixture.InitializeAsync();
        _fixture.Services.GetRequiredService<CliTokenValidator>();
        _validator.Keys = [_key];
        _client = _fixture.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _fixture.DisposeAsync();
        _fixture.Dispose();
    }

    [Theory]
    [InlineData(Domain)]
    [InlineData("stytch.com/test-project-id")]
    public async Task AdminToken_IsAccepted(string issuer)
    {
        (await GetAsync(Token(issuer: issuer))).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task NonAdminToken_IsForbidden()
    {
        (await GetAsync(Token(userId: PatchNotesApiFixture.NonAdminUserId))).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RemovingTheAdminRole_TakesEffectOnALiveToken()
    {
        var token = Token();
        (await GetAsync(token)).Should().Be(HttpStatusCode.OK);

        _fixture.MockStytch.SetRoles(PatchNotesApiFixture.TestUserId, []);

        (await GetAsync(token)).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TokenForAnotherConnectedApp_IsRejected()
    {
        (await GetAsync(Token(clientId: "connected-app-test-other"))).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SessionJwt_IsRejected()
    {
        // Same issuer, audience and key as a CLI token, and readable by JavaScript on the site.
        (await GetAsync(Token(clientId: null))).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WrongIssuerAudienceExpiryOrSignature_IsRejected()
    {
        (await GetAsync(Token(issuer: "https://evil.example"))).Should().Be(HttpStatusCode.Unauthorized);
        (await GetAsync(Token(audience: "project-other"))).Should().Be(HttpStatusCode.Unauthorized);
        (await GetAsync(Token(expires: DateTime.UtcNow.AddMinutes(-5)))).Should().Be(HttpStatusCode.Unauthorized);
        (await GetAsync(Token(key: new SigningKey("key-1")))).Should().Be(HttpStatusCode.Unauthorized);
        (await GetAsync("not-a-jwt")).Should().Be(HttpStatusCode.Unauthorized);
        (await GetAsync("")).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task UnknownUser_IsRejected()
    {
        (await GetAsync(Token(userId: "user-deleted"))).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task UnknownKeys_DoNotCauseAFetchEach()
    {
        for (var i = 0; i < 5; i++)
            (await GetAsync(Token(key: new SigningKey($"made-up-{i}")))).Should().Be(HttpStatusCode.Unauthorized);

        _validator.FetchCount.Should().Be(1);
    }

    [Fact]
    public async Task BadToken_DoesNotFallBackToAValidCookie()
    {
        var request = Request(HttpMethod.Get, AdminRead, "not-a-jwt");
        request.Headers.Add("Cookie", $"stytch_session={PatchNotesApiFixture.TestSessionToken}");

        (await _client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("GET", "/api/github/search?q=x")]
    [InlineData("GET", "/api/admin/packages/health")]
    [InlineData("GET", "/api/admin/summaries/queue")]
    [InlineData("GET", "/api/admin/email-templates")]
    [InlineData("DELETE", "/api/packages/aaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("DELETE", "/api/watchlist/templates/aaaaaaaaaaaaaaaaaaaaa")]
    public async Task EveryRouteTheCliUses_AcceptsItsToken(string method, string path)
    {
        // No Origin header is sent, so the writes also cover the CSRF exemption.
        var response = await _client.SendAsync(Request(new HttpMethod(method), path, Token()));

        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized).And.NotBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("GET", "/api/users/me")]
    [InlineData("GET", "/api/watchlist")]
    [InlineData("GET", "/api/subscription/status")]
    [InlineData("POST", "/api/subscription/checkout")]
    public async Task OtherRoutes_DoNotAcceptACliToken(string method, string path)
    {
        var response = await _client.SendAsync(Request(new HttpMethod(method), path, Token()));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task CookieWithABearerHeader_StillNeedsAnAllowedOrigin()
    {
        // Otherwise adding any Authorization header would switch the CSRF check off for a browser.
        var request = Request(HttpMethod.Delete, "/api/packages/aaaaaaaaaaaaaaaaaaaaa", "x");
        request.Headers.Add("Cookie", $"stytch_session={PatchNotesApiFixture.TestSessionToken}");
        request.Headers.Add("Origin", "https://evil.example");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("origin not allowed");
    }

    private async Task<HttpStatusCode> GetAsync(string token) =>
        (await _client.SendAsync(Request(HttpMethod.Get, AdminRead, token))).StatusCode;

    private static HttpRequestMessage Request(HttpMethod method, string path, string token)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return request;
    }

    private string Token(
        string userId = PatchNotesApiFixture.TestUserId, string? clientId = ClientId, string issuer = Domain,
        string audience = "test-project-id", DateTime? expires = null, SigningKey? key = null)
    {
        var expiry = expires ?? DateTime.UtcNow.AddMinutes(30);
        var claims = new Dictionary<string, object> { ["sub"] = userId };
        if (clientId is not null) claims["client_id"] = clientId;

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            NotBefore = expiry.AddHours(-1),
            IssuedAt = expiry.AddHours(-1),
            Expires = expiry,
            SigningCredentials = new SigningCredentials((key ?? _key).Security, SecurityAlgorithms.RsaSha256),
        });
    }

    internal sealed class SigningKey(string id)
    {
        public RsaSecurityKey Security { get; } = new(RSA.Create(2048)) { KeyId = id };
    }

    internal sealed class StubValidator(
        IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<CliTokenValidator> logger)
        : CliTokenValidator(configuration, httpClientFactory, logger)
    {
        public List<SigningKey> Keys { get; set; } = [];
        public int FetchCount { get; private set; }

        protected override Task<string> FetchKeySetAsync(string url, CancellationToken cancellationToken)
        {
            url.Should().Be($"{Domain}/.well-known/jwks.json");
            FetchCount++;
            var keys = Keys.Select(k =>
            {
                var p = k.Security.Rsa.ExportParameters(false);
                return new
                {
                    kty = "RSA", use = "sig", alg = "RS256", kid = k.Security.KeyId,
                    n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent),
                };
            });
            return Task.FromResult(JsonSerializer.Serialize(new { keys }));
        }
    }
}
