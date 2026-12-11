using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>Runs a configured OpenAI-compatible relay directly over HTTP.</summary>
public sealed class OpenAiCompatibleDriver : IAgentDriver
{
    private const long MaxInlineImageBytes = 10 * 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly HttpClient ProbeHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    public AgentDriverType DriverType => AgentDriverType.OpenAiCompatible;

    public async IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var config = request.Agent;
        if (!TryGetEndpoints(config.CustomBaseUrl, out var endpoint, out _))
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: "API Base URL 无效，请检查 /v1/chat/completions 地址。");
            yield break;
        }
        var model = string.IsNullOrWhiteSpace(config.DefaultModel) ? config.CliDefaultModel : config.DefaultModel;
        if (string.IsNullOrWhiteSpace(model))
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: "未选择模型，请先在 AI 中转站设置中选择或填写默认模型。");
            yield break;
        }

        var effortPlan = ReasoningEffortResolver.ResolveForAgent(config, request.ReasoningEffort);
        var userContent = BuildUserMessageContent(request.Prompt, request.Attachments);
        var includeOptional = true;
        HttpResponseMessage? response = null;
        string? requestError = null;
        string? fallbackErrBody = null;
        int lastStatus = 0;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var payload = BuildChatRequestPayload(
                model.Trim(),
                userContent,
                stream: true,
                includeOptionalFields: includeOptional,
                reasoningEffort: includeOptional ? effortPlan.EffortFlag : null);

            response = null;
            requestError = null;
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            if (!string.IsNullOrWhiteSpace(config.CustomApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.CustomApiKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            try
            {
                response = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, request.CancellationToken);
            }
            catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
            {
                requestError = "已取消执行。";
            }
            catch (Exception ex)
            {
                requestError = CredentialRedactor.Redact(ex.Message, config);
            }

            if (requestError is not null)
            {
                yield return new AgentStreamEvent(AgentEventKind.Error, Text: requestError == "已取消执行。" ? requestError : $"中转站连接失败：{requestError}");
                yield break;
            }

            var candidate = response!;
            if (candidate.IsSuccessStatusCode)
                break;

            lastStatus = (int)candidate.StatusCode;
            var errBody = await candidate.Content.ReadAsStringAsync(request.CancellationToken);
            candidate.Dispose();
            response = null;

            // Graceful downgrade if relay rejects stream_options / reasoning_effort with HTTP 400
            if (includeOptional && lastStatus == 400 && ShouldRetryWithoutOptionalParams(errBody))
            {
                includeOptional = false;
                continue;
            }

            fallbackErrBody = CredentialRedactor.Redact(errBody, config);
            break;
        }

        if (response is null)
        {
            var snippet = fallbackErrBody ?? string.Empty;
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: $"中转站返回 HTTP {lastStatus}：{snippet[..Math.Min(snippet.Length, 1000)]}");
            yield break;
        }

        var emittedThinkingPhase = false;
        int? inputTokens = null;
        int? outputTokens = null;

        using (response)
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (mediaType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                var jsonText = await response.Content.ReadAsStringAsync(request.CancellationToken);
                var parsed = ParseChatChunkOrResponse(jsonText, config);
                if (!string.IsNullOrEmpty(parsed.Thinking))
                {
                    yield return new AgentStreamEvent(AgentEventKind.Phase, Text: "thinking");
                    yield return new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: parsed.Thinking);
                }
                if (!string.IsNullOrEmpty(parsed.Content))
                    yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: parsed.Content);
                if (parsed.InputTokens.HasValue) inputTokens = parsed.InputTokens;
                if (parsed.OutputTokens.HasValue) outputTokens = parsed.OutputTokens;
            }
            else
            {
                using var stream = await response.Content.ReadAsStreamAsync(request.CancellationToken);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(request.CancellationToken) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var trimmed = line.Trim();
                    string? jsonPayload = null;
                    if (trimmed.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var data = trimmed[5..].Trim();
                        if (data == "[DONE]") break;
                        jsonPayload = data;
                    }
                    else if (trimmed.StartsWith('{'))
                    {
                        // Some OpenAI-compatible proxies fall back to single JSON even without application/json header
                        jsonPayload = trimmed;
                    }
                    if (jsonPayload is null) continue;

                    var parsed = ParseChatChunkOrResponse(jsonPayload, config);
                    if (!string.IsNullOrEmpty(parsed.Thinking))
                    {
                        if (!emittedThinkingPhase)
                        {
                            emittedThinkingPhase = true;
                            yield return new AgentStreamEvent(AgentEventKind.Phase, Text: "thinking");
                        }
                        yield return new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: parsed.Thinking);
                    }
                    if (!string.IsNullOrEmpty(parsed.Content))
                        yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: parsed.Content);
                    if (parsed.InputTokens.HasValue) inputTokens = parsed.InputTokens;
                    if (parsed.OutputTokens.HasValue) outputTokens = parsed.OutputTokens;
                }
            }
        }

        yield return new AgentStreamEvent(
            AgentEventKind.TurnCompleted,
            InputTokens: inputTokens,
            OutputTokens: outputTokens);
    }

    internal static async Task<(bool Ok, int StatusCode, long LatencyMs, string ModelUsed, string Message)> TestConnectionAsync(
        AgentConfig config,
        string? explicitModel,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!TryGetEndpoints(config.CustomBaseUrl, out var chatUri, out _))
            return (false, 0, sw.ElapsedMilliseconds, string.Empty, "API 端点地址无效，请检查 Base URL。");

        var model = !string.IsNullOrWhiteSpace(explicitModel)
            ? explicitModel.Trim()
            : (!string.IsNullOrWhiteSpace(config.DefaultModel) ? config.DefaultModel.Trim() : config.CliDefaultModel?.Trim() ?? string.Empty);

        if (string.IsNullOrEmpty(model))
        {
            var (discovered, status, suggested) = await CliModelDiscoveryService.ProbeRelayModelsAsync(config, ct);
            if (discovered.Count > 0)
            {
                model = discovered[0].Id;
            }
            else
            {
                var hint = suggested is not null ? $"（{status}）" : $"（{status}）";
                return (false, 0, sw.ElapsedMilliseconds, string.Empty, $"未能自动拉取模型，请先手动填写一个模型 ID 再测试连接 {hint}");
            }
        }

        var payload = new
        {
            model,
            stream = false,
            max_tokens = 8,
            messages = new[] { new { role = "user", content = "ping" } }
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, chatUri);
            if (!string.IsNullOrWhiteSpace(config.CustomApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.CustomApiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await ProbeHttp.SendAsync(req, ct);
            var code = (int)resp.StatusCode;
            if (resp.IsSuccessStatusCode)
            {
                return (true, code, sw.ElapsedMilliseconds, model, $"连接成功（{model} · {sw.ElapsedMilliseconds}ms）");
            }
            if (code is 301 or 302 or 307 or 308 && resp.Headers.Location is { } loc)
            {
                var resolvedLoc = loc.IsAbsoluteUri ? loc : new Uri(chatUri, loc);
                var safeLoc = CredentialRedactor.Redact(resolvedLoc.GetLeftPart(UriPartial.Path), config);
                return (false, code, sw.ElapsedMilliseconds, model, $"端点发生重定向 (HTTP {code})，请改用 {safeLoc}");
            }

            var errBody = await resp.Content.ReadAsStringAsync(ct);
            var safeErr = CredentialRedactor.Redact(errBody, config).Trim();
            if (safeErr.Length > 240) safeErr = safeErr[..240] + "…";
            return (false, code, sw.ElapsedMilliseconds, model, string.IsNullOrEmpty(safeErr)
                ? $"连接失败：HTTP {code}"
                : $"连接失败 (HTTP {code})：{safeErr}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, 0, sw.ElapsedMilliseconds, model, "连接超时（15s），请检查网络或中转站地址。");
        }
        catch (Exception ex)
        {
            return (false, 0, sw.ElapsedMilliseconds, model, $"连接失败：{CredentialRedactor.Redact(ex.Message, config)}");
        }
    }

    private static Dictionary<string, object?> BuildChatRequestPayload(
        string model,
        object userContent,
        bool stream,
        bool includeOptionalFields,
        string? reasoningEffort)
    {
        var dict = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = stream,
            ["messages"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = userContent
                }
            }
        };
        if (includeOptionalFields)
        {
            if (stream)
                dict["stream_options"] = new { include_usage = true };
            if (!string.IsNullOrWhiteSpace(reasoningEffort))
                dict["reasoning_effort"] = reasoningEffort;
        }
        return dict;
    }

    private static object BuildUserMessageContent(string prompt, IReadOnlyList<AttachmentRef>? attachments)
    {
        if (attachments is null || attachments.Count == 0)
            return prompt;

        var imageParts = new List<object>();
        foreach (var att in attachments)
        {
            if (!string.Equals(att.Kind, "image", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(att.LocalPath))
                continue;
            try
            {
                if (!File.Exists(att.LocalPath)) continue;
                var info = new FileInfo(att.LocalPath);
                if (info.Length <= 0 || info.Length > MaxInlineImageBytes) continue;
                var mime = GetImageMimeType(att.LocalPath);
                if (mime is null) continue;
                var bytes = File.ReadAllBytes(att.LocalPath);
                var dataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
                imageParts.Add(new
                {
                    type = "image_url",
                    image_url = new { url = dataUrl }
                });
            }
            catch
            {
                // Skip unreadable attachment without failing the turn
            }
        }

        if (imageParts.Count == 0)
            return prompt;

        var parts = new List<object>(imageParts.Count + 1)
        {
            new { type = "text", text = prompt }
        };
        parts.AddRange(imageParts);
        return parts;
    }

    private static string? GetImageMimeType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => null
        };

    private static bool ShouldRetryWithoutOptionalParams(string errBody)
    {
        if (string.IsNullOrWhiteSpace(errBody)) return false;
        var lower = errBody.ToLowerInvariant();
        return lower.Contains("reasoning_effort")
            || lower.Contains("stream_options")
            || lower.Contains("include_usage")
            || lower.Contains("extra_forbidden")
            || lower.Contains("unrecognized")
            || lower.Contains("unknown field");
    }

    private static (string? Thinking, string? Content, int? InputTokens, int? OutputTokens) ParseChatChunkOrResponse(
        string jsonPayload,
        AgentConfig config)
    {
        string? thinking = null;
        string? content = null;
        int? inputTokens = null;
        int? outputTokens = null;

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, null, null, null);

            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].ValueKind == JsonValueKind.Object)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("delta", out var obj) && obj.ValueKind == JsonValueKind.Object)
                {
                    thinking = ExtractReasoningString(obj, config);
                    content = ExtractStringField(obj, "content", config);
                }
                else if (choice.TryGetProperty("message", out var msgObj) && msgObj.ValueKind == JsonValueKind.Object)
                {
                    thinking = ExtractReasoningString(msgObj, config);
                    content = ExtractStringField(msgObj, "content", config);
                }
            }

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (TryGetInt(usage, "prompt_tokens", out var p) || TryGetInt(usage, "input_tokens", out p))
                    inputTokens = p;
                if (TryGetInt(usage, "completion_tokens", out var c) || TryGetInt(usage, "output_tokens", out c))
                    outputTokens = c;
            }
        }
        catch (JsonException) { }

        return (thinking, content, inputTokens, outputTokens);
    }

    private static string? ExtractReasoningString(JsonElement obj, AgentConfig config) =>
        ExtractStringField(obj, "reasoning_content", config)
        ?? ExtractStringField(obj, "reasoning", config);

    private static string? ExtractStringField(JsonElement obj, string field, AgentConfig config)
    {
        if (!obj.TryGetProperty(field, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        var val = prop.GetString();
        return string.IsNullOrEmpty(val) ? null : CredentialRedactor.Redact(val, config);
    }

    private static bool TryGetInt(JsonElement obj, string field, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(field, out var prop) || prop.ValueKind != JsonValueKind.Number)
            return false;
        return prop.TryGetInt32(out value);
    }

    public static string GetEndpoint(string baseUrl) => TryGetEndpoints(baseUrl, out var chat, out _) ? chat.AbsoluteUri : string.Empty;

    internal static bool TryGetEndpoints(string? input, out Uri chat, out List<Uri> models)
    {
        chat = null!;
        models = [];
        if (!Uri.TryCreate(input?.Trim(), UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || url.Host.Length == 0 || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
            return false;

        const string chatSuffix = "/chat/completions";
        const string modelsSuffix = "/models";
        var path = url.AbsolutePath.TrimEnd('/');
        Uri WithPath(string value) => new UriBuilder(url) { Path = value }.Uri;
        bool EndsWith(string value) => path.EndsWith(value, StringComparison.OrdinalIgnoreCase);
        if (EndsWith(chatSuffix))
        {
            chat = WithPath(path);
            models.Add(WithPath(path[..^chatSuffix.Length] + modelsSuffix));
        }
        else if (EndsWith(modelsSuffix))
        {
            chat = WithPath(path[..^modelsSuffix.Length] + chatSuffix);
            models.Add(WithPath(path));
        }
        else if (EndsWith("/v1/chat"))
        {
            chat = WithPath(path + "/completions");
            models.Add(WithPath(path[..^5] + modelsSuffix));
        }
        else if (EndsWith("/v1"))
        {
            chat = WithPath(path + chatSuffix);
            models.Add(WithPath(path + modelsSuffix));
        }
        else
        {
            chat = WithPath(path + "/v1" + chatSuffix);
            models.Add(WithPath(path + "/v1" + modelsSuffix));
            models.Add(WithPath(path + modelsSuffix));
        }
        return true;
    }
}
