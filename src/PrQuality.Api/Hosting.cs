using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using PrQuality.Access;
using PrQuality.Costs;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Fixes;
using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Review;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Platform;
using PrQuality.Usage;

namespace PrQuality.Api;

public static class Hosting
{
    public static void AddPrQuality(this WebApplicationBuilder b)
    {
        var c = b.Configuration;
        var s = b.Services;
        s.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        s.AddOpenApi();
        s.AddProblemDetails();
        s.AddPrqDataProtection(c);
        s.AddShared(c).AddAi(c).AddUsage(c).AddCosts(c).AddAccess(c).AddProjects(c).AddExecution(c).AddReview(c).AddFixes(c);
        s.AddHostedService<ArtifactJanitor>();
        s.AddHostedService<DataRepairs>();
        if (c.GetValue("Worker:Enabled", true)) s.AddHostedService<JobWorker>();
        s.AddHealthChecks();
    }

    private static async Task LogRequest(HttpContext ctx, int status)
    {
        if (ctx.Items.ContainsKey(PrQuality.Usage.AuditSink.AuditedKey) && status < 400) return;
        var route = (ctx.GetEndpoint() as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText ?? ctx.Request.Path.Value;
        var target = route?.Contains("/preview/") == true ? route : ctx.Request.Path.Value;
        var action = status is 401 or 403 ? "request.denied" : status >= 400 ? "request.failed" : "request.completed";
        try
        {
            await ctx.RequestServices.GetRequiredService<IAuditSink>().WriteAsync(action, "http", target,
                new { method = ctx.Request.Method, route, status });
        }
        catch (Exception ex) { LogAuditFailure(ctx, ex); }
    }

    private static void LogAuditFailure(HttpContext ctx, Exception ex) =>
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Audit").LogWarning(ex, "Request audit failed");

    public static void UsePrQuality(this WebApplication app)
    {
        var config = app.Configuration;
        FakeGitEndpoints.UseSecrets(app.Services.GetRequiredService<ISecretStore>());
        app.UseExceptionHandler(e => e.Run(async ctx =>
        {
            var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
            var (status, code, message, details) = ex switch
            {
                AppException a => (a.Status, a.Code, a.Message, a.Details),
                BadHttpRequestException b => (400, "bad_request", "Yêu cầu không hợp lệ.", (object?)null),
                PrQuality.Runner.WorkspaceGoneException => (409, "runbox_not_running", "Môi trường không còn trên runner (runner đã khởi động lại). Mở lại phiên.", (object?)null),
                TransientAiException t => (503, "ai_unavailable", "Dịch vụ AI tạm gián đoạn. Dữ liệu đã lưu vẫn xem được; thao tác sẽ thử lại sau.", (object?)null),
                _ => (500, "internal_error", "Đã có lỗi phía máy chủ.", (object?)null),
            };
            if (status >= 500 && ex is not AppException) app.Logger.LogError(ex, "Unhandled");
            // The quota's amounts (limit, spent) are for managers who see costs; others learn that the limit was reached.
            if (code == "quota_exceeded" && details is not null)
            {
                var policy = ctx.RequestServices.GetService<PrQuality.Access.AccessPolicy>();
                var costs = false;
                try { costs = policy is not null && await policy.HasAsync(PrQuality.Access.Permissions.CostsView); } catch { /* not signed in */ }
                if (!costs) details = null;
            }
            ctx.Response.StatusCode = status;
            await ctx.Response.WriteAsJsonAsync(new { error = new { code, message, details } });
        }));

        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "same-origin";
            var path = ctx.Request.Path.Value ?? "";
            // Runbox preview is framed by the Portal (same origin); everything else may not be framed.
            ctx.Response.Headers["X-Frame-Options"] = path.Contains("/preview") ? "SAMEORIGIN" : "DENY";
            var current = ctx.RequestServices.GetRequiredService<CurrentUserAccessor>();
            await ctx.RequestServices.GetRequiredService<SessionService>().ResolveAsync(ctx, current);
            // CSRF: state-changing API calls must carry a custom header (not sendable cross-site without CORS).
            var unsafeMethod = !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && !HttpMethods.IsOptions(ctx.Request.Method);
            var exempt = path.StartsWith("/v1/webhooks/") || path.EndsWith("/close") || path.Contains("/preview/");
            if (unsafeMethod && path.StartsWith("/v1/") && !exempt && ctx.Request.Headers["X-PRQ-CSRF"] != "1")
            {
                ctx.Response.StatusCode = 403;
                await ctx.Response.WriteAsJsonAsync(new { error = new { code = "csrf", message = "Thiếu header chống giả mạo yêu cầu." } });
                return;
            }
            await next();
        });

