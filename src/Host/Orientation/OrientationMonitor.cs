namespace ImageProcessing;

internal sealed class OrientationMonitor(OrientationQueue queue, IServiceScopeFactory scopes, ILogger<OrientationMonitor> log) : BackgroundService
{
    private readonly Queue<(int Requests,int Busy)> windows = new();
    private int requests, busy;
    private long opened;
    public void Open() => Interlocked.CompareExchange(ref opened,Environment.TickCount64,0);
    public void Close() => Interlocked.Exchange(ref opened,0);
    public void Observe(bool limited)
    {
        Interlocked.Increment(ref requests);
        if (limited) Interlocked.Increment(ref busy);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            windows.Enqueue((Interlocked.Exchange(ref requests,0),Interlocked.Exchange(ref busy,0)));
            if (windows.Count > 5) windows.Dequeue();
            int count = windows.Sum(v=>v.Requests), limited = windows.Sum(v=>v.Busy);
            if (windows.Count == 5 && count >= 20 && limited > count * .2)
                log.LogWarning("Orientation saturation {Limited}/{Requests} in five minutes",limited,count);
            long since = Interlocked.Read(ref opened);
            if (since != 0 && Environment.TickCount64-since >= 120000)
                log.Log(Environment.TickCount64-since >= 600000 ? LogLevel.Error : LogLevel.Warning,
                    "Orientation unavailable for {ElapsedSeconds}s",(Environment.TickCount64-since)/1000);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<OrientationFiles>().CollectAsync(ct);
                var (pending,age,expired,failed,abandoned) = await queue.SnapshotAsync(ct);
                log.Log(age >= 1800 ? LogLevel.Error : age >= 300 || abandoned > 0 ? LogLevel.Warning : LogLevel.Information,
                    "Orientation backlog {Pending} oldest {Age}s expired {Expired} invalid {Invalid} overdue files {Files}",
                    pending,age,expired,failed,abandoned);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Orientation metrics unavailable ({Type})",e.GetType().Name);
            }
        }
    }
}
