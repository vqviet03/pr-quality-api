using System.Text.Json.Nodes;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Review;
using PrQuality.Runner;

namespace PrQuality.Tests;

/// <summary>The app's own rules for each agent's answer: what breaks them is named, so the AI can be asked to correct it.</summary>
public sealed class AiContractRulesTests
{
    private static RuntimeConfig Profile() => new()
    {
        StartCommand = "node server.js", Listen = "socket",
        Mocks = [new MockDef { Id = "groups", Name = "Nhóm", Path = "/api/groups", Description = "Danh sách nhóm", Scenarios = [new MockScenario { Name = "empty", Body = "[]" }] }],
    };

    [Fact]
    public void Free_form_objects_are_checked_by_the_app_and_keep_the_schema_out_of_strict_providers()
    {
        var schema = AiSchema.For<EnvProposal>();
        Assert.True(AiSchema.IsOpen(schema));
        Assert.False(AiSchema.IsOpen(AiSchema.For<GuideAnswer>()));
        Assert.Empty(AiSchema.Check(System.Text.Json.JsonDocument.Parse("""{"profile":{"any":1},"supported":true,"reason":null,"requiredVariables":null,"dependencies":[]}""").RootElement, schema));
    }

    [Fact]
    public void A_setup_answer_must_give_a_runnable_profile_or_say_why_not()
    {
        Assert.Contains(EnvRules.Setup(new EnvProposal { Supported = false }), e => e.Contains("reason"));
        Assert.Contains(EnvRules.Setup(new EnvProposal { Supported = true }), e => e.Contains("phải có profile"));
        var noStart = EnvRules.Setup(new EnvProposal { Supported = true, Profile = new JsonObject { ["runtime"] = "node" } });
        Assert.True(noStart.Any(e => e.Contains("startCommand")), string.Join(" / ", noStart));
        Assert.Contains(EnvRules.Setup(new EnvProposal { Profile = new JsonObject { ["startCommand"] = "npm run dev", ["listen"] = "tcp" } }), e => e.Contains("$PORT"));
        Assert.Empty(EnvRules.Setup(new EnvProposal { Profile = new JsonObject { ["startCommand"] = "npx vite --port $PORT", ["listen"] = "tcp" } }));
    }

    [Fact]
    public void A_diagnosis_must_match_its_kind()
    {
        var p = Profile();
        Assert.Contains(EnvRules.Doctor(new EnvDiagnosis { Kind = "environment", Summary = "x" }, p), e => e.Contains("patch"));
        Assert.Contains(EnvRules.Doctor(new EnvDiagnosis { Kind = "code", Summary = "x", Patch = new JsonObject { ["startCommand"] = "x" } }, p), e => e.Contains("patch phải là null"));
        Assert.Contains(EnvRules.Doctor(new EnvDiagnosis { Kind = "code", Summary = "" }, p), e => e.StartsWith("summary"));
        Assert.Contains(EnvRules.Doctor(new EnvDiagnosis { Kind = "environment", Summary = "x", Patch = new JsonObject { ["startCommand"] = "" } }, p), e => e.Contains("không hợp lệ"));
        Assert.Empty(EnvRules.Doctor(new EnvDiagnosis { Kind = "environment", Summary = "x", Patch = new JsonObject { ["startCommand"] = "node app.js" } }, p));
        var missing = new EnvDiagnosis { Kind = "environment", Summary = "x", MissingVariables = ["DATABASE_URL"] };
        Assert.Empty(EnvRules.Doctor(missing, p, configured: true));
        Assert.Contains(EnvRules.Doctor(missing, p), e => e.Contains("patch"));
    }

    [Fact]
    public void Guide_targets_must_use_real_mocks_scenarios_routes_and_changed_files()
    {
        var ctx = new EnvGuideContext(Profile(), "PR", "", ["public/app.js"], []);
        GuideTargetAnswer T(string route, List<GuideMockAnswer> mocks, List<GuideStepAnswer> steps, string[] files) => new("t1", "Mở", "Vì đổi app.js", "page", route, null, mocks, steps, "Hiển thị", files);
        var errors = EnvRules.Guide(new GuideAnswer([T("http://x", [new("nope", null), new("groups", "huge")], [new("click", null, null, null), new("goto", null, "x", null)], ["other.js"])]), ctx);
        Assert.Contains(errors, e => e.Contains("route"));
        Assert.Contains(errors, e => e.Contains("\"nope\""));
        Assert.Contains(errors, e => e.Contains("\"huge\""));
        Assert.Contains(errors, e => e.Contains("click cần selector"));
        Assert.Contains(errors, e => e.Contains("goto"));
        Assert.Contains(errors, e => e.Contains("other.js"));
        var ok = new GuideAnswer([T("/", [new("groups", "empty")], [new("click", "#save", null, null)], ["public/app.js"])]);
        Assert.Empty(EnvRules.Guide(ok, ctx));
        Assert.Equal("empty", EnvRules.ToTargets(ok)[0].Mocks["groups"]);
    }

