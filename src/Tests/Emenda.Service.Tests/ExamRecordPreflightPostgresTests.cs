using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Learning;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class ExamRecordPreflightPostgresTests
{
    [Fact]
    public async Task SharedGuideDeltaPassesPreflightUsingOnlyCurrentPageMetadata()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (handler, call, _, baseline, _) = await PrepareAsync(db);
        var page = Assert.Single(baseline.Pages);
        // Wire fixture. The published example is separately verified by Automation.
        var example = """
            {
              "evidence": [{
                "id": "ev", "pageId": "<pageId>", "sourceVersion": "<sourceVersion>",
                "sourceDigest": "<digest>", "locator": { "kind": "page" }
              }],
              "questions": [{
                "ref": "q1",
                "paperSection": { "value": "A", "origin": "transcription", "evidence": ["ev"] },
                "printedNumber": { "value": "1", "origin": "transcription", "evidence": ["ev"] },
                "responsePositions": [{
                  "ref": "p1",
                  "printedLabel": { "value": "a", "origin": "transcription", "evidence": ["ev"] },
                  "response": {
                    "state": { "value": "answered", "origin": "transcription", "evidence": ["ev"] },
                    "finalAnswer": { "value": "3 m", "origin": "transcription", "evidence": ["ev"] }
                  }
                }]
              }]
            }
            """
            .Replace("<pageId>", page.PageId.ToString("D"))
            .Replace("<sourceVersion>", page.SourceVersion)
            .Replace("<digest>", page.Digest);
        var delta = JsonNode.Parse(example);
        var result = (JsonObject)await handler.ExecuteAsync(call, JsonSerializer.SerializeToElement(new
        {
            expectedRevision = 0, formatVersion = 1, baselineDigest = baseline.Digest, delta
        }), default);
        Assert.True(result.ContainsKey("normalizedChanges"), result.ToJsonString());
        Assert.Equal(1, result["coverage"]!["answerAreas"]!["covered"]!.GetValue<int>());
    }

    internal static async Task<(ExamRecordHandler Handler, ExamDelegation Call, ConfigurationManager Config,
        ExamRecordBaseline Baseline, JsonObject Delta)> PrepareAsync(MistakeDbContext db)
    {
        db.CallerScope = "portal";
        var config = new ConfigurationManager
        {
            ["Emenda:Mcp:ExamOperations"] = "true", ["Emenda:Mcp:ExamCaller"] = "portal",
            ["Emenda:Mcp:ExamRecords"] = "true"
        };
        var call = new ExamDelegation("portal", "synthetic", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            2, "validate_exam_record", Guid.NewGuid(), Guid.NewGuid(), "");
        var page = Guid.NewGuid();
        var sha = new string('a', 64);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({call.Student},{page},{sha},'image/png',123,480,600);
            INSERT INTO student_exam(student_id,id,pages,subject,admission_hash)
            VALUES({call.Student},{call.Exam},ARRAY[{page}]::uuid[],2,'synthetic')
            """);
        var baseline = await ExamRecordBaseline.ReadAsync(db, call, default);
        object Fact(string value) => new { value, origin = "transcription", evidence = new[] { "ev" } };
        var delta = JsonSerializer.SerializeToNode(new
        {
            evidence = new[] { new { id = "ev", pageId = page, sourceVersion = baseline.Pages[0].SourceVersion,
                sourceDigest = sha, locator = new { kind = "page" } } },
            questions = new[] { new { @ref = "q1", paperSection = Fact("A"), printedNumber = Fact("1"),
                responsePositions = new[] { new { @ref = "p1", printedLabel = Fact("a"),
                    response = new { state = Fact("answered"), finalAnswer = Fact("private-answer") } } } } }
        })!.AsObject();
        return (new ExamRecordHandler(db, config), call, config, baseline, delta);
    }

    [Fact]
    public async Task ReadOnlyProposalRejectsStaleOrUntrustedEvidenceWithoutAllocatingAnything()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (handler, call, config, baseline, delta) = await PrepareAsync(db);
        async Task<JsonObject> Preview(string? digest = null) => (JsonObject)await handler.ExecuteAsync(call,
            JsonSerializer.SerializeToElement(new { expectedRevision = 0, formatVersion = 1,
                baselineDigest = digest ?? baseline.Digest, delta }), default);
        var first = await Preview();
        Assert.True(first.ContainsKey("coverage"), first.ToJsonString());
        Assert.Equal("new", first["references"]![0]!["predictedOutcome"]!.ToString());
        Assert.False(first["references"]![0]!.AsObject().ContainsKey("stableId"));
        Assert.True(JsonNode.DeepEquals(first, await Preview()));
        var stale = await Preview(new string('b', 64));
        Assert.Equal("rejected", stale["outcome"]!.ToString());
        Assert.Contains("stale_evidence", stale.ToJsonString());
        Assert.False(stale.ContainsKey("normalizedChanges"));
        delta["questions"]![0]!["printedNumber"]!["origin"] = "human_confirmation";
        Assert.Equal("rejected", (await Preview())["outcome"]!.ToString());
        config["Emenda:Mcp:ExamRecords"] = "false";
        Assert.Equal("record_unavailable", (await Assert.ThrowsAsync<ExamRecordException>(() => Preview())).Code);
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""
            SELECT ((SELECT count(*) FROM exam_operation) + (SELECT count(*) FROM paper_record_revision))::int AS "Value"
            """).SingleAsync());
    }
}
