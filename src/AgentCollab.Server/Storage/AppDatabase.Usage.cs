using AgentCollab.Server.Models;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Server.Storage;

public sealed partial class AppDatabase
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, UsageReport> _reports = new();

    private static void InitializeUsage(SqliteConnection conn)
    {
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

        EnsureColumns(conn, "history_revisions", ("INTEGER NOT NULL DEFAULT 0", ["usage"]));
        using var tx = conn.BeginTransaction();
        cmd.Transaction = tx;
        var triggers = Rows(cmd, "SELECT name,sql FROM sqlite_schema WHERE type='trigger'",
            r => (Name: r.GetString(0), Sql: r.GetString(1))).ToDictionary(t => t.Name, t => t.Sql);
        void Trigger(string name, string after, string body)
        {
            var ddl = $"CREATE TRIGGER {name} AFTER {after} BEGIN {body} END";
            if (triggers.GetValueOrDefault(name) == ddl) return;
            cmd.CommandText = $"DROP TRIGGER IF EXISTS {name}; {ddl};";
            cmd.ExecuteNonQuery();
        }

        static string Changed(string fields) =>
            string.Join(" OR ", fields.Split(',').Select(f => $"OLD.{f} IS NOT NEW.{f}"));

        // Text edits do not affect billing. Recording latency must not invalidate transfer history.
        const string bump = """
            ON CONFLICT DO UPDATE SET version=version+excluded.version, usage=usage+excluded.usage;
            """;
        const string common = "id,conversation_id,sender_type,sender_name,status,";
        var usage = Changed(common + "sender_agent_id,model_used,duration_ms,input_tokens,output_tokens,cost_usd");
        var history = Changed(common + "content,attachments_json,tool_calls_json,created_at");
        Trigger("history_revision_edit", "UPDATE ON messages", $"""
            INSERT INTO history_revisions SELECT OLD.id >> 7,{history},{usage}
                UNION ALL SELECT NEW.id >> 7,1,1 WHERE (OLD.id >> 7) <> (NEW.id >> 7)
            {bump}
            """);
        Trigger("usage_revision_insert", "INSERT ON message_usage",
            $"INSERT INTO history_revisions VALUES(NEW.message_id >> 7,0,1) {bump}");
        Trigger("usage_revision_delete", "DELETE ON message_usage",
            $"INSERT INTO history_revisions VALUES(OLD.message_id >> 7,0,1) {bump}");
        Trigger("usage_revision_edit", "UPDATE ON message_usage", $"""
            INSERT INTO history_revisions SELECT OLD.message_id >> 7,0,1
                UNION ALL SELECT NEW.message_id >> 7,0,1 WHERE (OLD.message_id >> 7) <> (NEW.message_id >> 7)
            {bump}
            """);

        // Group labels are shared across blocks. Probes that just refresh an unchanged agent are common.
        foreach (var (table, fields) in new[] { ("agents", "id,name"), ("conversation_teams", "room,team_id,name"),
                     ("conversations", "id,workspace_path,kind,title") })
        {
            foreach (var op in new[] { "INSERT", "DELETE", "UPDATE" })
            {
                var condition = op == "UPDATE" ? $"UPDATE OF {fields} ON {table} WHEN {Changed(fields)}" : $"{op} ON {table}";
                Trigger($"usage_{table}_{op}", condition, $"INSERT INTO history_revisions VALUES(-1,0,1) {bump}");
            }
        }

        // The composer reads totals after each turn. Maintain them in the transaction that
        // finalizes, corrects or removes a message, including cascades and history restores.
        const string add = """
            INSERT INTO agent_totals
            SELECT NEW.conversation_id,NEW.sender_agent_id,NEW.sender_name,NEW.sender_color,1,
                   IFNULL(NEW.duration_ms,0),IFNULL(NEW.input_tokens,0),IFNULL(NEW.output_tokens,0),IFNULL(NEW.cost_usd,0)
            WHERE NEW.sender_type='agent' AND NEW.status<>'streaming'
                AND NEW.conversation_id IN (SELECT id FROM conversations)
            ON CONFLICT DO UPDATE SET turns=turns+1, ms=ms+excluded.ms, input=input+excluded.input,
                                      output=output+excluded.output, cost=cost+excluded.cost;
            """;
        const string remove = """
            UPDATE agent_totals SET turns=turns-1, ms=ms-IFNULL(OLD.duration_ms,0),
                input=input-IFNULL(OLD.input_tokens,0), output=output-IFNULL(OLD.output_tokens,0),
                cost=cost-IFNULL(OLD.cost_usd,0)
            WHERE OLD.sender_type='agent' AND OLD.status<>'streaming' AND room=OLD.conversation_id
                AND agent=OLD.sender_agent_id AND name=OLD.sender_name AND color=OLD.sender_color;
            DELETE FROM agent_totals WHERE room=OLD.conversation_id AND agent=OLD.sender_agent_id
                AND name=OLD.sender_name AND color=OLD.sender_color AND turns=0;
            """;
        const string rebuild = $"""
            DROP TRIGGER IF EXISTS history_revision_insert;
            DROP TRIGGER IF EXISTS history_revision_delete;
            DROP TRIGGER IF EXISTS totals_insert;
            DROP TRIGGER IF EXISTS totals_delete;
            DROP TRIGGER IF EXISTS totals_update;
            DROP TABLE IF EXISTS agent_totals;
            CREATE TABLE agent_totals (
                room TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                agent TEXT NOT NULL, name TEXT NOT NULL, color TEXT NOT NULL, turns INTEGER NOT NULL,
                ms INTEGER NOT NULL, input INTEGER NOT NULL, output INTEGER NOT NULL, cost REAL NOT NULL,
                PRIMARY KEY(room,agent,name,color)
            ) WITHOUT ROWID;
            INSERT INTO agent_totals
            SELECT conversation_id,sender_agent_id,sender_name,sender_color,COUNT(*),
                IFNULL(SUM(duration_ms),0),IFNULL(SUM(input_tokens),0),IFNULL(SUM(output_tokens),0),IFNULL(SUM(cost_usd),0)
            FROM messages WHERE sender_type='agent' AND status<>'streaming'
                AND conversation_id IN (SELECT id FROM conversations)
            GROUP BY conversation_id,sender_agent_id,sender_name,sender_color;
            CREATE TRIGGER totals_insert AFTER INSERT ON messages BEGIN
                INSERT INTO history_revisions VALUES(NEW.id >> 7,1,1) {bump}
                {add}
            END;
            CREATE TRIGGER totals_delete AFTER DELETE ON messages BEGIN
                INSERT INTO history_revisions VALUES(OLD.id >> 7,1,1) {bump}
                {remove}
            END;
            CREATE TRIGGER totals_update AFTER UPDATE OF conversation_id,sender_agent_id,sender_name,sender_color,
                sender_type,status,duration_ms,input_tokens,output_tokens,cost_usd ON messages
            WHEN (OLD.sender_type='agent' OR NEW.sender_type='agent') AND
                 (OLD.conversation_id,OLD.sender_agent_id,OLD.sender_name,OLD.sender_color,OLD.sender_type,
                  OLD.status='streaming',OLD.duration_ms,OLD.input_tokens,OLD.output_tokens,OLD.cost_usd) IS NOT
                 (NEW.conversation_id,NEW.sender_agent_id,NEW.sender_name,NEW.sender_color,NEW.sender_type,
                  NEW.status='streaming',NEW.duration_ms,NEW.input_tokens,NEW.output_tokens,NEW.cost_usd)
            BEGIN {remove} {add} END;
            """;
        // SQLite stores each CREATE statement without its final semicolon. Rebuild stale definitions too.
        cmd.CommandText = """
            SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('agent_totals','totals_insert','totals_delete','totals_update')
                AND instr($ddl,sql || ';') > 0
            """;
        cmd.Parameters.AddWithValue("$ddl", rebuild);
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 4)
        {
            cmd.CommandText = rebuild;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void RecordUsage(ChatMessage message, AgentConfig agent, long? firstTokenMs, bool estimated, bool costKnown, string? error)
    {
        try
        {
            Write("""
                INSERT OR REPLACE INTO message_usage(message_id,provider,first_ms,estimated,known_cost,error)
                VALUES($message,$provider,$first,$estimated,$cost,$error)
                """,
                ("$message", message.Id), ("$provider", $"{agent.Name} · {agent.Driver}"), ("$first", firstTokenMs),
                ("$estimated", estimated), ("$cost", costKnown), ("$error", error));
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            // Token counts and cost are committed on the message. Keep delivering the reply if extra metrics fail.
            System.Diagnostics.Trace.TraceWarning("Message {0} usage metadata failed (SQLite {1}).",
                message.Id, ex.SqliteExtendedErrorCode);
        }
    }

    // The latest 128-ID block is usually the only part that changes during a conversation.
    // Keep the older totals separate so a new reply only scans the tail in the same read snapshot.
    private sealed record UsageReport(long Version, long Cutoff, long EarlierVersion,
        Dictionary<string, UsagePart> Earlier, object[] Rows);
    private sealed record UsagePart(string Name, long Turns, long Duration, long Input, long Output,
        double Cost, long Known, double Delay, long Samples, long Estimated, long Failures,
        string? Error, string Model, string Status)
    {
        public UsagePart Merge(UsagePart recent) => new(Name, Turns + recent.Turns, Duration + recent.Duration,
            Input + recent.Input, Output + recent.Output, Cost + recent.Cost, Known + recent.Known,
            Delay + recent.Delay, Samples + recent.Samples, Estimated + recent.Estimated, Failures + recent.Failures,
            null, string.CompareOrdinal(Model, recent.Model) > 0 ? Model : recent.Model,
            string.CompareOrdinal(Status, recent.Status) > 0 ? Status : recent.Status);

        public object Row() => new
        {
            name = Name, turns = Turns, duration = Duration, input = Input, output = Output, cost = Cost, known = Known,
            firstMs = Samples == 0 ? (double?)null : Delay / Samples, estimated = Estimated, failures = Failures,
            error = Error, model = Model, status = Status
        };
    }

    public List<object> UsageBreakdown(string? group, long? messageId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        using var tx = messageId.HasValue ? null : conn.BeginTransaction(deferred: true);
        cmd.Transaction = tx;
        if (group is not ("project" or "team" or "model")) group = "agent";
        var dimension = group switch
        {
            "project" => "c.workspace_path",
            "team" => "CASE WHEN c.kind='group' THEN COALESCE(t.name,c.title) ELSE '单聊' END",
            "model" => "COALESCE(NULLIF(m.model_used,''),'默认模型')",
            _ => "COALESCE(u.provider, a.name, m.sender_name)"
        };
        var key = group == "team"
            ? "COALESCE('team:' || t.team_id, CASE WHEN c.kind='group' THEN 'room:' || c.id ELSE 'direct' END)"
            : dimension;

        void Read(Dictionary<string, UsagePart> totals, string range)
        {
            cmd.CommandText = $"""
                SELECT {key},{dimension},count(*),sum(m.duration_ms),sum(m.input_tokens),sum(m.output_tokens),
                  sum(m.cost_usd),sum(COALESCE(u.known_cost,m.cost_usd>0)),total(u.first_ms),count(u.first_ms),
                  sum(COALESCE(u.estimated,1)),sum(m.status='error'),{(messageId.HasValue ? "u.error" : "NULL")},
                  max(m.model_used),max(m.status)
                FROM messages m JOIN conversations c ON c.id=m.conversation_id
                {(group == "team" ? "LEFT JOIN conversation_teams t ON t.room=c.id" : "")}
                {(group == "agent" ? "LEFT JOIN agents a ON a.id=m.sender_agent_id" : "")}
                LEFT JOIN message_usage u ON u.message_id=m.id
                WHERE m.sender_type='agent' AND m.status<>'streaming' AND {range}
                GROUP BY 1;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetString(0);
                var part = new UsagePart(r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
                    r.GetDouble(6), r.GetInt64(7), r.GetDouble(8), r.GetInt64(9), r.GetInt64(10), r.GetInt64(11),
                    r.IsDBNull(12) ? null : r.GetString(12), r.GetString(13), r.GetString(14));
                totals[id] = totals.TryGetValue(id, out var previous) ? previous.Merge(part) : part;
            }
        }

        if (messageId.HasValue)
        {
            var single = new Dictionary<string, UsagePart>();
            cmd.Parameters.AddWithValue("$id", messageId.Value);
            Read(single, "m.id=$id");
            return single.Values.Select(x => x.Row()).ToList();
        }

        cmd.CommandText = """
            WITH head AS (SELECT IFNULL(MAX(id),0) >> 7 AS bucket FROM messages)
            SELECT head.bucket << 7, IFNULL(SUM(r.usage),0),
                   IFNULL(SUM(r.usage) FILTER (WHERE r.bucket < head.bucket),0)
            FROM head LEFT JOIN history_revisions r ON 1
            """;
        long cutoff, version, earlierVersion;
        using (var row = cmd.ExecuteReader())
        {
            row.Read();
            (cutoff, version, earlierVersion) = (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2));
        }
        _reports.TryGetValue(group, out var cached);
        if (cached?.Version == version) return [.. cached.Rows];

        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        var earlier = cached?.Cutoff == cutoff && cached.EarlierVersion == earlierVersion ? cached.Earlier : null;
        if (earlier == null)
        {
            earlier = new();
            if (cutoff > 0) Read(earlier, "m.id < $cutoff");
        }
        var totals = new Dictionary<string, UsagePart>(earlier);
        Read(totals, "m.id >= $cutoff");
        var items = totals.Values.OrderByDescending(x => x.Turns).Select(x => x.Row()).ToList();
        if (items.Count <= 1024) _reports[group] = new(version, cutoff, earlierVersion, earlier, items.ToArray());
        return items;
    }
}
