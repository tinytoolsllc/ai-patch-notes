using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PatchNotes.Cli;

/// <summary>Calls the PatchNotes API as the signed-in user, renewing the access token when it runs out.</summary>
internal sealed class ApiClient(HttpClient http, CliSettings settings, TokenStore store, StytchOAuth oauth)
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    public async Task<JsonNode> GetAsync(
        string path, IEnumerable<(string Name, object? Value)> query, CancellationToken cancellationToken) =>
        await SendAsync(HttpMethod.Get, path, query, null, cancellationToken)
        ?? throw new CliException("The API returned an empty response.");

    /// <summary>Returns null when the API has nothing to say beyond success.</summary>
    /// <param name="alsoAccept">An error status whose body the caller wants to read.</param>
    public async Task<JsonNode?> SendAsync(
        HttpMethod method,
        string path,
        IEnumerable<(string Name, object? Value)> query,
        JsonNode? body,
        CancellationToken cancellationToken,
        HttpStatusCode? alsoAccept = null)
    {
        var parameters = query
            .Where(p => p.Value is not null)
            .Select(p => $"{p.Name}={Uri.EscapeDataString(Format(p.Value!))}");
        var url = new Uri(settings.ApiUrl, $"{path}?{string.Join('&', parameters)}".TrimEnd('?'));

        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", (await GetTokensAsync(cancellationToken)).AccessToken);

        string text;
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode && response.StatusCode != alsoAccept)
                throw ToError(response.StatusCode, text);
        }
        catch (Exception ex) when (method != HttpMethod.Get && !cancellationToken.IsCancellationRequested
            && ex is (HttpRequestException or TaskCanceledException))
        {
            throw new CliException("The connection was lost. The change may still have been made, so check before trying again.");
        }

        if (text.Length == 0) return null;

        try
        {
            return JsonNode.Parse(text) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new CliException("The API returned something that is not JSON.");
        }
    }

    public async Task<StoredTokens> GetTokensAsync(CancellationToken cancellationToken)
    {
        var tokens = LoadForThisApi();
        if (IsFresh(tokens)) return tokens;

        using (await store.LockAsync(cancellationToken))
        {
            // Another command may have renewed them while this one waited.
            tokens = LoadForThisApi();
            if (IsFresh(tokens)) return tokens;
            if (tokens.RefreshToken is null) throw CliException.NotSignedIn("Your session has ended.");

            var renewed = await oauth.RefreshAsync(tokens, cancellationToken);
            store.Save(renewed);
            return renewed;
        }
    }

    private StoredTokens LoadForThisApi()
    {
        var tokens = store.Load() ?? throw CliException.NotSignedIn();
        if (tokens.ApiUrl != settings.ApiUrl.ToString() || tokens.ClientId != settings.ClientId)
            throw CliException.NotSignedIn($"You are signed in to {tokens.ApiUrl}, not {settings.ApiUrl}.");
        return tokens;
    }

    private static bool IsFresh(StoredTokens tokens) => tokens.ExpiresAt - DateTimeOffset.UtcNow > RenewBefore;

    private static string Format(object value) => value is bool b ? (b ? "true" : "false") : value.ToString()!;

    private static CliException ToError(HttpStatusCode status, string body) => status switch
    {
        HttpStatusCode.Unauthorized => CliException.NotSignedIn("The API did not accept your sign-in."),
        HttpStatusCode.Forbidden => new CliException("Your account is not an admin.", ExitCodes.Forbidden),
        HttpStatusCode.NotFound => new CliException(ReadError(body) ?? "Not found.", ExitCodes.NotFound),
        _ => new CliException(ReadError(body) ?? $"The API returned {(int)status}."),
    };

    private static string? ReadError(string body)
    {
        try
        {
            var json = JsonNode.Parse(body) as JsonObject;
            var details = (string?)json?["details"];
            return (string?)json?["error"] + (string.IsNullOrWhiteSpace(details) ? "" : $": {details}") is { Length: > 0 } message
                ? message
                : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
