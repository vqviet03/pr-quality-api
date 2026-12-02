using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Fixes;
using PrQuality.Projects;
using PrQuality.Review;
using Xunit;

namespace PrQuality.Tests;

public class CostSavingTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Theory]
    [InlineData("package-lock.json", true)]
    [InlineData("apps/shell/package-lock.json", true)]
    [InlineData("go.sum", true)]
    [InlineData("public/app.min.js", true)]
    [InlineData("assets/logo.PNG", true)]
    [InlineData("dist/index.js", true)]
    [InlineData("web/node_modules/x/index.js", true)]
    [InlineData("src/app.ts", false)]
    [InlineData("src/distance.ts", false)]
    [InlineData("docs/build-notes.md", false)]
    [InlineData("bin/cli.js", false)]
    [InlineData("build/webpack.config.js", false)]
    public void Noise_files_are_not_fetched_for_review(string path, bool noise) => Assert.Equal(noise, ReviewNoise.IsNoise(path));

    [Fact]
    public void Edits_replace_text_that_occurs_once()
    {
        var after = FixService.ApplyEdits("a\nb\nc\n", new FixChange("f.txt", null, [new FixEdit("b", "B"), new FixEdit("c\n", "C\n")]));
        Assert.Equal("a\nB\nC\n", after);
    }

    [Theory]
    [InlineData("x\nx\n", "x")]       // occurs twice
    [InlineData("x\ny\n", "z")]       // not found
    [InlineData("x\ny\n", "")]        // empty
    public void Edits_that_do_not_match_exactly_once_are_not_applied(string current, string find) =>
        Assert.Null(FixService.ApplyEdits(current, new FixChange("f.txt", null, [new FixEdit(find, "q")])));

    [Fact]
    public void Edits_match_files_with_windows_line_endings()
    {
        var after = FixService.ApplyEdits("a\r\nb\r\nc\r\n", new FixChange("f.txt", null, [new FixEdit("a\nb\n", "a\nB\n")]));
        Assert.Equal("a\r\nB\r\nc\r\n", after);
    }

    [Fact]
    public void Whole_file_is_used_for_a_new_file_and_edits_need_an_existing_file()
    {
        Assert.Equal("new", FixService.ApplyEdits(null, new FixChange("n.txt", "new", null)));
        Assert.Null(FixService.ApplyEdits(null, new FixChange("n.txt", null, [new FixEdit("a", "b")])));
    }

    [Theory]
    [InlineData("merged", "synchronize", "skipped")]
    [InlineData("closed", "edited", "skipped")]
    [InlineData("merged", "manual", "queued")]
    public async Task A_merged_or_closed_pull_request_is_reviewed_only_by_hand(string state, string evt, string expected)
    {
        var (_, prId) = await Flows.Reviewed(f);
        using var scope = f.Services.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var pr = await projects.Pulls.AsNoTracking().FirstAsync(p => p.Id == Guid.Parse(prId));
        var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == pr.RepoId);
        pr.State = state;
        var outcome = await scope.ServiceProvider.GetRequiredService<WebhookProcessor>().EvaluateAndQueueAsync(repo, pr, evt, "test", [], null, null, default);
        Assert.Equal(expected, outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("Một câu trả lời dài hơn một trăm hai mươi ký tự để kiểm tra việc chia đoạn ở khoảng trắng, không cắt ngang giữa một từ nào cả, kể cả khi có\nxuống dòng ở giữa.")]
    public void Answers_with_tools_are_handed_over_in_pieces_that_join_back_exactly(string text)
    {
        var pieces = PrQuality.AI.AgentRunner.Pieces(text).ToList();
        Assert.Equal(text, string.Concat(pieces));
        Assert.All(pieces, p => Assert.InRange(p.Length, 1, 120));
        if (text.Length > 120) Assert.True(pieces.Count > 1);
    }
}
