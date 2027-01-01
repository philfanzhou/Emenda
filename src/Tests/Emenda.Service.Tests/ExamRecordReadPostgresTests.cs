using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Learning;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class ExamRecordReadPostgresTests
{
    [Fact]
    public async Task ReadIsScopedPinnedAndCannotDiscloseStateThroughTheOffSwitch()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        db.CallerScope = "portal";
        var config = new ConfigurationManager
        {
            ["Emenda:Mcp:ExamOperations"] = "true", ["Emenda:Mcp:ExamCaller"] = "portal"
        };
        var call = new ExamDelegation("portal", "synthetic", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            2, "get_exam_record", Guid.NewGuid(), Guid.NewGuid(), "");
        var handler = new ExamRecordHandler(db, config);
        async Task<JsonObject> Read(object input, ExamDelegation? alternate = null) =>
            (JsonObject)await handler.ExecuteAsync(alternate ?? call, JsonSerializer.SerializeToElement(input), default);
        async Task<string> Error(object input, ExamDelegation? alternate = null) =>
            (await Assert.ThrowsAsync<ExamRecordException>(() => Read(input, alternate))).Code;
        var page = Guid.NewGuid();
        var sha = new string('a', 64);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({call.Student},{page},{sha},'image/png',123,480,600);
            INSERT INTO student_exam(student_id,id,pages,subject,admission_hash)
            VALUES({call.Student},{call.Exam},ARRAY[{page}]::uuid[],2,'synthetic')
            """);
        Assert.Empty(handler.Operations);
        Assert.Equal("record_unavailable", await Error(new { }));
        config["Emenda:Mcp:ExamRecords"] = "true";
        var empty = await Read(new { });
        Assert.Equal("empty", empty["recordState"]!.ToString());
        Assert.False(empty.ContainsKey("revision"));
        Assert.Equal(sha, empty["evidenceBaseline"]!["pages"]![0]!["digest"]!.ToString());
        Assert.Equal("invalid_request", await Error(new { cursor = "foreign" }));
        Assert.Equal("incompatible_format", await Error(new { compatibility = new { documentFormatVersions = new[] { 9 } } }));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM exam_operation""").SingleAsync());

        var store = new ExamRecordStore(db);
        var writer = ExamRecordWire.Access(call) with { Operation = "emenda_save_exam_record" };
        async Task Save(int revision)
        {
            var body = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalLarge, revision);
            await store.SaveAsync(writer, new(revision, Guid.NewGuid(), 1, body, ExamRecordValidation.Hash(body)));
        }
        await Save(0);
        var summary = await Read(new { });
        Assert.Equal("available", summary["recordState"]!.ToString());
        Assert.Equal("drift_detected", summary["sourceDrift"]!["state"]!.ToString());
        Assert.Equal("incompatible_rules", await Error(new { compatibility = new { ruleCatalogVersions = new[] { "unsupported" } } }));
        var first = await Read(new { view = "questions" });
        var cursor = first["nextCursor"]!.ToString();
        await Save(1);
        var next = new { view = "questions", revision = 1, cursor };
        Assert.Equal(1, (await Read(next))["revision"]!.GetValue<int>());
        Assert.Equal("invalid_cursor", await Error(next, call with { Grant = Guid.NewGuid() }));
        Assert.Equal("record_unavailable", await Error(new { }, call with { Subject = 3 }));
        var pages = await Read(new { view = "pages" });
        Assert.NotNull(pages["recordContext"]);
        Assert.Equal("source_missing", pages["evidence"]![0]!["availabilityReason"]!.ToString());
        config["Emenda:Mcp:ExamRecords"] = "false";
        Assert.Equal("record_unavailable", await Error(new { }));
        var denied = JsonSerializer.Serialize(ExamRecordWire.Failure(call, new ExamRecordException("record_unavailable")));
        Assert.DoesNotContain("versions", denied);
        Assert.DoesNotContain("revision", denied);
    }
}
