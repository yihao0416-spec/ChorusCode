using AgentCollab.Server.Models;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Server.Storage;

public sealed record AgentSwitchEntry(
    long Id,
    string FromName,
    string ToName,
    string CreatedAt,
    string Mode,
    string Reason
);

public sealed partial class AppDatabase
{
    private static void InitializeSwitching(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS agent_sessions (
                member_id TEXT NOT NULL REFERENCES conversation_members(id) ON DELETE CASCADE,
                conversation_id TEXT NOT NULL DEFAULT '',
                agent_id TEXT NOT NULL COLLATE NOCASE,
                model TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                session_id TEXT NOT NULL DEFAULT '',
                last_seen_message_id INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (member_id, agent_id, model)
            );
            CREATE INDEX IF NOT EXISTS idx_agent_sessions_room ON agent_sessions(conversation_id, member_id);

            CREATE TABLE IF NOT EXISTS agent_pending_transfers (
                member_id TEXT PRIMARY KEY REFERENCES conversation_members(id) ON DELETE CASCADE,
                conversation_id TEXT NOT NULL DEFAULT '',
                summary TEXT NOT NULL DEFAULT '',
                through_id INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_agent_pending_transfers_room ON agent_pending_transfers(conversation_id, member_id);

            CREATE TABLE IF NOT EXISTS agent_switch_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                conversation_id TEXT NOT NULL DEFAULT '',
                member_id TEXT NOT NULL REFERENCES conversation_members(id) ON DELETE CASCADE,
                from_agent_id TEXT NOT NULL DEFAULT '',
                to_agent_id TEXT NOT NULL DEFAULT '',
                from_name TEXT NOT NULL DEFAULT '',
                to_name TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                mode TEXT NOT NULL DEFAULT '',
                reason TEXT NOT NULL DEFAULT '',
                summary TEXT NOT NULL DEFAULT '',
                through_id INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_agent_switch_history_member
                ON agent_switch_history(conversation_id, member_id, created_at DESC, id DESC);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Atomically commits an agent switch for a conversation member. The member update is a
    /// compare-and-swap against <paramref name="before"/>'s agent binding. A one-time ("once")
    /// switch only appends to switch history and leaves the persisted binding untouched.
    /// </summary>
    public void CommitAgentSwitch(
        ConversationMember before,
        ConversationMember after,
        string mode,
        string reason,
        string summary,
        long throughId,
        bool preserveSession,
        UpdateMemberRequest? edit = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var memberId = before.Id ?? string.Empty;
        if (string.IsNullOrEmpty(memberId)) throw new InvalidOperationException("成员不存在，切换未生效。");
        if (!string.IsNullOrEmpty(after.Id) && !string.Equals(after.Id, memberId, StringComparison.Ordinal))
            throw new InvalidOperationException("切换前后的成员不一致。");

        var from = before.AgentId?.Trim() ?? "";
        var target = after.AgentId?.Trim() ?? "";
        var normalizedMode = mode?.Trim() ?? "";
        var once = normalizedMode.Equals("once", StringComparison.OrdinalIgnoreCase);
        var model = before.ModelOverride?.Trim() ?? "";
        const string changed = "成员智能体绑定已变化，切换未生效。";

        InTransaction((conn, tx) =>
        {
            using var cmd = Command(conn, """
                SELECT m.conversation_id, m.agent_id, m.model_override, m.reasoning_effort_override,
                       m.provider_session_id, m.last_seen_message_id, a.name, b.name
                FROM conversation_members m
                LEFT JOIN agents a ON a.id=m.agent_id LEFT JOIN agents b ON b.id=$target
                WHERE m.id=$member
                """, [("$member", memberId), ("$target", target), ("$from", from),
                    ("$model", model), ("$now", DateTimeOffset.UtcNow.ToString("O")),
                    ("$mode", normalizedMode), ("$reason", reason ?? ""), ("$summary", summary ?? ""), ("$through", throughId)]);
            cmd.Transaction = tx;
            string session;
            long seen;
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read()) throw new InvalidOperationException("成员不存在，切换未生效。");
                var room = row.GetString(0);
                if (row.GetString(1) != from || row.GetString(2).Trim() != model ||
                    row.GetString(3) != (before.ReasoningEffortOverride ?? "") ||
                    (!string.IsNullOrEmpty(before.ConversationId) && before.ConversationId != room) ||
                    (!string.IsNullOrEmpty(after.ConversationId) && after.ConversationId != room))
                    throw new InvalidOperationException(changed);
                if (target.Length == 0 || row.IsDBNull(7)) throw new InvalidOperationException("目标智能体不存在。");
                // A reset or newer cursor can supersede both fields while a switch is being prepared.
                session = row.GetString(4);
                seen = row.GetInt64(5);
                cmd.Parameters.AddWithValue("$room", room);
                cmd.Parameters.AddWithValue("$fromName", AgentName(row, 6, before));
                cmd.Parameters.AddWithValue("$toName", AgentName(row, 7, after));
            }

            if (!once)
            {
                cmd.CommandText = """
                    UPDATE conversation_members SET agent_id=$target, model_override=$newModel,
                        reasoning_effort_override=$effort, display_name=$displayName, member_handle=$handle,
                        provider_session_id=$session, last_seen_message_id=$seen
                    WHERE id=$member AND agent_id=$from
                    """;
                cmd.Parameters.AddWithValue("$newModel", after.ModelOverride?.Trim() ?? "");
                cmd.Parameters.AddWithValue("$effort", after.ReasoningEffortOverride?.Trim() ?? "");
                cmd.Parameters.AddWithValue("$displayName", after.DisplayName?.Trim() ?? "");
                cmd.Parameters.AddWithValue("$handle", after.MemberHandle?.Trim() ?? "");
                cmd.Parameters.AddWithValue("$session", after.ProviderSessionId ?? "");
                cmd.Parameters.AddWithValue("$seen", after.LastSeenMessageId);
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException(changed);

                cmd.Parameters.AddWithValue("$oldSession", session);
                cmd.Parameters.AddWithValue("$oldSeen", seen);
                cmd.CommandText = preserveSession && (session.Length > 0 || seen > 0) ? """
                    INSERT INTO agent_sessions (member_id,conversation_id,agent_id,model,session_id,last_seen_message_id,updated_at)
                    VALUES ($member,$room,$from,$model,$oldSession,$oldSeen,$now)
                    ON CONFLICT(member_id,agent_id,model) DO UPDATE SET
                        conversation_id=$room, session_id=$oldSession, last_seen_message_id=$oldSeen, updated_at=$now
                    """ : "DELETE FROM agent_sessions WHERE member_id=$member AND agent_id=$from AND model=$model";
                cmd.ExecuteNonQuery();
                cmd.CommandText = """
                    INSERT INTO agent_pending_transfers (member_id,conversation_id,summary,through_id,created_at)
                    VALUES ($member,$room,$summary,$through,$now)
                    ON CONFLICT(member_id) DO UPDATE SET
                        conversation_id=$room, summary=$summary, through_id=$through, created_at=$now
                    """;
                cmd.ExecuteNonQuery();
                if (edit != null)
                {
                    var members = Rows(cmd, RoomMembers, ReadMember);
                    SaveMemberFields(cmd, members.Single(m => m.Id == memberId), edit, members);
                }
            }

            cmd.CommandText = """
                INSERT INTO agent_switch_history (conversation_id,member_id,from_agent_id,to_agent_id,from_name,
                    to_name,created_at,mode,reason,summary,through_id)
                VALUES ($room,$member,$from,$target,$fromName,$toName,$now,$mode,$reason,$summary,$through)
                """;
            cmd.ExecuteNonQuery();
        });
    }

