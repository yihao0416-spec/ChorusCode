using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentCollab.Server.Models;

/// <summary>
/// 备用智能体（故障转移）设置，保存在 <see cref="AppSettings.AgentFailover"/> 中。
/// 主智能体由当前角色绑定决定；<see cref="AgentIds"/> 是有序的备用智能体 id 列表。
/// </summary>
public class AgentFailoverSettings
{
    /// <summary>是否启用故障转移，默认关闭。</summary>
    public bool Enabled { get; set; }

    /// <summary>true 直接切换，false（默认）先询问用户。</summary>
    public bool Automatic { get; set; }

    /// <summary>有序备用智能体 id 列表；运行时由调度方跳过主智能体自身与当前不可用的项。</summary>
    public List<string> AgentIds { get; set; } = [];

    /// <summary>允许触发切换的故障类型，取值为 <see cref="AgentFailover.TriggerKeys"/>；默认 quota、balance。</summary>
    public List<string> Triggers { get; set; } = [AgentFailover.Quota, AgentFailover.Balance];

    /// <summary>发生切换时是否提示用户，默认 true。</summary>
    public bool Notify { get; set; } = true;

    /// <summary>切回相同智能体和模型时尝试复用原生会话。任务交接始终启用。</summary>
    public bool PreserveSession { get; set; } = true;

    /// <summary>返回归一化后的独立副本（深拷贝列表，不修改当前实例）。</summary>
    public AgentFailoverSettings Normalized() => new()
    {
        Enabled = Enabled,
        Automatic = Automatic,
        AgentIds = NormalizeAgentIds(AgentIds),
        Triggers = NormalizeTriggers(Triggers),
        Notify = Notify,
        PreserveSession = PreserveSession
    };

    /// <summary>返回归一化后的独立副本，等价于 <see cref="Normalized"/>。</summary>
    public AgentFailoverSettings Clone() => Normalized();

    internal static List<string> NormalizeAgentIds(IEnumerable<string>? raw)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (raw is null) return result;
        foreach (var item in raw)
        {
            var id = (item ?? string.Empty).Trim();
            if (id.Length == 0 || !seen.Add(id)) continue;
            result.Add(id);
        }
        return result;
    }

    internal static List<string> NormalizeTriggers(IEnumerable<string>? raw)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (raw is not null)
        {
            foreach (var item in raw)
            {
                var key = (item ?? string.Empty).Trim().ToLowerInvariant();
                if (!AgentFailover.IsTrigger(key) || !seen.Add(key)) continue;
                result.Add(key);
            }
        }
        return result.Count == 0 ? [.. AgentFailover.DefaultTriggers] : result;
    }
}

/// <summary>
/// 故障类型目录与错误文本分类器。
/// <para>
/// 触发条件（<see cref="TriggerKeys"/>）：quota、balance、auth、rate、network、timeout、failures、model、context。
/// </para>
/// <para>
/// <see cref="Classify"/> 只做基于错误文本的谨慎归类：无法明确归类（空文本、用户取消、工具/文件错误、
/// 500/502 等服务端通用错误、含义不明的文本）一律返回 <see cref="Unknown"/>。
/// quota 与 balance 区分「用量/配额耗尽」与「余额/点数不足」；429 在排除 quota/balance 后才归入 rate。
/// failures 仅匹配明确的进程退出/执行失败信号（此类文本之外请由调用方用连续失败计数判断）。
/// </para>
/// </summary>
public static class AgentFailover
{
    public const string Quota = "quota";
    public const string Balance = "balance";
    public const string Auth = "auth";
    public const string Rate = "rate";
    public const string Network = "network";
    public const string Timeout = "timeout";
    public const string Failures = "failures";
    public const string Model = "model";
    public const string Context = "context";
    public const string Unknown = "unknown";

    /// <summary>所有可选触发条件（也用于前端展示顺序）。</summary>
    public static readonly IReadOnlyList<string> TriggerKeys =
    [
        Quota, Balance, Auth, Rate, Network, Timeout, Failures, Model, Context
    ];

