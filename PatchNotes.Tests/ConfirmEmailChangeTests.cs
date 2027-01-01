using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PatchNotes.Api.Routes;
using PatchNotes.Api.Stytch;
using PatchNotes.Data;

namespace PatchNotes.Tests;

public class ConfirmEmailChangeTests : IAsyncLifetime
{
    private const string Url = "/api/users/me/confirm-email-change";

    // Stytch adds a new address at the end, so the old one comes first
    private static readonly StytchEmail Old = new("email-old", "test@example.com");
    private static readonly StytchEmail New = new("email-new", "new@example.com");

    private readonly PatchNotesApiFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAuthenticatedClient();
        (await _client.PostAsync("/api/users/login", null)).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _fixture.DisposeAsync();
        _fixture.Dispose();
    }

    [Fact]
    public async Task KeepsTheVerifiedAddress_AndRemovesTheOldOne()
    {
        SetEmails(Verified(New), Old, New);

        var response = await _client.PostAsync(Url, null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<UserDto>())!.Email.Should().Be(New.Email);
        _fixture.MockStytch.DeletedEmailIds.Should().Equal(Old.EmailId);
        (await StoredEmailAsync()).Should().Be(New.Email);
    }

    [Fact]
    public async Task CanBeRepeated()
    {
        SetEmails(Verified(New), New);

        (await _client.PostAsync(Url, null)).StatusCode.Should().Be(HttpStatusCode.OK);

        _fixture.MockStytch.DeletedEmailIds.Should().BeEmpty();
        (await StoredEmailAsync()).Should().Be(New.Email);
    }

    [Fact]
    public async Task ChangesNothing_WhenNoAddressWasVerified()
    {
        SetEmails(null, Old, New);
        await ShouldBeRefusedAsync(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task ChangesNothing_WhenTheAddressWasVerifiedLongAgo()
    {
        SetEmails(new VerifiedEmail(New.EmailId, DateTimeOffset.UtcNow.AddHours(-1)), Old, New);
        await ShouldBeRefusedAsync(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task ChangesNothing_WhenTheVerifiedAddressIsGone()
    {
        SetEmails(Verified(New), Old);
        await ShouldBeRefusedAsync(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task KeepsOurRecord_WhenStytchCannotRemoveTheOldAddress()
    {
        SetEmails(Verified(New), Old, New);
        _fixture.MockStytch.FailDeleteEmail = true;
        await ShouldBeRefusedAsync(HttpStatusCode.BadGateway);
    }

    private async Task ShouldBeRefusedAsync(HttpStatusCode status)
    {
        (await _client.PostAsync(Url, null)).StatusCode.Should().Be(status);
        _fixture.MockStytch.DeletedEmailIds.Should().BeEmpty();
        (await StoredEmailAsync()).Should().Be(Old.Email);
    }

    private void SetEmails(VerifiedEmail? verified, params StytchEmail[] emails) =>
        _fixture.MockStytch.SetEmails(PatchNotesApiFixture.TestSessionToken, verified, emails);

    private static VerifiedEmail Verified(StytchEmail email) => new(email.EmailId, DateTimeOffset.UtcNow);

    private async Task<string?> StoredEmailAsync()
    {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PatchNotesDbContext>();
        return (await db.Users.SingleAsync(u => u.StytchUserId == PatchNotesApiFixture.TestUserId)).Email;
    }
}
