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
    internal bool IsActiveProduct => Enabled && (ExpiresAt == null || ExpiresAt > DateTimeOffset.UtcNow) &&
        (Scopes == null || Scopes.Contains(ReviewAccess.Product) &&
            ReviewAccess.ValidCombination(Scopes));

    public string[]? Scopes { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }

    public required string Name { get; init; }

    public required string ApiKey { get; init; }

    internal string? ApiKeyDigest { get; init; }

    public required CallerEntrySource Source { get; init; }

    public bool Enabled { get; internal set; } = true;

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
    private readonly IConfiguration? _configuration;

    public CallerRegistry(
        IOptionsMonitor<ProductCallerAuthenticationOptions> options,
        DynamicCallerStore? dynamic = null, IConfiguration? configuration = null)
    {
        _options = options;
        _dynamic = dynamic;
        _configuration = configuration;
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
                    Scopes = caller.Scopes,
                    ExpiresAt = caller.ExpiresAt,
                    CanOperateExtractions = caller.Scopes?.Contains(ReviewAccess.Extraction) == true,
                    Enabled = caller.Enabled
                });
            }
        }
        foreach (var entry in dynamicByName.Values)
        {
            if (entry.Deleted) continue;
            result.Add(FromDynamic(entry.Name, entry));
        }
        var adapter = _configuration?["MaterialReview:AdapterAppId"];
        foreach (var entry in result)
        {
            // The reserved adapter must never inherit the product or legacy two-key path.
            if (string.Equals(entry.Name, adapter, StringComparison.OrdinalIgnoreCase) &&
                (entry.Name != adapter || entry.Scopes == null || entry.Scopes.Contains(ReviewAccess.Product)))
                entry.Enabled = false;
        }
        return result;
    }

    /// <summary>Resolve the current credential for non-HTTP diagnostics. Never select an ambiguous owner.</summary>
    public async Task<CallerAuthenticationMatch?> MatchAsync(string provided, CancellationToken ct = default)
    {
        var entries = await ListAsync(ct).ConfigureAwait(false);
        var credentials = entries.Select(ProductCallerSource.Credential);
        var match = ServiceMantle.ApiKey.ApiCredential.Match(credentials, provided, DateTimeOffset.UtcNow);
        return match is null ? null : new CallerAuthenticationMatch(match.AppId,
            match.Scopes.Contains(ReviewAccess.Extraction) && match.Scopes.Contains(ReviewAccess.Product));
    }

    private static EffectiveCallerEntry FromDynamic(string name, DynamicCallerEntry entry) => new()
    {
        Name = name,
        Scopes = entry.Scopes,
        ExpiresAt = entry.ExpiresAt,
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
