using PrQuality.Api;
using PrQuality.Shared.Data;

var builder = WebApplication.CreateBuilder(args);
builder.AddPrQuality();
var app = builder.Build();

if (args.Contains("--migrate") || args.Contains("--seed-demo") || args.Contains("--bootstrap") || args.Contains("--emit-sql"))
{
    using var scope = app.Services.CreateScope();
    if (args.Contains("--emit-sql"))
    {
        foreach (var (module, sql) in scope.ServiceProvider.GetRequiredService<Migrator>().GenerateScripts())
            Console.WriteLine($"-- ===== {module} =====\n{sql}");
        return;
    }
    if (args.Contains("--migrate")) await scope.ServiceProvider.GetRequiredService<Migrator>().MigrateAsync();
    if (args.Contains("--seed-demo")) await DemoSeed.RunAsync(scope.ServiceProvider);
    if (args.Contains("--bootstrap")) await ProductionBootstrap.RunAsync(scope.ServiceProvider);
    if (!args.Contains("--serve")) return;
}

app.UsePrQuality();
app.Run();

public partial class Program;
