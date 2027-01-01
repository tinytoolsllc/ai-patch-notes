using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PatchNotes.Cli;

/// <summary>Stytch's OAuth endpoints. The CLI is a public client, so no request carries a secret.</summary>
internal sealed class StytchOAuth(HttpClient http, CliSettings settings)
{
    public Task<StoredTokens> ExchangeCodeAsync(
        string code, string verifier, string redirectUri, CancellationToken cancellationToken) =>
        RequestTokensAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
        }, null, cancellationToken);

    public Task<StoredTokens> RefreshAsync(StoredTokens current, CancellationToken cancellationToken) =>
        RequestTokensAsync(new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = current.RefreshToken!,
        }, current, cancellationToken);

    /// <summary>Returns false if Stytch could not be told; the caller still forgets the tokens.</summary>
    public async Task<bool> RevokeAsync(StoredTokens tokens, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await PostAsync("/v1/oauth2/revoke", new()
            {
                ["token"] = tokens.RefreshToken ?? tokens.AccessToken,
                ["client_id"] = tokens.ClientId,
            }, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private async Task<StoredTokens> RequestTokensAsync(
        Dictionary<string, string> form, StoredTokens? previous, CancellationToken cancellationToken)
    {
        form["client_id"] = settings.ClientId;
        using var response = await PostAsync("/v1/oauth2/token", form, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // Only a refusal means signing in again will help; an outage at Stytch does not.
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
                throw CliException.NotSignedIn(previous is null ? "Stytch refused the sign-in." : "Your session has ended.");
            throw new CliException($"Stytch returned {(int)response.StatusCode}. Try again later.");
        }

        var json = JsonNode.Parse(body)!;
        return new StoredTokens(
            settings.ApiUrl.ToString(),
            settings.ClientId,
            (string)json["access_token"]!,
            (string?)json["refresh_token"] ?? previous?.RefreshToken,
            DateTimeOffset.UtcNow.AddSeconds((double?)json["expires_in"] ?? 3600),
            ReadEmail((string?)json["id_token"]) ?? previous?.Email);
    }

    private Task<HttpResponseMessage> PostAsync(
        string path, Dictionary<string, string> form, CancellationToken cancellationToken) =>
        http.PostAsync(new Uri(settings.StytchUrl, path), new FormUrlEncodedContent(form), cancellationToken);

    /// <summary>For display only. The token came straight from Stytch over TLS and grants nothing here.</summary>
    private static string? ReadEmail(string? idToken)
    {
        if (idToken?.Split('.') is not [_, var payload, _]) return null;
        try
        {
            var base64 = payload.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
            return (string?)JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(base64)))?["email"];
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
