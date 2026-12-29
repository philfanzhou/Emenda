using Emenda.Common.Oss;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal static class StorageCutover
{
    // A pin is optional for existing deployments. Credentials can rotate independently.
    internal static bool CheckDestination(OssOptions options, string? expected)
    {
        if (expected is null) return false;
        if (expected != $"{OssEndpoint.Parse(options.InternalEndpoint).Origin}/{options.BucketName}")
            throw new InvalidOperationException("Oss:ExpectedImageStore does not match the configured endpoint and bucket.");
        return true;
    }

    internal static Task ValidateAsync(IServiceProvider services, bool checkQueues)
    {
        if (services.GetRequiredService<IImageObjectStore>() is not IExtractionInventory inventory)
            throw new InvalidOperationException("Image inventory is unavailable.");
        return ValidateAsync(services.GetRequiredService<MistakeDbContext>(), inventory.Scope,
            services.GetRequiredService<ManagedLegacyImageStore>().Identity, checkQueues);
    }

    internal static async Task ValidateAsync(MistakeDbContext db, string scope, string? legacyStore, bool checkQueues)
    {
        // Never retarget a reconciliation receipt. Completed receipts retain their historical scope.
        var mismatch = await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(SELECT 1 FROM image_reconciliation
                WHERE status IN ('review','waiting') AND scope IS DISTINCT FROM {scope})
                OR EXISTS(SELECT 1 FROM managed_legacy_image
                    WHERE store IS DISTINCT FROM {legacyStore ?? ""} OR {legacyStore == null}) AS "Value"
            """).SingleAsync();
        if (mismatch)
            throw new InvalidOperationException("Unresolved reconciliation or legacy images belong to another store. Review them at the source.");

        // Normal restarts must allow workers to drain their own queues.
        if (!checkQueues) return;
        var pending = await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS(SELECT 1 FROM image_location WHERE NOT ready OR next_attempt IS NOT NULL)
                OR EXISTS(SELECT 1 FROM image_variant_task)
                OR EXISTS(SELECT 1 FROM extraction_object WHERE pending AND NOT legacy)
                OR EXISTS(SELECT 1 FROM managed_legacy_image WHERE next_attempt IS NOT NULL) AS "Value"
            """).SingleAsync();
        if (pending)
            throw new InvalidOperationException("Image relocation, retirement, variant or cleanup work remains. Drain it before cutover.");
    }
}
