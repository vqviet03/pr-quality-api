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
}

public sealed record ModuleRegistration(string Module, Type ContextType, System.Reflection.Assembly Assembly);