    [Fact]
    public void A_chat_proposal_must_be_a_real_change_or_a_real_request()
    {
        Assert.Empty(ChatRules.Check(new ChatTail(null, [])));
        Assert.Contains(ChatRules.Check(new ChatTail(new ChatProposalAnswer("code", "Sửa", [], null), [])), e => e.Contains("ít nhất một"));
        Assert.Contains(ChatRules.Check(new ChatTail(new ChatProposalAnswer("code", "Sửa", [new("../x", "a", "a")], null), [])), e => e.Contains("tương đối") );
        Assert.Contains(ChatRules.Check(new ChatTail(new ChatProposalAnswer("code", "Sửa", [new("a.js", "a", "a")], null), [])), e => e.Contains("giống hệt"));
        Assert.Contains(ChatRules.Check(new ChatTail(new ChatProposalAnswer("request", "Gọi", [], null), [])), e => e.Contains("phải có request"));
        Assert.Contains(ChatRules.Check(new ChatTail(new ChatProposalAnswer("request", "Gọi", [], new("FETCH", "api", [], null)), [])), e => e.Contains("method"));
        var ok = new ChatProposalAnswer("request", "Gọi", [], new("get", "/api/groups", [new("Accept", "application/json")], null));
        Assert.Empty(ChatRules.Check(new ChatTail(ok, [])));
        Assert.Equal("application/json", ok.ToProposal().Request!.Headers!["Accept"]);
    }

    [Fact]
    public void An_answer_called_a_conclusion_must_cite_code()
    {
        AgentAnswerHandler.AnswerDetails D(string kind, bool req, params AgentAnswerHandler.AnswerSource[] s) => new(kind, [.. s], req);
        Assert.Contains(AgentAnswerHandler.AnswerDetails.Check(D("conclusion", false)), e => e.Contains("nguồn"));
        Assert.Contains(AgentAnswerHandler.AnswerDetails.Check(D("request_change", false)), e => e.Contains("requestChange"));
        Assert.Contains(AgentAnswerHandler.AnswerDetails.Check(D("hypothesis", false, new AgentAnswerHandler.AnswerSource("/etc/x", 0, null))), e => e.Contains("path"));
        Assert.Empty(AgentAnswerHandler.AnswerDetails.Check(D("conclusion", false, new AgentAnswerHandler.AnswerSource("src/a.js", 3, null))));
    }

    [Fact]
    public void Details_after_a_marker_are_found()
    {
        var json = AiSchema.Extract("Trả lời có {ngoặc} trong văn bản.\n<<<DETAILS>>>\n{\"kind\":\"hypothesis\"}");
        Assert.Equal("hypothesis", json!.Value.GetProperty("kind").GetString());
    }

    // The reply seen in production: prose, then the whole answer object in a ```json block.
    private const string EchoedReply = "**Lý do check failed:** trạng thái là *Unverified* vì thiếu bằng chứng.\n\n```json\n{\n  \"answer\": \"**Lý do check failed:** trạng thái là *Unverified* vì thiếu bằng chứng.\",\n  \"kind\": \"conclusion\",\n  \"sources\": [\"src/a.tsx\"],\n  \"requestChange\": false\n}\n```";

    [Fact]
    public void Json_after_the_prose_is_split_off_even_without_the_marker()
    {
        var (prose, json) = MarkerStream.Split(EchoedReply, "<<<DETAILS>>>");
        Assert.Equal("**Lý do check failed:** trạng thái là *Unverified* vì thiếu bằng chứng.", prose);
        Assert.Contains("\"kind\": \"conclusion\"", json);
        // Braces inside the prose alone are not mistaken for the details.
        Assert.Null(MarkerStream.Split("Dùng {a} rồi gọi hàm.", "<<<DETAILS>>>").Json);
        // A JSON example the reader asked for stays in the answer when the reply goes on after it.
        Assert.Null(MarkerStream.Split("Ví dụ:\n```json\n{\"a\":1}\n```\nRồi gửi lên.", "<<<DETAILS>>>").Json);
    }

    [Fact]
    public void Stored_replies_show_only_their_answer_text()
    {
        Assert.Equal("**Lý do check failed:** trạng thái là *Unverified* vì thiếu bằng chứng.", AiText.Readable(EchoedReply));
        Assert.Equal("Chỉ có chữ.", AiText.Readable("Chỉ có chữ."));
        Assert.Equal("Trả lời", AiText.Readable("{\"answer\":\"Trả lời\",\"kind\":\"hypothesis\"}"));
        Assert.True(AiText.EchoesJson(EchoedReply));
        Assert.False(AiText.EchoesJson("Cấu hình mẫu: `{\"port\": 3000}`"));
    }
}
