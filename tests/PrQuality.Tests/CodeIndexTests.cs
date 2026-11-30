using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Projects;
using PrQuality.Projects.Code;
using PrQuality.Review;

namespace PrQuality.Tests;

/// <summary>Repository code index (no AI) and duplicate-code findings.</summary>
public sealed class CodeIndexTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private const string Format = """
        function formatScore(result, total) {
          const percent = Math.round((result.correct / total) * 100);
          const label = percent >= 80 ? 'Giỏi' : percent >= 50 ? 'Đạt' : 'Chưa đạt';
          const parts = [result.name, `${percent}%`, label];
          if (result.late) parts.push('nộp muộn');
          return parts.filter(Boolean).join(' · ');
        }
        module.exports = { formatScore };
        """;

    // The same function with other names, values and spacing, plus a comment.
    private const string Copy = """
        // Báo cáo lớp
        function describe(entry, count) {
          const pct = Math.round((entry.correct / count) * 100); // phần trăm
          const grade = pct >= 85 ? 'Xuất sắc' : pct >= 40 ? 'Qua' : 'Trượt';
          const bits = [entry.name, `${pct} %`, grade];
          if (entry.late)   bits.push('trễ hạn');
          return bits.filter(Boolean).join(' | ');
        }
        module.exports = { describe };
        """;

    [Fact]
    public void Fingerprints_ignore_names_values_spacing_and_comments()
    {
        var a = Fingerprints.Shingles(Fingerprints.Normalize(Format)).Select(s => s.Hash).ToList();
        var b = Fingerprints.Shingles(Fingerprints.Normalize(Copy)).Select(s => s.Hash).ToList();
        Assert.NotEmpty(a);
        Assert.Equal(a, b);
        Assert.Equal(new HashSet<int> { 2, 3, 5 }, DuplicateFinder.AddedFromPatch("@@ -1,3 +1,4 @@\n line\n+added\n+added2\n-removed\n keep\n+added3\n"));
        Assert.Contains(CodeFiles.Symbols(Format), s => s.Name == "formatScore" && s.Line == 1 && s.EndLine == 7);
    }

    [Fact]
    public async Task Index_updates_only_changed_files_and_review_reports_copied_code()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var state = await Http.Eventually(() => db.CodeIndexes.AsNoTracking().FirstOrDefaultAsync(s => s.RepoId == Api.DemoSeed.RepoId), s => s?.Status == "Ready");
        var serverIds = await db.CodeFingerprints.AsNoTracking().Where(x => x.RepoId == Api.DemoSeed.RepoId && x.Path == "server.js").Select(x => x.Id).OrderBy(x => x).ToListAsync();
        Assert.NotEmpty(serverIds);
        Assert.Contains(await db.CodeSymbols.AsNoTracking().Where(x => x.RepoId == Api.DemoSeed.RepoId).Select(x => x.Name).ToListAsync(), n => n == "validateQuestion");

        // A push to the default branch updates the index; unchanged files are not processed again.
        var main = (await (await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "develop", files = new Dictionary<string, string?> { ["lib/format.js"] = Format }, message = "score format" })).Data())
            .GetProperty("sha").GetString()!;
        await Http.Eventually(() => db.CodeIndexes.AsNoTracking().FirstAsync(s => s.RepoId == Api.DemoSeed.RepoId), s => s.CommitSha == main && s.Status == "Ready");
        Assert.Equal(serverIds, await db.CodeFingerprints.AsNoTracking().Where(x => x.RepoId == Api.DemoSeed.RepoId && x.Path == "server.js").Select(x => x.Id).OrderBy(x => x).ToListAsync());
        Assert.True(await db.CodeFingerprints.AsNoTracking().AnyAsync(x => x.RepoId == Api.DemoSeed.RepoId && x.Path == "lib/format.js"));

        // The pull request copies the function (renamed) into a new file: reported, pointing at the original on the default branch.
        var head = (await (await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "feature/question-group",
            files = new Dictionary<string, string?> { ["lib/format.js"] = Format, ["lib/report.js"] = Copy }, message = "report" })).Data()).GetProperty("sha").GetString()!;
        await Flows.WaitReview(owner, head);
        var findings = await owner.GetData($"/v1/pulls/{prId}/findings");
        var dup = findings.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("category").GetString() == "duplication");
        Assert.Contains("lib/report.js:2", dup.GetProperty("title").GetString());
        Assert.Contains("lib/format.js:1", dup.GetProperty("title").GetString());
        Assert.Equal("verified", dup.GetProperty("verification").GetString());
        Assert.Contains("nhánh chính", dup.GetProperty("summary").GetString());
    }
}
