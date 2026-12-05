using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PrQuality.Shared.Data;

namespace PrQuality.Shared.Jobs;

public static class JobStatus
{
    public const string Queued = "Queued", Running = "Running", Waiting = "Waiting", Succeeded = "Succeeded", Failed = "Failed", Cancelled = "Cancelled";
}

public sealed class Job
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Kind { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public string IdempotencyKey { get; set; } = "";
    public string? GroupKey { get; set; }
    public string Status { get; set; } = JobStatus.Queued;
    public int Attempt { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public string? LeaseOwner { get; set; }
    public Guid? LeaseToken { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset RunAfter { get; set; }
    public string? CheckpointJson { get; set; }
    public string? ResultJson { get; set; }
    public string? Error { get; set; }
    public string? WaitReason { get; set; }
    public bool CancelRequested { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class JobsDbContext(DbContextOptions<JobsDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "jobs";
    public DbSet<Job> Jobs => Set<Job>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Job>(e =>
        {
            e.ToTable("jobs");
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasIndex(x => new { x.Status, x.RunAfter });
            e.HasIndex(x => x.GroupKey);
        });
        base.OnModelCreating(b);
    }
}

/// <summary>Durable queue on PostgreSQL: idempotent enqueue, leased claims (SKIP LOCKED), fenced completion.</summary>
public sealed class JobQueue(JobsDbContext db, IClock clock, IConfiguration config, Notifier notifier)
{
    public async Task<(Job Job, bool Created)> EnqueueAsync(Guid orgId, string kind, object payload, string idempotencyKey,
        string? groupKey = null, DateTimeOffset? runAfter = null, int maxAttempts = 3, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var id = Guid.NewGuid();
        var rows = await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO jobs.jobs (""Id"",""OrgId"",""Kind"",""PayloadJson"",""IdempotencyKey"",""GroupKey"",""Status"",""Attempt"",""MaxAttempts"",""RunAfter"",""CancelRequested"",""CreatedAt"",""UpdatedAt"")
VALUES ({id},{orgId},{kind},{Json.Serialize(payload)}::jsonb,{idempotencyKey},{groupKey},{JobStatus.Queued},0,{maxAttempts},{runAfter ?? now},false,{now},{now})
ON CONFLICT (""IdempotencyKey"") DO NOTHING", ct);
        var job = await db.Jobs.AsNoTracking().FirstAsync(j => j.IdempotencyKey == idempotencyKey, ct);
        if (rows > 0) notifier.Publish("jobs");
        return (job, rows > 0);
    }

    /// <param name="only">Claim only these kinds (empty: any).</param>
    /// <param name="except">Never claim these kinds.</param>
    public async Task<Job?> ClaimAsync(string workerId, TimeSpan lease, CancellationToken ct, string[]? only = null, string[]? except = null)
    {
        only ??= []; except ??= [];
        var limit = config.GetValue("Worker:MaxConcurrentPerOrg", 4);
        var token = Guid.NewGuid();
        var now = clock.UtcNow;
        var claimed = await db.Jobs.FromSqlInterpolated($@"
UPDATE jobs.jobs j SET ""Status""='Running', ""Attempt""=j.""Attempt""+1, ""LeaseOwner""={workerId}, ""LeaseToken""={token},
  ""LeaseUntil""={now + lease}, ""UpdatedAt""={now}, ""WaitReason""=NULL
WHERE j.""Id"" = (
  SELECT c.""Id"" FROM jobs.jobs c
  WHERE ((c.""Status"" IN ('Queued','Waiting') AND c.""RunAfter"" <= {now}) OR (c.""Status""='Running' AND c.""LeaseUntil"" < {now}))
    AND NOT c.""CancelRequested""
    AND (cardinality({only}) = 0 OR c.""Kind"" = ANY({only})) AND NOT (c.""Kind"" = ANY({except}))
    AND (SELECT count(*) FROM jobs.jobs r WHERE r.""OrgId""=c.""OrgId"" AND r.""Status""='Running' AND r.""LeaseUntil"" >= {now}) < {limit}
  ORDER BY c.""RunAfter"", c.""CreatedAt"" FOR UPDATE SKIP LOCKED LIMIT 1)
RETURNING j.*").AsNoTracking().ToListAsync(ct);
        return claimed.FirstOrDefault();
    }


    public async Task<bool> RenewAsync(Guid id, Guid token, TimeSpan lease, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE jobs.jobs SET ""LeaseUntil""={clock.UtcNow + lease}
WHERE ""Id""={id} AND ""LeaseToken""={token} AND ""Status""='Running' AND NOT ""CancelRequested""", ct) == 1;

    public async Task<bool> CheckpointAsync(Guid id, Guid token, object checkpoint, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE jobs.jobs SET ""CheckpointJson""={Json.Serialize(checkpoint)}::jsonb, ""UpdatedAt""={clock.UtcNow}
WHERE ""Id""={id} AND ""LeaseToken""={token} AND ""Status""='Running'", ct) == 1;

    /// <summary>Fenced: only the current lease holder can complete; late results from a replaced worker are dropped.</summary>
    public async Task<bool> CompleteAsync(Guid id, Guid token, object? result, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE jobs.jobs SET ""Status""='Succeeded', ""ResultJson""={Json.Serialize(result)}::jsonb,
""LeaseToken""=NULL, ""LeaseUntil""=NULL, ""UpdatedAt""={clock.UtcNow}
WHERE ""Id""={id} AND ""LeaseToken""={token} AND ""Status""='Running'", ct) == 1;

    /// <summary>Releases the lease (and the runner) while waiting for CI, approval or quota.</summary>
    public async Task<bool> WaitAsync(Guid id, Guid token, DateTimeOffset until, string reason, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE jobs.jobs SET ""Status""='Waiting', ""RunAfter""={until}, ""WaitReason""={reason},
""Attempt""=GREATEST(""Attempt""-1,0), ""LeaseToken""=NULL, ""LeaseUntil""=NULL, ""UpdatedAt""={clock.UtcNow}
WHERE ""Id""={id} AND ""LeaseToken""={token} AND ""Status""='Running'", ct) == 1;

    public async Task<bool> FailAsync(Guid id, Guid token, string error, bool retryable, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null || job.LeaseToken != token) return false;
        var retry = retryable && job.Attempt < job.MaxAttempts;
        var backoff = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, job.Attempt)));
        var status = retry ? JobStatus.Queued : JobStatus.Failed;
        return await db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE jobs.jobs SET ""Status""={status}, ""Error""={error},
""RunAfter""={clock.UtcNow + backoff}, ""LeaseToken""=NULL, ""LeaseUntil""=NULL, ""UpdatedAt""={clock.UtcNow}
WHERE ""Id""={id} AND ""LeaseToken""={token}", ct) == 1;
    }

    /// <summary>Stops queued and running jobs of a group (e.g. old commit of a PR). Running handlers observe CancelRequested.</summary>
    public async Task<int> CancelGroupAsync(string groupKey, string? exceptIdempotencyKey, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE jobs.jobs SET ""CancelRequested""=true,
""Status""=CASE WHEN ""Status"" IN ('Queued','Waiting') THEN 'Cancelled' ELSE ""Status"" END, ""UpdatedAt""={clock.UtcNow}
WHERE ""GroupKey""={groupKey} AND ""Status"" IN ('Queued','Waiting','Running') AND ""IdempotencyKey"" <> {exceptIdempotencyKey ?? ""}", ct);

    public Task<int> RequestCancellationAsync(Guid id, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE jobs.jobs SET ""CancelRequested""=true,
""Status""=CASE WHEN ""Status"" IN ('Queued','Waiting') THEN 'Cancelled' ELSE ""Status"" END, ""UpdatedAt""={clock.UtcNow}
WHERE ""Id""={id} AND ""Status"" IN ('Queued','Waiting','Running')", ct);

    public async Task MarkCancelledAsync(Guid id, Guid token, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE jobs.jobs SET ""Status""='Cancelled', ""LeaseToken""=NULL, ""LeaseUntil""=NULL, ""UpdatedAt""={clock.UtcNow} WHERE ""Id""={id} AND ""LeaseToken""={token} AND ""Status""='Running'", ct);

    public Task<Job?> GetAsync(Guid id, CancellationToken ct) => db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);

    /// <summary>Earliest moment a job becomes claimable (due queued/waiting job or an expiring lease); null when the queue is idle.</summary>
    public async Task<DateTimeOffset?> NextDueAsync(CancellationToken ct)
    {
        var due = await db.Jobs.AsNoTracking()
            .Where(j => (j.Status == JobStatus.Queued || j.Status == JobStatus.Waiting) && !j.CancelRequested)
            .MinAsync(j => (DateTimeOffset?)j.RunAfter, ct);
        var lease = await db.Jobs.AsNoTracking().Where(j => j.Status == JobStatus.Running).MinAsync(j => j.LeaseUntil, ct);
        return due is null ? lease : lease is null ? due : (due < lease ? due : lease);
    }
}

public sealed class JobContext(Job job, JobQueue queue, CancellationToken ct)
{
    public Job Job { get; } = job;
    public Guid LeaseToken => Job.LeaseToken!.Value;
    public CancellationToken CancellationToken { get; } = ct;
    public T Payload<T>() where T : new() => Json.Deserialize(Job.PayloadJson, new T());
    public T Checkpoint<T>() where T : new() => Json.Deserialize(Job.CheckpointJson, new T());
    /// <summary>Persists progress; returns false when the lease was lost (stop working, results would be discarded).</summary>
    public Task<bool> SaveCheckpointAsync(object cp) => queue.CheckpointAsync(Job.Id, LeaseToken, cp, CancellationToken);
}

public abstract record JobOutcome
{
    public sealed record Done(object? Result) : JobOutcome;
    public sealed record WaitUntil(DateTimeOffset Until, string Reason) : JobOutcome;
    public sealed record Retry(string Error) : JobOutcome;
    public sealed record Fail(string Error) : JobOutcome;
    public sealed record Cancelled : JobOutcome;
}

public interface IJobHandler
{
    string Kind { get; }
    Task<JobOutcome> HandleAsync(JobContext ctx);
    /// <summary>Called once when the job has failed for good (no retry left), so the record it drives does not stay "in progress".</summary>
    Task OnFailedAsync(Job job, string error, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Background worker. Hosted by PrQuality.Worker in production, optionally inside the API for dev.</summary>
public sealed class JobWorker(IServiceScopeFactory scopes, IConfiguration config, Notifier notifier, ILogger<JobWorker> log) : BackgroundService
{
    private readonly string _id = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}" is var w && w.Length > 120 ? w[..120] : w;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var lease = TimeSpan.FromSeconds(config.GetValue("Worker:LeaseSeconds", 60));
        var parallel = config.GetValue("Worker:Parallelism", 2);
        // Long jobs (running the app on the runner, reading a whole repository) get their own slots, so reviews and chat
        // answers never queue behind them.
        var slowKinds = config.GetSection("Worker:SlowKinds").Get<string[]>() is { Length: > 0 } k ? k : ["run.verify", "runbox.setup", "repo.scan"];
        var slowParallel = config.GetValue("Worker:SlowParallelism", 2);
        var slow = new List<Task>();
        // While the queue is idle the worker sleeps until the next due job (at most IdlePollSeconds) instead of polling,
        // so a serverless database (e.g. Neon) can scale to zero (it suspends after 5 idle minutes). Jobs enqueued in this
        // process wake it immediately; scheduled jobs and expiring leases are waited for exactly.
        var idle = TimeSpan.FromSeconds(config.GetValue("Worker:IdlePollSeconds", 900));
        var minWait = TimeSpan.FromSeconds(2);
        var running = new List<Task>();
        while (!stop.IsCancellationRequested)
        {
            running.RemoveAll(t => t.IsCompleted);
            slow.RemoveAll(t => t.IsCompleted);
            var fastFree = running.Count < parallel;
            var slowFree = slow.Count < slowParallel;
            if (!fastFree && !slowFree)
            {
                await Task.WhenAny(running.Concat(slow).Append(Task.Delay(Timeout.Infinite, stop))).ContinueWith(_ => { });
                continue;
            }
            Job? job = null;
            var wait = minWait;
            try
            {
                using var scope = scopes.CreateScope();
                var queue = scope.ServiceProvider.GetRequiredService<JobQueue>();
                job = await queue.ClaimAsync(_id, lease, stop, only: fastFree ? null : slowKinds, except: slowFree ? null : slowKinds);
                if (job is null)
                {
                    var due = await queue.NextDueAsync(stop);
                    wait = due is null ? idle : due.Value - DateTimeOffset.UtcNow;
                    if (wait < minWait) wait = minWait;
                    if (wait > idle) wait = idle;
                }
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogWarning(ex, "Claim failed"); }
            if (job is not null) { (slowKinds.Contains(job.Kind) ? slow : running).Add(RunAsync(job, lease, stop)); continue; }
            var wake = notifier.WaitAsync("jobs", wait, stop);
            var busy = running.Concat(slow).ToList();
            await (busy.Count > 0 ? Task.WhenAny(busy.Append(wake)) : wake).ContinueWith(_ => { });
        }
        await Task.WhenAll(running.Concat(slow));
    }

    private async Task RunAsync(Job job, TimeSpan lease, CancellationToken stop)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var queue = sp.GetRequiredService<JobQueue>();
        var handler = sp.GetServices<IJobHandler>().FirstOrDefault(h => h.Kind == job.Kind);
        var token = job.LeaseToken!.Value;
        if (handler is null) { await queue.FailAsync(job.Id, token, $"No handler for {job.Kind}", false, stop); return; }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var renew = Task.Run(async () =>
        {
            using var renewScope = scopes.CreateScope();
            var q = renewScope.ServiceProvider.GetRequiredService<JobQueue>();
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(lease / 3, cts.Token); } catch { return; }
                if (!await q.RenewAsync(job.Id, token, lease, CancellationToken.None)) { cts.Cancel(); return; }
            }
        });
        JobOutcome outcome;
        try { outcome = await handler.HandleAsync(new JobContext(job, queue, cts.Token)); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { outcome = new JobOutcome.Cancelled(); }
        catch (Exception ex) { log.LogError(ex, "Job {Kind} {Id} failed", job.Kind, job.Id); outcome = new JobOutcome.Retry(Describe(ex)); }
        cts.Cancel();
        await renew;
        switch (outcome)
        {
            case JobOutcome.Done d:
                if (!await queue.CompleteAsync(job.Id, token, d.Result, CancellationToken.None))
                    log.LogWarning("Discarded late result of job {Id}: lease lost", job.Id);
                break;
            case JobOutcome.WaitUntil w: await queue.WaitAsync(job.Id, token, w.Until, w.Reason, CancellationToken.None); break;
            case JobOutcome.Retry r: await FailedAsync(r.Error, true); break;
            case JobOutcome.Fail f: await FailedAsync(f.Error, false); break;
            case JobOutcome.Cancelled: await queue.MarkCancelledAsync(job.Id, token, CancellationToken.None); break;
        }

        async Task FailedAsync(string error, bool retryable)
        {
            if (!await queue.FailAsync(job.Id, token, error, retryable, CancellationToken.None)) return;
            if (retryable && job.Attempt < job.MaxAttempts) return;
            try
            {
                using var failScope = scopes.CreateScope();
                var h = failScope.ServiceProvider.GetServices<IJobHandler>().First(x => x.Kind == job.Kind);
                await h.OnFailedAsync(job, error, CancellationToken.None);
            }
            catch (Exception ex) { log.LogError(ex, "Failure handler of job {Kind} {Id} failed", job.Kind, job.Id); }
        }
    }

    /// <summary>The message with its inner exceptions ("saving the entity changes" alone says nothing about the cause).</summary>
    internal static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null && parts.Count < 4; e = e.InnerException)
            if (!parts.Contains(e.Message)) parts.Add(e.Message);
        var text = string.Join(" → ", parts);
        return text.Length > 2000 ? text[..2000] : text;
    }
}
