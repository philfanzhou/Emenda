using Emenda.Database;
using Emenda.Host.Security;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;

namespace Emenda.Host;

public static partial class ExtractionEndpoints
{
    private static readonly object ReportAccessKey = new();

    private static ExamReportStore.Access ReportAccess(HttpContext http) =>
        (ExamReportStore.Access)http.Items[ReportAccessKey]!;

    internal static ExamReportStore.Access AuthorizeReport(HttpContext http, IConfiguration config, MistakeDbContext db)
    {
        var student = (string)http.Request.RouteValues["student"]!;
        var exam = Guid.Parse((string)http.Request.RouteValues["exam"]!);
        int subject = int.Parse((string)http.Request.RouteValues["subject"]!, System.Globalization.CultureInfo.InvariantCulture);
        var actor = http.Request.Headers["X-Emenda-Report-Actor"].ToString();
        var teacher = Guid.TryParseExact(actor, "D", out var id) && id != Guid.Empty && actor == id.ToString("D");
        var caller = db.CallerScope;
        string? owner = config["Emenda:ExamReports:EvidenceCaller"];
        if (string.IsNullOrWhiteSpace(caller) || string.IsNullOrWhiteSpace(owner) ||
            subject is < MinExamSubject or > MaxExamSubject || exam == Guid.Empty ||
            !(teacher ? caller == config["Emenda:ExamReports:EditorCaller"] :
                actor == "family" && caller == config["Emenda:ExamReports:ReaderCaller"]) ||
            !PortalStudentAssertion.VerifyReport(http, config, student, actor))
            throw new ExtractionException("report_access_denied", 403);
        // Only a trusted report adapter can bind both portals to the same archive owner.
        db.CallerScope = owner;
        return new(student, exam, subject, actor, teacher);
    }

    private static void MapExamReports(WebApplication app)
    {
        var group = app.MapGroup("/api/exam-reports/{student:guid}/{exam:guid}/{subject:int}");
        MapErrors(group);
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var db = http.RequestServices.GetRequiredService<MistakeDbContext>();
            var caller = db.CallerScope;
            try
            {
                http.Items[ReportAccessKey] = AuthorizeReport(http, app.Configuration, db);
                http.Response.Headers["X-Emenda-Report-Version"] = "1";
                return await next(context);
            }
            catch (ExamReportStore.Conflict error)
            {
                ExamPilot.Count(ExamPilot.Outcome.Conflict);
                return Results.Json(new { success = false, errorCode = error.Message, error.CurrentRevision }, statusCode: 409);
            }
            catch (ExtractionException error) when (error.Status is 403 or 409)
            {
                ExamPilot.Count(error.Status == 403 ? ExamPilot.Outcome.Denied : ExamPilot.Outcome.Conflict);
                throw;
            }
            catch (ReportDocument.Invalid error)
            {
                return Results.Json(new { success = false, errorCode = error.Message, error.Line, error.Column,
                    error.Page, error.ItemId }, statusCode: 422);
            }
            finally { db.CallerScope = caller; }
        });
        group.MapGet("/draft", async (HttpContext http, int? revision, ExamReportStore store, CancellationToken ct) =>
            Ok(await store.ReadDraftAsync(ReportAccess(http), revision, ct) ?? throw new ExtractionException("report_not_found", 404)));
        group.MapPut("/draft", async (HttpContext http, ExamReportStore.Edit input, ExamReportStore store, CancellationToken ct) =>
            Ok(await store.SaveDraftAsync(ReportAccess(http), input, ct)));
        group.MapGet("/preview", async (HttpContext http, ExamPublicationService service, CancellationToken ct) =>
            Ok(await service.PreviewAsync(ReportAccess(http), ct)));
        group.MapPost("/publish", async (HttpContext http, ExamPublicationService.Publish input,
            ExamPublicationService service, CancellationToken ct) =>
            Ok(await service.PublishAsync(ReportAccess(http), input, ct)));
        group.MapGet("/published", async (HttpContext http, int? revision, ExamPublicationService service, CancellationToken ct) =>
            Ok((await service.ReadAsync(ReportAccess(http), revision, ct)).Visible()));
        group.MapGet("/history", async (HttpContext http, ExamPublicationService service, CancellationToken ct) =>
            Ok(await service.HistoryAsync(ReportAccess(http), ct)));
        group.MapGet("/legacy/inventory", async (HttpContext http, LegacyExamImport service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            return Ok(await service.InventoryAsync(ReportAccess(http), ct));
        });
        group.MapPost("/legacy/import", async (HttpContext http, LegacyExamImport.Input input,
            LegacyExamImport service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            return Ok(await service.ImportAsync(ReportAccess(http), input, ct));
        });

        ExamExportService.Owner Owner(HttpContext http, Guid binding)
        {
            http.Response.Headers.CacheControl = "private, no-store";
            return new(ReportAccess(http), http.RequestServices.GetRequiredService<MistakeDbContext>().CallerScope!,
                "portal", binding);
        }
        const string root = "/exports/{binding:guid}";
        group.MapGet(root + "/options", async (HttpContext http, Guid binding, ExamExportService service, CancellationToken ct) =>
            Ok(await service.ChoicesAsync(Owner(http, binding), ct)));
        group.MapPost(root, async (HttpContext http, Guid binding, ExamExportService.Request input,
            ExamExportService service, CancellationToken ct) =>
            Ok(await service.StartAsync(Owner(http, binding), input, ct)));
        group.MapGet(root + "/{id:guid}", async (HttpContext http, Guid binding, Guid id, ExamExportService service, CancellationToken ct) =>
            Ok(await service.GetAsync(Owner(http, binding), id, ct)));
        group.MapDelete(root + "/{id:guid}", async (HttpContext http, Guid binding, Guid id, ExamExportService service, CancellationToken ct) =>
            Ok(await service.CancelAsync(Owner(http, binding), id, ct)));
        group.MapGet(root + "/{id:guid}/file", async (HttpContext http, Guid binding, Guid id, ExamExportService service, CancellationToken ct) =>
            Results.File(await service.DownloadAsync(Owner(http, binding), id, null, ct), "application/pdf", "exam.pdf"));
    }
}
