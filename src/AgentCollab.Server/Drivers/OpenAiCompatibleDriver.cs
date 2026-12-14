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

        using (response)
        {
            await foreach (var evt in ReadReplyAsync(response.Content, config, request.CancellationToken))
                yield return evt;
        }
    }

    private static async IAsyncEnumerable<AgentStreamEvent> ReadReplyAsync(HttpContent body, AgentConfig config,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var emittedThinkingPhase = false;
        var hasText = false;
        var finished = false;
        int? inputTokens = null;
        int? outputTokens = null;
        var mediaType = body.Headers.ContentType?.MediaType ?? "";
        var json = mediaType.Contains("json", StringComparison.OrdinalIgnoreCase);
        using var stream = await body.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (true)
        {
            string? line;
            string? error = null;
            try { line = json ? await reader.ReadToEndAsync(ct) : await reader.ReadLineAsync(ct); }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                line = null;
                error = "响应传输中断";
            }
            if (error != null) { yield return Failure(error); yield break; }
            if (line == null || (json && string.IsNullOrWhiteSpace(line))) break;
            var payload = line.Trim();
            if (payload.StartsWith('<') || mediaType == "text/html")
            {
                yield return Failure("收到 HTML 页面，请检查中转站地址或维护状态");
                yield break;
            }
            var sse = payload.StartsWith("data:", StringComparison.Ordinal);
            if (sse) payload = payload[5..].Trim();
            if (payload == "[DONE]") { finished = true; break; }
            if (!json && (payload.Length == 0 || payload.StartsWith(':') || payload.StartsWith("event:") || payload.StartsWith("id:") || payload.StartsWith("retry:"))) continue;
            var parsed = ParseChatChunkOrResponse(payload, config);
            if (parsed.Error != null) { yield return Failure(parsed.Error); yield break; }
            finished |= parsed.Finished || json;
            if (!string.IsNullOrEmpty(parsed.Thinking))
            {
                if (!emittedThinkingPhase) yield return new AgentStreamEvent(AgentEventKind.Phase, Text: "thinking");
                emittedThinkingPhase = true;
                yield return new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: parsed.Thinking);
            }
            if (!string.IsNullOrEmpty(parsed.Content))
            {
                hasText |= !string.IsNullOrWhiteSpace(parsed.Content);
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: parsed.Content);
            }
            inputTokens = parsed.InputTokens ?? inputTokens;
            outputTokens = parsed.OutputTokens ?? outputTokens;
            if (json) break;
        }
        if (!hasText || !finished)
        {
            yield return Failure(hasText ? "流式响应中断，未收到结束事件" : "未收到有效的模型回复");
            yield break;
        }

        AgentStreamEvent Failure(string reason) => new(AgentEventKind.Error, Text: $"{config.DefaultModel} · {reason}", InputTokens: inputTokens, OutputTokens: outputTokens);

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
        var protocol = ModelProviderProtocols.Normalize(config.Protocol);
        Uri chatUri;
        if (protocol == ModelProviderProtocols.OpenAiCompletions)
        {
            if (!TryGetEndpoints(config.CustomBaseUrl, out chatUri, out _))
                return (false, 0, sw.ElapsedMilliseconds, string.Empty, "API 端点地址无效，请检查 Base URL。");
        }
        else if (!ModelProviderRouting.TryNormalizeEndpoints(config.CustomBaseUrl, protocol, out _, out _, out chatUri))
        {
            return (false, 0, sw.ElapsedMilliseconds, string.Empty, "API 端点地址无效，请检查 Base URL。");
        }

        var model = !string.IsNullOrWhiteSpace(explicitModel)
            ? explicitModel.Trim()
            : (!string.IsNullOrWhiteSpace(config.DefaultModel) ? config.DefaultModel.Trim() : config.CliDefaultModel?.Trim() ?? string.Empty);

        if (string.IsNullOrEmpty(model))
        {
            var (discovered, status, _) = await CliModelDiscoveryService.ProbeRelayModelsAsync(config, ct);
            if (discovered.Count > 0)
            {
                model = discovered[0].Id;
            }
            else
            {
                return (false, 0, sw.ElapsedMilliseconds, string.Empty, $"未能自动拉取模型，请先手动填写一个模型 ID 再测试连接 （{status}）");
            }
        }

        try
        {
            Uri targetUri = chatUri;
            object payload;
            if (protocol == ModelProviderProtocols.AnthropicMessages)
            {
                payload = new
                {
                    model,
                    max_tokens = 8,
                    messages = new[] { new { role = "user", content = "ping" } }
                };
            }
            else if (protocol == ModelProviderProtocols.OpenAiResponses)
            {
                payload = new
                {
                    model,
                    input = "ping",
                    max_output_tokens = 16
                };
            }
            else if (protocol == ModelProviderProtocols.Gemini)
            {
                var baseUriStr = chatUri.AbsoluteUri.TrimEnd('/');
                targetUri = new Uri($"{baseUriStr}/{Uri.EscapeDataString(model)}:generateContent");
                payload = new
                {
                    contents = new[] { new { parts = new[] { new { text = "ping" } } } }
                };
            }
            else
            {
                payload = new
                {
                    model,
                    stream = true,
                    max_tokens = 8,
                    messages = new[] { new { role = "user", content = "ping" } }
                };
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, targetUri);
            if (!string.IsNullOrWhiteSpace(config.CustomApiKey))
            {
                if (protocol == ModelProviderProtocols.AnthropicMessages)
                {
                    req.Headers.TryAddWithoutValidation("x-api-key", config.CustomApiKey);
                    req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                }
                else if (protocol == ModelProviderProtocols.Gemini)
                {
                    req.Headers.TryAddWithoutValidation("x-goog-api-key", config.CustomApiKey);
                }
                else
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.CustomApiKey);
                }
            }
            else if (protocol == ModelProviderProtocols.AnthropicMessages)
            {
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            }
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await ProbeHttp.SendAsync(req, ct);
            var code = (int)resp.StatusCode;
            if (resp.IsSuccessStatusCode)
            {
                if (protocol == ModelProviderProtocols.OpenAiCompletions)
                {
                    await foreach (var evt in ReadReplyAsync(resp.Content, config.WithModelOverride(model), ct))
                        if (evt.Kind == AgentEventKind.Error)
                            return (false, code, sw.ElapsedMilliseconds, model, $"HTTP {code} 可达，{evt.Text}");
                    var mode = resp.Content.Headers.ContentType?.MediaType == "text/event-stream" ? "支持流式输出" : "可对话，返回普通 JSON";
                    return (true, code, sw.ElapsedMilliseconds, model, $"连接成功（{model} · {mode} · {sw.ElapsedMilliseconds}ms）");
                }
                var raw = await resp.Content.ReadAsStringAsync(ct);
                if (string.IsNullOrWhiteSpace(raw))
                    return (false, code, sw.ElapsedMilliseconds, model, $"HTTP {code} 可达，但返回空响应");
                return (true, code, sw.ElapsedMilliseconds, model, $"连接成功（{model} · {ModelProviderProtocols.DisplayName(protocol)} · {sw.ElapsedMilliseconds}ms）");
            }
            if (code is 301 or 302 or 307 or 308 && resp.Headers.Location is { } loc)
            {
                var resolvedLoc = loc.IsAbsoluteUri ? loc : new Uri(targetUri, loc);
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
            return (false, 0, sw.ElapsedMilliseconds, model, "连接超时（15s），请检查网络或提供方地址。");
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

    private static (string? Thinking, string? Content, int? InputTokens, int? OutputTokens, bool Finished, string? Error) ParseChatChunkOrResponse(
        string jsonPayload,
        AgentConfig config)
    {
        string? thinking = null;
        var finished = false;
        string? content = null;
        int? inputTokens = null;
        int? outputTokens = null;

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, null, null, null, false, "中转站响应格式错误");
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            {
                var detail = error.ValueKind == JsonValueKind.Object ? ExtractStringField(error, "message", config) : null;
                return (null, null, null, null, false, detail ?? "中转站返回错误事件");
            }

            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].ValueKind == JsonValueKind.Object)
            {
                var choice = choices[0];
                finished = choice.TryGetProperty("finish_reason", out var end) && end.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(end.GetString());
                if (choice.TryGetProperty("delta", out var obj) && obj.ValueKind == JsonValueKind.Object)
                {
                    thinking = ExtractReasoningString(obj, config);
                    content = ExtractStringField(obj, "content", config);
                }
                else if (choice.TryGetProperty("message", out var msgObj) && msgObj.ValueKind == JsonValueKind.Object)
                {
                    finished = true;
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
        catch (JsonException) { return (null, null, null, null, false, "中转站返回无效 JSON"); }

        return (thinking, content, inputTokens, outputTokens, finished, null);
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
