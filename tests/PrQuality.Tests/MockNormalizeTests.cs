using System.Text.Json;
using System.Text.Json.Nodes;
using PrQuality.Execution;
using PrQuality.Runner;
using PrQuality.Shared;

namespace PrQuality.Tests;

/// <summary>A mock written the way a model writes it (empty fields, headers as a list, body as JSON) is taken and served as meant.</summary>
public sealed class MockNormalizeTests
{
    [Fact]
    public void A_mock_with_empty_fields_header_list_and_json_body_is_accepted_and_readable_by_the_runner()
    {
        var rc = new RuntimeConfig { StartCommand = "x", Mocks = [new MockDef { Id = "me", Path = "/v1/me", Body = "{}" }] };
        var patch = JsonNode.Parse("""
            {"mocks":[{"id":"me","name":"Me","target":"app-api","method":"GET","path":"/v1/me","status":"200",
              "headers":[{"name":"content-type","value":"application/json"}],"body":{"orgs":[{"id":"o1"}]},
              "delayMs":null,"scenarios":null,"active":null,"usedBy":null}]}
            """)!.AsObject();
        var next = RunboxProfiles.Apply(rc, patch);
        var me = Assert.Single(next.Mocks);
        Assert.Equal(200, me.Status);
        Assert.Equal(0, me.DelayMs);
        Assert.Equal("application/json", me.Headers["content-type"]);
        Assert.Contains("\"orgs\"", me.Body);
        Assert.Empty(me.Scenarios);
        // What the runner reads back from the workspace.
        var served = Assert.Single(JsonSerializer.Deserialize<List<MockDef>>(Json.Serialize(next.Mocks), RunnerService.Json)!);
        Assert.Equal("/v1/me", served.Path);
    }
}

/// <summary>What the browser reports, read back: a blocked or failed request has no status.</summary>
public sealed class PageEvidenceTests
{
    [Theory]
    [InlineData("fetch", 404, true)]
    [InlineData("http", 404, true)]
    [InlineData("document", 404, false)]
    [InlineData("fetch", 200, false)]
    public void Classifies_missing_data_independently_of_a_missing_capture_selector(string type, int status, bool shouldRepair)
    {
        var page = new PageEvidence("/projects/1/skills", [1280, 800], "Missing selector", [],
            [new("GET", "/v1/repos/1/skills", type, status, "app")], null, null, 0)
        { CaptureIssue = "target_missing" };
        Assert.Equal(shouldRepair, page.Suspect);
    }

    [Fact]
    public void Requests_without_a_status_are_read_as_problems_not_as_an_error()
    {
        var result = JsonDocument.Parse("""
            {"status":"passed","steps":[],"console":[],"captureError":null,"capturedRoute":"/projects",
             "network":[{"method":"GET","url":"http://127.0.0.1:1/v1/me","type":"fetch","status":200,"outcome":"mock","mock":"me"},
                        {"method":"GET","url":"https://api.github.com/user","type":"fetch","status":null,"outcome":"blocked"},
                        {"method":"POST","url":"http://127.0.0.1:1/v1/x","type":"xhr","status":null,"outcome":"failed","error":"net::ERR_ABORTED"}],
             "page":{"title":"PRQ","text":"Dự án","elements":null}}
            """).RootElement;
        var page = PageEvidence.From(result, "/projects", [1280, 800], null);
        Assert.Equal(3, page.Network.Count);
        Assert.Null(page.Network[1].Status);
        Assert.Equal(2, page.Network.Count(n => n.Bad));
        Assert.Equal(0, page.Elements);
        Assert.Contains("blocked", page.Describe());
    }
}
