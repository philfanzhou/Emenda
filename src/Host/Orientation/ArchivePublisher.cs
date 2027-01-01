using Emenda.Host.Services.Extraction;

namespace ImageProcessing;

internal sealed class ArchivePublisher(IServiceScopeFactory scopes, ILogger<ArchivePublisher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
                if (await service.PublishPageAsync(ct)) continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Archive publication will retry ({Type})", ex.GetType().Name);
            }
            await Task.Delay(1000,ct);
        }
    }
}
