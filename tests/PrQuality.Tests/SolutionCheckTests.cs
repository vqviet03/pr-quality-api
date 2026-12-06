using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Fixes;
using PrQuality.Shared.Jobs;

namespace PrQuality.Tests;

/// <summary>
/// The agent checks a solution in place of a tester, fixes what fails, and a person approves before Git is written.
/// Each case has its own stack: a case writes to Git or changes the solution, which the others must not see.
/// </summary>
public abstract class SolutionCheckCase(ApiFactory f)
{
    protected ApiFactory F => f;
    /// <summary>The PR's "leftover debug log" finding and its AI solution, accepted.</summary>
    protected async Task<(HttpClient Owner, string PrId, string SolId)> AcceptedDebugFix()
    {
        var (owner, prId) = await Flows.Reviewed(F);
        var finding = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray()
            .First(x => x.GetProperty("title").GetString()!.StartsWith("Log debug", StringComparison.OrdinalIgnoreCase));
        var fid = finding.GetProperty("id").GetString();
        await owner.GetData($"/v1/findings/{fid}/solutions");
        var sol = (await Http.Eventually(() => owner.GetData($"/v1/findings/{fid}/solutions"), l => l.GetArrayLength() > 0 && l[0].GetProperty("status").GetString() == "Proposed"))[0];
        var solId = sol.GetProperty("id").GetString()!;
        await (await owner.Post($"/v1/solutions/{solId}/accept")).Data();
        return (owner, prId, solId);
    }

    protected static Task<JsonElement> Done(HttpClient c, string solId) =>
        Http.Eventually(() => c.GetData($"/v1/solutions/{solId}/check"), x => x.GetProperty("check").ValueKind == JsonValueKind.Object && x.GetProperty("check").GetProperty("status").GetString() != "Running", 200);

}

