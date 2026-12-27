using System.Security.Cryptography;
using System.Text;

namespace Emenda.Host.Security;

// Only the digest is persisted. MCP credentials never enter the product caller list.
public sealed record McpKey(Guid Id, string Caller, string StudentId, string Label, string Digest, DateTimeOffset CreatedAt);

public sealed partial class DynamicCallerStore
{
    private List<McpKey> _mcpKeys = [];

    private static bool ValidText(string? text, int max) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= max && !text.Any(char.IsControl);

    private static void ValidateMcpKeys(List<McpKey>? keys)
    {
        var ids = new HashSet<Guid>();
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (keys is null || keys.Any(k => k is null || k.Id == Guid.Empty || !ids.Add(k.Id)
            || !ValidText(k.Caller, MaxNameLength) || !ValidText(k.StudentId, 36) || !ValidText(k.Label, 80)
            || k.Digest is not { Length: 64 } || !k.Digest.All(char.IsAsciiHexDigit) || !hashes.Add(k.Digest)))
            throw new InvalidDataException("Invalid MCP credential records.");
    }

    internal async Task<McpKey[]> ListMcpKeysAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadAsync(ct);
            return _mcpKeys.ToArray();
        }
        finally { _lock.Release(); }
    }

    internal async Task<(McpKey Key, string Token)> IssueMcpKeyAsync(
        string caller, string studentId, string label, string actor, CancellationToken ct)
    {
        if (!ValidText(caller, MaxNameLength) || !ValidText(studentId, 36) || !ValidText(label, 80))
            throw new ArgumentException("请填写调用方、学生 ID（最多 36 字符）和用途（最多 80 字符）。");
        var token = "emcp_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var key = new McpKey(Guid.NewGuid(), caller, studentId, label,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token))), DateTimeOffset.UtcNow);
        await _lock.WaitAsync(ct);
        try
        {
            await LoadAsync(ct);
            if (_cache.Any(c => string.Equals(c.Name, caller, StringComparison.OrdinalIgnoreCase) && (c.Deleted || !c.Enabled)))
                throw new ArgumentException("调用方已停用或删除。");
            await SaveAsync(_cache, [.. _mcpKeys, key], ct);
            _logger.LogInformation("MCP key {KeyId} issued for {Caller} by {Actor}", key.Id, caller, actor);
            return (key, token);
        }
        finally { _lock.Release(); }
    }

    internal async Task<string?> RotateMcpKeyAsync(Guid id, string actor, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadAsync(ct);
            var key = _mcpKeys.SingleOrDefault(k => k.Id == id);
            if (key == null) return null;
            var token = "emcp_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var next = _mcpKeys.Select(k => k.Id == id
                ? k with { Digest = Convert.ToHexStringLower(Digest(token)) } : k).ToList();
            await SaveAsync(_cache, next, ct);
            _logger.LogInformation("MCP key {KeyId} rotated by {Actor}", id, actor);
            return token;
        }
        finally { _lock.Release(); }
    }

    internal async Task<bool> RevokeMcpKeyAsync(Guid id, string actor, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadAsync(ct);
            var next = _mcpKeys.Where(k => k.Id != id).ToList();
            if (next.Count == _mcpKeys.Count) return false;
            await SaveAsync(_cache, next, ct);
            _logger.LogInformation("MCP key {KeyId} revoked by {Actor}", id, actor);
            return true;
        }
        finally { _lock.Release(); }
    }
}
