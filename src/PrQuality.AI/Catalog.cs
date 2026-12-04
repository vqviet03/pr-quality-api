namespace PrQuality.AI;

/// <summary>Price of one model in USD per million tokens. Cache writes cost <see cref="ModelCatalog.CacheWriteFactor"/> × input.</summary>
public sealed record ModelPrice(decimal Input, decimal Output, decimal CacheRead)
{
    /// <summary>Above this many input tokens in one call some models charge the long-prompt price.</summary>
    public long? LongPromptThreshold { get; init; }
    public decimal? LongInput { get; init; }
    public decimal? LongOutput { get; init; }
}

public sealed record ModelInfo(string Id, string Label, string Tier, ModelPrice Price, string Kind = "anthropic");

/// <summary>A one-click choice of models per agent role.</summary>
public sealed record ModelPreset(string Id, string DefaultModel, Dictionary<string, string> TaskModels, string Kind = "anthropic");

/// <summary>Token usage of one model call. Input excludes cached tokens (as the Anthropic API reports it).</summary>
public sealed record TokenUsage(long Input, long Output, long CacheWrite = 0, long CacheRead = 0)
{
    public long Total => Input + Output + CacheWrite + CacheRead;
}

/// <summary>
/// Models the staff portal offers, with list prices (Anthropic first-party API). Staff can override any price per provider
/// (company discounts, new prices) and use a model that is not listed; then the provider's fallback price applies.
/// </summary>
public static class ModelCatalog
{
    public const string Haiku = "claude-haiku-5-5", Sonnet = "claude-sonnet-5-5", Opus = "claude-opus-5-5", Fable = "claude-fable-5-2";
    /// <summary>Writing a prompt prefix to the 5-minute cache costs 1.25 × the input price.</summary>
    public const decimal CacheWriteFactor = 1.25m;

    public static readonly IReadOnlyList<ModelInfo> Models =
    [
        // Haiku: the long-prompt price applies above 100K input tokens; its cache-read price is not listed separately, 10% of input is assumed.
        new(Haiku, "Claude Haiku 5.5", "economy", new ModelPrice(0.10m, 0.50m, 0.01m) { LongPromptThreshold = 100_000, LongInput = 0.50m, LongOutput = 2.50m }),
        new(Sonnet, "Claude Sonnet 5.5", "balanced", new ModelPrice(2m, 10m, 0.10m)),
        new(Opus, "Claude Opus 5.5", "quality", new ModelPrice(4m, 20m, 0.20m)),
        new(Fable, "Claude Fable 5.2", "top", new ModelPrice(8m, 40m, 0.20m)),
        // Google Gemini Developer API, standard tier, prices as listed on 2026-12-01 (output includes thinking tokens; cached
        // input is the implicit-cache price). Gemini 3.8 Flash is on an introductory price until 2026-12-31 ($1.50/$7.50 after).
        new(GeminiFlashLite25, "Gemini 2.5 Flash-Lite", "economy", new ModelPrice(0.10m, 0.40m, 0.01m), "gemini"),
        new(GeminiFlashLite, "Gemini 3.1 Flash-Lite", "economy", new ModelPrice(0.25m, 1.50m, 0.025m), "gemini"),
        new(GeminiFlash, "Gemini 3.8 Flash", "balanced", new ModelPrice(0.75m, 3.75m, 0.075m), "gemini"),
        new(GeminiHydrogen, "Gemini 4 Hydrogen", "balanced", new ModelPrice(1.50m, 7.50m, 0.075m), "gemini"),
        new(GeminiPro, "Gemini 3.1 Pro (preview)", "quality", new ModelPrice(2m, 12m, 0.20m) { LongPromptThreshold = 200_000, LongInput = 4m, LongOutput = 18m }, "gemini"),
        new(GeminiNeon, "Gemini 4 Neon", "quality", new ModelPrice(3m, 15m, 0.15m), "gemini"),
        new(GeminiArgon, "Gemini 4 Argon", "top", new ModelPrice(4m, 20m, 0.20m), "gemini"),
    ];