public sealed class SolutionCheckApprovalTests(ApiFactory f) : SolutionCheckCase(f), IClassFixture<ApiFactory>
{
    [Fact]
    public async Task The_agent_checks_only_what_the_change_affects_and_a_person_approves_before_the_commit()
    {
        var (owner, _, solId) = await AcceptedDebugFix();
        // Not checked yet: no Git write; the default for a pull request's finding is a commit on that pull request.
        var before = await owner.GetData($"/v1/solutions/{solId}");
        Assert.Equal("commit", before.GetProperty("defaultAction").GetString());
        Assert.All(before.GetProperty("publishOptions").EnumerateArray(), o => Assert.False(o.GetProperty("available").GetBoolean()));

        await (await owner.Post($"/v1/solutions/{solId}/check")).Data();
        var done = (await Done(owner, solId)).GetProperty("check");
        Assert.Equal("Passed", done.GetProperty("status").GetString());
        Assert.Equal(1, done.GetProperty("round").GetInt32());
        // The change touches the page script only: that screen is what gets tested (desktop and phone, with screenshots),
        // on the old code and on the fix; the server is not.
        var impacts = done.GetProperty("impacts").EnumerateArray().ToList();
        var ui = impacts.Single(i => i.GetProperty("kind").GetString() == "ui");
        Assert.Equal("passed", ui.GetProperty("after").GetProperty("status").GetString());
        Assert.True(ui.GetProperty("after").GetProperty("images").GetArrayLength() >= 2);
        Assert.All(impacts, i => Assert.Equal("pass", i.GetProperty("status").GetString()));
        Assert.DoesNotContain(impacts, i => i.GetProperty("kind").GetString() == "api");
        // The problem is reproduced first: the same action (creating a group) logs on the old code and not on the fix.
        Assert.True(ui.GetProperty("reproduce").GetBoolean());
        Assert.Contains("add-group", ui.GetProperty("data").GetString());
        Assert.Equal("failed", ui.GetProperty("before").GetProperty("status").GetString());
        Assert.Contains("debug group created", ui.GetProperty("before").GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(ui.GetProperty("beforeNote").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(ui.GetProperty("afterNote").GetString()));
        Assert.Equal(0, done.GetProperty("reproAttempts").GetInt32());
        // The run can be replayed: each browser step with a frame of the page (and where it acted).
        var replay = ui.GetProperty("replay").EnumerateArray().ToList();
        Assert.Contains(replay, r => r.GetProperty("side").GetString() == "after");
        Assert.All(replay, r => Assert.Contains(r.GetProperty("steps").EnumerateArray(), x => x.GetProperty("action").GetString() == "open" && x.GetProperty("frame").GetString()!.StartsWith("/v1/artifacts/")));
        // People can ask the agent while following the check; question and answer join the log.
        var asked = await (await owner.Post($"/v1/solutions/{solId}/check/ask", new { text = "Bản sửa có ảnh hưởng màn hình điện thoại không? Vẽ minh họa giúp tôi." })).Data();
        Assert.Contains("```html-visual", asked.GetProperty("answer").GetString());
        done = (await owner.GetData($"/v1/solutions/{solId}/check")).GetProperty("check");
        Assert.Contains(done.GetProperty("log").EnumerateArray(), l => l.GetProperty("kind").GetString() == "user");
        Assert.Contains(done.GetProperty("log").EnumerateArray(), l => l.GetProperty("kind").GetString() == "agent");
        // Every step is logged with a short caption for the live view.
        var log = done.GetProperty("log").EnumerateArray().ToList();
        Assert.Contains(log, l => l.GetProperty("kind").GetString() == "impact");
        Assert.All(log.Where(l => l.GetProperty("caption").ValueKind == JsonValueKind.String), l => Assert.True(l.GetProperty("caption").GetString()!.Length <= 120));

        // Passed but not approved: still locked; a person approves, then the commit goes to Git.
        var locked = await owner.GetData($"/v1/solutions/{solId}");
        Assert.Contains(locked.GetProperty("publishOptions").EnumerateArray(), o => o.GetProperty("action").GetString() == "commit" && o.GetProperty("reason").GetString()!.Contains("Cần duyệt"));
        await (await owner.Post($"/v1/solutions/{solId}/check/approve")).Data();
        var open = await owner.GetData($"/v1/solutions/{solId}");
        Assert.Contains(open.GetProperty("publishOptions").EnumerateArray(), o => o.GetProperty("action").GetString() == "commit" && o.GetProperty("available").GetBoolean());
        var hash = open.GetProperty("drafts")[0].GetProperty("patchHash").GetString();
        var ap = (await (await owner.Post($"/v1/solutions/{solId}/publish-approval", new { action = "commit", patchHash = hash })).Data()).GetProperty("approvalId").GetString();
        var written = await (await owner.Post($"/v1/solutions/{solId}/publish", new { approvalId = ap })).Data();
        Assert.Equal("Done", written.GetProperty("status").GetString());
    }
}

public sealed class SolutionCheckStalePublishTests(ApiFactory f) : SolutionCheckCase(f), IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_git_approval_cannot_write_after_a_new_draft()
    {
        var (owner, _, id) = await AcceptedDebugFix();
        await Flows.CheckAndApprove(owner, id);
        var draft = (await owner.GetData($"/v1/solutions/{id}")).GetProperty("drafts")[0];
        var approval = await (await owner.Post($"/v1/solutions/{id}/publish-approval", new
        {
            action = "commit", patchHash = draft.GetProperty("patchHash").GetString(),
        })).Data();
        var file = draft.GetProperty("files")[0];
        await (await owner.Post($"/v1/solutions/{id}/drafts", new
        {
            changes = new[] { new { path = file.GetProperty("path").GetString(), after = file.GetProperty("after").GetString() + "\n// updated draft" } },
        })).Data();
        var response = await owner.Post($"/v1/solutions/{id}/publish", new
        {
            approvalId = approval.GetProperty("approvalId").GetString(),
        });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty((await owner.GetData($"/v1/solutions/{id}")).GetProperty("operations").EnumerateArray());
    }
}

