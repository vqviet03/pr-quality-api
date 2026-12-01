using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PrQuality.Shared.Realtime;

/// <summary>"Something about these records changed": entity name and ids only, never content. Clients refetch through the API.</summary>
public sealed record ChangeNotice(Guid? OrgId, string Entity, string[] Ids);

/// <summary>Part of an answer being written for one user (e.g. an AI reply); delivered only to that user's open tabs.</summary>
public sealed record TextDelta(Guid UserId, string Key, string Text);

/// <summary>In-process fan-out of change notices to open browser streams (one channel per connection).</summary>
public sealed class ChangeFeed
{
    private readonly ConcurrentDictionary<Guid, Channel<object>> _subscribers = new();

    public (Guid Id, ChannelReader<object> Reader) Subscribe()
    {
        var channel = Channel.CreateBounded<object>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        var id = Guid.NewGuid();
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id) { if (_subscribers.TryRemove(id, out var c)) c.Writer.TryComplete(); }

    public int Subscribers => _subscribers.Count;

    public void Publish(ChangeNotice notice) { foreach (var c in _subscribers.Values) c.Writer.TryWrite(notice); }

    public void Publish(TextDelta delta) { foreach (var c in _subscribers.Values) c.Writer.TryWrite(delta); }
}

/// <summary>
/// Publishes a notice for every saved insert, update or delete, so open pages update without polling.
/// High-volume records that no page shows live (sessions, audit, usage, keys, Runbox events with their own stream) are skipped.
/// </summary>
public sealed class ChangeFeedInterceptor(ChangeFeed feed) : SaveChangesInterceptor
{
    private static readonly HashSet<string> Ignored =
    [
        "Session", "OAuthState", "GitIdentity", "AuditEntry", "UsageRecord", "AgentRun", "DataProtectionKeyRow", "ArtifactBlob", "SecretRow",
        "RunboxEvent", "WebhookDelivery", "Job", "CodeFile", "CodeFingerprint", "CodeSymbol", "CodeRef", "CostLine", "UsageLine", "CostResource", "CostActivity",
    ];
    private static readonly string[] KeyProperties = ["Id", "PrId", "RepoId", "RunId", "SolutionId", "FindingId", "SessionId", "ReviewRunId", "RequirementId"];
    private readonly ConditionalWeakTable<DbContext, List<ChangeNotice>> _pending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        Capture(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result) { Flush(eventData.Context); return result; }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
    {
        Flush(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) { if (eventData.Context is { } c) _pending.Remove(c); }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken ct = default)
    {
        if (eventData.Context is { } c) _pending.Remove(c);
        return Task.CompletedTask;
    }

    private void Capture(DbContext? context)
    {
        if (context is null) return;
        var list = _pending.GetOrCreateValue(context);
        foreach (var e in context.ChangeTracker.Entries())
        {
            if (e.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            var name = e.Metadata.ClrType.Name;
            if (Ignored.Contains(name) || name.StartsWith("Fake", StringComparison.Ordinal)) continue;
            Guid? org = e.Metadata.FindProperty("OrgId") is { } op && e.Property(op.Name).CurrentValue is Guid g ? g : null;
            var ids = KeyProperties.Select(k => e.Metadata.FindProperty(k) is { } p ? e.Property(p.Name).CurrentValue : null)
                .Where(v => v is Guid gv && gv != Guid.Empty).Select(v => v!.ToString()!).Distinct().ToArray();
            list.Add(new ChangeNotice(org, name, ids));
        }
    }

    private void Flush(DbContext? context)
    {
        if (context is null || !_pending.TryGetValue(context, out var list)) return;
        _pending.Remove(context);
        foreach (var n in list) feed.Publish(n);
    }
}
