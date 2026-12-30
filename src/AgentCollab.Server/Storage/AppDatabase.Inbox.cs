namespace AgentCollab.Server.Storage;

public sealed partial class AppDatabase
{
    public void SetReadingState(string room, string flag, long value)
    {
        if (flag is not ("pinned" or "archived" or "read" or "position") || value < 0)
            throw new InvalidOperationException("阅读状态无效。");
        var column = flag == "read" ? "last_read" : flag;
        var expression = flag == "read" ? "MAX(last_read,$value)" : "$value";
        Write($"""
            INSERT INTO room_reading(room,{column}) SELECT id,$value FROM conversations WHERE id=$room
            ON CONFLICT(room) DO UPDATE SET {column}={expression}
            """, ("$room", room), ("$value", value));
    }

    public List<object> InboxActivity() => ReadInbox().Activity;

    internal (List<object> Activity, HashSet<string> Rooms) ReadInbox()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.id,m.id,m.status,m.created_at,m.sender_name,t.id,t.conversation_id,t.parent_agent_id,
                   t.title,t.status,t.accepted,t.completed_at,r.pinned,r.archived,r.last_read,r.position,
                   CASE WHEN json_valid(p.payload) THEN json_extract(p.payload,'$.Reason') END
            FROM conversations c
            LEFT JOIN room_reading r ON r.room=c.id
            LEFT JOIN run_progress p ON p.room=c.id
            LEFT JOIN messages m ON m.id=(SELECT MAX(id) FROM messages WHERE conversation_id=c.id AND sender_type='agent' AND status!='streaming')
            LEFT JOIN delegation_tasks t ON t.child_conversation_id=c.id;
            """;
        using var reader = cmd.ExecuteReader();
        var result = new List<object>();
        var rooms = new HashSet<string>(StringComparer.Ordinal);
        string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        while (reader.Read())
        {
            var id = reader.GetString(0);
            rooms.Add(id);
            result.Add(new
            {
                id, messageId = reader.IsDBNull(1) ? 0 : reader.GetInt64(1), status = Text(2),
                createdAt = Text(3), sender = Text(4), taskId = Text(5), parentId = Text(6), title = Text(8),
                review = Text(7) != "arena" && Text(9) == "completed" && !reader.GetBoolean(10),
                failed = Text(9) == "failed" || (Text(5) == null && (Text(16) == "failed" || Text(2) == "error")), completedAt = Text(11),
                pinned = reader.IsDBNull(12) ? 0 : reader.GetInt64(12), archived = reader.IsDBNull(13) ? 0 : reader.GetInt64(13),
                read = reader.IsDBNull(14) ? 0 : reader.GetInt64(14), position = reader.IsDBNull(15) ? 0 : reader.GetInt64(15)
            });
        }
        return (result, rooms);
    }
}