public sealed class SolutionCheckSelfFixTests(ApiFactory f) : SolutionCheckCase(f), IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_fix_that_breaks_a_screen_is_caught_and_fixed_by_the_agent_in_another_round()
    {
        var (owner, _, solId) = await AcceptedDebugFix();
        // A developer's edit logs to the browser console on the page: the fix now breaks a screen.
        var current = (await owner.GetData($"/v1/solutions/{solId}")).GetProperty("drafts")[0];
        // The pull request's own page script (the demo repository's PR version).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PrQuality.sln"))) dir = dir.Parent;
        var app = dir is null ? null : await File.ReadAllTextAsync(Path.Combine(dir.FullName, "src/PrQuality.Api/DemoRepo/pr/public/app.js"));
        Assert.NotNull(app);
        await (await owner.Post($"/v1/solutions/{solId}/drafts", new { changes = new[] { new { path = "public/app.js", after = "console.log('debug: page loaded');\n" + app } } })).Data();
        await (await owner.Post($"/v1/solutions/{solId}/accept")).Data();
        await (await owner.Post($"/v1/solutions/{solId}/check")).Data();
        var done = (await Done(owner, solId)).GetProperty("check");
        Assert.True(done.GetProperty("status").GetString() == "Passed", done.GetProperty("log").ToString());
        Assert.Equal(2, done.GetProperty("round").GetInt32());
        var log = done.GetProperty("log").EnumerateArray().ToList();
        Assert.Contains(log, l => l.GetProperty("kind").GetString() == "verdict" && l.GetProperty("text").GetString()!.Contains("Không đạt"));
        Assert.Contains(log, l => l.GetProperty("kind").GetString() == "fix");
        // The screen was looked at on desktop and phone, with screenshots before and after.
        var ui = done.GetProperty("impacts").EnumerateArray().First(i => i.GetProperty("kind").GetString() == "ui");
        Assert.True(ui.GetProperty("after").GetProperty("images").GetArrayLength() >= 2);
        Assert.True(ui.GetProperty("before").GetProperty("images").GetArrayLength() >= 2);
        // The agent's fix is a new draft version, without the console log.
        var sol = await owner.GetData($"/v1/solutions/{solId}");
        var latest = sol.GetProperty("drafts")[0];
        Assert.Equal(done.GetProperty("draftVersion").GetInt32(), latest.GetProperty("version").GetInt32());
        Assert.Equal("check", latest.GetProperty("origin").GetString());
        Assert.DoesNotContain(latest.GetProperty("files").EnumerateArray(), x => (x.GetProperty("after").GetString() ?? "").Contains("console.log("));
        Assert.True(latest.GetProperty("version").GetInt32() > current.GetProperty("version").GetInt32() + 1);
    }
}

public sealed class SolutionCheckLatentTests(ApiFactory f) : SolutionCheckCase(f), IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Latent_problems_found_before_writing_start_the_solution_over_with_an_additional_fix()
    {
        var (owner, _, solId) = await AcceptedDebugFix();
        var draft = (await owner.GetData($"/v1/solutions/{solId}")).GetProperty("drafts")[0].GetProperty("files")[0];
        var path = draft.GetProperty("path").GetString();
        await (await owner.Post($"/v1/solutions/{solId}/drafts", new { changes = new[] { new { path, after = draft.GetProperty("after").GetString() + "\n// TODO: handle empty groups\n" } } })).Data();
        await (await owner.Post($"/v1/solutions/{solId}/accept")).Data();
        await Flows.CheckAndApprove(owner, solId);
        var latent = await (await owner.Post($"/v1/solutions/{solId}/latent")).Data();
        Assert.Contains(latent.GetProperty("issues").EnumerateArray(), i => i.GetProperty("title").GetString()!.Contains("TODO"));
        Assert.NotEqual(JsonValueKind.Null, (await owner.GetData($"/v1/solutions/{solId}/check")).GetProperty("check").GetProperty("latent").ValueKind);

        var versionBefore = (await owner.GetData($"/v1/solutions/{solId}")).GetProperty("drafts")[0].GetProperty("version").GetInt32();
        await (await owner.Post($"/v1/solutions/{solId}/rework", new { note = "Bỏ ghi chú TODO" })).Data();
        var again = await Http.Eventually(() => owner.GetData($"/v1/solutions/{solId}"), s => s.GetProperty("solution").GetProperty("status").GetString() == "Proposed", 60);
        // From the start: a new draft that has to be accepted (and checked) again before any Git write.
        Assert.Equal(JsonValueKind.Null, again.GetProperty("solution").GetProperty("accepted").ValueKind);
        Assert.True(again.GetProperty("drafts")[0].GetProperty("version").GetInt32() > versionBefore);
        Assert.All(again.GetProperty("publishOptions").EnumerateArray(), o => Assert.False(o.GetProperty("available").GetBoolean()));
    }
}