    private static string AgentName(SqliteDataReader row, int column, ConversationMember member)
    {
        if (row[column] is string name && !string.IsNullOrWhiteSpace(name)) return name;
        if (!string.IsNullOrWhiteSpace(member.AgentName)) return member.AgentName;
        return string.IsNullOrWhiteSpace(member.DisplayName) ? member.AgentId.Trim() : member.DisplayName;
    }

    public (string SessionId, long LastSeen)? GetAgentSession(string memberId, string agentId, string model) =>
        Query<(string, long)?>("""
            SELECT session_id,last_seen_message_id FROM agent_sessions
            WHERE member_id=$member AND agent_id=$agent AND model=$model
            """, row => (row.GetString(0), row.GetInt64(1)), ("$member", memberId ?? ""),
            ("$agent", agentId?.Trim() ?? ""), ("$model", model?.Trim() ?? "")).FirstOrDefault();

    public List<AgentSwitchEntry> GetAgentSwitchHistory(string room, string memberId) =>
        Query("""
            SELECT id, from_name, to_name, created_at, mode, reason
            FROM agent_switch_history
            WHERE conversation_id = $room AND member_id = $member
            ORDER BY created_at DESC, id DESC LIMIT 50
            """, row => new AgentSwitchEntry(row.GetInt64(0), row.GetString(1), row.GetString(2),
                row.GetString(3), row.GetString(4), row.GetString(5)),
            ("$room", room ?? string.Empty), ("$member", memberId ?? string.Empty)).ToList();

    public (string Summary, long ThroughId)? GetPendingTransfer(string memberId) =>
        Query<(string, long)?>("SELECT IFNULL(summary,''),through_id FROM agent_pending_transfers WHERE member_id=$member",
            row => (row.GetString(0), row.GetInt64(1)), ("$member", memberId ?? "")).FirstOrDefault();

    public void CompleteTransfer(string memberId) =>
        Write("DELETE FROM agent_pending_transfers WHERE member_id=$member", ("$member", memberId ?? string.Empty));

    private const string ClearSessionsSql = """
        DELETE FROM agent_sessions WHERE conversation_id = $room AND ($member IS NULL OR member_id = $member);
        DELETE FROM agent_pending_transfers WHERE conversation_id = $room AND ($member IS NULL OR member_id = $member);
        """;

    public void ClearAgentSessions(string room, string? memberId = null) =>
        WriteBatch(ClearSessionsSql, ("$room", room ?? ""), ("$member", string.IsNullOrWhiteSpace(memberId) ? null : memberId));
}
