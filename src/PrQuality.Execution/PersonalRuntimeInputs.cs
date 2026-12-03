using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using PrQuality.Shared;
using PrQuality.Access;

namespace PrQuality.Execution;

public sealed class PersonalRuntimeInput
{
    public Guid OrgId { get; set; }
    public Guid RepoId { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = "";
    public string ProtectedValue { get; set; } = "";
    public Guid Revision { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public readonly record struct PersonalRuntimeScope(Guid OrgId, Guid RepoId, Guid UserId);

/// <summary>Personal configuration is never available through the project's shared secret store.</summary>
public sealed class PersonalRuntimeInputs(ExecutionDbContext db, IDataProtectionProvider protection, IClock clock, AccessDbContext access)
{
    private IDataProtector Protector(PersonalRuntimeScope scope, string name) =>
        protection.CreateProtector("prq.personal-runtime-input.v1", scope.OrgId.ToString("N"), scope.RepoId.ToString("N"), scope.UserId.ToString("N"), name);

    internal async Task EstablishOwnerAsync(PersonalRuntimeScope scope, CurrentUserAccessor actor, CancellationToken ct)
    {
        var role = await access.Memberships.AsNoTracking().Where(m => m.OrgId == scope.OrgId && m.UserId == scope.UserId)
            .Select(m => m.Role).FirstOrDefaultAsync(ct) ?? throw AppException.NotFoundOrForbidden("cấu hình cá nhân");
        actor.UserId = scope.UserId;
        actor.OrgId = scope.OrgId;
        actor.Roles = [role];
        actor.IsAuthenticated = true;
    }

    public async Task LoadAsync(PersonalRuntimeScope scope, RunboxTrial trial, CancellationToken ct)
    {
        var names = trial.Missing().Select(f => f.Name).ToArray();
        if (names.Length == 0) return;
        var now = clock.UtcNow;
        var rows = await db.PersonalInputs.AsNoTracking().Where(r => r.OrgId == scope.OrgId && r.RepoId == scope.RepoId &&
            r.UserId == scope.UserId && names.Contains(r.Name) && (r.ExpiresAt == null || r.ExpiresAt > now)).ToListAsync(ct);
        foreach (var row in rows)
        {
            try { trial.UseSaved(row.Name, Protector(scope, row.Name).Unprotect(row.ProtectedValue), row.Revision); }
            catch (CryptographicException) { /* The value can be re-entered after a key change. */ }
        }
    }

    public async Task SaveAsync(PersonalRuntimeScope scope, IReadOnlyList<RunboxInput> requested, Dictionary<string, string> values,
        DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var trial = new RunboxTrial();
        trial.Add(requested.Select(f => f.Name), "startup");
        trial.Supply(values);
        if (values.Count == 0 || expiresAt <= clock.UtcNow)
            throw AppException.BadRequest("runbox_input_invalid", "Cần nhập ít nhất một giá trị và chọn thời điểm hết hạn trong tương lai.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var (name, value) in values.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var cipher = Protector(scope, name).Protect(value);
            await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO execution.personal_runtime_inputs (""OrgId"",""RepoId"",""UserId"",""Name"",""ProtectedValue"",""Revision"",""ExpiresAt"")
VALUES ({scope.OrgId},{scope.RepoId},{scope.UserId},{name},{cipher},{Guid.NewGuid()},{expiresAt})
ON CONFLICT (""OrgId"",""RepoId"",""UserId"",""Name"") DO UPDATE
SET ""ProtectedValue""=EXCLUDED.""ProtectedValue"", ""Revision""=EXCLUDED.""Revision"", ""ExpiresAt""=EXCLUDED.""ExpiresAt""", ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task InvalidateAsync(PersonalRuntimeScope scope, RunboxTrial trial, IEnumerable<string> names, CancellationToken ct)
    {
        foreach (var name in names.Distinct())
        {
            if (trial.ForgetSaved(name) is not { } revision) continue;
            var now = clock.UtcNow;
            await db.PersonalInputs.Where(r => r.OrgId == scope.OrgId && r.RepoId == scope.RepoId && r.UserId == scope.UserId &&
                r.Name == name && r.Revision == revision).ExecuteUpdateAsync(u => u.SetProperty(r => r.ExpiresAt, now), ct);
        }
    }
}
