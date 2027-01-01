using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class BackupRestorePostgresTests
{
    private const string Initial = "20260514051544_InitialCreate";
    private const string ProcessLog = "20260612030015_AddStudentIdToProcessLog";
    private const string Reanalyze = "20260626000000_AddReanalyzeJob";
    private static readonly string[] BusinessTables = ["mistake_item", "process_log"];

    [Fact]
    public async Task ExamPublicationAndPrivateOriginalRestoreTogetherWithWritesFenced()
    {
        await using var drill = await Drill.CreateAsync();
        await using var source = drill.Context(drill.Source);
        await source.GetService<IMigrator>().MigrateAsync("20261220110000_ExamSectionScores");
        var student = Guid.NewGuid().ToString();
        var exam = Guid.NewGuid();
        var item = Guid.NewGuid();
        var bytes = ExamArchiveTests.Original(1);
        var digest = Payload.HashBytes(bytes);
        var page = Payload.Identity($"worksheet:{student}:{digest}");
        var backup = Path.Combine(drill.Directory, digest + ".png");
        await File.WriteAllBytesAsync(backup, bytes);
        await source.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height,orientation)
            VALUES({student},{page},{digest},'image/png',{bytes.Length},140,240,1);
            INSERT INTO student_exam(student_id,id,pages,subject,admission_hash)
            VALUES({student},{exam},ARRAY[{page}],2,'saved');
            INSERT INTO mistake_item(id,student_id,subject,grade,source_exam_id,source_upload_id,source_regions,
                review_status,created_at,source_kind,content)
            VALUES({item},{student},2,7,{exam},'source','[]'::jsonb,2,now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Question','referenceAnswer','A'))
            """);
        await source.GetService<IMigrator>().MigrateAsync();
        source.CallerScope = "portal";
        var access = new ExamReportStore.Access(student, exam, 2, "editor", true);
        var edit = new ExamReportStore.Edit(0, Guid.NewGuid(), 1, "# Review\n\n::mistake-list", "verified");
        var pilot = new ConfigurationManager();
        pilot["Emenda:ExamPilot:Students:0"] = student;
        var drafts = new ExamReportStore(source, pilot);
        var publications = new ExamPublicationService(source, drafts, new(source));
        await Assert.ThrowsAsync<ExtractionException>(() => drafts.SaveDraftAsync(access, edit, default));
        pilot["Emenda:ExamPilot:Draft"] = "true";
        var saved = await drafts.SaveDraftAsync(access, edit, default);
        var preview = await publications.PreviewAsync(access, default);
        var publish = new ExamPublicationService.Publish(1, null, preview.Fingerprint, Guid.NewGuid());
        await Assert.ThrowsAsync<ExtractionException>(() => publications.PublishAsync(access, publish, default));
        pilot["Emenda:ExamPilot:Draft"] = "false";
        pilot["Emenda:ExamPilot:Publish"] = "true";
        var receipt = await publications.PublishAsync(access, publish, default);
        pilot["Emenda:ExamPilot:Publish"] = "false";

        var dump = await drill.DumpAsync();
        var target = await drill.NewDatabaseAsync();
        await drill.RestoreAsync(dump, target);
        await using var db = drill.Context(target);
        db.CallerScope = "portal";
        var restored = new ExamReportStore(db, pilot);
        var reader = new ExamPublicationService(db, restored, new(db));
        Assert.Equal(saved, await restored.SaveDraftAsync(access, edit, default));
        Assert.Equal(receipt, await reader.PublishAsync(access, publish, default));
        await Assert.ThrowsAsync<ExtractionException>(() => restored.SaveDraftAsync(access,
            edit with { ExpectedRevision = 1, RequestKey = Guid.NewGuid() }, default));
        var report = await reader.ReadAsync(access with { Actor = "family", CanEdit = false }, 1, default);
        Assert.Equal(item, Assert.Single(report.Sources.Corrections).Id);
        Assert.Equal(saved.Digest, report.Digest);
        Assert.Equal(digest, Assert.Single(report.Sources.Originals).Sha256);
        var restoredPath = Path.Combine(drill.Directory, "restored.png");
        File.Copy(backup, restoredPath);
        var original = await File.ReadAllBytesAsync(restoredPath);
        Assert.Equal(digest, Payload.HashBytes(original));
        var pdf = await ExamPdf.RenderAsync(PrintEdition.Published(report), (id, _) =>
        {
            Assert.Equal(page, id);
            return Task.FromResult((original, "image/png"));
        }, _ => Task.CompletedTask, default);
        using var parsed = UglyToad.PdfPig.PdfDocument.Open(pdf);
        Assert.Equal(1, parsed.GetPages().Sum(p => p.NumberOfImages));
        Assert.Equal("1", await drill.ScalarAsync(target,
            $"SELECT count(*) FROM student_exam WHERE id='{exam}' AND pages=ARRAY['{page}'::uuid]"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MisstampedTextPathsRestoreIsVerifiedBeforeUpgradeAndSourceStaysUnchangedAsync(bool lowercaseIndex)
    {
        await using var drill = await Drill.CreateAsync();
        await using var source = drill.Context(drill.Source);
        await source.GetService<IMigrator>().MigrateAsync(Initial);
        await drill.ExecuteAsync(drill.Source, "ALTER TABLE mistake_item RENAME COLUMN review_comment TO root_cause");
        await drill.ExecuteAsync(drill.Source, "ALTER TABLE process_log ADD COLUMN student_id character varying(36)");
        await drill.ExecuteAsync(drill.Source, "CREATE INDEX \"IX_process_log_student_id\" ON process_log (student_id)");
        await drill.ExecuteAsync(drill.Source, $"INSERT INTO \"__EFMigrationsHistory\" VALUES ('{ProcessLog}','8.0.11')");
        await source.GetService<IMigrator>().MigrateAsync(Reanalyze);
        if (lowercaseIndex)
            await drill.ExecuteAsync(drill.Source, "ALTER INDEX \"IX_process_log_student_id\" RENAME TO ix_process_log_student_id");
        await SeedAsync(drill, true);
        var before = await drill.ManifestAsync(drill.Source);
        Assert.Equal(3, before.HistoryCount);
        var file = await drill.DumpAsync();
        Assert.False(drill.IsBackupVerified);
        var restored = await drill.NewDatabaseAsync();
        await drill.RestoreAsync(file, restored);
        Assert.True(drill.IsBackupVerified);
        Assert.Equal(before, await drill.ManifestAsync(restored));
        await using var restoredContext = drill.Context(restored);
        await DatabaseInitializer.InitializeAsync(restoredContext, NullLoggerFactory.Instance);
        Assert.Equal("True", await drill.ScalarAsync(restored, "SELECT to_regclass('public.mistake_practice') IS NULL"));
        Assert.Equal(before, await drill.ManifestAsync(drill.Source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DumpRestoresIntoFreshDatabaseAndPreservesRowsBeforeAndAfterUpgradeAsync(bool targetVersion)
    {
        await using var drill = await Drill.CreateAsync();
        await using var source = drill.Context(drill.Source);
        var page = Guid.NewGuid();
        var exam = Guid.NewGuid();
        if (targetVersion)
        {
            await source.GetService<IMigrator>().MigrateAsync("20261210030000_OptionalExamDetails");
            await drill.ExecuteAsync(drill.Source, $"""
                INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
                VALUES('student-A','{page}',repeat('a',64),'image/png',32,1,1);
                INSERT INTO student_exam(student_id,id,pages,admission_hash)
                VALUES('student-A','{exam}',ARRAY['{page}'::uuid],'restored');
                """);
            await source.GetService<IMigrator>().MigrateAsync();
        }
        else await source.GetService<IMigrator>().MigrateAsync(Initial);
        await SeedAsync(drill, targetVersion);
        var before = await drill.ManifestAsync(drill.Source);
        var file = await drill.DumpAsync();
        Assert.False(drill.IsBackupVerified);
        var restored = await drill.NewDatabaseAsync();
        await drill.RestoreAsync(file, restored);
        Assert.True(drill.IsBackupVerified);
        Assert.Equal(before, await drill.ManifestAsync(restored));

        await using var restoredContext = drill.Context(restored);
        if (!targetVersion)
        {
            await DatabaseInitializer.InitializeAsync(restoredContext, NullLoggerFactory.Instance);
            var upgraded = await drill.ManifestAsync(restored);
            Assert.StartsWith(before.RowCounts, upgraded.RowCounts);
            Assert.StartsWith(before.Ids, upgraded.Ids);
            Assert.Equal("True", await drill.ScalarAsync(restored, "SELECT to_regclass('public.mistake_practice') IS NULL"));
            Assert.Equal(before, await drill.ManifestAsync(drill.Source));
        }
        else
        {
            // An online DB backup can contain an unfinished relocation. The restore must
            // preserve both the ordered exam pages and the addresses needed to resume it.
            var pending = $"""
                SELECT count(*) FROM image_location l CROSS JOIN student_exam e
                JOIN worksheet_page p ON p.student_id=e.student_id AND p.id=ANY(e.pages)
                WHERE e.id='{exam}' AND e.pages=ARRAY['{page}'::uuid] AND l.digest=p.sha256
                    AND l.source LIKE 'mistakes/worksheets/%' AND l.target LIKE '%/{exam:N}/{page:N}.png'
                    AND NOT l.ready AND l.retire AND l.next_attempt IS NOT NULL
                """;
            Assert.Equal("2", await drill.ScalarAsync(restored, pending));
            await DatabaseInitializer.InitializeAsync(restoredContext, NullLoggerFactory.Instance);
            await DatabaseInitializer.InitializeAsync(restoredContext, NullLoggerFactory.Instance);
            Assert.Equal(before, await drill.ManifestAsync(restored));
            Assert.Equal("2", await drill.ScalarAsync(restored, pending));
        }

        // A second independent restore proves that the dump remains usable after the first run.
        var again = await drill.NewDatabaseAsync();
        await drill.RestoreAsync(file, again);
        Assert.Equal(before, await drill.ManifestAsync(again));
        Assert.Equal(before, await drill.ManifestAsync(drill.Source));
    }

    [Fact]
    public async Task FailedRestoreCannotVerifyBackupAndRetryUsesAnotherEmptyDatabaseAsync()
    {
        await using var drill = await Drill.CreateAsync();
        await using var source = drill.Context(drill.Source);
        await source.GetService<IMigrator>().MigrateAsync(Initial);
        await SeedAsync(drill, false);
        var original = await drill.ManifestAsync(drill.Source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => drill.DumpAsync(denyAccess: true));
        Assert.False(drill.IsBackupVerified);
        Assert.Equal(original, await drill.ManifestAsync(drill.Source));
        var file = await drill.DumpAsync();
        Assert.False(drill.IsBackupVerified);
        var truncated = Path.Combine(drill.Directory, "truncated.dump");
        var bytes = await File.ReadAllBytesAsync(file);
        await File.WriteAllBytesAsync(truncated, bytes[..Math.Min(100, bytes.Length)]);
        var failedTarget = await drill.NewDatabaseAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => drill.RestoreAsync(truncated, failedTarget));
        Assert.False(drill.IsVerified(failedTarget));
        Assert.False(drill.IsBackupVerified);
        Assert.Equal(original, await drill.ManifestAsync(drill.Source));

        var canceledTarget = await drill.NewDatabaseAsync();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drill.RestoreAsync(file, canceledTarget, canceled.Token));
        Assert.False(drill.IsVerified(canceledTarget));
        Assert.False(drill.IsBackupVerified);
        var interruptedTarget = await drill.NewDatabaseAsync();
        using var interrupt = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            drill.RestoreAsync(file, interruptedTarget, interrupt.Token, onStarted: interrupt.Cancel));
        Assert.False(drill.IsVerified(interruptedTarget));
        Assert.False(drill.IsBackupVerified);
        await Assert.ThrowsAsync<InvalidOperationException>(() => drill.RestoreAsync(file, drill.Source));
        await Assert.ThrowsAsync<InvalidOperationException>(() => drill.RestoreAsync(file, "postgres"));
        Assert.Equal(original, await drill.ManifestAsync(drill.Source));

        var readonlyTarget = await drill.NewDatabaseAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => drill.RestoreAsync(file, readonlyTarget, readOnly: true));
        Assert.False(drill.IsVerified(readonlyTarget));
        Assert.False(drill.IsBackupVerified);
        Assert.Equal(original, await drill.ManifestAsync(drill.Source));

        var retry = await drill.NewDatabaseAsync();
        await drill.RestoreAsync(file, retry);
        Assert.True(drill.IsVerified(retry));
        Assert.True(drill.IsBackupVerified);
        Assert.Equal(original, await drill.ManifestAsync(retry));
        Assert.Equal(original, await drill.ManifestAsync(drill.Source));
    }

    [Fact]
    public async Task ConcurrentDrillsUseSeparateSourceAndRestoreDatabasesAsync()
    {
        var runs = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            await using var drill = await Drill.CreateAsync();
            await using var context = drill.Context(drill.Source);
            await context.GetService<IMigrator>().MigrateAsync(Initial);
            await SeedAsync(drill, false);
            var expected = await drill.ManifestAsync(drill.Source);
            var dump = await drill.DumpAsync();
            var target = await drill.NewDatabaseAsync();
            await drill.RestoreAsync(dump, target);
            Assert.Equal(expected, await drill.ManifestAsync(target));
            return (drill.Source, target);
        }));
        Assert.Equal(4, runs.SelectMany(run => new[] { run.Source, run.target }).Distinct().Count());
    }

    [Fact]
    public async Task PrivatePaperRecordRevisionsRestoreWithScoresMistakeLinksAndPublishedReports()
    {
        await using var drill = await Drill.CreateAsync();
        await using var source = drill.Context(drill.Source);
        await source.GetService<IMigrator>().MigrateAsync("20261227040000_ExamExports");
        const string student = "synthetic-learner-a";
        var exam = Guid.NewGuid();
        var page = Guid.NewGuid();
        var item = Guid.NewGuid();
        var report = Guid.NewGuid();
        await source.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({student},{page},{new string('a', 64)},'image/png',64,1240,1754);
            INSERT INTO student_exam(student_id,id,title,subject,exam_date,score,max_score,score_a,max_score_a,score_b,max_score_b,
                score_token,pages,admission_hash)
            VALUES({student},{exam},'Synthetic paper',2,DATE '2026-06-10',58,100,30,50,28,50,{Guid.NewGuid()},ARRAY[{page}],'synthetic');
            INSERT INTO mistake_item(id,student_id,subject,grade,source_exam_id,source_upload_id,source_regions,
                review_status,question_id,created_at,source_kind,content)
            VALUES({item},{student},2,7,{exam},'synthetic','[]'::jsonb,2,'catalog:example-question-01',now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Synthetic','referenceAnswer','A'));
            INSERT INTO exam_report(id,student_id,exam_id,latest_revision,published_revision,created_at,updated_at)
            VALUES({report},{student},{exam},1,1,now(),now());
            INSERT INTO exam_report_revision(report_id,revision,body,format_version,author,reason,created_at,digest,request_key,subject)
            VALUES({report},1,'# Synthetic report',1,'editor','synthetic',now(),{new string('b', 64)},{Guid.NewGuid()},2);
            INSERT INTO exam_publication(report_id,revision,previous_revision,fingerprint,snapshot_json,published_at,request_key,actor,caller)
            VALUES({report},1,NULL,{new string('c', 64)},'[]',now(),{Guid.NewGuid()},'editor','portal');
            """);
        var upgrade = await DatabaseInitializer.UpgradeToTargetAsync(source);
        Assert.Equal(49, upgrade.FromVersion);
        Assert.Equal(58, upgrade.ToVersion);

        var first = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0);
        var correction = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1);
        await source.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({student},{exam},1,1,{Guid.NewGuid()},{PaperRecordDocuments.Digest(first)},'agent:reader-01',
                {PaperRecordDocuments.CreatedAt(0).UtcDateTime},CAST({first} AS jsonb));
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({student},{exam},2,1,{Guid.NewGuid()},{PaperRecordDocuments.Digest(correction)},'teacher:demo-01',
                {PaperRecordDocuments.CreatedAt(1).UtcDateTime},CAST({correction} AS jsonb));
            """);

        async Task<string> RevisionsAsync(string name) => await drill.ScalarAsync(name, $"""
            SELECT COALESCE(string_agg(student_id||'|'||exam_id||'|'||revision||'|'||format_version||'|'||request_key||'|'||
                   request_digest||'|'||actor||'|'||extract(epoch FROM created_at)::bigint||'|'||md5(body::text), ';' ORDER BY revision), '')
            FROM paper_record_revision WHERE exam_id='{exam}'
            """);
        async Task<string> ArchiveAsync(string name) => await drill.ScalarAsync(name, $"""
            SELECT e.score::int||'|'||e.pages[1]||'|'||
                   (SELECT question_id||'|'||source_exam_id FROM mistake_item m WHERE m.id='{item}')||'|'||
                   (SELECT r.body||'|'||r.digest FROM exam_report_revision r WHERE r.report_id='{report}' AND r.revision=1)||'|'||
                   (SELECT p.fingerprint||'|'||p.actor FROM exam_publication p WHERE p.report_id='{report}' AND p.revision=1)
            FROM student_exam e WHERE e.student_id='{student}' AND e.id='{exam}'
            """);
        var revisions = await RevisionsAsync(drill.Source);
        var archive = await ArchiveAsync(drill.Source);
        Assert.NotEqual("", revisions);

        var dump = await drill.DumpAsync();
        var target = await drill.NewDatabaseAsync();
        await drill.RestoreAsync(dump, target);
        Assert.Equal(revisions, await RevisionsAsync(target));
        Assert.Equal(archive, await ArchiveAsync(target));
        Assert.Contains("corrected-answer-1", await drill.ScalarAsync(target, $"""
            SELECT COALESCE(string_agg(body::text, ''), '') FROM paper_record_revision WHERE revision=2
            """));
        await using var restored = drill.Context(target);
        var verified = await DatabaseInitializer.UpgradeToTargetAsync(restored);
        Assert.Equal(58, verified.ToVersion);
        Assert.False(verified.Upgraded);
    }

    private static async Task SeedAsync(Drill drill, bool targetVersion)
    {
        var item = Guid.NewGuid();
        var log = Guid.NewGuid();
        var cause = targetVersion ? "root_cause" : "review_comment";
        // Since v26 no trigger fills the unified source columns; a raw writer on such a schema states them.
        var unified = await drill.ScalarAsync(drill.Source,
            "SELECT count(*) FROM information_schema.columns WHERE table_name='mistake_item' AND column_name='source_kind'") != "0";
        var hasApproval = await drill.ScalarAsync(drill.Source,
            "SELECT count(*) FROM information_schema.columns WHERE table_name='mistake_item' AND column_name='review_status'") != "0";
        var approvalColumn = hasApproval ? ",review_status" : "";
        var approvalValue = hasApproval ? ",1" : "";
        var unifiedColumns = unified ? ",source_kind,content" : "";
        var unifiedValues = unified ? ",'legacy','{\"version\":1,\"images\":[]}'::jsonb" : "";
        await drill.ExecuteAsync(drill.Source, $"INSERT INTO mistake_item (id,student_id,subject,grade,source_upload_id,source_regions{approvalColumn},{cause},created_at{unifiedColumns}) VALUES ('{item}','student-A',1,7,'Upload/大小写','[{{\"path\":\"Pictures/中文/A.JPG\"}}]'::jsonb{approvalValue},'合成原因',now(){unifiedValues})");
        if (targetVersion)
            await drill.ExecuteAsync(drill.Source, $"INSERT INTO process_log (id,mistake_item_id,student_id,action,created_at) VALUES ('{log}','{item}','student-A',1,now())");
        else
            await drill.ExecuteAsync(drill.Source, $"INSERT INTO process_log (id,mistake_item_id,action,created_at) VALUES ('{log}','{item}',1,now())");
    }

    private sealed record Manifest(string SchemaHash, string DataHash, string RowCounts, string Ids, int HistoryCount);

    private sealed class Drill : IAsyncDisposable
    {
        private readonly string _admin;
        private readonly string _container;
        private readonly NpgsqlConnectionStringBuilder _settings;
        private readonly HashSet<string> _owned = [];
        private readonly HashSet<string> _verified = [];
        private readonly HashSet<string> _attempted = [];
        private readonly string _source;
        private Manifest? _backupManifest;
        private bool _backupVerified;

        private Drill(string admin, string container, string directory)
        {
            _admin = admin;
            _container = container;
            _settings = new NpgsqlConnectionStringBuilder(admin);
            Directory = directory;
            _source = "mistake_drill_" + Guid.NewGuid().ToString("N");
        }

        public string Source => _source;
        public string Directory { get; }
        public bool IsVerified(string name) => _verified.Contains(name);
        public bool IsBackupVerified => _backupVerified;

        public static async Task<Drill> CreateAsync()
        {
            var admin = Environment.GetEnvironmentVariable("MISTAKE_BACKUP_TEST_CONNECTION");
            var container = Environment.GetEnvironmentVariable("MISTAKE_BACKUP_TEST_PG_CONTAINER");
            if (string.IsNullOrWhiteSpace(admin) || string.IsNullOrWhiteSpace(container))
                throw Xunit.Sdk.SkipException.ForSkip("Set MISTAKE_BACKUP_TEST_CONNECTION and MISTAKE_BACKUP_TEST_PG_CONTAINER for a dedicated PostgreSQL container whose client matches the server.");
            if (!System.Text.RegularExpressions.Regex.IsMatch(container, "^[a-zA-Z0-9][a-zA-Z0-9_.-]*$"))
                throw new InvalidOperationException("Invalid test container name.");
            var drill = new Drill(admin, container, Path.Combine(Path.GetTempPath(), "mistake-drill-" + Guid.NewGuid().ToString("N")));
            System.IO.Directory.CreateDirectory(drill.Directory);
            try
            {
                // pg_dump must match the server's major version, so the drill follows the version the instance runs.
                var version = await drill.ScalarAsync(drill._settings.Database!, "SHOW server_version_num");
                var serverMajor = version.Length >= 2 ? version[..2] : version;
                var client = await drill.RunAsync(["exec", container, "pg_dump", "--version"]);
                if (client.ExitCode != 0 || !client.Output.StartsWith($"pg_dump (PostgreSQL) {serverMajor}.", StringComparison.Ordinal))
                    throw new InvalidOperationException("The drill requires a pg_dump client whose major version matches the server.");
                await drill.CreateDatabaseAsync(drill.Source);
                return drill;
            }
            catch
            {
                await drill.DisposeAsync();
                throw;
            }
        }

        public MistakeDbContext Context(string name) => new(new DbContextOptionsBuilder<MistakeDbContext>()
            .UseNpgsql(Connection(name)).Options);

        private string Connection(string name) => new NpgsqlConnectionStringBuilder(_admin) { Database = name }.ConnectionString;

        private async Task CreateDatabaseAsync(string name)
        {
            await using var connection = new NpgsqlConnection(_admin);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await command.ExecuteNonQueryAsync();
            _owned.Add(name);
        }

        public async Task<string> NewDatabaseAsync()
        {
            var name = "mistake_drill_" + Guid.NewGuid().ToString("N");
            await CreateDatabaseAsync(name);
            return name;
        }

        public async Task ExecuteAsync(string name, string sql)
        {
            await using var connection = new NpgsqlConnection(Connection(name));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<string> ScalarAsync(string name, string sql)
        {
            await using var connection = new NpgsqlConnection(Connection(name));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
        }

        public async Task<Manifest> ManifestAsync(string name)
        {
            var schema = await ScalarAsync(name, """
                SELECT COALESCE((SELECT string_agg(table_name||'.'||column_name||':'||udt_name||':'||is_nullable, '|' ORDER BY table_name,ordinal_position)
                  FROM information_schema.columns WHERE table_schema='public'),'') || '|' ||
                  COALESCE((SELECT string_agg(indexname||':'||indexdef, '|' ORDER BY indexname)
                  FROM pg_indexes WHERE schemaname='public'),'') || '|' ||
                  COALESCE((SELECT string_agg(conname||':'||pg_get_constraintdef(oid), '|' ORDER BY conname)
                  FROM pg_constraint WHERE connamespace='public'::regnamespace),'')
                """);
            var data = new StringBuilder();
            var counts = new StringBuilder();
            var ids = new StringBuilder();
            foreach (var table in BusinessTables)
            {
                var count = await ScalarAsync(name, $"SELECT count(*) FROM {table}");
                var rows = await ScalarAsync(name, $"SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY id)::text,'[]') FROM {table} t");
                var keys = await ScalarAsync(name, $"SELECT COALESCE(string_agg(id::text,',' ORDER BY id),'') FROM {table}");
                counts.Append(table).Append('=').Append(count).Append(';');
                ids.Append(table).Append('=').Append(keys).Append(';');
                data.Append(table).Append('=').Append(rows).Append(';');
            }
            var history = await ScalarAsync(name, "SELECT COALESCE(string_agg(\"MigrationId\"||':'||\"ProductVersion\",',' ORDER BY \"MigrationId\"),'') FROM \"__EFMigrationsHistory\"");
            data.Append(history);
            return new Manifest(Hash(schema), Hash(data.ToString()), counts.ToString(), ids.ToString(), history.Length == 0 ? 0 : history.Split(',').Length);
        }

        public async Task<string> DumpAsync(bool denyAccess = false)
        {
            _backupManifest = null;
            _backupVerified = false;
            var file = Path.Combine(Directory, "source.dump");
            var before = await ManifestAsync(Source);
            var result = await RunAsync(["exec", "-e", "PGPASSWORD", _container, "pg_dump", "-h", "127.0.0.1", "-U", denyAccess ? "missing_drill_role" : _settings.Username ?? "", "-d", Source, "-Fc", "--no-owner", "--no-acl"], file);
            if (result.ExitCode != 0 || new FileInfo(file).Length == 0)
                throw new InvalidOperationException($"PostgreSQL backup failed (exit {result.ExitCode}); no backup is verified.");
            var after = await ManifestAsync(Source);
            if (before != after)
                throw new InvalidOperationException("Source changed during the backup drill; no backup is verified.");
            _backupManifest = before;
            return file;
        }

        public async Task RestoreAsync(string file, string target, CancellationToken cancellationToken = default,
            bool readOnly = false, Action? onStarted = null)
        {
            if (!_owned.Contains(target) || target == Source || _attempted.Contains(target))
                throw new InvalidOperationException("Restore target must be a fresh database owned by this drill.");
            cancellationToken.ThrowIfCancellationRequested();
            _attempted.Add(target);
            var arguments = new List<string> { "exec", "-i", "-e", "PGPASSWORD" };
            if (readOnly) arguments.AddRange(["-e", "PGOPTIONS=-c default_transaction_read_only=on"]);
            arguments.AddRange([_container, "pg_restore", "-h", "127.0.0.1", "-U", _settings.Username ?? "",
                "-d", target, "--exit-on-error", "--single-transaction", "--no-owner", "--no-acl"]);
            var result = await RunAsync(arguments, inputFile: file, cancellationToken: cancellationToken, onStarted: onStarted);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"PostgreSQL restore failed (exit {result.ExitCode}); target remains unverified and must be discarded.");
            var targetManifest = await ManifestAsync(target);
            if (_backupManifest is null || _backupManifest != targetManifest)
                throw new InvalidOperationException("Restored catalog or data differs from the source manifest; target remains unverified.");
            _verified.Add(target);
            _backupVerified = true;
        }

        private async Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> args, string? outputFile = null,
            string? inputFile = null, CancellationToken cancellationToken = default, Action? onStarted = null)
        {
            var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true,
                RedirectStandardInput = inputFile is not null, UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.Environment["PGPASSWORD"] = _settings.Password ?? "";
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start PostgreSQL client container.");
            FileStream? outputStream = null;
            try
            {
                onStarted?.Invoke();
                var errors = process.StandardError.ReadToEndAsync(cancellationToken);
                Task output;
                if (outputFile is not null)
                {
                    outputStream = File.Create(outputFile);
                    output = process.StandardOutput.BaseStream.CopyToAsync(outputStream, cancellationToken);
                }
                else output = process.StandardOutput.ReadToEndAsync(cancellationToken);
                Task input = Task.CompletedTask;
                if (inputFile is not null)
                    input = Task.Run(async () =>
                    {
                        await using var file = File.OpenRead(inputFile);
                        await file.CopyToAsync(process.StandardInput.BaseStream, cancellationToken);
                        process.StandardInput.Close();
                    }, cancellationToken);
                await Task.WhenAll(output, input, process.WaitForExitAsync(cancellationToken));
                await errors;
                return (process.ExitCode, output is Task<string> text ? text.Result : "");
            }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw;
            }
            finally
            {
                if (outputStream is not null) await outputStream.DisposeAsync();
            }
        }

        private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        public async ValueTask DisposeAsync()
        {
            foreach (var name in _owned)
            {
                await using var connection = new NpgsqlConnection(_admin);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand($"DROP DATABASE \"{name}\" WITH (FORCE)", connection);
                await command.ExecuteNonQueryAsync();
            }
            if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
        }
    }
}
