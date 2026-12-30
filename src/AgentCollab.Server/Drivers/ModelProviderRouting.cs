using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

public static class ModelProviderProtocols
{
    public const string OpenAiResponses = "openai-responses";
    public const string OpenAiCompletions = "openai-completions";
    public const string AnthropicMessages = "anthropic-messages";
    public const string Gemini = "gemini";

    public static readonly string[] All =
    [
        OpenAiResponses,
        OpenAiCompletions,
        AnthropicMessages,
        Gemini
    ];

    public static string Normalize(string? protocol)
    {
        var raw = (protocol ?? string.Empty).Trim().ToLowerInvariant();
        return raw switch
        {
            "openai-responses" or "responses" => OpenAiResponses,
            "openai-completions" or "openai" or "chat" or "chat/completions" or "openai-chat" or "" => OpenAiCompletions,
            "anthropic-messages" or "anthropic" or "claude" or "messages" => AnthropicMessages,
            "gemini" or "google" or "google-gemini" => Gemini,
            _ => OpenAiCompletions
        };
    }

    public static string DisplayName(string? protocol) => Normalize(protocol) switch
    {
        OpenAiResponses => "OpenAI Responses",
        OpenAiCompletions => "OpenAI Chat",
        AnthropicMessages => "Anthropic Messages",
        Gemini => "Gemini API",
        _ => "OpenAI Chat"
    };
}

/// <summary>
/// Resolves borrowed Model Provider routes (<c>relay::&lt;providerId&gt;::&lt;modelId&gt;</c>),
/// normalizes endpoints across protocols, and checks CLI compatibility.
/// </summary>
public static class ModelProviderRouting
{
    public const string RoutePrefix = "relay::";

    internal static string ModelChangeText(string kind, ConversationMember member, string previous,
        string? changedModel, Func<string, AgentConfig?> getAgent)
    {
        string Label(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) model = member.AgentDefaultModel;
            if (string.IsNullOrWhiteSpace(model)) model = member.AgentCliDefaultModel;
            if (string.IsNullOrWhiteSpace(model)) return "默认模型";
            var id = model.Trim();
            if (FormatDisplayModel(id, getAgent) is { } borrowed) return borrowed;
            return DeepSeekHarness.IsAgent(member.AgentId) && getAgent(member.AgentId) is { } agent
                ? DeepSeekHarness.DisplayModel(id, agent.AvailableModels) : id;
        }

