using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Learning;
using Emenda.Host.Services.Records;

namespace Emenda.Service.Tests;

public sealed class ExamRecordScoringPostgresTests
{
    [Fact]
    public async Task PreviewAndCommitExpandTheSameRulesAndPinnedReadRetainsTheEvidence()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (handler, call, config, baseline, initial) = await ExamRecordPreflightPostgresTests.PrepareAsync(db);
        config["Emenda:Mcp:ExamRecordWrites"] = "true";
        async Task<JsonObject> Invoke(string operation, object input)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(input);
            var request = call with
            {
                Operation = operation, Request = Guid.NewGuid(), Invocation = Guid.NewGuid(),
                Digest = ExamRecordValidation.Hash(bytes)
            };
            return (JsonObject)await handler.ExecuteAsync(request, ExamTransport.Parse(bytes), default);
        }

        initial["evidence"]![0]!["locator"] = JsonNode.Parse("""
            {"kind":"coarse_region","region":{"x":0.1,"y":0.1,"width":0.4,"height":0.2}}
            """);
        var first = await Invoke("save_exam_record", new
        {
            expectedRevision = 0, formatVersion = 1, baselineDigest = baseline.Digest,
            requestKey = Guid.NewGuid(), delta = initial
        });
        Assert.Equal("committed", first["outcome"]!.ToString());
        var delta = new
        {
            scoringRules = new[]
            {
                new { id = "units", each = 2, instruction = "2 points each", evidence = new[] { "ev" },
                    targets = new[] { new { question = "q1", checks = new[] { "p1" } } } }
            }
        };
        var preview = await Invoke("validate_exam_record", new
            { expectedRevision = 1, formatVersion = 1, baselineDigest = baseline.Digest, delta });
        Assert.True(preview.ContainsKey("normalizedChanges"), preview.ToJsonString());
        var original = await Invoke("get_exam_record", new { view = "questions", revision = 1 });
        Assert.False(original.ContainsKey("scoringRules"));
        var saved = await Invoke("save_exam_record", new
        {
            expectedRevision = 1, formatVersion = 1, baselineDigest = baseline.Digest,
            requestKey = Guid.NewGuid(), delta
        });
        Assert.Equal("committed", saved["outcome"]!.ToString());
        var read = await Invoke("get_exam_record", new { view = "questions", revision = 2 });
        Assert.True(JsonNode.DeepEquals(preview["normalizedChanges"]!["scoringRules"], read["scoringRules"]));
        var group = Assert.Single(read["slice"]![0]!["scoreGroups"]!.AsArray())!;
        Assert.Equal(preview["normalizedChanges"]!["questions"]![0]!["scoreGroups"]![0]!["id"]!.ToString(),
            group["id"]!.ToString());
        Assert.Equal("reconstructed", group["basis"]!["value"]!.ToString());
        Assert.Equal("ev", group["earned"]!["evidence"]![0]!.ToString());
        Assert.Equal(2m, group["earned"]!["value"]!.GetValue<decimal>());
    }
}
