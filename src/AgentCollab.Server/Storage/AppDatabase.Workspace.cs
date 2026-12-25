using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;

namespace AgentCollab.Server.Storage;

public sealed record ProjectPreferences(string WorkspacePath, string AgentId = "", string Model = "",
    string Permission = "", bool KeepDrafts = false);
public sealed record SavedDraft(string WorkspacePath, string Room, string Content);
public sealed record RoomPreference(string Permission);

public sealed partial class AppDatabase
{
    private void InitializeWorkspacePreferences()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS project_preferences (
                workspace TEXT PRIMARY KEY COLLATE NOCASE, agent_id TEXT NOT NULL, model TEXT NOT NULL,
                permission TEXT NOT NULL, keep_drafts INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS room_reading (
                room TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
                pinned INTEGER NOT NULL DEFAULT 0, archived INTEGER NOT NULL DEFAULT 0,
                last_read INTEGER NOT NULL DEFAULT 0, position INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS room_permissions (
                room TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE, permission TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS local_drafts (
                workspace TEXT COLLATE NOCASE REFERENCES project_preferences(workspace) ON DELETE CASCADE,
                room TEXT NOT NULL, content TEXT NOT NULL, PRIMARY KEY(workspace,room));
            CREATE TRIGGER IF NOT EXISTS delete_room_drafts AFTER DELETE ON conversations
                BEGIN DELETE FROM local_drafts WHERE room = OLD.id; END;
            CREATE TABLE IF NOT EXISTS context_pins (
                message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
                requirement INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS relay_checks (
                agent_id TEXT PRIMARY KEY REFERENCES agents(id) ON DELETE CASCADE,
                model TEXT NOT NULL, latency_ms INTEGER NOT NULL, checked_at TEXT NOT NULL,
                ok INTEGER NOT NULL, last_success TEXT);
            CREATE TRIGGER IF NOT EXISTS invalidate_relay_check AFTER UPDATE OF custom_base_url, default_model ON agents
                WHEN OLD.custom_base_url <> NEW.custom_base_url OR OLD.default_model <> NEW.default_model
                BEGIN DELETE FROM relay_checks WHERE agent_id=NEW.id; END;
            """;
        cmd.ExecuteNonQuery();
        EnsureColumnExists(conn, "context_pins", "requirement", "INTEGER NOT NULL DEFAULT 0");
    }

    public AppSettings GetEffectiveSettings(string conversationId)
    {
        var settings = GetAppSettings();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(NULLIF(r.permission,''), p.permission) FROM conversations c
            LEFT JOIN room_permissions r ON c.id=r.room
            LEFT JOIN project_preferences p ON p.workspace=rtrim(c.workspace_path, '/\')
            WHERE c.id=$room;
            """;
        cmd.Parameters.AddWithValue("$room", conversationId);
        if (cmd.ExecuteScalar() is string policy && PermissionPolicies.IsValid(policy))
            settings.PermissionPolicy = policy;
        return settings;
    }

    public object GetWorkspacePreferences()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT workspace,agent_id,model,permission,keep_drafts FROM project_preferences";
        var projects = new List<ProjectPreferences>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) projects.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetBoolean(4)));
        cmd.CommandText = "SELECT room,permission FROM room_permissions";
        var rooms = new Dictionary<string,string>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) rooms.Add(rows.GetString(0), rows.GetString(1));
        cmd.CommandText = "SELECT workspace,room,content FROM local_drafts";
        var drafts = new List<SavedDraft>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) drafts.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        cmd.CommandText = "SELECT agent_id, model, latency_ms, checked_at, ok, last_success FROM relay_checks";
        var relays = new Dictionary<string, object>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) relays[rows.GetString(0)] = new
            {
                model = rows.GetString(1), latencyMs = rows.GetInt64(2), checkedAt = rows.GetString(3),
                ok = rows.GetBoolean(4), lastSuccess = rows.IsDBNull(5) ? null : rows.GetString(5)
            };
        return new { projects, rooms, drafts, relays };
    }

    public void RecordRelayCheck(string agentId, string model, long latencyMs, bool ok)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO relay_checks(agent_id,model,latency_ms,checked_at,ok,last_success)
                SELECT id,$model,$ms,$now,$ok,CASE WHEN $ok THEN $now END FROM agents WHERE id=$id
                ON CONFLICT(agent_id) DO UPDATE SET model=$model,latency_ms=$ms,checked_at=$now,ok=$ok,
                    last_success=COALESCE(excluded.last_success,relay_checks.last_success);
                """;
            cmd.Parameters.AddWithValue("$id", agentId);
            cmd.Parameters.AddWithValue("$model", model);
            cmd.Parameters.AddWithValue("$ms", latencyMs);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$ok", ok);
            cmd.ExecuteNonQuery();
        }
    }

    public ProjectPreferences SaveProjectPreference(ProjectPreferences value)
    {
        var path = WorkspacePath.Require(value.WorkspacePath).TrimEnd('/', '\\');
        if (!string.IsNullOrEmpty(value.Permission) && !PermissionPolicies.IsValid(value.Permission))
            throw new InvalidOperationException("项目权限无效。");
        if (!string.IsNullOrEmpty(value.AgentId) && GetAgent(value.AgentId) is null)
            throw new InvalidOperationException("请选择已有智能体。");
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO project_preferences(workspace,agent_id,model,permission,keep_drafts)
                VALUES($path,$agent,$model,$permission,$keep)
                ON CONFLICT(workspace) DO UPDATE SET agent_id=$agent,model=$model,permission=$permission,keep_drafts=$keep;
                DELETE FROM local_drafts WHERE workspace=$path AND $keep=0;
                """;
            cmd.Parameters.AddWithValue("$path", path);
            cmd.Parameters.AddWithValue("$agent", value.AgentId ?? "");
            cmd.Parameters.AddWithValue("$model", value.Model?.Trim() ?? "");
            cmd.Parameters.AddWithValue("$permission", value.Permission ?? "");
            cmd.Parameters.AddWithValue("$keep", value.KeepDrafts);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        return value with { WorkspacePath = path };
    }

    public string? GetRoomPermission(string room)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT permission FROM room_permissions WHERE room=$room";
        cmd.Parameters.AddWithValue("$room", room);
        return cmd.ExecuteScalar() as string;
    }

    public void SaveRoomPermission(string room, string permission)
    {
        if (!string.IsNullOrEmpty(permission) && !PermissionPolicies.IsValid(permission))
            throw new InvalidOperationException("会话权限无效。");
        lock (_writeLock)
        {
            if (GetConversation(room) is null) throw new InvalidOperationException("会话不存在。");
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = string.IsNullOrEmpty(permission)
                ? "DELETE FROM room_permissions WHERE room=$room"
                : "INSERT INTO room_permissions VALUES($room,$policy) ON CONFLICT(room) DO UPDATE SET permission=$policy";
            cmd.Parameters.AddWithValue("$room", room);
            cmd.Parameters.AddWithValue("$policy", permission ?? "");
            cmd.ExecuteNonQuery();
        }
    }

    public void CopyRoomPermission(string sourceId, string targetId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO room_permissions SELECT $target,permission FROM room_permissions WHERE room=$source";
            cmd.Parameters.AddWithValue("$source", sourceId);
            cmd.Parameters.AddWithValue("$target", targetId);
            cmd.ExecuteNonQuery();
        }
    }

    public List<ChatMessage> GetFreshContext(string room, int limit)
    {
        var recent = GetMessages(room, limit: limit, newestFirst: true);
        var boundary = recent.FindLastIndex(m => m.SenderType == "system" && m.SenderName is "新会话上下文" or "上下文压缩 (/compact)");
        if (boundary >= 0) return recent.Skip(boundary).ToList();
        if (recent.Count < limit) return recent;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, conversation_id, sender_type, sender_agent_id, sender_name, sender_color,
                   content, thinking, tool_calls_json, status, hop_depth, parent_message_id, created_at,
                   attachments_json, duration_ms, input_tokens, output_tokens, cost_usd, model_used, sender_member_id, model_route, blocks_json
            FROM messages WHERE conversation_id=$room AND id < $first
            AND (id IN (SELECT message_id FROM context_pins) OR
                (sender_type='system' AND sender_name IN ('新会话上下文','上下文压缩 (/compact)')))
            ORDER BY id DESC;
            """;
        cmd.Parameters.AddWithValue("$room", room);
        cmd.Parameters.AddWithValue("$first", recent[0].Id);
        using var reader = cmd.ExecuteReader();
        var context = new List<ChatMessage>();
        while (reader.Read())
        {
            var message = ReadMessage(reader);
            if (message.SenderType == "system" && message.SenderName == "新会话上下文") break;
            context.Add(message);
            if (message.SenderType == "system" && message.SenderName == "上下文压缩 (/compact)") break;
        }
        context.Reverse();
        context.AddRange(recent);
        return context;
    }

    public void SaveDraft(SavedDraft draft)
    {
        if (string.IsNullOrWhiteSpace(draft.Room) || draft.Content is null || draft.Content.Length > 2_000_000)
            throw new InvalidOperationException("草稿无效或超出长度限制。");
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = draft.Content.Length == 0
                ? "DELETE FROM local_drafts WHERE workspace=$path AND room=$room"
                : """
                    INSERT INTO local_drafts(workspace,room,content)
                    SELECT workspace,$room,$content FROM project_preferences WHERE workspace=$path AND keep_drafts=1
                    AND ($room IN ('home','draft') OR $room LIKE 'draft:%' OR EXISTS (SELECT 1 FROM conversations WHERE id=$room AND rtrim(workspace_path,'/\')=$path COLLATE NOCASE))
                    ON CONFLICT(workspace,room) DO UPDATE SET content=$content;
                    """;
            cmd.Parameters.AddWithValue("$path", draft.WorkspacePath.TrimEnd('/', '\\'));
            cmd.Parameters.AddWithValue("$room", draft.Room);
            cmd.Parameters.AddWithValue("$content", draft.Content);
            cmd.ExecuteNonQuery();
        }
    }

    public HashSet<long> GetPins(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT message_id FROM context_pins JOIN messages ON messages.id=message_id WHERE conversation_id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var rows = cmd.ExecuteReader();
        var result = new HashSet<long>();
        while (rows.Read()) result.Add(rows.GetInt64(0));
        return result;
    }

    public HashSet<long> GetProjectRequirementIds(string room)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.message_id FROM context_pins p
            JOIN messages m ON m.id = p.message_id
            WHERE m.conversation_id = $room AND p.requirement = 1;
            """;
        cmd.Parameters.AddWithValue("$room", room);
        using var rows = cmd.ExecuteReader();
        var result = new HashSet<long>();
        while (rows.Read()) result.Add(rows.GetInt64(0));
        return result;
    }

    public void SetPin(string id, long messageId, bool pinned, bool requirement = false)
    {
        lock (_writeLock)
        {
            if (GetMessage(messageId)?.ConversationId != id) throw new InvalidOperationException("消息已失效。");
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = pinned
                ? """
                  INSERT INTO context_pins(message_id, requirement) VALUES($id, $req)
                  ON CONFLICT(message_id) DO UPDATE SET requirement = CASE WHEN $req = 1 THEN 1 ELSE requirement END;
                  """
                : requirement
                    ? "UPDATE context_pins SET requirement=0 WHERE message_id=$id"
                    : "DELETE FROM context_pins WHERE message_id=$id";
            cmd.Parameters.AddWithValue("$id", messageId);
            if (pinned) cmd.Parameters.AddWithValue("$req", requirement ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }
}
