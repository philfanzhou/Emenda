using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace Emenda.Host.Security;

public sealed partial class DynamicCallerStore
{
    private string? _connectionString;
    private long _revision;
    internal bool UsesPostgres => _connectionString != null;

    internal static byte[] Digest(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    // A dedicated schema leaves the independently verified public business catalog intact.
    internal static async Task InitializeAsync(DynamicCallerStore? store, string connectionString,
        string[] configuredNames, bool checkOnly, CancellationToken ct = default)
    {
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        if (!checkOnly)
        {
            cmd.CommandText = "SELECT pg_advisory_xact_lock(628501977506)";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        cmd.CommandText = "SELECT to_regnamespace('emenda_security') IS NOT NULL";
        var exists = await cmd.ExecuteScalarAsync(ct) is true;
        if (store == null)
        {
            if (exists) throw new InvalidOperationException("Keep DynamicCallers:Path configured for the PostgreSQL registry.");
            return;
        }
        if (!exists)
        {
            store.LoadLegacy();
            if (checkOnly) return;
            cmd.CommandText = """
                CREATE SCHEMA emenda_security;
                CREATE TABLE emenda_security.registry (
                    singleton boolean PRIMARY KEY CHECK (singleton),
                    revision bigint NOT NULL DEFAULT 1,
                    configured_names text[] NOT NULL,
                    document jsonb NOT NULL
                );
                INSERT INTO emenda_security.registry(singleton, configured_names, document)
                VALUES(true, @names, @document::jsonb)
                """;
            cmd.Parameters.AddWithValue("names", configuredNames);
            cmd.Parameters.AddWithValue("document", SerializeRegistry(store._cache, store._mcpKeys));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        else if (!checkOnly)
        {
            cmd.CommandText = """
                UPDATE emenda_security.registry SET configured_names=@names
                WHERE singleton AND configured_names IS DISTINCT FROM @names
                """;
            cmd.Parameters.AddWithValue("names", configuredNames);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await store.ReadRegistryAsync(db, ct);
        await tx.CommitAsync(ct);
        store._connectionString = connectionString;
    }

    private static string SerializeRegistry(List<DynamicCallerEntry> entries, List<McpKey> keys)
    {
        var callers = entries.Select(Clone).ToList();
        foreach (var caller in callers)
        {
            if (caller.ApiKey.Length == 0) continue;
            caller.ApiKeyDigest = Convert.ToHexString(Digest(caller.ApiKey));
            caller.ApiKey = string.Empty;
        }
        // A v3 writer must never silently erase a restriction it cannot interpret.
        var version = callers.Any(c => c.Scopes != null || c.ExpiresAt != null) ? 4 : 3;
        return JsonSerializer.Serialize(new DynamicCallerDocument { Version = version, Callers = callers, McpKeys = keys }, DocumentJson);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        if (_connectionString == null)
        {
            LoadLegacy();
            return;
        }
        try
        {
            await using var db = new NpgsqlConnection(_connectionString);
            await db.OpenAsync(ct);
            await ReadRegistryAsync(db, ct);
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or JsonException or InvalidDataException or ArgumentException)
        {
            _logger.LogError("Cannot read the PostgreSQL caller registry ({ErrorType}).", e.GetType().Name);
            throw new DynamicCallerStoreUnavailableException();
        }
    }

    private async Task ReadRegistryAsync(NpgsqlConnection db, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT revision, document::text FROM emenda_security.registry WHERE singleton";
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) throw new InvalidDataException("Missing PostgreSQL caller registry.");
        var document = JsonSerializer.Deserialize<DynamicCallerDocument>(row.GetString(1), DocumentJson);
        if (document is not { Version: 3 or 4, Callers: not null })
            throw new InvalidDataException("Invalid PostgreSQL caller registry.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var caller in document.Callers)
        {
            if (caller == null || !names.Add(caller.Name) || caller.ApiKey != string.Empty
                || (caller.Deleted ? caller.Enabled || caller.ApiKeyDigest != null
                    : caller.ApiKeyDigest is not { Length: 64 } || !caller.ApiKeyDigest.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException("Invalid PostgreSQL caller entry.");
            Validate(caller.Name, "digest");
            if (caller.Scopes != null) ReviewAccess.Assignable.Validate(caller.Scopes);
        }
        ValidateMcpKeys(document.McpKeys);
        _revision = row.GetInt64(0);
        _cache = document.Callers;
        _mcpKeys = document.McpKeys;
    }

    private async Task WriteRegistryAsync(List<DynamicCallerEntry> entries, List<McpKey> keys, CancellationToken ct)
    {
        try
        {
            await using var db = new NpgsqlConnection(_connectionString);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            // Never overwrite a revocation committed by another process between read and write.
            cmd.CommandText = """
                UPDATE emenda_security.registry SET document=@document::jsonb, revision=revision+1
                WHERE singleton AND revision=@revision
                """;
            cmd.Parameters.AddWithValue("document", SerializeRegistry(entries, keys));
            cmd.Parameters.AddWithValue("revision", _revision);
            if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new DynamicCallerStoreUnavailableException();
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException)
        {
            _logger.LogError("Cannot update the PostgreSQL caller registry ({ErrorType}).", e.GetType().Name);
            throw new DynamicCallerStoreUnavailableException();
        }
    }
}
