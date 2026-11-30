using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.Api;
using PrQuality.Projects.Git;
using PrQuality.Shared;
using PrQuality.Usage;

namespace PrQuality.Tests;

/// <summary>Internal company Git: employees sign in without invitations and Git calls run with each person's own token.</summary>
public sealed class IdentityTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private async Task AddGitUser(string id, string login, string name)
    {
        using var scope = f.Services.CreateScope();
        var git = scope.ServiceProvider.GetRequiredService<FakeGitDbContext>();
        foreach (var server in new[] { DemoSeed.FakeServerId, DemoSeed.LegacyServerId })
            if (!await git.Users.AnyAsync(u => u.ServerId == server && u.Id == id))
                git.Users.Add(new FakeUser { ServerId = server, Id = id, Login = login, Name = name });
        await git.SaveChangesAsync();
    }

    [Fact]
    public async Task First_git_sign_in_joins_the_company_and_sees_repos_by_git_permission()
    {
        await AddGitUser("2001", "thu-vo", "Thu Võ");
        var owner = await f.LoginAsync("minh-tran");
        await owner.Post("/v1/dev/fake-git/grant", new { serverId = Flows.Server, repo = Flows.Repo, login = "thu-vo", permission = "read" });

        var employee = await f.LoginAsync("thu-vo");
        var me = await employee.GetData("/v1/me");
        Assert.Equal("member", me.GetProperty("role").GetString());
        Assert.Equal(DemoSeed.OrgId, me.GetProperty("orgId").GetGuid());

        // Read permission on Git → sees the repository's pull requests, but cannot operate.
        var pulls = (await employee.GetData("/v1/pulls")).GetProperty("items");
        Assert.Contains(pulls.EnumerateArray(), p => p.GetProperty("number").GetInt32() == 128);

        using var scope = f.Services.CreateScope();
        var usage = scope.ServiceProvider.GetRequiredService<UsageDbContext>();
        Assert.Contains(await usage.Audit.AsNoTracking().Where(a => a.Action == "member.auto_joined").Select(a => a.DetailsJson).ToListAsync(), d => d.Contains("thu-vo"));
    }

    [Fact]
    public async Task Server_without_auto_join_requires_an_invitation()
    {
        await AddGitUser("2002", "lan-do", "Lan Đỗ");
        var owner = await f.LoginAsync("minh-tran");
        var server = (await owner.GetData("/v1/admin/git-servers")).EnumerateArray().First(s => s.GetProperty("server").GetProperty("id").GetGuid() == DemoSeed.LegacyServerId);
        var update = await owner.PatchAsJsonAsync($"/v1/admin/git-servers/{DemoSeed.LegacyServerId}", new
        {
            name = server.GetProperty("server").GetProperty("name").GetString(), oAuthClientId = (string?)null, oAuthClientSecretRef = (string?)null,
            webhookSecretRef = "fakegit-webhook", appTokenSecretRef = (string?)null, enabled = true, autoJoin = false,
        });
        Assert.True(update.IsSuccessStatusCode, await update.Content.ReadAsStringAsync());

        var outsider = await f.LoginAsync("lan-do", DemoSeed.LegacyServerId);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await outsider.GetData("/v1/me")).GetProperty("orgId").ValueKind);
        Assert.Equal("no_organization", await (await outsider.GetAsync("/v1/pulls")).ErrorCode());
    }

    [Fact]
    public async Task Git_calls_use_the_requesting_user_else_the_repository_connector()
    {
        await f.LoginAsync("minh-tran");   // connector of the demo repository; signing in stores their token
        await f.LoginAsync("linh-nguyen");
        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var access = sp.GetRequiredService<AccessDbContext>();
        var server = await access.GitServers.FirstAsync(s => s.Id == DemoSeed.FakeServerId);
        var repo = new GitRepoRef("ees-edu", "question-bank");
        var resolver = sp.GetRequiredService<GitTokenResolver>();

        var background = await resolver.ResolveAsync(server, repo, default);
        Assert.Equal((GitActor.Connector, "minh-tran"), (background.Source, background.Login));

        var current = (CurrentUserAccessor)sp.GetRequiredService<ICurrentUser>();
        current.IsAuthenticated = true;
        current.UserId = (await access.Identities.FirstAsync(i => i.Login == "linh-nguyen" && i.GitServerId == server.Id)).UserId;
        var request = await resolver.ResolveAsync(server, repo, default);
        Assert.Equal((GitActor.RequestUser, "linh-nguyen"), (request.Source, request.Login));
    }

    [Fact]
    public async Task Background_review_is_posted_with_the_connector_account_and_audited()
    {
        var (_, _) = await Flows.Reviewed(f);
        using var scope = f.Services.CreateScope();
        var git = scope.ServiceProvider.GetRequiredService<FakeGitDbContext>();
        var comments = await Http.Eventually(() => git.Comments.AsNoTracking().Where(c => c.Number == 128).ToListAsync(), c => c.Count > 0);
        Assert.All(comments, c => Assert.Equal("minh-tran", c.Author));
        var usage = scope.ServiceProvider.GetRequiredService<UsageDbContext>();
        Assert.Contains(await usage.Audit.AsNoTracking().Where(a => a.Action == "git.review_posted").Select(a => a.DetailsJson).ToListAsync(), d => d.Contains("repo_connector") && d.Contains("minh-tran"));
    }
}
