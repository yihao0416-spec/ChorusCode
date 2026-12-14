using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Storage;

public sealed partial class AppDatabase
{
    private void InitializeRuns()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS pending_messages (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT UNIQUE, room TEXT REFERENCES conversations(id) ON DELETE CASCADE,
                payload TEXT NOT NULL, sending INTEGER NOT NULL DEFAULT 0, recovered INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS pending_room ON pending_messages(room,seq);
            UPDATE pending_messages SET sending=0,recovered=1;
            CREATE TABLE IF NOT EXISTS run_progress (
                room TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
                trigger_id INTEGER REFERENCES messages(id) ON DELETE CASCADE, payload TEXT NOT NULL);
            UPDATE run_progress SET payload=json_set(payload,'$.Reason','interrupted') WHERE json_extract(payload,'$.Reason')='running';
            """;
        cmd.ExecuteNonQuery();
    }

    public List<QueuedMessageDto> GetPendingMessages(string room)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload,recovered FROM pending_messages WHERE room=$room AND sending=0 ORDER BY seq";
        cmd.Parameters.AddWithValue("$room", room);
        using var reader = cmd.ExecuteReader();
        var result = new List<QueuedMessageDto>();
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<QueuedMessageDto>(reader.GetString(0))! with { Recovered = reader.GetBoolean(1) });
        return result;
    }

    public void AddPendingMessage(QueuedMessageDto item)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO pending_messages(id, room, payload) VALUES($id,$room,$data)";
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$room", item.ConversationId);
            cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(item));
            cmd.ExecuteNonQuery();
        }
    }

    public QueuedMessageDto? TakePendingMessage(string room, string? id, bool discard = false)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            var action = discard ? "DELETE FROM pending_messages" : "UPDATE pending_messages SET sending=1";
            cmd.CommandText = $"""
                {action} WHERE seq=(SELECT seq FROM pending_messages WHERE room=$room AND sending=0
                    AND (id=$id OR ($id IS NULL AND recovered=0)) ORDER BY seq LIMIT 1) RETURNING payload;
                """;
            cmd.Parameters.AddWithValue("$room", room);
            cmd.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<QueuedMessageDto>(json) : null;
        }
    }

    public void ReleasePendingMessage(string room, string? id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = id is null ? "DELETE FROM pending_messages WHERE room=$room AND sending=0"
                : "UPDATE pending_messages SET sending=0, recovered=1 WHERE room=$room AND id=$id";
            cmd.Parameters.AddWithValue("$room", room);
            if (id != null) cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public RunProgress? GetRunProgress(string room)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM run_progress WHERE room=$room";
        cmd.Parameters.AddWithValue("$room", room);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<RunProgress>(json) : null;
    }

    public void ClearRunProgress(string room)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM run_progress WHERE room=$room";
            cmd.Parameters.AddWithValue("$room", room);
            cmd.ExecuteNonQuery();
        }
    }

    public void SaveRunProgress(string room, RunProgress progress)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO run_progress(room,trigger_id,payload) VALUES($room,$trigger,$data)";
            cmd.Parameters.AddWithValue("$room", room);
            cmd.Parameters.AddWithValue("$trigger", progress.TriggerId);
            cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(progress));
            cmd.ExecuteNonQuery();
        }
    }
}
