using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Generic Agent Client Protocol (ACP) JSON-RPC 2.0 over stdio driver.
/// Drives local ACP-compatible agents such as Kimi Code, CodeBuddy, and DeepSeek Harness.
/// </summary>
public sealed class AcpAgentDriver : IAgentDriver, IDisposable
{
    public AgentDriverType DriverType => AgentDriverType.Acp;

    private readonly ConcurrentDictionary<string, AcpSession> _sessions = new();
    // Striped locks bound memory after sessions close and are never removed while held or awaited.
    private readonly SemaphoreSlim[] _sessionLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ApprovalService? _approvals;
    private readonly string? _dataDirectory;
    private readonly TimeSpan? _initTimeoutOverride;
    private volatile bool _disposed;

    public AcpAgentDriver(ApprovalService? approvals = null, string? dataDirectory = null, TimeSpan? initTimeoutOverride = null)
    {
        _approvals = approvals;
        _dataDirectory = dataDirectory;
        _initTimeoutOverride = initTimeoutOverride;
    }

    internal static async Task<(string DefaultModel, List<AgentModelOption> Models)> ProbeHarnessModelsAsync(
        AgentConfig agent, string? dataDirectory, CancellationToken ct)
    {
        DirectoryInfo? scratch = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            scratch = Directory.CreateTempSubdirectory("chorus-dsh-models-");
            var patch = Path.Combine(scratch.FullName, "catalog.json");
            // Load the same ACP configuration and credentials as a turn, with temporary session storage.
            object[] layers =
            [
                new { id = "session-persistence-jsonl", config = new { root = Path.Combine(scratch.FullName, "sessions") } },
                new { id = "session-projection-cache", disabled = true },
                new { id = "session-telemetry-otel", disabled = true }
            ];
            await File.WriteAllTextAsync(patch, JsonSerializer.Serialize(layers), timeout.Token);
            using var session = new AcpSession(new AgentRunRequest(
                "", agent, "", scratch.FullName, null, timeout.Token, PermissionPolicy: PermissionPolicies.Safe),
                approvals: null, dataDirectory, catalogPatch: patch);
            await session.InitializeAsync(previousSessionId: null, timeout.Token);
            ct.ThrowIfCancellationRequested();
            if (session.StartupError is null)
            {
                var catalog = DeepSeekHarness.ReadModels(session.ModelOption, session.SupportedReasoningValues);
                await session.CloseProbeAsync(timeout.Token);
                if (catalog.Models.Count > 0)
                {
                    agent.ModelDiscoveryStatus = session.UsedDesktopProfileOverlay
                        ? $"ACP 返回 {catalog.Models.Count} 个模型（已合并 Desktop 供应商）"
                        : $"ACP 返回 {catalog.Models.Count} 个模型";
                    return catalog;
                }
                agent.ModelDiscoveryStatus = "ACP 已连接，但未返回可选模型目录；当前显示内置预设";
            }
            else
            {
                agent.ModelDiscoveryStatus = $"ACP 启动失败：{CredentialRedactor.Redact(session.StartupError, agent)}";
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                System.ComponentModel.Win32Exception or OperationCanceledException or JsonException)
        {
            agent.ModelDiscoveryStatus = $"ACP 模型探测失败：{CredentialRedactor.Redact(ex.Message, agent)}；当前显示内置预设";
        }
        finally
        {
            try { scratch?.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (string.IsNullOrWhiteSpace(agent.ModelDiscoveryStatus))
            agent.ModelDiscoveryStatus = "ACP 模型探测未返回目录；当前显示内置预设";
        return (string.Empty, DeepSeekHarness.SuggestedModels());
    }

    public async IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var key = BuildSessionKey(request.ConversationId, request.Agent.Id, request.MemberId);
        AcpSession session;
        while (true)
        {
            session = await GetOrCreateSessionAsync(key, request);
            if (session.StartupError is not null)
            {
                yield return new AgentStreamEvent(AgentEventKind.Error, Text: session.StartupError);
                yield break;
            }
            await session.TurnLock.WaitAsync(request.CancellationToken);
            if (session.IsAlive) break;
            session.TurnLock.Release();
        }

        var turnEvents = Channel.CreateUnbounded<AgentStreamEvent>();
        session.ActiveTurnChannel = turnEvents;
        session.ActivePermissionPolicy = PermissionPolicies.Normalize(request.PermissionPolicy);
        session.ActiveTurnCt = request.CancellationToken;
        try
        {
            yield return new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: session.ProviderSessionId);

            var text = session.HasPrompted ? request.Prompt : request.FreshSessionPrompt ?? request.Prompt;
            await session.ApplyReasoningEffortAsync(request.ReasoningEffort, request.CancellationToken);
            _ = CompletePromptAsync(session, text, turnEvents.Writer, request.CancellationToken);

            await foreach (var evt in turnEvents.Reader.ReadAllAsync(CancellationToken.None))
            {
                yield return evt;
            }
        }
        finally
        {
            session.ClearTurn();
            session.TurnLock.Release();
        }
    }

