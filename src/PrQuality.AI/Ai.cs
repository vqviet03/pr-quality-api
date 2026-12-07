using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PrQuality.Shared;
using PrQuality.Shared.Data;

namespace PrQuality.AI;

/// <summary>Data classes an agent may send to a provider. A provider only receives classes it is approved for.</summary>
public static class DataClass
{
    public const string PrText = "pr_text", Source = "source", Logs = "logs", Screenshots = "screenshots", Chat = "chat";
}

/// <summary>Agent roles with their own data scope, tool permissions and limits. Backend grants tools; prompts never do.</summary>
public sealed record AgentRole(string Name, string PromptVersion, string[] DataClasses, string[] Tools, int MaxTokens, int MaxToolCalls, TimeSpan Timeout, bool LightReasoning = false)
{
    public static readonly AgentRole PrReader = new("pr_reader", "pr-reader/v1", [DataClass.PrText], ["read_pr", "read_docs"], 4000, 4, TimeSpan.FromMinutes(2), LightReasoning: true);
    public static readonly AgentRole Reviewer = new("reviewer", "reviewer/v1", [DataClass.PrText, DataClass.Source, DataClass.Logs], ["read_source", "read_diff", "read_ci"], 8000, 12, TimeSpan.FromMinutes(5));
    public static readonly AgentRole VerificationPlanner = new("verification_planner", "planner/v1", [DataClass.PrText], ["list_scenarios"], 2000, 2, TimeSpan.FromMinutes(1), LightReasoning: true);
    public static readonly AgentRole Explainer = new("explainer", "explainer/v1", [DataClass.PrText, DataClass.Source, DataClass.Logs, DataClass.Chat], ["read_report", "read_source", "read_logs"], 3000, 6, TimeSpan.FromMinutes(2));
    public static readonly AgentRole FixProposer = new("fix_proposer", "fixer/v1", [DataClass.Source, DataClass.Logs, DataClass.Chat], ["read_source", "write_workspace", "run_tests"], 8000, 20, TimeSpan.FromMinutes(5));
    public static readonly AgentRole ProjectMapper = new("project_mapper", "mapper/v1", [DataClass.Source], ["read_tree", "read_source"], 6000, 30, TimeSpan.FromMinutes(5));
    /// <summary>Sets up and repairs Runbox environments (commands, environment, mocks) and lists the places to check for a pull request.</summary>
    // Its workspace is its test machine: it may run commands, call the app and start it again, which takes time and calls.
    public static readonly AgentRole RunboxEnv = new("runbox_env", "runbox-env/v1", [DataClass.Source, DataClass.Logs, DataClass.PrText], ["read_source", "read_logs", "write_profile", "run_in_workspace"], 8000, 30, TimeSpan.FromMinutes(20));
    /// <summary>Threat model, security checklist and source-to-sink traces, for pull requests and repository scans.</summary>
    public static readonly AgentRole SecurityReviewer = new("security_reviewer", "security/v1", [DataClass.PrText, DataClass.Source, DataClass.Logs], ["read_source", "read_diff"], 12000, 30, TimeSpan.FromMinutes(8));
    /// <summary>Tries to disprove each security finding by reading the code before it is reported.</summary>
    /// <summary>Tries to disprove every other finding (logic, requirements, quality) by reading the code before it is reported.</summary>
    public static readonly AgentRole FindingRefuter = new("finding_refuter", "finding-refuter/v1", [DataClass.Source], ["read_source"], 4000, 10, TimeSpan.FromMinutes(4));
    public static readonly AgentRole SecurityRefuter = new("security_refuter", "security-refuter/v1", [DataClass.Source], ["read_source"], 4000, 15, TimeSpan.FromMinutes(5));
    /// <summary>
    /// Checks a solution in place of a tester: works out what the change can affect, writes tests for exactly that, judges the
    /// results (screenshots too, when the provider may receive them) and says what still fails.
    /// </summary>
    public static readonly AgentRole SolutionChecker = new("solution_checker", "checker/v1", [DataClass.PrText, DataClass.Source, DataClass.Logs], ["read_source", "read_logs", "view_screenshots"], 6000, 8, TimeSpan.FromMinutes(3));
    public static readonly AgentRole VisualInspector = new("visual_inspector", "visual-inspector/v1", [DataClass.Screenshots, DataClass.PrText, DataClass.Logs], [], 1800, 0, TimeSpan.FromMinutes(1));
    /// <summary>Reads a failed AI-written test and corrects the test when it, not the product, is at fault.</summary>
    public static readonly AgentRole TestDoctor = new("test_doctor", "test-doctor/v1", [DataClass.PrText, DataClass.Source, DataClass.Logs, DataClass.Screenshots], [], 6000, 0, TimeSpan.FromMinutes(3));
    public static IEnumerable<AgentRole> All => [TestDoctor, PrReader, Reviewer, VerificationPlanner, Explainer, FixProposer, ProjectMapper, RunboxEnv, SecurityReviewer, SecurityRefuter, FindingRefuter, SolutionChecker, VisualInspector];
}

