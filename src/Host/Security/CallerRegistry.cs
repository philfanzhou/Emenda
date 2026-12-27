using Microsoft.Extensions.Options;

namespace Emenda.Host.Security;

/// <summary>Where one effective caller entry comes from.</summary>
public enum CallerEntrySource
{
    /// <summary>Static <c>Emenda:Security:Callers</c> configuration (file/env).</summary>
    Configuration = 0,

    /// <summary>Dynamic caller registry managed by the admin console.</summary>
    Dynamic = 1
}

/// <summary>
/// One effective caller credential: the static configuration entry or the
/// dynamic entry that won the merge, with its source and management
/// metadata. The API key is only handed to the admin console endpoints.
/// </summary>
public sealed class EffectiveCallerEntry
{
    public required string Name { get; init; }

    public required string ApiKey { get; init; }

    internal string? ApiKeyDigest { get; init; }

    public required CallerEntrySource Source { get; init; }

    public bool Enabled { get; init; } = true;

    public bool CanOperateExtractions { get; init; }

    public string Note { get; init; } = string.Empty;

    public string CreatedAtUtc { get; init; } = string.Empty;

    public string UpdatedAtUtc { get; init; } = string.Empty;
}

public readonly record struct CallerAuthenticationMatch(string Name, bool CanOperateExtractions);

/// <summary>
/// The effective caller set: static configuration callers merged with the
/// dynamic caller registry by name (a dynamic entry replaces a static entry with
/// the same name, so the admin console can rotate a deployment credential).
/// Matching uses a fixed-time comparison over every candidate, mirroring the
/// original middleware behaviour.
/// </summary>
public sealed class CallerRegistry
{
    private readonly IOptionsMonitor<ProductCallerAuthenticationOptions> _options;
    private readonly DynamicCallerStore? _dynamic;

    public CallerRegistry(
        IOptionsMonitor<ProductCallerAuthenticationOptions> options,
        DynamicCallerStore? dynamic = null)
    {
        _options = options;
        _dynamic = dynamic;
    }

    /// <summary>The dynamic store, or null when only static callers are configured.</summary>
    public DynamicCallerStore? DynamicStore => _dynamic;

    /// <summary>
    /// The effective entries, configuration entries first (replaced ones
    /// omitted), then dynamic-only entries.
    /// </summary>
    public async Task<IReadOnlyList<EffectiveCallerEntry>> ListAsync(CancellationToken ct = default)
    {
        var dynamicEntries = _dynamic is null
            ? new List<DynamicCallerEntry>()
            : await _dynamic.ListAsync(ct).ConfigureAwait(false);
        var dynamicByName = dynamicEntries
            .GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var result = new List<EffectiveCallerEntry>();
        var overridden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var caller in _options.CurrentValue.ValidCallers)
        {
            if (overridden.Contains(caller.Name)) continue;
            if (dynamicByName.Remove(caller.Name, out var replacement))
            {
                // One override or tombstone covers every configured key under this name.
                overridden.Add(caller.Name);
                if (!replacement.Deleted)
                {
                    result.Add(FromDynamic(caller.Name, replacement));
                }
            }
            else
            {
                result.Add(new EffectiveCallerEntry
                {
                    Name = caller.Name,
                    ApiKey = caller.ApiKey,
                    Source = CallerEntrySource.Configuration,
                    Enabled = true
                });
            }
        }
        foreach (var entry in dynamicByName.Values)
        {
            if (entry.Deleted) continue;
            result.Add(FromDynamic(entry.Name, entry));
        }
        return result;
    }

    /// <summary>
    /// Matches a presented credential with fixed-time comparisons. A key
    /// shared by multiple effective entries never confers operations access.
    /// </summary>
    public async Task<CallerAuthenticationMatch?> MatchAsync(string provided, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(provided)) return null;
        var providedBytes = DynamicCallerStore.Digest(provided);
        EffectiveCallerEntry? matched = null;
        var matches = 0;
        foreach (var entry in await ListAsync(ct).ConfigureAwait(false))
        {
            var expected = entry.ApiKeyDigest == null ? DynamicCallerStore.Digest(entry.ApiKey) : Convert.FromHexString(entry.ApiKeyDigest);
            if (expected.Length == providedBytes.Length &&
                System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, providedBytes))
            {
                matches++;
                if (entry.Enabled) matched = entry;
            }
        }
        return matched is null ? null : new CallerAuthenticationMatch(matched.Name, matches == 1 && matched.CanOperateExtractions);
    }

    private static EffectiveCallerEntry FromDynamic(string name, DynamicCallerEntry entry) => new()
    {
        Name = name,
        ApiKey = entry.ApiKey,
        ApiKeyDigest = entry.ApiKeyDigest,
        Source = CallerEntrySource.Dynamic,
        Enabled = entry.Enabled,
        CanOperateExtractions = entry.CanOperateExtractions,
        Note = entry.Note,
        CreatedAtUtc = entry.CreatedAtUtc,
        UpdatedAtUtc = entry.UpdatedAtUtc
    };
}
