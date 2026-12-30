using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Server.Storage;

public sealed record ProjectPreferences(string WorkspacePath, string AgentId = "", string Model = "",
    string Permission = "", bool KeepDrafts = false);
public sealed record SavedDraft(string WorkspacePath, string Room, string Content);
public sealed record RoomPreference(string Permission);

public sealed partial class AppDatabase
{
    private static void InitializeWorkspacePreferences(SqliteConnection conn)
    {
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
            CREATE INDEX IF NOT EXISTS idx_messages_system ON messages(conversation_id,id) WHERE sender_type='system';
            -- Existing history starts at revision zero. Every writer invalidates only the affected
            -- 128-ID ranges, in the same transaction as the change (including another connection).
            CREATE TABLE IF NOT EXISTS history_revisions (bucket INTEGER PRIMARY KEY, version INTEGER NOT NULL);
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
        EnsureColumns(conn, "context_pins", ("INTEGER NOT NULL DEFAULT 0", ["requirement"]));
    }

    public AppSettings GetEffectiveSettings(string conversationId)
    {
        return Query($"""
            SELECT ({SettingsQuery}), (
                SELECT COALESCE(NULLIF(r.permission,''), p.permission) FROM conversations c
                LEFT JOIN room_permissions r ON c.id=r.room
                LEFT JOIN project_preferences p ON p.workspace=rtrim(c.workspace_path, '/\')
                WHERE c.id=$room)
            """, row =>
            {
                var settings = ParseSettings(row[0] as string);
                if (row[1] is string policy && PermissionPolicies.IsValid(policy)) settings.PermissionPolicy = policy;
                return settings;
            }, ("$room", conversationId)).Single();
    }