public sealed class AiProvider
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "fixture"; // anthropic | gemini | fixture
    public string DefaultModel { get; set; } = "";
    public string TaskModelsJson { get; set; } = "{}";
    public string DataClassesJson { get; set; } = "[]";
    public int Priority { get; set; }
    public bool Enabled { get; set; } = true;
    public string? ApiKeySecretRef { get; set; }
    /// <summary>Fallback price for models the catalog does not list and that have no override.</summary>
    public decimal InputPricePerMTok { get; set; }
    public decimal OutputPricePerMTok { get; set; }
    /// <summary>Price overrides per model ({model: {input, output, cacheRead}}), e.g. a company discount.</summary>
    public string ModelPricesJson { get; set; } = "{}";
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Organization settings for how much code a review may send to the model, set in the portal.</summary>
public sealed class AiSettings
{
    public Guid OrgId { get; set; }
    /// <summary>Budget for code chosen automatically around the diff (estimated tokens).</summary>
    public int ReviewContextTokens { get; set; } = Defaults.ReviewContextTokens;
    /// <summary>How many times the reviewer may read more code itself (read_file, find_symbol). 0 turns the tools off.</summary>
    public int ReviewToolCalls { get; set; } = Defaults.ReviewToolCalls;
    public DateTimeOffset UpdatedAt { get; set; }

    public static class Defaults { public const int ReviewContextTokens = 20_000, ReviewToolCalls = 6; }
}

public sealed class AgentRun
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid? RepoId { get; set; }
    public string Role { get; set; } = "";
    public string PromptVersion { get; set; } = "";
    public string ProviderName { get; set; } = "";
    public string Model { get; set; } = "";
    public string PolicyJson { get; set; } = "{}";
    public string SourcesJson { get; set; } = "[]";
    public string? FallbackFrom { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheWriteTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public decimal CostUsd { get; set; }
    public string Status { get; set; } = "Running";
    public string? Error { get; set; }
    public long DurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>The task this run worked for, e.g. review_run:{id}, solution:{id}, finding:{id}, runbox:{id}; shown in its trace panel.</summary>
    public string? Subject { get; set; }
}