    private static async Task CompletePromptAsync(
        AcpSession session, string text, ChannelWriter<AgentStreamEvent> writer, CancellationToken ct)
    {
        Task<JsonElement>? prompt = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            session.HasPrompted = true;
            // Keep DSH's RPC pending until it acknowledges cancellation before reusing the session.
            prompt = session.SendPromptAsync(text, session.IsDeepSeekHarness ? CancellationToken.None : ct);
            var result = await prompt.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            var cancelled = result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("stopReason", out var reason) &&
                reason.ValueKind == JsonValueKind.String && reason.GetString() == "cancelled";
            writer.TryWrite(cancelled
                ? new AgentStreamEvent(AgentEventKind.Error, Text: "已取消执行。")
                : new AgentStreamEvent(AgentEventKind.TurnCompleted));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (prompt is not null)
                await session.CancelPromptAsync(prompt);
            writer.TryWrite(new AgentStreamEvent(AgentEventKind.Error, Text: "已取消执行。"));
        }
        catch (Exception ex)
        {
            writer.TryWrite(new AgentStreamEvent(AgentEventKind.Error, Text: ex.Message));
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private static string BuildSessionKey(string conversationId, string agentId, string? memberId) =>
        string.IsNullOrWhiteSpace(memberId)
            ? $"{conversationId}:{agentId}"
            : $"{conversationId}:{memberId}:{agentId}";

    private void RemoveSessions(Func<string, bool> predicate)
    {
        foreach (var entry in _sessions)
            if (predicate(entry.Key) && _sessions.TryRemove(entry)) entry.Value.Dispose();
    }

    private void RemoveSession(string key)
    {
        if (_sessions.TryRemove(key, out var session)) session.Dispose();
    }

    public void ResetClient(string agentId)
    {
        var suffix = $":{agentId}";
        RemoveSessions(key => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    public void CloseSession(string conversationId, string agentId) =>
        RemoveSession(BuildSessionKey(conversationId, agentId, null));

    public void CloseMemberSession(string conversationId, string memberId, string agentId)
    {
        CloseSession(conversationId, agentId);
        if (!string.IsNullOrWhiteSpace(memberId)) RemoveSession(BuildSessionKey(conversationId, agentId, memberId));
    }

    public void CloseConversationSessions(string conversationId)
    {
        var prefix = $"{conversationId}:";
        RemoveSessions(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        _disposed = true;
        RemoveSessions(_ => true);
    }

    private SemaphoreSlim SessionLock(string key) => _sessionLocks[(uint)key.GetHashCode() % _sessionLocks.Length];

    private async Task<AcpSession> GetOrCreateSessionAsync(string key, AgentRunRequest request)
    {
        var sessionLock = SessionLock(key);
        await sessionLock.WaitAsync(request.CancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var desiredModel = request.Agent.BorrowedProvider is { } bp && DeepSeekHarness.IsAgent(request.Agent.Id)
                ? JsonSerializer.Serialize(new[] { "chorus-provider", bp.ModelId })
                : (request.Agent.DefaultModel ?? string.Empty).Trim();
            var desiredProviderKey = BuildProviderKey(request.Agent.BorrowedProvider);
            var policy = PermissionPolicies.Normalize(request.PermissionPolicy);
            if (_sessions.TryGetValue(key, out var existing))
            {
                if (existing.IsAlive &&
                    string.Equals(existing.WorkingDirectory, request.WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existing.Model, desiredModel, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existing.ProviderKey, desiredProviderKey, StringComparison.Ordinal) &&
                    (!existing.IsDeepSeekHarness || existing.StartupPermissionPolicy == policy))
                    return existing;

                RemoveSession(key);
            }

            var session = new AcpSession(request, _approvals, _dataDirectory, initTimeoutOverride: _initTimeoutOverride);
            // Expose an initializing session to Close/Dispose. Other turns still wait on sessionLock.
            _sessions[key] = session;
            if (_disposed)
            {
                RemoveSession(key);
                throw new ObjectDisposedException(nameof(AcpAgentDriver));
            }
            await session.InitializeAsync(request.ProviderSessionId, request.CancellationToken);
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (session.StartupError != null) RemoveSession(key);
            return session;
        }
        finally
        {
            sessionLock.Release();
        }
    }

    public static List<AgentStreamEvent> ParseSessionUpdate(JsonElement paramsElement)
    {
        var list = new List<AgentStreamEvent>();
        if (paramsElement.ValueKind != JsonValueKind.Object) return list;
        if (!paramsElement.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object)
            return list;

        var kind = update.TryGetProperty("sessionUpdate", out var su) ? su.GetString() : null;
        switch (kind)
        {
            case "agent_message_chunk":
            {
                var text = ExtractContentText(update);
                if (!string.IsNullOrEmpty(text))
                    list.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: text));
                break;
            }
            case "agent_thought_chunk":
            {
                var text = ExtractContentText(update);
                if (!string.IsNullOrEmpty(text))
                    list.Add(new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: text));
                break;
            }
            case "tool_call":
            {
                var id = update.TryGetProperty("toolCallId", out var idp) ? idp.GetString() ?? "" : "";
                var title = update.TryGetProperty("title", out var tp) ? tp.GetString() ?? "tool" : "tool";
                var input = update.TryGetProperty("rawInput", out var ip) ? ip.GetRawText() : "{}";
                list.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: id, ToolName: title, ToolInput: input));
                break;
            }
            case "tool_call_update":
            {
                var id = update.TryGetProperty("toolCallId", out var idp) ? idp.GetString() ?? "" : "";
                var status = update.TryGetProperty("status", out var sp) ? sp.GetString() : "";
                var rawTitle = update.TryGetProperty("title", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : null;
                var title = string.IsNullOrWhiteSpace(rawTitle) ? null : rawTitle;
                var rawInput = update.TryGetProperty("rawInput", out var ip) ? ip.GetRawText() : null;
                if (status is "completed" or "failed")
                {
                    var hasRawOutput = update.TryGetProperty("rawOutput", out var op);
                    var output = hasRawOutput ? op.GetRawText() : ExtractContentText(update) ?? "";
                    var exitCode = Orchestration.MessageTrace.TryReadExitCode(update)
                        ?? (hasRawOutput ? Orchestration.MessageTrace.TryReadExitCode(op) : null)
                        ?? Orchestration.MessageTrace.TryParseExitCode(output, status == "failed");
                    var failed = status == "failed" || (exitCode is int code && code != 0);
                    list.Add(new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: id, ToolName: title, ToolInput: rawInput, ToolOutput: output, IsError: failed, ExitCode: exitCode));
                }
                else if (title is not null || (!string.IsNullOrWhiteSpace(rawInput) && rawInput != "{}"))
                {
                    list.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: id, ToolName: title, ToolInput: rawInput));
                }
                break;
            }
        }
        return list;
    }

    private static string? ExtractContentText(JsonElement obj)
    {
        if (obj.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("text", out var tp))
                return tp.GetString();
            if (content.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var item in content.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        if (item.TryGetProperty("text", out var itp))
                            parts.Add(itp.GetString() ?? "");
                        else if (item.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.Object && inner.TryGetProperty("text", out var itp2))
                            parts.Add(itp2.GetString() ?? "");
                    }
                }
                return string.Join("", parts);
            }
        }
        return null;
    }

    private static string BuildProviderKey(BorrowedModelProvider? bp) =>
        bp is null ? string.Empty : $"{bp.ProviderId}|{bp.Protocol}|{bp.BaseUrl}|{bp.ModelId}";

    private sealed class AcpSession : IDisposable
    {
        private readonly string _conversationId;
        private readonly AgentConfig _agent;
        private readonly ApprovalService? _approvals;
        private readonly bool _isTranslation;
        private readonly bool _catalogProbe;
        private readonly string? _desktopOverlayPatchPath;
        private readonly Process? _proc;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly ConcurrentDictionary<string, AgentStreamEvent> _approvalTools = new();
        private readonly ConcurrentQueue<string> _recentStderr = new();
        private readonly TimeSpan _initTimeout;
        private long _nextId;
        private int _disposeStarted;
        private bool IsDisposed => Volatile.Read(ref _disposeStarted) != 0;
        private volatile bool _stdoutClosed;

        public string WorkingDirectory { get; }
        public string Model { get; }
        public string ProviderKey { get; }
        public JsonElement ModelOption { get; private set; }
        public string SessionId { get; private set; } = string.Empty;
        private string? _reasoningConfigId;
        private string? _currentReasoningValue;
        private List<string> _supportedReasoningValues = [];
        public IReadOnlyList<string> SupportedReasoningValues => _supportedReasoningValues;
        public bool UsedDesktopProfileOverlay => _desktopOverlayPatchPath is not null;
        public string? StartupError { get; private set; }
        public bool HasPrompted { get; set; }
        public SemaphoreSlim TurnLock { get; } = new(1, 1);
        public Channel<AgentStreamEvent>? ActiveTurnChannel { get; set; }
        public string ActivePermissionPolicy { get; set; } = PermissionPolicies.Auto;
        public CancellationToken ActiveTurnCt { get; set; } = CancellationToken.None;
        public bool IsAlive => !IsDisposed && !_stdoutClosed && _proc is { HasExited: false };
        public bool IsDeepSeekHarness => DeepSeekHarness.IsAgent(_agent.Id);
        public string StartupPermissionPolicy { get; }
        // Harness persists its permission preset in the session. Only resume under the original policy.
        private string HarnessSessionPrefix => $"dsh:{StartupPermissionPolicy}:";
        public string ProviderSessionId => IsDeepSeekHarness ? HarnessSessionPrefix + SessionId : SessionId;

        public AcpSession(
            AgentRunRequest request,
            ApprovalService? approvals,
            string? dataDirectory,
            string? catalogPatch = null,
            TimeSpan? initTimeoutOverride = null)
        {
            _conversationId = request.ConversationId;
            var agent = _agent = request.Agent;
            _approvals = approvals;
            _catalogProbe = catalogPatch is not null;
            _initTimeout = initTimeoutOverride ?? (_catalogProbe
                ? TimeSpan.FromSeconds(30)
                : (DeepSeekHarness.IsAgent(agent.Id) ? TimeSpan.FromSeconds(75) : TimeSpan.FromSeconds(25)));
            WorkingDirectory = request.WorkingDirectory;
            ProviderKey = BuildProviderKey(agent.BorrowedProvider);
            Model = IsDeepSeekHarness && agent.BorrowedProvider is { } bp
                ? JsonSerializer.Serialize(new[] { "chorus-provider", bp.ModelId })
                : (agent.DefaultModel ?? string.Empty).Trim();
            StartupPermissionPolicy = PermissionPolicies.Normalize(request.PermissionPolicy);
            _isTranslation = request.IsTranslation;

            var env = CliProcessHelper.BuildAgentEnvironment(agent);
            if (IsDeepSeekHarness)
            {
                // In workspace-write mode, Harness can write through its own tools without ACP approval.
                if (StartupPermissionPolicy == PermissionPolicies.Safe)
                    env["DSH_PERMISSION_MODE"] = "read-only";
                else
                    env.TryAdd("DSH_PERMISSION_MODE", "workspace-write");
                if (dataDirectory is not null && agent.BorrowedProvider is null)
                    DeepSeekHarness.ConfigureEnvironment(env, dataDirectory);
                if (_catalogProbe)
                    env["DSH_TELEMETRY_MODE"] = "DISABLED";
            }
            _desktopOverlayPatchPath = IsDeepSeekHarness
                ? (agent.BorrowedProvider is { } borrowed
                    ? DeepSeekHarness.TryCreateBorrowedProviderOverlayPatch(borrowed)
                    : DeepSeekHarness.TryCreateDesktopLlmOverlayPatch(agent, env))
                : null;
            List<string> args = [.. agent.CommandArgs];
            if (_desktopOverlayPatchPath is not null)
            {
                args.Add("--patch");
                args.Add(_desktopOverlayPatchPath);
            }
            if (catalogPatch is not null)
            {
                args.Add("--patch");
                args.Add(catalogPatch);
            }
            var exe = CliProcessHelper.ResolveWindowsLaunch(agent.CommandPath, args);
            var psi = CliProcessHelper.CreateStartInfo(exe, [], WorkingDirectory, redirectStdin: true, extraEnv: env);
            _proc = Process.Start(psi);
            if (_proc is null)
            {
                StartupError = $"无法启动 ACP 进程: {agent.CommandPath}";
                return;
            }

            _ = Task.Run(ReadStdoutLoopAsync);
            _ = Task.Run(ReadStderrLoopAsync);
        }

        public async Task InitializeAsync(string? previousSessionId, CancellationToken ct)
        {
            if (_proc is null || StartupError is not null)
            {
                Dispose();
                return;
            }
            var stage = "initialize";
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(_initTimeout);

                var initialize = await SendRequestAsync("initialize", new
                {
                    protocolVersion = 1,
                    clientCapabilities = new
                    {
                        fs = new { readTextFile = !_catalogProbe, writeTextFile = !_catalogProbe }
                    },
                    clientInfo = new { name = "AgentCollaboration", version = "1.0.0" }
                }, timeoutCts.Token);

                var cwd = WorkspacePath.Require(WorkingDirectory);
                var mcpServers = Array.Empty<object>();
                var session = default(JsonElement);
                if (IsDeepSeekHarness && previousSessionId is not null &&
                    previousSessionId.StartsWith(HarnessSessionPrefix, StringComparison.Ordinal) &&
                    previousSessionId.Length > HarnessSessionPrefix.Length &&
                    initialize.ValueKind == JsonValueKind.Object &&
                    initialize.TryGetProperty("agentCapabilities", out var capabilities) &&
                    capabilities.ValueKind == JsonValueKind.Object &&
                    capabilities.TryGetProperty("sessionCapabilities", out var sessions) &&
                    sessions.ValueKind == JsonValueKind.Object &&
                    sessions.TryGetProperty("resume", out var resume) && resume.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        stage = "session/resume";
                        var resumeId = previousSessionId[HarnessSessionPrefix.Length..];
                        session = await SendRequestAsync("session/resume",
                            new { sessionId = resumeId, cwd, mcpServers }, timeoutCts.Token);
                        SessionId = resumeId;
                        HasPrompted = true;
                    }
                    catch (InvalidOperationException ex) when (IsAlive &&
                        ex.Message.Contains("session is not resumable", StringComparison.OrdinalIgnoreCase))
                    {
                        // The saved Harness session may have been removed. Use the conversation's
                        // fresh prompt to restore its history in a new provider session.
                    }
                }
                if (string.IsNullOrEmpty(SessionId))
                {
                    stage = "session/new";
                    session = await SendRequestAsync("session/new", new { cwd, mcpServers }, timeoutCts.Token);
                    if (session.TryGetProperty("sessionId", out var sid) && sid.ValueKind == JsonValueKind.String)
                        SessionId = sid.GetString() ?? string.Empty;
                }
                if (string.IsNullOrEmpty(SessionId)) throw new InvalidOperationException("驱动未返回会话标识。");
                ModelOption = DeepSeekHarness.FindModelOption(session);
                ReadReasoningOptions(session);
                if (_catalogProbe) return;
                if (!string.IsNullOrWhiteSpace(Model))
                {
                    if (ModelOption is { ValueKind: JsonValueKind.Object } option)
                    {
                        var value = IsDeepSeekHarness ? DeepSeekHarness.GetModelConfigValue(Model, option) : Model;
                        if (!option.TryGetProperty("currentValue", out var current) || current.GetString() != value)
                        {
                            stage = "session/set_config_option";
                            var updated = await SendRequestAsync("session/set_config_option",
                                new { sessionId = SessionId, configId = option.GetProperty("id").GetString(), value }, timeoutCts.Token);
                            ReadReasoningOptions(updated);
                        }
                    }
                    else if (session.TryGetProperty("models", out var models) ||
                             string.IsNullOrEmpty(CliCatalog.Find(_agent.Id)?.ModelEnvVar))
                    {
                        if (models.ValueKind != JsonValueKind.Object || !models.TryGetProperty("currentModelId", out var current) || current.GetString() != Model)
                        {
                            stage = "session/set_model";
                            await SendRequestAsync("session/set_model", new { sessionId = SessionId, modelId = Model }, timeoutCts.Token);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                StartupError = "已取消执行。";
            }
            catch (OperationCanceledException)
            {
                var secs = Math.Max(1, (int)Math.Round(_initTimeout.TotalSeconds));
                StartupError = IsDeepSeekHarness
                    ? $"ACP 初始化超时 ({_agent.Name}，阶段: {stage}，超过 {secs}s)。可能是本机 ~/.dsh/profiles/desktop/cordis.patch.yml 中某个外部/代理供应商响应过慢或不可达，建议检查或清理失效供应商后重试。{FormatStderrTail()}"
                    : $"ACP 初始化超时 ({_agent.Name}，阶段: {stage}，超过 {secs}s)。{FormatStderrTail()}";
            }
            catch (Exception ex)
            {
                StartupError = $"ACP 初始化失败 ({_agent.Name}，阶段: {stage}): {ex.Message}{FormatStderrTail()}";
            }
            if (StartupError is not null)
                Dispose();
        }

        public async Task CloseProbeAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try { await SendRequestAsync("session/close", new { sessionId = SessionId }, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { }
        }

        private void ReadReasoningOptions(JsonElement response)
        {
            if (response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("configOptions", out var options) || options.ValueKind != JsonValueKind.Array)
                return;

            _reasoningConfigId = null;
            _currentReasoningValue = null;
            _supportedReasoningValues = [];
            foreach (var option in options.EnumerateArray())
            {
                if (option.ValueKind != JsonValueKind.Object) continue;
                var category = option.TryGetProperty("category", out var cat) ? cat.GetString() ?? "" : "";
                var id = option.TryGetProperty("id", out var idValue) ? idValue.GetString() ?? "" : "";
                if (id.Length == 0 || string.Equals(category, "model", StringComparison.OrdinalIgnoreCase)) continue;
                if (!category.Contains("reason", StringComparison.OrdinalIgnoreCase) &&
                    !category.Contains("effort", StringComparison.OrdinalIgnoreCase) &&
                    !category.Contains("think", StringComparison.OrdinalIgnoreCase) &&
                    !category.Equals("thought_level", StringComparison.OrdinalIgnoreCase) &&
                    !id.Contains("reason", StringComparison.OrdinalIgnoreCase) &&
                    !id.Contains("effort", StringComparison.OrdinalIgnoreCase) &&
                    !id.Contains("thought", StringComparison.OrdinalIgnoreCase))
                    continue;

                _reasoningConfigId = id;
                _currentReasoningValue = option.TryGetProperty("currentValue", out var current) ? current.GetString() : null;
                if (option.TryGetProperty("options", out var choices) && choices.ValueKind == JsonValueKind.Array)
                {
                    foreach (var choice in choices.EnumerateArray())
                    {
                        var value = choice.ValueKind == JsonValueKind.String ? choice.GetString()
                            : choice.ValueKind == JsonValueKind.Object && choice.TryGetProperty("value", out var v) ? v.GetString()
                            : choice.ValueKind == JsonValueKind.Object && choice.TryGetProperty("id", out var i) ? i.GetString()
                            : null;
                        if (!string.IsNullOrWhiteSpace(value)) _supportedReasoningValues.Add(value.Trim());
                    }
                }
                break;
            }
        }

        public async Task ApplyReasoningEffortAsync(string? requestedEffort, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_reasoningConfigId) || _supportedReasoningValues.Count == 0)
                return;
            var (resolved, _, unsupported) = ReasoningEfforts.ResolveForSupported(requestedEffort, _supportedReasoningValues);
            if (unsupported || string.IsNullOrWhiteSpace(resolved)) return;

            var matched = _supportedReasoningValues.FirstOrDefault(v =>
                string.Equals(ReasoningEfforts.Normalize(v), resolved, StringComparison.OrdinalIgnoreCase)) ?? resolved;
            if (string.Equals(_currentReasoningValue, matched, StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                await SendRequestAsync("session/set_config_option",
                    new { sessionId = SessionId, configId = _reasoningConfigId, value = matched }, ct);
                _currentReasoningValue = matched;
            }
            catch { /* keep session resilient if ACP driver rejects option */ }
        }

        public void ClearTurn()
        {
            ActiveTurnChannel = null;
            ActiveTurnCt = CancellationToken.None;
            _approvalTools.Clear();
        }

        public Task<JsonElement> SendPromptAsync(string text, CancellationToken ct) =>
            SendRequestAsync("session/prompt", new
            {
                sessionId = SessionId,
                prompt = new[] { new { type = "text", text } }
            }, ct);

        public async Task CancelPromptAsync(Task prompt)
        {
            if (!IsDeepSeekHarness)
            {
                _ = SendCancelNotificationAsync();
                return;
            }

            try
            {
                await Task.WhenAll(SendCancelNotificationAsync(), prompt).WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch
            {
                // A stuck turn must not keep streaming into the next turn.
                Dispose();
            }
        }

        private async Task SendCancelNotificationAsync()
        {
            if (string.IsNullOrEmpty(SessionId)) return;
            try
            {
                await WriteJsonLineAsync(new
                {
                    jsonrpc = "2.0",
                    method = "session/cancel",
                    @params = new { sessionId = SessionId }
                });
            }
            catch { /* ignore */ }
        }

        private async Task<JsonElement> SendRequestAsync(string method, object @params, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            using var reg = ct.Register(() =>
            {
                if (_pending.TryRemove(id, out var pending))
                    pending.TrySetCanceled(ct);
            });

            try
            {
                if (!IsAlive) throw new InvalidOperationException("ACP 进程已退出。");
                await WriteJsonLineAsync(new { jsonrpc = "2.0", id, method, @params });
                return await tcs.Task;
            }
            finally { _pending.TryRemove(id, out _); }
        }

        private async Task WriteJsonLineAsync(object payload)
        {
            if (_proc is null || IsDisposed) throw new InvalidOperationException("ACP process closed");
            var json = JsonSerializer.Serialize(payload);
            await _writeLock.WaitAsync();
            try
            {
                await _proc.StandardInput.WriteLineAsync(json);
                await _proc.StandardInput.FlushAsync();
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReadStdoutLoopAsync()
        {
            if (_proc is null) return;
            try
            {
                while (!IsDisposed)
                {
                    var line = await _proc.StandardOutput.ReadLineAsync();
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    JsonDocument? doc = null;
                    try { doc = JsonDocument.Parse(line); }
                    catch { continue; }

                    using (doc)
                    {
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) continue;

                        var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Null;
                        var hasMethod = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String;

                        if (hasId && !hasMethod)
                        {
                            if (idProp.TryGetInt64(out var reqId) && _pending.TryRemove(reqId, out var tcs))
                            {
                                if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null)
                                {
                                    var msg = errProp.TryGetProperty("message", out var mp) ? mp.GetString() : errProp.GetRawText();
                                    tcs.TrySetException(new InvalidOperationException(msg ?? "ACP error"));
                                }
                                else if (root.TryGetProperty("result", out var resProp))
                                {
                                    tcs.TrySetResult(resProp.Clone());
                                }
                                else
                                {
                                    tcs.TrySetResult(default);
                                }
                            }
                        }
                        else if (hasMethod)
                        {
                            var method = methodProp.GetString() ?? "";
                            root.TryGetProperty("params", out var paramsEl);
                            if (hasId)
                            {
                                var idClone = idProp.Clone();
                                var paramsClone = paramsEl.Clone();
                                _ = Task.Run(() => HandleServerRequestAsync(idClone, method, paramsClone));
                            }
                            else if (method == "session/update")
                            {
                                var ch = ActiveTurnChannel;
                                if (ch is not null && !ActiveTurnCt.IsCancellationRequested)
                                {
                                    foreach (var evt in ParseSessionUpdate(paramsEl))
                                    {
                                        if (IsDeepSeekHarness && StartupPermissionPolicy == PermissionPolicies.Safe &&
                                            !string.IsNullOrEmpty(evt.ToolCallId))
                                        {
                                            if (evt.Kind == AgentEventKind.ToolCall) _approvalTools[evt.ToolCallId] = evt;
                                            if (evt.Kind == AgentEventKind.ToolResult) _approvalTools.TryRemove(evt.ToolCallId, out _);
                                        }
                                        ch.Writer.TryWrite(evt);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { /* EOF */ }
            finally
            {
                _stdoutClosed = true;
                foreach (var kv in _pending)
                {
                    if (_pending.TryRemove(kv.Key, out var tcs))
                        tcs.TrySetException(new InvalidOperationException("ACP 进程已退出。"));
                }
            }
        }

        private async Task HandleServerRequestAsync(JsonElement idEl, string method, JsonElement paramsEl)
        {
            object? result = null;
            object? error = null;

            try
            {
                if (_isTranslation)
                {
                    error = new { code = -32001, message = "翻译请求禁止调用工具。" };
                }
                else if (method == "session/request_permission")
                {
                    string? chosenOptionId = null;
                    string? rejectOptionId = null;
                    if (paramsEl.ValueKind == JsonValueKind.Object &&
                        paramsEl.TryGetProperty("options", out var opts) &&
                        opts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var opt in opts.EnumerateArray())
                        {
                            var kind = opt.TryGetProperty("kind", out var kp) ? kp.GetString() : "";
                            var oid = opt.TryGetProperty("optionId", out var op) ? op.GetString() : null;
                            if (kind == "allow_once" || (kind == "allow_always" && ActivePermissionPolicy == PermissionPolicies.Auto && chosenOptionId is null))
                                chosenOptionId = oid;
                            if (kind == "reject_once") rejectOptionId = oid;
                        }
                    }

                    var approved = true;
                    if (ActivePermissionPolicy == PermissionPolicies.Safe)
                    {
                        approved = false;
                        var turnToken = ActiveTurnCt;
                        if (_approvals is not null && ActiveTurnChannel is not null && !turnToken.IsCancellationRequested)
                        {
                            var title = "请求执行工具操作";
                            var detail = paramsEl.GetRawText();
                            if (paramsEl.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object)
                            {
                                if (tc.TryGetProperty("title", out var tp) && tp.ValueKind == JsonValueKind.String)
                                    title = tp.GetString() ?? title;
                                if (tc.TryGetProperty("toolCallId", out var ip) && ip.ValueKind == JsonValueKind.String &&
                                    _approvalTools.TryGetValue(ip.GetString() ?? "", out var tool))
                                {
                                    title = tool.ToolName ?? title;
                                    detail = tool.ToolInput ?? detail;
                                }
                            }
                            var redaction = CredentialRedactor.For(_agent);
                            approved = await _approvals.RequestApprovalAsync(
                                _conversationId, _agent.Id, _agent.Name,
                                redaction.Redact(title) ?? title, redaction.Redact(detail) ?? detail, turnToken);
                        }
                    }

                    if (approved && chosenOptionId is not null)
                    {
                        result = new { outcome = new { outcome = "selected", optionId = chosenOptionId } };
                    }
                    else if (!string.IsNullOrEmpty(rejectOptionId))
                    {
                        result = new { outcome = new { outcome = "selected", optionId = rejectOptionId } };
                    }
                    else
                    {
                        result = new { outcome = new { outcome = "cancelled" } };
                    }
                }
                else if (method == "fs/read_text_file" && paramsEl.TryGetProperty("path", out var rPath))
                {
                    var full = ResolveSafePath(rPath.GetString() ?? "");
                    var text = File.Exists(full) ? await File.ReadAllTextAsync(full) : "";
                    result = new { content = text };
                }
                else if (method == "fs/write_text_file" && paramsEl.TryGetProperty("path", out var wPath))
                {
                    var relOrFull = wPath.GetString() ?? "";
                    var full = ResolveSafePath(relOrFull);
                    if (ActivePermissionPolicy == PermissionPolicies.Safe && _approvals is not null)
                    {
                        var ok = await _approvals.RequestApprovalAsync(
                            _conversationId, _agent.Id, _agent.Name, $"写入文件: {relOrFull}", full, ActiveTurnCt);
                        if (!ok)
                        {
                            error = new { code = -32001, message = "用户拒绝写入文件。" };
                        }
                    }
                    if (error is null)
                    {
                        var content = paramsEl.TryGetProperty("content", out var cp) ? cp.GetString() ?? "" : "";
                        var parent = Path.GetDirectoryName(full);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        await File.WriteAllTextAsync(full, content);
                        result = new { };
                    }
                }
                else
                {
                    error = new { code = -32601, message = $"Method not found: {method}" };
                }
            }
            catch (Exception ex)
            {
                error = new { code = -32000, message = ex.Message };
            }

            object idVal = idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : idEl.GetString() ?? "";
            if (error is not null)
                await WriteJsonLineAsync(new { jsonrpc = "2.0", id = idVal, error });
            else
                await WriteJsonLineAsync(new { jsonrpc = "2.0", id = idVal, result });
        }

        private string ResolveSafePath(string rawPath)
        {
            var relative = Path.IsPathFullyQualified(rawPath) ? Path.GetRelativePath(WorkingDirectory, rawPath) : rawPath;
            return WorkspacePath.ResolveChild(WorkingDirectory, relative) ?? throw new InvalidOperationException("文件超出当前项目目录。");
        }

        private string FormatStderrTail()
        {
            var lines = _recentStderr.ToArray();
            if (lines.Length == 0) return string.Empty;
            var joined = string.Join(" | ", lines);
            var redacted = CredentialRedactor.Redact(joined, _agent);
            return string.IsNullOrWhiteSpace(redacted) ? string.Empty : $"\n[stderr] {redacted}";
        }

        private async Task ReadStderrLoopAsync()
        {
            if (_proc is null) return;
            try
            {
                while (!IsDisposed)
                {
                    var line = await _proc.StandardError.ReadLineAsync();
                    if (line is null) break;
                    var trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    _recentStderr.Enqueue(trimmed);
                    while (_recentStderr.Count > 8) _recentStderr.TryDequeue(out _);
                }
            }
            catch { /* ignore */ }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
            if (_proc is not null)
            {
                CliProcessHelper.TryKillTree(_proc);
                _proc.Dispose();
            }
            if (_desktopOverlayPatchPath is not null)
            {
                try { File.Delete(_desktopOverlayPatchPath); } catch { }
            }
            // Active writers and turns release these managed semaphores in their finally blocks.
        }
    }
}
