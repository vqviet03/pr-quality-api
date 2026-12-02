using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.Api;
using PrQuality.Projects.Git;
using PrQuality.Review;

namespace PrQuality.Tests;

/// <summary>Findings across reviews of a pull request, and their review threads on Git (resolved by a fix, in the portal or on Git).</summary>
public sealed class ReviewThreadTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static async Task<JsonElement> Finding(HttpClient c, string prId, string code) =>
        (await c.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().First(x => x.GetProperty("code").GetString() == code);

    private async Task<FakeComment> Thread(string prId, string code)
    {
        using var scope = f.Services.CreateScope();
        var marker = ReviewThreadSync.Marker(Guid.Parse(prId), code) + " -->";
        return await scope.ServiceProvider.GetRequiredService<FakeGitDbContext>().Comments.AsNoTracking().SingleAsync(x => x.Kind == "inline" && x.Body.Contains(marker));
    }

    [Fact]
    public async Task A_finding_keeps_its_code_and_thread_across_commits_and_its_thread_follows_portal_git_and_fixes()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var items = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().ToList();
        var debug = items.First(x => x.GetProperty("title").GetString()!.StartsWith("Log debug") && x.GetProperty("filePath").GetString() == "public/app.js");
        var code = debug.GetProperty("code").GetString()!;
        Assert.Equal("open", debug.GetProperty("gitThread").GetString());
        var thread = await Thread(prId, code);
        Assert.Contains("thay đổi PR đến `", thread.Body);   // inline comments name how far into the PR they were made
        var findingId = debug.GetProperty("id").GetString()!;

        // Closed in the portal: the Git thread is resolved; opened again: the thread reopens.
        Assert.True((await owner.PatchAsJsonAsync($"/v1/findings/{findingId}", new { status = "dismissed" })).IsSuccessStatusCode);
        Assert.True((await Thread(prId, code)).Resolved);
        Assert.True((await owner.PatchAsJsonAsync($"/v1/findings/{findingId}", new { status = "open" })).IsSuccessStatusCode);
        Assert.False((await Thread(prId, code)).Resolved);

        // Resolved on Git by a person: the finding follows, and back.
        await owner.Post("/v1/dev/fake-git/resolve-thread", new { serverId = Flows.Server, repo = Flows.Repo, number = 128, commentId = thread.Id, resolved = true });
        var resolvedOnGit = await Finding(owner, prId, code);
        Assert.Equal("resolved", resolvedOnGit.GetProperty("status").GetString());
        Assert.Equal("git", resolvedOnGit.GetProperty("resolvedBy").GetString());
        await owner.Post("/v1/dev/fake-git/resolve-thread", new { serverId = Flows.Server, repo = Flows.Repo, number = 128, commentId = thread.Id, resolved = false });
        Assert.Equal("open", (await Finding(owner, prId, code)).GetProperty("status").GetString());

        // A commit removes the debug log: the next review finds it fixed, resolves the thread with a reply, and keeps every code.
        string app;
        using (var scope = f.Services.CreateScope())
        {
            var server = await scope.ServiceProvider.GetRequiredService<AccessDbContext>().GitServers.AsNoTracking().FirstAsync(s => s.Id == Flows.Server);
            var host = scope.ServiceProvider.GetServices<IGitHost>().First(h => h.Kind == server.Kind);
            var head = (await host.GetPullAsync(server, new GitRepoRef("ees-edu", "question-bank"), 128, default))!.HeadSha;
            app = (await host.GetFileAsync(server, new GitRepoRef("ees-edu", "question-bank"), head, "public/app.js", default))!;
        }
        var fixedApp = string.Join('\n', app.Split('\n').Where(l => !l.Contains("console.log(")));
        int ReaderCalls() { using var sc = f.Services.CreateScope(); return sc.ServiceProvider.GetRequiredService<PrQuality.AI.AiDbContext>().AgentRuns.Count(r => r.Role == "pr_reader"); }
        var readerCalls = ReaderCalls();
        var push = await (await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "feature/question-group", files = new Dictionary<string, string?> { ["public/app.js"] = fixedApp }, message = "Remove debug log" })).Data();
        var sha = push.GetProperty("sha").GetString()!;
        await Flows.WaitReview(owner, sha);
        Assert.Equal(readerCalls, ReaderCalls());   // same description: its criteria are reused, the model does not read it again
        var after = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().ToList();
        var fixedFinding = after.First(x => x.GetProperty("code").GetString() == code);
        Assert.Equal("resolved", fixedFinding.GetProperty("status").GetString());
        Assert.Equal("review", fixedFinding.GetProperty("resolvedBy").GetString());
        Assert.Equal(sha, fixedFinding.GetProperty("resolvedSha").GetString());
        Assert.Equal("resolved", fixedFinding.GetProperty("gitThread").GetString());
        Assert.True((await Thread(prId, code)).Resolved);
        Assert.Equal(items.Select(x => x.GetProperty("code").GetString()).Order(), after.Select(x => x.GetProperty("code").GetString()).Where(c => items.Any(i => i.GetProperty("code").GetString() == c)).Order());
        using (var scope = f.Services.CreateScope())
        {
            var replies = await scope.ServiceProvider.GetRequiredService<FakeGitDbContext>().Comments.AsNoTracking().Where(x => x.ReplyTo == thread.Id).ToListAsync();
            Assert.Contains(replies, r => r.Body.Contains(sha[..7]));
        }
    }

    [Fact]
    public void Inline_comments_go_only_on_lines_the_diff_shows()
    {
        var patch = "@@ -1,3 +1,4 @@\n a\n-b\n+B\n+C\n c\n@@ -20,2 +21,2 @@\n x\n+y\n\\ No newline at end of file\n";
        Assert.Equal(new[] { 1, 2, 3, 4, 21, 22 }, DiffLines.Right(patch).Order());
        Assert.Empty(DiffLines.Right(null));
    }

    [Fact]
    public void An_open_finding_is_resolved_when_the_reviewer_says_it_is_fixed_and_closed_ones_stay_as_they_are()
    {
        var pr = Guid.NewGuid();
        Finding F(string code, string status, string origin = "ai", string print = "p") => new() { Id = Guid.NewGuid(), PrId = pr, Code = code, Title = code, Status = status, Origin = origin, Fingerprint = print, CommitSha = "old", GitCommentId = "7", GitInline = true };
        var carry = typeof(FindingCarry).GetMethod("LoadAsync")!;   // loaded from the database in the app; built directly here
        var c = (FindingCarry)Activator.CreateInstance(typeof(FindingCarry), nonPublic: true)!;
        typeof(FindingCarry).GetProperty("Findings")!.SetValue(c, new List<Finding> { F("F-01", "open"), F("F-02", "open"), F("F-03", "dismissed"), F("F-04", "open", "clone", "gone"), F("F-05", "open", "clone", "still") });
        var run = new ReviewRun { Id = Guid.NewGuid(), PrId = pr, HeadSha = "new0000" };
        var kept = c.CarryInto(run, [], [new PreviousStatus("F-01", "fixed", null, null), new PreviousStatus("F-02", "still_open", "a.js", 9)], new HashSet<string> { "still" }, DateTimeOffset.UtcNow);
        Assert.Equal(["resolved", "open", "dismissed", "resolved", "open"], kept.Select(k => k.Status));
        Assert.Equal("new0000", kept[0].ResolvedSha);
        Assert.Equal(("a.js", 9), (kept[1].FilePath, kept[1].Line));
        Assert.All(kept, k => Assert.Equal("7", k.GitCommentId));   // the same Git thread
        Assert.NotNull(carry);
    }
}
