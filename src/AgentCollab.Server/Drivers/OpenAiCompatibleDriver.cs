using System.Diagnostics;
using System.Globalization;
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
    private const string CancelledText = "已取消执行。";
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly HttpClient ProbeHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    public AgentDriverType DriverType => AgentDriverType.OpenAiCompatible;

    public async IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var ct = request.CancellationToken;
        if (ct.IsCancellationRequested)
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: CancelledText);
            yield break;
        }

        var config = request.Agent;
        if (!TryGetEndpoints(config.CustomBaseUrl, out var endpoint, out _))
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: "API Base URL 无效，请检查 /v1/chat/completions 地址。");
            yield break;
        }
        var configuredModel = string.IsNullOrWhiteSpace(config.DefaultModel) ? config.CliDefaultModel : config.DefaultModel;
        if (string.IsNullOrWhiteSpace(configuredModel))
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: "未选择模型，请先在 AI 中转站设置中选择或填写默认模型。");
            yield break;
        }

        var model = configuredModel.Trim();
        var redaction = CredentialRedactor.For(config);
        var effortPlan = ReasoningEffortResolver.ResolveForAgent(config, request.ReasoningEffort);
        var userContent = BuildUserMessageContent(request.Prompt, request.Attachments);
        var payload = new Dictionary<string, object>
        {
            ["model"] = model, ["stream"] = true,
            ["messages"] = new[] { new { role = "user", content = userContent } },
            ["stream_options"] = new { include_usage = true }
        };
        if (!string.IsNullOrWhiteSpace(effortPlan.EffortFlag))
            payload["reasoning_effort"] = effortPlan.EffortFlag;

        // Only a rejection of optional fields may be retried, before any response is streamed.
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage? response = null;
            string? error = null;
            try
            {
                using var req = CreateRequest(endpoint, config, ModelProviderProtocols.OpenAiCompletions, payload);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(Http.Timeout);
                response = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var detail = await response.Content.ReadAsStringAsync(deadline.Token);
                    if (attempt == 0 && (int)response.StatusCode == 400 && ShouldRetryWithoutOptionalParams(detail))
                    {
                        response.Dispose();
                        payload.Remove("reasoning_effort");
                        payload.Remove("stream_options");
                        continue;
                    }
                    var safe = redaction.Redact(detail) ?? "";
                    error = $"中转站返回 HTTP {(int)response.StatusCode}：{safe[..Math.Min(safe.Length, 1000)]}";
                }
            }
            catch (OperationCanceledException) { error = ct.IsCancellationRequested ? CancelledText : "连接中转站超时。"; }
            catch (Exception ex) { error = $"中转站连接失败：{redaction.Redact(ex.Message)}"; }

            using (response)
            {
                if (error != null || response is null)
                    yield return new AgentStreamEvent(AgentEventKind.Error, Text: error);
                else
                    await foreach (var evt in ReadReplyAsync(response.Content, model, redaction, ct))
                        yield return evt;
            }
            yield break;
        }
    }

    private static HttpRequestMessage CreateRequest(Uri uri, AgentConfig config, string protocol, object payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri);
        var key = config.CustomApiKey;
        if (protocol == ModelProviderProtocols.AnthropicMessages)
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        if (!string.IsNullOrWhiteSpace(key))
        {
            if (protocol == ModelProviderProtocols.AnthropicMessages) request.Headers.TryAddWithoutValidation("x-api-key", key);
            else if (protocol == ModelProviderProtocols.Gemini) request.Headers.TryAddWithoutValidation("x-goog-api-key", key);
            else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        if (protocol == ModelProviderProtocols.OpenAiCompletions)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return request;
    }

    private static async IAsyncEnumerable<AgentStreamEvent> ReadReplyAsync(HttpContent body, string model,
        CredentialRedactionScope redaction, [EnumeratorCancellation] CancellationToken ct)
    {
        int? inputTokens = null;
        int? outputTokens = null;
        const string htmlError = "收到 HTML 页面，请检查中转站地址或维护状态";
        var isHtml = string.Equals(body.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase);
        string? failure = isHtml ? htmlError : null;
        var thinkingCarry = new StringBuilder();
        var textCarry = new StringBuilder();
        var thinkingStarted = false;
        var hasText = false;
        var finished = false;

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var frames = ReadPayloadsAsync(body, idle.Token).GetAsyncEnumerator();
        while (failure is null && !ct.IsCancellationRequested)
        {
            try
            {
                // ResponseHeadersRead stops the HTTP timeout when the headers arrive.
                idle.CancelAfter(Http.Timeout);
                if (!await frames.MoveNextAsync()) break;
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (OperationCanceledException) { failure = "响应读取超时"; break; }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
            {
                failure = "响应传输中断";
                break;
            }
            if (ct.IsCancellationRequested) break;
            var (payload, eventName, isSse) = frames.Current;
            if (string.IsNullOrWhiteSpace(payload)) continue;
            if (IsHtmlPayload(payload)) { failure = htmlError; break; }
            if (payload.AsSpan().Trim().SequenceEqual("[DONE]")) { finished = true; break; }

            var part = ParseChatChunkOrResponse(payload, eventName, redaction);
            if (part.Error != null) { failure = part.Error; break; }
            inputTokens = part.InputTokens ?? inputTokens;
            outputTokens = part.OutputTokens ?? outputTokens;
            finished |= part.Finished || !isSse;
            if (part.Thinking is { Length: > 0 } reasoning)
            {
                if (!thinkingStarted) yield return new AgentStreamEvent(AgentEventKind.Phase, Text: "thinking");
                thinkingStarted = true;
                var safe = redaction.RedactDelta(reasoning, thinkingCarry);
                if (safe.Length > 0) yield return new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: safe);
            }
            if (part.Content is { Length: > 0 } content)
            {
                hasText |= !string.IsNullOrWhiteSpace(content);
                var safe = redaction.RedactDelta(content, textCarry);
                if (safe.Length > 0) yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: safe);
            }
            if (!isSse) break;
        }

        if (thinkingCarry.Length > 0)
            yield return new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: redaction.Flush(thinkingCarry));
        if (textCarry.Length > 0)
            yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: redaction.Flush(textCarry));
        if (!hasText) failure ??= "未收到有效的模型回复";
        if (!finished) failure ??= "流式响应中断，未收到结束事件";
        var error = ct.IsCancellationRequested ? CancelledText : failure == null ? null : $"{model} · {failure}";
        yield return new AgentStreamEvent(error == null ? AgentEventKind.TurnCompleted : AgentEventKind.Error,
            Text: error, InputTokens: inputTokens, OutputTokens: outputTokens);
    }

    private static bool IsHtmlPayload(string payload) => payload.AsSpan().TrimStart().StartsWith("<");

    private static async IAsyncEnumerable<(string Payload, string? EventName, bool IsSse)> ReadPayloadsAsync(
        HttpContent body, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(await body.ReadAsStreamAsync(ct), Encoding.UTF8, true, 16384);
        // Some relays use a generic content type, so detect the framing from the first field.
        var data = new StringBuilder();
        string? eventName = null;
        var sawSse = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            var span = line.AsSpan().TrimStart();
            if (span.IsEmpty)
            {
                if (data.Length > 0) yield return (data.ToString(), eventName, true);
                data.Clear();
                eventName = null;
                continue;
            }
            if (span.StartsWith(":") || span.StartsWith("id:") || span.StartsWith("retry:")) continue;
            if (span.StartsWith("event:"))
            {
                eventName = span[6..].Trim().ToString();
                sawSse = true;
            }
            else if (span.StartsWith("data:") || span.SequenceEqual("data"))
            {
                sawSse = true;
                var value = span.Length > 5 ? span[5..].Trim().ToString() : "";
                // Keep multiline JSON intact, but accept relays that omit blank lines between objects.
                if (data.Length > 0 && data[^1] == '}' && (value.StartsWith('{') || value == "[DONE]"))
                {
                    yield return (data.ToString(), eventName, true);
                    data.Clear();
                    eventName = null;
                }
                if (data.Length > 0) data.Append('\n');
                data.Append(value);
            }
            else if (!sawSse)
            {
                yield return (IsHtmlPayload(line) ? line : line + "\n" + await reader.ReadToEndAsync(ct), null, false);
                yield break;
            }
        }
        if (data.Length > 0) yield return (data.ToString(), eventName, true);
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
            var targetUri = chatUri;
            if (protocol == ModelProviderProtocols.Gemini)
                targetUri = new Uri($"{chatUri.AbsoluteUri.TrimEnd('/')}/{Uri.EscapeDataString(model)}:generateContent");
            var messages = new[] { new { role = "user", content = "ping" } };
            object payload = protocol switch
            {
                ModelProviderProtocols.AnthropicMessages => new { model, max_tokens = 8, messages },
                ModelProviderProtocols.OpenAiResponses => new { model, input = "ping", max_output_tokens = 16 },
                ModelProviderProtocols.Gemini => new { contents = new[] { new { parts = new[] { new { text = "ping" } } } } },
                _ => new { model, stream = true, max_tokens = 8, messages }
            };
            using var req = CreateRequest(targetUri, config, protocol, payload);

            using var resp = await ProbeHttp.SendAsync(req, ct);
            var code = (int)resp.StatusCode;
            if (resp.IsSuccessStatusCode)
            {
                if (protocol == ModelProviderProtocols.OpenAiCompletions)
                {
                    await foreach (var evt in ReadReplyAsync(resp.Content, model, CredentialRedactor.For(config), ct))
                    {
                        if (evt.Kind == AgentEventKind.Error)
                        {
                            ct.ThrowIfCancellationRequested();
                            return (false, code, sw.ElapsedMilliseconds, model, $"HTTP {code} 可达，{evt.Text}");
                        }
                    }
                    var mode = resp.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true
                        ? "支持流式输出" : "可对话，返回普通 JSON";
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

    private static object BuildUserMessageContent(string prompt, IReadOnlyList<AttachmentRef>? attachments)
    {
        if (attachments is not { Count: > 0 }) return prompt;
        var parts = new List<object> { new { type = "text", text = prompt } };
        foreach (var att in attachments)
        {
            if (!string.Equals(att.Kind, "image", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(att.LocalPath))
                continue;
            var mime = GetImageMimeType(att.LocalPath);
            if (mime is null) continue;
            try
            {
                using var file = File.OpenRead(att.LocalPath);
                var length = file.Length;
                if (length <= 0 || length > MaxInlineImageBytes) continue;
                var bytes = new byte[(int)length];
                file.ReadExactly(bytes);
                var url = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
                parts.Add(new { type = "image_url", image_url = new { url } });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A missing or unreadable image must not discard the user's text.
            }
        }
        return parts.Count == 1 ? prompt : parts;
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

    private static bool ShouldRetryWithoutOptionalParams(string? errBody)
    {
        if (string.IsNullOrWhiteSpace(errBody)) return false;
        return errBody.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase)
            || errBody.Contains("stream_options", StringComparison.OrdinalIgnoreCase)
            || errBody.Contains("include_usage", StringComparison.OrdinalIgnoreCase)
            || errBody.Contains("extra_forbidden", StringComparison.OrdinalIgnoreCase)
            || errBody.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
            || errBody.Contains("unknown field", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Thinking, string? Content, int? InputTokens, int? OutputTokens, bool Finished, string? Error) ParseChatChunkOrResponse(
        string jsonPayload,
        string? eventName,
        CredentialRedactionScope redaction)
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

            var hasError = root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null;
            var isErrorEvent = string.Equals(eventName, "error", StringComparison.Ordinal) ||
                (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                 type.GetString() is "error" or "response.failed");
            if (hasError || isErrorEvent)
            {
                string? detail = null;
                if (hasError)
                    detail = error.ValueKind == JsonValueKind.Object ? ExtractStringField(error, "message") : ExtractText(error);
                detail ??= ExtractStringField(root, "message") ?? ExtractStringField(root, "error");
                detail = redaction.Redact(detail);
                return (null, null, null, null, false,
                    string.IsNullOrWhiteSpace(detail) ? "中转站返回错误事件" : detail);
            }

            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].ValueKind == JsonValueKind.Object)
            {
                var choice = choices[0];
                finished = choice.TryGetProperty("finish_reason", out var end) && end.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(end.GetString());
                var delta = choice.TryGetProperty("delta", out var obj) && obj.ValueKind == JsonValueKind.Object;
                if (delta || (choice.TryGetProperty("message", out obj) && obj.ValueKind == JsonValueKind.Object))
                {
                    finished |= !delta;
                    thinking = ExtractStringField(obj, "reasoning_content") ?? ExtractStringField(obj, "reasoning");
                    content = ExtractStringField(obj, "content") ?? ExtractStringField(obj, "refusal");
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



    private static string? ExtractStringField(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var prop) ? ExtractText(prop) : null;

    private static string? ExtractText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        if (value.ValueKind != JsonValueKind.Array) return null;

        StringBuilder? combined = null;
        foreach (var part in value.EnumerateArray())
        {
            var text = part.ValueKind == JsonValueKind.String
                ? part.GetString()
                : part.ValueKind == JsonValueKind.Object ? ExtractStringField(part, "text") : null;
            if (!string.IsNullOrEmpty(text)) (combined ??= new StringBuilder()).Append(text);
        }
        return combined?.ToString();
    }

    private static bool TryGetInt(JsonElement obj, string field, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(field, out var prop)) return false;
        if (prop.ValueKind == JsonValueKind.Number) return prop.TryGetInt32(out value) && value >= 0;
        return prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= 0;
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
