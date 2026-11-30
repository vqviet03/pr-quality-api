using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.Api;

namespace PrQuality.Tests;

/// <summary>Fake Git issues expiring user tokens with single-use refresh tokens, like GitHub with "Expire user access tokens".</summary>
public sealed class ExpiringTokenFactory : ApiFactory
{
    // Shorter than the renewal margin, so every use renews the token.
    protected override Dictionary<string, string?> Overrides => new() { ["FakeGit:TokenLifetimeSeconds"] = "60" };
}

public sealed class TokenRefreshTests(ExpiringTokenFactory f) : IClassFixture<ExpiringTokenFactory>
{
    private async Task<GitIdentity> Identity(string login)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AccessDbContext>().Identities.AsNoTracking().FirstAsync(i => i.Login == login);
    }

    [Fact]
    public async Task Expiring_tokens_are_renewed_once_per_refresh_token_and_a_dead_refresh_token_asks_to_sign_in_again()
    {
        var owner = await f.LoginAsync("minh-tran");
        var signedIn = await Identity("minh-tran");
        Assert.NotNull(signedIn.TokenExpiresAt);
        Assert.NotNull(signedIn.RefreshTokenProtected);

        // Listing the user's Git repositories needs their token: it is renewed and the refresh token rotates.
        var repos = await owner.GetData($"/v1/projects/available?serverId={DemoSeed.FakeServerId}");
        Assert.Contains(repos.EnumerateArray(), r => r.GetProperty("name").GetString() == "question-bank");
        var renewed = await Identity("minh-tran");
        Assert.NotEqual(signedIn.AccessTokenProtected, renewed.AccessTokenProtected);
        Assert.NotEqual(signedIn.RefreshTokenProtected, renewed.RefreshTokenProtected);

        // Many requests at once: one renewal at a time, each with the refresh token the previous one stored; none fails.
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => owner.GetAsync($"/v1/projects/available?serverId={DemoSeed.FakeServerId}")));
        Assert.All(results, r => Assert.True(r.IsSuccessStatusCode, r.StatusCode.ToString()));

        // Refresh token expired and access token expired: the user has to sign in with Git again.
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            await db.Identities.Where(i => i.Login == "minh-tran").ExecuteUpdateAsync(u => u
                .SetProperty(i => i.TokenExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))
                .SetProperty(i => i.RefreshTokenExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }
        Assert.Equal("git_identity_required", await (await owner.GetAsync($"/v1/projects/available?serverId={DemoSeed.FakeServerId}")).ErrorCode());

        // Signing in again stores a fresh pair.
        await f.LoginAsync("minh-tran");
        Assert.True((await Identity("minh-tran")).RefreshTokenExpiresAt > DateTimeOffset.UtcNow);
    }
}
