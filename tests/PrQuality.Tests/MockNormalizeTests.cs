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
