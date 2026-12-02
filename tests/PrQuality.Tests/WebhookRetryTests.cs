using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.Api;
using PrQuality.Projects;
using System.Text;

namespace PrQuality.Tests;

public sealed class WebhookRetryTests(NoWorkerFactory factory) : IClassFixture<NoWorkerFactory>
{
    [Theory]
    [InlineData("error", 0)]
    [InlineData("processing", 20)]
    public async Task Failed_or_abandoned_delivery_is_retriable_once(string status, int ageMinutes)
    {
        using var scope = factory.Services.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var access = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var webhook = scope.ServiceProvider.GetRequiredService<WebhookProcessor>();
        var server = await access.GitServers.SingleAsync(x => x.Id == DemoSeed.FakeServerId);
        var delivery = Guid.NewGuid().ToString();
        var received = DateTimeOffset.UtcNow.AddMinutes(-ageMinutes);
        await projects.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO projects.webhook_deliveries (""GitServerId"", ""DeliveryId"", ""Event"", ""Outcome"", ""ReceivedAt"")
            VALUES ({server.Id}, {delivery}, 'ping', {status}, {received})");

        var body = Encoding.UTF8.GetBytes("{}");
        Assert.Equal("ignored", await webhook.ProcessAsync(server, delivery, "ping", body, default));
        Assert.Equal("duplicate", await webhook.ProcessAsync(server, delivery, "ping", body, default));
    }
}
