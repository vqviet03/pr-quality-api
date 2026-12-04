using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PrQuality.Api;
using PrQuality.Fixes;
using PrQuality.Shared;

namespace PrQuality.Tests;

/// <summary>Solutions left without a usable answer before the contracts are proposed again, once.</summary>
public sealed class DataRepairTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Legacy_solutions_without_an_answer_are_proposed_again_once()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var finding = (await owner.GetData($"/v1/pulls/{prId}/findings?status=all")).GetProperty("items")[0].GetProperty("id").GetString();
        var sol = (await Http.Eventually(() => owner.GetData($"/v1/findings/{finding}/solutions"), l => l.GetArrayLength() > 0 && l[0].GetProperty("status").GetString() != "Proposing"))[0].GetProperty("id").GetGuid();

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FixesDbContext>();
        await db.Solutions.Where(s => s.Id == sol).ExecuteUpdateAsync(u => u.SetProperty(s => s.Title, DataRepairs.LegacyTitle).SetProperty(s => s.CurrentVersion, 0).SetProperty(s => s.Status, "Proposed"));
        // As in production: the broken ones never got a draft.
        await db.Drafts.Where(d => d.SolutionId == sol).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM fixes.repairs");

        var repairs = new DataRepairs(f.Services.GetRequiredService<IServiceScopeFactory>(), f.Services.GetRequiredService<IClock>(), NullLogger<DataRepairs>.Instance);
        Assert.Equal(1, await repairs.RegenerateLegacySolutionsAsync(default));
        Assert.Equal(0, await repairs.RegenerateLegacySolutionsAsync(default));   // once only

        var again = await Http.Eventually(() => owner.GetData($"/v1/findings/{finding}/solutions"),
            l => l.EnumerateArray().Any(x => x.GetProperty("id").GetGuid() == sol && x.GetProperty("status").GetString() != "Proposing"));
        var s = again.EnumerateArray().First(x => x.GetProperty("id").GetGuid() == sol);
        Assert.NotEqual(DataRepairs.LegacyTitle, s.GetProperty("title").GetString());
    }
}