/// <summary>One visible step of an agent run: start, a tool call (what it read or searched), the answer, or an error.</summary>
public sealed class AgentStep
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public int Seq { get; set; }
    /// <summary>start | tool | done | error</summary>
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Detail { get; set; } = "";
    public long DurationMs { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// The task the agent calls in this async flow belong to. Callers wrap their work in <c>using var _ = AgentSubject.Use("review_run:" + id)</c>;
/// every run started inside is tagged with it, so the task's page can show what the agent did.
/// </summary>
public static class AgentSubject
{
    private static readonly AsyncLocal<string?> Value = new();
    public static string? Current => Value.Value;

    public static IDisposable Use(string subject)
    {
        var previous = Value.Value;
        Value.Value = subject;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable { public void Dispose() => Value.Value = previous; }
}

public sealed class AiDbContext(DbContextOptions<AiDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "ai";
    public DbSet<AiProvider> Providers => Set<AiProvider>();
    public DbSet<AgentRun> AgentRuns => Set<AgentRun>();
    public DbSet<AgentStep> AgentSteps => Set<AgentStep>();
    public DbSet<AiSettings> Settings => Set<AiSettings>();
    public DbSet<AgentProfile> Agents => Set<AgentProfile>();
    public DbSet<AgentGroup> AgentGroups => Set<AgentGroup>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<SkillVersion> SkillVersions => Set<SkillVersion>();
    public DbSet<AgentSkill> AgentSkills => Set<AgentSkill>();
    public DbSet<ProjectSkillOff> ProjectSkillsOff => Set<ProjectSkillOff>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AiProvider>(e => { e.ToTable("providers"); e.HasIndex(x => new { x.OrgId, x.Name }).IsUnique(); });
        b.Entity<AgentRun>(e => { e.ToTable("agent_runs"); e.HasIndex(x => new { x.OrgId, x.CreatedAt }); e.HasIndex(x => new { x.OrgId, x.Subject }); e.Property(x => x.CostUsd).HasPrecision(12, 6); });
        b.Entity<AgentStep>(e => { e.ToTable("agent_steps"); e.HasIndex(x => new { x.RunId, x.Seq }); e.Property(x => x.Detail).HasMaxLength(2000); });
        b.Entity<AiSettings>(e => { e.ToTable("settings"); e.HasKey(x => x.OrgId); });
        b.Entity<AgentProfile>(e => { e.ToTable("agents"); e.HasKey(x => new { x.OrgId, x.Role }); e.Property(x => x.Avatar).HasMaxLength(AgentProfiles.MaxAvatarBytes * 2); e.Property(x => x.Persona).HasMaxLength(AgentProfiles.MaxPersona); });
        b.Entity<AgentGroup>(e => { e.ToTable("agent_groups"); e.HasIndex(x => x.OrgId); });
        b.Entity<Skill>(e => { e.ToTable("skills"); e.HasIndex(x => new { x.OrgId, x.RepoId }); });
        b.Entity<SkillVersion>(e => { e.ToTable("skill_versions"); e.HasKey(x => new { x.SkillId, x.Version }); });
        b.Entity<AgentSkill>(e => { e.ToTable("agent_skills"); e.HasIndex(x => new { x.OrgId, x.Role, x.SkillId, x.RepoId }).IsUnique(); });
        b.Entity<ProjectSkillOff>(e => { e.ToTable("project_skills_off"); e.HasKey(x => new { x.RepoId, x.Role, x.SkillId }); });
        b.Entity<AiProvider>().Property(x => x.InputPricePerMTok).HasPrecision(10, 4);
        b.Entity<AiProvider>().Property(x => x.OutputPricePerMTok).HasPrecision(10, 4);
        base.OnModelCreating(b);
    }
}

public sealed record ModelRequest(AgentRole Role, string Model, string System, string User, object? Context, int MaxTokens)
{
    /// <summary>Stable text sent before <see cref="System"/> and marked for prompt caching (repository summary, rules).</summary>
    public string? CachedPrefix { get; init; }
    public IReadOnlyList<AgentTool> Tools { get; init; } = [];
    /// <summary>Runs one tool call; returns the text given back to the model.</summary>
    public Func<string, System.Text.Json.JsonElement, CancellationToken, Task<string>>? OnTool { get; init; }
    public int MaxToolCalls { get; init; }
    /// <summary>Images sent with the user message (e.g. screenshots to judge); only for roles that may receive screenshots.</summary>
    public IReadOnlyList<ModelImage> Images { get; init; } = [];
    /// <summary>Images the last tool call produced (e.g. a screenshot of the page it opened), sent with its result; taken once.</summary>
    public Func<IReadOnlyList<ModelImage>>? TakeToolImages { get; init; }
    /// <summary>JSON Schema the answer must follow (structured outputs), from <see cref="AiSchema"/>; null for free text.</summary>
    public System.Text.Json.Nodes.JsonObject? OutputSchema { get; init; }
}

/// <summary>How answers shown in a chat may be formatted.</summary>
public static class AiFormats
{
    /// <summary>
    /// Lets the model add one small visual when it helps (a diagram, a before/after comparison, a mini chart). The page shows it
    /// in an isolated frame without network access, so it must be self-contained.
    /// </summary>
    public const string VisualHint = "When a picture explains better than words, you may add one fenced code block with the language html-visual holding a small, " +
        "self-contained HTML fragment (inline CSS and SVG only; no external files, links, forms or network requests; at most about 60 lines).";
}

/// <summary>An image given to the model, with a caption saying what it shows (e.g. "before · /groups · 390px").</summary>
public sealed record ModelImage(string MediaType, byte[] Data, string Caption);

/// <summary>A tool the backend grants an agent call. <see cref="Properties"/> is the JSON schema of each input property.</summary>
public sealed record AgentTool(string Name, string Description, IReadOnlyDictionary<string, object> Properties, string[] Required);

/// <summary>Extra options for one agent call: a cacheable prompt prefix and tools with a call limit.</summary>
public sealed record AgentCallOptions(string? CachedPrefix = null, IReadOnlyList<AgentTool>? Tools = null,
    Func<string, System.Text.Json.JsonElement, CancellationToken, Task<string>>? OnTool = null, int MaxToolCalls = 0, IReadOnlyList<ModelImage>? Images = null,
    System.Text.Json.Nodes.JsonObject? OutputSchema = null, string? Activity = null,
    IReadOnlyDictionary<string, IReadOnlyCollection<string>>? Enums = null, Func<IReadOnlyList<ModelImage>>? TakeToolImages = null);
public sealed record ModelResponse(string Text, long InputTokens, long OutputTokens, long CacheWriteTokens = 0, long CacheReadTokens = 0)
{
    public int ToolCalls { get; init; }
    public TokenUsage Usage => new(InputTokens, OutputTokens, CacheWriteTokens, CacheReadTokens);
}

public interface IModelProvider
{
    string Kind { get; }
    Task<ModelResponse> CompleteAsync(AiProvider config, ModelRequest request, CancellationToken ct);

    /// <summary>Streams text as it is generated; providers without streaming deliver the whole text once.</summary>
    async Task<ModelResponse> StreamAsync(AiProvider config, ModelRequest request, Func<string, Task> onText, CancellationToken ct)
    {
        var res = await CompleteAsync(config, request, ct);
        await onText(res.Text);
        return res;
    }
}

/// <summary>Deterministic responses for dev/test (no data leaves the server). Each role registers a responder.</summary>
public interface IFixtureResponder
{
    string Role { get; }
    string Respond(ModelRequest request);
}

public sealed class FixtureModelProvider(IEnumerable<IFixtureResponder> responders) : IModelProvider
{
    public string Kind => "fixture";
    public Task<ModelResponse> CompleteAsync(AiProvider config, ModelRequest r, CancellationToken ct)
    {
        var responder = responders.FirstOrDefault(x => x.Role == r.Role.Name)
            ?? throw new InvalidOperationException($"No fixture responder for {r.Role.Name}");
        var text = responder.Respond(r);
        // A stand-in written before the contracts answers in its own shape: reshape it to the schema (content stays as written).
        if (r.OutputSchema is { } schema && AiSchema.Extract(text) is { } json && AiSchema.Check(json, schema).Count > 0)
            text = AiSchema.Conform(System.Text.Json.Nodes.JsonNode.Parse(json.GetRawText()), schema)!.ToJsonString(Json.Options);
        return Task.FromResult(new ModelResponse(text, ((r.CachedPrefix?.Length ?? 0) + r.System.Length + r.User.Length) / 4, text.Length / 4));
    }

    /// <summary>Emits the fixture answer in small chunks, like a model streaming tokens.</summary>
    public async Task<ModelResponse> StreamAsync(AiProvider config, ModelRequest r, Func<string, Task> onText, CancellationToken ct)
    {
        var res = await CompleteAsync(config, r, ct);
        for (var i = 0; i < res.Text.Length; i += 24)
        {
            await onText(res.Text.Substring(i, Math.Min(24, res.Text.Length - i)));
            await Task.Delay(15, ct);
        }
        return res;
    }
}

/// <summary>Claude via the official Anthropic SDK. API key comes from the secret store, never from the DB.</summary>
public sealed class AnthropicModelProvider(ISecretStore secrets, IConfiguration config) : IModelProvider
{
    public string Kind => "anthropic";

    /// <summary>AI:AnthropicBaseUrl routes calls through a company gateway or proxy; default is the Anthropic API.</summary>
    /// <summary>
    /// One client per key and address, kept for the life of the process: a new client per call opened a new connection (and TLS
    /// handshake) for every call and every tool turn. The SDK retries once (default was twice): a brief overload or rate limit
    /// is absorbed here, which matters for answers that are not retried by the job queue (chat, explanations); beyond that
    /// AgentRunner falls back to the next provider and review jobs retry with backoff.
    /// </summary>
    private AnthropicClient Client(string key)
    {
        var url = config["AI:AnthropicBaseUrl"] is { Length: > 0 } u ? u : null;
        return Clients.GetOrAdd((key, url), k => k.Url is null
            ? new AnthropicClient { ApiKey = k.Key, MaxRetries = 1 }
            : new AnthropicClient { ApiKey = k.Key, BaseUrl = k.Url, MaxRetries = 1 });
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Key, string? Url), AnthropicClient> Clients = new();

    public async Task<ModelResponse> CompleteAsync(AiProvider config, ModelRequest r, CancellationToken ct)
    {
        var key = secrets.Get(config.ApiKeySecretRef) ?? throw new TransientAiException($"Missing secret {config.ApiKeySecretRef}");
        var client = Client(key);
        try
        {
            var messages = new List<MessageParam> { FirstMessage(r) };
            long input = 0, output = 0, cacheWrite = 0, cacheRead = 0;
            var calls = 0;
            while (true)
            {
                // Out of tool calls: one last turn without tools makes the model answer with what it has.
                var allowTools = r.Tools.Count > 0 && r.OnTool is not null && calls < r.MaxToolCalls;
                Message response;
                try { response = await client.Messages.Create(BuildParams(r, messages, allowTools), ct); }
                catch (Anthropic.Exceptions.AnthropicBadRequestException ex) when (r.OutputSchema is not null && !NoSchema.ContainsKey(SchemaKey(r))
                    && System.Text.RegularExpressions.Regex.IsMatch(ex.Message, "output_config|format|schema", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    // The model does not take this schema: ask without it (this schema only; the others keep theirs); the app still
                    // checks the answer against the contract.
                    NoSchema[SchemaKey(r)] = true;
                    response = await client.Messages.Create(BuildParams(r, messages, allowTools), ct);
                }
                input += response.Usage.InputTokens; output += response.Usage.OutputTokens;
                cacheWrite += response.Usage.CacheCreationInputTokens ?? 0; cacheRead += response.Usage.CacheReadInputTokens ?? 0;
                if (response.StopReason == "refusal") throw new TransientAiException("Model declined the request (refusal)");
                if (response.StopReason != "tool_use" || !allowTools)
                {
                    var text = string.Concat(response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
                    return new ModelResponse(text, input, output, cacheWrite, cacheRead) { ToolCalls = calls };
                }
                // Echo the assistant turn (thinking blocks unchanged), then answer every tool call in one user turn.
                var assistant = new List<ContentBlockParam>();
                var results = new List<ContentBlockParam>();
                foreach (var block in response.Content)
                {
                    if (block.TryPickText(out var text)) assistant.Add(new TextBlockParam { Text = text.Text });
                    else if (block.TryPickThinking(out var thinking)) assistant.Add(new ThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
                    else if (block.TryPickRedactedThinking(out var redacted)) assistant.Add(new RedactedThinkingBlockParam { Data = redacted.Data });
                    else if (block.TryPickToolUse(out var use))
                    {
                        assistant.Add(new ToolUseBlockParam { ID = use.ID, Name = use.Name, Input = use.Input });
                        calls++;
                        string result;
                        try { result = await r.OnTool!(use.Name, System.Text.Json.JsonSerializer.SerializeToElement(use.Input), ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { result = $"Error: {ex.Message}"; }
                        var images = r.TakeToolImages?.Invoke() ?? [];
                        if (images.Count == 0) results.Add(new ToolResultBlockParam { ToolUseID = use.ID, Content = result });
                        else
                        {
                            // The tool's text, then each image it produced (a screenshot the agent looks at itself).
                            var parts = new List<Block> { new TextBlockParam { Text = result } };
                            foreach (var img in images) parts.Add(new ImageBlockParam { Source = new Base64ImageSource { Data = Convert.ToBase64String(img.Data), MediaType = img.MediaType } });
                            results.Add(new ToolResultBlockParam { ToolUseID = use.ID, Content = parts });
                        }
                    }
                }
                messages.Add(new AssistantMessageParam { Content = assistant });
                messages.Add(new UserMessageParam { Content = results });
            }
        }
        catch (Anthropic.Exceptions.AnthropicRateLimitException ex) { throw new TransientAiException(ex.Message); }
        catch (Anthropic.Exceptions.Anthropic5xxException ex) { throw new TransientAiException(ex.Message); }
        catch (HttpRequestException ex) { throw new TransientAiException(ex.Message); }
    }

    /// <summary>The user turn: the text, then each image after its caption.</summary>
    public static UserMessageParam FirstMessage(ModelRequest r)
    {
        if (r.Images.Count == 0) return new UserMessageParam { Content = r.User };
        var blocks = new List<ContentBlockParam> { new TextBlockParam { Text = r.User } };
        foreach (var img in r.Images)
        {
            blocks.Add(new TextBlockParam { Text = $"Image: {img.Caption}" });
            blocks.Add(new ImageBlockParam { Source = new Base64ImageSource { Data = Convert.ToBase64String(img.Data), MediaType = img.MediaType } });
        }
        return new UserMessageParam { Content = blocks };
    }

    /// <summary>
    /// Request for one turn. The stable prefix (repository summary, rules) is its own system block with a cache breakpoint, and
    /// top-level automatic caching caches the rest of the conversation, so each tool-call turn re-reads the earlier turns from
    /// the cache instead of paying full input price for them.
    /// </summary>
    /// <summary>Schemas a model refused (400), per model and schema: asked again without it, the app still checks the answer.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> NoSchema = new();

    /// <summary>One schema on one model. Enums from the task's data make schemas differ per call, so the key is the shape without them.</summary>
    public static string SchemaKey(ModelRequest r) => r.Model + "|" + (r.OutputSchema is { } s ? Hashing.Sha256Hex(AiSchema.Shape(s).ToJsonString())[..16] : "");

    public static MessageCreateParams BuildParams(ModelRequest r, List<MessageParam> messages, bool allowTools)
    {
        var system = new List<TextBlockParam>();
        if (!string.IsNullOrEmpty(r.CachedPrefix)) system.Add(new TextBlockParam { Text = r.CachedPrefix, CacheControl = new CacheControlEphemeral() });
        system.Add(new TextBlockParam { Text = r.System });
        var p = new MessageCreateParams
        {
            Model = r.Model,
            MaxTokens = r.MaxTokens,
            System = system,
            OutputConfig = new OutputConfig
            {
                Effort = r.Role.LightReasoning ? Effort.Low : Effort.Medium,
                // Structured outputs: the answer must follow the contract's JSON Schema.
                Format = r.OutputSchema is { } schema && !AiSchema.IsOpen(schema) && !NoSchema.ContainsKey(SchemaKey(r))
                    ? new JsonOutputFormat { Schema = schema.ToDictionary(kv => kv.Key, kv => System.Text.Json.JsonSerializer.SerializeToElement(kv.Value)) }
                    : null,
            },
            Messages = messages,
            CacheControl = new CacheControlEphemeral(),
        };
        if (r.Tools.Count > 0)
        {
            // Tools stay declared on every turn (changing them would invalidate the cache); the last turn only forbids calling them.
            p = p with
            {
                Tools = r.Tools.Select(t => (ToolUnion)new Tool
                {
                    Name = t.Name, Description = t.Description,
                    InputSchema = new() { Properties = t.Properties.ToDictionary(kv => kv.Key, kv => System.Text.Json.JsonSerializer.SerializeToElement(kv.Value)), Required = t.Required },
                }).ToList(),
                ToolChoice = allowTools ? new ToolChoiceAuto() : new ToolChoiceNone(),
            };
        }
        return p;
    }

    /// <summary>Streams text deltas to the caller as Claude generates them (chat replies, explanations).</summary>
    public async Task<ModelResponse> StreamAsync(AiProvider config, ModelRequest r, Func<string, Task> onText, CancellationToken ct)
    {
        var key = secrets.Get(config.ApiKeySecretRef) ?? throw new TransientAiException($"Missing secret {config.ApiKeySecretRef}");
        var client = Client(key);
        var text = new System.Text.StringBuilder();
        long input = 0, output = 0, cacheWrite = 0, cacheRead = 0;
        var refused = false;
        try
        {
            var parameters = BuildParams(r with { Tools = [] }, [new UserMessageParam { Content = r.User }], false);
            await foreach (var e in client.Messages.CreateStreaming(parameters, ct))
            {
                if (e.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var chunk))
                {
                    text.Append(chunk.Text);
                    await onText(chunk.Text);
                }
                else if (e.TryPickStart(out var start))
                {
                    input = start.Message.Usage.InputTokens;
                    cacheWrite = start.Message.Usage.CacheCreationInputTokens ?? 0;
                    cacheRead = start.Message.Usage.CacheReadInputTokens ?? 0;
                }
                else if (e.TryPickDelta(out var md)) { output = md.Usage.OutputTokens; refused |= md.Delta.StopReason == "refusal"; }
            }
        }
        catch (Anthropic.Exceptions.AnthropicRateLimitException ex) { throw new TransientAiException(ex.Message); }
        catch (Anthropic.Exceptions.Anthropic5xxException ex) { throw new TransientAiException(ex.Message); }
        catch (HttpRequestException ex) { throw new TransientAiException(ex.Message); }
        if (refused) throw new TransientAiException("Model declined the request (refusal)");
        return new ModelResponse(text.ToString(), input, output, cacheWrite, cacheRead);
    }
}

public sealed class TransientAiException(string message) : Exception(message);

public sealed record AgentResult(string Text, Guid RunId, string Provider, string Model, bool UsedFallback);

/// <summary>
/// Runs one agent call: picks the org's providers allowed to receive the role's data classes,
/// enforces quota/budget/timeout, falls back only to equally-approved providers, and records cost.
/// </summary>
public sealed class AgentRunner(AiDbContext db, IEnumerable<IModelProvider> providers, IUsageMeter usage, IClock clock, ILogger<AgentRunner> log, IConfiguration config)
{
    /// <summary>How many times an answer that breaks its contract is sent back to the AI to be corrected (AI:MaxRepairs, default 4: five attempts in all).</summary>
    public int MaxRepairs => Math.Clamp(config.GetValue("AI:MaxRepairs", 4), 0, 5);

    /// <summary>Notes on the call's trace that the app rejected its answer, and why (shown in "What the agents did").</summary>
    public async Task RecordRejectedAsync(Guid runId, IReadOnlyList<string> errors, bool retrying, CancellationToken ct)
    {
        var seq = await db.AgentSteps.Where(x => x.RunId == runId).Select(x => (int?)x.Seq).MaxAsync(ct) ?? 0;
        log.LogWarning("AI run {Run} answer rejected ({Retrying}): {Errors}", runId, retrying ? "retrying" : "final", string.Join(" | ", errors.Take(10)));
        var detail = (retrying ? "Kết quả không đúng mẫu, đã yêu cầu AI làm lại:\n" : "Kết quả không đúng mẫu, hết lượt làm lại:\n") + string.Join("\n", errors.Take(20).Select(e => "- " + e));
        db.AgentSteps.Add(new AgentStep { RunId = runId, Seq = seq + 1, Kind = "error", Name = "invalid_output", Detail = detail.Length > 2000 ? detail[..2000] : detail, At = clock.UtcNow });
        if (await db.AgentRuns.FirstOrDefaultAsync(x => x.Id == runId, ct) is { } run) run.Error = detail.Length > 2000 ? detail[..2000] : detail;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Notes on the trace that the last answer was used without the items that still broke a rule.</summary>
    public async Task RecordSalvagedAsync(Guid runId, IReadOnlyList<string> errors, CancellationToken ct)
    {
        var seq = await db.AgentSteps.Where(x => x.RunId == runId).Select(x => (int?)x.Seq).MaxAsync(ct) ?? 0;
        log.LogWarning("AI run {Run} answer used without invalid items: {Errors}", runId, string.Join(" | ", errors.Take(10)));
        var detail = "Đã dùng kết quả, bỏ các mục vẫn sai sau lần làm lại cuối:\n" + string.Join("\n", errors.Take(20).Select(e => "- " + e));
        db.AgentSteps.Add(new AgentStep { RunId = runId, Seq = seq + 1, Kind = "error", Name = "invalid_output", Detail = detail.Length > 2000 ? detail[..2000] : detail, At = clock.UtcNow });
        await db.SaveChangesAsync(ct);
    }

    /// <param name="onText">When set, the answer is streamed to it as it is generated. Once text has been streamed a failure is
    /// not retried on a fallback provider (the reader would see two answers spliced together).</param>
    public async Task<AgentResult> RunAsync(Guid orgId, Guid? repoId, AgentRole role, string system, string user, object? context,
        IEnumerable<string> sources, CancellationToken ct, Func<string, Task>? onText = null, AgentCallOptions? options = null)
    {
        await usage.EnsureWithinQuotaAsync(orgId, "ai_tokens", repoId, ct);
        var configs = await db.Providers.Where(p => p.OrgId == orgId && p.Enabled).OrderBy(p => p.Priority).ToListAsync(ct);
        var eligible = configs.Where(p => role.DataClasses.All(Json.Deserialize(p.DataClassesJson, Array.Empty<string>()).Contains)).ToList();
        if (eligible.Count == 0)
            throw AppException.Conflict("no_eligible_provider", $"Không có nhà cung cấp AI nào được phép nhận dữ liệu cho vai trò {role.Name}.");
        // The agent's profile: its persona and skills follow the core instructions; its chosen provider goes first, with its model.
        await AgentProfiles.EnsureAsync(db, orgId, clock.UtcNow, ct);
        var (extra, profile, skillVersions) = await AgentProfiles.ComposeAsync(db, orgId, repoId, role.Name, ct);
        if (profile is { Enabled: false })
            throw AppException.Conflict("agent_disabled", $"Agent \"{profile.Name}\" đang tắt. Người quản lý có thể bật lại trong trang Agent.");
        system += extra;
        if (profile?.ProviderId is { } chosen && eligible.FirstOrDefault(p => p.Id == chosen) is { } first)
            eligible = [first, .. eligible.Where(p => p.Id != chosen)];

        string? previous = null;
        foreach (var cfg in eligible)
        {
            var model = cfg.Id == profile?.ProviderId && !string.IsNullOrWhiteSpace(profile.Model) ? profile.Model : cfg.DefaultModel;
            var run = new AgentRun
            {
                Id = Guid.NewGuid(), OrgId = orgId, RepoId = repoId, Role = role.Name, PromptVersion = role.PromptVersion,
                ProviderName = cfg.Name, Model = model, FallbackFrom = previous, CreatedAt = clock.UtcNow,
                PolicyJson = Json.Serialize(new { role.DataClasses, role.Tools, role.MaxTokens, role.MaxToolCalls, TimeoutSec = role.Timeout.TotalSeconds,
                    skills = skillVersions.Select(x => new { id = x.Id, version = x.Version }) }),
                SourcesJson = Json.Serialize(sources), Subject = AgentSubject.Current,
            };
            db.AgentRuns.Add(run);
            var seq = 0;
            AgentStep Step(string kind, string name, string detail, long ms = 0)
            {
                var step = new AgentStep
                {
                    RunId = run.Id, Seq = ++seq, Kind = kind, Name = name, Detail = detail.Length > 2000 ? detail[..2000] : detail,
                    DurationMs = ms, At = clock.UtcNow,
                };
                db.AgentSteps.Add(step);
                return step;
            }
            Step("start", role.Name, $"{cfg.Name} · {model}" + (previous is null ? "" : $" (thay cho {previous})"));
            Step("activity", options?.Activity ?? role.Name, "");
            await db.SaveChangesAsync(ct);
            var sw = Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(role.Timeout);
            var streamed = false;
            try
            {
                var impl = providers.First(p => p.Kind == cfg.Kind);
                var request = new ModelRequest(role, model, system, user, context, role.MaxTokens)
                {
                    CachedPrefix = options?.CachedPrefix, Tools = options?.Tools ?? [],
                    // Screenshots go only to a provider approved to receive them; the others judge from the text alone.
                    Images = Json.Deserialize(cfg.DataClassesJson, Array.Empty<string>()).Contains(DataClass.Screenshots) ? options?.Images ?? [] : [],
                    TakeToolImages = Json.Deserialize(cfg.DataClassesJson, Array.Empty<string>()).Contains(DataClass.Screenshots) ? options?.TakeToolImages : null,
                    // Persist the tool name before it runs. Arguments and results can contain source, credentials or private data.
                    OnTool = options?.OnTool is { } onTool ? async (name, input, toolCt) =>
                    {
                        var tool = Step("tool_running", name, "");
                        await db.SaveChangesAsync(toolCt);
                        var started = Stopwatch.StartNew();
                        try
                        {
                            var result = await onTool(name, input, toolCt);
                            tool.Kind = result.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ? "tool_error" : "tool";
                            return result;
                        }
                        catch (OperationCanceledException)
                        {
                            tool.Kind = "tool_cancelled";
                            throw;
                        }
                        catch
                        {
                            tool.Kind = "tool_error";
                            throw;
                        }
                        finally
                        {
                            tool.DurationMs = started.ElapsedMilliseconds;
                            await db.SaveChangesAsync(CancellationToken.None);
                        }
                    } : null,
                    MaxToolCalls = Math.Min(options?.MaxToolCalls ?? 0, role.MaxToolCalls),
                    OutputSchema = options?.OutputSchema,
                };
                // Streaming has no tool loop in any provider (it used to drop the tools, so a streamed chat could not read code).
                // With tools, the answer is computed with them and then handed to the reader in one piece.
                var useTools = request.Tools.Count > 0 && request.OnTool is not null && request.MaxToolCalls > 0;
                var res = onText is null || useTools
                    ? await impl.CompleteAsync(cfg, request, timeout.Token)
                    : await impl.StreamAsync(cfg, request, async t => { streamed = true; await onText(t); }, timeout.Token);
                if (onText is not null && useTools)
                {
                    // Handed over in short pieces, as a stream would, so readers that render progressively keep working.
                    streamed = true;
                    foreach (var piece in Pieces(res.Text)) await onText(piece);
                }
                run.InputTokens = res.InputTokens; run.OutputTokens = res.OutputTokens;
                run.CacheWriteTokens = res.CacheWriteTokens; run.CacheReadTokens = res.CacheReadTokens;
                // Priced by the model this call actually used (task models can differ from the provider's default).
                run.CostUsd = ModelCatalog.Cost(ModelCatalog.PriceFor(cfg, model), res.Usage);
                run.Status = "Succeeded"; run.DurationMs = sw.ElapsedMilliseconds;
                Step("done", role.Name, $"{res.InputTokens + res.CacheReadTokens + res.CacheWriteTokens} token vào · {res.OutputTokens} token ra · {res.ToolCalls} lần dùng công cụ · ${run.CostUsd:0.0000}", sw.ElapsedMilliseconds);
                await db.SaveChangesAsync(CancellationToken.None);
                await usage.RecordAsync(orgId, "ai_tokens", res.Usage.Total, run.CostUsd, cfg.Name, model, repoId, run.Id, CancellationToken.None);
                return new AgentResult(res.Text, run.Id, cfg.Name, model, previous is not null);
            }
            catch (Exception ex) when (ex is TransientAiException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                run.Status = "Failed"; run.Error = ex.Message; run.DurationMs = sw.ElapsedMilliseconds;
                Step("error", role.Name, ex.Message, sw.ElapsedMilliseconds);
                await db.SaveChangesAsync(CancellationToken.None);
                log.LogWarning("Provider {Provider} failed for {Role}: {Error}", cfg.Name, role.Name, ex.Message);
                if (streamed) throw new TransientAiException($"Câu trả lời bị gián đoạn: {ex.Message}");
                previous = cfg.Name;
            }
            catch (Exception ex)
            {
                run.Status = ex is OperationCanceledException ? "Cancelled" : "Failed";
                run.DurationMs = sw.ElapsedMilliseconds;
                Step(ex is OperationCanceledException ? "cancelled" : "error", role.Name, "", sw.ElapsedMilliseconds);
                await db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }
        throw new TransientAiException($"Tất cả nhà cung cấp đủ điều kiện đều lỗi cho vai trò {role.Name}.");
    }

    /// <summary>Splits text into pieces of about 120 characters, at a space or line break when there is one.</summary>
    public static IEnumerable<string> Pieces(string text, int size = 120)
    {
        for (var i = 0; i < text.Length;)
        {
            var end = Math.Min(text.Length, i + size);
            if (end < text.Length && text.LastIndexOfAny([' ', '\n'], end - 1, end - i) is var cut and > 0 && cut > i) end = cut + 1;
            yield return text[i..end];
            i = end;
        }
    }

    /// <summary>Finds a complete JSON value even when prose or Markdown fences surround it.</summary>
    public static T ParseJson<T>(string text, T fallback, Func<T, bool>? accepts = null)
    {
        foreach (Match fence in Regex.Matches(text, @"(?im)^[ \t]*```json[ \t]*\r?\n(?<json>[\s\S]*?)^[ \t]*```[ \t]*\r?$"))
            if (TryDeserialize(fence.Groups["json"].Value, out var fenced)) return fenced;

        var bytes = Encoding.UTF8.GetBytes(text);
        for (var offset = 0; offset < bytes.Length; offset++)
        {
            if (bytes[offset] is not ((byte)'{' or (byte)'[')) continue;
            try
            {
                var reader = new Utf8JsonReader(bytes.AsSpan(offset));
                using var document = JsonDocument.ParseValue(ref reader);
                offset += (int)reader.BytesConsumed - 1;
                if (TryDeserialize(document.RootElement.GetRawText(), out var result)) return result;
            }
            catch (JsonException) { }
        }
        return fallback;

        bool TryDeserialize(string candidate, out T result)
        {
            try
            {
                result = Json.Deserialize(candidate, fallback);
                return result is not null && (accepts is null || accepts(result));
            }
            catch (JsonException) { result = fallback; return false; }
        }
    }
}

public static class AiRegistration
{
    public static IServiceCollection AddAi(this IServiceCollection s, IConfiguration config)
    {
        s.AddModuleDb<AiDbContext>(config, "AI");
        s.AddScoped<IModelProvider, FixtureModelProvider>();
        s.AddScoped<IModelProvider, AnthropicModelProvider>();
        s.AddHttpClient("gemini", h => h.Timeout = TimeSpan.FromMinutes(6));
        s.AddScoped<IModelProvider, GeminiModelProvider>();
        s.AddScoped<AgentRunner>();
        return s;
    }
}
