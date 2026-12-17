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
    private void InitializeSwitching()
    {
        using var conn = OpenConnection();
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
        bool preserveSession)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var memberId = before.Id ?? string.Empty;
        if (string.IsNullOrEmpty(memberId)) throw new InvalidOperationException("成员不存在，切换未生效。");
        if (!string.IsNullOrEmpty(after.Id) && !string.Equals(after.Id, memberId, StringComparison.Ordinal))
            throw new InvalidOperationException("切换前后的成员不一致。");

        var beforeAgentId = (before.AgentId ?? string.Empty).Trim();
        var afterAgentId = (after.AgentId ?? string.Empty).Trim();
        var normalizedMode = (mode ?? string.Empty).Trim();
        var isOnce = normalizedMode.Equals("once", StringComparison.OrdinalIgnoreCase);
        var normalizedReason = reason ?? string.Empty;
        var normalizedSummary = summary ?? string.Empty;
        var now = DateTimeOffset.UtcNow.ToString("O");

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            string conversationId;
            string currentAgentId;
            string dbSessionId;
            long dbLastSeen;
            string dbModelOverride;
            using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = """
                    SELECT conversation_id, agent_id, provider_session_id, last_seen_message_id, model_override
                    FROM conversation_members WHERE id = $id;
                    """;
                read.Parameters.AddWithValue("$id", memberId);
                using var reader = read.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException("成员不存在，切换未生效。");
                conversationId = reader.GetString(0);
                currentAgentId = reader.GetString(1);
                dbSessionId = reader.GetString(2);
                dbLastSeen = reader.GetInt64(3);
                dbModelOverride = reader.GetString(4);
            }

            if (!string.Equals(currentAgentId, beforeAgentId, StringComparison.Ordinal))
                throw new InvalidOperationException("成员智能体绑定已变化，切换未生效。");
            if (afterAgentId.Length == 0)
                throw new InvalidOperationException("目标智能体不存在。");
            if (!AgentExists(conn, tx, afterAgentId))
                throw new InvalidOperationException("目标智能体不存在。");

            var fromName = ResolveAgentName(conn, tx, beforeAgentId, before);
            var toName = ResolveAgentName(conn, tx, afterAgentId, after);

            if (!isOnce)
            {
                using (var update = conn.CreateCommand())
                {
                    update.Transaction = tx;
                    update.CommandText = """
                        UPDATE conversation_members SET
                            agent_id = $afterAgent,
                            model_override = $modelOverride,
                            reasoning_effort_override = $effortOverride,
                            display_name = $displayName,
                            member_handle = $memberHandle,
                            provider_session_id = $sessionId,
                            last_seen_message_id = $lastSeen
                        WHERE id = $id AND agent_id = $beforeAgent;
                        """;
                    update.Parameters.AddWithValue("$afterAgent", afterAgentId);
                    update.Parameters.AddWithValue("$modelOverride", (after.ModelOverride ?? string.Empty).Trim());
                    update.Parameters.AddWithValue("$effortOverride", (after.ReasoningEffortOverride ?? string.Empty).Trim());
                    update.Parameters.AddWithValue("$displayName", (after.DisplayName ?? string.Empty).Trim());
                    update.Parameters.AddWithValue("$memberHandle", (after.MemberHandle ?? string.Empty).Trim());
                    update.Parameters.AddWithValue("$sessionId", after.ProviderSessionId ?? string.Empty);
                    update.Parameters.AddWithValue("$lastSeen", after.LastSeenMessageId);
                    update.Parameters.AddWithValue("$id", memberId);
                    update.Parameters.AddWithValue("$beforeAgent", beforeAgentId);
                    if (update.ExecuteNonQuery() != 1)
                        throw new InvalidOperationException("成员智能体绑定已变化，切换未生效。");
                }

                // Back up (or drop, when preservation is disabled) the native session we are leaving.
                var oldModel = string.IsNullOrWhiteSpace(dbModelOverride) ? (before.ModelOverride ?? string.Empty).Trim() : dbModelOverride.Trim();
                var oldSessionId = string.IsNullOrEmpty(dbSessionId) ? (before.ProviderSessionId ?? string.Empty) : dbSessionId;
                var oldLastSeen = Math.Max(before.LastSeenMessageId, dbLastSeen);
                using (var session = conn.CreateCommand())
                {
                    session.Transaction = tx;
                    session.Parameters.AddWithValue("$member", memberId);
                    session.Parameters.AddWithValue("$room", conversationId);
                    session.Parameters.AddWithValue("$agent", beforeAgentId);
                    session.Parameters.AddWithValue("$model", oldModel);
                    if (preserveSession && (oldSessionId.Length > 0 || oldLastSeen > 0))
                    {
                        session.CommandText = """
                            INSERT INTO agent_sessions (
                                member_id, conversation_id, agent_id, model, session_id, last_seen_message_id, updated_at
                            ) VALUES ($member, $room, $agent, $model, $session, $lastSeen, $now)
                            ON CONFLICT(member_id, agent_id, model) DO UPDATE SET
                                conversation_id = excluded.conversation_id,
                                session_id = excluded.session_id,
                                last_seen_message_id = excluded.last_seen_message_id,
                                updated_at = excluded.updated_at;
                            """;
                        session.Parameters.AddWithValue("$session", oldSessionId);
                        session.Parameters.AddWithValue("$lastSeen", oldLastSeen);
                        session.Parameters.AddWithValue("$now", now);
                    }
                    else
                    {
                        session.CommandText = """
                            DELETE FROM agent_sessions
                            WHERE member_id = $member AND agent_id = $agent AND model = $model;
                            """;
                    }
                    session.ExecuteNonQuery();
                }

                // A persistent switch leaves a one-shot handoff for the incoming agent.
                using (var pending = conn.CreateCommand())
                {
                    pending.Transaction = tx;
                    pending.CommandText = """
                        INSERT INTO agent_pending_transfers (member_id, conversation_id, summary, through_id, created_at)
                        VALUES ($member, $room, $summary, $through, $now)
                        ON CONFLICT(member_id) DO UPDATE SET
                            conversation_id = excluded.conversation_id,
                            summary = excluded.summary,
                            through_id = excluded.through_id,
                            created_at = excluded.created_at;
                        """;
                    pending.Parameters.AddWithValue("$member", memberId);
                    pending.Parameters.AddWithValue("$room", conversationId);
                    pending.Parameters.AddWithValue("$summary", normalizedSummary);
                    pending.Parameters.AddWithValue("$through", throughId);
                    pending.Parameters.AddWithValue("$now", now);
                    pending.ExecuteNonQuery();
                }
            }

            using (var history = conn.CreateCommand())
            {
                history.Transaction = tx;
                history.CommandText = """
                    INSERT INTO agent_switch_history (
                        conversation_id, member_id, from_agent_id, to_agent_id, from_name, to_name,
                        created_at, mode, reason, summary, through_id
                    ) VALUES ($room, $member, $fromAgent, $toAgent, $fromName, $toName, $now, $mode, $reason, $summary, $through);
                    """;
                history.Parameters.AddWithValue("$room", conversationId);
                history.Parameters.AddWithValue("$member", memberId);
                history.Parameters.AddWithValue("$fromAgent", beforeAgentId);
                history.Parameters.AddWithValue("$toAgent", afterAgentId);
                history.Parameters.AddWithValue("$fromName", fromName);
                history.Parameters.AddWithValue("$toName", toName);
                history.Parameters.AddWithValue("$now", now);
                history.Parameters.AddWithValue("$mode", normalizedMode);
                history.Parameters.AddWithValue("$reason", normalizedReason);
                history.Parameters.AddWithValue("$summary", normalizedSummary);
                history.Parameters.AddWithValue("$through", throughId);
                history.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public (string SessionId, long LastSeen)? GetAgentSession(string memberId, string agentId, string model)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, last_seen_message_id FROM agent_sessions
            WHERE member_id = $member AND agent_id = $agent AND model = $model
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$member", memberId ?? string.Empty);
        cmd.Parameters.AddWithValue("$agent", (agentId ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$model", (model ?? string.Empty).Trim());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return (reader.GetString(0), reader.GetInt64(1));
    }

    public List<AgentSwitchEntry> GetAgentSwitchHistory(string room, string memberId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, from_name, to_name, created_at, mode, reason
            FROM agent_switch_history
            WHERE conversation_id = $room AND member_id = $member
            ORDER BY created_at DESC, id DESC
            LIMIT 50;
            """;
        cmd.Parameters.AddWithValue("$room", room ?? string.Empty);
        cmd.Parameters.AddWithValue("$member", memberId ?? string.Empty);
        using var reader = cmd.ExecuteReader();
        var entries = new List<AgentSwitchEntry>();
        while (reader.Read())
        {
            entries.Add(new AgentSwitchEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)));
        }
        return entries;
    }

    public (string Summary, long ThroughId)? GetPendingTransfer(string memberId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT summary, through_id FROM agent_pending_transfers WHERE member_id = $member;";
        cmd.Parameters.AddWithValue("$member", memberId ?? string.Empty);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return (reader.IsDBNull(0) ? string.Empty : reader.GetString(0), reader.GetInt64(1));
    }

    public void CompleteTransfer(string memberId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM agent_pending_transfers WHERE member_id = $member;";
            cmd.Parameters.AddWithValue("$member", memberId ?? string.Empty);
            cmd.ExecuteNonQuery();
        }
    }

    public void ClearAgentSessions(string room, string? memberId = null)
    {
        var member = string.IsNullOrWhiteSpace(memberId) ? null : memberId;
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM agent_sessions WHERE conversation_id = $room AND ($member IS NULL OR member_id = $member);
                DELETE FROM agent_pending_transfers WHERE conversation_id = $room AND ($member IS NULL OR member_id = $member);
                """;
            cmd.Parameters.AddWithValue("$room", room ?? string.Empty);
            cmd.Parameters.AddWithValue("$member", (object?)member ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    private static bool AgentExists(SqliteConnection conn, SqliteTransaction tx, string agentId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM agents WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", agentId);
        return cmd.ExecuteScalar() is not null;
    }

    private static string ResolveAgentName(SqliteConnection conn, SqliteTransaction tx, string agentId, ConversationMember member)
    {
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT name FROM agents WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", agentId);
            if (cmd.ExecuteScalar() is string name && !string.IsNullOrWhiteSpace(name)) return name;
        }
        if (!string.IsNullOrWhiteSpace(member.AgentName)) return member.AgentName;
        if (!string.IsNullOrWhiteSpace(member.DisplayName)) return member.DisplayName;
        return agentId;
    }
}
