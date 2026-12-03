using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Review;

namespace PrQuality.Tests;

public sealed class ReviewEvidenceTests
{
    [Fact]
    public void CI_evidence_requires_both_the_commit_and_configuration_hash()
    {
        var scenario = new CheckScenario { Name = "API check", ConfigJson = "{}" };
        var valid = new GitCheckRun(scenario.Name, "completed", "success", null,
            ReviewHandler.ScenarioHash(scenario), DateTimeOffset.UtcNow, null, "current");

        Assert.Null(ReviewHandler.MatchingCheck([valid with { ConfigHash = null }], scenario, "current"));
        Assert.Null(ReviewHandler.MatchingCheck([valid with { ConfigHash = "other-config" }], scenario, "current"));
        Assert.Null(ReviewHandler.MatchingCheck([valid with { HeadSha = "other-commit" }], scenario, "current"));
        Assert.Equal(valid, ReviewHandler.MatchingCheck([valid], scenario, "current"));
    }

    [Fact]
    public void Criterion_waits_for_every_planned_scenario_and_failed_evidence_takes_precedence()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var plan = new PlanItem("R-1", [first, second], null);
        var requirement = new Requirement();
        var ci = new EvidenceRef("ci", null, first, "CI", "passed", [], null);
        var runner = new EvidenceRef("run", Guid.NewGuid(), second, "Runner", "passed", [], null);

        ReviewRunListener.ApplyScenarioEvidence(requirement, plan, [ci, ci]);
        Assert.Equal(CriterionStatus.Unverified, requirement.Status);
        ReviewRunListener.ApplyScenarioEvidence(requirement, plan, [ci, runner with { Status = "error" }]);
        Assert.Equal(CriterionStatus.Unverified, requirement.Status);
        ReviewRunListener.ApplyScenarioEvidence(requirement, plan, [ci, runner]);
        Assert.Equal(CriterionStatus.Passed, requirement.Status);
        ReviewRunListener.ApplyScenarioEvidence(requirement, plan, [ci, runner, runner with { Status = "failed" }]);
        Assert.Equal(CriterionStatus.Failed, requirement.Status);
    }

    [Fact]
    public void Structured_reply_can_follow_prose_containing_brackets_and_inline_json()
    {
        var text = """
            Here is the explanation with inline `{ count: 0 }` and {"other": true}.
            ```json
            {"reply":"**Giữ** `count`.","proposal":null,"git":{"branch":"fix/count"}}
            ```
            Additional comment.
            """;
        var result = PrQuality.AI.AgentRunner.ParseJson<PrQuality.Fixes.FixReply?>(text, null, r => !string.IsNullOrWhiteSpace(r?.Reply));
        Assert.NotNull(result);
        Assert.Equal("**Giữ** `count`.", result.Reply);
        Assert.Equal("fix/count", result.Git!.Branch);
    }

    [Fact]
    public void Run_becomes_stale_if_the_base_head_or_description_changes()
    {
        var run = new ReviewRun { HeadSha = "head", BaseSha = "base", DescVersion = 2 };
        var pr = new PullRequest { HeadSha = "head", BaseSha = "base", DescVersion = 2 };

        Assert.False(run.IsStale(pr));
        pr.DescVersion++;
        Assert.True(run.IsStale(pr));
        pr.DescVersion = run.DescVersion;
        pr.BaseSha = "new-base";
        Assert.True(run.IsStale(pr));
        pr.BaseSha = run.BaseSha;
        pr.HeadSha = "new-head";
        Assert.True(run.IsStale(pr));
    }
}
