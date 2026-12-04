using System.Text.RegularExpressions;
using PrQuality.AI;

namespace PrQuality.Tests;

/// <summary>
/// Every agent answers to a closed contract: no free-form object anywhere, so the provider enforces the whole shape (structured
/// outputs) instead of leaving it to the prompt. The contracts are found in the code itself, so a new agent is checked too.
/// </summary>
public sealed class ClosedSchemaTests
{
    [Fact]
    public void Every_agent_contract_is_a_closed_schema()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PrQuality.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var names = Directory.EnumerateFiles(Path.Combine(root!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"(?:RunStructuredAsync|DetailsAsync)<(?<t>[A-Za-z][A-Za-z0-9_.]*)>").Select(m => m.Groups["t"].Value))
            .Where(n => n != "T").Distinct().ToList();
        Assert.True(names.Count >= 20, $"found only {names.Count} contracts");
        var types = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name?.StartsWith("PrQuality") == true)
            .SelectMany(a => { try { return a.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { return e.Types.OfType<Type>(); } }).ToList();
        foreach (var name in names)
        {
            var type = types.FirstOrDefault(t => t.Name == name.Split('.')[^1]);
            Assert.True(type is not null, $"{name}: type not found");
            Assert.False(AiSchema.IsOpen(AiSchema.For(type!)), $"{name}: has a free-form object; give it a shape so the provider can enforce it.");
        }
    }

    [Fact]
    public void Enums_from_the_task_restrict_the_schema_and_leave_its_shape_alone()
    {
        var schema = AiSchema.For<PrQuality.Review.ReviewAnswer>();
        var restricted = AiSchema.Restrict(schema, new Dictionary<string, IReadOnlyCollection<string>> { ["verdicts.code"] = ["R-1", "R-2"], ["findings.requirementCode"] = ["R-1"] });
        Assert.Equal(["R-1", "R-2"], restricted["properties"]!["verdicts"]!["items"]!["properties"]!["code"]!["enum"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("R-1", restricted["properties"]!["findings"]!["items"]!["properties"]!["requirementCode"]!.ToJsonString());
        Assert.Null(schema["properties"]!["verdicts"]!["items"]!["properties"]!["code"]!["enum"]);       // the cached schema is untouched
        Assert.Equal(AiSchema.Shape(schema).ToJsonString(), AiSchema.Shape(restricted).ToJsonString());   // one schema key per shape
        var bad = System.Text.Json.JsonDocument.Parse("""{"summary":"x","verdicts":[{"code":"R-9","status":"passed","rationale":"x","sources":[]}],"findings":[],"previous":[]}""").RootElement;
        Assert.Contains(AiSchema.Check(bad, restricted), e => e.Contains("R-9") && e.Contains("R-1 | R-2"));
    }
}

public sealed class ProfileJsonTests
{
    [Fact]
    public void Missing_optional_profile_settings_keep_the_defaults()
    {
        var schema = AiSchema.For<PrQuality.Execution.EnvProposalAnswer>();
        // A stand-in that gives only a start command and a mock path: the reshaped answer must not turn the gaps into "" or 0.
        var raw = System.Text.Json.Nodes.JsonNode.Parse("""{"supported":true,"profile":{"startCommand":"node server.js","env":{"A":"1"},"mocks":[{"id":"m1","name":"M","path":"/api/x","description":"d","body":"[]","headers":{"x-a":"b"}}]}}""");
        var conformed = AiSchema.Conform(raw, schema)!.ToJsonString();
        Assert.Empty(AiSchema.Check(System.Text.Json.JsonDocument.Parse(conformed).RootElement, schema));
        var answer = System.Text.Json.JsonSerializer.Deserialize<PrQuality.Execution.EnvProposalAnswer>(conformed, PrQuality.Shared.Json.Options)!;
        var rc = PrQuality.Execution.RunboxProfiles.FromJson(answer.ToProposal().Profile, new PrQuality.Runner.RuntimeConfig());
        Assert.Equal("default", rc.RunnerKind);
        Assert.Equal("1", rc.Env["A"]);
        Assert.Equal(200, rc.Mocks.Single().Status);
        Assert.Equal("GET", rc.Mocks.Single().Method);
        Assert.Equal("b", rc.Mocks.Single().Headers["x-a"]);
        Assert.True(rc.ReadinessTimeoutSeconds >= 10);
    }
}
