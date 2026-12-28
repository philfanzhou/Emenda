namespace Emenda.Common.Oss;

/// <summary>
/// Remembers that the bucket exists so each write does not pay a bucket HEAD first.
/// A failed write resets the cache so the next write recreates a vanished bucket.
/// </summary>
internal sealed class BucketExistenceCache : IDisposable
{
    private readonly Func<CancellationToken, Task<bool>> _exists;
    private readonly Func<CancellationToken, Task> _create;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _ready;

    public BucketExistenceCache(Func<CancellationToken, Task<bool>> exists, Func<CancellationToken, Task> create)
    {
        _exists = exists;
        _create = create;
    }

    public async Task EnsureAsync(CancellationToken ct = default)
    {
        if (_ready) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_ready) return;
            if (!await _exists(ct)) await _create(ct);
            _ready = true;
        }
        finally { _gate.Release(); }
    }

    public void Reset() => _ready = false;

    public void Dispose() => _gate.Dispose();
}
