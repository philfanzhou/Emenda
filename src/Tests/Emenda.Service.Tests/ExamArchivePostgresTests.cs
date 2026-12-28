using System.Text;
using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Repositories;
using Emenda.Domain.Services;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Reports;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Images;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;

namespace Emenda.Service.Tests;

internal sealed class ExamMcpFixture(PostgresTestDatabase database, bool configured = true)
{
    internal readonly ExamDelegation Call = new("portal", Guid.NewGuid().ToString(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), 2, "", Guid.NewGuid(), Guid.NewGuid(), "");
    internal readonly Guid ScoreToken = Guid.NewGuid();
    internal readonly Guid[] Pages = [Guid.NewGuid(), Guid.NewGuid()];
    internal readonly ConfigurationManager Config = new();
    internal readonly DbContextOptions<MistakeDbContext> Options =
        new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(database.Connection).Options;

    internal ExtractionService Service() => new(Options, new LayoutObjectStore(Options, database.Files),
        Moq.Mock.Of<IQuestionAnalysisClient>(), Moq.Mock.Of<Emenda.Host.Services.Layout.ILayoutDetectionClient>(),
        Microsoft.Extensions.Options.Options.Create(configured ? TestExtraction.Configured() : new ExtractionOptions()),
        NullLogger<ExtractionService>.Instance);

    internal async Task SeedAsync()
    {
        Config["Emenda:Mcp:ExamOperations"] = "true";
        Config["Emenda:Mcp:ExamCaller"] = Call.Caller;
        await using var db = database.CreateContext();
        for (var i = 0; i < Pages.Length; i++)
        {
            var orientation = i == 0 ? 6 : 1;
            var bytes = ExamArchiveTests.Original(orientation);
            var hash = Payload.HashBytes(bytes);
            var page = Pages[i] = Payload.Identity($"worksheet:{Call.Student}:{hash}");
            await LayoutObjectStore.PutAsync(database.Files, ImageLayout.ExamPage(Call.Student, Call.Exam, page, "image/png"), bytes, "image/png");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height,orientation)
                VALUES({Call.Student},{page},{hash},'image/png',{bytes.Length},{(i == 0 ? 240 : 140)},{(i == 0 ? 140 : 240)},{orientation})
                """);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,subject,pages,admission_hash,score_token)
            VALUES({Call.Student},{Call.Exam},2,{Pages},'test',{ScoreToken})
            """);
    }

    internal async Task<(JsonElement Body, byte[]? Image)> InvokeAsync(string operation, object payload,
        ExamDelegation? identity = null, Guid? request = null, bool denied = false)
    {
        var body = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
        var call = (identity ?? Call) with { Operation = operation, Request = request ?? Guid.NewGuid(),
            Invocation = Guid.NewGuid(), Digest = ExamDelegation.Hash(Encoding.UTF8.GetBytes(body)) };
        if (operation == "list_exams") call = call with { Exam = Guid.Empty };
        await using var db = database.CreateContext();
        db.CallerScope = call.Caller;
        var service = Service();
        var domain = new MistakeDomainService(new MistakeItemRepository(db), new ProcessLogRepository(db), new UnitOfWork(db));
        var dispatcher = new ExamDispatcher(db, Config, [new ExamArchiveHandler(db, service, new ExamTeaching()),
            new ExamRecordHandler(db, Config),
            new ExamCandidatesHandler(db, service), new ExamReviewHandler(db, service, domain, Config),
            new ExamReportHandler(new(db), new(db, new(db), new(db)), new(db), Config),
            new ExamExportHandler(new(db, new(db, new(db), new(db)), new(db), new(db), service, Config), Config)]);
        var input = new CallToolRequestParams
        {
            Name = operation, Arguments = new Dictionary<string, JsonElement>
            {
                ["requestId"] = JsonSerializer.SerializeToElement(call.Request),
                ["payload"] = JsonSerializer.SerializeToElement(body),
                [call.Exam == Guid.Empty ? "subject" : "examId"] = call.Exam == Guid.Empty
                    ? JsonSerializer.SerializeToElement(call.Subject) : JsonSerializer.SerializeToElement(call.Exam)
            }
        };
        var response = await dispatcher.InvokeAsync(call, input, CancellationToken.None);
        if (denied)
        {
            Assert.True(response.IsError);
            return (default, null);
        }
        Assert.False(response.IsError == true, operation);
        return (JsonSerializer.Deserialize<JsonElement>(Assert.IsType<TextContentBlock>(response.Content[0]).Text),
            response.Content.OfType<ImageContentBlock>().SingleOrDefault()?.DecodedData.ToArray());
    }

    internal async Task<JsonElement> Data(string op, object payload, Guid? request = null)
    {
        var result = (await InvokeAsync(op, payload, request: request)).Body;
        Assert.True(result.GetProperty("success").GetBoolean(), result.GetRawText());
        return result.GetProperty("data");
    }
}

