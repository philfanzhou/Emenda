using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Learning;
using Emenda.Host.Services.Records;

namespace Emenda.Service.Tests;

public sealed class ExamLocationPostgresTests
{
    [Fact]
    public async Task RepeatedSelectionsAreSeparatedByTheirRegionsAndReadBackPerRevisionAsync()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (handler, call, config, baseline, delta) = await ExamRecordPreflightPostgresTests.PrepareAsync(db);
        config["Emenda:Mcp:ExamRecordWrites"] = "true";
        async Task<JsonObject> Invoke(string op, object args)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(args);
            return (JsonObject)await handler.ExecuteAsync(call with
            {
                Operation = op + "_exam_record", Request = Guid.NewGuid(), Invocation = Guid.NewGuid(),
                Digest = ExamRecordValidation.Hash(bytes)
            }, ExamTransport.Parse(bytes), default);
        }
        Task<JsonObject> Preview(int revision, JsonObject edit) => Invoke("validate",
            new { expectedRevision = revision, formatVersion = 1, baselineDigest = baseline.Digest, delta = edit });
        Task<JsonObject> Commit(int revision, JsonObject edit) => Invoke("save",
            new { expectedRevision = revision, formatVersion = 1, baselineDigest = baseline.Digest,
                delta = edit, requestKey = Guid.NewGuid() });
        var q = delta["questions"]![0]!.DeepClone();
        q["ref"] = "q2";
        q["printedNumber"]!["value"] = "2";
        q["responsePositions"]![0]!["ref"] = "p2";
        delta["questions"]!.AsArray().Add(q);
        var preview = await Preview(0, delta);
        Assert.Equal(2, preview["locationReview"]!["flagged"]!.GetValue<int>());
        Assert.Contains("disambiguate_response_area", preview.ToJsonString());
        Assert.Equal("committed", (await Commit(0, delta))["outcome"]!.ToString());
        JsonNode Region(string id, decimal y)
        {
            var descriptor = delta["evidence"]![0]!.DeepClone();
            descriptor["id"] = id;
            descriptor["locator"] = JsonSerializer.SerializeToNode(new
            {
                kind = "coarse_region", region = new { x = 0.2m, y, width = 0.5m, height = 0.1m }
            });
            return descriptor;
        }
        var areas = new JsonObject
        {
            ["evidence"] = new JsonArray(Region("first", .1m), Region("second", .45m)),
            ["locations"] = JsonNode.Parse("""
            [{"target":"p1","purpose":"response","evidence":["first"]},
             {"target":"p2","purpose":"response","evidence":["second"]},
             {"target":"q1","purpose":"material","evidence":["ev"]}]
            """)
        };
        foreach (var (key, value) in new[] { ("target","absent"), ("purpose","answer"), ("target","q2") })
        {
            var invalid = areas.DeepClone().AsObject();
            invalid["locations"]![0]![key] = value;
            Assert.Equal("rejected", (await Preview(1, invalid))["outcome"]!.ToString());
        }
        var bad = areas.DeepClone().AsObject();
        bad["locations"]![0]!["evidence"]![0] = "missing";
        Assert.Contains("dangling_evidence_reference", (await Preview(1, bad)).ToJsonString());
        var result = await Preview(1, areas);
        Assert.True(result.ContainsKey("locationReview"), result.ToJsonString());
        Assert.Equal(0, result["locationReview"]!["flagged"]!.GetValue<int>());
        var saved = await Commit(1, areas);
        Assert.Equal("committed", saved["outcome"]!.ToString());
        Assert.Equal(3, saved["receipt"]!["savedScope"]!["locationTargets"]!.AsArray().Count);
        var slice = await Invoke("get", new { view = "questions", revision = 2 });
        Assert.Equal(3, slice["locations"]!.AsObject().Count);
        Assert.Equal(2, slice["locationReview"]!["levels"]!["position"]!.GetValue<int>());
        var historical = await Invoke("get", new { view = "questions", revision = 1 });
        Assert.False(historical.ContainsKey("locations"));
        Assert.Equal(2, historical["locationReview"]!["flagged"]!.GetValue<int>());
        var retry = await Commit(2, areas);
        Assert.False(retry["receipt"]!["changed"]!.GetValue<bool>());
        var edit = new JsonObject
        {
            ["locations"] = JsonNode.Parse("""
                [{"target":"p1","purpose":"response","mode":"replace","reason":"Remove overlap","remove":["first"],"evidence":["tight"]}]
                """),
            ["evidence"] = new JsonArray(Region("tight", .2m))
        };
        var revised = await Commit(2, edit);
        Assert.Equal("committed", revised["outcome"]!.ToString());
        Assert.Equal("rejected", (await Preview(3, edit))["outcome"]!.ToString());
        var current = await Invoke("get", new { view = "questions", revision = 3 });
        Assert.DoesNotContain("first", current["locations"]!.ToJsonString());
        Assert.Contains("first", slice["locations"]!.ToJsonString());
        edit["locations"]![0]!["mode"] = "withdraw";
        edit["locations"]![0]!["remove"] = new JsonArray("tight");
        edit["locations"]![0]!["evidence"] = new JsonArray();
        edit.Remove("evidence");
        Assert.Equal("committed", (await Commit(3, edit))["outcome"]!.ToString());
        var fragments = new JsonObject
        {
            ["evidence"] = new JsonArray(Region("base", .12m), Region("insert", .26m), Region("note", .7m)),
            ["locations"] = JsonNode.Parse("""
                [{"target":"p1","purpose":"response","evidence":["base"]},
                 {"target":"p1","purpose":"insertion","evidence":["insert"]},
                 {"target":"p1","purpose":"marginNote","evidence":["note"]}]
                """)
        };
        var invalidPage = fragments.DeepClone().AsObject();
        invalidPage["locations"]![1]!["evidence"] = new JsonArray("ev");
        Assert.Equal("rejected", (await Preview(4, invalidPage))["outcome"]!.ToString());
        Assert.Contains("retain_inserted_text", (await Preview(4, fragments)).ToJsonString());
        Assert.Equal("committed", (await Commit(4, fragments))["outcome"]!.ToString());
        var read = await Invoke("get", new { view = "questions", revision = 5 });
        Assert.Contains("insertion", read["locations"]!.ToJsonString());
        Assert.Contains("inspect_margin_note", read["locationReview"]!.ToJsonString());
    }
}
