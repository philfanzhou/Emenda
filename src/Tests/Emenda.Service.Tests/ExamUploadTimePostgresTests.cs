using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Emenda.Database;
using Emenda.Host.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class ExamUploadTimePostgresTests
{
    private const string Previous = "20270102030000_MistakeAnalysisFields";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task MigrationBackfillsUploadTimeAndDowngradeDropsIt()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);

        var withRevision = Guid.NewGuid();
        var withoutRevision = Guid.NewGuid();
        foreach (var id in new[] { withRevision, withoutRevision })
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO student_exam(student_id,id,title,subject,exam_date,pages,admission_hash)
                VALUES('s',{id},'legacy',2,DATE '2020-01-01',ARRAY[{Guid.NewGuid()}]::uuid[],'hash')
                """);
        var stamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var requestKey = Guid.NewGuid();
        var digest = new string('a', 64);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES('s',{withRevision},1,1,{requestKey},{digest},'tester',{stamp},CAST({"{}"} AS jsonb))
            """);

        Assert.Equal(0, await ColumnCountAsync(db));

        var upgraded = await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.Equal(61, upgraded.ToVersion);
        Assert.Equal(stamp, await UploadTimeAsync(db, withRevision));
        Assert.NotEqual(default, await UploadTimeAsync(db, withoutRevision));
        Assert.Equal(1, await IndexCountAsync(db));
        var defaulted = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,admission_hash)
            VALUES('s',{defaulted},ARRAY[{Guid.NewGuid()}]::uuid[],'default')
            """);
        Assert.NotEqual(default, await UploadTimeAsync(db, defaulted));

        await migrator.MigrateAsync(Previous);
        Assert.Equal(0, await ColumnCountAsync(db));

        var reapplied = await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.Equal(61, reapplied.ToVersion);
        Assert.NotEqual(default, await UploadTimeAsync(db, withRevision));
    }

    [Fact]
    public async Task ExamListOrdersByUploadTimeDescendingWithSubjectFilterRegardlessOfExamDate()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var signer = RSA.Create(2048);
        using var root = new ExtractionHostFixture(database.Connection);
        const string trust = "Emenda:Security:PortalStudentAssertions:0:";
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [trust + "CallerName"] = "http-tests", [trust + "Issuer"] = "https://portal.example",
                [trust + "Audience"] = "emenda-images", [trust + "PublicKeyPem"] = signer.ExportSubjectPublicKeyInfoPem()
            })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var student = Guid.NewGuid().ToString();
        var rootPath = "/api/intake/extractions/collection/" + student;

        async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body };
            var claims = PortalStudentAssertionTests.Claims();
            claims["sub"] = student; claims["caller"] = "http-tests";
            claims["purpose"] = "worksheet-collection:" + method.Method;
            claims["route"] = path.Split('?')[0];
            request.Headers.Add(PortalStudentAssertion.HeaderName, PortalStudentAssertionTests.Sign(signer, claims));
            return await client.SendAsync(request);
        }

        async Task<Guid> Upload(int index)
        {
            var bytes = ExtractionTestImages.Page(index).Content;
            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new("image/png");
            var receipt = await Data<JsonElement>(await Send(HttpMethod.Put, rootPath + "/worksheet-pages", content));
            return receipt.GetProperty("imageId").GetGuid();
        }

        var uploadSeq = 0;
        async Task<(Guid Id, object Body, DateTimeOffset CreatedAt)> Save(string title, int? subject, string? examDate, decimal? score)
        {
            var id = Guid.NewGuid();
            var pageId = await Upload(++uploadSeq);
            var body = new { title, subject, examDate, score, maxScore = score.HasValue ? 100m : (decimal?)null, pages = new[] { pageId } };
            (await Send(HttpMethod.Put, rootPath + "/exams/" + id, JsonContent.Create(body))).EnsureSuccessStatusCode();
            await Task.Delay(25);
            var detail = await Data<JsonElement>(await Send(HttpMethod.Get, rootPath + "/exams/" + id));
            return (id, body, detail.GetProperty("createdAt").GetDateTimeOffset());
        }

        var e1 = await Save("first", 2, "2026-12-31", 80);
        var e2 = await Save("second", 3, "2020-01-01", null);
        var e3 = await Save("third", 2, "2026-06-15", 90);
        var e4 = await Save("fourth", null, null, null);
        var expected = new[] { e4.Id, e3.Id, e2.Id, e1.Id };

        Assert.Equal(expected, await ListIdsAsync(Send, rootPath, ""));

        var math = await Data<JsonElement>(await Send(HttpMethod.Get, rootPath + "/exams?subject=2"));
        Assert.Equal(new[] { e3.Id, e1.Id }, math.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToArray());
        Assert.Equal(new[] { 2, 3 }, math.GetProperty("subjects").EnumerateArray().Select(x => x.GetInt32()).ToArray());

        var english = await Data<JsonElement>(await Send(HttpMethod.Get, rootPath + "/exams?subject=3"));
        Assert.Equal(new[] { e2.Id }, english.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToArray());

        var details = new { title = "second", subject = 3, examDate = "2027-01-01", score = 77, maxScore = 100 };
        (await Send(HttpMethod.Put, rootPath + "/exams/" + e2.Id + "/details", JsonContent.Create(details))).EnsureSuccessStatusCode();
        Assert.Equal(expected, await ListIdsAsync(Send, rootPath, ""));

        (await Send(HttpMethod.Put, rootPath + "/exams/" + e1.Id, JsonContent.Create(e1.Body))).EnsureSuccessStatusCode();
        Assert.Equal(expected, await ListIdsAsync(Send, rootPath, ""));
        var afterReplay = await Data<JsonElement>(await Send(HttpMethod.Get, rootPath + "/exams/" + e1.Id));
        Assert.Equal(e1.CreatedAt, afterReplay.GetProperty("createdAt").GetDateTimeOffset());
    }

    private static async Task<List<Guid>> ListIdsAsync(
        Func<HttpMethod, string, HttpContent?, Task<HttpResponseMessage>> send, string rootPath, string query)
    {
        var list = await Data<JsonElement>(await send(HttpMethod.Get, rootPath + "/exams" + query, null));
        return list.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();
    }

    private static async Task<int> ColumnCountAsync(MistakeDbContext db) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM information_schema.columns
            WHERE table_schema='public' AND table_name='student_exam' AND column_name='created_at'
            """).SingleAsync();

    private static async Task<int> IndexCountAsync(MistakeDbContext db) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_indexes
            WHERE schemaname='public' AND tablename='student_exam' AND indexname='student_exam_created_idx'
            """).SingleAsync();

    private static async Task<DateTimeOffset> UploadTimeAsync(MistakeDbContext db, Guid id) =>
        await db.Database.SqlQuery<DateTimeOffset>($"""
            SELECT created_at AS "Value" FROM student_exam WHERE student_id='s' AND id={id}
            """).SingleAsync();

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        using var json = JsonDocument.Parse(text);
        return json.RootElement.GetProperty("data").Deserialize<T>(Json)!;
    }
}
