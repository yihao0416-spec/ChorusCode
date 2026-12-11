using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

public sealed record ResolvedReasoningPlan(
    string? EffortFlag,
    string? SwappedModelId,
    bool Degraded,
    bool Unsupported,
    IReadOnlyList<string> SupportedLevels
);

/// <summary>
/// Resolves a user's desired reasoning effort against each CLI driver and specific model's capabilities,
/// degrading cleanly to the closest supported level or omitting unsupported flags.
/// </summary>
public static class ReasoningEffortResolver
{
    private static readonly string[] SuffixedTags = ["ultra", "max", "xhigh", "high", "medium", "low", "minimal"];
    private static readonly string[] DefaultCodexLevels = ["low", "medium", "high", "xhigh"];
    private static readonly string[] DefaultAgyLevels = ["low", "medium", "high", "xhigh", "max"];
    private static readonly string[] ClaudeOpusLevels = ["low", "medium", "high", "max"];
    private static readonly string[] ClaudeStandardLevels = ["low", "medium", "high"];
    private static readonly string[] OpenCodeLevels = ["minimal", "low", "medium", "high", "max"];

    public static (string BaseModel, string? EmbeddedEffort) SplitTrailingEffortTag(string? modelId)
    {
        var raw = (modelId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw)) return (string.Empty, null);
        foreach (var tag in SuffixedTags)
        {
            var suffix = "-" + tag;
            if (raw.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && raw.Length > suffix.Length)
                return (raw[..^suffix.Length], tag);
        }
        return (raw, null);
    }

    /// <summary>
    /// Resolves effective reasoning effort using the priority chain:
    /// 1) Global slider override (when != auto)
    /// 2) Member/role explicit default effort override (P1 selection)
    /// 3) Remembered model-level default effort in settings.ModelDefaultEfforts
    /// 4) Auto
    /// </summary>
    public static string ResolveEffectiveRequestedEffort(
        AppSettings settings,
        AgentConfig agent,
        string? memberEffortOverride)
    {
        var globalNorm = ReasoningEfforts.Normalize(settings.ReasoningEffort);
        if (globalNorm != ReasoningEfforts.Auto)
            return globalNorm;

        var memberNorm = ReasoningEfforts.Normalize(memberEffortOverride);
        if (memberNorm != ReasoningEfforts.Auto)
            return memberNorm;

        if (settings.ModelDefaultEfforts is { Count: > 0 })
        {
            var effectiveModel = !string.IsNullOrWhiteSpace(agent.DefaultModel)
                ? agent.DefaultModel.Trim()
                : (agent.CliDefaultModel ?? string.Empty).Trim();

            if (!string.IsNullOrEmpty(effectiveModel))
            {
                var exactKey = $"{agent.Id}::{effectiveModel}";
                if (settings.ModelDefaultEfforts.TryGetValue(exactKey, out var exactVal))
                {
                    var norm = ReasoningEfforts.Normalize(exactVal);
                    if (norm != ReasoningEfforts.Auto) return norm;
                }

                var (baseModel, _) = SplitTrailingEffortTag(effectiveModel);
                if (!string.IsNullOrEmpty(baseModel))
                {
                    var baseKey = $"{agent.Id}::{baseModel}";
                    if (settings.ModelDefaultEfforts.TryGetValue(baseKey, out var baseVal))
                    {
                        var norm = ReasoningEfforts.Normalize(baseVal);
                        if (norm != ReasoningEfforts.Auto) return norm;
                    }
                }
            }
        }

        return ReasoningEfforts.Auto;
    }

    public static ResolvedReasoningPlan ResolveForAgent(AgentConfig agent, string? requestedEffort)
    {
        var normReq = ReasoningEfforts.Normalize(requestedEffort);
        var modelId = !string.IsNullOrWhiteSpace(agent.DefaultModel)
            ? agent.DefaultModel.Trim()
            : (agent.CliDefaultModel ?? string.Empty).Trim();

        if (agent.Driver == AgentDriverType.Codex)
        {
            var opt = agent.AvailableModels.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<string> supported = opt?.SupportedEfforts is { Count: > 0 } ? opt.SupportedEfforts : DefaultCodexLevels;
            var (resolved, degraded, unsupported) = ReasoningEfforts.ResolveForSupported(normReq, supported);
            return new ResolvedReasoningPlan(resolved, null, degraded, unsupported, supported);
        }

        if (GenericStreamJsonDriver.IsAntigravity(agent))
        {
            var (baseName, embedded) = SplitTrailingEffortTag(modelId);
            if (embedded is not null && !string.IsNullOrEmpty(baseName))
            {
                var siblings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var opt in agent.AvailableModels)
                {
                    var (b, tag) = SplitTrailingEffortTag(opt.Id);
                    if (tag is not null && string.Equals(b, baseName, StringComparison.OrdinalIgnoreCase))
                        siblings.TryAdd(tag, opt.Id);
                }
                siblings.TryAdd(embedded, modelId);

                var supported = ReasoningEfforts.OrderedLevels
                    .Where(l => siblings.ContainsKey(l))
                    .ToList();
                var (resolved, degraded, unsupported) = ReasoningEfforts.ResolveForSupported(normReq, supported);
                var swapped = resolved is not null && siblings.TryGetValue(resolved, out var mappedId)
                    && !string.Equals(mappedId, modelId, StringComparison.OrdinalIgnoreCase)
                    ? mappedId
                    : null;
                return new ResolvedReasoningPlan(resolved, swapped, degraded, unsupported, supported);
            }

            var (agyResolved, agyDegraded, agyUnsupported) = ReasoningEfforts.ResolveForSupported(normReq, DefaultAgyLevels);
            return new ResolvedReasoningPlan(agyResolved, null, agyDegraded, agyUnsupported, DefaultAgyLevels);
        }

        if (agent.Driver == AgentDriverType.Claude)
        {
            var supported = modelId.Contains("opus", StringComparison.OrdinalIgnoreCase)
                ? ClaudeOpusLevels
                : ClaudeStandardLevels;
            var (resolved, degraded, unsupported) = ReasoningEfforts.ResolveForSupported(normReq, supported);
            return new ResolvedReasoningPlan(resolved, null, degraded, unsupported, supported);
        }

        if (agent.Driver == AgentDriverType.OpenCode)
        {
            var (resolved, degraded, unsupported) = ReasoningEfforts.ResolveForSupported(normReq, OpenCodeLevels);
            return new ResolvedReasoningPlan(resolved, null, degraded, unsupported, OpenCodeLevels);
        }

        if (agent.Driver == AgentDriverType.OpenAiCompatible)
        {
            var opt = agent.AvailableModels.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<string> supported = opt?.SupportedEfforts is { Count: > 0 }
                ? opt.SupportedEfforts
                : (modelId.Contains("opus", StringComparison.OrdinalIgnoreCase) ||
                   modelId.Contains("max", StringComparison.OrdinalIgnoreCase) ||
                   modelId.Contains("o3", StringComparison.OrdinalIgnoreCase) ||
                   modelId.Contains("o4", StringComparison.OrdinalIgnoreCase) ||
                   modelId.Contains("r1", StringComparison.OrdinalIgnoreCase) ||
                   modelId.Contains("gpt-5", StringComparison.OrdinalIgnoreCase) ||
                   modelId.Contains("gpt-6", StringComparison.OrdinalIgnoreCase))
                    ? DefaultAgyLevels
                    : DefaultCodexLevels;
            var (resolved, degraded, unsupported) = ReasoningEfforts.ResolveForSupported(normReq, supported);
            return new ResolvedReasoningPlan(resolved, null, degraded, unsupported, supported);
        }

        if (agent.Driver == AgentDriverType.Acp)
        {
            // ACP dynamically negotiates allowed config values after session/new
            return new ResolvedReasoningPlan(
                normReq == ReasoningEfforts.Auto ? null : normReq,
                null,
                false,
                false,
                []);
        }

        // Other generic StreamJson CLIs (qwen/gemini/grok/etc.) do not advertise a standardized effort flag
        return new ResolvedReasoningPlan(null, null, false, normReq != ReasoningEfforts.Auto, []);
    }
}
