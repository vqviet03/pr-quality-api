using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Shared;
using PrQuality.Runner;
using PrQuality.Usage;

namespace PrQuality.Api;

/// <summary>
/// Demo data for local/dev environments: a fake GitHub-compatible server, users, the "Ees edu" org,
/// a repository with PR #128 and configured scenarios. Idempotent. Never run against production.
/// </summary>
public static class DemoSeed
{
    public static readonly Guid OrgId = Guid.Parse("0f4f2c1e-0000-4000-8000-000000000001");
    public static readonly Guid FakeServerId = Guid.Parse("0f4f2c1e-0000-4000-8000-0000000000a1");
    public static readonly Guid LegacyServerId = Guid.Parse("0f4f2c1e-0000-4000-8000-0000000000a2");
    public static readonly Guid GitHubComId = Guid.Parse("0f4f2c1e-0000-4000-8000-0000000000a3");
    public static readonly Guid RepoId = Guid.Parse("0f4f2c1e-0000-4000-8000-0000000000b1");
    public const string RepoName = "ees-edu/question-bank";

    public static readonly (string Id, string Login, string Name, string? Perm, string Role)[] People =
    [
        ("1001", "minh-tran", "Minh Trần", "admin", Roles.Owner),
        ("1002", "linh-nguyen", "Linh Nguyễn", "write", Roles.Member),
        ("1003", "an-pham", "An Phạm", "read", Roles.Member),
        ("1004", "khoa-le", "Khoa Lê", null, Roles.Member),
    ];

