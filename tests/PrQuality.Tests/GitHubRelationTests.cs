using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.Projects.Git;

namespace PrQuality.Tests;

/// <summary>Reading a public repository does not relate a user to it: only owners, collaborators and org/team members see the project.</summary>
public sealed class GitHubRelationTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Public_repository_read_access_counts_only_for_users_related_to_the_repository()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = b.Build();
        // Everyone can read the public repositories; only "team/app" lists the user as related.
        app.MapGet("/repos/{owner}/{name}", (string owner, string name) => Results.Json(new
        {
            full_name = $"{owner}/{name}", @private = name == "secret", permissions = new { admin = false, maintain = false, push = false, pull = true },
        }));
        app.MapGet("/user/repos", () => Results.Json(new[] { new { full_name = "team/app" } }));
        await app.StartAsync();

        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var host = sp.GetServices<IGitHost>().OfType<GitHubHost>().First();
        var server = new GitServer { Id = Guid.NewGuid(), Kind = "github", ApiUrl = app.Urls.First(), WebUrl = "https://github.example" };
        var identity = new GitIdentity { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), GitServerId = server.Id, Login = "dev", AccessTokenProtected = sp.GetRequiredService<TokenProtector>().Protect("t") };

        Assert.Null(await host.GetPermissionAsync(server, identity, new GitRepoRef("someone", "public-lib"), default)); // public, unrelated
        Assert.Equal("read", await host.GetPermissionAsync(server, identity, new GitRepoRef("team", "app"), default)); // public, collaborator
        Assert.Equal("read", await host.GetPermissionAsync(server, identity, new GitRepoRef("team", "secret"), default)); // private: reading means added
    }
}
