using System.Text.Json;
using PrQuality.AI;
using PrQuality.Fixes;

namespace PrQuality.Tests;

/// <summary>An AI answer is used only when it follows its contract; otherwise the AI is asked to correct it, with the reasons.</summary>
public sealed class AiContractTests
{
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public void The_schema_of_a_contract_requires_every_field_allows_null_only_where_declared_and_lists_enum_values()
    {
        var schema = AiSchema.For<FixProposalAnswer>();
        Assert.Equal(false, schema["additionalProperties"]!.GetValue<bool>());
        Assert.Contains("decision", schema["required"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["fix", "no_change", "needs_clarification"], schema["properties"]!["decision"]!["enum"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.NotNull(schema["properties"]!["reason"]!["anyOf"]);        // string? → null allowed
        Assert.Null(schema["properties"]!["title"]!["anyOf"]);            // string → never null

        var ok = J("""{"decision":"fix","title":"t","cause":"c","steps":["s"],"testing":["x"],"reason":null,"changes":[{"path":"a.js","edits":[{"find":"a","replace":"b"}],"after":null}],"git":{"branch":"fix/a","commitMessage":"fix: a","prTitle":"a","prBody":"b"},"filesRead":[]}""");
        Assert.Empty(AiSchema.Check(ok, schema));
        var bad = J("""{"decision":"maybe","title":null,"steps":"one","changes":[{"path":"a.js","edits":null,"after":null,"extra":1}],"git":{"branch":"x","commitMessage":"m","prTitle":"t","prBody":"b"},"filesRead":[]}""");
        var errors = AiSchema.Check(bad, schema);
        Assert.Contains(errors, e => e.Contains("$.decision") && e.Contains("không hợp lệ"));
        Assert.Contains(errors, e => e.Contains("$.title"));
        Assert.Contains(errors, e => e.Contains("$.cause") && e.Contains("thiếu"));
        Assert.Contains(errors, e => e.Contains("$.steps") && e.Contains("mảng"));
        Assert.Contains(errors, e => e.Contains("$.changes[0].extra"));
    }

    [Fact]
    public void The_json_of_an_answer_is_found_even_after_prose_that_contains_braces()
    {
        // The shape that broke S-21: an explanation quoting code with braces, then the JSON in a fenced block.
        var text = "**Nguyên nhân:** khi `count = 0` nút gửi `{ mode: \"FILTER\", filter, excludedIds: [] }`.\n\n```json\n{\"decision\":\"fix\",\"title\":\"Gửi đúng selection\"}\n```";
        var json = AiSchema.Extract(text);
        Assert.NotNull(json);
        Assert.Equal("Gửi đúng selection", json.Value.GetProperty("title").GetString());
        Assert.Null(AiSchema.Extract("chỉ có văn bản, không có JSON"));
    }

    [Fact]
    public void A_correction_carries_every_earlier_error_the_whole_answer_and_the_code_already_read()
    {
        var answer = "{\"title\":\"" + new string('x', 9000) + "\"}";
        var reads = new Dictionary<string, string> { ["read_file {\"path\":\"src/a.ts\"}"] = "export const a = 1;" };
        var prompt = AgentRunnerContracts.RepairPrompt("Task", [(1, ["$.decision: thiếu"]), (2, ["$.title: quá dài"])], answer, reads);
        Assert.StartsWith("Task", prompt);
        Assert.Contains("Attempt 1:\n- $.decision: thiếu", prompt);
        Assert.Contains("Attempt 2:\n- $.title: quá dài", prompt);
        Assert.Contains(answer, prompt);                       // no longer cut at 6000 characters
        Assert.Contains("src/a.ts", prompt);
        Assert.Contains("export const a = 1;", prompt);
    }

    [Fact]
    public async Task A_fix_answer_is_checked_against_the_real_file_and_its_problems_are_named()
    {
        var file = "const a = 1;\nconsole.log('x');\nconst b = 2;\nconsole.log('x');\n";
        Task<string?> Load(string p) => Task.FromResult<string?>(p == "src/a.js" ? file : null);
        FixProposalAnswer Answer(params FixChangeAnswer[] changes) => new("fix", "Bỏ log", "Log debug còn sót.", ["Xóa log."], ["Mở trang, console sạch."], null, [.. changes],
            new FixGitAnswer("fix/remove-log", "fix: remove log", "Remove log", "Body"), []);

        // 'find' occurs twice: rejected, with the count.
        var (errors, _) = await FixService.CheckAnswerAsync(Answer(new FixChangeAnswer("src/a.js", [new FixEdit("console.log('x');", "")], null)), Load, requireFix: true);
        Assert.Contains(errors, e => e.Contains("xuất hiện 2 lần"));
        // Outside the repository, whole file for an existing file, missing tests and a bad branch: each named.
        (errors, _) = await FixService.CheckAnswerAsync(Answer(new FixChangeAnswer("../etc/passwd", null, "x")), Load, requireFix: true);
        Assert.Contains(errors, e => e.Contains("trong repository"));
        (errors, _) = await FixService.CheckAnswerAsync(Answer(new FixChangeAnswer("src/a.js", null, "x")) with { Testing = [], Git = new FixGitAnswer("../main", "m", "t", "b") }, Load, requireFix: true);
        Assert.Contains(errors, e => e.Contains("dùng edits"));
        Assert.Contains(errors, e => e.StartsWith("testing"));
        Assert.Contains(errors, e => e.Contains("git.branch"));
        // A precise edit applies.
        var (ok, changes) = await FixService.CheckAnswerAsync(Answer(new FixChangeAnswer("src/a.js", [new FixEdit("const a = 1;\nconsole.log('x');\n", "const a = 1;\n")], null)), Load, requireFix: true);
        Assert.Empty(ok);
        Assert.Equal("const a = 1;\nconst b = 2;\nconsole.log('x');\n", changes.Single().After);
        // No change: a reason is required and no changes are allowed.
        (errors, _) = await FixService.CheckAnswerAsync(new FixProposalAnswer("no_change", "Không cần sửa", "", [], [], null, [], new FixGitAnswer("", "", "", ""), []), Load, requireFix: false);
        Assert.Contains(errors, e => e.StartsWith("reason"));
    }
}

/// <summary>Fix proposals through the contract, end to end: corrected answers, no-change decisions, regeneration.</summary>
public sealed class FixContractTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private async Task<(HttpClient Owner, string FindingId)> DebugFinding()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var finding = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray()
            .First(x => x.GetProperty("title").GetString()!.StartsWith("Log debug", StringComparison.OrdinalIgnoreCase));
        return (owner, finding.GetProperty("id").GetString()!);
    }

    private static Task<JsonElement> Settled(HttpClient c, string solId) =>
        Http.Eventually(() => c.GetData($"/v1/solutions/{solId}"), s => s.GetProperty("solution").GetProperty("status").GetString() is not ("Proposing" or "Reworking"), 90);

    [Fact]
    public async Task An_answer_the_app_cannot_use_is_sent_back_with_the_reasons_and_the_corrected_one_is_used()
    {
        var (owner, fid) = await DebugFinding();
        var created = await (await owner.Post($"/v1/findings/{fid}/solutions", new { instruction = "[sai-mẫu] Bỏ log debug" })).Data();
        var sol = await Settled(owner, created.GetProperty("id").GetString()!);
        var s = sol.GetProperty("solution");
        Assert.Equal("Proposed", s.GetProperty("status").GetString());
        Assert.Equal("fix", s.GetProperty("decision").GetString());
        Assert.NotEqual("Cần làm rõ hướng sửa", s.GetProperty("title").GetString());
        Assert.True(s.GetProperty("steps").GetArrayLength() > 0);
        Assert.True(s.GetProperty("testing").GetArrayLength() > 0);
        Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("cause").GetString()));
        Assert.Single(sol.GetProperty("drafts").EnumerateArray());
        // The rejected first answer and its reason are on the agent trace.
        var trace = await owner.GetData($"/v1/agent-runs?subject=solution:{s.GetProperty("id").GetString()}");
        Assert.Contains(trace.EnumerateArray().SelectMany(r => r.GetProperty("steps").EnumerateArray()), st => st.GetProperty("name").GetString() == "invalid_output");
    }

    [Fact]
    public async Task A_finding_that_needs_no_change_says_why_and_cannot_be_accepted_but_can_be_made_again()
    {
        var (owner, fid) = await DebugFinding();
        var created = await (await owner.Post($"/v1/findings/{fid}/solutions", new { instruction = "[không-sửa] xem lại" })).Data();
        var id = created.GetProperty("id").GetString()!;
        var sol = await Settled(owner, id);
        Assert.Equal("NoChange", sol.GetProperty("solution").GetProperty("status").GetString());
        Assert.Contains("Code hiện tại đúng", sol.GetProperty("solution").GetProperty("rationale").GetString());
        Assert.Empty(sol.GetProperty("drafts").EnumerateArray());
        Assert.Equal("no_fix", await (await owner.Post($"/v1/solutions/{id}/accept")).ErrorCode());
        // Made again with new guidance: a fix this time, waiting to be accepted.
        await (await owner.Post($"/v1/solutions/{id}/retry", new { instruction = "Bỏ log debug" })).Data();
        sol = await Settled(owner, id);
        Assert.Equal("Proposed", sol.GetProperty("solution").GetProperty("status").GetString());
        Assert.Single(sol.GetProperty("drafts").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, sol.GetProperty("solution").GetProperty("accepted").ValueKind);
    }
}

