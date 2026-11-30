using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.Execution;
using PrQuality.Review;
using PrQuality.Shared.Jobs;

namespace PrQuality.Tests;

public sealed class LayoutTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public void Module_groups_use_their_own_database_in_the_split_layout()
    {
        using var scope = f.Services.CreateScope();
        string Db<T>() where T : DbContext => scope.ServiceProvider.GetRequiredService<T>().Database.GetDbConnection().Database;
        if (!ApiFactory.Split) { Assert.Equal(Db<AccessDbContext>(), Db<ExecutionDbContext>()); return; }
        Assert.EndsWith("_identity", Db<AccessDbContext>());
        Assert.EndsWith("_review", Db<ReviewDbContext>());
        Assert.EndsWith("_execution", Db<JobsDbContext>());
        Assert.Equal(4, new[] { Db<AccessDbContext>(), Db<Projects.ProjectsDbContext>(), Db<ReviewDbContext>(), Db<ExecutionDbContext>() }.Distinct().Count());
    }
}
