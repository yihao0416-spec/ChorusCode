using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Server.Storage;

internal sealed class AgentSecrets
{
    private const string Prefix = "protected:v1:";
    private const string ScrubStateKey = "secrets_scrubbed_v1";
    private readonly Lazy<IDataProtector> _protector;

    internal AgentSecrets(string dataDirectory)
    {
        _protector = new(() =>
        {
            var provider = OperatingSystem.IsWindows()
                ? DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dataDirectory, "keys")),
                    builder => {
                        builder.SetApplicationName("ChorusCode");
                        if (OperatingSystem.IsWindows()) builder.ProtectKeysWithDpapi();
                    })
                : DataProtectionProvider.Create("ChorusCode.Credentials");
            return provider.CreateProtector("local-agent-config-v1");
        });
    }

    internal string Protect(string value) =>
        value.Length == 0 ? "" : Prefix + _protector.Value.Protect(value);

    internal string Read(string value) =>
        value.StartsWith(Prefix, StringComparison.Ordinal) ? _protector.Value.Unprotect(value[Prefix.Length..]) : value;

    internal void Migrate(SqliteConnection connection)
    {
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT id, custom_api_key, env_vars_json FROM agents";
        var legacy = new List<(string Id, string Key, string Env)>();
        using (var rows = select.ExecuteReader())
        {
            while (rows.Read())
            {
                var key = rows.GetString(1);
                var env = rows.GetString(2);
                if ((key.Length > 0 && !key.StartsWith(Prefix, StringComparison.Ordinal)) ||
                    (env is not ("" or "{}") && !env.StartsWith(Prefix, StringComparison.Ordinal)))
                    legacy.Add((rows.GetString(0), key, env));
            }
        }
        using var scrubCheck = connection.CreateCommand();
        scrubCheck.CommandText = "SELECT value FROM app_settings WHERE key = $key;";
        scrubCheck.Parameters.AddWithValue("$key", ScrubStateKey);
        var scrubState = scrubCheck.ExecuteScalar() as string;
        if (legacy.Count == 0 && scrubState == "done") return;

        using var update = connection.CreateCommand();
        update.CommandText = "PRAGMA secure_delete=ON";
        update.ExecuteNonQuery();
        using (var tx = connection.BeginTransaction())
        {
            update.Transaction = tx;
            update.CommandText = "INSERT OR REPLACE INTO app_settings(key, value) VALUES ($key, 'pending');";
            update.Parameters.AddWithValue("$key", ScrubStateKey);
            update.ExecuteNonQuery();
            foreach (var row in legacy)
            {
                update.CommandText = "UPDATE agents SET custom_api_key=$key, env_vars_json=$env WHERE id=$id";
                update.Parameters.Clear();
                update.Parameters.AddWithValue("$id", row.Id);
                update.Parameters.AddWithValue("$key", Protect(Read(row.Key)));
                update.Parameters.AddWithValue("$env", Protect(Read(row.Env)));
                update.ExecuteNonQuery();
            }
            tx.Commit();
        }
        update.Transaction = null;
        update.Parameters.Clear();
        update.CommandText = "VACUUM;";
        update.ExecuteNonQuery();
        update.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        if (Convert.ToInt32(update.ExecuteScalar()) != 0)
            throw new InvalidOperationException("Cannot finish removing legacy plaintext secrets while the database is in use.");
        update.CommandText = "INSERT OR REPLACE INTO app_settings(key, value) VALUES ($key, 'done');";
        update.Parameters.AddWithValue("$key", ScrubStateKey);
        update.ExecuteNonQuery();
    }
}