    public const string GeminiFlashLite25 = "gemini-2.5-flash-lite", GeminiFlashLite = "gemini-3.1-flash-lite", GeminiFlash = "gemini-3.8-flash",
        GeminiHydrogen = "gemini-4-hydrogen", GeminiPro = "gemini-3.1-pro-preview", GeminiNeon = "gemini-4-neon", GeminiArgon = "gemini-4-argon";

    public static ModelInfo? Find(string? model) => Models.FirstOrDefault(m => m.Id == model);

    /// <summary>Default for new organizations: the economy preset.</summary>
    public static string DefaultModel => Haiku;

    public static readonly IReadOnlyList<ModelPreset> Presets =
    [
        new("economy", Haiku, AgentRole.All.ToDictionary(r => r.Name, _ => Haiku)),
        new("balanced", Haiku, AgentRole.All.ToDictionary(r => r.Name, r => r == AgentRole.Reviewer || r == AgentRole.FixProposer || r == AgentRole.SecurityReviewer || r == AgentRole.SecurityRefuter ? Sonnet : Haiku)),
        new("quality", Sonnet, AgentRole.All.ToDictionary(r => r.Name, r => r == AgentRole.Reviewer || r == AgentRole.FixProposer || r == AgentRole.SecurityReviewer || r == AgentRole.SecurityRefuter ? Opus : Sonnet)),
        new("economy", GeminiFlashLite, AgentRole.All.ToDictionary(r => r.Name, _ => GeminiFlashLite), "gemini"),
        new("balanced", GeminiFlashLite, AgentRole.All.ToDictionary(r => r.Name, r => r == AgentRole.Reviewer || r == AgentRole.FixProposer || r == AgentRole.SecurityReviewer || r == AgentRole.SecurityRefuter ? GeminiFlash : GeminiFlashLite), "gemini"),
        new("quality", GeminiFlash, AgentRole.All.ToDictionary(r => r.Name, r => r == AgentRole.Reviewer || r == AgentRole.FixProposer || r == AgentRole.SecurityReviewer || r == AgentRole.SecurityRefuter ? GeminiPro : GeminiFlash), "gemini"),
    ];

    /// <summary>
    /// Typical monthly use per role for a small demo (about 100 pull requests, 500 questions, 20 repositories), used for the
    /// cost estimate until the organization has a month of its own usage.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, TokenUsage> DemoMonth = new Dictionary<string, TokenUsage>
    {
        [AgentRole.PrReader.Name] = new(1_500_000, 300_000),
        [AgentRole.Reviewer.Name] = new(3_500_000, 1_200_000),
        [AgentRole.VerificationPlanner.Name] = new(1_000_000, 300_000),
        [AgentRole.Explainer.Name] = new(10_000_000, 1_200_000),
        [AgentRole.FixProposer.Name] = new(2_000_000, 300_000),
        [AgentRole.ProjectMapper.Name] = new(2_000_000, 100_000),
        [AgentRole.RunboxEnv.Name] = new(1_500_000, 200_000),
        [AgentRole.SecurityReviewer.Name] = new(5_000_000, 800_000),
        [AgentRole.SecurityRefuter.Name] = new(1_500_000, 150_000),
        [AgentRole.FindingRefuter.Name] = new(1_500_000, 150_000),
    };

    /// <summary>Price of <paramref name="model"/> for a provider: its override, else the catalog, else the provider's fallback price.</summary>
    public static ModelPrice PriceFor(AiProvider provider, string model)
    {
        var overrides = PrQuality.Shared.Json.Deserialize(provider.ModelPricesJson, new Dictionary<string, ModelPrice>());
        if (overrides.TryGetValue(model, out var o)) return o;
        if (Find(model) is { } m) return m.Price;
        return new ModelPrice(provider.InputPricePerMTok, provider.OutputPricePerMTok, provider.InputPricePerMTok / 10m);
    }

    public static decimal Cost(ModelPrice p, TokenUsage u)
    {
        var promptTokens = u.Input + u.CacheWrite + u.CacheRead;
        var longPrompt = p.LongPromptThreshold is { } t && promptTokens > t;
        var input = longPrompt ? p.LongInput ?? p.Input : p.Input;
        var output = longPrompt ? p.LongOutput ?? p.Output : p.Output;
        return (u.Input * input + u.CacheWrite * input * CacheWriteFactor + u.CacheRead * p.CacheRead + u.Output * output) / 1_000_000m;
    }
}