    public object GetWorkspacePreferences()
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction(deferred: true);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var projects = Rows(cmd, "SELECT workspace,agent_id,model,permission,keep_drafts FROM project_preferences",
            r => new ProjectPreferences(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetBoolean(4)));
        cmd.CommandText = "SELECT room,permission FROM room_permissions";
        var rooms = new Dictionary<string,string>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) rooms.Add(rows.GetString(0), rows.GetString(1));
        var drafts = Rows(cmd, "SELECT workspace,room,content FROM local_drafts",
            r => new SavedDraft(r.GetString(0), r.GetString(1), r.GetString(2)));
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

    public void RecordRelayCheck(string agentId, string model, long latencyMs, bool ok) =>
        RecordRelayCheck(agentId, model, latencyMs, ok, null);

    internal bool RecordRelayCheck(string agentId, string model, long latencyMs, bool ok, AgentConfig? tested) =>
        InTransaction((conn, tx) =>
        {
            if (tested != null && !MatchesRelay(ReadAgent(conn, tx, agentId), tested)) return false;
            using var cmd = Command(conn, """
            INSERT INTO relay_checks(agent_id,model,latency_ms,checked_at,ok,last_success)
            SELECT id,$model,$ms,$now,$ok,CASE WHEN $ok THEN $now END FROM agents WHERE id=$id
            ON CONFLICT(agent_id) DO UPDATE SET model=$model,latency_ms=$ms,checked_at=$now,ok=$ok,
            last_success=COALESCE(excluded.last_success,relay_checks.last_success)
            """, [("$id", agentId), ("$model", model), ("$ms", latencyMs),
                ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$ok", ok)]);
            cmd.Transaction = tx;
            return cmd.ExecuteNonQuery() == 1;
        });

    public ProjectPreferences SaveProjectPreference(ProjectPreferences value)
    {
        var path = WorkspacePath.Require(value.WorkspacePath).TrimEnd('/', '\\');
        if (!string.IsNullOrEmpty(value.Permission) && !PermissionPolicies.IsValid(value.Permission))
            throw new InvalidOperationException("项目权限无效。");
        if (!string.IsNullOrEmpty(value.AgentId) && GetAgent(value.AgentId) is null)
            throw new InvalidOperationException("请选择已有智能体。");
        WriteBatch("""
            INSERT INTO project_preferences(workspace,agent_id,model,permission,keep_drafts)
            VALUES($path,$agent,$model,$permission,$keep)
            ON CONFLICT(workspace) DO UPDATE SET agent_id=$agent,model=$model,permission=$permission,keep_drafts=$keep;
            DELETE FROM local_drafts WHERE workspace=$path AND $keep=0;
            """, ("$path", path), ("$agent", value.AgentId ?? ""), ("$model", value.Model?.Trim() ?? ""),
            ("$permission", value.Permission ?? ""), ("$keep", value.KeepDrafts));
        return value with { WorkspacePath = path };
    }

    private const string PermissionQuery = "SELECT permission FROM room_permissions WHERE room=$room";
    public string? GetRoomPermission(string room) => Scalar(PermissionQuery, ("$room", room)) as string;

    public void SaveRoomPermission(string room, string permission)
    {
        if (!string.IsNullOrEmpty(permission) && !PermissionPolicies.IsValid(permission))
            throw new InvalidOperationException("会话权限无效。");
        InTransaction((conn, tx) =>
        {
            using var cmd = Command(conn, "SELECT 1 FROM conversations WHERE id=$room",
                [("$room", room), ("$policy", permission ?? "")]);
            cmd.Transaction = tx;
            if (cmd.ExecuteScalar() == null) throw new InvalidOperationException("会话不存在。");
            cmd.CommandText = string.IsNullOrEmpty(permission)
                ? "DELETE FROM room_permissions WHERE room=$room"
                : "INSERT INTO room_permissions VALUES($room,$policy) ON CONFLICT(room) DO UPDATE SET permission=$policy";
            cmd.ExecuteNonQuery();
        });
    }

    private const string CopyPermissionSql = "INSERT OR IGNORE INTO room_permissions SELECT $target,permission FROM room_permissions WHERE room=$source";

    public void CopyRoomPermission(string sourceId, string targetId) =>
        Write(CopyPermissionSql, ("$source", sourceId), ("$target", targetId));

    private const string BoundaryFilter = $"""
        sender_type='system' AND sender_name IN ('{MemoryBoundary.Clear}','{MemoryBoundary.Compact}')
        """;

    private static void InsertSystemMessage(SqliteCommand cmd, ChatMessage message)
    {
        cmd.CommandText = """
            INSERT INTO messages(conversation_id,sender_type,sender_name,sender_color,content,created_at)
            VALUES($room,'system',$name,$color,$content,$now) RETURNING id
            """;
        cmd.Parameters.AddWithValue("$name", message.SenderName);
        cmd.Parameters.AddWithValue("$color", message.SenderColor);
        cmd.Parameters.AddWithValue("$content", message.Content);
        cmd.Parameters.AddWithValue("$now", message.CreatedAt);
        message.Id = (long)cmd.ExecuteScalar()!;
        cmd.CommandText = "UPDATE conversations SET updated_at=$now WHERE id=$room";
        cmd.ExecuteNonQuery();
    }

    internal ChatMessage CommitHistoryChange(string room, long previous, string title, string content,
        CheckpointRecord? restore = null, bool truncate = true)
    {
        var message = ChatMessage.Notice(room, title, content);
        return InTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$room", room);
            cmd.CommandText = "SELECT IFNULL(MAX(id),0) FROM messages WHERE conversation_id=$room";
            if ((long)cmd.ExecuteScalar()! != previous)
                throw new InvalidOperationException("会话内容已变化，请重试。");

            if (restore != null)
            {
                cmd.CommandText = "SELECT message_id FROM checkpoints WHERE id=$checkpoint AND conversation_id=$room";
                cmd.Parameters.AddWithValue("$checkpoint", restore.Id);
                if (cmd.ExecuteScalar() is not long keep || keep != restore.MessageId)
                    throw new InvalidOperationException("快照已变化，请刷新后重试。");
                if (truncate)
                {
                    TrimHistory(cmd, keep);
                    cmd.CommandText = $"SELECT IFNULL(MAX(id),0) FROM messages WHERE conversation_id=$room AND {BoundaryFilter}";
                    previous = (long)cmd.ExecuteScalar()!;
                }
            }

            InsertSystemMessage(cmd, message);
            var clear = title == MemoryBoundary.Clear;
            cmd.CommandText = $"""
                {ClearSessionsSql}
                {(clear ? ResetRunSql : "")}
                UPDATE conversation_members SET provider_session_id='',last_seen_message_id=$seen WHERE conversation_id=$room;
                """;
            cmd.Parameters.AddWithValue("$member", DBNull.Value);
            cmd.Parameters.AddWithValue("$seen", clear ? message.Id : previous);
            cmd.ExecuteNonQuery();
            return message;
        });
    }

    internal long LatestBoundaryId(string room, long beforeId = long.MaxValue, bool clearOnly = false) =>
        (long)Scalar($"""
            SELECT IFNULL(MAX(id),0) FROM messages WHERE conversation_id=$room AND id<$before AND {BoundaryFilter}
            AND ($clearOnly=0 OR sender_name='{MemoryBoundary.Clear}')
            """, ("$room", room), ("$before", beforeId), ("$clearOnly", clearOnly))!;

    public List<ChatMessage> GetFreshContext(string room, int limit) => GetFreshContext(room, limit, trace: true);

    internal static bool TaskAfterClear(string? reset, string created) => reset is null ||
        (DateTimeOffset.TryParse(reset, out var boundary) && DateTimeOffset.TryParse(created, out var time) && time > boundary);

    // The digest covers all eligible messages. Only selectable excerpts are paged.
    internal object HandoffContext(string room, long? before, int? limit, string changes)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction(deferred: true);
        using var cmd = Command(conn, $"""
            SELECT id,created_at FROM messages WHERE conversation_id=$room AND {BoundaryFilter}
            AND sender_name='{MemoryBoundary.Clear}' ORDER BY id DESC LIMIT 1
            """, [("$room", room)]);
        cmd.Transaction = tx;
        long clearId = 0;
        string? reset = null;
        using (var marker = cmd.ExecuteReader())
            if (marker.Read()) (clearId, reset) = (marker.GetInt64(0), marker.GetString(1));

        const string visible = "m.conversation_id=$room AND m.id>$clear AND m.status<>'streaming'";
        int size = limit.HasValue ? Math.Clamp(limit.Value, 1, 200) : int.MaxValue;
        cmd.Parameters.AddWithValue("$clear", clearId);
        cmd.Parameters.AddWithValue("$before", before ?? long.MaxValue);
        cmd.Parameters.AddWithValue("$size", (long)size + 1);
        cmd.CommandText = $"""
            SELECT m.id,m.sender_name,m.sender_type,m.content,m.status,
                   CASE WHEN m.sender_type='user' THEN IFNULL(m.attachments_json,'[]') ELSE '[]' END,
                   p.message_id IS NOT NULL
            FROM messages m LEFT JOIN context_pins p ON p.message_id=m.id
            WHERE {visible} AND m.id<$before ORDER BY m.id DESC LIMIT $size;
            """;
        if (before is null)
            cmd.CommandText += $"""
                SELECT m.id,m.content FROM messages m WHERE {visible} AND m.sender_type='user' ORDER BY m.id LIMIT 1;
                SELECT m.content FROM context_pins p CROSS JOIN messages m ON m.id=p.message_id WHERE {visible} ORDER BY p.message_id;
                SELECT title,status,result_summary,created_at FROM delegation_tasks WHERE conversation_id=$room ORDER BY created_at DESC;
                """;
        using var rows = cmd.ExecuteReader();
        var messages = new List<object>();
        while (messages.Count < size && rows.Read())
            messages.Add(new { id = rows.GetInt64(0), senderName = rows.GetString(1), senderType = rows.GetString(2),
                content = rows.GetString(3), status = rows.GetString(4), attachmentsJson = rows.GetString(5), pinned = rows.GetBoolean(6) });
        var hasOlder = messages.Count == size && rows.Read();
        messages.Reverse();
        if (before.HasValue) return new { clearId, messages, hasOlder };
        rows.NextResult();
        var first = rows.Read() ? new { id = rows.GetInt64(0), content = rows.GetString(1) } : null;
        rows.NextResult();
        var pins = new List<string>();
        while (rows.Read()) pins.Add(rows.GetString(0));
        rows.NextResult();
        var tasks = new List<object>();
        while (rows.Read())
            if (TaskAfterClear(reset, rows.GetString(3)))
                tasks.Add(new { title = rows.GetString(0), status = rows.GetString(1), resultSummary = rows.GetString(2) });
        return new { clearId, messages, hasOlder, first, pins, tasks, changes };
    }

    // The marker, pins, counts, excerpts and history ranges must describe a single SQLite snapshot.
    internal T ReadHistorySnapshot<T>(string room, Func<HistorySnapshot, T> read) =>
        ReadSnapshot(room, cmd => read(new HistorySnapshot(cmd)));

    private T ReadSnapshot<T>(string? room, Func<SqliteCommand, T> read, long after = 0, long before = long.MaxValue)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction(deferred: true);
        using var cmd = Command(conn, "", room == null ? [] : [("$room", room), ("$after", after), ("$before", before)]);
        cmd.Transaction = tx;
        return read(cmd);
    }

    internal sealed class HistorySnapshot(SqliteCommand cmd)
    {
        private const string ClearId = $"""
            (SELECT IFNULL(MAX(id),0) FROM messages WHERE conversation_id=$room AND id<$before
                AND sender_type='system' AND sender_name='{MemoryBoundary.Clear}')
            """;

        internal (HashSet<long> All, HashSet<long> Requirements) Pins() => ReadPins(cmd);

        internal (long First, long[] Revisions) Blocks(long before)
        {
            cmd.Parameters["$before"].Value = before;
            cmd.CommandText = $"""
                SELECT MAX({ClearId}, (SELECT MIN(id) FROM messages WHERE conversation_id=$room)) >> 7,
                       (SELECT MAX(id) FROM messages WHERE conversation_id=$room AND id<$before) >> 7
                """;
            long first, last;
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read() || row.IsDBNull(1)) return (0, []);
                first = row.GetInt64(0);
                last = row.GetInt64(1);
            }
            // Avoid hundreds of empty range queries for very sparse or unusually long histories.
            if (last - first >= 512) return (0, []);
            var versions = new long[last - first + 1];
            cmd.CommandText = "SELECT bucket,version FROM history_revisions WHERE bucket BETWEEN $after AND $before";
            cmd.Parameters["$after"].Value = first;
            cmd.Parameters["$before"].Value = last;
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) versions[rows.GetInt64(0) - first] = rows.GetInt64(1);
            return (first, versions);
        }

        internal int CountBefore(long before)
        {
            cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE conversation_id=$room AND id<$before";
            cmd.Parameters["$before"].Value = before;
            return Convert.ToInt32(cmd.ExecuteScalar());
        }

        private static readonly string HistoryColumns = MessageColumns(trace: false);
        private static readonly string HistoryRange = $"""
            SELECT {ExcerptColumns()} FROM messages WHERE conversation_id=$room
            AND id>$after AND id<$before AND id>={ClearId} ORDER BY id DESC
            """;

        internal IEnumerable<ChatMessage> Range(long after, long before)
        {
            cmd.CommandText = HistoryRange;
            cmd.Parameters["$after"].Value = after;
            cmd.Parameters["$before"].Value = before;
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) yield return ReadExcerpt(rows);
        }

        internal void LoadDetails(List<ChatMessage> recent, ChatMessage? latestUser)
        {
            cmd.CommandText = $"SELECT {DetailColumns} FROM messages WHERE id=$after AND conversation_id=$room";
            cmd.Prepare();
            void Load(ChatMessage message)
            {
                cmd.Parameters["$after"].Value = message.Id;
                using var row = cmd.ExecuteReader();
                if (row.Read()) ReadMessageDetails(row, message, 0);
            }
            if (latestUser != null) Load(latestUser);
            foreach (var message in recent)
            {
                if (message.ConversationId.Length > 0) continue; // Already read by RankedMessages.
                Load(message);
                message.ModelRoute = "";
            }
        }

        internal IEnumerable<(long Id, string Text)> SearchableText(long after, long before)
        {
            cmd.CommandText = """
                SELECT id,content FROM messages WHERE conversation_id=$room AND id>$after AND id<$before
                AND sender_type<>'system' AND status<>'error' ORDER BY id DESC
                """;
            cmd.Parameters["$after"].Value = after;
            cmd.Parameters["$before"].Value = before;
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) yield return (rows.GetInt64(0), TextAt(rows, 1));
        }

        internal IEnumerable<ChatMessage> RankedMessages(IEnumerable<long> ids)
        {
            cmd.CommandText = $"SELECT {HistoryColumns} FROM messages WHERE id=$after AND conversation_id=$room";
            cmd.Prepare();
            foreach (var id in ids)
            {
                cmd.Parameters["$after"].Value = id;
                using var row = cmd.ExecuteReader();
                if (row.Read()) yield return ReadMessage(row);
            }
        }

        // Skip empty diagnostics in the consumer before limiting the number of excerpts.
        internal IEnumerable<ChatMessage> DigestCandidates(long before, bool? pinned)
        {
            var source = pinned == true ? "context_pins p CROSS JOIN messages m ON m.id=p.message_id" : "messages m";
            var id = pinned == true ? "p.message_id" : "m.id";
            var filter = pinned == false ? "AND m.id NOT IN (SELECT message_id FROM context_pins)" : "";
            cmd.CommandText = $"""
                SELECT m.sender_type,m.sender_name,m.content,m.status FROM {source}
                WHERE m.conversation_id=$room AND {id}>{ClearId} AND {id}<$before
                  AND m.sender_type<>'system' AND m.status<>'streaming' {filter}
                ORDER BY {id} DESC
                """;
            cmd.Parameters["$before"].Value = before;
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) yield return new ChatMessage
            {
                SenderType = rows.GetString(0), SenderName = rows.GetString(1),
                Content = rows.GetString(2), Status = rows.GetString(3)
            };
        }
    }

    private static readonly string ContextWithTrace = ContextQuery(true);
    private static readonly string ContextForPrompt = ContextQuery(false);

    // Gather IDs first so only the selected messages load their text and tool output.
    private static string ContextQuery(bool trace) => $"""
            WITH recent AS (
                SELECT id FROM messages WHERE conversation_id=$room ORDER BY id DESC LIMIT $limit
            ), boundary AS (
                SELECT id,sender_name FROM messages WHERE conversation_id=$room AND {BoundaryFilter}
                ORDER BY id DESC LIMIT 1
            ), selected AS (
                SELECT id FROM recent WHERE id >= IFNULL((SELECT id FROM boundary),0)
                UNION ALL SELECT id FROM boundary WHERE sender_name='{MemoryBoundary.Compact}'
                UNION ALL SELECT p.message_id FROM context_pins p CROSS JOIN messages m ON m.id=p.message_id
                    WHERE m.conversation_id=$room AND p.message_id > IFNULL((SELECT id FROM boundary),0)
            )
            SELECT {MessageColumns(trace)} FROM messages WHERE id IN (SELECT id FROM selected) ORDER BY id
            """;

    internal List<ChatMessage> GetFreshContext(string room, int limit, bool trace) => limit == 0 ? [] :
        Query(trace ? ContextWithTrace : ContextForPrompt, ReadMessage, ("$room", room), ("$limit", limit)).ToList();

    public void SaveDraft(SavedDraft draft)
    {
        if (string.IsNullOrWhiteSpace(draft.Room) || draft.Content is null || draft.Content.Length > 2_000_000)
            throw new InvalidOperationException("草稿无效或超出长度限制。");
        var path = draft.WorkspacePath.TrimEnd('/', '\\');
        if (draft.Content.Length == 0)
        {
            Write("DELETE FROM local_drafts WHERE workspace=$path AND room=$room", ("$path", path), ("$room", draft.Room));
            return;
        }
        Write("""
            INSERT INTO local_drafts(workspace,room,content)
            SELECT workspace,$room,$content FROM project_preferences WHERE workspace=$path AND keep_drafts=1
            AND ($room IN ('home','draft') OR $room LIKE 'draft:%' OR EXISTS (
                SELECT 1 FROM conversations WHERE id=$room AND rtrim(workspace_path,'/\')=$path COLLATE NOCASE))
            ON CONFLICT(workspace,room) DO UPDATE SET content=$content
            """, ("$path", path), ("$room", draft.Room), ("$content", draft.Content));
    }

    public HashSet<long> GetProjectRequirementIds(string room) => ReadPins(room).Requirements;
    public HashSet<long> GetPins(string id) => ReadPins(id).All;

    private (HashSet<long> All, HashSet<long> Requirements) ReadPins(string room)
    {
        using var conn = OpenConnection();
        using var cmd = Command(conn, "", [("$room", room)]);
        return ReadPins(cmd);
    }

    private static (HashSet<long> All, HashSet<long> Requirements) ReadPins(SqliteCommand cmd)
    {
        cmd.CommandText = """
            SELECT p.message_id,p.requirement FROM context_pins p CROSS JOIN messages m ON m.id=p.message_id
            WHERE m.conversation_id=$room
            """;
        var all = new HashSet<long>();
        var requirements = new HashSet<long>();
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var id = rows.GetInt64(0);
            all.Add(id);
            if (rows.GetBoolean(1)) requirements.Add(id);
        }
        return (all, requirements);
    }

    public void SetPin(string id, long messageId, bool pinned, bool requirement = false)
    {
        InTransaction((conn, tx) =>
        {
            using var cmd = Command(conn, "SELECT 1 FROM messages WHERE id=$id AND conversation_id=$room",
                [("$id", messageId), ("$room", id), ("$req", requirement)]);
            cmd.Transaction = tx;
            if (cmd.ExecuteScalar() == null) throw new InvalidOperationException("消息已失效。");
            cmd.CommandText = pinned ? """
                INSERT INTO context_pins(message_id, requirement) VALUES($id, $req)
                ON CONFLICT(message_id) DO UPDATE SET requirement=MAX(requirement, excluded.requirement)
                """ : requirement ? "UPDATE context_pins SET requirement=0 WHERE message_id=$id"
                                 : "DELETE FROM context_pins WHERE message_id=$id";
            cmd.ExecuteNonQuery();
        });
    }
}