    /// <summary>默认触发条件。</summary>
    public static readonly IReadOnlyList<string> DefaultTriggers = [Quota, Balance];

    public static bool IsTrigger(string? value) =>
        value is Quota or Balance or Auth or Rate or Network or Timeout or Failures or Model or Context;

    /// <summary>
    /// 把错误文本归类为 <see cref="TriggerKeys"/> 中的一个小写 key 或 <see cref="Unknown"/>。
    /// 支持纯文本、HTTP 状态片段，以及 JSON/JSON 行内嵌的 CLI 结构化错误（Anthropic、OpenAI、Codex、Gemini 等）。
    /// </summary>
    public static string Classify(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return Unknown;
        // A partial answer may discuss a different error. Classify the actual terminal diagnostic.
        const string marker = "[错误] ";
        var terminal = error.LastIndexOf(marker, StringComparison.Ordinal);
        var raw = (terminal < 0 ? error : error[(terminal + marker.Length)..]).Trim();
        if (raw.Length == 0) return Unknown;
        if (raw.Length > 24000) raw = raw[..24000];
        // Claude CLI 的 result 行在 is_error=false 时是正常正文（可能恰好讨论报错文本），不做分类。
        if (IsSuccessfulResultRow(raw)) return Unknown;

        // 整段文本只有一个 HTTP 状态码时直接映射（500/502 等仍归 unknown）。
        if (raw.Length == 3 && int.TryParse(raw, out var bareCode))
        {
            return bareCode switch
            {
                401 or 403 => Auth,
                402 => Balance,
                408 or 504 => Timeout,
                429 or 503 or 529 => Rate,
                _ => Unknown
            };
        }

        var (fields, structuredStatuses) = ExtractStructured(raw);
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            var token = field.Trim();
            if (token.Length is > 0 and <= 80) tokens.Add(token);
        }

        var hay = raw.ToLowerInvariant();
        if (fields.Count > 0) hay += "\n" + string.Join("\n", fields).ToLowerInvariant();

        var statuses = new HashSet<int>(structuredStatuses);
        foreach (Match match in StatusContextRx.Matches(raw))
        {
            for (var group = 1; group < match.Groups.Count; group++)
            {
                if (match.Groups[group].Success && int.TryParse(match.Groups[group].Value, out var code))
                    statuses.Add(code);
            }
        }

        // 1. 上下文超限（“context window / prompt too long / 上下文过长”）
        if (ContextRx.IsMatch(hay) || HasToken(tokens,
                "context_length_exceeded", "context_window_exceeded", "prompt_too_long", "max_context_length_exceeded"))
            return Context;

        // 2. 限速 / 过载（按分钟/秒计的配额与 resource exhausted 同样属于限速）
        if (StrongRateRx.IsMatch(hay) || HasToken(tokens,
                "rate_limit_error", "rate_limit_exceeded", "too_many_requests", "overloaded_error", "engine_overloaded",
                "resource_exhausted", "requests_limit_exceeded", "request_limit_exceeded", "throttled"))
            return Rate;

        // 3. 余额不足（“credit balance is too low / 余额不足 / 402 / payment_required”）
        if (BalanceRx.IsMatch(hay) || statuses.Contains(402) || HasToken(tokens,
                "insufficient_balance", "insufficient_funds", "insufficient_credits", "payment_required",
                "billing_error", "balance_too_low", "billing_hard_limit_reached"))
            return Balance;

        // 4. 额度 / 用量用尽（HTTP 429 携带 insufficient_quota 时仍归额度）
        if (QuotaRx.IsMatch(hay) || HasToken(tokens,
                "insufficient_quota", "quota_exceeded", "usage_limit_exceeded", "usage_limit_reached"))
            return Quota;

