using PrQuality.Review;

namespace PrQuality.Tests;

/// <summary>After the last correction, one bad item is left out instead of throwing away the whole answer.</summary>
public sealed class SalvageTests
{
    private static FindingAnswer F(string title, string? path, int? line, string severity = "medium") =>
        new(title, "Sai", severity, "bug", path, line, null, null, "Khi gọi", "Hỏng", "hypothesis", null);

    [Fact]
    public void A_review_keeps_its_valid_findings_and_drops_the_one_pointing_at_a_missing_file()
    {
        var rules = new ReviewRules { Criteria = ["R-1"], Files = new Dictionary<string, int> { ["src/a.ts"] = 10 } };
        var answer = new ReviewAnswer("Ổn", [new VerdictAnswer("R-1", "unverified", "Cần chạy app", [])],
            [F("Đúng chỗ", "src/a.ts", 3), F("Sai file", "src/khong-co.ts", 3)], []);
        Assert.NotEmpty(rules.Check(answer));
        var kept = rules.Salvage(answer);
        Assert.NotNull(kept);
        Assert.Equal(["Đúng chỗ"], kept!.Findings.Select(f => f.Title));
        Assert.Empty(rules.Check(kept));
    }

    [Fact]
    public void A_review_missing_a_verdict_is_not_salvaged()
    {
        var rules = new ReviewRules { Criteria = ["R-1"], Files = new Dictionary<string, int> { ["src/a.ts"] = 10 } };
        var answer = new ReviewAnswer("Ổn", [], [F("Sai file", "src/khong-co.ts", 3)], []);
        Assert.Null(rules.Salvage(answer));
    }

    [Fact]
    public void Too_many_findings_keep_the_most_severe()
    {
        var rules = new ReviewRules { Files = new Dictionary<string, int> { ["src/a.ts"] = 10 }, MaxFindings = 1 };
        var answer = new ReviewAnswer("Ổn", [], [F("Nhẹ", "src/a.ts", 1, "low"), F("Nặng", "src/a.ts", 2, "high")], []);
        Assert.Equal(["Nặng"], rules.Salvage(answer)!.Findings.Select(f => f.Title));
    }

    [Fact]
    public void A_plan_drops_a_bad_test_and_says_the_criterion_is_left_without_one()
    {
        var rules = new PlannerRules { Criteria = ["R-1"], TestCodes = ["R-1"] };
        var bad = new GeneratedAnswer("R-1", "Mở trang", "playwright", "https://x.com", [1280, 800], null, [], null, null, null, null, null, null, null, []);
        var answer = new PlannerAnswer([new PlanAnswer("R-1", ["not-a-guid"], null)], [bad]);
        var kept = rules.Salvage(answer);
        Assert.NotNull(kept);
        Assert.Empty(kept!.Generated);
        Assert.Empty(kept.Plan[0].ScenarioIds);
        Assert.False(string.IsNullOrWhiteSpace(kept.Plan[0].Note));
    }

    [Fact]
    public void A_finding_is_moved_to_the_line_it_quotes()
    {
        var code = "a\nb\nconsole.log(secret);\nc\nd\n";
        var rules = new ReviewRules { Files = new Dictionary<string, int> { ["src/a.ts"] = 6 }, Content = _ => code };
        var answer = new ReviewAnswer("Ổn", [], [F("Log", "src/a.ts", 5) with { EndLine = 6, Quote = "  console.log(secret);" }], []);
        var f = rules.Locate(answer).Findings.Single();
        Assert.Equal(3, f.Line);
        Assert.Equal(4, f.EndLine);
        Assert.Empty(rules.Check(answer));
    }
}
