using System.Text.Json;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;

namespace Emenda.Host.Learning;

internal sealed class ExamExportHandler(ExamExportService jobs, IConfiguration config) : IExamHandler
{
    public IReadOnlyCollection<string> Operations => ExamExportService.Enabled(config)
        ? ["export_exam_pdf", "get_exam_export", "cancel_exam_export"] : [];

    public bool Authorized(ExamDelegation call) => call.Caller == config["Emenda:ExamReports:EvidenceCaller"] &&
        call.Actor != Guid.Empty && call.Grant != Guid.Empty && Operations.Contains(call.Operation);

    private sealed record Start(string Mode, int? Revision = null);
    private sealed record Query(Guid JobId, int? Offset = null);
    private sealed record Cancel(Guid JobId);

    public async Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct)
    {
        if (!Authorized(call)) throw new ExtractionException("export_mode_denied", 403);
        var owner = new ExamExportService.Owner(new(call.Student, call.Exam, call.Subject, call.Actor.ToString(), false),
            call.Caller, "mcp", call.Grant);
        if (call.Operation == "export_exam_pdf")
        {
            var input = payload.Read<Start>();
            return await jobs.StartAsync(owner, new(input.Mode, input.Revision, call.Request), ct);
        }
        if (call.Operation == "cancel_exam_export")
            return await jobs.CancelAsync(owner, payload.Read<Cancel>().JobId, ct);
        var query = payload.Read<Query>();
        var status = await jobs.GetAsync(owner, query.JobId, ct);
        if (query.Offset == null) return status;
        var content = await jobs.DownloadAsync(owner, query.JobId, query.Offset, ct);
        return new { status, query.Offset, content, nextOffset = query.Offset + content.Length };
    }
}
