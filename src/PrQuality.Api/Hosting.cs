using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Fixes;
using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Review;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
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
        var keys = c["DataProtection:KeysPath"];
        var dp = s.AddDataProtection().SetApplicationName("pr-quality");
        if (!string.IsNullOrEmpty(keys)) dp.PersistKeysToFileSystem(new DirectoryInfo(keys));
        s.AddShared(c).AddAi(c).AddUsage(c).AddAccess(c).AddProjects(c).AddExecution(c).AddReview(c).AddFixes(c);
        s.AddHostedService<ArtifactJanitor>();
        if (c.GetValue("Worker:Enabled", true)) s.AddHostedService<JobWorker>();
        s.AddHealthChecks();
    }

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
                TransientAiException t => (503, "ai_unavailable", "Dịch vụ AI tạm gián đoạn. Dữ liệu đã lưu vẫn xem được; thao tác sẽ thử lại sau.", (object?)null),
                _ => (500, "internal_error", "Đã có lỗi phía máy chủ.", (object?)null),
            };
            if (status >= 500 && ex is not AppException) app.Logger.LogError(ex, "Unhandled");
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

        app.MapOpenApi("/openapi/v1.json");
        app.MapHealthChecks("/healthz");
        app.MapAccess();
        app.MapProjects();
        app.MapExecution();
        app.MapReview();
        app.MapFixes();
        app.MapAdmin();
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
