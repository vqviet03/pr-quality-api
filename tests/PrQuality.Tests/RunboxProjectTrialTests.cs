using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Projects;
using PrQuality.Projects.Git;

namespace PrQuality.Tests;

public sealed class RunboxProjectTrialTests(ConfiguredRunnerFactory f) : IClassFixture<ConfiguredRunnerFactory>
{
    [Fact]
    public async Task Runbox_opens_only_for_a_ui_reproduced_finding_or_its_solution()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var (repo, _) = await DefaultBranchAsync();
        // The whole project, a branch or a whole pull request is no longer run.
        Assert.Equal("runbox_scope", await (await owner.Post("/v1/runbox", new { repoId = repo, dataMode = "mock" })).ErrorCode());
        Assert.Equal("runbox_scope", await (await owner.Post("/v1/runbox", new { prId })).ErrorCode());
        Assert.False((await owner.GetData($"/v1/projects/{repo}")).GetProperty("runboxTrial").GetBoolean());

        // A finding not reproduced on screen gets no Runbox; one reproduced with a screenshot does.
        using (var scope = f.Services.CreateScope())
        {
            var review = scope.ServiceProvider.GetRequiredService<PrQuality.Review.ReviewDbContext>();
            var pr = Guid.Parse(prId);
            await review.Findings.Where(x => x.PrId == pr).ExecuteUpdateAsync(u => u.SetProperty(x => x.EvidenceJson, "[]"));
            var other = await review.Findings.Where(x => x.PrId == pr).OrderByDescending(x => x.Code).Select(x => x.Id).FirstAsync();
            Assert.Equal("runbox_scope", await (await owner.Post("/v1/runbox", new { prId, findingId = other })).ErrorCode());
        }
        var findingId = await Flows.UiFinding(f, prId);
        var eligible = (await owner.GetData($"/v1/runbox/eligible?prId={prId}")).GetProperty("findingIds").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal([findingId], eligible);
        var opened = await (await owner.Post("/v1/runbox", new { prId, findingId, dataMode = "mock" })).Data();
        var id = opened.GetProperty("id").GetString()!;
        Assert.Equal(findingId, opened.GetProperty("findingId").GetString());
        await owner.Post($"/v1/runbox/{id}/stop");
    }

    [Fact]
    public async Task Configured_trial_pauses_twice_and_resumes_without_revealing_supplied_values()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var findingId = await Flows.UiFinding(f, prId);
        using var scope = f.Services.CreateScope();
        var sha = (await scope.ServiceProvider.GetRequiredService<ProjectsDbContext>().Pulls.SingleAsync(p => p.Id == Guid.Parse(prId))).HeadSha;
        var git = scope.ServiceProvider.GetRequiredService<FakeGitDbContext>();
        var saved = await git.Commits.SingleAsync(c => c.Sha == sha);
        var original = saved.FilesJson;
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(original)!;
        files[".env.example"] = "TRIAL_SECRET=\n";
        files["server.js"] = """
            if (!process.env.TRIAL_SECRET) throw new Error('Missing environment variable TRIAL_SECRET');
            console.log(process.env.TRIAL_SECRET);
            if (!process.env.EXTRA_SECRET) throw new Error('Missing environment variable EXTRA_SECRET');
            require('node:http').createServer((_, res) => res.end('ready')).listen(process.env.PORT);
            """;
        saved.FilesJson = JsonSerializer.Serialize(files);
        await git.SaveChangesAsync();
        try
        {
            var rejected = await owner.Post("/v1/runbox", new { prId, findingId, dataMode = "configured" });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            var opened = await (await owner.Post("/v1/runbox", new { prId, findingId, dataMode = "configured", confirm = true })).Data();
            var id = opened.GetProperty("id").GetString()!;
            using var beat = KeepOpen(owner, id);
            try
            {
                await WaitForInput(owner, id, "TRIAL_SECRET");
                const string firstSecret = "fixture-first-secret-123";
                await (await owner.Post($"/v1/runbox/{id}/inputs", new { values = new Dictionary<string, string> { ["TRIAL_SECRET"] = firstSecret } })).Data();
                await WaitForInput(owner, id, "EXTRA_SECRET");
                await (await owner.Post($"/v1/runbox/{id}/inputs", new { values = new Dictionary<string, string> { ["EXTRA_SECRET"] = "fixture-second-secret-456" } })).Data();
                await WaitFor(owner, id, "Ready");
                var events = await owner.GetData($"/v1/runbox/{id}/events/history?after=0");
                Assert.DoesNotContain(firstSecret, events.GetRawText());
                Assert.Equal(HttpStatusCode.Conflict, (await owner.Post($"/v1/runbox/{id}/terminal", new { command = "true" })).StatusCode);
                Assert.Equal("ready", await owner.GetStringAsync($"/v1/runbox/{id}/preview/health"));
            }
            finally { beat.Cancel(); await owner.Post($"/v1/runbox/{id}/stop"); }
        }
        finally
        {
            saved.FilesJson = original;
            await git.SaveChangesAsync();
        }
    }

    private async Task<(Guid Repo, string Commit)> DefaultBranchAsync()
    {
        using var scope = f.Services.CreateScope();
        var repo = await scope.ServiceProvider.GetRequiredService<ProjectsDbContext>().Repos.SingleAsync(r => r.Name == "question-bank");
        var git = scope.ServiceProvider.GetRequiredService<FakeGitDbContext>();
        var fake = await git.Repos.SingleAsync(r => r.FullName == "ees-edu/question-bank");
        var sha = await git.Refs.Where(r => r.RepoId == fake.Id && r.Branch == repo.DefaultBranch).Select(r => r.Sha).SingleAsync();
        return (repo.Id, sha);
    }

    private static CancellationTokenSource KeepOpen(HttpClient owner, string id)
    {
        var token = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try { while (await interval.WaitForNextTickAsync(token.Token)) await owner.Post($"/v1/runbox/{id}/heartbeat"); }
            catch (OperationCanceledException) { }
        });
        return token;
    }

    private static Task<JsonElement> WaitFor(HttpClient owner, string id, string status) =>
        Http.Eventually(async () => (await owner.GetData($"/v1/runbox/{id}")).GetProperty("session"),
            session => session.GetProperty("status").GetString() == status, 45);

    private static Task<JsonElement> WaitForInput(HttpClient owner, string id, string name) =>
        Http.Eventually(() => owner.GetData($"/v1/runbox/{id}/events/history?after=0"), events => events.EnumerateArray().Any(e =>
            e.GetProperty("type").GetString() == "env.inputs_required" &&
            JsonSerializer.Deserialize<JsonElement>(e.GetProperty("payload").GetString()!).GetProperty("fields").EnumerateArray().Any(field => field.GetProperty("name").GetString() == name)), 45);
}
