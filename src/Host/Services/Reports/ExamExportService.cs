using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Access = Emenda.Host.Services.Reports.ExamReportStore.Access;

namespace Emenda.Host.Services.Reports;

internal sealed partial class ExamExportService(MistakeDbContext db, ExamPublicationService publications,
    ReportSources sources, ExamReportStore drafts, ExtractionService images, IConfiguration config)
{
    internal sealed record Owner(Access Access, string Caller, string Channel, Guid Binding)
    {
        internal string Key => Payload.HashJson(this);
    }
    internal sealed record Request(string Mode, int? Revision, Guid RequestKey);
    internal sealed record Options(int? Published, int? Draft, bool Compilation, string[] Omissions);
    internal sealed record Receipt(Guid JobId, string Mode, int? Revision);
    internal sealed record Status(Guid JobId, string Mode, int? Revision, string State, int Progress, int Total,
        DateTime ExpiresAt, string? Failure, bool Retryable, int? Length, string? Sha256);
    private sealed record Ticket(Owner Owner, Request Request);
    private sealed record Row(Guid Id, string Input, string Fingerprint, string State, int Progress, int Total,
        DateTime Expires, string? Failure, int? Length, string? Digest);
    private static readonly string[] Omissions = ["整卷分析报告", "未经确认的内容"];
    private const string Section = "Emenda:ExamExports:";

    internal static bool Enabled(IConfiguration config) => config.GetValue<bool>(Section + "Enabled") &&
        (!config.GetSection("Emenda:ExamPilot").Exists() ||
            bool.TryParse(config["Emenda:ExamPilot:Export"], out bool enabled) && enabled);
    private bool AllowsDraft(Owner owner) => owner.Channel == "portal" && owner.Access.CanEdit &&
        config.GetValue<bool>(Section + "DraftPreview");

    private ReportEvidence.Scope Verify(Owner owner)
    {
        var a = owner.Access;
        ExamPilot.Require(config, a.Student, ExamPilot.Capability.Export);
        var audience = config.GetSection(Section + "Students").Get<string[]>();
        if (!Enabled(config) || string.IsNullOrEmpty(owner.Caller) || owner.Caller != db.CallerScope ||
            owner.Caller != config["Emenda:ExamReports:EvidenceCaller"] || owner.Binding == Guid.Empty ||
            (audience is { Length: > 0 } && !audience.Contains(a.Student)))
            throw new ExtractionException("export_unavailable", 403);
        return new(owner.Caller, a.Student, a.Subject, a.Exam);
    }

    private static bool CanCompile(ReportSources.Snapshot source) =>
        source.Corrections.Length > 0 && source.Score is { Earned: not null, Maximum: not null } &&
        ReportChecks.Assess(source).Issues.All(i => i.Severity != "error");

    private async Task<int?> PublishedAsync(Access access, CancellationToken ct)
    {
        try { return (await publications.ReadAsync(access, null, ct)).Publication.Revision; }
        catch (ExtractionException e) when (e.Code == "report_not_found") { return null; }
    }

    internal async Task<Options> ChoicesAsync(Owner owner, CancellationToken ct)
    {
        var source = await sources.ReadAsync(Verify(owner), false, ct);
        int? published = await PublishedAsync(owner.Access, ct);
        int? draft = AllowsDraft(owner) ? (await drafts.ReadDraftAsync(owner.Access, null, ct))?.Number : null;
        bool partial = published == null && CanCompile(source);
        return new(published, draft, partial, partial ? Omissions : []);
    }

    private async Task<PrintEdition> ResolveAsync(Ticket ticket, CancellationToken ct)
    {
        var (owner, request) = ticket;
        var scope = Verify(owner);
        var access = owner.Access;
        switch (request.Mode)
        {
            case "published" when request.Revision > 0:
                var published = await publications.ReadAsync(access, request.Revision, ct);
                return PrintEdition.Published(published);
            case "draft" when request.Revision > 0 && AllowsDraft(owner):
                var draft = await publications.PreviewAsync(access, ct);
                if (draft.Revision != request.Revision || draft.Issues.Any(i => i.Severity == "error"))
                    throw new ExtractionException("export_source_changed", 409);
                return new($"教师预览  /  未发布草稿 V{draft.Revision}", draft.Sources, draft.Document);
            case "compilation" when request.Revision == null:
                var source = await sources.ReadAsync(scope, false, ct);
                if (await PublishedAsync(access, ct) != null || !CanCompile(source))
                    throw new ExtractionException("compilation_unavailable", 409);
                var body = "# 已有资料汇编\n\n本次未包含" + string.Join("、", Omissions) + "。仅列出已记录的成绩和已收录的错题。\n\n::mistake-list";
                return new("已有资料汇编  /  非完整报告", source, source.Resolve(body, scope));
            default: throw new ExtractionException("export_mode_denied", 403);
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions PrintJson = new(Payload.Json) { MaxDepth = 128 };
    private static string Version(PrintEdition edition) => Payload.HashBytes(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            edition.Label, evidence = edition.Sources.Fingerprint(), edition.Document
        }, PrintJson));

    private async Task<PrintEdition> CurrentAsync(Ticket ticket, string fingerprint, CancellationToken ct)
    {
        var edition = await ResolveAsync(ticket, ct);
        if (Version(edition) != fingerprint) throw new ExtractionException("export_source_changed", 409);
        return edition;
    }

    private async Task<Row?> FindAsync(Owner owner, Guid? id, Guid? request, CancellationToken ct)
    {
        var scope = Verify(owner);
        return await db.Database.SqlQuery<Row>($"""
            SELECT id AS "Id", input AS "Input", fingerprint AS "Fingerprint", progress AS "Progress", total AS "Total",
                CASE WHEN expires_at<=clock_timestamp() THEN 'expired' ELSE state END AS "State",
                expires_at AS "Expires", failure AS "Failure", octet_length(artifact) AS "Length", digest AS "Digest"
            FROM exam_export WHERE owner_key={owner.Key} AND student_id={scope.Student} AND exam_id={scope.Exam}
                AND (id={id}::uuid OR request_key={request}::uuid)
                AND EXISTS(SELECT 1 FROM student_exam WHERE student_id={scope.Student} AND id={scope.Exam} AND subject={scope.Subject})
            """).SingleOrDefaultAsync(ct);
    }

    internal async Task<Receipt> StartAsync(Owner owner, Request input, CancellationToken ct)
    {
        var scope = Verify(owner);
        if (input.RequestKey == Guid.Empty) throw new ExtractionException("invalid_request");
        if (input.Mode == "draft" && !AllowsDraft(owner)) throw new ExtractionException("export_mode_denied", 403);
        var ticket = new Ticket(owner, input);
        var json = Payload.Serialize(ticket);
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;
        var locked = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM student_exam WHERE student_id={scope.Student} AND id={scope.Exam}
                AND subject={scope.Subject} FOR UPDATE
            """).ToListAsync(ct);
        if (locked.Count != 1) throw new ExtractionException("exam_not_found", 404);
        var previous = await FindAsync(owner, null, input.RequestKey, ct);
        if (previous != null)
        {
            if (previous.Input != json) throw new ExtractionException("request_conflict", 409);
            if (previous.State == "expired") throw new ExtractionException("export_expired", 410);
            return new(previous.Id, input.Mode, input.Revision);
        }
        var active = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM exam_export WHERE owner_key={owner.Key}
                AND state IN ('queued','rendering','ready') AND expires_at>clock_timestamp()
            """).SingleAsync(ct);
        if (active >= 5) throw new ExtractionException("export_limit", 429);
        var edition = await ResolveAsync(ticket, ct);
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO exam_export(id,student_id,exam_id,owner_key,request_key,input,fingerprint,state,progress,total,expires_at)
            VALUES({id},{scope.Student},{scope.Exam},{owner.Key},{input.RequestKey},{json},{Version(edition)},'queued',0,
                {edition.Sources.Originals.Length},clock_timestamp()+interval '30 minutes')
            """, ct);
        Verify(owner);
        if (tx != null) await tx.CommitAsync(ct);
        return new(id, input.Mode, input.Revision);
    }

    internal async Task<Status> GetAsync(Owner owner, Guid id, CancellationToken ct)
    {
        var row = await FindAsync(owner, id, null, ct) ?? throw new ExtractionException("export_missing", 404);
        var ticket = Payload.Read<Ticket>(row.Input);
        if (ticket.Request.Mode == "draft" && !AllowsDraft(owner)) throw new ExtractionException("export_mode_denied", 403);
        return new(id, ticket.Request.Mode, ticket.Request.Revision, row.State, row.Progress, row.Total, row.Expires,
            row.Failure, row.State == "failed" && row.Failure is "renderer_unavailable" or "render_timeout" or "original_unavailable",
            row.State == "ready" ? row.Length : null, row.State == "ready" ? row.Digest : null);
    }

    internal async Task<Status> CancelAsync(Owner owner, Guid id, CancellationToken ct)
    {
        await GetAsync(owner, id, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE exam_export SET state='cancelled', artifact=NULL, digest=NULL
            WHERE id={id} AND owner_key={owner.Key} AND state IN ('queued','rendering','ready')
            """, ct);
        return await GetAsync(owner, id, ct);
    }

    internal async Task<byte[]> DownloadAsync(Owner owner, Guid id, int? offset, CancellationToken ct)
    {
        var row = await FindAsync(owner, id, null, ct) ?? throw new ExtractionException("export_missing", 404);
        if (row.State == "expired") throw new ExtractionException("export_expired", 410);
        if (row.State != "ready" || row.Length == null || offset < 0 || offset >= row.Length)
            throw new ExtractionException("export_unavailable", 409);
        // Keep the evidence stable from the final check through the file or chunk read.
        // Use the same lock order as a publication and never hold it during rendering or network I/O.
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;
        await sources.ReadAsync(Verify(owner), true, ct);
        var ticket = Payload.Read<Ticket>(row.Input);
        await CurrentAsync(ticket, row.Fingerprint, ct);
        int start = offset.GetValueOrDefault() + 1, size = offset == null ? row.Length.Value : 256 * 1024;
        var bytes = await db.Database.SqlQuery<byte[]>($"""
            SELECT substring(artifact FROM {start} FOR {size}) AS "Value" FROM exam_export
            WHERE id={id} AND owner_key={owner.Key} AND state='ready' AND expires_at>clock_timestamp()
                AND EXISTS(SELECT 1 FROM student_exam WHERE student_id={owner.Access.Student}
                    AND id={owner.Access.Exam} AND subject={owner.Access.Subject})
            """).SingleOrDefaultAsync(ct);
        Verify(owner);
        if (bytes == null || bytes.Length == 0 || offset == null && Payload.HashBytes(bytes) != row.Digest)
            throw new ExtractionException("export_unavailable", 409);
        if (tx != null) await tx.CommitAsync(ct);
        return bytes;
    }
}
