using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Api;
using PrQuality.Projects;
using PrQuality.Projects.Git;

namespace PrQuality.Tests;

/// <summary>
/// Evidence a person can trust at a glance: problems measured on the rendered page (no AI) are framed on an annotated image,
/// the whole scenario is recorded on video, and content inside inner scroll areas is part of the full-page screenshot.
/// </summary>
public sealed class EvidenceSignalsTests(ConfiguredRunnerFactory factory) : IClassFixture<ConfiguredRunnerFactory>
{
    [Fact]
    public async Task A_browser_check_measures_layout_problems_marks_them_records_video_and_opens_inner_scroll_areas()
    {
        var (owner, pr) = await Flows.Reviewed(factory);
        using var scope = factory.Services.CreateScope();
        var project = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var sha = await project.Pulls.Where(p => p.Id == Guid.Parse(pr)).Select(p => p.HeadSha).SingleAsync();
        var git = scope.ServiceProvider.GetRequiredService<FakeGitDbContext>();
        var commit = await git.Commits.SingleAsync(c => c.Sha == sha);
        var original = commit.FilesJson;
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(original)!;
        // A toolbar cut by the right edge, text cut without "…", a broken image, and a list of 60 rows in a 200px scroll area.
        files["server.js"] = """
            require('node:http').createServer((req, res) => {
                if (req.url === '/health') { res.end('ready'); return; }
                res.setHeader('content-type', 'text/html');
                const rows = Array.from({ length: 60 }, (_, i) => '<li style="height:30px">Dòng ' + (i + 1) + '</li>').join('');
                res.end('<meta name="viewport" content="width=device-width"><body style="margin:0;font:16px sans-serif"><h1 id="ready">Trang thử</h1>' +
                  '<div style="display:flex;gap:8px;white-space:nowrap"><button style="flex:0 0 260px">Nhập từ ngân hàng</button><button id="cut" style="flex:0 0 260px">Thêm nhóm câu hỏi</button></div>' +
                  '<div style="width:80px;overflow:hidden;white-space:nowrap">Một dòng chữ rất dài bị cắt</div>' +
                  '<img src="/missing.png" alt="Logo" width="40" height="40">' +
                  '<ul id="list" style="height:200px;overflow:auto;margin:0">' + rows + '</ul></body>');
            }).listen(process.env.PORT);
            """;
        commit.FilesJson = JsonSerializer.Serialize(files);
        await git.SaveChangesAsync();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
            var scenario = new CheckScenario
            {
                Id = Guid.NewGuid(), RepoId = DemoSeed.RepoId, Name = "Trial signals", Kind = "playwright",
                ConfigJson = JsonSerializer.Serialize(new { route = "/", readySelector = "#ready", dataTimeoutMs = 5000, viewport = new[] { 390, 700 }, steps = Array.Empty<object>() }),
            };
            db.Scenarios.Add(scenario);
            await db.SaveChangesAsync();
            var opened = await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { scenario.Id } })).Data();
            var done = await Http.Eventually(() => owner.GetData($"/v1/runs/{opened.GetProperty("id").GetString()}"),
                x => x.GetProperty("run").GetProperty("status").GetString() is "Passed" or "Failed" or "Error", 120);

            var visual = done.GetProperty("run").GetProperty("results")[0].GetProperty("visual");
            var signals = visual.GetProperty("signals").EnumerateArray().Select(x => x.GetProperty("kind").GetString()).ToList();
            Assert.Contains("offscreen", signals);
            Assert.Contains("clipped_text", signals);
            Assert.Contains("broken_image", signals);
            // Objective measurements are confirmed observations, with where they are.
            var observations = visual.GetProperty("observations").EnumerateArray().ToList();
            Assert.Contains(observations, o => o.GetProperty("certainty").GetString() == "confirmed" && o.GetProperty("location").GetString()!.Contains("cut"));
            Assert.Equal("issues", visual.GetProperty("status").GetString());

            var artifacts = done.GetProperty("artifacts").EnumerateArray().ToList();
            Assert.Contains(artifacts, a => a.GetProperty("kind").GetString() == "annotated");
            Assert.Contains(artifacts, a => a.GetProperty("kind").GetString() == "video");

            // The 60 rows of the 200px list are all in the full-page screenshot: it is far taller than the 700px viewport.
            var shot = artifacts.First(a => a.GetProperty("kind").GetString() == "screenshot");
            var bytes = await owner.GetByteArrayAsync(shot.GetProperty("url").GetString()!.TrimStart('/'));
            var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];   // PNG IHDR height (device pixels)
            Assert.True(height > 60 * 30, $"Ảnh cao {height}px, chưa chứa hết danh sách.");
        }
        finally
        {
            commit.FilesJson = original;
            await git.SaveChangesAsync();
        }
    }
}
