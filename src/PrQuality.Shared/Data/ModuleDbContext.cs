using Microsoft.EntityFrameworkCore;

namespace PrQuality.Shared.Data;

/// <summary>
/// Each bounded context owns its DbContext, its PostgreSQL schema and its SQL migrations
/// (embedded <c>Migrations/*.sql</c>). Contexts may point to the same instance with separate roles.
/// </summary>
public abstract class ModuleDbContext(DbContextOptions options) : DbContext(options)
{
    public abstract string Schema { get; }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        foreach (var e in b.Model.GetEntityTypes())
        foreach (var p in e.GetProperties())
        {
            if (p.ClrType == typeof(string) && p.GetMaxLength() is null && p.GetColumnType() is null && !p.Name.EndsWith("Json"))
                p.SetMaxLength(p.Name is "Content" or "Body" or "Text" or "Before" or "After" or "PatchText" or "Summary" or "Description" ? null : 512);
            if (p.Name.EndsWith("Json") && p.ClrType == typeof(string)) p.SetColumnType("jsonb");
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess) { FitLengths(); return base.SaveChanges(acceptAllChangesOnSuccess); }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default) { FitLengths(); return base.SaveChangesAsync(acceptAllChangesOnSuccess, ct); }

    /// <summary>
    /// Text longer than its column (an AI title, an error message) is shortened with "…" instead of failing the whole save, which would
    /// otherwise throw away a review or scan that is otherwise complete.
    /// </summary>
    private void FitLengths()
    {
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
            foreach (var p in entry.Properties)
                if (p.Metadata.ClrType == typeof(string) && p.Metadata.GetMaxLength() is int max && p.CurrentValue is string v && v.Length > max)
                    p.CurrentValue = v[..(max - 1)] + "…";
        }
    }
}

public sealed record ModuleRegistration(string Module, Type ContextType, System.Reflection.Assembly Assembly);
