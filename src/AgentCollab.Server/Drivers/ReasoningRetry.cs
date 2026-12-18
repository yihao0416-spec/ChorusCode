using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

internal static class ReasoningRetry
{
    internal const string Phase = "reasoning_retry";

    internal static bool IsExhausted(string? error) =>
        error != null && error.Contains("empty reply", StringComparison.OrdinalIgnoreCase) &&
        error.Contains("whole output spent on reasoning", StringComparison.OrdinalIgnoreCase);

    // Claude may send the API diagnostic as assistant text, including in several stream fragments.
    private static bool CouldBeDiagnostic(string text)
    {
        var start = text.TrimStart();
        return start.StartsWith("API Error:", StringComparison.OrdinalIgnoreCase) ||
               "API Error:".StartsWith(start, StringComparison.OrdinalIgnoreCase) ||
               start.StartsWith("agent2api:", StringComparison.OrdinalIgnoreCase) ||
               "agent2api:".StartsWith(start, StringComparison.OrdinalIgnoreCase);
    }

    public static async IAsyncEnumerable<AgentStreamEvent> RunWithReasoningRetryAsync(
        this IAgentDriver driver, AgentRunRequest request, Func<bool>? switching = null)
    {
        AgentStreamEvent? firstFailure = null;
        while (true)
        {
            var didWork = false;
            var pending = string.Empty;
            AgentStreamEvent? failure = null;
            await foreach (var evt in driver.RunTurnAsync(request))
            {
                if (evt.Kind == AgentEventKind.TextDelta && !string.IsNullOrEmpty(evt.Text))
                {
                    if (pending.Length + evt.Text.Length <= 4096 && (pending.Length > 0 || CouldBeDiagnostic(evt.Text)))
                    {
                        pending += evt.Text;
                        if (CouldBeDiagnostic(pending)) continue;
                        yield return evt with { Text = pending };
                        pending = string.Empty;
                    }
                    else
                    {
                        if (pending.Length > 0)
                        {
                            yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: pending);
                            pending = string.Empty;
                        }
                        yield return evt;
                    }
                    didWork = true;
                    continue;
                }
                if (evt.Kind == AgentEventKind.Error && IsExhausted(evt.Text))
                {
                    failure = evt;
                    continue;
                }
                if (evt.Kind is AgentEventKind.ToolCall or AgentEventKind.ToolResult or AgentEventKind.Error or AgentEventKind.TurnCompleted)
                {
                    didWork = true;
                    if (pending.Length > 0)
                    {
                        yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: pending);
                        pending = string.Empty;
                    }
                }
                yield return WithUsage(evt, firstFailure);
            }

            if (pending.Length > 0 && (failure == null || !string.IsNullOrWhiteSpace(pending) && pending.Trim() != failure.Text?.Trim()))
            {
                didWork |= !string.IsNullOrWhiteSpace(pending);
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: pending);
            }
            if (failure == null) yield break;

            var lower = firstFailure == null && !didWork && !request.CancellationToken.IsCancellationRequested && switching?.Invoke() != true
                ? ReasoningEffortResolver.LowerEffortForRetry(request.Agent, request.ReasoningEffort) : null;
            if (lower == null)
            {
                // Keep the raw diagnostic for partial answers so StripDiagnosticEcho can remove any inline echo.
                if (!didWork)
                {
                    var explanation = firstFailure == null ? "推理耗尽了本轮输出额度。" : "已降低思考强度重试一次，推理仍耗尽了输出额度。";
                    failure = failure with { Text = explanation + "可将任务分步提交。\n" + failure.Text };
                }
                yield return WithUsage(failure, firstFailure);
                yield break;
            }
            firstFailure = failure;
            yield return new AgentStreamEvent(AgentEventKind.Phase, Text: Phase);
            request.CancellationToken.ThrowIfCancellationRequested();
            if (switching?.Invoke() == true)
            {
                yield return failure;
                yield break;
            }
            request = request with { ReasoningEffort = lower };
        }
    }

    private static AgentStreamEvent WithUsage(AgentStreamEvent evt, AgentStreamEvent? first)
    {
        if (first == null || evt.Kind is not (AgentEventKind.Error or AgentEventKind.TurnCompleted)) return evt;
        return evt with
        {
            InputTokens = first.InputTokens is int input ? input + (evt.InputTokens ?? 0) : evt.InputTokens,
            OutputTokens = first.OutputTokens is int output ? output + (evt.OutputTokens ?? 0) : evt.OutputTokens,
            CostUsd = first.CostUsd is double cost ? cost + (evt.CostUsd ?? 0) : evt.CostUsd,
            UsageEstimated = first.InputTokens == null || first.OutputTokens == null || evt.InputTokens == null || evt.OutputTokens == null
        };
    }
}
