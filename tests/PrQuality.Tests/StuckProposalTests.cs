using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Fixes;

namespace PrQuality.Tests;

/// <summary>Nothing stays "proposing" forever: an interrupted proposal shows as failed and can be run again.</summary>
public sealed class StuckProposalTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task An_interrupted_proposal_shows_as_failed_and_retry_runs_it_again()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var finding = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items")[0].GetProperty("id").GetString()!;
        var sols = await Http.Eventually(() => owner.GetData($"/v1/findings/{finding}/solutions"), l => l.GetArrayLength() > 0 && l[0].GetProperty("status").GetString() != "Proposing");
        var id = Guid.Parse(sols[0].GetProperty("id").GetString()!);
        // Making it again is allowed at any time before Git is written, but not while it is being written by the AI.
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrQuality.Fixes.FixesDbContext>();
            await db.Solutions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "Published"));
            Assert.Equal("not_regenerable", await (await owner.Post($"/v1/solutions/{id}/retry")).ErrorCode());
            await db.Solutions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "Proposed"));
        }

        // Its job ended without updating it, an hour ago.
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FixesDbContext>();
            await db.Solutions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "Proposing").SetProperty(s => s.CreatedAt, DateTimeOffset.UtcNow.AddHours(-1)));
        }
        var failed = await owner.GetData($"/v1/findings/{finding}/solutions");
        Assert.Equal("ProposalFailed", failed[0].GetProperty("status").GetString());

        await (await owner.Post($"/v1/solutions/{id}/retry")).Data();
        await Http.Eventually(() => owner.GetData($"/v1/findings/{finding}/solutions"), l => l[0].GetProperty("status").GetString() == "Proposed");
    }
}
