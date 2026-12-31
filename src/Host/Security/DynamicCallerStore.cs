using System.Text.Json;
using System.Text.Json.Serialization;

namespace Emenda.Host.Security;

/// <summary>Legacy input and one-time issuance can carry a key. PostgreSQL holds its digest only.</summary>
public sealed class DynamicCallerEntry
{
    public string[]? Scopes { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }

    public string Name { get; set; } = string.Empty;

    public string ApiKey { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiKeyDigest { get; set; }

    public bool Enabled { get; set; } = true;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanOperateExtractions { get; set; }

    /// <summary>A durable tombstone suppressing any same-name configuration caller.</summary>
    public bool Deleted { get; set; }

    public string Note { get; set; } = string.Empty;

    public string CreatedAtUtc { get; set; } = string.Empty;

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedAtUtc { get; set; } = string.Empty;
}

/// <summary>
/// Legacy versions 1 and 2 are imported into the digest-only version 3 registry.
/// </summary>
public sealed class DynamicCallerDocument
{
    [JsonRequired]
    [JsonPropertyName("version")]
    public int Version { get; set; } = 2;

    [JsonRequired]
    [JsonPropertyName("callers")]
    public List<DynamicCallerEntry> Callers { get; set; } = new();

    public List<McpKey> McpKeys { get; set; } = [];
}

/// <summary>Dynamic overrides, tombstones and standalone MCP keys form one atomic registry.</summary>
public sealed partial class DynamicCallerStore
{
    private const string TimestampFormat = "O";
    private const int MaxNameLength = 128;
    private const int MaxApiKeyLength = 256;

    private static readonly JsonSerializerOptions DocumentJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;
    private readonly ILogger<DynamicCallerStore> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<DynamicCallerEntry> _cache = new();
    private bool _loaded;
    private DynamicCallerStoreUnavailableException? _loadFailure;

    public string Path => _path;

    public DynamicCallerStore(string path, ILogger<DynamicCallerStore> logger)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("The dynamic caller file path must not be empty.", nameof(path));
        _path = path;
        _logger = logger;
    }

    /// <summary>
    /// Includes tombstones. Database reads always observe committed revocations.
    /// </summary>
    public async Task<IReadOnlyList<DynamicCallerEntry>> ListAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await LoadAsync(ct);
            return _cache.Select(Clone).ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Creates or rotates a caller; recreating a tombstone requires a new key.</summary>
    public async Task<DynamicCallerEntry> UpsertAsync(
        string name, string apiKey, string createdBy, string note, CancellationToken ct = default) =>
        await WriteCallerAsync(name, apiKey, createdBy, note, null, ct)
            ?? throw new InvalidOperationException("Caller creation failed.");

    internal async Task<DynamicCallerEntry> CreateAsync(string name, string key, string actor, string note,
        string[] scopes, DateTimeOffset? expiresAt, CancellationToken ct) =>
        await WriteCallerAsync(name, key, actor, note, null, ct, scopes, expiresAt)
            ?? throw new ArgumentException("A caller with this name already exists.");

    internal Task<DynamicCallerEntry?> RotateAsync(
        EffectiveCallerEntry expected, string apiKey, string actor, CancellationToken ct) =>
        WriteCallerAsync(expected.Name, apiKey, actor, expected.Note, expected, ct);

