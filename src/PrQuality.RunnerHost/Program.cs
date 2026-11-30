using PrQuality.Runner;

var builder = WebApplication.CreateBuilder(args);
// Cloud Run passes the port in PORT.
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port) builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Services.AddRunnerService();
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024 * 1024);
var app = builder.Build();

var c = app.Configuration;
if (string.IsNullOrEmpty(c["Runner:Service:Token"]) && string.IsNullOrEmpty(c["Runner:Service:AllowedCallers"]))
    app.Logger.LogWarning("No caller is allowed: set Runner:Service:Token, or Runner:Service:AllowedCallers on Cloud Run. Every runner call is refused.");

app.MapGet("/healthz", (LocalSandboxRunner r) => Results.Ok(new { status = "ok", isolation = r.Isolation }));
app.Logger.LogInformation("Runner {Id} ready; workspace isolation: {Isolation}", app.Services.GetRequiredService<LocalSandboxRunner>().Id, app.Services.GetRequiredService<LocalSandboxRunner>().Isolation);
app.MapRunnerService();
app.Run();
