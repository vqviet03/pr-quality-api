using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Shared;
using PrQuality.Usage;

namespace PrQuality.Api;

/// <summary>
/// First-run setup for a real deployment (<c>--bootstrap</c>): organization, GitHub.com server, an owner
/// manager account, role matrix, AI provider, quotas, retention and the server runner pool.
/// Runs once: does nothing when an organization already exists. Values come from configuration only.
/// </summary>
public static class ProductionBootstrap
{
    public static async Task RunAsync(IServiceProvider sp)
    {
        var c = sp.GetRequiredService<IConfiguration>();
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Bootstrap");
        var access = sp.GetRequiredService<AccessDbContext>();
        if (await access.Orgs.AnyAsync()) { log.LogInformation("Bootstrap skipped: an organization already exists."); return; }

        string Req(string key) => c[key] is { Length: > 0 } v ? v : throw new InvalidOperationException($"{key} is required for --bootstrap");
        var now = DateTimeOffset.UtcNow;
        var orgName = Req("Bootstrap:OrgName");
        var username = Req("Bootstrap:OwnerUsername").Trim().ToLowerInvariant();
        var password = Req("Bootstrap:OwnerPassword");
        if (password.Length < 12) throw new InvalidOperationException("Bootstrap:OwnerPassword must be at least 12 characters");

        var org = new Organization
        {
            Id = Guid.NewGuid(), Name = orgName, CreatedAt = now,
            Slug = c["Bootstrap:OrgSlug"] is { Length: > 0 } slug ? slug : new string(orgName.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-'),
            MaxConcurrentJobs = c.GetValue("Bootstrap:MaxConcurrentJobs", 2),
        };
        access.Orgs.Add(org);

        var clientId = c["GitHub:ClientId"];
        access.GitServers.Add(new GitServer
        {
            Id = Guid.NewGuid(), Name = "GitHub.com", Kind = "github", WebUrl = "https://github.com", ApiUrl = "https://api.github.com", IsDefault = true,
            OAuthClientId = clientId, OAuthClientSecretRef = "github-oauth-secret", WebhookSecretRef = "github-webhook", AppTokenSecretRef = "github-app-token",
            CapabilitiesJson = Json.Serialize(new Dictionary<string, bool> { ["login"] = !string.IsNullOrEmpty(clientId), ["api"] = true, ["webhook"] = true, ["review"] = true, ["inlineComments"] = true, ["checks"] = true, ["draftPullRequests"] = true }),
        });

        var owner = new User { Id = Guid.NewGuid(), DisplayName = c["Bootstrap:OwnerDisplayName"] ?? username, Email = c["Bootstrap:OwnerEmail"], CreatedAt = now };
        access.Users.Add(owner);
        access.Memberships.Add(new Membership { OrgId = org.Id, UserId = owner.Id, Role = Roles.Owner, JoinedAt = now });
        var account = new ManagerAccount { Id = Guid.NewGuid(), UserId = owner.Id, Username = username, CreatedAt = now };
        account.PasswordHash = sp.GetRequiredService<ManagerPasswords>().Hash(account, password);
        access.ManagerAccounts.Add(account);
        await access.SaveChangesAsync();
        await AccessPolicy.SeedRoleMatrixAsync(access, org.Id);

        var ai = sp.GetRequiredService<AiDbContext>();
        ai.Providers.Add(new AiProvider
        {
            Id = Guid.NewGuid(), OrgId = org.Id, Name = "Claude (Anthropic)", Kind = "anthropic", DefaultModel = c["Bootstrap:AiModel"] ?? ModelCatalog.DefaultModel, Priority = 1,
            ApiKeySecretRef = "anthropic-api-key", Enabled = !string.IsNullOrEmpty(c["Secrets:anthropic-api-key"]), InputPricePerMTok = 0.10m, OutputPricePerMTok = 0.50m, UpdatedAt = now,
            TaskModelsJson = Json.Serialize(c["Bootstrap:AiModel"] is null ? ModelCatalog.Presets[0].TaskModels : new Dictionary<string, string>()),
            DataClassesJson = Json.Serialize(new[] { DataClass.PrText, DataClass.Source, DataClass.Logs, DataClass.Chat }),
        });
        await ai.SaveChangesAsync();

        var usage = sp.GetRequiredService<UsageDbContext>();
        usage.Quotas.Add(new Quota { Id = Guid.NewGuid(), OrgId = org.Id, Kind = "ai_cost_usd", Limit = c.GetValue("Bootstrap:AiMonthlyBudgetUsd", 5m) });
        usage.Retention.AddRange(
            new RetentionPolicy { Id = Guid.NewGuid(), OrgId = org.Id, ArtifactKind = "screenshot", TtlDays = 14 },
            new RetentionPolicy { Id = Guid.NewGuid(), OrgId = org.Id, ArtifactKind = "trace", TtlDays = 7 },
            new RetentionPolicy { Id = Guid.NewGuid(), OrgId = org.Id, ArtifactKind = "log", TtlDays = 14 },
            new RetentionPolicy { Id = Guid.NewGuid(), OrgId = org.Id, ArtifactKind = "http", TtlDays = 14 });
        await usage.SaveChangesAsync();

        var execution = sp.GetRequiredService<ExecutionDbContext>();
        execution.Pools.Add(new RunnerPool { Id = Guid.NewGuid(), Name = c["Runner:Mode"] == "remote" ? "remote-runner" : "server-default", Kind = c["Runner:Mode"] == "remote" ? "remote" : "server", Region = c["Bootstrap:Region"] ?? "us-west1", Capacity = c.GetValue("Bootstrap:RunnerCapacity", 2), Status = "online", LastHeartbeat = now });
        await execution.SaveChangesAsync();

        log.LogInformation("Bootstrapped organization {Org} with owner account {User}. Sign in at /login/manager, then link GitHub and invite members.", org.Name, username);
    }
}