public sealed class SolutionCheckStopTests(ApiFactory f) : SolutionCheckCase(f), IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Stopping_a_check_cancels_its_runs_and_leaves_other_pr_work_queued()
    {
        var (owner, prId, id) = await AcceptedDebugFix();
        using var scope = F.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FixesDbContext>();
        var execution = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var jobs = scope.ServiceProvider.GetRequiredService<JobQueue>();
        var solution = await db.Solutions.SingleAsync(s => s.Id == Guid.Parse(id));
        var check = new SolutionCheck { Id = Guid.NewGuid(), OrgId = solution.OrgId, SolutionId = solution.Id, DraftVersion = solution.CurrentVersion };
        var future = DateTimeOffset.UtcNow.AddMinutes(20);
        var (worker, _) = await jobs.EnqueueAsync(solution.OrgId, SolutionCheckHandler.JobKind,
            new SolutionCheckPayload { CheckId = check.Id }, $"{SolutionCheckHandler.JobKind}:{check.Id}", $"fix-check:{check.Id}", future);
        var run = new Run { Id = Guid.NewGuid(), OrgId = solution.OrgId, RepoId = solution.RepoId, PrId = solution.PrId };
        var prGroup = $"pr:{prId}";
        var (runJob, _) = await jobs.EnqueueAsync(solution.OrgId, "run.verify", new RunPayload { RunId = run.Id }, $"{run.Id}", prGroup, future);
        var (other, _) = await jobs.EnqueueAsync(solution.OrgId, "run.verify", new RunPayload(), $"{Guid.NewGuid()}", prGroup, future);
        run.JobId = runJob.Id;
        check.BeforeRunId = run.Id;
        execution.Runs.Add(run);
        db.Checks.Add(check);
        await execution.SaveChangesAsync();
        await db.SaveChangesAsync();

        var response = await (await owner.Post($"/v1/solutions/{id}/check/stop")).Data();
        Assert.Equal("Stopped", response.GetProperty("status").GetString());
        Assert.Equal(JobStatus.Cancelled, (await jobs.GetAsync(worker.Id, default))?.Status);
        Assert.Equal(JobStatus.Cancelled, (await jobs.GetAsync(runJob.Id, default))?.Status);
        Assert.Equal(JobStatus.Queued, (await jobs.GetAsync(other.Id, default))?.Status);
        Assert.Equal("Cancelled", (await execution.Runs.AsNoTracking().SingleAsync(r => r.Id == run.Id)).Status);
    }
}

