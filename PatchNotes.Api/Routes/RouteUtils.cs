using Microsoft.EntityFrameworkCore;
using PatchNotes.Data;
using PatchNotes.Api.Stytch;

namespace PatchNotes.Api.Routes;

public static class RouteUtils
{
    public const string SessionCookieName = "stytch_session";

    /// <summary>
    /// Requires a signed-in user, identified by the Stytch session cookie. Endpoints the admin CLI
    /// uses pass <paramref name="allowCliToken"/> to accept its bearer token as well.
    /// </summary>
    public static Func<EndpointFilterFactoryContext, EndpointFilterDelegate, EndpointFilterDelegate> CreateAuthFilter(
        bool allowCliToken = false)
    {
        return (context, next) => async invocationContext =>
        {
            var httpContext = invocationContext.HttpContext;
            var stytchClient = httpContext.RequestServices.GetRequiredService<IStytchClient>();

            StytchSessionResult? session;
            if (allowCliToken && GetBearerToken(httpContext.Request) is { } bearerToken)
            {
                // A bad token is refused here and never falls back to the cookie.
                session = await AuthenticateCliTokenAsync(httpContext, stytchClient, bearerToken);
            }
            else
            {
                // Get session token from cookie (set by Stytch frontend SDK)
                var sessionToken = httpContext.Request.Cookies[SessionCookieName];

                if (string.IsNullOrEmpty(sessionToken))
                {
                    return Results.Unauthorized();
                }

                // Validate session with Stytch API
                session = await stytchClient.AuthenticateSessionAsync(sessionToken, httpContext.RequestAborted);
            }

            if (session == null)
            {
                return Results.Unauthorized();
            }

            // Store authenticated user info in HttpContext for use in endpoints
            httpContext.Items["StytchUserId"] = session.UserId;
            httpContext.Items["StytchSessionId"] = session.SessionId;
            httpContext.Items["StytchEmail"] = session.Email;
            httpContext.Items["StytchSession"] = session;

            return await next(invocationContext);
        };
    }

    public static string? GetBearerToken(HttpRequest request)
    {
        const string prefix = "Bearer ";
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : null;
    }

    private static async Task<StytchSessionResult?> AuthenticateCliTokenAsync(
        HttpContext httpContext, IStytchClient stytchClient, string token)
    {
        var validator = httpContext.RequestServices.GetRequiredService<CliTokenValidator>();
        var userId = await validator.ValidateAsync(token, httpContext.RequestAborted);
        if (userId == null) return null;

        // The token says who the user is, not what they may do. Looking the roles up each time means
        // removing someone's admin role takes effect at once, not when their token expires.
        var user = await stytchClient.GetUserAsync(userId, httpContext.RequestAborted);
        if (user == null) return null;

        return new StytchSessionResult
        {
            UserId = user.UserId,
            SessionId = "cli",
            Email = user.Email,
            Roles = user.Roles,
        };
    }

    /// <summary>
    /// Creates an endpoint filter that requires admin role (patch_notes_admin).
    /// Must be used after CreateAuthFilter().
    /// </summary>
    public static Func<EndpointFilterFactoryContext, EndpointFilterDelegate, EndpointFilterDelegate> CreateAdminFilter()
    {
        return (context, next) => async invocationContext =>
        {
            var httpContext = invocationContext.HttpContext;

            // Get session from HttpContext (set by auth filter)
            var session = httpContext.Items["StytchSession"] as StytchSessionResult;

            if (session == null || !session.IsAdmin)
            {
                return Results.Json(new ApiError("Forbidden"), statusCode: StatusCodes.Status403Forbidden);
            }

            return await next(invocationContext);
        };
    }

    /// <summary>
    /// Attempts to authenticate the user and return their watchlist package IDs.
    /// Returns null if the user is not authenticated; returns an empty list if authenticated but no watchlist.
    /// </summary>
    public static async Task<List<string>?> GetAuthenticatedUserWatchlistIds(
        HttpContext httpContext, PatchNotesDbContext db, IStytchClient stytchClient)
    {
        var sessionToken = httpContext.Request.Cookies[SessionCookieName];
        if (string.IsNullOrEmpty(sessionToken))
            return null;

        var session = await stytchClient.AuthenticateSessionAsync(sessionToken, httpContext.RequestAborted);
        if (session == null)
            return null;

        return await db.Watchlists
            .Where(w => w.User.StytchUserId == session.UserId)
            .Select(w => w.PackageId)
            .ToListAsync();
    }

    /// <summary>
    /// Resolves package IDs to filter by: user's watchlist if authenticated with a non-empty
    /// watchlist, otherwise the default watchlist from config.
    /// Returns (packageIds, hasWatchlistConfig) where hasWatchlistConfig indicates whether
    /// any watchlist source was available (user watchlist or default config).
    /// </summary>
    public static async Task<(List<string> ids, bool hasWatchlistConfig)> ResolveWatchlistPackageIds(
        HttpContext httpContext, PatchNotesDbContext db,
        IStytchClient stytchClient, DefaultWatchlistOptions defaultWatchlist)
    {
        var userWatchlistIds = await GetAuthenticatedUserWatchlistIds(httpContext, db, stytchClient);
        if (userWatchlistIds is { Count: > 0 })
        {
            return (userWatchlistIds, true);
        }

        // Fall back to default watchlist
        if (defaultWatchlist.Packages.Length == 0)
        {
            return ([], false);
        }

        var ownerRepoPairs = defaultWatchlist.Packages
            .Select(p => p.Split('/'))
            .Where(parts => parts.Length == 2)
            .Select(parts => parts[0] + "/" + parts[1])
            .ToList();

        var ids = await db.Packages
            .Where(p => ownerRepoPairs.Contains(p.GithubOwner + "/" + p.GithubRepo))
            .Select(p => p.Id)
            .ToListAsync();

        return (ids, true);
    }

    /// <summary>
    /// Returns true if the string is a valid GitHub owner or repo name segment:
    /// non-empty, at most 128 characters, and contains only alphanumeric characters,
    /// hyphens, underscores, or dots.
    /// </summary>
    public static bool IsValidGitHubSegment(string value) =>
        value.Length > 0 &&
        value.Length <= 128 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

public record ApiError(string Error, string? Details = null);

public record UpdatePackageRequest(string? GithubOwner, string? GithubRepo, string? TagPrefix = null, string? Name = null, string? NpmName = null, string? Url = null);
