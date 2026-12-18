using System.Diagnostics;
using System.Runtime.CompilerServices;
using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit.Abstractions;

namespace Emenda.Service.Tests;

public sealed class ArchivePagePostgresTests(ITestOutputHelper output)
{
    private const string Student = "86ffaebc-5b5e-406e-bcc3-02be2debbfe7";
    private const string Owner = "caller:school";

    private static async Task<Guid> RegisterAsync(MistakeDbContext db)
    {
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({Student},{id},{Payload.HashBytes(id.ToByteArray())},'image/png',100,10,10)
            """);
        return id;
    }

    [Fact]
    public async Task UpgradeKeepsOverlapsAndOldReceiptsAcrossBatchesAndRestarts()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261213000000_StudentWorksheets");
        var page = await RegisterAsync(db);
        var exam = await RegisterAsync(db);
        Guid[] ordered = [page, page];
        var old = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_worksheet(student_id,caller,id,pages,admission_hash,created_at)
            VALUES({Student},{Owner},{old},{ordered},{Payload.HashJson(ordered)},now());
            INSERT INTO student_exam(student_id,id,pages,admission_hash,title,score)
            SELECT {Student},md5(i::text)::uuid,ARRAY[{exam},{exam}],'saved','Archived',85 FROM generate_series(1,205) i
            """);
        await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
        await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
        await ExtractionService.SaveWorksheetAsync(db, Student, Owner, old, ordered, null, default);
        var matches = await ArchivePageChecks.FindAsync(db, Student, Owner, false, [page, exam], [], default);
        Assert.Equal(("existing", old, 1), (matches[0].Kind, matches[0].ArchiveId, matches[0].SourcePosition));
        Assert.Equal("reuse", matches[1].Kind);
        Assert.Empty(await ArchivePageChecks.FindAsync(db, Student, "caller:other", false, [page], [], default));
        Assert.Empty(await ArchivePageChecks.FindAsync(db, "another", Owner, false, [page, exam], [], default));
        Assert.Equal(205, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM student_exam WHERE pages=ARRAY[{exam},{exam}] AND score=85 AND title='Archived'
            """).SingleAsync());
        Assert.Equal(2, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM archive_page_use").SingleAsync());
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM archive_page_cursor").SingleAsync());
    }

    [Fact]
    public async Task InterruptedSecondBatchRollsBackAndRestartsAtTheLastCommittedCursor()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261213000000_StudentWorksheets");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,admission_hash)
            SELECT {Student},lpad(i::text,32,'0')::uuid,ARRAY[md5(i::text)::uuid],'saved'
            FROM generate_series(1,201) i
            """);
        await DatabaseInitializer.UpgradeToTargetAsync(db);
        // Fail after the second batch inserts its page but before the cursor can advance.
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE archive_page_cursor ADD CONSTRAINT interrupt_batch
            CHECK (id <> '00000000-0000-0000-0000-000000000201')
            """);
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            ArchivePageBackfill.RunAsync(db, NullLogger.Instance, default));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal(200, await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM archive_page_use""").SingleAsync());
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-000000000200"),
            await db.Database.SqlQueryRaw<Guid>("""SELECT id AS "Value" FROM archive_page_cursor""").SingleAsync());
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE archive_page_cursor DROP CONSTRAINT interrupt_batch");
        await using var restarted = database.CreateContext();
        await DatabaseInitializer.InitializeAsync(restarted, NullLoggerFactory.Instance);
        Assert.Equal(201, await restarted.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM archive_page_use""").SingleAsync());
        Assert.False(await restarted.Database.SqlQueryRaw<int>("""SELECT 1 AS "Value" FROM archive_page_cursor""").AnyAsync());
    }

    [Fact]
    public async Task ConcurrentOverlappingArchivesLeaveOnlyTheWinnerAndRetryIsIdempotent()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var a = await RegisterAsync(db);
        var b = await RegisterAsync(db);
        var c = await RegisterAsync(db);
        var d = await RegisterAsync(db);
        async Task<bool> Save(Guid id, Guid[] pages)
        {
            await using var writer = database.CreateContext();
            try
            {
                await ExtractionService.SaveWorksheetAsync(writer, Student, Owner, id, pages, null, default);
                return true;
            }
            catch (DuplicatePagesException error)
            {
                Assert.Equal(2, error.Matches.Length);
                return false;
            }
        }
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var saved = await Task.WhenAll(Save(first, [a,b,c]), Save(second, [d,b,a]));
        Assert.NotEqual(saved[0], saved[1]);
        Assert.True(saved[0] ? await Save(first, [a,b,c]) : await Save(second, [d,b,a]));
        Assert.Empty(await ArchivePageChecks.FindAsync(db, Student, Owner, false, [saved[0] ? d : c], [], default));
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM student_worksheet").SingleAsync());
        Assert.Equal(3, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM archive_page_use").SingleAsync());
    }

    [Fact]
    public async Task ObservationIndexesNewWritesAndEnforcementRequiresTheExactOtherArchive()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var id = await RegisterAsync(db);
        var sheet = Guid.NewGuid();
        await ExtractionService.SaveWorksheetAsync(db, Student, Owner, sheet, [id, id], null, default, observeOnly: true);
        await Assert.ThrowsAsync<DuplicatePagesException>(() =>
            ExtractionService.SaveWorksheetAsync(db, Student, Owner, Guid.NewGuid(), [id], null, default));
        var wrong = await ArchivePageChecks.FindAsync(db, Student, Owner, true, [id], [new(id, Guid.NewGuid())], default);
        Assert.Equal("reuse", Assert.Single(wrong).Kind);
        Assert.Empty(await ArchivePageChecks.FindAsync(db, Student, Owner, true, [id], [new(id, sheet)], default));
        var fake = new string('a', 64);
        var candidate = Payload.Identity($"worksheet:{Student}:{fake}");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({Student},{candidate},{new string('b', 64)},'image/png',100,10,10);
            INSERT INTO archive_page_use VALUES ({Student},{candidate},'exam',{Guid.NewGuid()},1)
            """);
        Assert.Empty(await ArchivePageChecks.CheckAsync(db, Student, Owner, true, [fake], default));
    }

    [Fact]
    public async Task ConcurrentDestinationsRequireConfirmationAfterTheFirstCommit()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var author = database.CreateContext();
        await using var other = database.CreateContext();
        var page = await RegisterAsync(author);
        var worksheet = Guid.NewGuid();
        var exam = Guid.NewGuid();
        await using var first = await author.Database.BeginTransactionAsync();
        await ArchivePageChecks.ClaimAsync(author, Student, Owner, false, worksheet, [page], null, false, default);
        await using var second = await other.Database.BeginTransactionAsync();
        var otherPid = ((NpgsqlConnection)other.Database.GetDbConnection()).ProcessID;
        var competing = ArchivePageChecks.ClaimAsync(other, Student, Owner, true, exam, [page], null, false, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await author.Database.SqlQuery<bool>($"""
            SELECT pg_backend_pid() = ANY(pg_blocking_pids({otherPid})) AS "Value"
            """).SingleAsync(timeout.Token))
        {
            Assert.False(competing.IsCompleted, "The second destination must wait for the page lock.");
            await Task.Delay(10, timeout.Token);
        }
        await first.CommitAsync();
        var collision = await Assert.ThrowsAsync<DuplicatePagesException>(() => competing);
        Assert.Equal(new PageMatch(1, "reuse", 1, worksheet, page), Assert.Single(collision.Matches));
        await ArchivePageChecks.ClaimAsync(other, Student, Owner, true, exam, [page], [new(page, worksheet)], false, default);
        await second.CommitAsync();
    }

    private async Task MeasurePreflightAsync(MistakeDbContext db, int previous, int count)
    {
        // Populate the receipt index too. Rotate through valid full digests instead of reusing one hot batch.
        var hashes = Enumerable.Range(0, 7200).Select(i => Payload.HashBytes(BitConverter.GetBytes(i))).ToArray();
        var ids = hashes.Select(hash => Payload.Identity($"worksheet:{Student}:{hash}")).ToArray();
        if (previous == 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
                SELECT {Student},id,digest,'image/png',100,10,10 FROM unnest({ids},{hashes}) AS x(id,digest);
                INSERT INTO archive_page_use(student_id,page_id,scope,archive_id,position)
                SELECT {Student},id,'exam',id,1 FROM unnest({ids}) AS x(id)
                """);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            SELECT {Student},md5(i::text)::uuid,encode(sha256(int4send(i)),'hex'),'image/png',100,10,10
            FROM generate_series({previous + 1},{count}) i
            """);
        await db.Database.ExecuteSqlRawAsync("ANALYZE worksheet_page");
        var lookup = ArchivePageChecks.LookupSql(Student, ids[..60], ["exam", "worksheet:" + Owner], hashes[..60]);
        var plan = await db.Database.SqlQuery<string>(FormattableStringFactory.Create(
            "EXPLAIN (ANALYZE, BUFFERS) " + lookup.Format, lookup.GetArguments())).ToArrayAsync();
        Assert.Contains(plan, line => line.Contains("worksheet_page_pkey"));
        Assert.Contains(plan, line => line.Contains("archive_page_use_pkey"));
        Assert.DoesNotContain(plan, line => line.Contains("Seq Scan on worksheet_page") || line.Contains("Seq Scan on archive_page_use"));
        foreach (var line in plan.Where(line => line.Contains("Index Scan") || line.Contains("Execution Time")))
            output.WriteLine(line);
        var times = new List<double>();
        for (var run = 0; run < 120; run++)
        {
            var batch = hashes[(run * 60)..((run + 1) * 60)];
            var start = Stopwatch.GetTimestamp();
            var matches = await ArchivePageChecks.CheckAsync(db, Student, Owner, true, batch, default);
            if (run >= 20) times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Assert.Equal(60, matches.Length);
        }
        times.Sort();
        output.WriteLine($"History {count}, preflight 60 pages, p95 {times[94]:F3} ms");
    }

    private async Task MeasureSavesAsync(MistakeDbContext db, int count)
    {
        foreach (var size in new[] { 1, 30 })
        {
            var times = new List<double>();
            for (var run = 0; run < 25; run++)
            {
                var ids = Enumerable.Range(0, size).Select(_ => Guid.NewGuid()).ToArray();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
                    SELECT {Student},id,encode(sha256(uuid_send(id)),'hex'),'image/png',100,10,10 FROM unnest({ids}) AS page(id)
                    """);
                var start = Stopwatch.GetTimestamp();
                await ExtractionService.SaveWorksheetAsync(db, Student, Owner, Guid.NewGuid(), ids, null, default);
                if (run >= 5) times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            times.Sort();
            output.WriteLine($"History {count}, save {size} pages, p95 {times[18]:F3} ms");
        }
    }

    [Fact]
    public async Task IndexedBatchLookupAtScale()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.OpenConnectionAsync();
        db.Database.SetCommandTimeout(120);
        var previous = 0;
        var large = Environment.GetEnvironmentVariable("EMENDA_TEST_PAGE_SCALE") == "1";
        foreach (var count in large ? new[] { 10000, 100000, 1000000 } : [10000])
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO archive_page_use(student_id,page_id,scope,archive_id,position)
                SELECT {Student},md5(i::text)::uuid,CASE WHEN i%2=0 THEN 'exam' ELSE 'worksheet:caller:school' END,
                    md5((i/30)::text)::uuid,1 FROM generate_series({previous + 1},{count}) i
                """);
            if (large) await MeasurePreflightAsync(db, previous, count);
            previous = count;
            await db.Database.ExecuteSqlRawAsync("ANALYZE archive_page_use");
            var pool = await db.Database.SqlQuery<Guid>($"""
                SELECT md5((1 + (i * 1753) % {count})::text)::uuid AS "Value" FROM generate_series(1,7200) i
                """).ToArrayAsync();
            var sql = ArchivePageChecks.LookupSql(Student, pool[..60], ["exam", "worksheet:" + Owner]);
            var plan = await db.Database.SqlQuery<string>(FormattableStringFactory.Create(
                "EXPLAIN (ANALYZE, BUFFERS) " + sql.Format, sql.GetArguments())).ToArrayAsync();
            Assert.Contains(plan, line => line.Contains("archive_page_use_pkey"));
            Assert.DoesNotContain(plan, line => line.Contains("Seq Scan on archive_page_use"));
            if (!large) continue;
            await MeasureSavesAsync(db, count);
            foreach (var size in new[] { 1, 30, 60 })
            foreach (var hits in new[] { 0, size / 2, size }.Distinct())
            {
                var times = new List<double>();
                for (var iteration = 0; iteration < 120; iteration++)
                {
                    var ids = pool.AsSpan(iteration * 60, size).ToArray();
                    for (var i = hits; i < size; i++) ids[i] = Guid.NewGuid();
                    var start = Stopwatch.GetTimestamp();
                    var rows = await ArchivePageChecks.FindAsync(db, Student, Owner, false, ids, [], default);
                    if (iteration >= 20) times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    Assert.Equal(hits, rows.Length);
                }
                times.Sort();
                output.WriteLine($"History {count}, pages {size}, hits {hits}, p95 {times[94]:F3} ms");
            }
        }
    }
}
