using System.Net.Http.Json;
using System.Net;
using System.Text.Json;

namespace PrQuality.Tests;

/// <summary>AI answers return at once, stream only to the person who asked, then are saved with their sources.</summary>
public sealed class AnswerTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static async Task<StreamReader> OpenStream(HttpClient c, CancellationToken ct)
    {
        var res = await c.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/v1/stream"), HttpCompletionOption.ResponseHeadersRead, ct);
        var reader = new StreamReader(await res.Content.ReadAsStreamAsync(ct));
        Assert.Equal("retry: 3000", await reader.ReadLineAsync(ct));
        return reader;
    }

    private static async Task<string> ReadDeltas(StreamReader r, string key, Func<string, bool> enough, CancellationToken ct)
    {
        var text = "";
        string? line;
        while (!enough(text) && (line = await r.ReadLineAsync(ct)) is not null)
            if (line.StartsWith("data: {\"key\"") && JsonDocument.Parse(line[6..]).RootElement is var d && d.GetProperty("key").GetString() == key)
                text += d.GetProperty("text").GetString();
        return text;
    }

    [Fact]
    public async Task Finding_question_returns_at_once_streams_to_the_asker_and_is_saved()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var finding = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items")[0].GetProperty("id").GetString();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var mine = await OpenStream(owner, cts.Token);

        var sent = await owner.PostAsJsonAsync($"/v1/findings/{finding}/agent", new { text = "Vì sao đây là lỗi?" });
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        var accepted = await sent.Data();
        Assert.Equal("answering", accepted.GetProperty("status").GetString());
        var reply = accepted.GetProperty("messageId").GetString()!;

        var streamed = await ReadDeltas(mine, reply, t => t.Length > 40, cts.Token);
        Assert.True(streamed.Length > 40);
        Assert.DoesNotContain("<<<DETAILS>>>", streamed);

        var saved = await Http.Eventually(() => owner.GetData($"/v1/findings/{finding}/agent"),
            l => l.EnumerateArray().Any(m => m.GetProperty("id").GetString() == reply && m.GetProperty("status").GetString() == "done"));
        var answer = saved.EnumerateArray().First(m => m.GetProperty("id").GetString() == reply);
        Assert.StartsWith(streamed.Trim()[..20], answer.GetProperty("text").GetString());
        Assert.NotNull(answer.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Project_question_streams_only_to_the_asker()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var colleague = await f.LoginAsync("linh-nguyen");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var mine = await OpenStream(owner, cts.Token);
        using var theirs = await OpenStream(colleague, cts.Token);

        var sent = await (await owner.PostAsJsonAsync("/v1/ask", new { text = "Nhóm câu hỏi được tạo ở đâu?" })).Data();
        var reply = sent.GetProperty("messageId").GetString()!;
        Assert.NotEmpty(await ReadDeltas(mine, reply, t => t.Length > 0, cts.Token));

        // The colleague's stream carries change notices but none of the answer text.
        using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var leaked = "";
        try { leaked = await ReadDeltas(theirs, reply, t => t.Length > 0, quiet.Token); } catch (OperationCanceledException) { }
        Assert.Empty(leaked);

        var history = await Http.Eventually(() => owner.GetData("/v1/ask/history"),
            h => h.EnumerateArray().Any(m => m.GetProperty("id").GetString() == reply && m.GetProperty("status").GetString() == "done"));
        Assert.Contains(history.EnumerateArray(), m => m.GetProperty("role").GetString() == "user");
        var tracePath = $"/v1/agent-runs?subject=ask:{reply}";
        var trace = await owner.GetData(tracePath);
        var explainer = Assert.Single(trace.EnumerateArray());
        Assert.Equal("explainer", explainer.GetProperty("role").GetString());
        Assert.Contains(explainer.GetProperty("steps").EnumerateArray(), step => step.GetProperty("kind").GetString() == "activity");
        Assert.Empty((await colleague.GetData(tracePath)).EnumerateArray());
    }
}
