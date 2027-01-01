using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PatchNotes.Cli;

/// <param name="ApiUrl">The API these tokens were issued for; they are never sent anywhere else.</param>
internal sealed record StoredTokens(
    string ApiUrl, string ClientId, string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt, string? Email);

/// <summary>
/// Keeps tokens on disk: encrypted for the current user on Windows, readable only by the owner elsewhere.
/// </summary>
internal sealed class TokenStore(string directory)
{
    private string FilePath => Path.Combine(directory, "credentials");

    public StoredTokens? Load()
    {
        try
        {
            var bytes = File.ReadAllBytes(FilePath);
            if (OperatingSystem.IsWindows())
                bytes = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<StoredTokens>(bytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
            or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public void Save(StoredTokens tokens)
    {
        CreateDirectory();
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(tokens));
        if (OperatingSystem.IsWindows())
            bytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);

        // Written beside the real file and moved over it, so a crash cannot leave half a file.
        var temporary = $"{FilePath}.{Guid.NewGuid():N}";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options))
            stream.Write(bytes);
        File.Move(temporary, FilePath, overwrite: true);
    }

    public void Delete()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }

    /// <summary>
    /// Stytch replaces the refresh token each time it is used and treats reuse of an old one as theft,
    /// so two commands running at once must not both refresh.
    /// </summary>
    public async Task<IDisposable> LockAsync(CancellationToken cancellationToken)
    {
        CreateDirectory();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return new FileStream(
                    Path.Combine(directory, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    private void CreateDirectory()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
