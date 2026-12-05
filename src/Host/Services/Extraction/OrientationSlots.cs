using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

internal static class OrientationSlots
{
    private const int Count = 2;
    internal const int LockNamespace = 0x454F5344; // "EOSD", PostgreSQL's two-int advisory lock namespace.
    private static readonly SemaphoreSlim Local = new(Count, Count);

    internal static async Task<T> RunAsync<T>(MistakeDbContext db, Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await Local.WaitAsync(ct);
        try
        {
            // Keep the same physical session through release, including when the caller already has a transaction.
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    for (var slot = 0; slot < Count; slot++)
                    {
                        // Do not cancel between server-side acquisition and observing ownership.
                        var held = await db.Database.SqlQuery<bool>(
                            $"SELECT pg_try_advisory_lock({LockNamespace}, {slot}) AS \"Value\"").SingleAsync(CancellationToken.None);
                        if (!held) continue;
                        try { ct.ThrowIfCancellationRequested(); return await action(ct); }
                        finally
                        {
                            await db.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT pg_advisory_unlock({LockNamespace}, {slot})", CancellationToken.None);
                        }
                    }
                    await Task.Delay(100, ct);
                }
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }
        finally { Local.Release(); }
    }
}