        // Every state-changing API call is audited, including refused ones (401/403). Handlers that write a detailed
        // entry mark the request so it is not logged twice; noisy or separately logged routes are skipped.
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            var mutating = !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && !HttpMethods.IsOptions(ctx.Request.Method);
            var skip = !mutating || !path.StartsWith("/v1/") || path.StartsWith("/v1/webhooks/") || path.StartsWith("/v1/dev/")
                || path.EndsWith("/heartbeat") || path.EndsWith("/notifications/read");
            if (skip) { await next(); return; }
            int status;
            try { await next(); status = ctx.Response.StatusCode; }
            catch (AppException ex) { status = ex.Status; await LogRequest(ctx, status); throw; }
            catch { await LogRequest(ctx, 500); throw; }
            await LogRequest(ctx, status);
        });

        // One stream per open tab: "these records changed" notices (no content). Pages refetch what they show; the client
        // closes the stream while the tab is hidden and refetches when it comes back. No database access while idle.
        app.MapGet("/v1/stream", async (HttpContext http, PrQuality.Shared.Realtime.ChangeFeed feed, ICurrentUser user, AccessPolicy policy) =>
        {
            policy.RequireMember();
            var ct = http.RequestAborted;
            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            await http.Response.WriteAsync("retry: 3000\nevent: hello\ndata: {}\n\n", ct);
            await http.Response.Body.FlushAsync(ct);
            var (subscription, reader) = feed.Subscribe();
            try
            {
                Task<bool>? waiting = null;
                while (!ct.IsCancellationRequested)
                {
                    waiting ??= reader.WaitToReadAsync(ct).AsTask();
                    if (await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(25), ct)) != waiting)
                    {
                        await http.Response.WriteAsync(": ping\n\n", ct);
                        await http.Response.Body.FlushAsync(ct);
                        continue;
                    }
                    if (!await waiting) break;
                    waiting = null;
                    await Task.Delay(120, ct);   // coalesce bursts (a review writes many rows) into one message
                    var batch = new Dictionary<string, HashSet<string>>();
                    var deltas = new List<(string Key, System.Text.StringBuilder Text)>();
                    while (reader.TryRead(out var item))
                    {
                        if (item is PrQuality.Shared.Realtime.ChangeNotice n && (n.OrgId is null || n.OrgId == user.OrgId))
                            (batch.TryGetValue(n.Entity, out var ids) ? ids : batch[n.Entity] = []).UnionWith(n.Ids);
                        else if (item is PrQuality.Shared.Realtime.TextDelta d && d.UserId == user.UserId)
                        {
                            if (deltas.Count > 0 && deltas[^1].Key == d.Key) deltas[^1].Text.Append(d.Text);
                            else deltas.Add((d.Key, new System.Text.StringBuilder(d.Text)));
                        }
                    }
                    foreach (var (key, text) in deltas)
                        await http.Response.WriteAsync($"event: delta\ndata: {Json.Serialize(new { key, text = text.ToString() })}\n\n", ct);
                    if (batch.Count > 0)
                        await http.Response.WriteAsync($"event: change\ndata: {Json.Serialize(new { changes = batch.Select(kv => new { entity = kv.Key, ids = kv.Value }) })}\n\n", ct);
                    if (deltas.Count > 0 || batch.Count > 0) await http.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
            finally { feed.Unsubscribe(subscription); }
        });

        app.MapOpenApi("/openapi/v1.json");
        app.MapHealthChecks("/healthz");
        app.MapAccess();
        app.MapProjects();
        app.MapRepoRoles();
        app.MapAgentTrace();
        app.MapExecution();
        app.MapReview();
        app.MapFixes();
        app.MapAdmin();
        app.MapAgents();
        app.MapProjectSkills();
        app.MapCosts();
        if (config.GetValue("FakeGit:Enabled", false)) app.MapFakeGit();
        var web = config["App:StaticRoot"];
        if (!string.IsNullOrEmpty(web) && Directory.Exists(web))
        {
            var files = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetFullPath(web));
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
            app.MapFallback(async ctx =>
            {
                if (ctx.Request.Path.StartsWithSegments("/v1")) { ctx.Response.StatusCode = 404; return; }
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.SendFileAsync(files.GetFileInfo("index.html"));
            });
        }
    }
}
