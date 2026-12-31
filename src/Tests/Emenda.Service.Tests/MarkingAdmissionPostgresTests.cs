using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Emenda.Service.Intake;
using Emenda.Host;
using Emenda.Host.Security;
using ServiceMantle.ApiKey;
using Emenda.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Emenda.Host.Services.Extraction;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed class MarkingAdmissionPostgresTests
{
    [Fact]
    public async Task ConcurrentCrossPageAdmissionIsUniqueAndDoesNotScheduleAnotherInitialReview()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        const string key = "marking-integration-tests-material-secret";
        using var factory = new ExtractionHostFixture(database.Connection);
        using var app = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("MaterialReview:Key", key);
            b.UseSetting("MaterialReview:AdapterAppId", "exercita");
            b.UseSetting("MaterialReview:Owner", "http-tests");
            b.ConfigureTestServices(services => services.AddSingleton(Options.Create(new ExtractionOptions())));
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        client.DefaultRequestHeaders.Add("X-Material-Review", key);
        var student = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var grant = Guid.NewGuid();
        var source = Guid.NewGuid();
        var id = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var images = new[] { new { sourceId = first, bytes = ExtractionTestImages.Page(1).Content },
            new { sourceId = second, bytes = ExtractionTestImages.Page(2).Content } };
        var regions = new[] { new ExtractionRegion(first, 0, 0, 1, 1), new ExtractionRegion(second, 0, 0, 1, 1) };
        var evidenceId = Guid.NewGuid();
        var request = new
        {
            requestId = Guid.NewGuid(),
            snapshot = "v1",
            grade = 9,
            subject = 2,
            images,
            regions,
            composition = new { rows = new[] { new[] { 0 }, new[] { 1 } } },
            question = new
            {
                id,
                statement = "Problem",
                contextMissing = false,
                answers = new[] { new { evidenceId, @ref = "3.1", judgement = "missing", basis = new { rule = "Visible empty line" } } }
            }
        };
        var kind = "homework";
        Task<HttpResponseMessage> Call(string operation, object admission, Guid? material = null) =>
            client.PostAsJsonAsync("/api/repractice/review/" + operation,
                new { kind, student, actor, grant, subjects = new[] { 2 }, id = material ?? source, admission });
        async Task<JsonElement> Success(string operation, object admission, Guid? material = null)
        {
            using var reply = await Call(operation, admission, material);
            Assert.True(reply.IsSuccessStatusCode, $"{reply.StatusCode}: {await reply.Content.ReadAsStringAsync()}");
            return await reply.Content.ReadFromJsonAsync<JsonElement>();
        }
        var query = new { ids = new[] { id } };
        Assert.Empty((await Success("admitted", query)).GetProperty("ids").EnumerateArray());
        var writes = await Task.WhenAll(Success("admit", request), Success("admit", request));
        Assert.Single(writes.Where(w => !w.GetProperty("replayed").GetBoolean()));
        var item = writes[0].GetProperty("itemId").GetGuid();
        using var reader = app.CreateClient();
        reader.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var filter = $"/api/mistakes?studentId={student}&grade=0&subject=0&reviewStatus=4&page=1&size=10";
        var sourceFilter = $"&materialKind=homework&materialId={source}";
        var countsUrl = $"/api/mistakes/material-counts?studentId={student}&materialKind=homework&ids={source}";
        async Task AssertCountAsync(int expected)
        {
            var page = (await reader.GetFromJsonAsync<JsonElement>(filter + sourceFilter)).GetProperty("data");
            Assert.Equal(source, page.GetProperty("materialId").GetGuid());
            Assert.Equal(expected, page.GetProperty("pageMeta").GetProperty("totalCount").GetInt32());
            var counts = (await reader.GetFromJsonAsync<JsonElement>(countsUrl)).GetProperty("data").GetProperty("counts");
            Assert.Equal(expected, counts.GetProperty(source.ToString()).GetInt32());
            if (expected == 0) return;
            var linked = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(id, linked.GetProperty("materialQuestionId").GetGuid());
            Assert.Equal(item, linked.GetProperty("id").GetGuid());
            Assert.Equal(9, linked.GetProperty("grade").GetInt32());
        }
        await AssertCountAsync(1);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(filter + "&materialKind=exam")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(filter + sourceFilter + $"&examId={source}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(countsUrl + string.Concat(Enumerable.Repeat($"&ids={source}", 20)))).StatusCode);
        Assert.Equal(item, writes[1].GetProperty("itemId").GetGuid());
        Assert.Equal(id, Assert.Single((await Success("admitted", query)).GetProperty("ids").EnumerateArray()).GetGuid());
        // Adopt the standard header without changing the owner or weakening the legacy pair.
        client.DefaultRequestHeaders.Add("X-Api-Key", ExtractionHostFixture.CallerKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call("admitted", query)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Emenda-Api-Key");
        client.DefaultRequestHeaders.Remove("X-Material-Review");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call("admitted", query)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Material-Review", key);
        Assert.Equal(id, Assert.Single((await Success("admitted", query)).GetProperty("ids").EnumerateArray()).GetGuid());

        var registry = app.Services.GetRequiredService<CallerRegistry>();
        var store = registry.DynamicStore!;
        var dedicated = ApiCredential.GenerateKey();
        await store.CreateAsync("exercita", dedicated, "operator", "", ["review.read"], null, default);
        client.DefaultRequestHeaders.Remove("X-Material-Review");
        // A portal still has the old product key. Adapter grants must never reach it.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call("admitted", query)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Api-Key");
        client.DefaultRequestHeaders.Add("X-Api-Key", dedicated);
        client.DefaultRequestHeaders.Add("X-Emenda-Caller", "untrusted");
        Assert.Equal(id, Assert.Single((await Success("admitted", query)).GetProperty("ids").EnumerateArray()).GetGuid());
        await store.UpdateAsync("exercita", null, null, scopes: ["product.access"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/mistakes")).StatusCode);
        await store.UpdateAsync("exercita", null, null, scopes: ["review.read"]);
        var owner = (await registry.ListAsync()).Single(c => c.Name == "http-tests");
        var productKey = ApiCredential.GenerateKey();
        Assert.NotNull(await store.RotateAsync(owner, productKey, "operator", default));
        reader.DefaultRequestHeaders.Remove("X-Emenda-Api-Key");
        reader.DefaultRequestHeaders.Add("X-Api-Key", productKey);
        await store.UpdateAsync(owner.Name, false, null);
        Assert.Equal(HttpStatusCode.Forbidden, (await Call("admitted", query)).StatusCode);
        await store.UpdateAsync(owner.Name, true, null);
        var previous = (await registry.ListAsync()).Single(c => c.Name == "exercita");
        var rotated = ApiCredential.GenerateKey();
        Assert.NotNull(await store.RotateAsync(previous, rotated, "operator", default));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call("admitted", query)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Api-Key");
        client.DefaultRequestHeaders.Add("X-Api-Key", rotated);
        client.DefaultRequestHeaders.Add("X-Material-Review", key);
        // The old second secret must not upgrade a scoped read-only credential.
        Assert.Equal(HttpStatusCode.Forbidden, (await Call("admit", request)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/mistakes")).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Material-Review");
        Assert.Equal(id, Assert.Single((await Success("admitted", query)).GetProperty("ids").EnumerateArray()).GetGuid());
        client.DefaultRequestHeaders.Remove("X-Api-Key");
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", rotated);
        Assert.Equal(HttpStatusCode.Forbidden, (await Call("admit", request)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Emenda-Api-Key");
        client.DefaultRequestHeaders.Add("X-Api-Key", rotated);
        await store.UpdateAsync(previous.Name, null, null, scopes: ["review.read", "mistake.collect",
            "mistake.recrop", "mistake.sync"]);
        var retry = await Success("admit", request with { requestId = Guid.NewGuid() });
        Assert.Equal(item, retry.GetProperty("itemId").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await Call("admit", request with { snapshot = "changed" })).StatusCode);
        using (var denied = await client.PostAsJsonAsync("/api/repractice/review/tasks", new
        {
            kind = "mistake", student, actor, grant, subjects = new[] { 2 }, id = item, work = new { }
        })) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await store.UpdateAsync(previous.Name, null, null, scopes: ["review.read", "review.tasks", "mistake.collect",
            "mistake.recrop", "mistake.sync"]);
        async Task<JsonElement> Audit(string op, object work)
        {
            using var reply = await client.PostAsJsonAsync("/api/repractice/review/" + op,
                new { kind = "mistake", student, actor, grant, subjects = new[] { 2 }, id = item, work });
            var json = await reply.Content.ReadAsStringAsync();
            Assert.True(reply.IsSuccessStatusCode, $"{reply.StatusCode}: {json}");
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        var task = Assert.Single((await Audit("tasks", new { })).GetProperty("tasks").EnumerateArray());
        Assert.Equal("mistakeAudit", task.GetProperty("target").GetString());
        var taskId = task.GetProperty("taskId").GetGuid();
        var lease = (await Audit("claim", new { taskId })).GetProperty("data").GetProperty("lease").GetGuid();
        var before = await Audit("feedback-context", new { taskId, lease });
        Assert.NotEmpty(Assert.Single(before.GetProperty("images").EnumerateArray()).GetBytesFromBase64());
        await using (var gate = database.CreateContext())
            Assert.False(await gate.LearningItems(student.ToString()).IgnoreQueryFilters().AnyAsync());
        var revised = await Success("recrop", request with
        {
            requestId = Guid.NewGuid(),
            regions = new[] { regions[0] with { X0 = .25 }, regions[1] }
        });
        Assert.Equal(item, revised.GetProperty("itemId").GetGuid());
        var after = await Audit("feedback-context", new { taskId, lease });
        var current = after.GetProperty("data");
        Assert.NotEqual(Assert.Single(before.GetProperty("images").EnumerateArray()).GetString(),
            Assert.Single(after.GetProperty("images").EnumerateArray()).GetString());
        var decision = new { taskId, lease, decision = "confirmed", reason = "Picture verified", body = "fixture",
            fragment = current.GetProperty("version").GetString(),
            revision = current.GetProperty("context").GetProperty("version").GetInt32() };
        Assert.NotEqual(before.GetProperty("data").GetProperty("version").GetString(), decision.fragment);
        using (var stale = await client.PostAsJsonAsync("/api/repractice/review/resolve", new
        {
            kind = "mistake", student, actor, grant, subjects = new[] { 2 }, id = item,
            work = decision with { fragment = before.GetProperty("data").GetProperty("version").GetString() }
        })) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        for (var i = 0; i < 2; i++)
            Assert.Equal("corrected", (await Audit("resolve", decision)).GetProperty("data").GetProperty("outcome").GetString());
        Assert.Empty((await Audit("tasks", new { })).GetProperty("tasks").EnumerateArray());
        await using (var gate = database.CreateContext())
            Assert.True(await gate.LearningItems(student.ToString()).IgnoreQueryFilters().AnyAsync());
        var sync = new
        {
            requestId = Guid.NewGuid(),
            snapshot = "v2",
            revision = 2,
            subject = 2,
            question = request.question with { answers = new[] { request.question.answers[0] with { judgement = "correct" } } }
        };
        var issue = Guid.NewGuid();
        await using (var pending = database.CreateContext())
            await pending.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO review_task(id,owner,student_id,subject,kind,source_id,version,state,due,attempts,payload,created_at,lease)
                VALUES ({issue},'http-tests',{student.ToString()},2,'mistake',{item},'before','processing',now(),1,
                    jsonb_build_object('category','misjudged'),now(),gen_random_uuid())
                """);
        Assert.Equal(item, (await Success("sync", sync)).GetProperty("itemId").GetGuid());
        Assert.True((await Success("sync", sync)).GetProperty("replayed").GetBoolean());
        await using (var corrected = database.CreateContext())
            Assert.Equal(3, (await corrected.MistakeItems.IgnoreQueryFilters().SingleAsync(m => m.Id == item)).ReviewStatus);
        await AssertCountAsync(0);
        await Success("sync", sync with { revision = 3, requestId = Guid.NewGuid(), question = request.question });
        var otherSource = Guid.NewGuid();
        await AssertCountAsync(1);
        var other = await Success("admit", request with { requestId = Guid.NewGuid() }, otherSource);
        await Success("sync", sync with { requestId = Guid.NewGuid() }, otherSource);
        Assert.NotEqual(item, other.GetProperty("itemId").GetGuid());
        await using var db = database.CreateContext();
        Assert.Equal(2, await db.MistakeItems.IgnoreQueryFilters().CountAsync());
        Assert.All(await db.MistakeItems.IgnoreQueryFilters().ToListAsync(), row => Assert.Equal("http-tests", row.SourceCaller));
        Assert.Equal(2, await db.ExtractionQuestions.CountAsync());
        Assert.Equal(2, (await db.MistakeItems.IgnoreQueryFilters().SingleAsync(m => m.Id == item)).ReviewStatus);
        Assert.Equal(0, await db.ExtractionJobs.CountAsync(j => j.Status == "Queued"));
        foreach (var native in new[] { "worksheet", "exam" })
        {
            kind = native;
            var material = Guid.NewGuid();
            var doc = JsonSerializer.Serialize(new
            {
                version = 1, marks = Array.Empty<object>(),
                marking = new
                {
                    questions = new[] {
                new { request.question.id, request.question.statement, request.question.contextMissing, request.question.answers, subject = 2 }
            },
                    receipts = new[] { request.requestId }
                }
            });
            if (kind == "exam")
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO student_exam(student_id,id,pages,subject,admission_hash,score)
                    VALUES ({student.ToString()},{material},ARRAY[{first}],2,'test',55)
                    """);
                var document = JsonSerializer.Deserialize<JsonElement>(doc);
                var token = await ExtractionEndpoints.StoreAnnotationAsync(student.ToString(), material, 1,
                    new(actor, 2, null, document), db, default, publishMarking: true);
                var edited = JsonSerializer.SerializeToElement(new
                {
                    version = 1, marks = Array.Empty<object>(), marking = new { questions = Array.Empty<object>() },
                    reviewMeta = new { origin = "marking" }
                });
                await ExtractionEndpoints.StoreAnnotationAsync(student.ToString(), material, 1,
                    new(actor, 2, token, edited), db, default);
                Assert.Equal("editor", await db.Database.SqlQuery<string>($"""
                    SELECT document_json->'reviewMeta'->>'origin' AS "Value" FROM student_exam_annotation
                    WHERE exam_id={material}
                    """).SingleAsync());
            }
            else
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO student_worksheet(student_id,caller,id,pages,admission_hash,created_at)
                    VALUES ({student.ToString()},'caller:http-tests',{material},ARRAY[{first}],'test',now());
                    INSERT INTO student_material_annotation VALUES ({student.ToString()},'http-tests','worksheet',{material},1,
                        {first.ToString()},'hash',{doc}::jsonb,gen_random_uuid(),{actor},now())
                    """);
            var prior = await db.ExtractionQuestions.AsNoTracking().SingleAsync(q => q.ItemId == item);
            Guid existing;
            if (kind == "exam")
            {
                existing = prior.Id;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE student_exam SET analysis_job={prior.JobId} WHERE id={material}
                    """);
            }
            else
            {
                existing = Guid.NewGuid();
                var recovery = JsonSerializer.Serialize(new { items = new[] {
                    new { kind, id = material, questionId = existing, itemId = item } } });
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE student_material_annotation
                    SET document_json=document_json || jsonb_build_object('recovery',{recovery}::jsonb)
                    WHERE source_id={material}
                    """);
            }
            var lookup = new { ids = new[] { existing, id } };
            Assert.Equal(existing, Assert.Single((await Success("admitted", lookup, material))
                .GetProperty("ids").EnumerateArray()).GetGuid());
            Assert.Empty((await Success("admitted", lookup, Guid.NewGuid())).GetProperty("ids").EnumerateArray());
            var beforeCount = await db.ExtractionJobs.CountAsync();
            var duplicate = request with { question = request.question with { id = existing } };
            Assert.Equal(HttpStatusCode.Conflict, (await Call("admit", duplicate, material)).StatusCode);
            Assert.Equal(beforeCount, await db.ExtractionJobs.CountAsync());
            var saved = await Success("admit", request with { requestId = Guid.NewGuid() }, material);
            Assert.NotEqual(item, saved.GetProperty("itemId").GetGuid());
            Assert.Equal(HttpStatusCode.Conflict, (await Call("sync", sync, material)).StatusCode);
        }
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM review_task WHERE payload->>'category'='mistakeAudit'
                AND state='completed' AND result->>'outcome'='rejected'
            """).SingleAsync());
        Assert.Equal(4, await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM review_task WHERE payload->>'category'='mistakeAudit'
            """).SingleAsync());
        Assert.Equal(issue, await db.Database.SqlQueryRaw<Guid>("""SELECT id AS "Value" FROM review_task WHERE kind='mistake' AND payload->>'category'='misjudged'""").SingleAsync());
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM review_task
            WHERE kind='mistake' AND state='superseded' AND lease IS NULL AND result->>'verified'='true'
            """).SingleAsync());
    }
}
