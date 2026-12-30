using System.Collections.Concurrent;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

/// <summary>
/// Manages interactive human-in-the-loop approvals when PermissionPolicy is set to "safe".
/// </summary>
public sealed class ApprovalService(EventBus bus)
{
    private sealed record PendingEntry(ApprovalRequestDto Dto, TaskCompletionSource<bool> Tcs);
    private readonly ConcurrentDictionary<string, PendingEntry> _pending = new();
    private Func<string, string, string?, Task>? _notifyAsync;

    public void SetNotifier(Func<string, string, string?, Task>? notifyAsync) =>
        _notifyAsync = Notifications.BestEffort(notifyAsync);

    public List<ApprovalRequestDto> GetPending(string? conversationId = null) =>
        _pending.Values.Select(x => x.Dto)
            .Where(x => conversationId == null || x.ConversationId == conversationId)
            .OrderBy(x => x.CreatedAt)
            .ToList();

    public async Task<bool> RequestApprovalAsync(
        string conversationId,
        string agentId,
        string agentName,
        string actionTitle,
        string detail,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        var id = $"apr_{Guid.NewGuid():N}"[..16];
        var dto = new ApprovalRequestDto(
            Id: id,
            ConversationId: conversationId,
            AgentId: agentId,
            AgentName: agentName,
            ActionTitle: actionTitle,
            Detail: detail,
            CreatedAt: DateTimeOffset.UtcNow.ToString("O"),
            Status: "pending"
        );

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = new(dto, tcs);
        bus.Publish(conversationId, "approval_requested", dto);
        using var reg = ct.Register(() => Resolve(id, "cancelled"));

        if (_notifyAsync is not null)
        {
            _ = _notifyAsync("ChorusCode · 需要确认高危操作", $"{agentName}: {actionTitle}", conversationId);
        }

        return await tcs.Task;
    }

    public bool ResolveApproval(string approvalId, bool approved) =>
        Resolve(approvalId, approved ? "approved" : "rejected");

    private bool Resolve(string id, string status)
    {
        if (!_pending.TryRemove(id, out var entry)) return false;
        try { bus.Publish(entry.Dto.ConversationId, "approval_resolved", entry.Dto with { Status = status }); }
        finally { entry.Tcs.TrySetResult(status == "approved"); }
        return true;
    }

    public void CancelAllForConversation(string conversationId)
    {
        foreach (var (id, entry) in _pending)
            if (entry.Dto.ConversationId == conversationId) Resolve(id, "cancelled");
    }
}