/// <summary>With no correction allowed, an unusable answer fails the proposal visibly, with the reasons, and nothing of it is kept.</summary>
public sealed class StrictContractFactory : ApiFactory
{
    protected override Dictionary<string, string?> Overrides => new() { ["AI:MaxRepairs"] = "0" };
}

public sealed class FixContractFailureTests(StrictContractFactory f) : IClassFixture<StrictContractFactory>
{
    [Fact]
    public async Task An_answer_that_stays_invalid_fails_the_proposal_with_the_reasons_and_keeps_nothing()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var fid = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray()
            .First(x => x.GetProperty("title").GetString()!.StartsWith("Log debug", StringComparison.OrdinalIgnoreCase)).GetProperty("id").GetString();
        var created = await (await owner.Post($"/v1/findings/{fid}/solutions", new { instruction = "[sai-mẫu] Bỏ log" })).Data();
        var id = created.GetProperty("id").GetString()!;
        var sol = await Http.Eventually(() => owner.GetData($"/v1/solutions/{id}"), s => s.GetProperty("solution").GetProperty("status").GetString() != "Proposing", 90);
        var s = sol.GetProperty("solution");
        Assert.Equal("ProposalFailed", s.GetProperty("status").GetString());
        Assert.Contains("đúng mẫu", s.GetProperty("rationale").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("JSON", s.GetProperty("rationale").GetString());
        Assert.Empty(sol.GetProperty("drafts").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("decision").ValueKind);
    }
}
