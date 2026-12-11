using System.Collections.Concurrent;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

/// <summary>
/// Manages interactive human-in-the-loop approvals when PermissionPolicy is set to "safe".
/// </summary>
public sealed class ApprovalService
{
    private sealed class PendingEntry
    {
        public required ApprovalRequestDto Dto { get; set; }
        public required TaskCompletionSource<bool> Tcs { get; init; }
    }

    private readonly EventBus _bus;
    private readonly ConcurrentDictionary<string, PendingEntry> _pending = new();
    private Func<string, string, string?, Task>? _notifyAsync;

    public ApprovalService(EventBus bus)
    {
        _bus = bus;
    }

    public void SetNotifier(Func<string, string, string?, Task>? notifyAsync)
    {
        _notifyAsync = notifyAsync;
    }

    public List<ApprovalRequestDto> GetPending(string conversationId) =>
        _pending.Values
            .Where(x => x.Dto.ConversationId == conversationId && x.Dto.Status == "pending")
            .Select(x => x.Dto)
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
        _pending[id] = new PendingEntry { Dto = dto, Tcs = tcs };
        _bus.Publish(conversationId, "approval_requested", dto);

        if (_notifyAsync is not null)
        {
            _ = _notifyAsync("ChorusCode · 需要确认高危操作", $"{agentName}: {actionTitle}", conversationId);
        }

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(id, out var entry))
            {
                entry.Dto = entry.Dto with { Status = "cancelled" };
                _bus.Publish(conversationId, "approval_resolved", entry.Dto);
                entry.Tcs.TrySetResult(false);
            }
        });

        return await tcs.Task;
    }

    public bool ResolveApproval(string approvalId, bool approved)
    {
        if (!_pending.TryRemove(approvalId, out var entry))
            return false;

        entry.Dto = entry.Dto with { Status = approved ? "approved" : "rejected" };
        _bus.Publish(entry.Dto.ConversationId, "approval_resolved", entry.Dto);
        entry.Tcs.TrySetResult(approved);
        return true;
    }

    public void CancelAllForConversation(string conversationId)
    {
        foreach (var kv in _pending)
        {
            if (kv.Value.Dto.ConversationId == conversationId && _pending.TryRemove(kv.Key, out var entry))
            {
                entry.Dto = entry.Dto with { Status = "cancelled" };
                _bus.Publish(conversationId, "approval_resolved", entry.Dto);
                entry.Tcs.TrySetResult(false);
            }
        }
    }
}
