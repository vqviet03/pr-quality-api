using PrQuality.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json;

namespace PrQuality.Tests;

public sealed class RunboxFixTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static async Task<List<JsonElement>> Events(HttpClient c, string id, long after = 0) =>
        (await c.GetData($"/v1/runbox/{id}/events/history?after={after}")).EnumerateArray().ToList();

    [Fact]
    public async Task Runbox_is_owner_only_applies_hot_and_restart_changes_replays_events_and_cleans_up()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var reader = await f.LoginAsync("an-pham");     // read-only on the repository
        var colleague = await f.LoginAsync("linh-nguyen"); // may run Runbox on the repository
        var session = await (await owner.Post("/v1/runbox", new { prId, findingId = await Flows.UiFinding(f, prId) })).Data();
        var id = session.GetProperty("id").GetString()!;
        Assert.InRange(session.GetProperty("remainingSeconds").GetInt32(), 29 * 60, 30 * 60);   // stops after 30 minutes without activity
        using var beat = new CancellationTokenSource();
        _ = Task.Run(async () => { while (!beat.IsCancellationRequested) { try { await owner.Post($"/v1/runbox/{id}/heartbeat"); await Task.Delay(2000, beat.Token); } catch { } } });
        await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"), s => s.GetProperty("session").GetProperty("status").GetString() == "Ready", 60);

        // Someone who cannot run Runbox on the repository cannot see, drive or preview the session; a colleague who can may join it.
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/v1/runbox/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/v1/runbox/{id}/preview/exercises/new")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.Post($"/v1/runbox/{id}/terminal", new { command = "ls" })).StatusCode);
        Assert.True((await colleague.GetAsync($"/v1/runbox/{id}")).IsSuccessStatusCode);
        var html = await owner.GetStringAsync($"/v1/runbox/{id}/preview/exercises/new");
        Assert.Contains($"<base href=\"/v1/runbox/{id}/preview/exercises/\">", html);

        // HTTP tool only reaches the session's own app.
        Assert.Equal("target_not_allowed", await (await owner.Post($"/v1/runbox/{id}/http", new { method = "GET", path = "http://169.254.169.254/" })).ErrorCode());
        var created = await (await owner.Post($"/v1/runbox/{id}/http", new { method = "POST", path = "/api/groups", body = "{\"title\":\"Đọc hiểu\"}" })).Data();
        Assert.Equal(201, created.GetProperty("response").GetProperty("status").GetInt32());

        // Terminal runs isolated: unprivileged and without network.
        await owner.Post($"/v1/runbox/{id}/terminal", new { command = "id -u; curl -sS -m 2 https://example.com >/dev/null && echo NET || echo NONET" });
        var term = await Http.Eventually(() => Events(owner, id), e => e.Any(x => x.GetProperty("type").GetString() == "terminal.exit"));
        var output = string.Join("\n", term.Where(x => x.GetProperty("type").GetString() == "terminal.output").Select(x => JsonDocument.Parse(x.GetProperty("payload").GetString()!).RootElement.GetProperty("text").GetString()));
        if (Environment.UserName == "root") { Assert.Contains("NONET", output); Assert.DoesNotContain("\n0\n", "\n" + output + "\n"); }

        var lastSeq = term.Max(x => x.GetProperty("seq").GetInt64());

        // Chat → CSS fix → hot reload (version 2); mock → restart (version 3) with readiness.
        // The request returns at once; the answer streams on the chat channel and the change appears when it is done.
        var sent = await owner.Post($"/v1/runbox/{id}/chat", new { text = "Sửa nút Thêm nhóm bị cắt ở 390 px" });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, sent.StatusCode);
        var accepted = await sent.Data();
        Assert.Equal("answering", accepted.GetProperty("status").GetString());
        var msgId = accepted.GetProperty("messageId").GetString();
        var chat = await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}/events/history?after={lastSeq}"),
            h => h.EnumerateArray().Any(x => x.GetProperty("type").GetString() == "chat.agent_done"));
        var forMsg = chat.EnumerateArray().Where(x => x.GetProperty("payload").GetString()!.Contains(msgId!)).Select(x => x.GetProperty("type").GetString()).ToList();
        Assert.True(forMsg.Count(t => t == "chat.agent_delta") > 1, "reply should stream in several parts");
        Assert.True(forMsg.IndexOf("chat.agent_done") > forMsg.LastIndexOf("chat.agent_delta"));
        Assert.DoesNotContain(chat.EnumerateArray(), x => x.GetProperty("payload").GetString()!.Contains("<<<PROPOSAL>>>"));
        var changes = (await owner.GetData($"/v1/runbox/{id}/changes")).EnumerateArray().ToList();
        var css = changes.Last();
        Assert.Equal("code", css.GetProperty("kind").GetString());
        var hot = await (await owner.Post($"/v1/runbox/{id}/changes/{css.GetProperty("id").GetString()}/apply")).Data();
        Assert.Equal("hot", hot.GetProperty("mode").GetString());
        Assert.Equal(2, hot.GetProperty("version").GetInt32());

        await owner.Post($"/v1/runbox/{id}/chat", new { text = "Thêm mock danh sách rỗng" });
        var mock = (await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}/changes"), c => c.GetArrayLength() >= 2)).EnumerateArray().Last();
        var restart = await (await owner.Post($"/v1/runbox/{id}/changes/{mock.GetProperty("id").GetString()}/apply")).Data();
        Assert.Equal("restart", restart.GetProperty("mode").GetString());
        var list = await (await owner.Post($"/v1/runbox/{id}/http", new { method = "GET", path = "/api/groups" })).Data();
        Assert.Equal(3, list.GetProperty("version").GetInt32());
        Assert.Equal("[]", list.GetProperty("response").GetProperty("body").GetString());

        // Revert puts the previous file back (new version), and the automatic rerun reports per version.
        var reverted = await (await owner.Post($"/v1/runbox/{id}/changes/{mock.GetProperty("id").GetString()}/revert")).Data();
        Assert.Equal(4, reverted.GetProperty("version").GetInt32());
        var rerun = await Http.Eventually(() => Events(owner, id, lastSeq), e => e.Count(x => x.GetProperty("type").GetString() == "scenario.finished" && x.GetProperty("version").GetInt32() >= 3) >= 3, 120);

        // Reconnect: everything after the last seen seq is replayed once, in order, with three separate channels.
        var replay = await Events(owner, id, lastSeq);
        Assert.Equal(replay.Select(e => e.GetProperty("seq").GetInt64()).Distinct().Count(), replay.Count);
        Assert.True(replay.Select(e => e.GetProperty("seq").GetInt64()).SequenceEqual(replay.Select(e => e.GetProperty("seq").GetInt64()).Order()));
        Assert.Equal(lastSeq + 1, replay[0].GetProperty("seq").GetInt64());
        Assert.Equal(new[] { "activity", "chat", "env" }, replay.Select(e => e.GetProperty("channel").GetString()).Distinct().Order().ToArray());
        var v3 = rerun.First(x => x.GetProperty("type").GetString() == "scenario.finished" && x.GetProperty("version").GetInt32() == 3 && x.GetProperty("payload").GetString()!.Contains("390"));
        Assert.Contains("\"passed\"", v3.GetProperty("payload").GetString());

        await owner.Post($"/v1/runbox/{id}/stop");
        Assert.Equal(HttpStatusCode.Gone, (await owner.GetAsync($"/v1/runbox/{id}/preview/")).StatusCode);
        Assert.Equal("session_ended", await (await owner.Post($"/v1/runbox/{id}/terminal", new { command = "ls" })).ErrorCode());
        Assert.False(Directory.Exists(Path.Combine(f.Root, "runner", $"rb-{Guid.Parse(id):N}")));
    }

    [Fact]
    public async Task Runbox_ends_when_nobody_opens_it()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var id = (await (await owner.Post("/v1/runbox", new { prId, findingId = await Flows.UiFinding(f, prId) })).Data()).GetProperty("id").GetString()!;
        var ended = await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"), s => s.GetProperty("session").GetProperty("status").GetString() == "Ended", 40);
        Assert.Equal("left", ended.GetProperty("session").GetProperty("endReason").GetString());
    }

    [Fact]
    public async Task Runbox_keeps_running_while_any_view_is_open_and_stops_when_the_last_one_leaves()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var colleague = await f.LoginAsync("linh-nguyen");
        var id = (await (await owner.Post("/v1/runbox", new { prId, findingId = await Flows.UiFinding(f, prId) })).Data()).GetProperty("id").GetString()!;
        using var beat = new CancellationTokenSource();
        var views = new System.Collections.Concurrent.ConcurrentDictionary<string, HttpClient>(new Dictionary<string, HttpClient> { ["tab-1"] = owner, ["tab-2"] = owner, ["other-person"] = colleague });
        _ = Task.Run(async () =>
        {
            while (!beat.IsCancellationRequested)
            {
                foreach (var (view, c) in views) { try { await c.Post($"/v1/runbox/{id}/heartbeat?viewer={view}"); } catch { } }
                try { await Task.Delay(1000, beat.Token); } catch { }
            }
        });
        async Task Leave(string view) { views.TryRemove(view, out var c); await c!.Post($"/v1/runbox/{id}/close?viewer={view}"); }
        string Status(System.Text.Json.JsonElement s) => s.GetProperty("session").GetProperty("status").GetString()!;
        await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"), s => Status(s) == "Ready", 60);

        // One tab closes, then the owner's other tab: the colleague still has the session open, so it keeps running.
        await Leave("tab-1");
        await Leave("tab-2");
        await Task.Delay(5000);
        Assert.Equal("Ready", Status(await owner.GetData($"/v1/runbox/{id}")));
        // The last view leaves: the session stops shortly after.
        await Leave("other-person");
        var ended = await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"), s => Status(s) == "Ended", 30);
        beat.Cancel();
        Assert.Equal("left", ended.GetProperty("session").GetProperty("endReason").GetString());
    }

    [Fact]
    public void Runbox_keeps_the_preview_after_five_minutes_away_by_default()
    {
        var options = RunboxOptions.Of(new Microsoft.Extensions.Configuration.ConfigurationManager());
        var t0 = DateTimeOffset.UtcNow;
        var live = new RunboxLive();
        var id = Guid.NewGuid();
        live.Seen(id, "safari", t0);
        live.Left(id, "safari", t0);
        var presence = live.PresenceOf(id, t0);
        Assert.Null(RunboxLive.Decide(presence, t0.AddMinutes(5), options));
        live.Seen(id, "safari", t0.AddMinutes(5));
        Assert.Null(RunboxLive.Decide(presence, t0.AddMinutes(11), options));
    }

    [Fact]
    public void Runbox_stops_after_thirty_minutes_without_activity_even_with_a_tab_open()
    {
        var o = new RunboxOptions.Lifecycle(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(90));
        var t0 = DateTimeOffset.UtcNow;
        var p = new RunboxLive.Presence(t0);
        p.Viewers["tab"] = t0.AddMinutes(31); p.EverViewed = true;   // the tab still reports, but nobody did anything
        Assert.Null(RunboxLive.Decide(p, t0.AddMinutes(29), o));
        Assert.Equal("idle", RunboxLive.Decide(p, t0.AddMinutes(31), o));
        p.LastActivity = t0.AddMinutes(30);   // a click in the preview, a chat message…
        Assert.Null(RunboxLive.Decide(p, t0.AddMinutes(31), o));
    }

    [Fact]
    public async Task Ai_suggestion_is_a_shared_thread_accepted_then_verified_and_published_once_with_edited_git_texts()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var reader = await f.LoginAsync("an-pham");
        var high = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().First(x => x.GetProperty("severity").GetString() == "high");
        // The first view creates option A at once; the AI fills it in the background.
        var optionA = (await owner.GetData($"/v1/findings/{high.GetProperty("id").GetString()}/solutions"))[0];
        Assert.Contains(optionA.GetProperty("status").GetString(), new[] { "Proposing", "Proposed" });
        var sol = (await Http.Eventually(() => owner.GetData($"/v1/findings/{high.GetProperty("id").GetString()}/solutions"),
            l => l[0].GetProperty("status").GetString() == "Proposed"))[0];
        var solId = sol.GetProperty("id").GetString()!;
        Assert.Equal("A", sol.GetProperty("label").GetString());
        Assert.True(sol.GetProperty("recommended").GetBoolean());

        // The PR diff marks the flagged code blocks and explains each one.
        var diff = await owner.GetData($"/v1/pulls/{prId}/diff");
        var notes = diff.GetProperty("files").EnumerateArray().SelectMany(x => x.GetProperty("annotations").EnumerateArray()).ToList();
        Assert.Contains(notes, n => n.GetProperty("findingId").GetString() == high.GetProperty("id").GetString() || n.GetProperty("message").GetString()!.Length > 0);
        Assert.All(notes, n => Assert.True(n.GetProperty("endLine").GetInt32() >= n.GetProperty("line").GetInt32()));

        // Nobody asked for option A: it is an AI suggestion, visible to every reader of the repository with its code.
        Assert.Equal("ai", sol.GetProperty("author").GetProperty("kind").GetString());
        Assert.True(sol.GetProperty("draft").GetProperty("files").GetArrayLength() > 0);
        var hash = (await owner.GetData($"/v1/solutions/{solId}")).GetProperty("drafts")[0].GetProperty("patchHash").GetString();
        // Not accepted yet: nothing can be written to Git.
        Assert.Equal("action_locked", await (await owner.Post($"/v1/solutions/{solId}/publish-approval", new { action = "commit", patchHash = hash })).ErrorCode());
        // A read-only developer can follow and discuss, but not accept or edit code.
        await (await reader.Post($"/v1/solutions/{solId}/comments", new { body = "Có ảnh hưởng tới màn hình hẹp không?" })).Data();
        Assert.Equal("action_denied", await (await reader.Post($"/v1/solutions/{solId}/accept")).ErrorCode());
        Assert.Equal("action_denied", await (await reader.Post($"/v1/solutions/{solId}/drafts", new { changes = new[] { new { path = "x.js", after = "1" } } })).ErrorCode());
        Assert.Contains((await reader.GetData($"/v1/pulls/{prId}/solutions")).EnumerateArray(), x => x.GetProperty("id").GetString() == solId && x.GetProperty("comments").GetInt32() == 1);

        await (await owner.Post($"/v1/solutions/{solId}/accept")).Data();
        var accepted = await owner.GetData($"/v1/solutions/{solId}");
        Assert.Equal("Minh Trần", accepted.GetProperty("solution").GetProperty("accepted").GetProperty("name").GetString());
        Assert.Contains(accepted.GetProperty("thread").EnumerateArray(), c => c.GetProperty("kind").GetString() == "event");
        // A solution never leaves its repository.
        Assert.Equal("invalid_path", await (await owner.Post($"/v1/solutions/{solId}/drafts", new { changes = new[] { new { path = "../other/x.js", after = "1" } } })).ErrorCode());
        Assert.Equal("invalid_path", await (await owner.Post($"/v1/solutions/{solId}/drafts", new { changes = new[] { new { path = ".git/config", after = "1" } } })).ErrorCode());
        Assert.Equal("invalid_branch", await (await owner.Put($"/v1/solutions/{solId}/git", new { branch = "../main" })).ErrorCode());
        // Git texts: AI or template defaults, editable.
        Assert.False(string.IsNullOrEmpty(accepted.GetProperty("git").GetProperty("commitMessage").GetString()));
        await (await owner.Put($"/v1/solutions/{solId}/git", new { branch = "fix/toolbar-wrap", commitMessage = "fix(ui): wrap the toolbar on narrow screens", prTitle = "Wrap toolbar", prBody = "Body" })).Data();
        Assert.Equal("fix/toolbar-wrap", (await owner.GetData($"/v1/solutions/{solId}")).GetProperty("git").GetProperty("branch").GetString());
        await (await owner.Post($"/v1/solutions/{solId}/verify")).Data();
        var verified = await Http.Eventually(() => owner.GetData($"/v1/solutions/{solId}"), s => s.GetProperty("solution").GetProperty("status").GetString() is "Verified" or "VerifyFailed", 150);
        Assert.Equal("Verified", verified.GetProperty("solution").GetProperty("status").GetString());
        var before = verified.GetProperty("runs").EnumerateArray().First(r => r.GetProperty("versionLabel").GetString()!.Length == 7);
        Assert.Contains(before.GetProperty("results").EnumerateArray(), r => r.GetProperty("status").GetString() == "failed");
        Assert.Contains(verified.GetProperty("publishOptions").EnumerateArray(), o => o.GetProperty("action").GetString() == "amend" && !o.GetProperty("available").GetBoolean());

        // The agent checks the draft and a person approves its result before anything is written to Git.
        Assert.Contains(verified.GetProperty("publishOptions").EnumerateArray(), o => o.GetProperty("action").GetString() == "commit" && o.GetProperty("reason").GetString()!.Contains("agent kiểm tra"));
        await Flows.CheckAndApprove(owner, solId);
        // Approval is bound to base commit: a new commit on the branch blocks the write and keeps the draft.
        var ap = (await (await owner.Post($"/v1/solutions/{solId}/publish-approval", new { action = "commit", patchHash = hash })).Data()).GetProperty("approvalId").GetString();
        await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "feature/question-group", files = new Dictionary<string, string?> { ["README.md"] = "moved\n" }, message = "moved" });
        Assert.Equal("base_changed", await (await owner.Post($"/v1/solutions/{solId}/publish", new { approvalId = ap })).ErrorCode());
        var recheck = await owner.GetData($"/v1/solutions/{solId}");
        Assert.True(recheck.GetProperty("needsRecheck").GetBoolean());
        Assert.All(recheck.GetProperty("publishOptions").EnumerateArray(), o => Assert.False(o.GetProperty("available").GetBoolean()));

        // Rebase → verify again → approve → publish; repeated sends do not write twice.
        await (await owner.Post($"/v1/solutions/{solId}/rebase")).Data();
        await (await owner.Post($"/v1/solutions/{solId}/verify")).Data();
        var again = await Http.Eventually(() => owner.GetData($"/v1/solutions/{solId}"), s => s.GetProperty("solution").GetProperty("status").GetString() is "Verified" or "VerifyFailed", 150);
        var hash2 = again.GetProperty("drafts")[0].GetProperty("patchHash").GetString();
        await Flows.CheckAndApprove(owner, solId);
        var ap2 = (await (await owner.Post($"/v1/solutions/{solId}/publish-approval", new { action = "commit", patchHash = hash2 })).Data()).GetProperty("approvalId").GetString();
        var first = await (await owner.Post($"/v1/solutions/{solId}/publish", new { approvalId = ap2 })).Data();
        var second = await (await owner.Post($"/v1/solutions/{solId}/publish", new { approvalId = ap2 })).Data();
        // The commit on Git carries the approver's own account (their token), not a shared bot.
        using (var scope = f.Services.CreateScope())
        {
            var git = scope.ServiceProvider.GetRequiredService<PrQuality.Projects.Git.FakeGitDbContext>();
            var sha = first.GetProperty("resultSha").GetString();
            var commit = await git.Commits.AsNoTracking().FirstAsync(c => c.Sha == sha);
            Assert.Equal("minh-tran", commit.Author);
            Assert.StartsWith("fix(ui): wrap the toolbar on narrow screens", commit.Message);
        }
        Assert.Equal(first.GetProperty("resultSha").GetString(), second.GetProperty("resultSha").GetString());
        Assert.True(second.GetProperty("reused").GetBoolean());
        var audit = await owner.GetData("/v1/admin/audit?action=git.write");
        Assert.Equal(1, audit.GetProperty("total").GetInt32());
    }

    [Theory]
    [InlineData("fix/toolbar-wrap", true)]
    [InlineData("prq/fix-f-01-a-1a2b3c", true)]
    [InlineData("../main", false)]
    [InlineData("/abs", false)]
    [InlineData("a..b", false)]
    [InlineData("x.lock", false)]
    [InlineData("-x", false)]
    [InlineData("a b", false)]
    [InlineData("a@{1}", false)]
    public void Branch_names_are_checked_before_any_git_write(string name, bool ok) => Assert.Equal(ok, PrQuality.Fixes.GitDefaults.ValidBranch(name));
}
