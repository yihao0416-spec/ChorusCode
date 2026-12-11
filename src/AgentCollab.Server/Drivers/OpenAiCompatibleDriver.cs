using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>Runs a configured OpenAI-compatible relay directly over HTTP.</summary>
public sealed class OpenAiCompatibleDriver : IAgentDriver
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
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
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: "未选择模型，请先在 API 设置中选择模型。");
            yield break;
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(config.CustomApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.CustomApiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Content = new StringContent(JsonSerializer.Serialize(new
        {
            model,
            stream = true,
            messages = new[] { new { role = "user", content = request.Prompt } }
        }), Encoding.UTF8, "application/json");

        HttpResponseMessage? response = null;
        string? requestError = null;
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

        var successfulResponse = response!;
        using (successfulResponse)
        {
            if (!successfulResponse.IsSuccessStatusCode)
            {
                var body = await successfulResponse.Content.ReadAsStringAsync(request.CancellationToken);
                body = CredentialRedactor.Redact(body, config);
                yield return new AgentStreamEvent(AgentEventKind.Error, Text: $"中转站返回 HTTP {(int)successfulResponse.StatusCode}：{body[..Math.Min(body.Length, 1000)]}");
                yield break;
            }

            using var stream = await successfulResponse.Content.ReadAsStreamAsync(request.CancellationToken);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(request.CancellationToken) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data == "[DONE]") break;
                string? text = null;
                try
                {
                    using var doc = JsonDocument.Parse(data);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("choices", out var choices) &&
                        choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 && choices[0].ValueKind == JsonValueKind.Object &&
                        choices[0].TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object &&
                        delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                        text = content.GetString();
                }
                catch (JsonException) { }
                if (!string.IsNullOrEmpty(text))
                    yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: CredentialRedactor.Redact(text, config));
            }
        }
        yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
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