        var model = Label(changedModel ?? member.ModelOverride);
        var subject = kind == ConversationKinds.Direct ? "" : $"@{member.EffectiveHandle} ({member.EffectiveName}) ";
        var effort = member.ReasoningEffortOverride;
        if (changedModel != null)
        {
            var label = effort.Length == 0 ? "" : $"（默认思考强度：{effort}）";
            return $"{subject}{(subject.Length == 0 ? "" : "的")}模型已从 {Label(previous)} 更改为 {model}{label}。";
        }
        var target = subject.Length == 0 ? $"模型 {model}" : $"{subject}({model}) ";
        return $"{target}的默认思考强度已更改为 {(effort.Length == 0 ? "跟随模型默认" : effort)}。";
    }

    public static string EncodeRoute(string providerId, string modelId)
        => $"{RoutePrefix}{providerId.Trim()}::{modelId.Trim()}";

    public static bool TryParseRoute(string? value, out string providerId, out string modelId)
    {
        providerId = string.Empty;
        modelId = string.Empty;
        var raw = (value ?? string.Empty).Trim();
        if (!raw.StartsWith(RoutePrefix, StringComparison.Ordinal))
            return false;

        var rest = raw[RoutePrefix.Length..];
        var sep = rest.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) return false;

        var pid = rest[..sep].Trim();
        var mid = rest[(sep + 2)..].Trim();
        if (pid.Length == 0 || mid.Length == 0) return false;

        providerId = pid;
        modelId = mid;
        return true;
    }

    public static string? FormatDisplayModel(string? modelValue, Func<string, AgentConfig?> getAgent)
    {
        if (!TryParseRoute(modelValue, out var providerId, out var modelId))
            return null;
        var provider = getAgent(providerId);
        return provider is null ? modelId : $"{modelId} · {provider.Name}";
    }

    public static IReadOnlyList<string> GetSupportedProtocols(AgentConfig agent)
    {
        if (agent.Driver == AgentDriverType.OpenAiCompatible)
            return [];

        var id = (agent.Id ?? string.Empty).Trim().ToLowerInvariant();
        if (id == "claude" || agent.Driver == AgentDriverType.Claude)
            return [ModelProviderProtocols.AnthropicMessages];
        if (id == "codex" || agent.Driver == AgentDriverType.Codex)
            return [ModelProviderProtocols.OpenAiResponses, ModelProviderProtocols.OpenAiCompletions];
        if (id == DeepSeekHarness.Id)
            return [ModelProviderProtocols.OpenAiResponses, ModelProviderProtocols.OpenAiCompletions, ModelProviderProtocols.AnthropicMessages];
        if (id == "opencode" || agent.Driver == AgentDriverType.OpenCode)
            return [ModelProviderProtocols.OpenAiResponses, ModelProviderProtocols.OpenAiCompletions, ModelProviderProtocols.AnthropicMessages];
        if (id == "kimi")
            return [ModelProviderProtocols.OpenAiCompletions, ModelProviderProtocols.OpenAiResponses, ModelProviderProtocols.AnthropicMessages];
        if (id == "codebuddy")
            return [ModelProviderProtocols.AnthropicMessages, ModelProviderProtocols.OpenAiCompletions];
        if (id is "codely" or "grok" or "qoder" or "qoder_cn" or "qwen")
            return [ModelProviderProtocols.OpenAiCompletions, ModelProviderProtocols.OpenAiResponses];
        if (id is "gemini" or "antigravity")
            return [ModelProviderProtocols.Gemini];
        if (id is "copilot" or "cursor")
            return [];

        return [ModelProviderProtocols.OpenAiCompletions, ModelProviderProtocols.OpenAiResponses, ModelProviderProtocols.AnthropicMessages];
    }

    public static bool IsProtocolSupported(AgentConfig agent, string? protocol)
    {
        var norm = ModelProviderProtocols.Normalize(protocol);
        return GetSupportedProtocols(agent).Contains(norm, StringComparer.OrdinalIgnoreCase);
    }

    public static bool TryNormalizeEndpoints(
        string? input,
        string? protocol,
        out string normalizedBaseUrl,
        out List<Uri> modelListUris,
        out Uri testUri)
    {
        normalizedBaseUrl = string.Empty;
        modelListUris = [];
        testUri = null!;

        if (!Uri.TryCreate(input?.Trim(), UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || url.Host.Length == 0 ||
            url.UserInfo.Length != 0 || url.Fragment.Length != 0)
            return false;

        var normProto = ModelProviderProtocols.Normalize(protocol);
        var path = url.AbsolutePath.TrimEnd('/');
        Uri WithPath(string p) => new UriBuilder(url) { Path = string.IsNullOrEmpty(p) ? "/" : p }.Uri;
        bool EndsWith(string p, string suffix) => p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

        if (normProto == ModelProviderProtocols.AnthropicMessages)
        {
            var basePath = path;
            foreach (var suffix in new[] { "/v1/messages", "/messages", "/v1/models", "/models" })
            {
                if (EndsWith(basePath, suffix))
                {
                    basePath = basePath[..^suffix.Length];
                    break;
                }
            }
            if (EndsWith(basePath, "/v1"))
                basePath = basePath[..^3];
            basePath = basePath.TrimEnd('/');

            normalizedBaseUrl = WithPath(basePath).AbsoluteUri.TrimEnd('/');
            modelListUris.Add(WithPath(basePath + "/v1/models"));
            modelListUris.Add(WithPath(basePath + "/models"));
            testUri = WithPath(basePath + "/v1/messages");
            return true;
        }

        if (normProto == ModelProviderProtocols.Gemini)
        {
            var basePath = path;
            foreach (var suffix in new[] { "/v1beta/models", "/v1/models", "/models", "/v1beta", "/v1" })
            {
                if (EndsWith(basePath, suffix))
                {
                    basePath = basePath[..^suffix.Length];
                    break;
                }
            }
            basePath = basePath.TrimEnd('/');
            normalizedBaseUrl = WithPath(basePath).AbsoluteUri.TrimEnd('/');
            modelListUris.Add(WithPath(basePath + "/v1beta/models"));
            modelListUris.Add(WithPath(basePath + "/v1/models"));
            testUri = WithPath(basePath + "/v1beta/models");
            return true;
        }

        // OpenAI Completions / OpenAI Responses
        var openAiPath = path;
        var hadExplicitEndpointSuffix = false;
        foreach (var suffix in new[] { "/chat/completions", "/responses", "/models" })
        {
            if (EndsWith(openAiPath, suffix))
            {
                openAiPath = openAiPath[..^suffix.Length];
                hadExplicitEndpointSuffix = true;
                break;
            }
        }
        if (!hadExplicitEndpointSuffix && EndsWith(openAiPath, "/v1/chat"))
        {
            openAiPath = openAiPath[..^5]; // keep /v1
        }
        else if (!hadExplicitEndpointSuffix && !EndsWith(openAiPath, "/v1"))
        {
            var rootModels = WithPath(openAiPath + "/models");
            openAiPath += "/v1";
            normalizedBaseUrl = WithPath(openAiPath).AbsoluteUri.TrimEnd('/');
            modelListUris.Add(WithPath(openAiPath + "/models"));
            modelListUris.Add(rootModels);
            testUri = WithPath(openAiPath + (normProto == ModelProviderProtocols.OpenAiResponses ? "/responses" : "/chat/completions"));
            return true;
        }

        normalizedBaseUrl = WithPath(openAiPath).AbsoluteUri.TrimEnd('/');
        modelListUris.Add(WithPath(openAiPath + "/models"));
        testUri = WithPath(openAiPath + (normProto == ModelProviderProtocols.OpenAiResponses ? "/responses" : "/chat/completions"));
        return true;
    }

    public static string EnsureV1Suffix(string baseUrl)
    {
        var trimmed = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0) return trimmed;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var p = uri.AbsolutePath.TrimEnd('/');
            if (p.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            return new UriBuilder(uri) { Path = p + "/v1" }.Uri.AbsoluteUri.TrimEnd('/');
        }
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + "/v1";
    }

    public static AgentConfig? ResolveEffectiveAgent(
        AgentConfig agent,
        string? modelOverride,
        Func<string, AgentConfig?> getAgent,
        out string? error,
        out string displayModel)
    {
        error = null;
        var effective = agent.WithModelOverride(modelOverride);
        var targetModel = !string.IsNullOrWhiteSpace(effective.DefaultModel)
            ? effective.DefaultModel.Trim()
            : effective.CliDefaultModel.Trim();

        if (!TryParseRoute(effective.DefaultModel, out var providerId, out var modelId))
        {
            displayModel = DeepSeekHarness.IsAgent(agent.Id) && targetModel.Length > 0
                ? DeepSeekHarness.DisplayModel(targetModel, agent.AvailableModels)
                : targetModel;
            return effective;
        }

        var provider = getAgent(providerId);
        if (provider is null || provider.Driver != AgentDriverType.OpenAiCompatible)
        {
            error = $"指定的模型提供方 ({providerId}) 不存在或已删除，请重新选择模型。";
            displayModel = modelId;
            return null;
        }
        if (!provider.Enabled)
        {
            error = $"模型提供方「{provider.Name}」已禁用，请在「设置 → 模型提供方」中启用或改选其他模型。";
            displayModel = $"{modelId} · {provider.Name}";
            return null;
        }

        var protocol = ModelProviderProtocols.Normalize(provider.Protocol);
        if (!IsProtocolSupported(agent, protocol))
        {
            error = $"智能体「{agent.Name}」不支持「{ModelProviderProtocols.DisplayName(protocol)}」协议的模型提供方「{provider.Name}」。";
            displayModel = $"{modelId} · {provider.Name}";
            return null;
        }

        if (!TryNormalizeEndpoints(provider.CustomBaseUrl, protocol, out var normalizedBaseUrl, out _, out _))
        {
            error = $"模型提供方「{provider.Name}」的 API 端点地址无效，请检查设置。";
            displayModel = $"{modelId} · {provider.Name}";
            return null;
        }

        var cloned = effective.Clone();
        cloned.DefaultModel = modelId;
        var routedModel = provider.AvailableModels.FirstOrDefault(m => m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        if (routedModel?.SupportedEfforts is { Count: > 0 })
            cloned.AvailableModels.Insert(0, routedModel);
        cloned.CustomBaseUrl = normalizedBaseUrl;
        cloned.CustomApiKey = provider.CustomApiKey;
        cloned.BorrowedProvider = new BorrowedModelProvider(
            provider.Id,
            provider.Name,
            protocol,
            normalizedBaseUrl,
            provider.CustomApiKey,
            modelId);
        displayModel = $"{modelId} · {provider.Name}";
        return cloned;
    }
}
