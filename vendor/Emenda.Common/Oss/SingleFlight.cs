using System.Collections.Concurrent;

namespace Emenda.Common.Oss;

/// <summary>
/// Runs one operation per store and key and lets concurrent callers share its result.
/// The shared operation is not tied to any single caller's cancellation token; each caller
/// stops waiting through its own token. Cache hits never wait on a running operation.
/// </summary>
internal static class SingleFlight
{
    private readonly record struct FlightKey(object Store, string Key);

    private static class Entries<T>
    {
        public static readonly ConcurrentDictionary<FlightKey, Lazy<Task<T>>> Values = new();
    }

    public static async Task<T> RunAsync<T>(object store, string key, Func<Task<T>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var flightKey = new FlightKey(store, key);
        while (true)
        {
            if (Entries<T>.Values.TryGetValue(flightKey, out var running))
                return await running.Value.WaitAsync(ct).ConfigureAwait(false);
            var lazy = new Lazy<Task<T>>(action, LazyThreadSafetyMode.ExecutionAndPublication);
            if (!Entries<T>.Values.TryAdd(flightKey, lazy)) continue;
            _ = RemoveWhenCompleteAsync(flightKey, lazy);
            return await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task RemoveWhenCompleteAsync<T>(FlightKey key, Lazy<Task<T>> lazy)
    {
        try { await lazy.Value.ConfigureAwait(false); }
        catch { }
        finally
        {
            if (Entries<T>.Values.TryGetValue(key, out var current) && ReferenceEquals(current, lazy))
                Entries<T>.Values.TryRemove(key, out _);
        }
    }
}
