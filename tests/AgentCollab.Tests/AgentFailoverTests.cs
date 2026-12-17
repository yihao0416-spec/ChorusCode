using System.Text.Json;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public class AgentFailoverTests
{
    // ---- 设置模型与归一化 ----

    [Fact]
    public void AgentFailoverSettings_DefaultsAreConservative()
    {
        var settings = new AgentFailoverSettings();

        Assert.False(settings.Enabled);
        Assert.False(settings.Automatic);
        Assert.Empty(settings.AgentIds);
        Assert.Equal([AgentFailover.Quota, AgentFailover.Balance], settings.Triggers);
        Assert.True(settings.Notify);
        Assert.True(settings.PreserveSession);
    }

    [Fact]
    public void AppSettings_Normalized_DefaultsAgentFailoverAndDeepClones()
    {
        var source = new AppSettings
        {
            AgentFailover = new AgentFailoverSettings
            {
                Enabled = true,
                Automatic = true,
                AgentIds = [" codex ", "", "codex", "claude", " CODEX "],
                Triggers = ["QUOTA", " rate ", "bogus", "quota", "MODEL"],
                Notify = false,
                PreserveSession = false
            }
        };

        var normalized = source.Normalized();

        Assert.True(normalized.AgentFailover.Enabled);
        Assert.True(normalized.AgentFailover.Automatic);
        Assert.Equal(["codex", "claude"], normalized.AgentFailover.AgentIds);
        Assert.Equal(["quota", "rate", "model"], normalized.AgentFailover.Triggers);
        Assert.False(normalized.AgentFailover.Notify);
        Assert.False(normalized.AgentFailover.PreserveSession);

        // 归一化结果是独立副本：修改它不能反向影响原对象。
        normalized.AgentFailover.AgentIds.Add("gemini");
        normalized.AgentFailover.Triggers.Clear();
        Assert.Equal([" codex ", "", "codex", "claude", " CODEX "], source.AgentFailover.AgentIds);
        Assert.Equal(["QUOTA", " rate ", "bogus", "quota", "MODEL"], source.AgentFailover.Triggers);

        // 旧配置缺少 agentFailover，或反序列化为 null 时，回落到默认值。
        var legacy = JsonSerializer.Deserialize<AppSettings>("{}", CamelCaseOptions)!;
        var legacyNormalized = legacy.Normalized();
        Assert.NotNull(legacyNormalized.AgentFailover);
        Assert.False(legacyNormalized.AgentFailover.Enabled);
        Assert.Equal([AgentFailover.Quota, AgentFailover.Balance], legacyNormalized.AgentFailover.Triggers);
        Assert.True(legacyNormalized.AgentFailover.Notify);
        Assert.True(legacyNormalized.AgentFailover.PreserveSession);

        var nulled = new AppSettings { AgentFailover = null! };
        var nulledNormalized = nulled.Normalized();
        Assert.NotNull(nulledNormalized.AgentFailover);
        Assert.False(nulledNormalized.AgentFailover.Enabled);
    }

    [Fact]
    public void AgentFailoverSettings_Triggers_FallBackToDefaultsWhenEmptyOrInvalid()
    {
        Assert.Equal(["quota", "balance"], new AgentFailoverSettings { Triggers = [] }.Normalized().Triggers);
        Assert.Equal(["quota", "balance"], new AgentFailoverSettings { Triggers = null! }.Normalized().Triggers);
        Assert.Equal(["quota", "balance"], new AgentFailoverSettings { Triggers = ["bogus", " ", ""] }.Normalized().Triggers);
        Assert.Equal(["network", "timeout"], new AgentFailoverSettings { Triggers = ["NETWORK", " Timeout ", "unknown"] }.Normalized().Triggers);
    }

    [Fact]
    public void AgentFailoverSettings_SupportsAllNineTriggersAndPreservesOrder()
    {
        var all = new[] { "quota", "balance", "auth", "rate", "network", "timeout", "failures", "model", "context" };
        foreach (var key in all)
            Assert.True(AgentFailover.IsTrigger(key));
        Assert.False(AgentFailover.IsTrigger("unknown"));
        Assert.False(AgentFailover.IsTrigger("QUOTA"));
        Assert.False(AgentFailover.IsTrigger(null));

        Assert.Equal(all, AgentFailover.TriggerKeys);
        var normalized = new AgentFailoverSettings { Triggers = [.. all] }.Normalized();
        Assert.Equal(all, normalized.Triggers);
    }

    [Fact]
    public void AgentFailoverSettings_Clone_IsIndependent()
    {
        var original = new AgentFailoverSettings
        {
            Enabled = true,
            Automatic = false,
            AgentIds = ["codex", "claude"],
            Triggers = ["quota", "timeout"],
            Notify = true,
            PreserveSession = false
        };

        var clone = original.Clone();
        Assert.NotSame(original, clone);
        Assert.NotSame(original.AgentIds, clone.AgentIds);
        Assert.NotSame(original.Triggers, clone.Triggers);
        Assert.Equal(original.AgentIds, clone.AgentIds);
        Assert.Equal(original.Triggers, clone.Triggers);

        clone.AgentIds.Reverse();
        clone.Triggers.Add("rate");
        clone.Enabled = false;
        Assert.Equal(["codex", "claude"], original.AgentIds);
        Assert.Equal(["quota", "timeout"], original.Triggers);
        Assert.True(original.Enabled);
    }

    [Fact]
    public void AppSettings_AgentFailover_SerializesCamelCaseAndRoundTripsViaDatabase()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"chorus-failover-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(tempDir);
            db.SaveAppSettings(new AppSettings
            {
                AgentFailover = new AgentFailoverSettings
                {
                    Enabled = true,
                    Automatic = true,
                    AgentIds = ["claude", "codex"],
                    Triggers = ["quota", "balance", "rate", "timeout", "failures"],
                    Notify = false,
                    PreserveSession = false
                }
            });

            var loaded = db.GetAppSettings();
            Assert.True(loaded.AgentFailover.Enabled);
            Assert.True(loaded.AgentFailover.Automatic);
            Assert.Equal(["claude", "codex"], loaded.AgentFailover.AgentIds);
            Assert.Equal(["quota", "balance", "rate", "timeout", "failures"], loaded.AgentFailover.Triggers);
            Assert.False(loaded.AgentFailover.Notify);
            Assert.False(loaded.AgentFailover.PreserveSession);

            // 序列化契约：与前端 agent-failover.js 的 read() 字段一致。
            var json = JsonSerializer.Serialize(loaded, CamelCaseOptions);
            using var doc = JsonDocument.Parse(json);
            var node = doc.RootElement.GetProperty("agentFailover");
            Assert.True(node.GetProperty("enabled").GetBoolean());
            Assert.True(node.GetProperty("automatic").GetBoolean());
            Assert.Equal(["claude", "codex"], node.GetProperty("agentIds").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.Equal(["quota", "balance", "rate", "timeout", "failures"], node.GetProperty("triggers").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.False(node.GetProperty("notify").GetBoolean());
            Assert.False(node.GetProperty("preserveSession").GetBoolean());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static readonly JsonSerializerOptions CamelCaseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // ---- Classify：额度 / 余额 / 认证 / 限速 / 网络 / 超时 / 模型 / 上下文 / 执行失败 / 未知 ----

    [Theory]
    // quota
    [InlineData("You exceeded your current quota, please check your plan and billing details.", "quota")]
    [InlineData("""{"error":{"message":"You exceeded your current quota, please check your plan and billing details.","type":"insufficient_quota","param":null,"code":"insufficient_quota"}}""", "quota")]
    [InlineData("中转站返回 HTTP 429：{\"error\":{\"message\":\"You exceeded your current quota, please check your plan and billing details.\",\"type\":\"insufficient_quota\",\"code\":\"insufficient_quota\"}}", "quota")]
    [InlineData("Claude AI usage limit reached|1730000000", "quota")]
    [InlineData("You've hit your usage limit. Upgrade to Plus to continue using Codex, or try again at Dec 20th, 2026 3:00 PM.", "quota")]
    [InlineData("You have reached your specified API usage limits. You will regain access on 2026-01-01 at 00:00 UTC.", "quota")]
    [InlineData("You've hit your limit · resets 5pm (Asia/Shanghai)", "quota")]
    [InlineData("""{"error":{"message":"用户额度不足","type":"insufficient_user_quota"}}""", "quota")]
    [InlineData("今日免费额度已用完", "quota")]
    [InlineData("429", "rate")]
    [InlineData("401", "auth")]
    [InlineData("402", "balance")]
    [InlineData("504", "timeout")]
    [InlineData("500", "unknown")]
    [InlineData("""{"type":"error","message":"You've hit your usage limit. Upgrade to Plus to continue using Codex."}""", "quota")]
    [InlineData("Quota exceeded for quota metric 'Generate Content API requests per day' and limit 'Generate requests per day' of service 'generativelanguage.googleapis.com'.", "quota")]

    // balance
    [InlineData("Your credit balance is too low to access the Anthropic API.", "balance")]
    [InlineData("""API Error: 400 {"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits."}}""", "balance")]
    [InlineData("""{"error":{"message":"Insufficient Balance","type":"unknown_error","param":null,"code":"invalid_request_error"}}""", "balance")]
    [InlineData("Insufficient balance. Please top up your account.", "balance")]
    [InlineData("余额不足，请充值后再试", "balance")]
    [InlineData("账户没有余额了", "balance")]
    [InlineData("中转站返回 HTTP 402：{\"error\":{\"message\":\"余额不足\",\"type\":\"insufficient_quota\"}}", "balance")]
    [InlineData("""{"error":{"message":"Payment Required","code":"payment_required"}}""", "balance")]
    [InlineData("Your account is out of credits.", "balance")]
    [InlineData("""{"type":"error","error":{"type":"billing_error","message":"Billing error"}}""", "balance")]
    [InlineData("You have exceeded your monthly budget limit.", "balance")]

    // auth
    [InlineData("Invalid API key · Please run /login", "auth")]
    [InlineData("Not logged in · Please run /login", "auth")]
    [InlineData("""{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""", "auth")]
    [InlineData("""API Error: 401 {"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""", "auth")]
    [InlineData("401 Unauthorized", "auth")]
    [InlineData("unexpected status 403 Forbidden: <html>forbidden</html>", "auth")]
    [InlineData("中转站返回 HTTP 401：{\"error\":\"invalid key sk-***\"}", "auth")]
    [InlineData("""{"error":{"code":"invalid_api_key","message":"Incorrect API key provided: sk-***."}}""", "auth")]
    [InlineData("OAuth token has expired, please re-authenticate", "auth")]
    [InlineData("请先登录后再使用", "auth")]
    [InlineData("认证已过期，请重新登录", "auth")]
    [InlineData("""{"error":{"message":"无效的令牌","type":"new_api_error"}}""", "auth")]
    [InlineData("""{"type":"error","error":{"type":"permission_error","message":"Your API key does not have permission to use the specified resource."}}""", "auth")]

    // model
    [InlineData("""{"error":{"message":"The model `gpt-5-codex` does not exist or you do not have access to it.","type":"invalid_request_error","param":null,"code":"model_not_found"}}""", "model")]
    [InlineData("The model `claude-3-5-sonnet-20241022` does not exist", "model")]
    [InlineData("""{"type":"error","error":{"type":"not_found_error","message":"model: claude-3-5-sonnet-20241022"}}""", "model")]
    [InlineData("model_not_found", "model")]
    [InlineData("未选择模型，请先在 AI 中转站设置中选择或填写默认模型。", "model")]
    [InlineData("模型不存在或当前不可用", "model")]
    [InlineData("该模型不支持，请更换模型", "model")]
    [InlineData("unsupported model: gpt-99", "model")]

    // context
    [InlineData("Context length exceeded", "context")]
    [InlineData("上下文窗口已满", "context")]
    [InlineData("""{"error":{"message":"This model's maximum context length is 128000 tokens. However, you requested 130000 tokens (130000 in the messages, 0 in the completion).","type":"invalid_request_error","param":"messages","code":"context_length_exceeded"}}""", "context")]
    [InlineData("prompt is too long: 212000 tokens > 200000 maximum", "context")]
    [InlineData("""API Error: 400 {"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 212000 tokens > 200000 maximum"}}""", "context")]
    [InlineData("input length and `max_tokens` exceed context limit: 188240 + 21333 > 200000, decrease input length or `max_tokens` and try again", "context")]
    [InlineData("The input token count (1190000) exceeds the maximum number of tokens allowed (1048576).", "context")]
    [InlineData("上下文长度超出限制，请压缩对话", "context")]
    [InlineData("对话内容过长，请缩短后重试", "context")]
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"context_length_exceeded"}}""", "context")]

    // rate
    [InlineData("Rate limit reached for gpt-4o in organization org-xxx on requests per min (RPM): Limit 3, Used 3, Requested 1.", "rate")]
    [InlineData("""{"error":{"message":"Rate limit reached for gpt-4o in organization org-xxx on tokens per min (TPM): Limit 30000, Used 29000, Requested 2000.","type":"requests","param":null,"code":"rate_limit_exceeded"}}""", "rate")]
    [InlineData("""API Error: 429 {"type":"error","error":{"type":"rate_limit_error","message":"This request would exceed your organization's rate limit"}}""", "rate")]
    [InlineData("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", "rate")]
    [InlineData("""API Error: 529 {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", "rate")]
    [InlineData("""{"type":"turn.failed","error":{"message":"exceeded retry limit, last status: 429 Too Many Requests"}}""", "rate")]
    [InlineData("Too Many Requests", "rate")]
    [InlineData("中转站返回 HTTP 429：{\"error\":{\"message\":\"上游负载已饱和，请稍后再试\",\"type\":\"upstream_error\"}}", "rate")]
    [InlineData("HTTP 503 Service Unavailable", "rate")]
    [InlineData("GoogleGenerativeAI Error: [429 Too Many Requests] Resource has been exhausted (e.g. check quota).", "rate")]
    [InlineData("Quota exceeded for quota metric 'Generate Content API requests per minute' and limit 'GenerateContent request limit per minute for a region'", "rate")]
    [InlineData("请求过于频繁，请稍后再试", "rate")]
    [InlineData("{\"type\":\"turn.failed\",\"error\":{\"message\":\"Responses API error: 429 {\\\"error\\\":{\\\"type\\\":\\\"rate_limit_exceeded\\\",\\\"message\\\":\\\"Rate limit reached\\\"}}\"}}", "rate")]

    // network
    [InlineData("error sending request for url (https://api.openai.com/v1/responses): error trying to connect: tcp connect error: Connection refused (os error 10061)", "network")]
    [InlineData("error sending request for url (https://api.openai.com/v1/responses): error trying to connect: dns error: failed to lookup address information: No such host is known.", "network")]
    [InlineData("connect ECONNREFUSED 127.0.0.1:443", "network")]
    [InlineData("getaddrinfo ENOTFOUND api.openai.com", "network")]
    [InlineData("socket hang up", "network")]
    [InlineData("TypeError: fetch failed", "network")]
    [InlineData("网络连接失败，请检查网络设置", "network")]
    [InlineData("响应传输中断", "network")]
    [InlineData("Client network socket disconnected before secure TLS connection was established", "network")]
    [InlineData("连接被拒绝", "network")]
    [InlineData("""{"type":"turn.failed","error":{"message":"stream error: connection reset by peer"}}""", "network")]

    // timeout
    [InlineData("Request timed out", "timeout")]
    [InlineData("timeout of 60000ms exceeded", "timeout")]
    [InlineData("connect ETIMEDOUT 1.2.3.4:443", "timeout")]
    [InlineData("error sending request for url (https://api.openai.com/v1/responses): operation timed out", "timeout")]
    [InlineData("context deadline exceeded", "timeout")]
    [InlineData("操作超过 30 秒未完成。", "timeout")]
    [InlineData("请求超时，请稍后重试", "timeout")]
    [InlineData("HTTP 504 Gateway Timeout", "timeout")]
    [InlineData("""{"type":"turn.failed","error":{"message":"stream error: operation timed out"}}""", "timeout")]

    // failures
    [InlineData("Codex 执行失败", "failures")]
    [InlineData("Claude 执行出错", "failures")]
    [InlineData("无法启动 Codex CLI 进程。", "failures")]
    [InlineData("ACP 进程已退出。", "failures")]
    [InlineData("Command failed with exit code 1", "failures")]
    [InlineData("process exited with code 137", "failures")]
    [InlineData("Antigravity CLI 结束状态: ERROR", "failures")]
    [InlineData("""{"type":"turn.failed","error":{"message":"Codex 执行失败"}}""", "failures")]
    [InlineData("""{"type":"result","subtype":"error_during_execution","is_error":true,"result":"boom"}""", "failures")]

    // unknown：空文本、取消、工具/文件错误、通用服务端错误、含义不明的内容一律不误判
    [InlineData(null, "unknown")]
    [InlineData("", "unknown")]
    [InlineData("   \r\n  ", "unknown")]
    [InlineData("已取消执行。", "unknown")]
    [InlineData("Operation was canceled.", "unknown")]
    [InlineData("boom", "unknown")]
    [InlineData("Permission denied: /root/secret.txt", "unknown")]
    [InlineData("SyntaxError: Unexpected token < in JSON at position 0", "unknown")]
    [InlineData("500 Internal Server Error", "unknown")]
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens: 100000 > 8192"}}""", "unknown")]
    [InlineData("""{"type":"result","subtype":"success","is_error":false,"result":"这里讨论 rate limit 与 HTTP 429 Too Many Requests 的示例"}""", "unknown")]
    public void Classify_MapsErrorsToTriggerKeysOrUnknown(string? error, string expected)
    {
        Assert.Equal(expected, AgentFailover.Classify(error));
    }

    [Fact]
    public void Classify_AlwaysReturnsCatalogKeyOrUnknown()
    {
        var allowed = new HashSet<string>(AgentFailover.TriggerKeys) { AgentFailover.Unknown };
        string?[] samples =
        [
            null, "", "unknown error", "something went wrong", "{not json", "[]", "{}",
            "{\"error\":123}", "{\"error\":{\"message\":\"\"}}", "HTTP 418 I'm a teapot",
            "错误：未知异常", "Error: tool call failed", "canceled by user", "401", "429"
        ];
        foreach (var sample in samples)
        {
            var result = AgentFailover.Classify(sample);
            Assert.Contains(result, allowed);
        }
    }

    [Fact]
    public void Classify_DoesNotConfuseQuotaWithRateOrBalance()
    {
        // OpenAI 在 HTTP 429 上返回 insufficient_quota：应归额度而不是限速。
        Assert.Equal("quota", AgentFailover.Classify("HTTP 429: {\"error\":{\"code\":\"insufficient_quota\",\"message\":\"You exceeded your current quota, please check your plan and billing details.\"}}"));
        // 纯 429 / 限速文本归限速。
        Assert.Equal("rate", AgentFailover.Classify("HTTP 429: {\"error\":{\"message\":\"Too many requests\"}}"));
        Assert.Equal("rate", AgentFailover.Classify("HTTP 429"));
        // 余额与额度区分。
        Assert.Equal("balance", AgentFailover.Classify("Insufficient Balance"));
        Assert.Equal("quota", AgentFailover.Classify("Insufficient Quota"));
        // 断网、超时与限速区分。
        Assert.Equal("timeout", AgentFailover.Classify("connect ETIMEDOUT"));
        Assert.Equal("network", AgentFailover.Classify("connect ECONNREFUSED"));
        Assert.Equal("rate", AgentFailover.Classify("429 Too Many Requests"));
    }
}