    private async Task<DynamicCallerEntry?> WriteCallerAsync(
        string name, string apiKey, string createdBy, string note, EffectiveCallerEntry? expected, CancellationToken ct,
        string[]? initialScopes = null, DateTimeOffset? expiry = null)
    {
        Validate(name, apiKey);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await LoadAsync(ct);
            var next = _cache.Select(Clone).ToList();
            var entry = next.FirstOrDefault(c =>
                string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            // Only explicit creation may replace a tombstone. Recheck after loading the
            // latest committed revision because the console looked up the caller earlier.
            if (initialScopes != null && entry is { Deleted: false }) return null;
            if (expected != null)
            {
                if (expected.Source == CallerEntrySource.Configuration)
                {
                    if (entry != null) return null;
                }
                else
                {
                    if (entry == null || entry.Deleted || entry.ApiKeyDigest != expected.ApiKeyDigest
                        || entry.ApiKey != expected.ApiKey) return null;
                    note = entry.Note;
                }
            }
            var now = DateTimeOffset.UtcNow.ToString(TimestampFormat);
            if (entry is null || entry.Deleted)
            {
                if (entry is not null) next.Remove(entry);
                entry = new DynamicCallerEntry
                {
                    Name = name,
                    Enabled = expected?.Enabled ?? true,
                    Scopes = initialScopes ?? expected?.Scopes?.ToArray(),
                    ExpiresAt = expiry ?? expected?.ExpiresAt,
                    CanOperateExtractions = initialScopes?.Contains(ReviewAccess.Extraction) ?? expected?.CanOperateExtractions ?? false,
                    ApiKey = apiKey,
                    Note = note,
                    CreatedAtUtc = now,
                    CreatedBy = createdBy,
                    UpdatedAtUtc = now
                };
                next.Add(entry);
            }
            else
            {
                entry.ApiKey = apiKey;
                entry.Note = note;
                entry.UpdatedAtUtc = now;
            }
            await SaveAsync(next, null, ct);
            _logger.LogInformation(
                "Dynamic caller store: caller {CallerName} created/rotated by {Actor}", name, createdBy);
            return Clone(entry);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Updates caller metadata and grants; deletion tombstones cannot be modified.</summary>
    public async Task<DynamicCallerEntry?> UpdateAsync(
        string name, bool? enabled, string? note, bool? canOperateExtractions = null, CancellationToken ct = default,
        string[]? scopes = null, DateTimeOffset? expiresAt = null, bool replaceExpiry = false)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await LoadAsync(ct);
            var next = _cache.Select(Clone).ToList();
            var entry = next.FirstOrDefault(c => !c.Deleted &&
                string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            if (enabled is { } value) entry.Enabled = value;
            if (note is not null) entry.Note = note;
            if (scopes != null)
            {
                entry.Scopes = ReviewAccess.Assignable.Validate(scopes);
                entry.CanOperateExtractions = entry.Scopes.Contains(ReviewAccess.Extraction);
            }
            if (replaceExpiry) entry.ExpiresAt = expiresAt;
            if (canOperateExtractions is { } grant)
            {
                entry.CanOperateExtractions = grant;
                if (entry.Scopes != null)
                    entry.Scopes = grant ? entry.Scopes.Union([ReviewAccess.Extraction]).ToArray()
                        : entry.Scopes.Except([ReviewAccess.Extraction]).ToArray();
            }
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToString(TimestampFormat);
            await SaveAsync(next, null, ct);
            _logger.LogInformation("Updated caller {Caller}, enabled={Enabled}, scopes={Scopes}, expiry={Expiry}",
                entry.Name, entry.Enabled, entry.Scopes, entry.ExpiresAt);
            return Clone(entry);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Replaces a caller with a durable tombstone, never exposing a static predecessor.</summary>
    public async Task<DynamicCallerEntry?> RemoveAsync(string name, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await LoadAsync(ct);
            var next = _cache.Select(Clone).ToList();
            var entry = next.FirstOrDefault(c => !c.Deleted &&
                string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            var removed = Clone(entry);
            entry.Deleted = true;
            entry.Scopes = null;
            entry.ExpiresAt = null;
            entry.Enabled = false;
            entry.CanOperateExtractions = false;
            entry.ApiKey = string.Empty;
            entry.ApiKeyDigest = null;
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToString(TimestampFormat);
            await SaveAsync(next, _mcpKeys.Where(k => !string.Equals(k.Caller, name, StringComparison.OrdinalIgnoreCase)).ToList(), ct);
            return removed;
        }
        finally
        {
            _lock.Release();
        }
    }

    private void LoadLegacy()
    {
        if (_loadFailure is not null) throw _loadFailure;
        if (_loaded) return;
        try
        {
            using var stream = File.OpenRead(_path);
            var document = JsonSerializer.Deserialize<DynamicCallerDocument>(stream, DocumentJson);
            if (document is null || document.Version is not (1 or 2) || document.Callers is null)
                throw new InvalidDataException("Invalid caller document version or callers collection.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in document.Callers)
            {
                if (entry is null || entry.ApiKeyDigest != null || !names.Add(entry.Name))
                    throw new InvalidDataException("Caller entries must be non-null and uniquely named.");
                Validate(entry.Name, entry.Deleted ? "tombstone" : entry.ApiKey);
                if (entry.Deleted && (document.Version != 2 || entry.Enabled || entry.ApiKey != string.Empty))
                    throw new InvalidDataException("Invalid caller deletion tombstone.");
            }
            ValidateMcpKeys(document.McpKeys);
            _mcpKeys = document.McpKeys;
            _cache = document.Callers;
            _loaded = true;
            _logger.LogInformation(
                "Dynamic caller store: loaded {Count} caller record(s) from {Path}", _cache.Count, _path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _logger.LogError(ex,
                "Dynamic caller store: cannot load {Path}; authentication and management are blocked. Restore the file and restart; never bootstrap over lost revocation state.",
                _path);
            _loadFailure = new DynamicCallerStoreUnavailableException();
            throw _loadFailure;
        }
    }

    /// <summary>Persists before publishing the next cache; a failed write leaves current keys unchanged.</summary>
    private async Task SaveAsync(List<DynamicCallerEntry> next, List<McpKey>? keys, CancellationToken ct)
    {
        if (_connectionString != null)
        {
            await WriteRegistryAsync(next, keys ?? _mcpKeys, ct);
            return;
        }
        SaveLegacy(next, keys);
    }

    // Only used by non-relational test hosts and legacy fixtures.
    private void SaveLegacy(List<DynamicCallerEntry> next, List<McpKey>? keys)
    {
        try
        {
            var document = new DynamicCallerDocument { Callers = next, McpKeys = keys ?? _mcpKeys };
            var temp = _path + ".tmp";
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, fileOptions))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                JsonSerializer.Serialize(stream, document, DocumentJson);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
            _cache = next;
            _mcpKeys = document.McpKeys;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Dynamic caller store: failed to persist {Path}; requested change was not published", _path);
            throw new DynamicCallerStoreUnavailableException();
        }
    }

    private static void Validate(string name, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength ||
            name.Any(char.IsControl) || name.Any(char.IsWhiteSpace))
            throw new ArgumentException("The caller name must be 1-128 characters without whitespace.");
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > MaxApiKeyLength || apiKey.Any(char.IsControl))
            throw new ArgumentException("The caller api key must be 1-256 characters.");
    }

    private static DynamicCallerEntry Clone(DynamicCallerEntry entry) => new()
    {
        Name = entry.Name,
        Scopes = entry.Scopes?.ToArray(),
        ExpiresAt = entry.ExpiresAt,
        ApiKey = entry.ApiKey,
        ApiKeyDigest = entry.ApiKeyDigest,
        Enabled = entry.Enabled,
        CanOperateExtractions = entry.CanOperateExtractions,
        Deleted = entry.Deleted,
        Note = entry.Note,
        CreatedAtUtc = entry.CreatedAtUtc,
        CreatedBy = entry.CreatedBy,
        UpdatedAtUtc = entry.UpdatedAtUtc
    };
}
