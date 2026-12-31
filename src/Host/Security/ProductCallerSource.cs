using ServiceMantle.ApiKey;

namespace Emenda.Host.Security;

internal sealed class ProductCallerSource(CallerRegistry registry, IConfiguration configuration) : ICallerSource
{
    public async ValueTask<IReadOnlyList<ApiCredential>> ReadAsync(CancellationToken cancellationToken)
    {
        var entries = await registry.ListAsync(cancellationToken);
        return entries.Select(entry =>
        {
            var credential = Credential(entry);
            return entry.Name == configuration["MaterialReview:AdapterAppId"] && entry.Scopes == null
                ? credential with { Enabled = false } : credential;
        }).ToArray();
    }

    internal static ApiCredential Credential(EffectiveCallerEntry entry)
    {
        // Existing installations keep exactly the old product and two-key contracts.
        var scopes = entry.Scopes is null
            ? new List<string> { ReviewAccess.Product, ReviewAccess.Legacy }
            : ReviewAccess.Assignable.Validate(entry.Scopes).ToList();
        if (entry.CanOperateExtractions) scopes.Add(ReviewAccess.Extraction);
        return new ApiCredential(entry.Name, entry.ApiKeyDigest ?? ApiCredential.Digest(entry.ApiKey),
            scopes, entry.Enabled, entry.ExpiresAt);
    }
}
