using AgentCollab.Server.Models;

namespace AgentCollab.Server.Storage;

public sealed partial class AppDatabase
{
    private void InitializeUsage()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS conversation_teams (
                room TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
                team_id TEXT NOT NULL, name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS message_usage (
                message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
                provider TEXT NOT NULL, first_ms INTEGER, estimated INTEGER NOT NULL,
                known_cost INTEGER NOT NULL, error TEXT);
            """;
        cmd.ExecuteNonQuery();
    }

    public void RecordUsage(ChatMessage message, AgentConfig agent, long? firstTokenMs, bool estimated, bool costKnown, string? error)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO message_usage VALUES($message,$provider,$first,$estimated,$cost,$error)";
            cmd.Parameters.AddWithValue("$message", message.Id);
            cmd.Parameters.AddWithValue("$provider", $"{agent.Name} · {agent.Driver}");
            cmd.Parameters.AddWithValue("$first", (object?)firstTokenMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$estimated", estimated);
            cmd.Parameters.AddWithValue("$cost", costKnown);
            cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public List<object> UsageBreakdown(string? group, long? messageId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var dimension = group switch
        {
            "project" => "c.workspace_path",
            "team" => "CASE WHEN c.kind='group' THEN COALESCE(t.name,c.title) ELSE '单聊' END",
            "model" => "COALESCE(NULLIF(m.model_used,''),'默认模型')",
            _ => "COALESCE(u.provider, a.name, m.sender_name)"
        };
        var grouping = group == "team" ? "COALESCE('team:' || t.team_id, CASE WHEN c.kind='group' THEN 'room:' || c.id ELSE 'direct' END)" : "1";
        cmd.CommandText = $"""
            SELECT {dimension},count(*),sum(m.duration_ms),sum(m.input_tokens),sum(m.output_tokens),
              sum(m.cost_usd),sum(COALESCE(u.known_cost,m.cost_usd>0)),avg(u.first_ms),sum(COALESCE(u.estimated,1)),
              sum(m.status='error'),max(u.error),max(m.model_used),max(m.status)
            FROM messages m JOIN conversations c ON c.id=m.conversation_id
            LEFT JOIN conversation_teams t ON t.room=c.id
            LEFT JOIN message_usage u ON u.message_id=m.id LEFT JOIN agents a ON a.id=m.sender_agent_id
            WHERE m.sender_type='agent' AND m.status<>'streaming' AND ($id IS NULL OR m.id=$id)
            GROUP BY {grouping} ORDER BY 2 DESC;
            """;
        cmd.Parameters.AddWithValue("$id", (object?)messageId ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var items = new List<object>();
        while (r.Read()) items.Add(new
        {
            name = r.GetString(0), turns = r.GetInt64(1), duration = r.GetInt64(2), input = r.GetInt64(3), output = r.GetInt64(4),
            cost = r.GetDouble(5), known = r.GetInt64(6), firstMs = r.IsDBNull(7) ? (double?)null : r.GetDouble(7),
            estimated = r.GetInt64(8), failures = r.GetInt64(9), error = !messageId.HasValue || r.IsDBNull(10) ? null : r.GetString(10),
            model = r.GetString(11), status = r.GetString(12)
        });
        return items;
    }
}
