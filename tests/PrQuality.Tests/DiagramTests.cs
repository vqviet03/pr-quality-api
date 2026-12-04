using System.Net;
using System.Text.Json;
using PrQuality.Review;

namespace PrQuality.Tests;

public sealed class DiagramTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_finding_and_its_solution_are_explained_with_clickable_diagrams()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var reader = await f.LoginAsync("an-pham");
        var finding = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().First(x => x.GetProperty("filePath").ValueKind == JsonValueKind.String);
        var id = finding.GetProperty("id").GetString()!;

        // The first view starts it; the diagram comes back with the code of each node and the bug path marked.
        var first = await reader.GetData($"/v1/findings/{id}/diagram");
        Assert.Contains(first.GetProperty("status").GetString(), new[] { "pending", "ready" });
        var ready = await Http.Eventually(() => reader.GetData($"/v1/findings/{id}/diagram"), x => x.GetProperty("status").GetString() != "pending", 60);
        Assert.Equal("ready", ready.GetProperty("status").GetString());
        var diagram = ready.GetProperty("content").GetProperty("diagram");
        var nodes = diagram.GetProperty("nodes").EnumerateArray().ToList();
        Assert.Contains(nodes, n => n.GetProperty("bug").GetBoolean());
        var withCode = nodes.First(n => n.GetProperty("code").ValueKind == JsonValueKind.Object).GetProperty("code");
        Assert.NotEmpty(withCode.GetProperty("lines").EnumerateArray());
        Assert.Equal(finding.GetProperty("filePath").GetString(), withCode.GetProperty("path").GetString());

        // Only someone who can operate may redo it.
        Assert.Equal("action_denied", await (await reader.Post($"/v1/findings/{id}/diagram")).ErrorCode());
        Assert.Equal("pending", (await (await owner.Post($"/v1/findings/{id}/diagram")).Data()).GetProperty("status").GetString());
        await Http.Eventually(() => owner.GetData($"/v1/findings/{id}/diagram"), x => x.GetProperty("status").GetString() == "ready", 60);

        // A solution gets the same kind of diagram before and after the fix, with what the fix changes.
        var solution = await Http.Eventually(async () => (await owner.GetData($"/v1/findings/{id}/solutions"))[0], s => s.GetProperty("draft").ValueKind == JsonValueKind.Object, 120);
        var sid = solution.GetProperty("id").GetString()!;
        await owner.GetData($"/v1/solutions/{sid}/diagram");
        var fix = await Http.Eventually(() => owner.GetData($"/v1/solutions/{sid}/diagram"), x => x.GetProperty("status").GetString() != "pending", 60);
        Assert.Equal("ready", fix.GetProperty("status").GetString());
        var content = fix.GetProperty("content");
        Assert.Equal(content.GetProperty("before").GetProperty("kind").GetString(), content.GetProperty("after").GetProperty("kind").GetString());
        Assert.NotEmpty(content.GetProperty("changes").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/v1/solutions/{Guid.NewGuid()}/diagram")).StatusCode);
    }

    [Fact]
    public void A_diagram_must_connect_real_nodes_and_mark_the_bug_path()
    {
        DiagramNodeAnswer N(string id, bool bug = false, string? path = null, int? line = null) => new(id, "Bước " + id, "step", path, line, null, null, bug);
        var ok = new DiagramAnswer("flow", "Luồng", "Tóm tắt", [N("a"), N("b", true, "src/a.js", 3), N("c")], [new("a", "b", null, false), new("b", "c", "lỗi", true)], null);
        Assert.Empty(Diagrams.Check(ok, "diagram", true));
        var broken = ok with { Edges = [new("a", "zz", null, false)], Nodes = [N("a"), N("a"), N("c", path: "/etc/passwd")] };
        var errors = Diagrams.Check(broken, "diagram", true);
        Assert.Contains(errors, e => e.Contains("a→zz"));
        Assert.Contains(errors, e => e.Contains("duy nhất"));
        Assert.Contains(errors, e => e.Contains("đường dẫn tương đối"));
        Assert.Contains(errors, e => e.Contains("bug=true"));
        var table = new DiagramAnswer("table", "So sánh", "Tóm tắt", [], [], new(["Đầu vào", "Kết quả"], [["0", "lỗi"], ["1", "đúng"]], [0]));
        Assert.DoesNotContain(Diagrams.Check(table, "diagram", true), e => e.Contains("table"));
    }
}
