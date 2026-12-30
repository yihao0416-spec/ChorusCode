using System.Text.Json;
using AgentCollab.Server.Models;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Server.Storage;

public sealed partial class AppDatabase
{
    private static void InitializeRuns(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS pending_messages (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT UNIQUE, room TEXT REFERENCES conversations(id) ON DELETE CASCADE,
                payload TEXT NOT NULL, sending INTEGER NOT NULL DEFAULT 0, recovered INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS pending_room ON pending_messages(room,seq);
            UPDATE pending_messages SET id=lower(hex(randomblob(16))) WHERE id IS NULL OR id='';
            UPDATE pending_messages SET sending=0,recovered=1 WHERE sending<>0 OR recovered=0;
            CREATE TABLE IF NOT EXISTS run_progress (
                room TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
                trigger_id INTEGER REFERENCES messages(id) ON DELETE CASCADE, payload TEXT NOT NULL);
            UPDATE run_progress SET payload=json_set(payload,'$.Reason','interrupted')
            WHERE CASE WHEN json_valid(payload) THEN json_extract(payload,'$.Reason') END='running';
            """;
        cmd.ExecuteNonQuery();
    }

    private const string PendingFields = "id,room,payload,recovered";
    private const string PendingQuery = $"SELECT {PendingFields} FROM pending_messages WHERE room=$room AND sending=0 ORDER BY seq";
    private const string ProgressQuery = "SELECT payload FROM run_progress WHERE room=$room";
    // Keep queued drafts available for explicit sending after their original context is gone.
    private const string ResetRunSql = """
        DELETE FROM run_progress WHERE room=$room;
        UPDATE pending_messages SET sending=0,recovered=1 WHERE room=$room;
        """;

    private static QueuedMessageDto ReadPending(SqliteDataReader row)
    {
        var id = row.GetString(0);
        var room = row.GetString(1);
        try
        {
            var item = JsonSerializer.Deserialize<QueuedMessageDto>(row.GetString(2));
            if (item is { Content: not null, Unreadable: false } && item.Id == id && item.ConversationId == room &&
                item.Attachments?.Exists(file => file is null) != true && item.FilePaths?.Exists(path => path is null) != true)
                return item with { Recovered = row.GetBoolean(3), FilePaths = item.FilePaths ?? [], Attachments = item.Attachments ?? [] };
        }
        catch (JsonException) { }
        // Keep the original payload in storage. Only expose the row identity for explicit removal.
        return new(id, room, "待发消息数据损坏，无法发送", [], [], "", Recovered: true, Unreadable: true);
    }

    public List<QueuedMessageDto> GetPendingMessages(string room) =>
        Query(PendingQuery, ReadPending, ("$room", room)).ToList();

    public void AddPendingMessage(QueuedMessageDto item) =>
        Write("INSERT INTO pending_messages(id, room, payload) VALUES($id,$room,$data)",
            ("$id", item.Id), ("$room", item.ConversationId), ("$data", JsonSerializer.Serialize(item)));

    public QueuedMessageDto? TakePendingMessage(string room, string? id, bool discard = false)
    {
        var action = discard ? "DELETE FROM pending_messages" : "UPDATE pending_messages SET sending=1";
        lock (_writeLock)
        {
            var item = Query($"""
                {action} WHERE seq=(SELECT seq FROM pending_messages WHERE room=$room AND sending=0
                    AND (id=$id OR ($id IS NULL AND recovered=0)) ORDER BY seq LIMIT 1) RETURNING {PendingFields}
                """, ReadPending, ("$room", room), ("$id", id)).FirstOrDefault();
            if (discard || item is not { Unreadable: true }) return item;
            ReleasePendingMessage(room, item.Id);
            return null;
        }
    }

    public void ReleasePendingMessage(string room, string? id)
    {
        if (id is null)
            Write("DELETE FROM pending_messages WHERE room=$room AND sending=0", ("$room", room));
        else
            Write("UPDATE pending_messages SET sending=0, recovered=1 WHERE room=$room AND id=$id",
                ("$room", room), ("$id", id));
    }

    public RunProgress? GetRunProgress(string room) => ReadProgress(Scalar(ProgressQuery, ("$room", room)));

    private static RunProgress? ReadProgress(object? payload)
    {
        if (payload is not string json) return null;
        try
        {
            var run = JsonSerializer.Deserialize<RunProgress>(json);
            return run is { TriggerId: > 0, ParentId: > 0, Replied: not null, Stages: not null }
                && run.Stages.All(stage => stage is { Count: > 0 }) ? run : null;
        }
        catch (JsonException) { return null; }
    }

    // A compacted task can resume, but a reset invalidates even a trigger outside the latest page.
    internal ChatMessage? GetRunTrigger(string room, long triggerId, long parentId) =>
        Query($"""
            SELECT {MessageColumns(trace: false, tools: false)} FROM messages
            WHERE id=$trigger AND conversation_id=$room AND sender_type='user'
              AND ($parent=$trigger OR ($parent>$trigger AND EXISTS (
                  SELECT 1 FROM messages WHERE id=$parent AND conversation_id=$room AND sender_type='agent')))
              AND NOT EXISTS (SELECT 1 FROM messages WHERE conversation_id=$room AND id>$trigger
                  AND sender_type='system' AND sender_name='{MemoryBoundary.Clear}')
            """, ReadMessage, ("$room", room), ("$trigger", triggerId), ("$parent", parentId)).FirstOrDefault();

    public void ClearRunProgress(string room) =>
        Write("DELETE FROM run_progress WHERE room=$room", ("$room", room));

    public void SaveRunProgress(string room, RunProgress progress) =>
        Write("INSERT OR REPLACE INTO run_progress(room,trigger_id,payload) VALUES($room,$trigger,$data)",
            ("$room", room), ("$trigger", progress.TriggerId), ("$data", JsonSerializer.Serialize(progress)));
}
