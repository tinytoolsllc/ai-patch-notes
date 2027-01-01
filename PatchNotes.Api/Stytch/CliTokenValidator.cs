using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace PatchNotes.Api.Stytch;

/// <summary>
/// Validates the access tokens Stytch Connected Apps issues to the admin CLI.
/// Tokens are checked locally against Stytch's published keys.
/// </summary>
public class CliTokenValidator(
    IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<CliTokenValidator> logger)
{
    private static readonly TimeSpan KeyLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private volatile CachedKeys? _cached;

    /// <summary>Returns the Stytch user ID the token was issued to, or null if it is not acceptable.</summary>
    public async Task<string?> ValidateAsync(string token, CancellationToken cancellationToken = default)
    {
        var projectId = configuration["Stytch:ProjectId"];
        var projectDomain = configuration["Stytch:ProjectDomain"]?.TrimEnd('/');
        var clientId = configuration["Stytch:CliClientId"];

        // Until the CLI is registered with Stytch there is no token worth accepting.
        if (string.IsNullOrEmpty(projectId) || string.IsNullOrEmpty(projectDomain) || string.IsNullOrEmpty(clientId))
            return null;

        try
        {
            var result = await ValidateAsync(token, projectId, projectDomain, forceRefresh: false, cancellationToken);

            // Stytch rotates its keys, so an unknown key may just be newer than the cached set.
            if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
                result = await ValidateAsync(token, projectId, projectDomain, forceRefresh: true, cancellationToken);

            if (!result.IsValid)
            {
                logger.LogWarning("CLI token rejected: {Reason}", result.Exception?.GetType().Name);
                return null;
            }

            // Session JWTs and tokens for every other connected app share this issuer, audience and
            // key. Without this check, any app a user signs in to could act as them here.
            var jwt = (JsonWebToken)result.SecurityToken;
            if (!jwt.TryGetPayloadValue<string>("client_id", out var tokenClientId) || tokenClientId != clientId)
            {
                logger.LogWarning("CLI token rejected: issued to a different client");
                return null;
            }

            return string.IsNullOrEmpty(jwt.Subject) ? null : jwt.Subject;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not fetch Stytch's signing keys");
            return null;
        }
    }

    private async Task<TokenValidationResult> ValidateAsync(
        string token, string projectId, string projectDomain, bool forceRefresh, CancellationToken cancellationToken)
    {
        var keys = await GetKeysAsync(projectDomain, forceRefresh, cancellationToken);

        return await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            // Stytch uses the second form for projects without a custom domain.
            ValidIssuers = [projectDomain, $"stytch.com/{projectId}"],
            ValidAudience = projectId,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            IssuerSigningKeys = keys,
            ClockSkew = TimeSpan.FromMinutes(1),
        });
    }

    private async Task<IList<SecurityKey>> GetKeysAsync(
        string projectDomain, bool forceRefresh, CancellationToken cancellationToken)
    {
        if (IsUsable(_cached, forceRefresh)) return _cached!.Keys;

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            if (IsUsable(_cached, forceRefresh)) return _cached!.Keys;

            var json = await FetchKeySetAsync($"{projectDomain}/.well-known/jwks.json", cancellationToken);
            _cached = new CachedKeys(new JsonWebKeySet(json).GetSigningKeys(), DateTimeOffset.UtcNow);
            return _cached.Keys;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    // A forced refresh is rate limited, so tokens with made-up key IDs cannot make us flood Stytch.
    private static bool IsUsable(CachedKeys? cached, bool forceRefresh) =>
        cached is not null
        && DateTimeOffset.UtcNow - cached.FetchedAt < (forceRefresh ? MinRefreshInterval : KeyLifetime);

    protected virtual async Task<string> FetchKeySetAsync(string url, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        return await client.GetStringAsync(url, cancellationToken);
    }

    private sealed record CachedKeys(IList<SecurityKey> Keys, DateTimeOffset FetchedAt);
}