        // 5. 认证 / 授权（401、403、未登录、无效密钥）
        if (AuthRx.IsMatch(hay) || statuses.Contains(401) || statuses.Contains(403) || HasToken(tokens,
                "authentication_error", "permission_error", "permission_denied", "invalid_api_key", "invalid_auth",
                "auth_error", "unauthorized", "unauthenticated", "not_logged_in", "invalid_token", "expired_token",
                "account_deactivated"))
            return Auth;

        // 6. 模型不可用（模型不存在 / 不支持 / 已下线）
        if (ModelRx.IsMatch(hay) || HasToken(tokens,
                "model_not_found", "model_not_available", "model_not_supported", "invalid_model",
                "unsupported_model", "unknown_model", "deployment_not_found", "model_does_not_exist"))
            return Model;

        // 7. 429 / 503 / 529：排除额度、余额与认证后的限速或服务过载
        if (statuses.Contains(429) || statuses.Contains(503) || statuses.Contains(529))
            return Rate;

        // 8. 超时（408、504、deadline exceeded、中文“超时”）
        if (TimeoutRx.IsMatch(hay) || statuses.Contains(408) || statuses.Contains(504) || HasToken(tokens,
                "timeout", "timed_out", "request_timeout", "gateway_timeout", "deadline_exceeded"))
            return Timeout;

        // 9. 网络（连接被拒绝/重置、DNS、断流、TLS）
        if (NetworkRx.IsMatch(hay) || HasToken(tokens,
                "network_error", "connection_error", "connection_refused", "connection_reset", "connection_closed",
                "econnrefused", "econnreset", "enotfound", "eai_again", "dns_error", "socket_error", "fetch_failed"))
            return Network;

        // 10. 通用执行失败（进程退出、无法启动、结束状态为 error）
        if (FailuresRx.IsMatch(hay) || HasToken(tokens,
                "turn.failed", "error_during_execution", "execution_failed", "process_exited", "exit_code"))
            return Failures;