    private static Dictionary<string, string> ReadTree(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), File.ReadAllText);

    public static async Task RunAsync(IServiceProvider sp)
    {
        var config = sp.GetRequiredService<IConfiguration>();
        if (!config.GetValue("FakeGit:Enabled", false)) throw new InvalidOperationException("Demo seed requires FakeGit:Enabled=true (dev only).");
        var access = sp.GetRequiredService<AccessDbContext>();
        var fake = sp.GetRequiredService<FakeGitDbContext>();
        var projects = sp.GetRequiredService<ProjectsDbContext>();
        var ai = sp.GetRequiredService<AiDbContext>();
        var usage = sp.GetRequiredService<UsageDbContext>();
        var execution = sp.GetRequiredService<ExecutionDbContext>();
        var now = DateTimeOffset.UtcNow;
        var api = (config["App:PublicApiUrl"] ?? "http://localhost:5080").TrimEnd('/');

        if (await access.Orgs.AnyAsync(o => o.Id == OrgId)) { Console.WriteLine("Demo data already present."); return; }

        access.Orgs.Add(new Organization { Id = OrgId, Slug = "ees-edu", Name = "Ees edu", CreatedAt = now });
        access.GitServers.AddRange(
            new GitServer { Id = FakeServerId, Name = "GitHub nội bộ (git.ees.local)", Kind = "fake", WebUrl = $"{api}/dev/git/{FakeServerId}", ApiUrl = api, WebhookSecretRef = "fakegit-webhook", IsDefault = true,
                CapabilitiesJson = Json.Serialize(new GitCapabilities(true, true, true, true, true, true, true).ToMap()), LastProbeAt = now },
            new GitServer { Id = LegacyServerId, Name = "GitHub Enterprise Legacy (ghe.old.local)", Kind = "fake", WebUrl = $"{api}/dev/git/{LegacyServerId}", ApiUrl = api, WebhookSecretRef = "fakegit-webhook",
                CapabilitiesJson = Json.Serialize(new GitCapabilities(true, true, true, true, false, false, false).ToMap()), LastProbeAt = now },
            new GitServer { Id = GitHubComId, Name = "GitHub.com", Kind = "github", WebUrl = "https://github.com", ApiUrl = "https://api.github.com",
                OAuthClientId = config["GitHub:ClientId"], OAuthClientSecretRef = "github-oauth-secret", WebhookSecretRef = "github-webhook", AppTokenSecretRef = "github-app-token",
                CapabilitiesJson = Json.Serialize(new Dictionary<string, bool> { ["login"] = !string.IsNullOrEmpty(config["GitHub:ClientId"]), ["api"] = true, ["webhook"] = true, ["review"] = true, ["inlineComments"] = true, ["checks"] = true, ["draftPullRequests"] = true }) });

        var userIds = new Dictionary<string, Guid>();
        foreach (var p in People)
        {
            var u = new User { Id = Guid.NewGuid(), DisplayName = p.Name, CreatedAt = now };
            userIds[p.Login] = u.Id;
            access.Users.Add(u);
            access.Memberships.Add(new Membership { OrgId = OrgId, UserId = u.Id, Role = p.Role, JoinedAt = now });
            // Identity by (server, Git user id); the access token is stored at first login.
            access.Identities.Add(new GitIdentity { Id = Guid.NewGuid(), UserId = u.Id, GitServerId = FakeServerId, GitUserId = p.Id, Login = p.Login, Name = p.Name, LinkedAt = now });
            fake.Users.Add(new FakeUser { ServerId = FakeServerId, Id = p.Id, Login = p.Login, Name = p.Name });
            fake.Users.Add(new FakeUser { ServerId = LegacyServerId, Id = p.Id, Login = p.Login, Name = p.Name });
        }
        var managerUser = new User { Id = Guid.NewGuid(), DisplayName = "Quản lý Ees", Email = "quanly@ees.local", CreatedAt = now };
        access.Users.Add(managerUser);
        access.Memberships.Add(new Membership { OrgId = OrgId, UserId = managerUser.Id, Role = Roles.Admin, JoinedAt = now });
        var manager = new ManagerAccount { Id = Guid.NewGuid(), UserId = managerUser.Id, Username = "quanly", CreatedAt = now };
        manager.PasswordHash = sp.GetRequiredService<ManagerPasswords>().Hash(manager, config["Seed:ManagerPassword"] ?? throw new InvalidOperationException("Seed:ManagerPassword is required"));
        access.ManagerAccounts.Add(manager);
        await access.SaveChangesAsync();
        await AccessPolicy.SeedRoleMatrixAsync(access, OrgId);

        // Fake Git: repository history and PR #128.
        var root = Path.Combine(AppContext.BaseDirectory, "DemoRepo");
        var baseFiles = ReadTree(Path.Combine(root, "base"));
        var prFiles = ReadTree(Path.Combine(root, "pr"));
        var fakeRepo = new FakeRepo { Id = Guid.NewGuid(), ServerId = FakeServerId, FullName = RepoName, DefaultBranch = "develop" };
        fake.Repos.Add(fakeRepo);
        var baseSha = Hashing.Sha256Hex("base:" + Json.Serialize(baseFiles))[..40];
        var headSha = Hashing.Sha256Hex("pr:" + Json.Serialize(prFiles))[..40];
        fake.Commits.Add(new FakeCommit { Sha = baseSha, RepoId = fakeRepo.Id, Message = "Trang tạo bài tập", FilesJson = Json.Serialize(baseFiles), Author = "minh-tran", CreatedAt = now.AddDays(-3) });
        fake.Commits.Add(new FakeCommit { Sha = headSha, RepoId = fakeRepo.Id, ParentSha = baseSha, Message = "Thêm nhóm câu hỏi", FilesJson = Json.Serialize(prFiles), Author = "linh-nguyen", CreatedAt = now.AddHours(-6) });
        fake.Refs.Add(new FakeRef { RepoId = fakeRepo.Id, Branch = "develop", Sha = baseSha, Protected = true, AllowForcePush = false });
        fake.Refs.Add(new FakeRef { RepoId = fakeRepo.Id, Branch = "feature/question-group", Sha = headSha, Protected = false, AllowForcePush = true });
        fake.Pulls.Add(new FakePull
        {
            RepoId = fakeRepo.Id, Number = 128, Title = "Nhóm câu hỏi", AuthorLogin = "linh-nguyen", HeadBranch = "feature/question-group", BaseBranch = "develop", CreatedAt = now.AddHours(-6), UpdatedAt = now.AddHours(-1),
            Body = """
                ## Mô tả
                Thêm nhóm câu hỏi có dữ kiện chung cho trang Tạo bài tập.

                ## Tiêu chí nghiệm thu
                - [ ] Người dùng thêm được nhóm câu hỏi có "Dữ kiện chung"
                - [ ] Nút "Thêm nhóm" hiển thị đầy đủ ở viewport 390 px
                - [ ] API POST /api/groups trả 201 và nhóm mới
                - [ ] Không để lại log debug trong mã
                - [ ] Giao diện mượt

                ## Hướng dẫn test
                1. Mở /exercises/new
                2. Bấm "+ Thêm nhóm" và kiểm tra khối "Dữ kiện chung"

                ## Ghi chú tác giả
                - Đã test trên Chrome desktop
                """,
        });
        foreach (var p in People.Where(p => p.Perm is not null))
            fake.Grants.Add(new FakeGrant { RepoId = fakeRepo.Id, UserId = p.Id, Permission = p.Perm! });
        await fake.SaveChangesAsync();

        // Portal: connected repository with triggers, scenarios and runtime profile.
        projects.Repos.Add(new Repository { Id = RepoId, OrgId = OrgId, GitServerId = FakeServerId, Owner = "ees-edu", Name = "question-bank", DefaultBranch = "develop", ConnectedBy = userIds["minh-tran"], CreatedAt = now, WebhookInstalled = true });
        projects.Triggers.Add(new Trigger { Id = Guid.NewGuid(), RepoId = RepoId, Name = "PR vào develop", BranchesJson = "[\"develop\",\"release/*\"]", EventsJson = "[\"opened\",\"synchronize\",\"edited\",\"labeled\",\"manual\"]", PathsJson = "[\"public/**\",\"server.js\",\"lib/**\"]", LabelsJson = "[\"review\"]" });
        var api201 = new CheckScenario { Id = Guid.NewGuid(), RepoId = RepoId, Name = "API tạo nhóm", Kind = "http", ConfigJson = Json.Serialize(new { method = "POST", path = "/api/groups", body = new { title = "Nhóm kiểm thử" }, expectStatus = 201 }), CriteriaTagsJson = "[\"/api/groups\"]" };
        projects.Scenarios.AddRange(
            new CheckScenario { Id = Guid.NewGuid(), RepoId = RepoId, Name = "Thêm nhóm hiển thị ở 390 px", Kind = "playwright", CriteriaTagsJson = "[\"390\"]",
                ConfigJson = Json.Serialize(new { route = "/exercises/new", viewport = new[] { 390, 844 }, steps = new object[] { new { action = "expectVisibleInViewport", selector = "[data-testid=add-group]", name = "Nút Thêm nhóm không bị che hoặc cắt" } } }) },
            new CheckScenario { Id = Guid.NewGuid(), RepoId = RepoId, Name = "Tạo nhóm trên desktop", Kind = "playwright", CriteriaTagsJson = "[\"Dữ kiện chung\"]",
                ConfigJson = Json.Serialize(new { route = "/exercises/new", viewport = new[] { 1280, 800 }, steps = new object[] { new { action = "click", selector = "[data-testid=add-group]" }, new { action = "wait", ms = 300 }, new { action = "expectText", selector = "#items", text = "Dữ kiện chung" } } }) },
            api201,
            new CheckScenario { Id = Guid.NewGuid(), RepoId = RepoId, Name = "Unit test", Kind = "test", Command = "node --test", CriteriaTagsJson = "[\"unit\"]" });
        projects.Runtimes.Add(new RuntimeProfile
        {
            Id = Guid.NewGuid(), RepoId = RepoId, ToolsJson = "[\"web\",\"terminal\",\"http\"]",
            ConfigJson = Json.Serialize(new RuntimeConfig { StartCommand = "node server.js", ReadinessPath = "/health", HotReloadGlobs = ["public/**"], DefaultRoute = "/exercises/new", Routes = ["/exercises/new", "/"], Viewports = [[1280, 800], [390, 844]], Fixtures = ["fixtures/exercise.json"] }),
        });
        await projects.SaveChangesAsync();
        // CI on the PR head already ran the API scenario with the same configuration → the review reuses it.
        fake.Checks.Add(new FakeCheck { RepoId = fakeRepo.Id, Sha = headSha, Name = "API tạo nhóm", Conclusion = "success", ConfigHash = PrQuality.Review.ReviewHandler.ScenarioHash(api201), Summary = "POST /api/groups → 201", CompletedAt = now.AddHours(-5) });
        fake.Checks.Add(new FakeCheck { RepoId = fakeRepo.Id, Sha = headSha, Name = "ci / test", Conclusion = "success", Summary = "npm test", CompletedAt = now.AddHours(-5) });
        await fake.SaveChangesAsync();

        ai.Providers.Add(new AiProvider { Id = Guid.NewGuid(), OrgId = OrgId, Name = "Fixture (nội bộ)", Kind = "fixture", DefaultModel = "fixture-v1", Priority = 10, Enabled = true, UpdatedAt = now,
            DataClassesJson = Json.Serialize(new[] { DataClass.PrText, DataClass.Source, DataClass.Logs, DataClass.Screenshots, DataClass.Chat }) });
        ai.Providers.Add(new AiProvider { Id = Guid.NewGuid(), OrgId = OrgId, Name = "Claude (Anthropic)", Kind = "anthropic", DefaultModel = ModelCatalog.DefaultModel, Priority = 1, ApiKeySecretRef = "anthropic-api-key",
            Enabled = !string.IsNullOrEmpty(config["Secrets:anthropic-api-key"]), InputPricePerMTok = 0.10m, OutputPricePerMTok = 0.50m, UpdatedAt = now,
            TaskModelsJson = Json.Serialize(ModelCatalog.Presets[0].TaskModels),
            DataClassesJson = Json.Serialize(new[] { DataClass.PrText, DataClass.Source, DataClass.Logs, DataClass.Chat }) });
        await ai.SaveChangesAsync();

        usage.Quotas.Add(new Quota { Id = Guid.NewGuid(), OrgId = OrgId, Kind = "ai_cost_usd", Limit = 200 });
        usage.Quotas.Add(new Quota { Id = Guid.NewGuid(), OrgId = OrgId, RepoId = RepoId, Kind = "map_index", Limit = 30 });
        usage.Retention.AddRange(
            new RetentionPolicy { Id = Guid.NewGuid(), OrgId = OrgId, ArtifactKind = "screenshot", TtlDays = 30 },
            new RetentionPolicy { Id = Guid.NewGuid(), OrgId = OrgId, ArtifactKind = "trace", TtlDays = 14 },
            new RetentionPolicy { Id = Guid.NewGuid(), OrgId = OrgId, ArtifactKind = "log", TtlDays = 30 },
            new RetentionPolicy { Id = Guid.NewGuid(), OrgId = OrgId, ArtifactKind = "http", TtlDays = 30 });
        await usage.SaveChangesAsync();

        execution.Pools.Add(new RunnerPool { Id = Guid.NewGuid(), Name = "server-default", Kind = "server", Region = "asia-southeast1", Capacity = 4, Status = "online", LastHeartbeat = now });
        execution.Pools.Add(new RunnerPool { Id = Guid.NewGuid(), Name = "enterprise-runner (dự kiến)", Kind = "enterprise", Region = "on-prem", Capacity = 0, Status = "not_connected", LastHeartbeat = now });
        await execution.SaveChangesAsync();
        Console.WriteLine($"Seeded demo org, repo {RepoName} and PR #128 (head {headSha[..7]}).");
    }
}
