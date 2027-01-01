// Read and preserve historical registry digests for rollback. No runtime accepts these keys.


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
}