        return Unknown;
    }

    private static bool HasToken(HashSet<string> tokens, params string[] candidates)
    {
        foreach (var candidate in candidates)
            if (tokens.Contains(candidate)) return true;
        return false;
    }

    // ---- 结构化 JSON 错误提取 ----

    private static readonly HashSet<string> StructuredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "error", "errors", "type", "code", "status", "status_code", "statusCode", "statusText",
        "message", "msg", "detail", "details", "error_code", "errorCode", "error_type", "errorType",
        "error_description", "errorDescription", "reason", "result", "subtype", "description",
        "body", "response", "data", "cause", "api_error_status"
    };

    private static (List<string> Fields, HashSet<int> Statuses) ExtractStructured(string raw)
    {
        var fields = new List<string>();
        var statuses = new HashSet<int>();
        foreach (var candidate in JsonCandidates(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                CollectJson(doc.RootElement, fields, statuses, 0);
            }
            catch (JsonException) { /* 非 JSON 片段，忽略 */ }
        }
        return (fields, statuses);
    }

    private static bool IsSuccessfulResultRow(string raw)
    {
        foreach (var candidate in JsonCandidates(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                string? type = null;
                var isErrorFalse = false;
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name.Equals("type", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                        type = prop.Value.GetString();
                    else if (prop.Name.Equals("is_error", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.False)
                        isErrorFalse = true;
                }
                if (isErrorFalse && string.Equals(type, "result", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (JsonException) { /* 非 JSON 片段 */ }
        }
        return false;
    }

    private static IEnumerable<string> JsonCandidates(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('[')) yield return trimmed;

        foreach (var line in raw.Split('\n'))
        {
            var l = line.Trim();
            if (l.Length > 1 && (l[0] == '{' || l[0] == '[')) yield return l;
        }

        var first = raw.IndexOf('{');
        if (first >= 0)
        {
            var candidate = SliceBalancedObject(raw, first);
            if (candidate is not null) yield return candidate;
        }
        var firstArray = raw.IndexOf('[');
        if (firstArray >= 0 && firstArray != first)
        {
            var candidate = SliceBalancedObject(raw, firstArray);
            if (candidate is not null) yield return candidate;
        }
    }

    private static string? SliceBalancedObject(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escape = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escape) { escape = false; continue; }
                if (ch == '\\') { escape = true; continue; }
                if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch == '{' || ch == '[') depth++;
            else if (ch == '}' || ch == ']')
            {
                depth--;
                if (depth == 0) return text[start..(i + 1)];
            }
        }
        return null;
    }

    private static void CollectJson(JsonElement element, List<string> fields, HashSet<int> statuses, int depth)
    {
        if (depth > 6) return;
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                CollectJson(item, fields, statuses, depth + 1);
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;

        string? typeValue = null;
        string? messageValue = null;
        var isErrorFalse = false;
        foreach (var prop in element.EnumerateObject())
        {
            if (prop.NameEquals("type") || prop.Name.Equals("type", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.String) typeValue = prop.Value.GetString();
            }
            else if (prop.NameEquals("message") || prop.Name.Equals("message", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.String) messageValue = prop.Value.GetString();
            }
            else if (prop.Name.Equals("is_error", StringComparison.OrdinalIgnoreCase) || prop.Name.Equals("isError", StringComparison.OrdinalIgnoreCase))
            {
                isErrorFalse = prop.Value.ValueKind is JsonValueKind.False or JsonValueKind.Null;
            }
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (!StructuredKeys.Contains(prop.Name)) continue;
            // Claude result 行非错误时 result 是模型正文，不能拿来分类。
            if (isErrorFalse && prop.Name.Equals("result", StringComparison.OrdinalIgnoreCase)) continue;
            CollectValue(prop.Value, fields, statuses, depth + 1);
        }

        // Anthropic 的 not_found_error 只有 message="model: xxx" 才能确定为模型错误。
        if (!string.IsNullOrEmpty(typeValue) && !string.IsNullOrEmpty(messageValue) &&
            typeValue.Contains("not_found", StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(messageValue, @"^\s*model\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            fields.Add("model_not_found");
    }

    private static void CollectValue(JsonElement value, List<string> fields, HashSet<int> statuses, int depth)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
            {
                var text = value.GetString();
                if (string.IsNullOrWhiteSpace(text)) return;
                if (text.Length > 4000) text = text[..4000];
                fields.Add(text);
                // Claude CLI result 里可能内嵌 “API Error: 429 {...}” 之类的结构化文本。
                var brace = text.IndexOf('{');
                if (brace >= 0 && depth < 5)
                {
                    var slice = SliceBalancedObject(text, brace);
                    if (slice is not null)
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(slice);
                            CollectJson(doc.RootElement, fields, statuses, depth + 1);
                        }
                        catch (JsonException) { /* 非 JSON，按普通文本处理 */ }
                    }
                }
                break;
            }
            case JsonValueKind.Number:
                if (value.TryGetInt32(out var number) && number is >= 100 and <= 599) statuses.Add(number);
                break;
            case JsonValueKind.Object:
                CollectJson(value, fields, statuses, depth + 1);
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    CollectValue(item, fields, statuses, depth + 1);
                break;
        }
    }

    // ---- HTTP 状态码提取 ----

    private static readonly Regex StatusContextRx = Rx(
        @"(?:http(?:/\d(?:\.\d)?)?|status(?:[\s_]*code)?|api[\s_-]*error|error[\s_-]*code|error|returned|received|got|response|code)\s*(?:[:=：]|is|was|of)?\s*(\d{3})\b" +
        @"|\b(\d{3})\s+(?:too\s+many\s+requests|unauthorized|forbidden|payment\s+required|request\s+time\s*out|gateway\s+time\s*out|service\s+unavailable|bad\s+gateway|internal\s+server\s+error)\b");

    // ---- 分类规则 ----

    private static readonly Regex ContextRx = Rx(
        @"context[\s_-]*(?:length|window)" +
        @"|\bcontext\s+limit\b" +
        @"|\bcontext\s+(?:is\s+)?too\s+(?:long|large|big)\b" +
        @"|\b(?:prompt|input|message|messages|conversation|request|payload|content)\s+(?:is\s+|are\s+)?too\s+(?:long|large|big)\b" +
        @"|\btoo\s+many\s+tokens\b" +
        @"|\bexceeds?\s+(?:the\s+)?(?:max(?:imum)?|allowed)\s+(?:number\s+of\s+)?tokens\b" +
        @"|\binput\s+token\s+count\b[^\n]{0,40}\bexceeds?\b" +
        @"|\breduce\s+(?:the\s+)?length\s+of\s+(?:the\s+)?(?:messages?|input|prompt|conversation)\b" +
        @"|\bdecrease\s+(?:the\s+)?(?:input|prompt|message)\s+length\b" +
        @"|\b(?:max|maximum)[\s_-]*context[\s_-]*(?:length|window|tokens)\b" +
        @"|\bcontext[_\s-]*overflow\b" +
        @"|\bprompt[_\s-]*too[_\s-]*long\b" +
        @"|上下文[^\n]{0,10}(?:超|过长|太长|溢出|限制|已满)" +
        @"|(?:超出|超过)[^\n]{0,8}(?:上下文|最大长度|令牌上限)" +
        @"|(?:token|令牌|上下文)[^\n]{0,10}(?:超限|超出上限|超过上限|过多|达到上限)" +
        @"|(?:提示词|输入|对话|消息|内容|文本)(?:过长|太长)" +
        @"|超过[^\n]{0,6}最大[^\n]{0,6}(?:上下文|token|令牌)");

    private static readonly Regex StrongRateRx = Rx(
        @"\brate[\s_-]*limit" +
        @"|\brate[\s_-]*(?:exceeded|error|reached)" +
        @"|\btoo[\s_-]*many[\s_-]*requests\b" +
        @"|\brequests?[\s_-]*(?:per|/)[\s_-]*(?:min(?:ute)?|sec(?:ond)?|hour)\b" +
        @"|\btokens?[\s_-]*(?:per|/)[\s_-]*(?:min(?:ute)?|sec(?:ond)?|hour)\b" +
        @"|\bper[\s_-]*(?:minute|second)\b" +
        @"|\b(?:rpm|tpm|qpm)\b" +
        @"|\boverload(?:ed)?(?:_error)?\b|\bengine[_\s-]*overloaded\b" +
        @"|\bresource[_\s-]*exhausted\b" +
        @"|\bthrottl(?:e|ed|ing)\b" +
        @"|\b(?:concurrency|concurrent)[_\s-]*(?:limit|requests?)\b" +
        @"|请求(?:过于)?频繁|访问过于频繁|操作过于频繁|调用过于频繁" +
        @"|频率(?:过高|超限|限制|过快)" +
        @"|速率(?:限制|超限|过快)" +
        @"|限流|限速" +
        @"|负载(?:已)?饱和|服务(?:繁忙|过载)|系统繁忙" +
        @"|并发[^\n]{0,6}(?:超|限制|上限)");

    private static readonly Regex BalanceRx = Rx(
        @"\binsufficient[\s_-]*(?:balance|funds|credits?)\b" +
        @"|\b(?:credit|account|wallet|available)[\s_-]*balance\b" +
        @"|\bbalance[\s_-]*(?:is[\s_-]*)?(?:too[\s_-]*low|low|insufficient|exhausted|depleted|zero|not[\s_-]*enough)\b" +
        @"|\bout[\s_-]*of[\s_-]*(?:extra[\s_-]*)?(?:credits?|funds)\b" +
        @"|\bno[\s_-]*(?:extra[\s_-]*)?credits?[\s_-]*(?:left|remaining|available|balance)\b" +
        @"|\bcredits?[\s_-]*(?:are|is)?[\s_-]*(?:exhausted|depleted|too[\s_-]*low|used[\s_-]*up|not[\s_-]*enough)\b" +
        @"|\b(?:buy|purchase|top[\s_-]*up|add)[\s_-]*(?:more[\s_-]*)?credits?\b" +
        @"|\b(?:billing|budget|spending)[\s_-]*(?:hard[\s_-]*)?limit\b" +
        @"|\bpayment[\s_-]*required\b" +
        @"|余额(?:不足|不够|过低|为\s*0|已(?:用尽|耗尽|用完))" +
        @"|没有?余额|无余额|欠费|账户余额|费用不足|资金不足");

    private static readonly Regex QuotaRx = Rx(
        @"quota" +
        @"|\bout[\s_-]*of[\s_-]*(?:extra[\s_-]*)?usage\b" +
        @"|\busage[\s_-]*limits?\b" +
        @"|\busage[\s_-]*(?:cap|exceeded|reached|exhausted)\b" +
        @"|\b(?:exceeded|exhausted|reached|hit)[\s_-]+(?:your[\s_-]+|the[\s_-]+)?(?:[\w-]+[\s_-]+){0,3}(?:usage[\s_-]+|rate[\s_-]+)?limits?\b" +
        @"|\bhit[\s_-]+your[\s_-]+limit\b" +
        @"|\b(?:plan|subscription|monthly|weekly|daily|hourly|session|5[-\s]?hour)[\s_-]+limits?\b" +
        @"|额度[^\n]{0,4}(?:不足|用尽|用完|已满|耗尽|不够|超限|超出|达上限)|配额" +
        @"|用量上限|次数上限|使用上限|已达上限|超出上限|免费额度" +
        @"|次数[^\n]{0,3}(?:用完|用尽|耗尽|达上限)");

    private static readonly Regex AuthRx = Rx(
        @"\binvalid[\s_-]*api[\s_-]*key\b" +
        @"|\b(?:incorrect|missing|expired|revoked|wrong|bad)[\s_-]*api[\s_-]*key\b" +
        @"|\bapi[\s_-]*key[\s_-]*(?:is[\s_-]*)?(?:invalid|expired|missing|required|not[\s_-]*valid|not[\s_-]*set|not[\s_-]*configured|revoked|disabled|incorrect)\b" +
        @"|\binvalid[\s_-]*x-api-key\b|\bx-api-key\b[^\n]{0,20}\b(?:invalid|incorrect|missing)\b" +
        @"|\bauthentication[\s_-]*(?:error|failed|failure|required|invalid|expired)\b" +
        @"|\bnot[\s_-]*authenticated\b|\bunauthenticated\b|\bunauthori[sz]ed\b" +
        @"|\bauth(?:orization)?[\s_-]*(?:failed|error|required|expired|invalid)\b" +
        @"|\blogin[\s_-]*required\b|\bnot[\s_-]*logged[\s_-]*in\b|\bplease[\s_-]*(?:log|sign)[\s_-]*in\b|\bre-?authenticate\b" +
        @"|\boauth[^\n]{0,24}(?:expired|invalid|failed|revoked)\b" +
        @"|\b(?:token|session|credentials?)[\s_-]*(?:is[\s_-]*|has[\s_-]*)?(?:expired|invalid|revoked|missing)\b" +
        @"|\binvalid[\s_-]*(?:token|credentials?|session)\b|\bexpired[\s_-]*(?:token|credentials?|session)\b" +
        @"|\bbad[\s_-]*credentials\b" +
        @"|\baccount[\s_-]*(?:is[\s_-]*)?(?:deactivated|disabled|suspended)\b" +
        @"|\bforbidden\b" +
        @"|认证(?:失败|过期|失效|无效)|身份验证失败|鉴权失败|授权失败" +
        @"|未登录|未登陆|请先?登录|登录(?:已)?过期|登录(?:状态)?[^\n]{0,4}失效|重新登录|需要登录" +
        @"|密钥无效|密钥错误|无效的?密钥|无效的?令牌|令牌(?:无效|过期|失效)|无效的?token|token(?:无效|过期|失效|已过期)" +
        @"|凭证(?:无效|失效|过期)|授权(?:已)?过期|账号(?:被)?(?:停用|禁用|封禁|冻结|注销)" +
        @"|缺少[^\n]{0,4}(?:api[\s_-]*key|密钥|令牌)|未配置[^\n]{0,4}(?:api[\s_-]*key|密钥|令牌)|请(?:先)?配置[^\n]{0,4}(?:api[\s_-]*key|密钥|令牌)" +
        @"|无权访问[^\n]{0,6}接口|未授权");

    private static readonly Regex ModelRx = Rx(
        @"\bmodel[\s_-]*(?:does[\s_-]*not[\s_-]*exist|not[\s_-]*found|not[\s_-]*available|not[\s_-]*supported|unavailable|unknown|invalid)\b" +
        @"|\bdeployment[\s_-]*(?:not[\s_-]*found|does[\s_-]*not[\s_-]*exist|not[\s_-]*available|not[\s_-]*supported)\b" +
        @"|\b(?:unknown|invalid|unsupported|unrecognized|no[\s_-]*such|nonexistent|missing|bad)[\s_-]+model\b" +
        @"|\bmodel\b[^\n]{0,80}\b(?:does[\s_-]*not[\s_-]*exist|doesn't[\s_-]*exist|not[\s_-]*found|not[\s_-]*supported|is[\s_-]*not[\s_-]*available|is[\s_-]*unavailable|no[\s_-]*longer[\s_-]*available|has[\s_-]*been[\s_-]*(?:deprecated|decommissioned|removed|retired)|was[\s_-]*(?:deprecated|decommissioned|removed|retired))\b" +
        @"|\b(?:model_not_found|model_not_available|model_not_supported|invalid_model|unsupported_model|unknown_model|model_does_not_exist|deployment_not_found)\b" +
        @"|未选择模型|未配置模型|没有可用模型|模型不存在|模型无效|不支持的模型|模型不可用|找不到模型|未找到模型|未知模型|请选择模型|模型名称[^\n]{0,4}(?:错误|无效)" +
        @"|(?:不支持|无效|未知|找不到|未找到|没有可用)[^\n]{0,4}模型" +
        @"|模型[^\n]{0,4}(?:不支持|不受支持|不存在|无效|不可用|未找到|找不到|下线|弃用|停用)");

    private static readonly Regex TimeoutRx = Rx(
        @"\btime\s*out\b|\btimed[\s_-]*out\b|timeout|etimedout|esockettimedout" +
        @"|deadline[\s_-]*exceeded|gateway[\s_-]*time[\s_-]*out" +
        @"|超时" +
        @"|超过\s*\d+(?:\.\d+)?\s*秒[^\n]{0,4}未完成" +
        @"|长时间(?:未响应|无响应)");

    private static readonly Regex NetworkRx = Rx(
        @"\beconnrefused\b|\beconnreset\b|\beconnaborted\b|\bepipe\b|\benotfound\b|\beai_again\b|\behostunreach\b|\benetunreach\b|\behostdown\b" +
        @"|\bconnection[\s_-]*(?:refused|reset|closed|aborted|failed|failure|error|dropped|broken|unreachable|lost)\b" +
        @"|\b(?:connect|network|socket|transport|proxy|tunnel)[\s_-]*(?:error|failed|failure|exception)\b" +
        @"|\bsocket[\s_-]*(?:hang[\s_-]*up|closed|error|disconnected)\b|\bhang[\s_-]*up\b" +
        @"|\bunable[\s_-]*to[\s_-]*connect\b|\bcould[\s_-]*not[\s_-]*connect\b|\bcan'?t[\s_-]*connect\b|\bfailed[\s_-]*to[\s_-]*connect\b" +
        @"|\berror[\s_-]*trying[\s_-]*to[\s_-]*connect\b" +
        @"|\bgetaddrinfo\b|\bdns[\s_-]*(?:error|lookup|failed|failure|resolution)\b|\bfailed[\s_-]*to[\s_-]*lookup[\s_-]*address\b" +
        @"|\bcould[\s_-]*not[\s_-]*resolve[\s_-]*(?:host|hostname|domain)\b|\bno[\s_-]*such[\s_-]*host\b|\bname[\s_-]*or[\s_-]*service[\s_-]*not[\s_-]*known\b|\btemporary[\s_-]*failure[\s_-]*in[\s_-]*name[\s_-]*resolution\b" +
        @"|\bnetwork[\s_-]*(?:error|is[\s_-]*unreachable|unreachable|request[\s_-]*failed|connection|down|unavailable|dropped)\b" +
        @"|\bfetch[\s_-]*failed\b|\bfailed[\s_-]*to[\s_-]*fetch\b|\bnet::err_[a-z_]+\b|\berr_(?:connection|network|internet|name|proxy)[a-z_]*\b" +
        @"|\binternet[\s_-]*(?:disconnected|unavailable|unreachable)\b|\bno[\s_-]*internet\b|\boffline\b" +
        @"|\b(?:ssl|tls)[^\n]{0,20}\b(?:error|failed|handshake|verify|verification|certificate|expired)\b" +
        @"|\b(?:handshake|ssl|tls)[\s_-]*(?:error|failed|failure|exception)\b" +
        @"|\bcertificate[\s_-]*(?:verify|verification|error|expired|invalid|failed)\b|\bself[\s_-]*signed[\s_-]*certificate\b|\bunable[\s_-]*to[\s_-]*verify[\s_-]*the[\s_-]*first[\s_-]*certificate\b" +
        @"|\bproxy[\s_-]*(?:error|connection[\s_-]*failed|authentication[\s_-]*required)\b" +
        @"|\bstream[\s_-]*(?:error|closed|disconnected|interrupted|reset|aborted)\b|\bunexpected[\s_-]*eof\b|\bpremature[\s_-]*close\b|\bpeer[\s_-]*closed[\s_-]*connection\b|\bremote[\s_-]*end[\s_-]*closed\b|\bbroken[\s_-]*pipe\b" +
        @"|\b(?:response[\s_-]*(?:transfer|stream|body)|connection)[\s_-]*interrupted\b" +
        @"|网络(?:错误|异常|不可用|连接失败|不通|断开|抖动|故障)|断网|无网络|无法连接|连接(?:失败|被拒绝|被重置|重置|中断|关闭|断开)|无法解析主机|域名解析失败|服务器不可达|无法访问网络|响应传输中断|传输中断");

    private static readonly Regex FailuresRx = Rx(
        @"\bexit(?:ed)?[\s_-]+(?:with[\s_-]+)?(?:code|status)\b" +
        @"|\bnon[\s_-]*zero[\s_-]*exit\b|\bexit[\s_-]*code\b" +
        @"|\bprocess[\s_-]*(?:exited|terminated|crashed|killed|died|aborted)\b" +
        @"|\b(?:failed|unable)[\s_-]*to[\s_-]*(?:start|spawn|launch|execute)\b" +
        @"|\bspawn[\s_-]*[^\n]{0,30}\b(?:enoent|eacces|failed|error)\b" +
        @"|\bexecution[\s_-]*failed\b|\brun[\s_-]*failed\b|\bturn[._]failed\b|\berror[._]during[._]execution\b" +
        @"|\b(?:agent|cli)[\s_-]*(?:failed|exited|terminated|crashed)\b" +
        @"|退出码|退出状态|非零退出|进程[^\n]{0,10}(?:已退出|退出|终止|崩溃|被杀|异常结束)" +
        @"|无法启动[^\n]{0,20}(?:进程|命令|cli)" +
        @"|启动失败|执行失败|执行出错|运行失败|结束状态[:：]\s*(?:error|failed|failure)");

    private static Regex Rx(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
