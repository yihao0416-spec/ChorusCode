using System.Text.Json;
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
            Cache = SqliteCacheMode.Shared
        }.ToString();

        _secrets = new AgentSecrets(dataDirectory);
        InitializeSchema();
        InitializeWorkspacePreferences();
        InitializeRuns();
        InitializeUsage();
        InitializeSwitching();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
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
                """;
            cmd.ExecuteNonQuery();

            EnsureColumnExists(conn, "messages", "attachments_json", "TEXT NOT NULL DEFAULT '[]'");
            EnsureColumnExists(conn, "messages", "duration_ms", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "messages", "input_tokens", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "messages", "output_tokens", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "messages", "cost_usd", "REAL NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "messages", "model_used", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "messages", "model_route", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "messages", "sender_member_id", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "messages", "blocks_json", "TEXT NOT NULL DEFAULT '[]'");
            EnsureColumnExists(conn, "agents", "auth_status", "TEXT NOT NULL DEFAULT 'unknown'");
            EnsureColumnExists(conn, "agents", "auth_summary", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "agents", "custom_base_url", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "delegation_tasks", "dependencies", "TEXT NOT NULL DEFAULT '[]'");
            EnsureColumnExists(conn, "delegation_tasks", "accepted", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "delegation_tasks", "previous_result", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "agents", "custom_api_key", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "agents", "env_vars_json", "TEXT NOT NULL DEFAULT '{}'");
            EnsureColumnExists(conn, "agents", "cli_default_model", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "agents", "available_models_json", "TEXT NOT NULL DEFAULT '[]'");
            EnsureColumnExists(conn, "agents", "model_discovery_status", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "agents", "protocol", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "conversation_members", "model_override", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "conversation_members", "reasoning_effort_override", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "conversation_members", "display_name", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "conversation_members", "member_handle", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "conversation_members", "role_key", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "custom_presets", "max_auto_hops", "INTEGER NOT NULL DEFAULT 3");
            EnsureColumnExists(conn, "custom_presets", "require_stage_approval", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "conversations", "require_stage_approval", "INTEGER NOT NULL DEFAULT 0");
            MigrateDropConversationMembersUniqueConstraint(conn);
            MigrateCustomPresetIds(conn);
            MigrateFullStackPreset(conn);
            _secrets.Migrate(conn);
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

    private static void EnsureColumnExists(SqliteConnection conn, string table, string column, string definition)
    {
        using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }
        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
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

    // ---- Agents ----

    public List<AgentConfig> GetAgents()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, handle, driver, command_path, command_args_json, default_model,
                   permission_mode, color, enabled, installed, version, status_message, is_custom,
                   auth_status, auth_summary, custom_base_url, custom_api_key, env_vars_json,
                   cli_default_model, available_models_json, model_discovery_status, protocol
            FROM agents
            ORDER BY is_custom ASC, name ASC;
            """;
        using var reader = cmd.ExecuteReader();
        var list = new List<AgentConfig>();
        while (reader.Read())
        {
            list.Add(ReadAgent(reader));
        }
        return list;
    }

    public AgentConfig? GetAgent(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, handle, driver, command_path, command_args_json, default_model,
                   permission_mode, color, enabled, installed, version, status_message, is_custom,
                   auth_status, auth_summary, custom_base_url, custom_api_key, env_vars_json,
                   cli_default_model, available_models_json, model_discovery_status, protocol
            FROM agents WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadAgent(reader) : null;
    }

    public void UpsertAgent(AgentConfig agent)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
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
    }

    public bool SaveAgentProbe(AgentConfig result, AgentConfig? original)
    {
        lock (_writeLock)
        {
            var current = GetAgent(result.Id);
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
            UpsertAgent(result);
            return true;
        }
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

    private AgentConfig ReadAgent(SqliteDataReader r)
    {
        var argsJson = r.GetString(5);
        List<string> args;
        try
        {
            args = JsonSerializer.Deserialize<List<string>>(argsJson) ?? [];
        }
        catch
        {
            args = [];
        }

        Dictionary<string, string> envVars;
        try
        {
            envVars = JsonSerializer.Deserialize<Dictionary<string, string>>(_secrets.Read(r.GetString(18))) ?? [];
        }
        catch (JsonException)
        {
            envVars = [];
        }

        List<AgentModelOption> availableModels;
        try
        {
            availableModels = JsonSerializer.Deserialize<List<AgentModelOption>>(r.GetString(20)) ?? [];
        }
        catch
        {
            availableModels = [];
        }

        _ = Enum.TryParse<AgentDriverType>(r.GetString(3), ignoreCase: true, out var driver);
        var agent = new AgentConfig
        {
            Id = r.GetString(0),
            Name = r.GetString(1),
            Handle = r.GetString(2),
            Driver = driver,
            CommandPath = r.GetString(4),
            CommandArgs = args,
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
            EnvVars = envVars,
            CliDefaultModel = r.GetString(19),
            AvailableModels = availableModels,
            ModelDiscoveryStatus = r.GetString(21),
            Protocol = r.GetString(22)
        };
        AgentCollab.Server.Drivers.CliCatalog.Enrich(agent);
        return agent;
    }

    // ---- Conversations ----

    public List<Conversation> GetConversations()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, kind, group_mode, max_auto_hops, workspace_path, worktree_path, branch_name, created_at, updated_at, require_stage_approval
            FROM conversations
            ORDER BY updated_at DESC;
            """;
        using var reader = cmd.ExecuteReader();
        var list = new List<Conversation>();
        while (reader.Read())
        {
            list.Add(ReadConversation(reader));
        }
        return list;
    }

    public Conversation? GetConversation(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, kind, group_mode, max_auto_hops, workspace_path, worktree_path, branch_name, created_at, updated_at, require_stage_approval
            FROM conversations WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadConversation(reader) : null;
    }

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
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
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
            tx.Commit();
        }
    }

    private static void InsertConversationNoLock(SqliteConnection conn, Conversation conv, SqliteTransaction? transaction = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO conversations (
                id, title, kind, group_mode, max_auto_hops, require_stage_approval, workspace_path, worktree_path, branch_name, created_at, updated_at
            ) VALUES (
                $id, $title, $kind, $groupMode, $maxAutoHops, $requireStageApproval, $workspacePath, $worktreePath, $branchName, $createdAt, $updatedAt
            );
            """;
        cmd.Parameters.AddWithValue("$id", conv.Id);
        cmd.Parameters.AddWithValue("$title", conv.Title);
        cmd.Parameters.AddWithValue("$kind", conv.Kind);
        cmd.Parameters.AddWithValue("$groupMode", conv.GroupMode);
        cmd.Parameters.AddWithValue("$maxAutoHops", conv.MaxAutoHops);
        cmd.Parameters.AddWithValue("$requireStageApproval", conv.RequireStageApproval ? 1 : 0);
        cmd.Parameters.AddWithValue("$workspacePath", conv.WorkspacePath);
        cmd.Parameters.AddWithValue("$worktreePath", conv.WorktreePath);
        cmd.Parameters.AddWithValue("$branchName", conv.BranchName);
        cmd.Parameters.AddWithValue("$createdAt", conv.CreatedAt);
        cmd.Parameters.AddWithValue("$updatedAt", conv.UpdatedAt);
        cmd.ExecuteNonQuery();
    }

    public void UpdateConversation(Conversation conv)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE conversations SET
                    title = $title,
                    group_mode = $groupMode,
                    max_auto_hops = $maxAutoHops,
                    require_stage_approval = $requireStageApproval,
                    workspace_path = $workspacePath,
                    worktree_path = $worktreePath,
                    branch_name = $branchName,
                    updated_at = $updatedAt
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", conv.Id);
            cmd.Parameters.AddWithValue("$title", conv.Title);
            cmd.Parameters.AddWithValue("$groupMode", conv.GroupMode);
            cmd.Parameters.AddWithValue("$maxAutoHops", conv.MaxAutoHops);
            cmd.Parameters.AddWithValue("$requireStageApproval", conv.RequireStageApproval ? 1 : 0);
            cmd.Parameters.AddWithValue("$workspacePath", conv.WorkspacePath);
            cmd.Parameters.AddWithValue("$worktreePath", conv.WorktreePath);
            cmd.Parameters.AddWithValue("$branchName", conv.BranchName);
            cmd.Parameters.AddWithValue("$updatedAt", conv.UpdatedAt);
            cmd.ExecuteNonQuery();
        }
    }

    public void TouchConversation(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE conversations SET updated_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public bool DeleteConversation(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM conversations WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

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

    public List<ConversationMember> GetMembers(string? conversationId = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, m.conversation_id, m.agent_id, m.role_prompt, m.is_moderator, m.sort_order,
                   m.provider_session_id, m.last_seen_message_id, m.worktree_path, m.model_override,
                   m.display_name, m.member_handle,
                   a.name, a.handle, a.color, a.driver, a.installed, a.enabled,
                   a.default_model, a.cli_default_model, a.auth_status,
                   m.reasoning_effort_override, m.role_key
            FROM conversation_members m
            JOIN agents a ON a.id = m.agent_id
            """ + (conversationId is null ? "" : " WHERE m.conversation_id = $convId") + """
             ORDER BY m.conversation_id, m.sort_order ASC, m.display_name ASC, a.name ASC;
            """;
        if (conversationId is not null) cmd.Parameters.AddWithValue("$convId", conversationId);
        using var reader = cmd.ExecuteReader();
        var list = new List<ConversationMember>();
        while (reader.Read())
        {
            list.Add(ReadMember(reader));
        }
        return list;
    }

    public ConversationMember? GetMember(string memberId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, m.conversation_id, m.agent_id, m.role_prompt, m.is_moderator, m.sort_order,
                   m.provider_session_id, m.last_seen_message_id, m.worktree_path, m.model_override,
                   m.display_name, m.member_handle,
                   a.name, a.handle, a.color, a.driver, a.installed, a.enabled,
                   a.default_model, a.cli_default_model, a.auth_status,
                   m.reasoning_effort_override, m.role_key
            FROM conversation_members m
            JOIN agents a ON a.id = m.agent_id
            WHERE m.id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", memberId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMember(reader) : null;
    }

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
            var sets = new List<string>();
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(agentId))
            {
                sets.Add("agent_id = $agentId");
                cmd.Parameters.AddWithValue("$agentId", agentId.Trim());
            }
            if (rolePrompt is not null)
            {
                sets.Add("role_prompt = $rolePrompt");
                cmd.Parameters.AddWithValue("$rolePrompt", rolePrompt);
            }
            if (isModerator is not null)
            {
                sets.Add("is_moderator = $isMod");
                cmd.Parameters.AddWithValue("$isMod", isModerator.Value ? 1 : 0);
            }
            if (clearSession)
            {
                sets.Add("provider_session_id = ''");
            }
            else if (providerSessionId is not null)
            {
                sets.Add("provider_session_id = $sess");
                cmd.Parameters.AddWithValue("$sess", providerSessionId);
            }
            if (lastSeenMessageId is not null)
            {
                sets.Add("last_seen_message_id = $seen");
                cmd.Parameters.AddWithValue("$seen", lastSeenMessageId.Value);
            }
            if (modelOverride is not null)
            {
                sets.Add("model_override = $modelOverride");
                cmd.Parameters.AddWithValue("$modelOverride", modelOverride.Trim());
            }
            if (reasoningEffortOverride is not null)
            {
                sets.Add("reasoning_effort_override = $effortOverride");
                cmd.Parameters.AddWithValue("$effortOverride", reasoningEffortOverride.Trim());
            }
            if (displayName is not null)
            {
                sets.Add("display_name = $displayName");
                cmd.Parameters.AddWithValue("$displayName", displayName.Trim());
            }
            if (memberHandle is not null)
            {
                sets.Add("member_handle = $memberHandle");
                cmd.Parameters.AddWithValue("$memberHandle", memberHandle.Trim());
            }
            if (roleKey is not null)
            {
                sets.Add("role_key = $roleKey");
                cmd.Parameters.AddWithValue("$roleKey", roleKey.Trim());
            }
            if (sets.Count == 0) return;

            cmd.CommandText = $"UPDATE conversation_members SET {string.Join(", ", sets)} WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", memberId);
            cmd.ExecuteNonQuery();
        }
    }

    public bool DeleteMessage(long messageId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM messages WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", messageId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void ClearOtherModerators(string conversationId, string keepMemberId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE conversation_members SET is_moderator = 0 WHERE conversation_id = $convId AND id <> $keepId;";
            cmd.Parameters.AddWithValue("$convId", conversationId);
            cmd.Parameters.AddWithValue("$keepId", keepMemberId);
            cmd.ExecuteNonQuery();
        }
    }

    public bool DeleteMember(string conversationId, string memberId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM conversation_members
                WHERE conversation_id = $convId AND id = $id
                  AND (SELECT COUNT(*) FROM conversation_members WHERE conversation_id = $convId) > 1;
                """;
            cmd.Parameters.AddWithValue("$convId", conversationId);
            cmd.Parameters.AddWithValue("$id", memberId);
            if (cmd.ExecuteNonQuery() > 0) return true;

            using var check = conn.CreateCommand();
            check.CommandText = "SELECT 1 FROM conversation_members WHERE conversation_id = $convId AND id = $id;";
            check.Parameters.AddWithValue("$convId", conversationId);
            check.Parameters.AddWithValue("$id", memberId);
            if (check.ExecuteScalar() is null) return false;
            throw new InvalidOperationException("Cannot delete the last member of a conversation.");
        }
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

    public List<ChatMessage> GetMessages(string conversationId, long afterId = 0, long beforeId = long.MaxValue, int limit = -1, bool newestFirst = false)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, conversation_id, sender_type, sender_agent_id, sender_name, sender_color,
                   content, thinking, tool_calls_json, status, hop_depth, parent_message_id, created_at,
                   attachments_json, duration_ms, input_tokens, output_tokens, cost_usd, model_used, sender_member_id, model_route, blocks_json
            FROM messages
            WHERE conversation_id = $convId AND id > $afterId AND id < $beforeId
            ORDER BY id {(newestFirst ? "DESC" : "ASC")} LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$convId", conversationId);
        cmd.Parameters.AddWithValue("$afterId", afterId);
        cmd.Parameters.AddWithValue("$beforeId", beforeId);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var list = new List<ChatMessage>();
        while (reader.Read())
        {
            list.Add(ReadMessage(reader));
        }
        if (newestFirst) list.Reverse();
        return list;
    }

    public MessagePage GetMessagePage(string id, long? before = null, long? after = null)
    {
        var messages = GetMessages(id, after ?? 0, before ?? long.MaxValue, limit: 50, newestFirst: after is null);
        if (messages.Count == 0) return new([], [], false, false);
        var first = messages[0].Id;
        var last = messages[^1].Id;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM messages WHERE conversation_id=$id AND id<$first),
                   EXISTS(SELECT 1 FROM messages WHERE conversation_id=$id AND id>$last)
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$first", first);
        cmd.Parameters.AddWithValue("$last", last);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new(messages, GetCheckpoints(id, first, last), reader.GetBoolean(0), reader.GetBoolean(1));
    }

    public string? GetLastViewed()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key='last_viewed' AND value IN (SELECT id FROM conversations)";
        return cmd.ExecuteScalar() as string;
    }

    public void SetLastViewed(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO app_settings(key,value) SELECT 'last_viewed',id FROM conversations WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public ChatMessage? GetMessage(long messageId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, conversation_id, sender_type, sender_agent_id, sender_name, sender_color,
                   content, thinking, tool_calls_json, status, hop_depth, parent_message_id, created_at,
                   attachments_json, duration_ms, input_tokens, output_tokens, cost_usd, model_used, sender_member_id, model_route, blocks_json
            FROM messages WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", messageId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMessage(reader) : null;
    }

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
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM run_progress WHERE room=$convId";
            cmd.Parameters.AddWithValue("$convId", conversationId);
            cmd.ExecuteNonQuery();
            cmd.CommandText = "DELETE FROM messages WHERE conversation_id = $convId AND id > $keepId;";
            cmd.Parameters.AddWithValue("$keepId", keepInclusiveMessageId);
            var deleted = cmd.ExecuteNonQuery();

            using var cpDel = conn.CreateCommand();
            cpDel.Transaction = tx;
            cpDel.CommandText = "DELETE FROM checkpoints WHERE conversation_id = $convId AND message_id > $keepId;";
            cpDel.Parameters.AddWithValue("$convId", conversationId);
            cpDel.Parameters.AddWithValue("$keepId", keepInclusiveMessageId);
            cpDel.ExecuteNonQuery();

            using var memReset = conn.CreateCommand();
            memReset.Transaction = tx;
            memReset.CommandText = "UPDATE conversation_members SET last_seen_message_id = MIN(last_seen_message_id, $keepId) WHERE conversation_id = $convId;";
            memReset.Parameters.AddWithValue("$convId", conversationId);
            memReset.Parameters.AddWithValue("$keepId", keepInclusiveMessageId);
            memReset.ExecuteNonQuery();

            tx.Commit();
            return deleted;
        }
    }

    private static ChatMessage ReadMessage(SqliteDataReader r)
    {
        var status = r.GetString(9);
        var content = r.GetString(6);
        return new()
        {
            Id = r.GetInt64(0),
            ConversationId = r.GetString(1),
            SenderType = r.GetString(2),
            SenderAgentId = r.GetString(3),
            SenderName = r.GetString(4),
            SenderColor = r.GetString(5),
            Content = content,
            Thinking = r.GetString(7),
            ToolCallsJson = r.GetString(8),
            Status = status,
            FailureKind = status == MessageStatuses.Error ? AgentFailover.Classify(content) ?? string.Empty : string.Empty,
            HopDepth = r.GetInt32(10),
            ParentMessageId = r.IsDBNull(11) ? null : r.GetInt64(11),
            CreatedAt = r.GetString(12),
            AttachmentsJson = r.IsDBNull(13) ? "[]" : r.GetString(13),
            DurationMs = r.IsDBNull(14) ? 0 : r.GetInt64(14),
            InputTokens = r.IsDBNull(15) ? 0 : r.GetInt32(15),
            OutputTokens = r.IsDBNull(16) ? 0 : r.GetInt32(16),
            CostUsd = r.IsDBNull(17) ? 0 : r.GetDouble(17),
            ModelUsed = r.FieldCount > 18 && !r.IsDBNull(18) ? r.GetString(18) : string.Empty,
            SenderMemberId = r.FieldCount > 19 && !r.IsDBNull(19) ? r.GetString(19) : string.Empty,
            ModelRoute = r.FieldCount > 20 && !r.IsDBNull(20) ? r.GetString(20) : string.Empty,
            BlocksJson = r.FieldCount > 21 && !r.IsDBNull(21) ? r.GetString(21) : "[]"
        };
    }

    // ---- Delegation Tasks ----

    public List<DelegationTask> GetTasks(string conversationId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.id, t.conversation_id, t.parent_agent_id, t.target_agent_id,
                   COALESCE(a.name, t.target_agent_id), COALESCE(a.color, '#60A5FA'),
                   t.title, t.prompt, t.use_worktree, t.working_directory, t.branch_name,
                   t.status, t.result_summary, t.child_conversation_id, t.created_at, t.completed_at,
                   t.dependencies,t.accepted,t.previous_result
            FROM delegation_tasks t
            LEFT JOIN agents a ON a.id = t.target_agent_id
            WHERE t.conversation_id = $convId
            ORDER BY t.created_at DESC;
            """;
        cmd.Parameters.AddWithValue("$convId", conversationId);
        using var reader = cmd.ExecuteReader();
        var list = new List<DelegationTask>();
        while (reader.Read())
        {
            list.Add(ReadTask(reader));
        }
        return list;
    }

    public List<string> GetActiveTaskDirectories()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT working_directory FROM delegation_tasks
            WHERE status IN ($running, $queued) AND working_directory <> '';
            """;
        cmd.Parameters.AddWithValue("$running", TaskStatuses.Running);
        cmd.Parameters.AddWithValue("$queued", TaskStatuses.Queued);
        using var reader = cmd.ExecuteReader();
        var directories = new List<string>();
        while (reader.Read()) directories.Add(reader.GetString(0));
        return directories;
    }

    public DelegationTask? GetTask(string taskId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.id, t.conversation_id, t.parent_agent_id, t.target_agent_id,
                   COALESCE(a.name, t.target_agent_id), COALESCE(a.color, '#60A5FA'),
                   t.title, t.prompt, t.use_worktree, t.working_directory, t.branch_name,
                   t.status, t.result_summary, t.child_conversation_id, t.created_at, t.completed_at,
                   t.dependencies,t.accepted,t.previous_result
            FROM delegation_tasks t
            LEFT JOIN agents a ON a.id = t.target_agent_id
            WHERE t.id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", taskId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTask(reader) : null;
    }

    public void InsertTask(DelegationTask task)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO delegation_tasks (
                    id, conversation_id, parent_agent_id, target_agent_id, title, prompt,
                    use_worktree, working_directory, branch_name, status, result_summary,
                    child_conversation_id, created_at, completed_at, dependencies
                ) VALUES (
                    $id, $convId, $parentAgent, $targetAgent, $title, $prompt,
                    $useWt, $workdir, $branch, $status, $summary,
                    $childConv, $createdAt, $completedAt, $dependencies
                );
                """;
            cmd.Parameters.AddWithValue("$id", task.Id);
            cmd.Parameters.AddWithValue("$convId", task.ConversationId);
            cmd.Parameters.AddWithValue("$parentAgent", task.ParentAgentId);
            cmd.Parameters.AddWithValue("$targetAgent", task.TargetAgentId);
            cmd.Parameters.AddWithValue("$title", task.Title);
            cmd.Parameters.AddWithValue("$prompt", task.Prompt);
            cmd.Parameters.AddWithValue("$useWt", task.UseWorktree ? 1 : 0);
            cmd.Parameters.AddWithValue("$workdir", task.WorkingDirectory);
            cmd.Parameters.AddWithValue("$branch", task.BranchName);
            cmd.Parameters.AddWithValue("$status", task.Status);
            cmd.Parameters.AddWithValue("$summary", task.ResultSummary);
            cmd.Parameters.AddWithValue("$childConv", task.ChildConversationId);
            cmd.Parameters.AddWithValue("$createdAt", task.CreatedAt);
            cmd.Parameters.AddWithValue("$completedAt", task.CompletedAt);
            cmd.Parameters.AddWithValue("$dependencies", JsonSerializer.Serialize(task.Dependencies));
            cmd.ExecuteNonQuery();
        }
    }

    public bool TransitionTask(string taskId, string from, bool accept)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = accept
                ? "UPDATE delegation_tasks SET accepted=1 WHERE id=$id AND status=$from AND accepted=0"
                : """
                  UPDATE delegation_tasks SET status='running',accepted=0,previous_result=result_summary,result_summary='',completed_at=''
                  WHERE id=$id AND status=$from;
                  """;
            cmd.Parameters.AddWithValue("$id", taskId);
            cmd.Parameters.AddWithValue("$from", from);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    public void UpdateTask(string taskId, string status, string resultSummary, string? branchName = null, string? workingDirectory = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            var completedAt = status is TaskStatuses.Completed or TaskStatuses.Failed or TaskStatuses.Cancelled
                ? DateTimeOffset.UtcNow.ToString("O")
                : "";
            cmd.CommandText = """
                UPDATE delegation_tasks SET
                    status = $status,
                    result_summary = $summary,
                    branch_name = COALESCE($branch, branch_name),
                    working_directory = COALESCE($workdir, working_directory),
                    completed_at = CASE WHEN $completedAt <> '' THEN $completedAt ELSE completed_at END
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", taskId);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$summary", resultSummary);
            cmd.Parameters.AddWithValue("$branch", (object?)branchName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$workdir", (object?)workingDirectory ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$completedAt", completedAt);
            cmd.ExecuteNonQuery();
        }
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

    public AppSettings GetAppSettings()
    {
        using var conn = OpenConnection();
        return ReadAppSettings(conn);
    }

    private static AppSettings ReadAppSettings(SqliteConnection conn, SqliteTransaction? transaction = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", AppSettingsKey);
        var raw = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new AppSettings();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<AppSettings>(raw, SettingsJsonOptions);
            return (parsed ?? new AppSettings()).Normalized();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public AppSettings SaveAppSettings(AppSettings settings)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            return SaveAppSettingsNoLock(conn, settings);
        }
    }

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

    public string? GetCachedTranslation(string cacheKey)
    {
        if (string.IsNullOrEmpty(cacheKey)) return null;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT translated FROM thinking_translations WHERE cache_key = $key LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", cacheKey);
        return cmd.ExecuteScalar() as string;
    }

    public void SaveCachedTranslation(string cacheKey, string translated)
    {
        if (string.IsNullOrEmpty(cacheKey) || string.IsNullOrEmpty(translated)) return;
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO thinking_translations (cache_key, translated, created_at)
                VALUES ($key, $translated, $createdAt)
                ON CONFLICT(cache_key) DO UPDATE SET translated = excluded.translated, created_at = excluded.created_at;
                """;
            cmd.Parameters.AddWithValue("$key", cacheKey);
            cmd.Parameters.AddWithValue("$translated", translated);
            cmd.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();

            cmd.CommandText = "SELECT COUNT(*) FROM thinking_translations;";
            cmd.Parameters.Clear();
            var count = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            if (count > 4000)
            {
                cmd.CommandText = """
                    DELETE FROM thinking_translations WHERE cache_key IN (
                        SELECT cache_key FROM thinking_translations ORDER BY created_at ASC LIMIT $drop
                    );
                    """;
                cmd.Parameters.AddWithValue("$drop", count - 4000);
                cmd.ExecuteNonQuery();
            }
        }
    }

    // ---- Checkpoints ----

    public void InsertCheckpoint(CheckpointRecord cp)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO checkpoints (
                    id, conversation_id, message_id, git_ref, head_sha, working_directory, summary, created_at
                ) VALUES (
                    $id, $convId, $msgId, $gitRef, $headSha, $workdir, $summary, $createdAt
                );
                """;
            cmd.Parameters.AddWithValue("$id", cp.Id);
            cmd.Parameters.AddWithValue("$convId", cp.ConversationId);
            cmd.Parameters.AddWithValue("$msgId", cp.MessageId);
            cmd.Parameters.AddWithValue("$gitRef", cp.GitRef);
            cmd.Parameters.AddWithValue("$headSha", cp.HeadSha);
            cmd.Parameters.AddWithValue("$workdir", cp.WorkingDirectory);
            cmd.Parameters.AddWithValue("$summary", cp.Summary);
            cmd.Parameters.AddWithValue("$createdAt", cp.CreatedAt);
            cmd.ExecuteNonQuery();
        }
    }

    public List<CheckpointRecord> GetCheckpoints(string conversationId, long first = 0, long last = long.MaxValue)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, conversation_id, message_id, git_ref, head_sha, working_directory, summary, created_at
            FROM checkpoints
            WHERE conversation_id = $convId AND message_id BETWEEN $first AND $last
            ORDER BY message_id ASC;
            """;
        cmd.Parameters.AddWithValue("$first", first);
        cmd.Parameters.AddWithValue("$last", last);
        cmd.Parameters.AddWithValue("$convId", conversationId);
        using var r = cmd.ExecuteReader();
        var list = new List<CheckpointRecord>();
        while (r.Read())
        {
            list.Add(ReadCheckpoint(r));
        }
        return list;
    }

    public bool DeleteCheckpoint(string id, string conversationId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM checkpoints WHERE id=$id AND conversation_id=$conv";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$conv", conversationId);
        return cmd.ExecuteNonQuery() == 1;
    }

    public CheckpointRecord? GetCheckpoint(string checkpointId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, conversation_id, message_id, git_ref, head_sha, working_directory, summary, created_at
            FROM checkpoints WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", checkpointId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadCheckpoint(r) : null;
    }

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

    public void InsertArenaRun(ArenaRun run)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO arena_runs (
                    id, conversation_id, title, prompt, workspace_path,
                    task_a_id, task_b_id, agent_a_id, agent_b_id, agent_a_name, agent_b_name,
                    branch_a, branch_b, worktree_a, worktree_b, status, winner_branch, created_at
                ) VALUES (
                    $id, $convId, $title, $prompt, $ws,
                    $taskA, $taskB, $agentA, $agentB, $agentAName, $agentBName,
                    $branchA, $branchB, $wtA, $wtB, $status, $winner, $createdAt
                );
                """;
            cmd.Parameters.AddWithValue("$id", run.Id);
            cmd.Parameters.AddWithValue("$convId", run.ConversationId);
            cmd.Parameters.AddWithValue("$title", run.Title);
            cmd.Parameters.AddWithValue("$prompt", run.Prompt);
            cmd.Parameters.AddWithValue("$ws", run.WorkspacePath);
            cmd.Parameters.AddWithValue("$taskA", run.TaskAId);
            cmd.Parameters.AddWithValue("$taskB", run.TaskBId);
            cmd.Parameters.AddWithValue("$agentA", run.AgentAId);
            cmd.Parameters.AddWithValue("$agentB", run.AgentBId);
            cmd.Parameters.AddWithValue("$agentAName", run.AgentAName);
            cmd.Parameters.AddWithValue("$agentBName", run.AgentBName);
            cmd.Parameters.AddWithValue("$branchA", run.BranchA);
            cmd.Parameters.AddWithValue("$branchB", run.BranchB);
            cmd.Parameters.AddWithValue("$wtA", run.WorktreeA);
            cmd.Parameters.AddWithValue("$wtB", run.WorktreeB);
            cmd.Parameters.AddWithValue("$status", run.Status);
            cmd.Parameters.AddWithValue("$winner", run.WinnerBranch);
            cmd.Parameters.AddWithValue("$createdAt", run.CreatedAt);
            cmd.ExecuteNonQuery();
        }
    }

    public List<ArenaRun> GetArenaRuns()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, conversation_id, title, prompt, workspace_path,
                   task_a_id, task_b_id, agent_a_id, agent_b_id, agent_a_name, agent_b_name,
                   branch_a, branch_b, worktree_a, worktree_b, status, winner_branch, created_at
            FROM arena_runs ORDER BY created_at DESC LIMIT 30;
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<ArenaRun>();
        while (r.Read()) list.Add(ReadArenaRun(r));
        return list;
    }

    public ArenaRun? GetArenaRun(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, conversation_id, title, prompt, workspace_path,
                   task_a_id, task_b_id, agent_a_id, agent_b_id, agent_a_name, agent_b_name,
                   branch_a, branch_b, worktree_a, worktree_b, status, winner_branch, created_at
            FROM arena_runs WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadArenaRun(r) : null;
    }

    public void UpdateArenaRun(string id, string status, string winnerBranch = "")
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE arena_runs SET status = $status, winner_branch = $winner WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$winner", winnerBranch);
            cmd.ExecuteNonQuery();
        }
    }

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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var filter = string.IsNullOrWhiteSpace(conversationId) ? "" : "AND m.conversation_id = $convId";
        cmd.CommandText = $"""
            SELECT m.sender_agent_id,
                   COALESCE(a.name, m.sender_name),
                   COALESCE(a.color, m.sender_color),
                   COUNT(*) AS turns,
                   SUM(m.duration_ms) AS total_ms,
                   SUM(m.input_tokens) AS total_in,
                   SUM(m.output_tokens) AS total_out,
                   SUM(m.cost_usd) AS total_cost
            FROM messages m
            LEFT JOIN agents a ON a.id = m.sender_agent_id
            WHERE m.sender_type = 'agent' {filter}
            GROUP BY m.sender_agent_id
            ORDER BY turns DESC, total_ms DESC;
            """;
        if (!string.IsNullOrWhiteSpace(conversationId))
            cmd.Parameters.AddWithValue("$convId", conversationId);

        var byAgent = new List<AgentUsageStat>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            byAgent.Add(new AgentUsageStat(
                AgentId: r.IsDBNull(0) ? "" : r.GetString(0),
                AgentName: r.IsDBNull(1) ? "Agent" : r.GetString(1),
                AgentColor: r.IsDBNull(2) ? "#6366F1" : r.GetString(2),
                Turns: r.GetInt32(3),
                TotalDurationMs: r.IsDBNull(4) ? 0 : r.GetInt64(4),
                TotalInputTokens: r.IsDBNull(5) ? 0 : r.GetInt64(5),
                TotalOutputTokens: r.IsDBNull(6) ? 0 : r.GetInt64(6),
                TotalCostUsd: r.IsDBNull(7) ? 0 : r.GetDouble(7)
            ));
        }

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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, category, content, created_at FROM prompt_recipes ORDER BY created_at DESC;";
        using var r = cmd.ExecuteReader();
        var list = new List<PromptRecipe>();
        while (r.Read())
        {
            list.Add(new PromptRecipe
            {
                Id = r.GetString(0),
                Title = r.GetString(1),
                Category = r.GetString(2),
                Content = r.GetString(3),
                CreatedAt = r.GetString(4)
            });
        }
        return list;
    }

    private void EnsureDefaultPromptRecipesSeeded()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var check = conn.CreateCommand();
            check.CommandText = "SELECT value FROM app_settings WHERE key = 'recipes_seeded';";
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
                InsertOrUpdatePromptNoLock(conn, rec);

            using var mark = conn.CreateCommand();
            mark.CommandText = "INSERT OR REPLACE INTO app_settings (key, value) VALUES ('recipes_seeded', '1');";
            mark.ExecuteNonQuery();
        }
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

    private static void InsertOrUpdatePromptNoLock(SqliteConnection conn, PromptRecipe recipe, SqliteTransaction? transaction = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO prompt_recipes (id, title, category, content, created_at)
            VALUES ($id, $title, $cat, $content, $createdAt)
            ON CONFLICT(id) DO UPDATE SET
                title = excluded.title,
                category = excluded.category,
                content = excluded.content;
            """;
        cmd.Parameters.AddWithValue("$id", recipe.Id);
        cmd.Parameters.AddWithValue("$title", recipe.Title.Trim());
        cmd.Parameters.AddWithValue("$cat", string.IsNullOrWhiteSpace(recipe.Category) ? "通用" : recipe.Category.Trim());
        cmd.Parameters.AddWithValue("$content", recipe.Content);
        cmd.Parameters.AddWithValue("$createdAt", recipe.CreatedAt);
        cmd.ExecuteNonQuery();
    }

    public bool DeletePromptRecipe(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM prompt_recipes WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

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

    public List<TeamPreset> GetCustomPresets()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, description, group_mode, use_worktree, roles_json, max_auto_hops, require_stage_approval FROM custom_presets ORDER BY created_at DESC;";
        using var r = cmd.ExecuteReader();
        var list = new List<TeamPreset>();
        while (r.Read()) list.Add(ReadCustomPreset(r));
        return list;
    }

    private static TeamPreset ReadCustomPreset(SqliteDataReader r)
    {
        List<PresetRoleTemplate> roles;
        try
        {
            roles = JsonSerializer.Deserialize<List<PresetRoleTemplate>>(r.GetString(5), SettingsJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            roles = [];
        }
        return new TeamPreset(
            Id: r.GetString(0),
            Name: r.GetString(1),
            Description: r.GetString(2),
            GroupMode: r.GetString(3),
            UseWorktree: r.GetInt32(4) != 0,
            Roles: roles,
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
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var prompt in prompts)
            {
                SetPromptRecipeDefaults(prompt);
                InsertOrUpdatePromptNoLock(conn, prompt, tx);
            }
            foreach (var preset in presets)
                UpsertCustomPresetNoLock(conn, preset, tx);
            tx.Commit();
        }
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

    public bool DeleteCustomPreset(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM custom_presets WHERE id = $id COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // ---- Global Full-Text Search & Markdown Export ----

    public List<GlobalSearchHit> SearchMessagesGlobal(string query, int limit = 50, string? project = null, string? role = null)
    {
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return [];

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var likePattern = $"%{EscapeLike(q)}%";
        cmd.CommandText = """
            SELECT m.id, m.conversation_id, c.title, m.sender_name, m.sender_type, m.content, m.thinking, m.created_at
            FROM messages m
            JOIN conversations c ON c.id = m.conversation_id
            WHERE (m.content LIKE $q ESCAPE '\'
               OR m.thinking LIKE $q ESCAPE '\'
               OR c.title LIKE $q ESCAPE '\')
               AND ($project='' OR c.workspace_path=$project COLLATE NOCASE)
               AND ($role='' OR instr(lower(m.sender_name),lower($role))>0)
            ORDER BY m.id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", likePattern);
        cmd.Parameters.AddWithValue("$project", project ?? "");
        cmd.Parameters.AddWithValue("$role", role?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));

        var hits = new List<GlobalSearchHit>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var content = r.GetString(5);
            var thinking = r.GetString(6);
            var src = content.Contains(q, StringComparison.OrdinalIgnoreCase) ? content
                : thinking.Contains(q, StringComparison.OrdinalIgnoreCase) ? thinking
                : content;
            hits.Add(new GlobalSearchHit(
                MessageId: r.GetInt64(0),
                ConversationId: r.GetString(1),
                ConversationTitle: r.GetString(2),
                SenderName: r.GetString(3),
                SenderType: r.GetString(4),
                Snippet: BuildSearchSnippet(src, q),
                CreatedAt: r.GetString(7)
            ));
        }
        return hits;
    }

    public string? BuildConversationMarkdownExport(string conversationId)
    {
        var conv = GetConversation(conversationId);
        if (conv is null) return null;

        var members = GetMembers(conversationId);
        var messages = GetMessages(conversationId);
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

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string BuildSearchSnippet(string text, string query)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var flat = text.Replace("\r", " ").Replace("\n", " ").Trim();
        var idx = flat.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return flat.Length <= 160 ? flat : flat[..160] + "...";
        var start = Math.Max(0, idx - 48);
        var len = Math.Min(flat.Length - start, 170);
        var sub = flat.Substring(start, len);
        return (start > 0 ? "..." : "") + sub + (start + len < flat.Length ? "..." : "");
    }
}
