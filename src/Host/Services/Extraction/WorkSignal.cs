using Npgsql;

namespace Emenda.Host.Services.Extraction;

// Keep LISTEN on a dedicated session. Subscribe before scanning and rescan on every reconnect.
// Notifications committed during work stay buffered. Only a real deadline arms a timer.
internal sealed class WorkSignal : IAsyncDisposable
{
    private NpgsqlConnection? connection;

    internal async Task ListenAsync(string connectionString, CancellationToken ct)
    {
        if (connection != null) return;
        connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
            { Pooling = false, TcpKeepAlive = true }.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("LISTEN ruoyu_extraction", connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal async Task WaitAsync(DateTimeOffset? due, CancellationToken ct)
    {
        var timeout = due.HasValue
            ? (int)Math.Clamp((due.Value - DateTimeOffset.UtcNow).TotalMilliseconds, 1, int.MaxValue)
            : Timeout.Infinite;
        await connection!.WaitAsync(timeout, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (connection != null) await connection.DisposeAsync();
        connection = null;
    }
}