public sealed class SolutionCheckWithoutRunnerTests(ApiFactory f) : SolutionCheckCase(f), IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_static_verdict_cannot_be_approved_as_a_runtime_pass()
    {
        var (owner, prId, id) = await AcceptedDebugFix();
        using (var scope = F.Services.CreateScope())
        {
            var projects = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
            var pull = await projects.Pulls.Where(p => p.Id == Guid.Parse(prId)).Select(p => new { p.RepoId, p.HeadSha }).SingleAsync();
            var repo = pull.RepoId;
            await projects.Runtimes.Where(r => r.RepoId == repo).ExecuteUpdateAsync(u => u.SetProperty(r => r.ConfigJson, "{}"));
            var execution = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
            await execution.Environments.Where(e => e.RepoId == repo).ExecuteDeleteAsync();
            var org = await projects.Repos.Where(r => r.Id == repo).Select(r => r.OrgId).SingleAsync();
            execution.Environments.Add(new RunboxEnvironment { RepoId = repo, OrgId = org, Status = "failed" });
            await execution.SaveChangesAsync();
            var jobs = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
            var now = DateTimeOffset.UtcNow;
            jobs.Jobs.Add(new Job
            {
                Id = Guid.NewGuid(), OrgId = org, Kind = RunboxSetupHandler.JobKind, Status = JobStatus.Failed,
                IdempotencyKey = $"{RunboxSetupHandler.JobKind}:{repo}:auto:{pull.HeadSha}",
                CreatedAt = now, UpdatedAt = now, RunAfter = now,
            });
            await jobs.SaveChangesAsync();
        }
        await (await owner.Post($"/v1/solutions/{id}/check")).Data();
        var done = (await Done(owner, id)).GetProperty("check");
        Assert.Equal("Unverified", done.GetProperty("status").GetString());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await owner.Post($"/v1/solutions/{id}/check/approve")).StatusCode);
    }
}

public sealed class SolutionCheckTrustTests(ApiFactory f) : SolutionCheckCase(f), IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Trusting_the_ai_approves_a_passed_check_but_the_git_write_still_needs_confirming()
    {
        var (owner, _, solId) = await AcceptedDebugFix();
        await (await owner.Put("/v1/fix-settings", new { trustAi = true })).Data();
        try
        {
            Assert.True((await owner.GetData("/v1/fix-settings")).GetProperty("trustAi").GetBoolean());
            await (await owner.Post($"/v1/solutions/{solId}/check")).Data();
            var done = (await Done(owner, solId)).GetProperty("check");
            Assert.Equal("Passed", done.GetProperty("status").GetString());
            Assert.True(done.GetProperty("approved").GetProperty("byTrust").GetBoolean());
            var sol = await owner.GetData($"/v1/solutions/{solId}");
            Assert.Contains(sol.GetProperty("publishOptions").EnumerateArray(), o => o.GetProperty("action").GetString() == "commit" && o.GetProperty("available").GetBoolean());
            Assert.Empty(sol.GetProperty("operations").EnumerateArray());   // nothing written until confirmed
        }
        finally { await owner.Put("/v1/fix-settings", new { trustAi = false }); }
    }
}

public sealed class SolutionCheckReproductionTests(ApiFactory f) : SolutionCheckCase(f), IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_problem_the_old_code_does_not_show_is_tried_again_then_reported_as_not_reproduced()
    {
        var (owner, _, solId) = await AcceptedDebugFix();
        // A draft that only restyles the page: opening it on the old code shows no problem, so the fix proves nothing.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PrQuality.sln"))) dir = dir.Parent;
        var app = await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "src/PrQuality.Api/DemoRepo/pr/public/app.js"));
        await (await owner.Post($"/v1/solutions/{solId}/drafts", new { changes = new[] { new { path = "public/app.js", after = app }, new { path = "public/styles.css", after = "body { margin: 0; }\n" } } })).Data();
        await (await owner.Post($"/v1/solutions/{solId}/accept")).Data();
        await (await owner.Post($"/v1/solutions/{solId}/check")).Data();
        var done = (await Done(owner, solId)).GetProperty("check");
        Assert.True(done.GetProperty("status").GetString() == "NotReproduced", done.GetProperty("log").ToString());
        Assert.Equal(3, done.GetProperty("reproAttempts").GetInt32());
        var log = done.GetProperty("log").EnumerateArray().ToList();
        Assert.Equal(3, log.Count(l => l.GetProperty("kind").GetString() == "repro_failed"));
        Assert.Equal(2, log.Count(l => l.GetProperty("kind").GetString() == "repro_retry"));
        Assert.Contains("Đã thử", done.GetProperty("summary").GetString());
        // Not proven, so it cannot be approved or written to Git.
        var sol = await owner.GetData($"/v1/solutions/{solId}");
        Assert.All(sol.GetProperty("publishOptions").EnumerateArray(), o => Assert.False(o.GetProperty("available").GetBoolean()));
    }
}