public sealed partial class ExamArchivePostgresTests
{
    [Fact]
    public async Task ContextAndConcurrentEditsStayOnOneAuthorizedArchive()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        var list = await f.Data("list_exams", new { });
        Assert.Equal(f.Call.Exam, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        foreach (var identity in new[] { f.Call with { Student = "other" }, f.Call with { Subject = 3 } })
            Assert.Equal(404, (await f.InvokeAsync("get_exam_analysis_context", new { }, identity)).Body.GetProperty("status").GetInt32());
        var context = await f.Data("get_exam_analysis_context", new { });
        Assert.Equal(ExamTeaching.Version, context.GetProperty("versions").GetProperty("guide").GetString());
        var exam = context.GetProperty("exam");
        Assert.Equal(f.Pages, exam.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()));
        Assert.Equal(0, context.GetProperty("state").GetProperty("revision").GetInt32());
        Assert.Contains("score_unknown", context.GetProperty("checks").EnumerateArray().Select(c => c.GetString()));

        async Task Race(string op, object payload, string error)
        {
            var writes = await Task.WhenAll(f.InvokeAsync(op, payload), f.InvokeAsync(op, payload));
            Assert.Single(writes.Where(w => w.Body.GetProperty("success").GetBoolean()));
            var conflict = Assert.Single(writes.Where(w => !w.Body.GetProperty("success").GetBoolean()));
            Assert.Equal(error, conflict.Body.GetProperty("errorCode").GetString());
        }
        await Race("save_exam_score", new { f.ScoreToken, provenance = "school", score = 0, maxScore = 50 }, "score_conflict");
        var scored = await f.Data("get_exam", new { });
        Assert.Equal("school", scored.GetProperty("provenance").GetString());
        Assert.Equal(0, scored.GetProperty("score").GetProperty("earned").GetInt32());
        var relabel = await f.InvokeAsync("save_exam_score", new { scoreToken = scored.GetProperty("scoreToken"),
            provenance = "provisional", score = 0, maxScore = 50 });
        Assert.Equal("preserve_recorded_score", relabel.Body.GetProperty("errorCode").GetString());
        var pageId = f.Pages[0];
        var page = new { pageId, position = 1 };
        var original = (await f.InvokeAsync("get_exam_page", page)).Image!;
        var edit = new { pageId, position = 1, baseEditToken = (Guid?)null, document = ExamArchiveTests.Mark() };
        var preview = await f.InvokeAsync("preview_exam_annotations", edit);
        Assert.NotNull(preview.Image);
        var content = JsonSerializer.SerializeToUtf8Bytes(edit);
        var sha256 = ExamDelegation.Hash(content);
        var uploadRequestId = Guid.NewGuid();
        await f.Data("save_exam_annotations", new { stage = "begin", length = content.Length, sha256,
            baseVersion = scored.GetProperty("fingerprint") }, uploadRequestId);
        await f.Data("save_exam_annotations", new { stage = "part", part = 0,
            data = Convert.ToBase64String(content), sha256 }, uploadRequestId);
        var pending = new { uploadRequestId, sha256 };
        Assert.Equal(preview.Image, (await f.InvokeAsync("preview_exam_annotations", pending)).Image);
        Assert.Equal(404, (await f.InvokeAsync("preview_exam_annotations", pending, f.Call with { Grant = Guid.NewGuid() }))
            .Body.GetProperty("status").GetInt32());
        await Race("save_exam_annotations", edit, "annotation_conflict");
        var stored = await f.Data("get_exam_annotations", page);
        Assert.True(JsonElement.DeepEquals(stored.GetProperty("document"),
            preview.Body.GetProperty("data").GetProperty("document")));
        var readBack = await f.InvokeAsync("preview_exam_annotations", new { pageId, position = 1,
            baseEditToken = stored.GetProperty("editToken"), document = (object?)null });
        Assert.Equal(preview.Image, readBack.Image);
        Assert.Equal(original, (await f.InvokeAsync("get_exam_page", page)).Image);
        Assert.NotEqual(exam.GetProperty("fingerprint").GetString(),
            (await f.Data("get_exam", new { })).GetProperty("fingerprint").GetString());
    }
}
