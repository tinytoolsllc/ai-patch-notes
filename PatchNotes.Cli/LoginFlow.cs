using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PatchNotes.Cli;

/// <summary>Signs in through the browser: authorization code with PKCE and a loopback redirect (RFC 8252).</summary>
internal sealed class LoginFlow(CliSettings settings, StytchOAuth oauth, Action<Uri> openBrowser)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    public async Task<StoredTokens> RunAsync(CancellationToken cancellationToken)
    {
        if (settings.ClientId.Length == 0)
            throw new CliException("This CLI is not registered with Stytch yet. Set PATCHNOTES_CLIENT_ID.");

        var verifier = RandomValue();
        var state = RandomValue();

        // Loopback only: any other address would let the network reach the callback.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirectUri = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";

        openBrowser(BuildAuthorizeUrl(redirectUri, state, verifier));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            var code = await WaitForCodeAsync(listener, state, timeout.Token);
            return await oauth.ExchangeCodeAsync(code, verifier, redirectUri, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CliException("Timed out waiting for the browser.");
        }
    }

    private Uri BuildAuthorizeUrl(string redirectUri, string state, string verifier)
    {
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = settings.ClientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = "openid email offline_access",
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        return new Uri(settings.AuthorizeUrl + "?" + string.Join('&', query.Select(
            p => $"{p.Key}={Uri.EscapeDataString(p.Value)}")));
    }

    private static async Task<string> WaitForCodeAsync(
        TcpListener listener, string expectedState, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            await using var stream = client.GetStream();

            // Browsers open spare connections and ask for a favicon, so anything that is not our
            // callback is turned away and the wait continues.
            var query = await ReadCallbackQueryAsync(stream, cancellationToken);
            if (query is null || query.GetValueOrDefault("state") != expectedState)
            {
                await RespondAsync(stream, "404 Not Found", "Not found.", cancellationToken);
                continue;
            }

            if (query.TryGetValue("code", out var code) && code.Length > 0)
            {
                await RespondAsync(stream, "200 OK", "You can close this tab and return to the terminal.", cancellationToken);
                return code;
            }

            await RespondAsync(stream, "400 Bad Request", "Sign-in was not completed.", cancellationToken);
            throw new CliException(query.GetValueOrDefault("error") == "access_denied"
                ? "Access was denied in the browser."
                : "The browser did not complete the sign-in.");
        }
    }

    private static async Task<Dictionary<string, string>?> ReadCallbackQueryAsync(
        Stream stream, CancellationToken cancellationToken)
    {
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(3));

        // Read the whole header: closing with unread data makes the browser show a reset connection.
        var request = new StringBuilder();
        var buffer = new byte[4096];
        try
        {
            while (request.Length < 32 * 1024 && !request.ToString().Contains("\r\n\r\n"))
            {
                var read = await stream.ReadAsync(buffer, readTimeout.Token);
                if (read == 0) return null;
                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
        }
        catch (Exception ex) when (ex is IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }

        const string prefix = "GET /callback?";
        var requestLine = request.ToString().Split("\r\n")[0];
        if (!requestLine.StartsWith(prefix, StringComparison.Ordinal)) return null;

        var result = new Dictionary<string, string>();
        foreach (var pair in requestLine[prefix.Length..].Split(' ')[0].Split('&'))
        {
            var parts = pair.Split('=', 2);
            result[WebUtility.UrlDecode(parts[0])] = parts.Length == 2 ? WebUtility.UrlDecode(parts[1]) : "";
        }

        return result;
    }

    private static async Task RespondAsync(
        Stream stream, string status, string message, CancellationToken cancellationToken)
    {
        var body = $"<!doctype html><meta charset=utf-8><title>PatchNotes CLI</title><p>{message}</p>";
        var response = $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\n"
            + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n{body}";
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response), cancellationToken);
        }
        catch (IOException)
        {
            // The browser went away; the code, if any, has already been read.
        }
    }

    public static void OpenBrowser(Uri url)
    {
        Console.Error.WriteLine($"Opening your browser. If it does not open, go to:\n{url}\n");
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true })?.Dispose();
            else
                Process.Start(OperatingSystem.IsMacOS() ? "open" : "xdg-open", [url.ToString()]).Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // The address is already printed.
        }
    }

    private static string RandomValue() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
