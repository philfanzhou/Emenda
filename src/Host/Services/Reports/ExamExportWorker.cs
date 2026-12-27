using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Reports;

internal sealed partial class ExamExportService
{
    private sealed record Claim(Guid Id, string Input, string Fingerprint);

    internal Task<int> SweepAsync(CancellationToken ct) => db.Database.ExecuteSqlRawAsync("""
        UPDATE exam_export SET state='expired', artifact=NULL, digest=NULL
            WHERE expires_at<=clock_timestamp() AND state<>'expired';
        DELETE FROM exam_export WHERE expires_at<=clock_timestamp()-interval '1 day';
        UPDATE exam_export SET state='failed',failure='render_timeout'
            WHERE state='rendering' AND started_at<=clock_timestamp()-interval '6 minutes';
        """, ct);

    internal async Task<bool> RunOneAsync(CancellationToken stopping, ExamPdf.ReadOriginal? reader = null)
    {
        if (!Enabled(config)) return false;
        var claim = (await db.Database.SqlQueryRaw<Claim>("""
            UPDATE exam_export SET state='rendering', started_at=clock_timestamp()
            WHERE id=(SELECT id FROM exam_export WHERE state='queued' AND expires_at>clock_timestamp()
                ORDER BY expires_at LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING id AS "Id", input AS "Input", fingerprint AS "Fingerprint"
            """).ToListAsync(stopping)).SingleOrDefault();
        if (claim == null) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = budget.Token;
        var prior = db.CallerScope;
        string failure;
        try
        {
            var ticket = Payload.Read<Ticket>(claim.Input);
            db.CallerScope = ticket.Owner.Caller;
            var access = ticket.Owner.Access;
            var edition = await CurrentAsync(ticket, claim.Fingerprint, ct);
            reader ??= (id, token) => images.ReadPageAsync(access.Student, id, "full", token, access.Exam);
            var bytes = await ExamPdf.RenderAsync(edition, reader, async progress =>
            {
                Verify(ticket.Owner);
                if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE exam_export SET progress={progress}
                    WHERE id={claim.Id} AND state='rendering' AND expires_at>clock_timestamp()
                    """, ct) != 1) throw new ExtractionException("export_unavailable", 409);
            }, ct);
            await CurrentAsync(ticket, claim.Fingerprint, ct);
            var completed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE exam_export SET artifact={bytes},digest={Payload.HashBytes(bytes)},state='ready'
                WHERE id={claim.Id} AND state='rendering' AND expires_at>clock_timestamp()
                """, ct);
            ExamPilot.Count(completed == 1 ? ExamPilot.Outcome.Ready : ExamPilot.Outcome.Incomplete);
            return true;
        }
        catch (OperationCanceledException) { failure = "render_timeout"; }
        catch (ExtractionException e)
        {
            failure = e.Code switch
            {
                "pdf_missing_glyph" or "pdf_too_large" or "print_table_width" or "print_table_header" => e.Code,
                "incomplete_pdf" or "pdf_font_unavailable" or "renderer_unavailable" => "renderer_unavailable",
                "export_source_changed" or "report_evidence_removed" or "exam_not_found" => "export_source_changed",
                _ => "original_unavailable"
            };
        }
        catch (Exception) { failure = "renderer_unavailable"; }
        finally { db.CallerScope = prior; }
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE exam_export SET state='failed',failure={failure},artifact=NULL,digest=NULL
            WHERE id={claim.Id} AND state='rendering'
            """, CancellationToken.None);
        ExamPilot.Count(changed == 0 || failure == "render_timeout" ? ExamPilot.Outcome.Incomplete : ExamPilot.Outcome.RenderFailed);
        return true;
    }
}

internal sealed class ExamExportWorker(IServiceScopeFactory services, IConfiguration config,
    ILogger<ExamExportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var next = DateTime.UtcNow.AddMinutes(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (ExamExportService.Enabled(config) || DateTime.UtcNow >= next)
                {
                    await using var scope = services.CreateAsyncScope();
                    var jobs = scope.ServiceProvider.GetRequiredService<ExamExportService>();
                    if (DateTime.UtcNow >= next)
                    {
                        await jobs.SweepAsync(stoppingToken);
                        next = DateTime.UtcNow.AddMinutes(1);
                    }
                    if (await jobs.RunOneAsync(stoppingToken)) continue;
                }
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Exam export worker unavailable. Retrying on the next interval.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
