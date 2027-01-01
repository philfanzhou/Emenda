using System.Net.Http.Json;
using System.Diagnostics;

namespace ImageProcessing;

internal sealed class OrientationWorker(OrientationQueue queue, OrientationOptions settings, IHttpClientFactory clients,
    IServiceScopeFactory scopes, OrientationMonitor monitor, ILogger<OrientationWorker> log) : BackgroundService
{
    private int failures;
    private DateTime? firstFailure;
    private DateTime probeAt;
    private readonly Lock gate = new();
    private bool probing;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, settings.Concurrency).Select(_ => RunAsync(stoppingToken)));

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool probe;
            bool paused;
            lock (gate)
            {
                paused = probing || probeAt > DateTime.UtcNow;
                probe = !paused && probeAt != default;
                if (probe) probing = true;
            }
            if (paused)
            {
                await Task.Delay(1000, ct);
                continue;
            }
            try
            {
                using var client = clients.CreateClient("orientation");
                if (probe)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    using var check = await client.GetAsync("/api/v1/system/info", deadline.Token);
                    check.EnsureSuccessStatusCode();
                }
                var attempt = await queue.ClaimAsync(ct, probe ? firstFailure?.AddSeconds(-5) : null);
                if (attempt == null)
                {
                    if (probe) lock (gate) probeAt = DateTime.UtcNow.AddSeconds(30);
                    await Task.Delay(1000,ct);
                    continue;
                }
                await ExecuteAttemptAsync(client,attempt,probe,ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (probe) Open();
                log.LogWarning("Orientation poll deferred ({Type})", e.GetType().Name);
                await Task.Delay(2000,ct);
            }
            finally
            {
                if (probe) lock (gate) probing = false;
            }
        }
    }

    private void Open()
    {
        lock (gate)
        {
            firstFailure ??= DateTime.UtcNow;
            monitor.Open();
            probeAt = DateTime.UtcNow.AddSeconds(30 + Random.Shared.NextDouble());
            log.LogError("Orientation circuit open, next probe {ProbeAt}", probeAt);
        }
    }

    private async Task ExecuteAttemptAsync(HttpClient client, ImageAttempt a, bool probe, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var stage = "storage";
        try
        {
            using var lease = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lease.CancelAfter(TimeSpan.FromSeconds(settings.LeaseSeconds));
            await using var scope = scopes.CreateAsyncScope();
            var files = scope.ServiceProvider.GetRequiredService<OrientationFiles>();
            var sourceUrl = await files.SignAsync(a, settings.SignatureSeconds, lease.Token);
            stage = "service";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.HttpSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Post,"/api/v2/image/orient")
            {
                Content = JsonContent.Create(new { mode = a.Degrees.HasValue ? "rotate" : "auto",
                    sourceUrl, sourceSha256 = a.Digest, degrees = a.Degrees })
            };
            using var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
            monitor.Observe(response.StatusCode == System.Net.HttpStatusCode.TooManyRequests);
            var reply = await OrientationProtocol.ReadAsync(response,a,timeout.Token);
            stage = "storage";
            DateTime? recover = null;
            lock (gate)
            {
                if (probe || probeAt == default)
                {
                    if (probe) recover = firstFailure;
                    monitor.Close();
                    probeAt = default;
                    firstFailure = null;
                    failures = 0;
                }
            }
            if (recover.HasValue) await queue.RecoverAsync(recover.Value.AddSeconds(-5),lease.Token);
            Guid? candidate = null;
            if (reply.Body != null && reply.Result.Output!.Sha256 != a.Digest)
            {
                using var write = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
                write.CancelAfter(TimeSpan.FromSeconds(settings.WriteSeconds));
                candidate = await files.StageAsync(a,reply.Result.Output,reply.Body,write.Token);
            }
            bool published = await queue.CompleteAsync(a,reply.Result,candidate,lease.Token);
            log.LogInformation("Orientation {Image} r{Revision} {Operation} {Attempt} {Decision} normalized {Normalized} angle {Angle} published {Published} elapsed {Milliseconds}",
                a.Id,a.Revision,a.Operation,a.Token,reply.Result.Decision,reply.Result.Standardized,reply.Result.Degrees,published,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var error = ex as OrientationError ?? new OrientationError(stage);
            lock (gate)
            {
                if (error.Message is "service" or "authentication")
                {
                    firstFailure ??= DateTime.UtcNow;
                    if (probe || error.Message == "authentication" || ++failures >= 5) Open();
                }
                else if (probeAt == default)
                {
                    failures = 0;
                    firstFailure = null;
                }
                else if (probe && error.Message == "busy")
                {
                    probeAt = DateTime.UtcNow.AddSeconds(error.Wait);
                }
                else if (probe) Open();
            }
            log.LogWarning("Orientation {Image} r{Revision} {Operation} {Attempt} failed {Category} retry count {Retries}",
                a.Id,a.Revision,a.Operation,a.Token,error.Message,a.Retries);
            await queue.FailAsync(a,error,ct);
        }
    }
}
