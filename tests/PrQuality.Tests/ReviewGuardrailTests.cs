using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Review;
using PrQuality.Runner;

namespace PrQuality.Tests;

/// <summary>Small slips in an AI answer, or text longer than its column, no longer throw away a whole review.</summary>
public sealed class ReviewGuardrailTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static GeneratedAnswer Screen(string? role) => new("R-1", "Mở trang", "playwright", "/", [1280, 800], role,
        [new StepAnswer("expectText", "main h1", null, "Xin chào", null, null, null, "Thấy lời chào")], null, null, null, null, null, null, null, []);

    [Fact]
    public void A_role_named_for_an_app_without_sign_in_roles_is_ignored()
    {
        var plan = new PlannerAnswer([new PlanAnswer("R-1", [], null)], [Screen("admin")]);
        Assert.Empty(new PlannerRules { Criteria = ["R-1"], TestCodes = ["R-1"], Runtime = new RuntimeConfig() }.Check(plan));
        var withRoles = new RuntimeConfig { BrowserRoles = new() { ["member"] = new BrowserRole("/login", System.Text.Json.JsonDocument.Parse("[]").RootElement, "body", "") } };
        Assert.Contains(new PlannerRules { Criteria = ["R-1"], TestCodes = ["R-1"], Runtime = withRoles }.Check(plan), e => e.Contains("role \"admin\""));
    }

    [Fact]
    public void A_generated_text_assertion_requires_a_selector()
    {
        var screen = Screen(null);
        var invalid = screen with { Steps = [screen.Steps[0] with { Selector = null }] };
        var plan = new PlannerAnswer([new PlanAnswer("R-1", [], null)], [invalid]);
        Assert.Contains(new PlannerRules { Criteria = ["R-1"], TestCodes = ["R-1"] }.Check(plan), e => e.Contains("expectText: cần selector"));
    }

    [Fact]
    public void A_security_finding_title_is_kept_short()
    {
        var long_ = new SecurityFindingAnswer(new string('x', 400), "s", "high", "injection", "CWE-89", "a.cs", 1, null, null, null, [], "a", "", "f", "high", null);
        var errors = new SecurityAnswerRules { Files = new Dictionary<string, int> { ["a.cs"] = 10 } }.Check(new SecurityAnswer([], [], [long_]));
        Assert.Contains(errors, e => e.Contains("title tối đa 160"));
    }

    [Fact]
    public async Task Text_longer_than_its_column_is_shortened_instead_of_failing_the_save()
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReviewDbContext>();
        var n = new Notification { Id = Guid.NewGuid(), OrgId = PrQuality.Api.DemoSeed.OrgId, RepoId = PrQuality.Api.DemoSeed.RepoId, Kind = "test", Title = new string('t', 900), Link = "/", CreatedAt = DateTimeOffset.UtcNow };
        db.Notifications.Add(n);
        await db.SaveChangesAsync();
        var saved = await db.Notifications.AsNoTracking().SingleAsync(x => x.Id == n.Id);
        Assert.Equal(512, saved.Title.Length);
        Assert.EndsWith("…", saved.Title);
    }
}
