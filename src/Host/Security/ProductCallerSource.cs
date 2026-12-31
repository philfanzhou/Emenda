using ServiceMantle.ApiKey;

namespace Emenda.Host.Security;

internal sealed class ProductCallerSource(CallerRegistry registry) : ICallerSource
{
    public async ValueTask<IReadOnlyList<ApiCredential>> ReadAsync(CancellationToken cancellationToken)
    {
        var entries = await registry.ListAsync(cancellationToken);
        return entries.Select(Credential).ToArray();
    }

    internal static ApiCredential Credential(EffectiveCallerEntry entry)
    {
        // Existing installations keep exactly the old product and two-key contracts.
        var scopes = entry.Scopes is null
            ? new List<string> { ReviewAccess.Product, ReviewAccess.Legacy }
            : ReviewAccess.Assignable.Validate(entry.Scopes).ToList();
        if (entry.Scopes == null && entry.CanOperateExtractions) scopes.Add(ReviewAccess.Extraction);
        if (entry.Scopes != null && !ReviewAccess.ValidCombination(scopes)) scopes.Clear();
        return new ApiCredential(entry.Name, entry.ApiKeyDigest ?? ApiCredential.Digest(entry.ApiKey),
            scopes, entry.Enabled, entry.ExpiresAt);
    }
}
