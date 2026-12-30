using System.Text.Json;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Server.Storage;

/// <summary>
/// Thread-safe SQLite persistence store for agents, conversations, group members, messages, and delegated tasks.
/// </summary>
public sealed partial class AppDatabase
{
    private readonly string _connectionString;
    private readonly AgentSecrets _secrets;
    private readonly Lock _writeLock = new();

    public string DbPath { get; }

    public AppDatabase(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        DbPath = Path.Combine(dataDirectory, "agent-collab.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // WAL readers need independent page caches so a history cursor cannot block a writer.
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true
        }.ToString();

        _secrets = new AgentSecrets(dataDirectory);
        InitializeSchema();
    }

    internal void ClearConnectionPool()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            conn.Open();
            // Apply both settings without constructing managed commands/readers on each checkout.
            var rc = SQLitePCL.raw.sqlite3_exec(conn.Handle, "PRAGMA busy_timeout=5000;PRAGMA mmap_size=67108864;");
            SqliteException.ThrowExceptionForRC(rc, conn.Handle);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private void InitializeSchema()
    {
        lock (_writeLock)
        {
            var creating = !File.Exists(DbPath);
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (creating)
            {
                // Fit typical chat and tool records on fewer pages. Choose once, before enabling WAL.
                cmd.CommandText = "PRAGMA page_size=16384";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS agents (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    handle TEXT NOT NULL,
                    driver TEXT NOT NULL,
                    command_path TEXT NOT NULL DEFAULT '',
                    command_args_json TEXT NOT NULL DEFAULT '[]',
                    default_model TEXT NOT NULL DEFAULT '',
                    permission_mode TEXT NOT NULL DEFAULT 'default',
                    color TEXT NOT NULL DEFAULT '#60A5FA',
                    enabled INTEGER NOT NULL DEFAULT 1,
                    installed INTEGER NOT NULL DEFAULT 0,
                    version TEXT NOT NULL DEFAULT '',
                    status_message TEXT NOT NULL DEFAULT '',
                    is_custom INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS conversations (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    group_mode TEXT NOT NULL DEFAULT 'mention',
                    max_auto_hops INTEGER NOT NULL DEFAULT 3,
                    require_stage_approval INTEGER NOT NULL DEFAULT 0,
                    workspace_path TEXT NOT NULL DEFAULT '',
                    worktree_path TEXT NOT NULL DEFAULT '',
                    branch_name TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS conversation_members (
                    id TEXT PRIMARY KEY,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    agent_id TEXT NOT NULL REFERENCES agents(id) ON DELETE CASCADE,
                    role_prompt TEXT NOT NULL DEFAULT '',
                    is_moderator INTEGER NOT NULL DEFAULT 0,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    provider_session_id TEXT NOT NULL DEFAULT '',
                    last_seen_message_id INTEGER NOT NULL DEFAULT 0,
                    worktree_path TEXT NOT NULL DEFAULT '',
                    model_override TEXT NOT NULL DEFAULT '',
                    reasoning_effort_override TEXT NOT NULL DEFAULT '',
                    display_name TEXT NOT NULL DEFAULT '',
                    member_handle TEXT NOT NULL DEFAULT '',
                    role_key TEXT NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS idx_members_conv_id ON conversation_members(conversation_id);

                CREATE TABLE IF NOT EXISTS messages (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    sender_type TEXT NOT NULL,
                    sender_agent_id TEXT NOT NULL DEFAULT '',
                    sender_member_id TEXT NOT NULL DEFAULT '',
                    sender_name TEXT NOT NULL DEFAULT '',
                    sender_color TEXT NOT NULL DEFAULT '#3B82F6',
                    content TEXT NOT NULL DEFAULT '',
                    thinking TEXT NOT NULL DEFAULT '',
                    tool_calls_json TEXT NOT NULL DEFAULT '[]',
                    status TEXT NOT NULL DEFAULT 'completed',
                    hop_depth INTEGER NOT NULL DEFAULT 0,
                    parent_message_id INTEGER NULL,
                    created_at TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_messages_conv_id ON messages(conversation_id, id);
                CREATE INDEX IF NOT EXISTS idx_messages_streaming ON messages(id) WHERE status='streaming';

                CREATE TABLE IF NOT EXISTS delegation_tasks (
                    id TEXT PRIMARY KEY,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    parent_agent_id TEXT NOT NULL DEFAULT '',
                    target_agent_id TEXT NOT NULL REFERENCES agents(id) ON DELETE CASCADE,
                    title TEXT NOT NULL,
                    prompt TEXT NOT NULL,
                    use_worktree INTEGER NOT NULL DEFAULT 0,
                    working_directory TEXT NOT NULL DEFAULT '',
                    branch_name TEXT NOT NULL DEFAULT '',
                    status TEXT NOT NULL DEFAULT 'queued',
                    result_summary TEXT NOT NULL DEFAULT '',
                    child_conversation_id TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    completed_at TEXT NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS idx_tasks_conv_id ON delegation_tasks(conversation_id);

                CREATE TABLE IF NOT EXISTS app_settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS checkpoints (
                    id TEXT PRIMARY KEY,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    message_id INTEGER NOT NULL,
                    git_ref TEXT NOT NULL DEFAULT '',
                    head_sha TEXT NOT NULL DEFAULT '',
                    working_directory TEXT NOT NULL DEFAULT '',
                    summary TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_checkpoints_conv_id ON checkpoints(conversation_id, message_id);

                CREATE TABLE IF NOT EXISTS arena_runs (
                    id TEXT PRIMARY KEY,
                    conversation_id TEXT NOT NULL DEFAULT '',
                    title TEXT NOT NULL,
                    prompt TEXT NOT NULL,
                    workspace_path TEXT NOT NULL,
                    task_a_id TEXT NOT NULL,
                    task_b_id TEXT NOT NULL,
                    agent_a_id TEXT NOT NULL,
                    agent_b_id TEXT NOT NULL,
                    agent_a_name TEXT NOT NULL,
                    agent_b_name TEXT NOT NULL,
                    branch_a TEXT NOT NULL DEFAULT '',
                    branch_b TEXT NOT NULL DEFAULT '',
                    worktree_a TEXT NOT NULL DEFAULT '',
                    worktree_b TEXT NOT NULL DEFAULT '',
                    status TEXT NOT NULL DEFAULT 'running',
                    winner_branch TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS prompt_recipes (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    category TEXT NOT NULL DEFAULT '通用',
                    content TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS custom_presets (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL DEFAULT '',
                    group_mode TEXT NOT NULL DEFAULT 'mention',
                    use_worktree INTEGER NOT NULL DEFAULT 0,
                    roles_json TEXT NOT NULL DEFAULT '[]',
                    require_stage_approval INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS thinking_translations (
                    cache_key TEXT PRIMARY KEY,
                    translated TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_translation_age ON thinking_translations(created_at);
                """;
            cmd.ExecuteNonQuery();

            EnsureColumns(conn, "messages",
                ("TEXT NOT NULL DEFAULT '[]'", ["attachments_json", "blocks_json"]),
                ("TEXT NOT NULL DEFAULT ''", ["model_used", "model_route", "sender_member_id"]),
                ("INTEGER NOT NULL DEFAULT 0", ["duration_ms", "input_tokens", "output_tokens"]),
                ("REAL NOT NULL DEFAULT 0", ["cost_usd"]));
            EnsureColumns(conn, "agents",
                ("TEXT NOT NULL DEFAULT 'unknown'", ["auth_status"]),
                ("TEXT NOT NULL DEFAULT ''", ["auth_summary", "custom_base_url", "custom_api_key",
                    "cli_default_model", "model_discovery_status", "protocol"]),
                ("TEXT NOT NULL DEFAULT '{}'", ["env_vars_json"]),
                ("TEXT NOT NULL DEFAULT '[]'", ["available_models_json"]));
            EnsureColumns(conn, "delegation_tasks",
                ("TEXT NOT NULL DEFAULT '[]'", ["dependencies"]),
                ("INTEGER NOT NULL DEFAULT 0", ["accepted"]),
                ("TEXT NOT NULL DEFAULT ''", ["previous_result"]));
            EnsureColumns(conn, "conversation_members", ("TEXT NOT NULL DEFAULT ''",
                ["model_override", "reasoning_effort_override", "display_name", "member_handle", "role_key"]));
            EnsureColumns(conn, "custom_presets",
                ("INTEGER NOT NULL DEFAULT 3", ["max_auto_hops"]),
                ("INTEGER NOT NULL DEFAULT 0", ["require_stage_approval"]));
            EnsureColumns(conn, "conversations", ("INTEGER NOT NULL DEFAULT 0", ["require_stage_approval"]));
            MigrateDropConversationMembersUniqueConstraint(conn);
            MigrateCustomPresetIds(conn);
            MigrateFullStackPreset(conn);
            _secrets.Migrate(conn);
            InitializeWorkspacePreferences(conn);
            InitializeRuns(conn);
            InitializeUsage(conn);
            InitializeSwitching(conn);
            cmd.CommandText = """
                UPDATE messages SET status = 'cancelled', content = CASE WHEN content = '' THEN '应用关闭时回复已中断，可重试。' ELSE content END
                WHERE status = 'streaming';
                UPDATE delegation_tasks SET status = 'cancelled', result_summary = '应用关闭时任务已中断。', completed_at = datetime('now')
                WHERE status IN ('queued', 'running');
                """;
            cmd.ExecuteNonQuery();
        }
    }

    private static void MigrateDropConversationMembersUniqueConstraint(SqliteConnection conn)
    {
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'conversation_members';";
        var ddl = check.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(ddl) || !ddl.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            return;

        using (var offCmd = conn.CreateCommand())
        {
            offCmd.CommandText = "PRAGMA foreign_keys = OFF;";
            offCmd.ExecuteNonQuery();
        }
        try
        {
            using var tx = conn.BeginTransaction();
            using var migrate = conn.CreateCommand();
            migrate.Transaction = tx;
            migrate.CommandText = """
                CREATE TABLE conversation_members_new (
                    id TEXT PRIMARY KEY,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    agent_id TEXT NOT NULL REFERENCES agents(id) ON DELETE CASCADE,
                    role_prompt TEXT NOT NULL DEFAULT '',
                    is_moderator INTEGER NOT NULL DEFAULT 0,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    provider_session_id TEXT NOT NULL DEFAULT '',
                    last_seen_message_id INTEGER NOT NULL DEFAULT 0,
                    worktree_path TEXT NOT NULL DEFAULT '',
                    model_override TEXT NOT NULL DEFAULT '',
                    reasoning_effort_override TEXT NOT NULL DEFAULT '',
                    display_name TEXT NOT NULL DEFAULT '',
                    member_handle TEXT NOT NULL DEFAULT '',
                    role_key TEXT NOT NULL DEFAULT ''
                );

                INSERT INTO conversation_members_new (
                    id, conversation_id, agent_id, role_prompt, is_moderator, sort_order,
                    provider_session_id, last_seen_message_id, worktree_path, model_override,
                    reasoning_effort_override, display_name, member_handle, role_key
                )
                SELECT id, conversation_id, agent_id, role_prompt, is_moderator, sort_order,
                       provider_session_id, last_seen_message_id, worktree_path, model_override,
                       reasoning_effort_override, display_name, member_handle, role_key
                FROM conversation_members;

                DROP TABLE conversation_members;
                ALTER TABLE conversation_members_new RENAME TO conversation_members;
                CREATE INDEX IF NOT EXISTS idx_members_conv_id ON conversation_members(conversation_id);
                """;
            migrate.ExecuteNonQuery();
            tx.Commit();
        }
        finally
        {
            using var onCmd = conn.CreateCommand();
            onCmd.CommandText = "PRAGMA foreign_keys = ON;";
            onCmd.ExecuteNonQuery();
        }
    }

    private static void EnsureColumns(SqliteConnection conn, string table,
        params (string Definition, string[] Columns)[] groups)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({table})";
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) existing.Add(rows.GetString(1));
        foreach (var (definition, columns) in groups)
        {
            foreach (var name in columns.Where(name => !existing.Contains(name)))
            {
                cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {name} {definition}";
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    private static void MigrateCustomPresetIds(SqliteConnection conn)
    {
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = 'ux_custom_presets_id_nocase';";
        if (check.ExecuteScalar() is not null) return;

        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM custom_presets
            WHERE EXISTS (
                SELECT 1 FROM custom_presets AS preferred
                WHERE preferred.id = custom_presets.id COLLATE NOCASE
                  AND (preferred.created_at > custom_presets.created_at
                       OR (preferred.created_at = custom_presets.created_at AND preferred.rowid > custom_presets.rowid))
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_custom_presets_id_nocase
                ON custom_presets(id COLLATE NOCASE);
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static SqliteCommand Command(SqliteConnection conn, string sql, (string Name, object? Value)[] parameters)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private IEnumerable<T> Query<T>(string sql, Func<SqliteDataReader, T> read,
        params (string Name, object? Value)[] parameters)
    {
        using var conn = OpenConnection();
        using var cmd = Command(conn, sql, parameters);
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) yield return read(rows);
    }

    private object? Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        using var conn = OpenConnection();
        using var cmd = Command(conn, sql, parameters);
        return cmd.ExecuteScalar();
    }

    private int Write(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = Command(conn, sql, parameters);
            return cmd.ExecuteNonQuery();
        }
    }

    private T InTransaction<T>(Func<SqliteConnection, SqliteTransaction, T> write)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var result = write(conn, tx);
            tx.Commit();
            return result;
        }
    }

    private void InTransaction(Action<SqliteConnection, SqliteTransaction> write) =>
        InTransaction((conn, tx) =>
        {
            write(conn, tx);
            return true;
        });

    private void WriteBatch(string sql, params (string Name, object? Value)[] parameters) =>
        InTransaction((conn, tx) =>
        {
            using var cmd = Command(conn, sql, parameters);
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        });

    // ---- Agents ----

    private const string AgentQuery = """
        SELECT id, name, handle, driver, command_path, command_args_json, default_model,
               permission_mode, color, enabled, installed, version, status_message, is_custom,
               auth_status, auth_summary, custom_base_url, custom_api_key, env_vars_json,
               cli_default_model, available_models_json, model_discovery_status, protocol
        FROM agents
        """;

    public List<AgentConfig> GetAgents() =>
        Query(AgentQuery + " ORDER BY is_custom, name", ReadAgent).ToList();

    internal Dictionary<string, (string Name, string Handle, AgentDriverType Driver)> MemberDirectory() =>
        Query("SELECT id,name,handle,driver FROM agents", r =>
            (Id: r.GetString(0), Name: r.GetString(1), Handle: r.GetString(2),
             Driver: Enum.TryParse<AgentDriverType>(r.GetString(3), true, out var driver) ? driver : default))
        .ToDictionary(a => a.Id, a => (a.Name, a.Handle, a.Driver), StringComparer.Ordinal);

    public AgentConfig? GetAgent(string id) =>
        Query(AgentQuery + " WHERE id=$id", ReadAgent, ("$id", id)).FirstOrDefault();

    public void UpsertAgent(AgentConfig agent) =>
        InTransaction((conn, tx) => UpsertAgent(conn, tx, agent, ReadAgent(conn, tx, agent.Id)));

    internal AgentConfig? EditAgent(string id, bool create, Action<AgentConfig> edit) =>
        InTransaction((conn, tx) =>
        {
            var agent = ReadAgent(conn, tx, id);
            if (create != (agent is null)) return null;
            var next = agent?.Clone() ?? new AgentConfig { Id = id, IsCustom = true, Color = "#FBBF24" };
            edit(next);
            UpsertAgent(conn, tx, next, agent);
            return next;
        });

    private static bool MatchesRelay(AgentConfig? saved, AgentConfig tested) =>
        saved is { Driver: AgentDriverType.OpenAiCompatible } && saved.Driver == tested.Driver &&
        saved.CustomBaseUrl == tested.CustomBaseUrl &&
        saved.CustomApiKey == tested.CustomApiKey && saved.DefaultModel == tested.DefaultModel &&
        (saved.DefaultModel.Length != 0 || saved.CliDefaultModel == tested.CliDefaultModel) &&
        ModelProviderProtocols.Normalize(saved.Protocol) == ModelProviderProtocols.Normalize(tested.Protocol);

    private void UpsertAgent(SqliteConnection conn, SqliteTransaction tx, AgentConfig agent, AgentConfig? previous)
    {
        // Compare before Protect: a fresh ciphertext is produced even for an unchanged key.
        if (previous?.Driver == AgentDriverType.OpenAiCompatible && !MatchesRelay(previous, agent))
        {
            using var invalidate = Command(conn, "DELETE FROM relay_checks WHERE agent_id=$id", [("$id", agent.Id)]);
            invalidate.Transaction = tx;
            invalidate.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO agents (
                id, name, handle, driver, command_path, command_args_json, default_model,
                permission_mode, color, enabled, installed, version, status_message, is_custom,
                auth_status, auth_summary, custom_base_url, custom_api_key, env_vars_json,
                cli_default_model, available_models_json, model_discovery_status, protocol
            ) VALUES (
                $id, $name, $handle, $driver, $commandPath, $commandArgsJson, $defaultModel,
                $permissionMode, $color, $enabled, $installed, $version, $statusMessage, $isCustom,
                $authStatus, $authSummary, $customBaseUrl, $customApiKey, $envVarsJson,
                $cliDefaultModel, $availableModelsJson, $modelDiscoveryStatus, $protocol
            )
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                handle = excluded.handle,
                driver = excluded.driver,
                command_path = excluded.command_path,
                command_args_json = excluded.command_args_json,
                default_model = excluded.default_model,
                permission_mode = excluded.permission_mode,
                color = excluded.color,
                enabled = excluded.enabled,
                installed = excluded.installed,
                version = excluded.version,
                status_message = excluded.status_message,
                is_custom = excluded.is_custom,
                auth_status = excluded.auth_status,
                auth_summary = excluded.auth_summary,
                custom_base_url = excluded.custom_base_url,
                custom_api_key = excluded.custom_api_key,
                env_vars_json = excluded.env_vars_json,
                cli_default_model = excluded.cli_default_model,
                available_models_json = excluded.available_models_json,
                model_discovery_status = excluded.model_discovery_status,
                protocol = excluded.protocol;
            """;
        cmd.Parameters.AddWithValue("$id", agent.Id);
        cmd.Parameters.AddWithValue("$name", agent.Name);
        cmd.Parameters.AddWithValue("$handle", agent.Handle);
        cmd.Parameters.AddWithValue("$driver", agent.Driver.ToString());
        cmd.Parameters.AddWithValue("$commandPath", agent.CommandPath);
        cmd.Parameters.AddWithValue("$commandArgsJson", JsonSerializer.Serialize(agent.CommandArgs));
        cmd.Parameters.AddWithValue("$defaultModel", agent.DefaultModel);
        cmd.Parameters.AddWithValue("$permissionMode", agent.PermissionMode);
        cmd.Parameters.AddWithValue("$color", agent.Color);
        cmd.Parameters.AddWithValue("$enabled", agent.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$installed", agent.Installed ? 1 : 0);
        cmd.Parameters.AddWithValue("$version", agent.Version);
        cmd.Parameters.AddWithValue("$statusMessage", agent.StatusMessage);
        cmd.Parameters.AddWithValue("$isCustom", agent.IsCustom ? 1 : 0);
        cmd.Parameters.AddWithValue("$authStatus", agent.AuthStatus ?? "unknown");
        cmd.Parameters.AddWithValue("$authSummary", agent.AuthSummary ?? string.Empty);
        cmd.Parameters.AddWithValue("$customBaseUrl", agent.CustomBaseUrl ?? string.Empty);
        cmd.Parameters.AddWithValue("$customApiKey", _secrets.Protect(agent.CustomApiKey ?? string.Empty));
        cmd.Parameters.AddWithValue("$envVarsJson", agent.EnvVars is { Count: > 0 } ? _secrets.Protect(JsonSerializer.Serialize(agent.EnvVars)) : "{}");
        cmd.Parameters.AddWithValue("$cliDefaultModel", agent.CliDefaultModel ?? string.Empty);
        cmd.Parameters.AddWithValue("$availableModelsJson", JsonSerializer.Serialize(agent.AvailableModels ?? []));
        cmd.Parameters.AddWithValue("$modelDiscoveryStatus", agent.ModelDiscoveryStatus ?? string.Empty);
        cmd.Parameters.AddWithValue("$protocol", agent.Protocol ?? string.Empty);
        cmd.ExecuteNonQuery();
    }

    private AgentConfig? ReadAgent(SqliteConnection conn, SqliteTransaction tx, string id)
    {
        using var cmd = Command(conn, AgentQuery + " WHERE id=$id", [("$id", id)]);
        cmd.Transaction = tx;
        using var row = cmd.ExecuteReader();
        return row.Read() ? ReadAgent(row) : null;
    }

    public bool SaveAgentProbe(AgentConfig result, AgentConfig? original)
    {
        return InTransaction((conn, tx) =>
        {
            var current = ReadAgent(conn, tx, result.Id);
            if ((current is null) != (original is null)) return false;
            if (current is not null && original is not null &&
                (current.Driver != original.Driver || current.CommandPath != original.CommandPath ||
                 !current.CommandArgs.SequenceEqual(original.CommandArgs) || current.CustomApiKey != original.CustomApiKey ||
                 current.CustomBaseUrl != original.CustomBaseUrl || current.Protocol != original.Protocol ||
                 current.DefaultModel != original.DefaultModel ||
                 !current.EnvVars.OrderBy(k => k.Key).SequenceEqual(original.EnvVars.OrderBy(k => k.Key))))
                return false;
            if (current is not null)
            {
                result.Enabled = current.Enabled;
                result.Name = current.Name;
                result.Handle = current.Handle;
                result.PermissionMode = current.PermissionMode;
                result.Color = current.Color;
                result.Protocol = current.Protocol;
            }
            UpsertAgent(conn, tx, result, current);
            return true;
        });
    }

    public bool DeleteAgent(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM agents
                WHERE id = $id
                  AND is_custom <> 0
                  AND NOT EXISTS (SELECT 1 FROM conversation_members WHERE agent_id = $id)
                  AND NOT EXISTS (SELECT 1 FROM delegation_tasks WHERE target_agent_id = $id OR parent_agent_id = $id);
                """;
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() > 0) return true;

            using var check = conn.CreateCommand();
            check.CommandText = "SELECT is_custom FROM agents WHERE id = $id;";
            check.Parameters.AddWithValue("$id", id);
            var result = check.ExecuteScalar();
            if (result is null) return false;
            if (Convert.ToInt32(result) == 0)
                throw new InvalidOperationException("Built-in agents cannot be deleted.");
            throw new InvalidOperationException("An agent referenced by a conversation member or delegation task cannot be deleted.");
        }
    }

    private static T ReadCollection<T>(string json, JsonSerializerOptions? options = null) where T : class, new()
    {
        try { return JsonSerializer.Deserialize<T>(json, options) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private AgentConfig ReadAgent(SqliteDataReader r)
    {
        var availableModels = ReadCollection<List<AgentModelOption>>(r.GetString(20));
        availableModels.RemoveAll(m => string.IsNullOrWhiteSpace(m?.Id));
        _ = Enum.TryParse<AgentDriverType>(r.GetString(3), ignoreCase: true, out var driver);
        var agent = new AgentConfig
        {
            Id = r.GetString(0),
            Name = r.GetString(1),
            Handle = r.GetString(2),
            Driver = driver,
            CommandPath = r.GetString(4),
            CommandArgs = ReadCollection<List<string>>(r.GetString(5)),
            DefaultModel = r.GetString(6),
            PermissionMode = r.GetString(7),
            Color = r.GetString(8),
            Enabled = r.GetInt32(9) != 0,
            Installed = r.GetInt32(10) != 0,
            Version = r.GetString(11),
            StatusMessage = r.GetString(12),
            IsCustom = r.GetInt32(13) != 0,
            AuthStatus = r.GetString(14),
            AuthSummary = r.GetString(15),
            CustomBaseUrl = r.GetString(16),
            CustomApiKey = _secrets.Read(r.GetString(17)),
            EnvVars = ReadCollection<Dictionary<string, string>>(_secrets.Read(r.GetString(18))),
            CliDefaultModel = r.GetString(19),
            AvailableModels = availableModels,
            ModelDiscoveryStatus = r.GetString(21),
            Protocol = r.GetString(22)
        };
        AgentCollab.Server.Drivers.CliCatalog.Enrich(agent);
        return agent;
    }

    // ---- Conversations ----

    private const string ConversationQuery = """
        SELECT id, title, kind, group_mode, max_auto_hops, workspace_path, worktree_path, branch_name,
               created_at, updated_at, require_stage_approval
        FROM conversations
        """;

    private const string AllConversations = ConversationQuery + " ORDER BY updated_at DESC";
    public List<Conversation> GetConversations() => Query(AllConversations, ReadConversation).ToList();

    internal (List<Conversation> Rooms, ILookup<string, ConversationMember> Members) ReadSidebar() =>
        ReadSnapshot(null, cmd => (Rows(cmd, AllConversations, ReadConversation),
            Rows(cmd, MemberQuery + MemberOrder, ReadMember).ToLookup(m => m.ConversationId)));

    public Conversation? GetConversation(string id) =>
        Query(ConversationQuery + " WHERE id=$id", ReadConversation, ("$id", id)).FirstOrDefault();

    public void InsertConversation(Conversation conv)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            InsertConversationNoLock(conn, conv);
        }
    }

    public void InsertConversationWithMembers(Conversation conv, IReadOnlyList<ConversationMember> members, TeamPreset? team = null)
    {
        InTransaction((conn, tx) =>
        {
            InsertConversationNoLock(conn, conv, tx);
            if (team != null)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO conversation_teams(room,team_id,name) VALUES($room,$team,$name)";
                cmd.Parameters.AddWithValue("$room", conv.Id);
                cmd.Parameters.AddWithValue("$team", team.Id);
                cmd.Parameters.AddWithValue("$name", team.Name);
                cmd.ExecuteNonQuery();
            }
            foreach (var member in members)
                UpsertMemberNoLock(conn, member, tx);
            SaveAppSettingsNoLock(conn,
                ReadAppSettings(conn, tx).WithRecordedWorkspace(conv.WorkspacePath), tx);
        });
    }

    internal void ForkConversation(Conversation source, Conversation fork, long? throughId)
    {
        InTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$source", source.Id);
            cmd.Parameters.AddWithValue("$fork", fork.Id);
            cmd.Parameters.AddWithValue("$last", throughId ?? long.MaxValue);
            cmd.Parameters.AddWithValue("$now", fork.CreatedAt);
            cmd.Parameters.AddWithValue("$note", $"已从「{source.Title}」分叉出独立会话，可以继续从此处尝试不同方案。");
            cmd.CommandText = "SELECT 1 FROM conversations WHERE id=$source";
            if (cmd.ExecuteScalar() is null) throw new InvalidOperationException("源会话不存在。");
            InsertConversationNoLock(conn, fork, tx);

            // Allocate fresh identities in this transaction. Message IDs may be interleaved with other rooms.
            // Provider sessions, live progress and billable usage belong only to the source room.
            cmd.CommandText = """
                INSERT INTO room_permissions SELECT $fork,permission FROM room_permissions WHERE room=$source;
                INSERT INTO conversation_teams SELECT $fork,team_id,name FROM conversation_teams WHERE room=$source;
                CREATE TEMP TABLE fork_roles AS
                    SELECT id,'mem_' || lower(hex(randomblob(6))) AS next_id FROM conversation_members WHERE conversation_id=$source;
                INSERT INTO conversation_members(id,conversation_id,agent_id,role_prompt,is_moderator,sort_order,
                    model_override,reasoning_effort_override,display_name,member_handle,role_key)
                SELECT r.next_id,$fork,m.agent_id,m.role_prompt,m.is_moderator,m.sort_order,
                    m.model_override,m.reasoning_effort_override,m.display_name,m.member_handle,m.role_key
                FROM fork_roles r JOIN conversation_members m ON m.id=r.id;

                CREATE TEMP TABLE fork_messages(id INTEGER PRIMARY KEY, next_id INTEGER NOT NULL);
                INSERT INTO fork_messages
                    SELECT id,MAX(IFNULL((SELECT seq FROM sqlite_sequence WHERE name='messages'),0),
                                  IFNULL((SELECT MAX(id) FROM messages),0)) + ROW_NUMBER() OVER (ORDER BY id)
                    FROM messages WHERE conversation_id=$source AND id<=$last;
                INSERT INTO messages(id,conversation_id,sender_type,sender_agent_id,sender_member_id,sender_name,sender_color,
                    content,thinking,tool_calls_json,blocks_json,attachments_json,status,hop_depth,parent_message_id,created_at,model_used,model_route)
                SELECT f.next_id,$fork,m.sender_type,m.sender_agent_id,IFNULL(r.next_id,''),m.sender_name,m.sender_color,
                    m.content,m.thinking,m.tool_calls_json,m.blocks_json,m.attachments_json,m.status,m.hop_depth,parent.next_id,
                    m.created_at,m.model_used,m.model_route
                FROM fork_messages f CROSS JOIN messages m ON m.id=f.id
                LEFT JOIN fork_roles r ON r.id=m.sender_member_id
                LEFT JOIN fork_messages parent ON parent.id=m.parent_message_id
                ORDER BY f.id;
                INSERT INTO context_pins(message_id,requirement)
                    SELECT f.next_id,p.requirement FROM context_pins p JOIN fork_messages f ON f.id=p.message_id;
                DROP TABLE fork_messages;
                DROP TABLE fork_roles;
                INSERT INTO messages(conversation_id,sender_type,sender_name,sender_color,content,created_at)
                    VALUES($fork,'system','会话分支','#818CF8',$note,$now);
                """;
            cmd.ExecuteNonQuery();
        });
    }

    private static (string Name, object? Value)[] ConversationParameters(Conversation conv) =>
    [
        ("$id", conv.Id), ("$title", conv.Title), ("$groupMode", conv.GroupMode),
        ("$maxAutoHops", conv.MaxAutoHops), ("$requireStageApproval", conv.RequireStageApproval),
        ("$workspacePath", conv.WorkspacePath), ("$worktreePath", conv.WorktreePath),
        ("$branchName", conv.BranchName), ("$updatedAt", conv.UpdatedAt)
    ];

    private static void InsertConversationNoLock(SqliteConnection conn, Conversation conv, SqliteTransaction? transaction = null)
    {
        using var cmd = Command(conn, """
            INSERT INTO conversations (
                id, title, kind, group_mode, max_auto_hops, require_stage_approval,
                workspace_path, worktree_path, branch_name, created_at, updated_at
            ) VALUES (
                $id, $title, $kind, $groupMode, $maxAutoHops, $requireStageApproval,
                $workspacePath, $worktreePath, $branchName, $createdAt, $updatedAt
            )
            """, ConversationParameters(conv));
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$kind", conv.Kind);
        cmd.Parameters.AddWithValue("$createdAt", conv.CreatedAt);
        cmd.ExecuteNonQuery();
    }

    private const string UpdateConversationSql = """
        UPDATE conversations SET
            title = $title, group_mode = $groupMode, max_auto_hops = $maxAutoHops,
            require_stage_approval = $requireStageApproval, workspace_path = $workspacePath,
            worktree_path = $worktreePath, branch_name = $branchName, updated_at = $updatedAt
        WHERE id = $id
        """;

    public void UpdateConversation(Conversation conv) => Write(UpdateConversationSql, ConversationParameters(conv));

    internal void DetachWorktree(string id, string path) =>
        Write("""
            UPDATE conversations SET worktree_path='', branch_name='', updated_at=$now
            WHERE id=$id AND worktree_path=$path
            """, ("$id", id), ("$path", path), ("$now", DateTimeOffset.UtcNow.ToString("O")));

    // Read the latest state under the same writer transaction as the patch. A new workspace
    // and its member cursors must always become visible together.
    internal (Conversation? Room, bool Moved) PatchConversation(string id, UpdateConversationRequest patch, bool busy,
        ChatMessage? notice = null)
    {
        return InTransaction<(Conversation?, bool)>((conn, tx) =>
        {
            using var cmd = Command(conn, ConversationQuery + " WHERE id=$room", [("$room", id)]);
            cmd.Transaction = tx;
            Conversation room;
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read()) return (null, false);
                room = ReadConversation(row);
            }

            var moved = false;
            if (patch.WorkspacePath is { Length: > 0 } path)
            {
                moved = !string.Equals(room.WorkspacePath, path, StringComparison.OrdinalIgnoreCase);
                if (moved)
                {
                    cmd.CommandText = "SELECT 1 FROM messages WHERE conversation_id=$room LIMIT 1";
                    if (busy || room.WorktreePath.Length != 0 || cmd.ExecuteScalar() != null)
                        throw new InvalidOperationException("该会话已开始对话或已绑定独立工作树，工作区已锁定。请在新工作区创建新会话。");
                    cmd.Parameters.AddWithValue("$member", DBNull.Value);
                    cmd.CommandText = $"""
                        {ClearSessionsSql}
                        UPDATE conversation_members SET provider_session_id='',last_seen_message_id=0 WHERE conversation_id=$room
                        """;
                    cmd.ExecuteNonQuery();
                }
                room.WorkspacePath = path;
                SaveAppSettingsNoLock(conn, ReadAppSettings(conn, tx).WithRecordedWorkspace(path), tx);
            }
            if (!string.IsNullOrWhiteSpace(patch.Title)) room.Title = patch.Title.Trim();
            if (GroupModes.IsValid(patch.GroupMode)) room.GroupMode = patch.GroupMode!;
            if (patch.MaxAutoHops is int hops) room.MaxAutoHops = AutoHopLimits.Normalize(hops);
            if (patch.RequireStageApproval is bool approval) room.RequireStageApproval = approval;
            room.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
            using var update = Command(conn, UpdateConversationSql, ConversationParameters(room));
            update.Transaction = tx;
            update.ExecuteNonQuery();
            if (notice != null) InsertSystemMessage(cmd, notice);
            return (room, moved);
        });
    }

    public void TouchConversation(string id) =>
        Write("UPDATE conversations SET updated_at=$now WHERE id=$id",
            ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$id", id));

    public bool DeleteConversation(string id) =>
        Write("DELETE FROM conversations WHERE id=$id", ("$id", id)) > 0;

    internal bool DeleteIdleConversation(string id) =>
        Write("""
            DELETE FROM conversations WHERE id=$id AND NOT EXISTS (
                SELECT 1 FROM delegation_tasks WHERE conversation_id=$id AND status=$running)
            """, ("$id", id), ("$running", TaskStatuses.Running)) > 0;

    private static Conversation ReadConversation(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Title = r.GetString(1),
        Kind = r.GetString(2),
        GroupMode = r.GetString(3),
        MaxAutoHops = AutoHopLimits.Normalize(r.GetInt32(4)),
        WorkspacePath = r.GetString(5),
        WorktreePath = r.GetString(6),
        BranchName = r.GetString(7),
        CreatedAt = r.GetString(8),
        UpdatedAt = r.GetString(9),
        RequireStageApproval = r.GetInt32(10) != 0
    };

    // ---- Members ----

    private const string MemberQuery = """
        SELECT m.id, m.conversation_id, m.agent_id, m.role_prompt, m.is_moderator, m.sort_order,
               m.provider_session_id, m.last_seen_message_id, m.worktree_path, m.model_override,
               m.display_name, m.member_handle, a.name, a.handle, a.color, a.driver, a.installed, a.enabled,
               a.default_model, a.cli_default_model, a.auth_status, m.reasoning_effort_override, m.role_key
        FROM conversation_members m JOIN agents a ON a.id=m.agent_id
        """;

    private const string MemberOrder = " ORDER BY m.conversation_id, m.sort_order, m.display_name, a.name";
    private const string RoomMembers = MemberQuery + " WHERE m.conversation_id=$room" + MemberOrder;

    public List<ConversationMember> GetMembers(string? conversationId = null) =>
        conversationId is null
            ? Query(MemberQuery + MemberOrder, ReadMember).ToList()
            : Query(RoomMembers, ReadMember, ("$room", conversationId)).ToList();

    public ConversationMember? GetMember(string memberId) =>
        Query(MemberQuery + " WHERE m.id=$id", ReadMember, ("$id", memberId)).FirstOrDefault();

    public ConversationMember UpsertMember(ConversationMember member)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            UpsertMemberNoLock(conn, member);
        }
        return GetMember(member.Id)!;
    }

    private static void UpsertMemberNoLock(SqliteConnection conn, ConversationMember member, SqliteTransaction? transaction = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO conversation_members (
                id, conversation_id, agent_id, role_prompt, is_moderator, sort_order,
                provider_session_id, last_seen_message_id, worktree_path, model_override,
                reasoning_effort_override, display_name, member_handle, role_key
            ) VALUES (
                $id, $convId, $agentId, $rolePrompt, $isMod, $sortOrder,
                $sessionId, $lastSeen, $worktree, $modelOverride,
                $effortOverride, $displayName, $memberHandle, $roleKey
            )
            ON CONFLICT(id) DO UPDATE SET
                role_prompt = excluded.role_prompt,
                is_moderator = excluded.is_moderator,
                model_override = excluded.model_override,
                reasoning_effort_override = excluded.reasoning_effort_override,
                display_name = excluded.display_name,
                member_handle = excluded.member_handle,
                role_key = excluded.role_key;
            """;
        cmd.Parameters.AddWithValue("$id", member.Id);
        cmd.Parameters.AddWithValue("$convId", member.ConversationId);
        cmd.Parameters.AddWithValue("$agentId", member.AgentId);
        cmd.Parameters.AddWithValue("$rolePrompt", member.RolePrompt);
        cmd.Parameters.AddWithValue("$isMod", member.IsModerator ? 1 : 0);
        cmd.Parameters.AddWithValue("$sortOrder", member.SortOrder);
        cmd.Parameters.AddWithValue("$sessionId", member.ProviderSessionId);
        cmd.Parameters.AddWithValue("$lastSeen", member.LastSeenMessageId);
        cmd.Parameters.AddWithValue("$worktree", member.WorktreePath);
        cmd.Parameters.AddWithValue("$modelOverride", member.ModelOverride ?? string.Empty);
        cmd.Parameters.AddWithValue("$effortOverride", member.ReasoningEffortOverride ?? string.Empty);
        cmd.Parameters.AddWithValue("$displayName", member.DisplayName ?? string.Empty);
        cmd.Parameters.AddWithValue("$memberHandle", member.MemberHandle ?? string.Empty);
        cmd.Parameters.AddWithValue("$roleKey", member.RoleKey ?? string.Empty);
        cmd.ExecuteNonQuery();
    }

    public void UpdateMemberRuntime(string memberId, string? rolePrompt = null, bool? isModerator = null,
        string? providerSessionId = null, long? lastSeenMessageId = null, bool clearSession = false,
        string? modelOverride = null, string? displayName = null, string? memberHandle = null,
        string? agentId = null, string? reasoningEffortOverride = null, string? roleKey = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            var sets = new List<string>();
            void Set(string column, object? value)
            {
                if (value is null) return;
                sets.Add($"{column} = ${column}");
                cmd.Parameters.AddWithValue("$" + column, value);
            }

            if (!string.IsNullOrWhiteSpace(agentId)) Set("agent_id", agentId.Trim());
            Set("role_prompt", rolePrompt);
            Set("is_moderator", isModerator);
            Set("provider_session_id", clearSession ? "" : providerSessionId);
            Set("last_seen_message_id", lastSeenMessageId);
            Set("model_override", modelOverride?.Trim());
            Set("reasoning_effort_override", reasoningEffortOverride?.Trim());
            Set("display_name", displayName?.Trim());
            Set("member_handle", memberHandle?.Trim());
            Set("role_key", roleKey?.Trim());
            if (sets.Count == 0) return;

            cmd.CommandText = $"UPDATE conversation_members SET {string.Join(", ", sets)} WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", memberId);
            cmd.ExecuteNonQuery();
        }
    }

    public bool DeleteMessage(long messageId) =>
        Write("DELETE FROM messages WHERE id=$id", ("$id", messageId)) > 0;

    internal void ChangeModel(string? memberId, string model, int expectedCount, ChatMessage notice)
    {
        InTransaction((conn, tx) =>
        {
            using var cmd = Command(conn, """
                UPDATE conversation_members SET model_override=$model,provider_session_id=''
                WHERE conversation_id=$room AND ($member IS NULL OR id=$member)
                """, [("$room", notice.ConversationId), ("$member", memberId), ("$model", model)]);
            cmd.Transaction = tx;
            if (cmd.ExecuteNonQuery() != expectedCount)
                throw new InvalidOperationException("成员已变化，请刷新后重试。");
            InsertSystemMessage(cmd, notice);
        });
    }

    internal (ConversationMember Member, ChatMessage? Notice, bool CloseSession)? EditMember(
        string room, string? memberId, UpdateMemberRequest edit, AgentConfig? add = null)
    {
        return InTransaction<(ConversationMember, ChatMessage?, bool)?>((conn, tx) =>
        {
            using var cmd = Command(conn, "SELECT kind FROM conversations WHERE id=$room", [("$room", room)]);
            cmd.Transaction = tx;
            if (cmd.ExecuteScalar() is not string kind) return null;
            var members = Rows(cmd, RoomMembers, ReadMember);
            var member = add == null ? members.Find(m => m.Id == memberId) : new ConversationMember
            {
                Id = $"mem_{Guid.NewGuid():N}"[..16], ConversationId = room, AgentId = add.Id,
                AgentHandle = add.Handle, SortOrder = members.Count
            };
            if (member == null) return null;
            if (edit.AgentId is { Length: > 0 } expected && expected.Trim() != member.AgentId)
                throw new InvalidOperationException("成员已切换，请刷新后重试。");

            var previous = member.ModelOverride;
            var oldEffort = member.ReasoningEffortOverride;
            if (edit.ModelOverride != null) member.ModelOverride = edit.ModelOverride.Trim();
            if (edit.ReasoningEffortOverride != null)
                member.ReasoningEffortOverride = ReasoningEfforts.MemberOverride(edit.ReasoningEffortOverride);
            var changed = !string.Equals(previous, member.ModelOverride, StringComparison.OrdinalIgnoreCase);
            cmd.Parameters.AddWithValue("$member", member.Id);
            cmd.CommandText = "SELECT IFNULL(MAX(id),0) FROM messages WHERE conversation_id=$room";
            var last = (long)cmd.ExecuteScalar()!;
            if (add != null) member.LastSeenMessageId = last;
            SaveMemberFields(cmd, member, edit, members, add != null, changed);

            ChatMessage? notice = null;
            if (add == null && last > 0 && (changed || member.ReasoningEffortOverride != oldEffort))
            {
                var text = ModelProviderRouting.ModelChangeText(kind, member, previous,
                    changed ? member.ModelOverride : null, id => ReadAgent(conn, tx, id));
                notice = ChatMessage.Notice(room, "model_switch", text, "#6366F1");
                InsertSystemMessage(cmd, notice);
            }
            return (member, notice, add == null && (changed || edit.ResetSession == true));
        });
    }

    private static void SaveMemberFields(SqliteCommand cmd, ConversationMember member, UpdateMemberRequest edit,
        List<ConversationMember> members, bool adding = false, bool modelChanged = false)
    {
        if (adding || edit.MemberHandle != null)
        {
            var used = members.Where(m => m.Id != member.Id).Select(m => m.EffectiveHandle)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            member.MemberHandle = ConversationMember.UniqueHandle(used, edit.MemberHandle, member.AgentHandle);
        }
        member.DisplayName = edit.DisplayName?.Trim() ?? member.DisplayName;
        member.RolePrompt = edit.RolePrompt?.Trim() ?? member.RolePrompt;
        member.IsModerator = edit.IsModerator ?? member.IsModerator;
        if (adding || edit.RoleKey != null)
        {
            var role = adding ? TeamRoleCatalog.Resolve(edit.RoleKey, member.MemberHandle, member.DisplayName)
                : TeamRoleCatalog.FindByKey(edit.RoleKey);
            member.RoleKey = role?.Key ?? edit.RoleKey?.Trim() ?? "";
        }
        UpsertMemberNoLock(cmd.Connection!, member, cmd.Transaction);
        if (edit.IsModerator == true)
        {
            cmd.CommandText = "UPDATE conversation_members SET is_moderator=0 WHERE conversation_id=$room AND id<>$member AND is_moderator=1";
            cmd.ExecuteNonQuery();
        }
        if (!adding && (edit.ResetSession == true || modelChanged))
        {
            cmd.CommandText = "UPDATE conversation_members SET provider_session_id='' WHERE id=$member;" +
                (edit.ResetSession == true ? ClearSessionsSql : "");
            cmd.ExecuteNonQuery();
            member.ProviderSessionId = "";
        }
    }

    public bool DeleteMember(string conversationId, string memberId) => RemoveMember(conversationId, memberId) != null;

    internal string? RemoveMember(string room, string memberId)
    {
        return InTransaction((conn, tx) =>
        {
            using var cmd = Command(conn, """
                DELETE FROM conversation_members
                WHERE conversation_id=$room AND id=$id
                  AND EXISTS (SELECT 1 FROM conversation_members WHERE conversation_id=$room AND id<>$id)
                RETURNING agent_id
                """, [("$room", room), ("$id", memberId)]);
            cmd.Transaction = tx;
            if (cmd.ExecuteScalar() is string agentId) return agentId;
            cmd.CommandText = "SELECT 1 FROM conversation_members WHERE conversation_id=$room AND id=$id";
            if (cmd.ExecuteScalar() != null)
                throw new InvalidOperationException("Cannot delete the last member of a conversation.");
            return null;
        });
    }

    private static ConversationMember ReadMember(SqliteDataReader r)
    {
        _ = Enum.TryParse<AgentDriverType>(r.GetString(15), ignoreCase: true, out var driver);
        return new ConversationMember
        {
            Id = r.GetString(0),
            ConversationId = r.GetString(1),
            AgentId = r.GetString(2),
            RolePrompt = r.GetString(3),
            IsModerator = r.GetInt32(4) != 0,
            SortOrder = r.GetInt32(5),
            ProviderSessionId = r.GetString(6),
            LastSeenMessageId = r.GetInt64(7),
            WorktreePath = r.GetString(8),
            ModelOverride = r.GetString(9),
            DisplayName = r.GetString(10),
            MemberHandle = r.GetString(11),
            AgentName = r.GetString(12),
            AgentHandle = r.GetString(13),
            AgentColor = r.GetString(14),
            Driver = driver,
            AgentInstalled = r.GetInt32(16) != 0,
            AgentEnabled = r.GetInt32(17) != 0,
            AgentDefaultModel = r.GetString(18),
            AgentCliDefaultModel = r.GetString(19),
            AgentAuthStatus = r.GetString(20),
            ReasoningEffortOverride = r.GetString(21),
            RoleKey = r.GetString(22)
        };
    }

    // ---- Messages ----

    // Resolve nullable legacy fields in SQLite, once for all message readers.
    private static string ExcerptColumns(bool tools = true) => $"""
        id, sender_type, sender_name, content, {(tools ? "IFNULL(tool_calls_json,'[]')" : "'[]'")},
        status, created_at, IFNULL(attachments_json,'[]')
        """;

    private const string DetailColumns = """
        conversation_id, sender_agent_id, sender_color, hop_depth, parent_message_id, IFNULL(duration_ms,0),
        IFNULL(input_tokens,0), IFNULL(output_tokens,0), IFNULL(cost_usd,0), IFNULL(model_used,''),
        IFNULL(sender_member_id,''), IFNULL(model_route,'')
        """;

    private static string MessageColumns(bool trace = true, bool tools = true) =>
        $"{ExcerptColumns(tools)}, {DetailColumns}, " +
        (trace ? "IFNULL(thinking,''), IFNULL(blocks_json,'[]')" : "'', '[]'");

    // Export and continuation need the conversation text, without rendering-only trace data.
    internal IEnumerable<ChatMessage> ReadHistory(string room, long after = 0, long before = long.MaxValue,
        int latest = -1) =>
        QueryMessages(room, after, before, latest, latest >= 0, MessageColumns(trace: false, tools: false));

    internal IEnumerable<string> UserAttachmentPayloads(string room, long after) =>
        Query("""
            SELECT attachments_json FROM messages WHERE conversation_id=$room
            AND id>$after AND sender_type='user' AND status<>'streaming'
            AND attachments_json NOT IN ('','[]') ORDER BY id
            """, row => row.GetString(0), ("$room", room), ("$after", after));

    private static string MessageQuery(string columns, bool descending) => $"""
        SELECT {columns} FROM messages
        WHERE conversation_id=$room AND id>$after AND id<$before
        ORDER BY id {(descending ? "DESC" : "ASC")} LIMIT $limit
        """;

    private IEnumerable<ChatMessage> QueryMessages(string room, long after, long before, int limit, bool descending,
        string columns) => Query(MessageQuery(columns, descending), ReadMessage,
            ("$room", room), ("$after", after), ("$before", before), ("$limit", limit));

    internal long LatestMessageId(string room, string? sender = null, long after = 0, string? memberId = null) =>
        (long)Scalar("""
            SELECT IFNULL(MAX(id),0) FROM messages WHERE conversation_id=$room AND id>$after
            AND ($sender IS NULL OR sender_type=$sender) AND ($member IS NULL OR sender_member_id=$member)
            """, ("$room", room), ("$after", after), ("$sender", sender), ("$member", memberId))!;

    public List<ChatMessage> GetMessages(string conversationId, long afterId = 0, long beforeId = long.MaxValue,
        int limit = -1, bool newestFirst = false)
    {
        var messages = QueryMessages(conversationId, afterId, beforeId, limit, newestFirst, MessageColumns()).ToList();
        if (newestFirst) messages.Reverse();
        return messages;
    }

    private static readonly string OlderMessages = MessageQuery(MessageColumns(), descending: true);
    private static readonly string NewerMessages = MessageQuery(MessageColumns(), descending: false);

    private static List<T> Rows<T>(SqliteCommand cmd, string sql, Func<SqliteDataReader, T> read)
    {
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var result = new List<T>();
        while (reader.Read()) result.Add(read(reader));
        return result;
    }

    // Both HTTP and SSE must read the room, messages and associated metadata at one SQLite revision.
    internal ConversationDetailDto? ReadRoom(string id, List<ApprovalRequestDto> approvals, bool running) =>
        ReadSnapshot<ConversationDetailDto?>(id, cmd =>
        {
            var room = Rows(cmd, ConversationQuery + " WHERE id=$room", ReadConversation).FirstOrDefault();
            if (room == null) return null;
            var members = Rows(cmd, RoomMembers, ReadMember);
            var tasks = Rows(cmd, RoomTasks, ReadTask);
            var queued = Rows(cmd, PendingQuery, ReadPending);
            var (pins, requirements) = ReadPins(cmd);
            cmd.CommandText = ProgressQuery;
            var progress = ReadProgress(cmd.ExecuteScalar());
            cmd.CommandText = PermissionQuery;
            var permission = cmd.ExecuteScalar() as string;
            var page = ReadMessagePage(cmd, newestFirst: true);
            return new(room, members, page.Messages, tasks, page.Checkpoints, approvals, page.HasOlder,
                running, queued, pins, progress, permission, requirements);
        });

    public MessagePage GetMessagePage(string id, long? before = null, long? after = null) =>
        ReadSnapshot(id, cmd => ReadMessagePage(cmd, after is null), after ?? 0, before ?? long.MaxValue);

    private static MessagePage ReadMessagePage(SqliteCommand cmd, bool newestFirst)
    {
        cmd.CommandText = newestFirst ? OlderMessages : NewerMessages;
        cmd.Parameters.AddWithValue("$limit", 50);
        var messages = new List<ChatMessage>(50);
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) messages.Add(ReadMessage(rows));
        if (messages.Count == 0) return new([], [], false, false);
        if (newestFirst) messages.Reverse();
        cmd.CommandText = $"""
            SELECT EXISTS(SELECT 1 FROM messages WHERE conversation_id=$room AND id<$first),
                   EXISTS(SELECT 1 FROM messages WHERE conversation_id=$room AND id>$last);
            {CheckpointRangeQuery}
            """;
        cmd.Parameters.AddWithValue("$first", messages[0].Id);
        cmd.Parameters.AddWithValue("$last", messages[^1].Id);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        var page = new MessagePage(messages, [], reader.GetBoolean(0), reader.GetBoolean(1));
        reader.NextResult();
        while (reader.Read()) page.Checkpoints.Add(ReadCheckpoint(reader));
        return page;
    }

    public string? GetLastViewed() =>
        Scalar("SELECT value FROM app_settings WHERE key='last_viewed' AND value IN (SELECT id FROM conversations)") as string;

    public void SetLastViewed(string id) =>
        Write("INSERT OR REPLACE INTO app_settings(key,value) SELECT 'last_viewed',id FROM conversations WHERE id=$id",
            ("$id", id));

    public ChatMessage? GetMessage(long messageId) =>
        Query($"SELECT {MessageColumns()} FROM messages WHERE id=$id", ReadMessage, ("$id", messageId)).FirstOrDefault();

    public ChatMessage InsertMessage(ChatMessage msg, string? queuedId = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = queuedId is null ? null : conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            if (queuedId is not null)
            {
                cmd.CommandText = "DELETE FROM pending_messages WHERE room=$room AND id=$id AND sending=1";
                cmd.Parameters.AddWithValue("$id", queuedId);
                cmd.Parameters.AddWithValue("$room", msg.ConversationId);
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("待发消息已处理。");
                cmd.Parameters.Clear();
            }
            cmd.CommandText = """
                INSERT INTO messages (
                    conversation_id, sender_type, sender_agent_id, sender_member_id, sender_name, sender_color,
                    content, thinking, tool_calls_json, status, hop_depth, parent_message_id, created_at,
                    attachments_json, duration_ms, input_tokens, output_tokens, cost_usd, model_used, model_route, blocks_json
                ) VALUES (
                    $convId, $senderType, $senderAgentId, $senderMemberId, $senderName, $senderColor,
                    $content, $thinking, $toolCallsJson, $status, $hopDepth, $parentMessageId, $createdAt,
                    $attachmentsJson, $durationMs, $inputTokens, $outputTokens, $costUsd, $modelUsed, $modelRoute, $blocksJson
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$convId", msg.ConversationId);
            cmd.Parameters.AddWithValue("$senderType", msg.SenderType);
            cmd.Parameters.AddWithValue("$senderAgentId", msg.SenderAgentId);
            cmd.Parameters.AddWithValue("$senderMemberId", msg.SenderMemberId ?? string.Empty);
            cmd.Parameters.AddWithValue("$senderName", msg.SenderName);
            cmd.Parameters.AddWithValue("$senderColor", msg.SenderColor);
            cmd.Parameters.AddWithValue("$content", msg.Content);
            cmd.Parameters.AddWithValue("$thinking", msg.Thinking);
            cmd.Parameters.AddWithValue("$toolCallsJson", msg.ToolCallsJson);
            cmd.Parameters.AddWithValue("$status", msg.Status);
            cmd.Parameters.AddWithValue("$hopDepth", msg.HopDepth);
            cmd.Parameters.AddWithValue("$parentMessageId", msg.ParentMessageId.HasValue ? msg.ParentMessageId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$createdAt", msg.CreatedAt);
            cmd.Parameters.AddWithValue("$attachmentsJson", msg.AttachmentsJson ?? "[]");
            cmd.Parameters.AddWithValue("$durationMs", msg.DurationMs);
            cmd.Parameters.AddWithValue("$inputTokens", msg.InputTokens);
            cmd.Parameters.AddWithValue("$outputTokens", msg.OutputTokens);
            cmd.Parameters.AddWithValue("$costUsd", msg.CostUsd);
            cmd.Parameters.AddWithValue("$modelUsed", msg.ModelUsed ?? string.Empty);
            cmd.Parameters.AddWithValue("$modelRoute", msg.ModelRoute ?? string.Empty);
            cmd.Parameters.AddWithValue("$blocksJson", msg.BlocksJson ?? "[]");
            var id = (long)(cmd.ExecuteScalar() ?? 0L);
            tx?.Commit();
            msg.Id = id;
            return msg;
        }
    }

    public void UpdateMessage(
        long messageId,
        string content,
        string thinking,
        string toolCallsJson,
        string status,
        long durationMs = 0,
        int inputTokens = 0,
        int outputTokens = 0,
        double costUsd = 0,
        Func<RunProgress>? advanceRun = null,
        string? blocksJson = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = advanceRun == null ? null : conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE messages SET
                    content = $content,
                    thinking = $thinking,
                    tool_calls_json = $tools,
                    status = $status,
                    duration_ms = $durationMs,
                    input_tokens = $inputTokens,
                    output_tokens = $outputTokens,
                    cost_usd = $costUsd,
                    blocks_json = COALESCE($blocks, blocks_json)
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", messageId);
            cmd.Parameters.AddWithValue("$content", content);
            cmd.Parameters.AddWithValue("$thinking", thinking);
            cmd.Parameters.AddWithValue("$tools", toolCallsJson);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$durationMs", durationMs);
            cmd.Parameters.AddWithValue("$inputTokens", inputTokens);
            cmd.Parameters.AddWithValue("$outputTokens", outputTokens);
            cmd.Parameters.AddWithValue("$costUsd", costUsd);
            cmd.Parameters.AddWithValue("$blocks", blocksJson is null ? DBNull.Value : blocksJson);
            cmd.ExecuteNonQuery();
            if (advanceRun != null)
            {
                // Serialize parallel completions with their progress snapshot. Both survive a restart together.
                var progress = advanceRun();
                cmd.CommandText = "UPDATE run_progress SET payload=$payload WHERE trigger_id=$trigger AND room=(SELECT conversation_id FROM messages WHERE id=$id)";
                cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(progress));
                cmd.Parameters.AddWithValue("$trigger", progress.TriggerId);
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("会话执行计划已变化。");
                tx!.Commit();
            }
        }
    }

    public int DeleteMessagesAfter(string conversationId, long keepInclusiveMessageId)
    {
        return InTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$room", conversationId);
            var deleted = TrimHistory(cmd, keepInclusiveMessageId);
            cmd.CommandText = """
                UPDATE conversation_members SET last_seen_message_id=MIN(last_seen_message_id,$keep)
                WHERE conversation_id=$room
                """;
            cmd.ExecuteNonQuery();
            return deleted;
        });
    }

    private static int TrimHistory(SqliteCommand cmd, long keep)
    {
        cmd.Parameters.AddWithValue("$keep", keep);
        cmd.CommandText = $"""
            {ResetRunSql}
            DELETE FROM checkpoints WHERE conversation_id=$room AND message_id>$keep;
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "DELETE FROM messages WHERE conversation_id=$room AND id>$keep";
        return cmd.ExecuteNonQuery();
    }

    private static ChatMessage ReadMessage(SqliteDataReader r)
    {
        var message = ReadExcerpt(r);
        ReadMessageDetails(r, message, 8);
        message.Thinking = TextAt(r, 20);
        message.BlocksJson = TextAt(r, 21);
        if (message.Status == MessageStatuses.Error)
            message.FailureKind = AgentFailover.Classify(message.Content) ?? string.Empty;
        return message;
    }

    private static string TextAt(SqliteDataReader r, int index) =>
        SQLitePCL.raw.sqlite3_column_text(r.Handle!, index).utf8_to_string() ?? string.Empty;

    // History summaries only retain these fields. Hydrate selected messages in the same snapshot.
    private static ChatMessage ReadExcerpt(SqliteDataReader r) => new()
    {
        Id = SQLitePCL.raw.sqlite3_column_int64(r.Handle!, 0),
        SenderType = TextAt(r, 1),
        SenderName = TextAt(r, 2),
        Content = TextAt(r, 3),
        ToolCallsJson = TextAt(r, 4),
        Status = TextAt(r, 5),
        CreatedAt = TextAt(r, 6),
        AttachmentsJson = TextAt(r, 7)
    };

    private static void ReadMessageDetails(SqliteDataReader r, ChatMessage message, int offset)
    {
        var row = r.Handle!;
        message.ConversationId = TextAt(r, offset);
        message.SenderAgentId = TextAt(r, offset + 1);
        message.SenderColor = TextAt(r, offset + 2);
        message.HopDepth = SQLitePCL.raw.sqlite3_column_int(row, offset + 3);
        message.ParentMessageId = r.IsDBNull(offset + 4) ? null : SQLitePCL.raw.sqlite3_column_int64(row, offset + 4);
        message.DurationMs = SQLitePCL.raw.sqlite3_column_int64(row, offset + 5);
        message.InputTokens = SQLitePCL.raw.sqlite3_column_int(row, offset + 6);
        message.OutputTokens = SQLitePCL.raw.sqlite3_column_int(row, offset + 7);
        message.CostUsd = SQLitePCL.raw.sqlite3_column_double(row, offset + 8);
        message.ModelUsed = TextAt(r, offset + 9);
        message.SenderMemberId = TextAt(r, offset + 10);
        message.ModelRoute = TextAt(r, offset + 11);
    }

    // ---- Delegation Tasks ----

    private const string TaskQuery = """
        SELECT t.id, t.conversation_id, t.parent_agent_id, t.target_agent_id,
               COALESCE(a.name, t.target_agent_id), COALESCE(a.color, '#60A5FA'),
               t.title, t.prompt, t.use_worktree, t.working_directory, t.branch_name,
               t.status, t.result_summary, t.child_conversation_id, t.created_at, t.completed_at,
               t.dependencies, t.accepted, t.previous_result
        FROM delegation_tasks t LEFT JOIN agents a ON a.id=t.target_agent_id
        """;

    private const string RoomTasks = TaskQuery + " WHERE t.conversation_id=$room ORDER BY t.created_at DESC";
    public List<DelegationTask> GetTasks(string conversationId) =>
        Query(RoomTasks, ReadTask, ("$room", conversationId)).ToList();

    public List<string> GetActiveTaskDirectories() =>
        Query("""
            SELECT DISTINCT working_directory FROM delegation_tasks
            WHERE status IN ($running, $queued) AND working_directory <> ''
            """, row => row.GetString(0), ("$running", TaskStatuses.Running), ("$queued", TaskStatuses.Queued)).ToList();

    public DelegationTask? GetTask(string taskId) =>
        Query(TaskQuery + " WHERE t.id=$id", ReadTask, ("$id", taskId)).FirstOrDefault();

    public void InsertTask(DelegationTask task) => InTransaction((conn, tx) => InsertTask(conn, tx, task));

    internal void InsertDelegation(DelegationTask task, Conversation child, ConversationMember member) =>
        InTransaction((conn, tx) =>
        {
            InsertConversationNoLock(conn, child, tx);
            UpsertMemberNoLock(conn, member, tx);
            using var permission = Command(conn, CopyPermissionSql, [("$source", task.ConversationId), ("$target", child.Id)]);
            permission.Transaction = tx;
            permission.ExecuteNonQuery();
            InsertTask(conn, tx, task);
        });

    private static void InsertTask(SqliteConnection conn, SqliteTransaction tx, DelegationTask task)
    {
        using var cmd = Command(conn, """
            INSERT INTO delegation_tasks (
                id, conversation_id, parent_agent_id, target_agent_id, title, prompt,
                use_worktree, working_directory, branch_name, status, result_summary,
                child_conversation_id, created_at, completed_at, dependencies
            ) VALUES (
                $id, $convId, $parentAgent, $targetAgent, $title, $prompt,
                $useWt, $workdir, $branch, $status, $summary,
                $childConv, $createdAt, $completedAt, $dependencies
            )
            """, [("$id", task.Id), ("$convId", task.ConversationId),
            ("$parentAgent", task.ParentAgentId), ("$targetAgent", task.TargetAgentId),
            ("$title", task.Title), ("$prompt", task.Prompt), ("$useWt", task.UseWorktree),
            ("$workdir", task.WorkingDirectory), ("$branch", task.BranchName),
            ("$status", task.Status), ("$summary", task.ResultSummary),
            ("$childConv", task.ChildConversationId), ("$createdAt", task.CreatedAt),
            ("$completedAt", task.CompletedAt), ("$dependencies", JsonSerializer.Serialize(task.Dependencies))]);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    internal bool FinishQueuedTask(string id, string status, string summary) =>
        Write("""
            UPDATE delegation_tasks SET status=$status, result_summary=$summary, completed_at=$now
            WHERE id=$id AND status='queued'
            """, ("$id", id), ("$status", status), ("$summary", summary), ("$now", DateTimeOffset.UtcNow.ToString("O"))) == 1;

    public bool TransitionTask(string taskId, string from, bool accept)
    {
        var sql = accept
            ? "UPDATE delegation_tasks SET accepted=1 WHERE id=$id AND status=$from AND accepted=0"
            : """
                UPDATE delegation_tasks SET status='running',accepted=0,previous_result=result_summary,result_summary='',completed_at=''
                WHERE id=$id AND status=$from
                """;
        return Write(sql, ("$id", taskId), ("$from", from)) == 1;
    }

    public void UpdateTask(string taskId, string status, string resultSummary, string? branchName = null, string? workingDirectory = null)
    {
        var completedAt = status is TaskStatuses.Completed or TaskStatuses.Failed or TaskStatuses.Cancelled
            ? DateTimeOffset.UtcNow.ToString("O")
            : null;
        Write("""
            UPDATE delegation_tasks SET
                status = $status, result_summary = $summary,
                branch_name = COALESCE($branch, branch_name),
                working_directory = COALESCE($workdir, working_directory),
                completed_at = COALESCE($completedAt, completed_at)
            WHERE id = $id
            """, ("$id", taskId), ("$status", status), ("$summary", resultSummary),
            ("$branch", branchName), ("$workdir", workingDirectory), ("$completedAt", completedAt));
    }

    private static DelegationTask ReadTask(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        ConversationId = r.GetString(1),
        ParentAgentId = r.GetString(2),
        TargetAgentId = r.GetString(3),
        TargetAgentName = r.GetString(4),
        TargetAgentColor = r.GetString(5),
        Title = r.GetString(6),
        Prompt = r.GetString(7),
        UseWorktree = r.GetInt32(8) != 0,
        WorkingDirectory = r.GetString(9),
        BranchName = r.GetString(10),
        Status = r.GetString(11),
        ResultSummary = r.GetString(12),
        ChildConversationId = r.GetString(13),
        CreatedAt = r.GetString(14),
        CompletedAt = r.GetString(15),
        Dependencies = JsonSerializer.Deserialize<List<string>>(r.GetString(16)) ?? [],
        Accepted = r.GetBoolean(17),
        PreviousResult = r.GetString(18)
    };

    // ---- App Settings ----

    private const string AppSettingsKey = "app_settings";

    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public AppSettings GetAppSettings() => ParseSettings(Scalar(SettingsQuery) as string);

    private const string SettingsQuery = "SELECT value FROM app_settings WHERE key='" + AppSettingsKey + "'";

    private static AppSettings ReadAppSettings(SqliteConnection conn, SqliteTransaction transaction)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = SettingsQuery;
        return ParseSettings(cmd.ExecuteScalar() as string);
    }

    private static AppSettings ParseSettings(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new();
        try { return (JsonSerializer.Deserialize<AppSettings>(raw, SettingsJsonOptions) ?? new()).Normalized(); }
        catch (JsonException) { return new(); }
    }

    public AppSettings SaveAppSettings(AppSettings settings) => UpdateAppSettings(_ => settings);

    internal AppSettings UpdateAppSettings(Func<AppSettings, AppSettings> edit) =>
        InTransaction((conn, tx) => SaveAppSettingsNoLock(conn, edit(ReadAppSettings(conn, tx)), tx));

    private static AppSettings SaveAppSettingsNoLock(SqliteConnection conn, AppSettings settings, SqliteTransaction? transaction = null)
    {
        var normalized = (settings ?? new AppSettings()).Normalized();
        var json = JsonSerializer.Serialize(normalized, SettingsJsonOptions);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO app_settings (key, value)
            VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", AppSettingsKey);
        cmd.Parameters.AddWithValue("$value", json);
        cmd.ExecuteNonQuery();
        return normalized;
    }

    // ---- Thinking Translation Cache ----

    public string? GetCachedTranslation(string cacheKey) =>
        string.IsNullOrEmpty(cacheKey) ? null :
            Scalar("SELECT translated FROM thinking_translations WHERE cache_key=$key", ("$key", cacheKey)) as string;

    public void SaveCachedTranslation(string cacheKey, string translated)
    {
        if (string.IsNullOrEmpty(cacheKey) || string.IsNullOrEmpty(translated)) return;
        WriteBatch("""
            INSERT INTO thinking_translations(cache_key,translated,created_at) VALUES($key,$text,$now)
            ON CONFLICT(cache_key) DO UPDATE SET translated=excluded.translated, created_at=excluded.created_at;
            DELETE FROM thinking_translations WHERE rowid IN (
                SELECT rowid FROM thinking_translations ORDER BY created_at, rowid
                LIMIT MAX(0,(SELECT COUNT(*) FROM thinking_translations)-4000)
            );
            """, ("$key", cacheKey), ("$text", translated), ("$now", DateTimeOffset.UtcNow.ToString("O")));
    }

    // ---- Checkpoints ----

    public void InsertCheckpoint(CheckpointRecord cp) =>
        Write("""
            INSERT INTO checkpoints (
                id, conversation_id, message_id, git_ref, head_sha, working_directory, summary, created_at
            ) VALUES (
                $id, $convId, $msgId, $gitRef, $headSha, $workdir, $summary, $createdAt
            )
            """, ("$id", cp.Id), ("$convId", cp.ConversationId), ("$msgId", cp.MessageId),
            ("$gitRef", cp.GitRef), ("$headSha", cp.HeadSha), ("$workdir", cp.WorkingDirectory),
            ("$summary", cp.Summary), ("$createdAt", cp.CreatedAt));

    private const string CheckpointQuery = """
        SELECT id, conversation_id, message_id, git_ref, head_sha, working_directory, summary, created_at
        FROM checkpoints
        """;

    private const string CheckpointRangeQuery = CheckpointQuery +
        " WHERE conversation_id=$room AND message_id BETWEEN $first AND $last ORDER BY message_id";

    public List<CheckpointRecord> GetCheckpoints(string conversationId, long first = 0, long last = long.MaxValue) =>
        Query(CheckpointRangeQuery, ReadCheckpoint, ("$room", conversationId), ("$first", first), ("$last", last)).ToList();

    public bool DeleteCheckpoint(string id, string conversationId) =>
        Write("DELETE FROM checkpoints WHERE id=$id AND conversation_id=$conv",
            ("$id", id), ("$conv", conversationId)) == 1;

    public CheckpointRecord? GetCheckpoint(string checkpointId) =>
        Query(CheckpointQuery + " WHERE id=$id", ReadCheckpoint, ("$id", checkpointId)).FirstOrDefault();

    private static CheckpointRecord ReadCheckpoint(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        ConversationId = r.GetString(1),
        MessageId = r.GetInt64(2),
        GitRef = r.GetString(3),
        HeadSha = r.GetString(4),
        WorkingDirectory = r.GetString(5),
        Summary = r.GetString(6),
        CreatedAt = r.GetString(7)
    };

    // ---- Arena Runs ----

    public void InsertArenaRun(ArenaRun run) =>
        Write("""
            INSERT INTO arena_runs (
                id, conversation_id, title, prompt, workspace_path,
                task_a_id, task_b_id, agent_a_id, agent_b_id, agent_a_name, agent_b_name,
                branch_a, branch_b, worktree_a, worktree_b, status, winner_branch, created_at
            ) VALUES (
                $id, $convId, $title, $prompt, $ws,
                $taskA, $taskB, $agentA, $agentB, $agentAName, $agentBName,
                $branchA, $branchB, $wtA, $wtB, $status, $winner, $createdAt
            )
            """, ("$id", run.Id), ("$convId", run.ConversationId),
            ("$title", run.Title), ("$prompt", run.Prompt), ("$ws", run.WorkspacePath),
            ("$taskA", run.TaskAId), ("$taskB", run.TaskBId),
            ("$agentA", run.AgentAId), ("$agentB", run.AgentBId),
            ("$agentAName", run.AgentAName), ("$agentBName", run.AgentBName),
            ("$branchA", run.BranchA), ("$branchB", run.BranchB),
            ("$wtA", run.WorktreeA), ("$wtB", run.WorktreeB),
            ("$status", run.Status), ("$winner", run.WinnerBranch), ("$createdAt", run.CreatedAt));

    private const string ArenaQuery = """
        SELECT id, conversation_id, title, prompt, workspace_path,
               task_a_id, task_b_id, agent_a_id, agent_b_id, agent_a_name, agent_b_name,
               branch_a, branch_b, worktree_a, worktree_b, status, winner_branch, created_at
        FROM arena_runs
        """;

    public List<ArenaRun> GetArenaRuns() =>
        Query(ArenaQuery + " ORDER BY created_at DESC LIMIT 30", ReadArenaRun).ToList();

    public ArenaRun? GetArenaRun(string id) =>
        Query(ArenaQuery + " WHERE id=$id", ReadArenaRun, ("$id", id)).FirstOrDefault();

    public void UpdateArenaRun(string id, string status, string winnerBranch = "") =>
        Write("UPDATE arena_runs SET status=$status, winner_branch=$winner WHERE id=$id",
            ("$status", status), ("$winner", winnerBranch), ("$id", id));

    private static ArenaRun ReadArenaRun(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        ConversationId = r.GetString(1),
        Title = r.GetString(2),
        Prompt = r.GetString(3),
        WorkspacePath = r.GetString(4),
        TaskAId = r.GetString(5),
        TaskBId = r.GetString(6),
        AgentAId = r.GetString(7),
        AgentBId = r.GetString(8),
        AgentAName = r.GetString(9),
        AgentBName = r.GetString(10),
        BranchA = r.GetString(11),
        BranchB = r.GetString(12),
        WorktreeA = r.GetString(13),
        WorktreeB = r.GetString(14),
        Status = r.GetString(15),
        WinnerBranch = r.GetString(16),
        CreatedAt = r.GetString(17)
    };

    // ---- Usage Stats ----

    public UsageStatsResponse GetUsageStats(string? conversationId = null)
    {
        var all = string.IsNullOrWhiteSpace(conversationId);
        var byAgent = Query($"""
            SELECT agent, COALESCE(a.name,t.name), COALESCE(a.color,t.color),
                   SUM(turns) AS turns, SUM(ms) AS duration, SUM(input), SUM(output), SUM(cost)
            FROM agent_totals t LEFT JOIN agents a ON a.id=t.agent
            {(all ? "" : "WHERE room=$room")}
            GROUP BY agent ORDER BY SUM(turns) DESC, duration DESC
            """, r => new AgentUsageStat(r.GetString(0), r.GetString(1), r.GetString(2),
                r.GetInt32(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetDouble(7)),
            all ? [] : [("$room", conversationId)]).ToList();

        return new UsageStatsResponse(
            TotalTurns: byAgent.Sum(x => x.Turns),
            TotalDurationMs: byAgent.Sum(x => x.TotalDurationMs),
            TotalInputTokens: byAgent.Sum(x => x.TotalInputTokens),
            TotalOutputTokens: byAgent.Sum(x => x.TotalOutputTokens),
            TotalCostUsd: byAgent.Sum(x => x.TotalCostUsd),
            ByAgent: byAgent
        );
    }

    // ---- Prompt Recipes & Custom Team Presets ----

    public List<PromptRecipe> GetPromptRecipes()
    {
        EnsureDefaultPromptRecipesSeeded();
        return Query("SELECT id,title,category,content,created_at FROM prompt_recipes ORDER BY created_at DESC",
            r => new PromptRecipe
            {
                Id = r.GetString(0),
                Title = r.GetString(1),
                Category = r.GetString(2),
                Content = r.GetString(3),
                CreatedAt = r.GetString(4)
            }).ToList();
    }

    private void EnsureDefaultPromptRecipesSeeded()
    {
        const string seeded = "SELECT value FROM app_settings WHERE key = 'recipes_seeded'";
        if (Scalar(seeded) != null) return;
        InTransaction((conn, tx) =>
        {
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = seeded;
            if (check.ExecuteScalar() is not null) return;

            var now = DateTimeOffset.UtcNow.ToString("O");
            var defaults = new[]
            {
                new PromptRecipe { Id = "rec_review", Title = "严格代码审查清单", Category = "Review", Content = "请对当前改动执行严格代码审查：1) 并发与线程安全；2) 空指针与边界条件；3) SQL/路径安全；4) 性能退化与重复逻辑。给出具体文件名与行号。", CreatedAt = now },
                new PromptRecipe { Id = "rec_tests", Title = "补全单元测试", Category = "测试", Content = "请针对新增和修改的核心逻辑编写覆盖正常路径、边界输入和异常回退的单元测试，并运行测试套件确认全部通过。", CreatedAt = now },
                new PromptRecipe { Id = "rec_perf", Title = "性能与内存排查", Category = "性能", Content = "请分析当前模块中的高频分配、冗余 I/O 或锁竞争问题，给出可量化的优化方案并实施改动。", CreatedAt = now },
                new PromptRecipe { Id = "rec_refactor", Title = "架构梳理与解耦重构", Category = "架构", Content = "请先梳理当前模块的职责边界与依赖关系，提出低风险增量重构步骤，确保重构后现有测试全部保持绿色。", CreatedAt = now }
            };

            foreach (var rec in defaults)
                InsertOrUpdatePromptNoLock(conn, rec, tx, overwrite: false);

            check.CommandText = "INSERT OR REPLACE INTO app_settings (key, value) VALUES ('recipes_seeded', '1');";
            check.ExecuteNonQuery();
        });
    }

    public PromptRecipe UpsertPromptRecipe(PromptRecipe recipe)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            SetPromptRecipeDefaults(recipe);
            InsertOrUpdatePromptNoLock(conn, recipe);
        }
        return recipe;
    }

    private static void SetPromptRecipeDefaults(PromptRecipe recipe)
    {
        if (string.IsNullOrWhiteSpace(recipe.Id))
            recipe.Id = $"rec_{Guid.NewGuid():N}"[..14];
        if (string.IsNullOrWhiteSpace(recipe.CreatedAt))
            recipe.CreatedAt = DateTimeOffset.UtcNow.ToString("O");
    }

    private static void InsertOrUpdatePromptNoLock(SqliteConnection conn, PromptRecipe recipe,
        SqliteTransaction? transaction = null, bool overwrite = true)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO prompt_recipes (id, title, category, content, created_at)
            VALUES ($id, $title, $cat, $content, $createdAt)
            ON CONFLICT(id) DO UPDATE SET
                title = excluded.title,
                category = excluded.category,
                content = excluded.content
            WHERE $overwrite;
            """;
        cmd.Parameters.AddWithValue("$overwrite", overwrite);
        cmd.Parameters.AddWithValue("$id", recipe.Id);
        cmd.Parameters.AddWithValue("$title", recipe.Title.Trim());
        cmd.Parameters.AddWithValue("$cat", string.IsNullOrWhiteSpace(recipe.Category) ? "通用" : recipe.Category.Trim());
        cmd.Parameters.AddWithValue("$content", recipe.Content);
        cmd.Parameters.AddWithValue("$createdAt", recipe.CreatedAt);
        cmd.ExecuteNonQuery();
    }

    public bool DeletePromptRecipe(string id) =>
        Write("DELETE FROM prompt_recipes WHERE id=$id", ("$id", id)) > 0;

    private static void MigrateFullStackPreset(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$migration", "full_stack_split_coder_v1");
        cmd.CommandText = "SELECT 1 FROM app_settings WHERE key = $migration;";
        if (cmd.ExecuteScalar() is not null) return;

        cmd.CommandText = "SELECT id, name, description, group_mode, use_worktree, roles_json, max_auto_hops, require_stage_approval FROM custom_presets WHERE id = $id COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("$id", FullStackTeam.Id);
        TeamPreset? saved;
        using (var reader = cmd.ExecuteReader())
            saved = reader.Read() ? ReadCustomPreset(reader) : null;
        if (saved is not null && FullStackTeam.UpgradeLegacy(saved) is { } updated)
            UpsertCustomPresetNoLock(conn, updated, tx);

        cmd.CommandText = "INSERT INTO app_settings(key,value) VALUES ($migration,'1');";
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public List<TeamPreset> GetCustomPresets() =>
        Query("""
            SELECT id, name, description, group_mode, use_worktree, roles_json, max_auto_hops, require_stage_approval
            FROM custom_presets ORDER BY created_at DESC
            """, ReadCustomPreset).ToList();

    private static TeamPreset ReadCustomPreset(SqliteDataReader r)
    {
        return new TeamPreset(
            Id: r.GetString(0),
            Name: r.GetString(1),
            Description: r.GetString(2),
            GroupMode: r.GetString(3),
            UseWorktree: r.GetInt32(4) != 0,
            Roles: ReadCollection<List<PresetRoleTemplate>>(r.GetString(5), SettingsJsonOptions),
            IsCustom: true,
            MaxAutoHops: AutoHopLimits.Normalize(r.GetInt32(6)),
            RequireStageApproval: r.GetInt32(7) != 0
        );
    }

    public TeamPreset UpsertCustomPreset(TeamPreset preset)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            return UpsertCustomPresetNoLock(conn, preset);
        }
    }

    public void ImportLibrary(IReadOnlyList<PromptRecipe> prompts, IReadOnlyList<TeamPreset> presets)
    {
        InTransaction((conn, tx) =>
        {
            foreach (var prompt in prompts)
            {
                SetPromptRecipeDefaults(prompt);
                InsertOrUpdatePromptNoLock(conn, prompt, tx);
            }
            foreach (var preset in presets)
                UpsertCustomPresetNoLock(conn, preset, tx);
        });
    }

    private static TeamPreset UpsertCustomPresetNoLock(SqliteConnection conn, TeamPreset preset, SqliteTransaction? transaction = null)
    {
        var id = string.IsNullOrWhiteSpace(preset.Id) ? $"pre_{Guid.NewGuid():N}"[..14] : preset.Id;
        using (var find = conn.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT id FROM custom_presets WHERE id = $id COLLATE NOCASE;";
            find.Parameters.AddWithValue("$id", id);
            if (find.ExecuteScalar() is string existingId) id = existingId;
        }
        var saved = preset with
        {
            Id = id,
            IsCustom = true,
            MaxAutoHops = AutoHopLimits.Normalize(preset.MaxAutoHops)
        };
        var rolesJson = JsonSerializer.Serialize(saved.Roles, SettingsJsonOptions);

        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO custom_presets (id, name, description, group_mode, use_worktree, roles_json, max_auto_hops, require_stage_approval, created_at)
            VALUES ($id, $name, $desc, $mode, $wt, $roles, $hops, $stageGate, $createdAt)
            ON CONFLICT DO UPDATE SET
                name = excluded.name,
                description = excluded.description,
                group_mode = excluded.group_mode,
                use_worktree = excluded.use_worktree,
                roles_json = excluded.roles_json,
                max_auto_hops = excluded.max_auto_hops,
                require_stage_approval = excluded.require_stage_approval;
            """;
        cmd.Parameters.AddWithValue("$id", saved.Id);
        cmd.Parameters.AddWithValue("$name", saved.Name.Trim());
        cmd.Parameters.AddWithValue("$desc", saved.Description ?? string.Empty);
        cmd.Parameters.AddWithValue("$mode", GroupModes.IsValid(saved.GroupMode) ? saved.GroupMode : GroupModes.Mention);
        cmd.Parameters.AddWithValue("$wt", saved.UseWorktree ? 1 : 0);
        cmd.Parameters.AddWithValue("$roles", rolesJson);
        cmd.Parameters.AddWithValue("$hops", saved.MaxAutoHops);
        cmd.Parameters.AddWithValue("$stageGate", saved.RequireStageApproval ? 1 : 0);
        cmd.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
        return saved;
    }

    public bool DeleteCustomPreset(string id) =>
        Write("DELETE FROM custom_presets WHERE id=$id COLLATE NOCASE", ("$id", id)) > 0;

    // ---- Global Full-Text Search & Markdown Export ----

    public List<GlobalSearchHit> SearchMessagesGlobal(string query, int limit = 50, string? project = null,
        string? role = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return [];

        // Restrict the indexed conversation IDs before reading large message or thinking fields.
        var workspace = string.IsNullOrEmpty(project) ? "" :
            "m.conversation_id IN (SELECT id FROM conversations WHERE workspace_path=$project COLLATE NOCASE) AND";
        var sender = string.IsNullOrWhiteSpace(role) ? "" : "instr(lower(m.sender_name),lower($role))>0 AND";
        // instr scans through embedded NULs and treats pasted code (including % and _) literally.
        var fold = q.AsSpan().ContainsAnyInRange('a', 'z') || q.AsSpan().ContainsAnyInRange('A', 'Z');
        string Match(string field) => fold
            ? $"(instr({field},$q) OR instr(lower({field}),lower($q)))"
            : $"instr({field},$q)";
        limit = Math.Clamp(limit, 1, 100);
        using var conn = OpenConnection();
        using var cancel = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle));
        using var cmd = Command(conn, $"""
            SELECT m.id, m.conversation_id, c.title, m.sender_name, m.sender_type,
                   CASE WHEN {Match("m.content")} THEN m.content
                        WHEN {Match("m.thinking")} THEN m.thinking ELSE m.content END, m.created_at
            FROM messages m JOIN conversations c ON c.id=m.conversation_id
            WHERE {workspace} {sender}
              ({Match("m.content")} OR {Match("m.thinking")} OR {Match("c.title")})
            ORDER BY m.id DESC LIMIT $limit
            """, [("$q", q), ("$project", project), ("$role", role?.Trim()), ("$limit", limit)]);
        ct.ThrowIfCancellationRequested();
        try
        {
            var hits = new List<GlobalSearchHit>(limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                hits.Add(new(r.GetInt64(0), TextAt(r, 1), TextAt(r, 2), TextAt(r, 3),
                    TextAt(r, 4), BuildSearchSnippet(TextAt(r, 5), q), TextAt(r, 6)));
            return hits;
        }
        catch (SqliteException ex) when (ct.IsCancellationRequested && ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
        {
            throw new OperationCanceledException("搜索已取消", ex, ct);
        }
    }

    public string? BuildConversationMarkdownExport(string conversationId)
    {
        var conv = GetConversation(conversationId);
        if (conv is null) return null;

        var members = GetMembers(conversationId);
        var messages = ReadHistory(conversationId);
        var sb = new System.Text.StringBuilder();

        sb.AppendLine($"# {conv.Title}");
        sb.AppendLine();
        sb.AppendLine($"- **会话类型**: {(conv.Kind == ConversationKinds.Group ? $"多智能体群聊 (`{conv.GroupMode}`)" : "单聊")}");
        sb.AppendLine($"- **工作目录**: `{conv.WorkspacePath}`");
        if (!string.IsNullOrWhiteSpace(conv.BranchName))
            sb.AppendLine($"- **Worktree 分支**: `{conv.BranchName}`");
        sb.AppendLine($"- **参与成员**: {string.Join("、", members.Select(m => $"{m.EffectiveName} (@{m.EffectiveHandle})"))}");
        sb.AppendLine($"- **导出时间**: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();

        foreach (var m in messages)
        {
            sb.AppendLine($"### {m.SenderName} ({m.CreatedAt})");
            if (m.SenderType == "agent" && (m.DurationMs > 0 || (long)m.InputTokens + m.OutputTokens > 0))
            {
                sb.AppendLine($"> 耗时 {m.DurationMs / 1000.0:F1}s · Tokens {(long)m.InputTokens + m.OutputTokens}{(m.CostUsd > 0 ? $" · ${m.CostUsd:F4}" : "")}");
                sb.AppendLine();
            }
            sb.AppendLine(m.Content);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string BuildSearchSnippet(string text, string query)
    {
        var source = text.AsSpan().Trim();
        var index = source.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        var start = Math.Max(0, index - 48);
        var end = Math.Min(source.Length, start + (index < 0 ? 160 : 170));
        if (start > 0 && char.IsLowSurrogate(source[start])) start--;
        if (end < source.Length && char.IsHighSurrogate(source[end - 1])) end--;
        var snippet = source[start..end].ToString().Replace('\r', ' ').Replace('\n', ' ');
        return (start > 0 ? "..." : "") + snippet + (end < source.Length ? "..." : "");
    }
}
