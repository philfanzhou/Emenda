using System.Text;
using System.Text.Json;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed class LegacyExamImportPostgresTests
{
    [Fact]
    public async Task InterruptedImportRollsBackAndAnExactReplayLeavesEverySourceUntouched()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        var call = f.Call;
        await using var db = database.CreateContext();
        db.CallerScope = f.Config["Emenda:ExamReports:EvidenceCaller"] = call.Caller;
        var actor = new ExamReportStore.Access(call.Student, call.Exam, call.Subject, call.Actor.ToString(), true);
        var drafts = new ExamReportStore(db);
        var imports = new LegacyExamImport(db, new(db), drafts, f.Service(), f.Config);
        await Assert.ThrowsAsync<ExtractionException>(() => imports.InventoryAsync(actor, default));
        const string key = "Emenda:ExamImport:";
        f.Config[key + "Enabled"] = "true";
        f.Config[key + "Actor"] = actor.Actor;
        f.Config[key + "Student"] = actor.Student;
        f.Config[key + "Exam"] = actor.Exam.ToString();
        f.Config[key + "Subject"] = "2";
        await Assert.ThrowsAsync<ExtractionException>(() => imports.InventoryAsync(actor with { Exam = Guid.NewGuid() }, default));
        await Assert.ThrowsAsync<ExtractionException>(() => imports.InventoryAsync(actor with { CanEdit = false }, default));

        var page = new { position = 1, pageId = f.Pages[0] };
        var mark = new { id = "note", type = "text", width = .002, fontSize = .02,
            batchId = "historical", x = .53, y = .42, text = "仅属本页的批注" };
        await f.Data("save_exam_annotations", new { page.position, page.pageId, baseEditToken = (Guid?)null,
            document = new { version = 1, marks = new[] { mark } } });
        var item = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET score=90,max_score=100 WHERE id={call.Exam};
            INSERT INTO mistake_item(id,student_id,subject,grade,source_exam_id,source_upload_id,source_regions,
                review_status,created_at,source_kind,content)
            VALUES({item},{call.Student},2,7,{call.Exam},'source','[]'::jsonb,1,now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Q1','referenceAnswer','A'));
            """);
        Assert.Contains("unresolved_review", (await imports.InventoryAsync(actor, default)).Findings);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE mistake_item SET review_status=2 WHERE id={item}");
        db.ProcessLogs.Add(new() { MistakeItemId = item, StudentId = call.Student, Action = 2 });
        await db.SaveChangesAsync();
        var original = await f.Data("get_exam", new { });
        var annotation = await f.Data("get_exam_annotations", page);
        var photo = (await f.InvokeAsync("get_exam_page", page)).Image;
        var before = await imports.InventoryAsync(actor, default);
        Assert.Null(await drafts.ReadDraftAsync(actor, null, default));
        Assert.Empty(before.Findings);
        Assert.Equal(f.Pages, before.Originals.Select(p => p.Id));
        Assert.Equal(1, before.Originals.First().Comments);
        Assert.Equal(f.ScoreToken, before.ScoreToken);
        Assert.Equal(item, Assert.Single(before.Confirmed));
        Assert.Equal(1, before.Reviews);
        var input = new LegacyExamImport.Input(Guid.NewGuid(), before.Fingerprint, "# 已核实的历史报告\n\n::exam-score");
        await Assert.ThrowsAsync<ExtractionException>(() => imports.ImportAsync(actor, input, default));
        f.Config[key + "Approval"] = input.Approval.ToString();
        f.Config[key + "Fingerprint"] = before.Fingerprint;
        f.Config[key + "BodySha256"] = Payload.HashBytes(Encoding.UTF8.GetBytes(input.Body));
        f.Config[key + "SourceReference"] = Guid.NewGuid().ToString();
        f.Config[key + "SourceKind"] = "page-note";
        await Assert.ThrowsAsync<ExtractionException>(() => imports.ImportAsync(actor, input, default));
        f.Config[key + "SourceKind"] = "verified-markdown";
        await Assert.ThrowsAsync<ExtractionException>(() => imports.ImportAsync(actor, input with { Body = mark.text }, default));

        await using (var conflict = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO student_exam(student_id,id,subject,pages,admission_hash)
                VALUES({call.Student},{Guid.NewGuid()},2,{f.Pages.Reverse().ToArray()},'same originals')
                """);
            Assert.Contains("ambiguous_exam", (await imports.InventoryAsync(actor, default)).Findings);
            await conflict.RollbackAsync();
        }

        // Fault injection is confined to this disposable database and fires only on the first attempt.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE import_attempt;
            CREATE FUNCTION disturb_import() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('import_attempt') = 1 THEN UPDATE student_exam SET score=89; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER import_check AFTER INSERT ON exam_report_revision FOR EACH ROW EXECUTE FUNCTION disturb_import();
            """);
        Assert.Equal("import_evidence_changed", (await Assert.ThrowsAsync<ExtractionException>(
            () => imports.ImportAsync(actor, input, default))).Code);
        Assert.Null(await drafts.ReadDraftAsync(actor, null, default));
        var result = await imports.ImportAsync(actor, input, default);
        Assert.Equal(result, await imports.ImportAsync(actor, input, default));
        Assert.Equal(1, result.Revision);
        Assert.Equal(before.Fingerprint, (await imports.InventoryAsync(actor, default)).Fingerprint);
        Assert.Equal(input.Body, (await drafts.ReadDraftAsync(actor, null, default))!.Body);
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM exam_report_revision").SingleAsync());

        f.Config[key + "Enabled"] = "false";
        await Assert.ThrowsAsync<ExtractionException>(() => imports.ImportAsync(actor, input, default));
        Assert.True(JsonElement.DeepEquals(original, await f.Data("get_exam", new { })));
        Assert.True(JsonElement.DeepEquals(annotation, await f.Data("get_exam_annotations", page)));
        Assert.Equal(photo, (await f.InvokeAsync("get_exam_page", page)).Image);
        var published = new ExamPublicationService(db, drafts, new(db));
        Assert.Empty(await published.HistoryAsync(actor, default));
        for (var n = 0; n < before.Originals.Length; n++)
        {
            var p = new { position = n + 1, pageId = f.Pages[n] };
            var available = (await f.InvokeAsync("get_exam_page", p)).Image!;
            Assert.Equal(before.Originals[n].Sha256, Payload.HashBytes(available));
            Assert.Equal(before.Originals[n].MarksHash, ReportSources.Hash(
                before.Originals[n].EditToken != null ? (await f.Data("get_exam_annotations", p)).GetProperty("document") : (JsonElement?)null));
        }
    }
}
