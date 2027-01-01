using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Learning;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Emenda.Service.Tests;

/// <summary>
/// Persistence boundary over paper_record_revision (E04): revision-pinned reads, compare-and-save
/// writes, scoped receipts, exam_operation staging and the 60-page read measurement.
/// </summary>
public sealed class ExamRecordRevisionPostgresTests(ITestOutputHelper output)
{
    private const string Student = "synthetic-learner-a";
    private const string OtherStudent = "synthetic-learner-b";
    private const string Writer = "agent:reader-01";
    private const string Teacher = "teacher:demo-01";
    private const string Caller = "portal";
    private const string SaveOperation = "emenda_save_exam_record";
    private const string ReadOperation = "emenda_get_exam_record";
    private static readonly Guid GrantId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid OtherGrantId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    // Agreed review limits before rollout for the 60-page read/write measurement (docs/database/paper-record-revision.md).
    internal const int ReadReviewMilliseconds = 1000;
    internal const int SliceReviewMilliseconds = 500;
    internal const int RangeReviewMilliseconds = 5000;
    internal const int PageSliceReviewBytes = 64 * 1024;
    internal const int QuestionSliceReviewBytes = 192 * 1024;
    internal const int SnapshotReviewBytes = 2 * 1024 * 1024;
    private const int ReadIterations = 5;

    private static readonly JsonSerializerOptions PayloadJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static ExamRecordAccess Access(Guid exam, string actor = Writer, Guid? grant = null,
        string student = Student, int subject = 2, string operation = SaveOperation, string caller = Caller) =>
        new(caller, student, exam, subject, actor, grant ?? GrantId, operation);

    private static ExamRecordAccess ReadAccess(Guid exam, string actor = Writer, Guid? grant = null,
        string student = Student, int subject = 2, string caller = Caller) =>
        Access(exam, actor, grant, student, subject, ReadOperation, caller);

    private static ExamRecordWrite Write(Guid key, int expected, string body, string? requestDigest = null,
        int formatVersion = 1) =>
        new(expected, key, formatVersion, body, requestDigest ?? DirectDigest(key, expected, body));

    private static string DirectDigest(Guid key, int expected, string body) =>
        PaperRecordDocuments.Digest($"synthetic-direct-request|{key:D}|{expected}|{body}");

    private static string Hex(char value) => new(value, 64);

    private static ExamRecordException Invalid(Action action) => Assert.Throws<ExamRecordException>(action);

    private static async Task<ExamRecordException> RejectAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<ExamRecordException>(action);
        Assert.Equal(code, error.Code);
        Assert.Equal(status, error.Status);
        return error;
    }

    private static async Task<Guid> SeedExamAsync(MistakeDbContext db, string student, int subject = 2,
        int score = 64)
    {
        var exam = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,subject,score,admission_hash)
            VALUES({student},{exam},ARRAY[]::uuid[],{subject},{score},'synthetic')
            """);
        return exam;
    }

    private static ExamRecordPart[] Parts(Guid key, byte[] bytes) =>
        bytes.Chunk(ExamRecordLimits.PartSize).Select((chunk, index) => new ExamRecordPart(key, index,
            Convert.ToBase64String(chunk), ExamRecordValidation.Hash(chunk))).ToArray();

    private static Task<int> RevisionCountAsync(MistakeDbContext db, string student, Guid exam) =>
        ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam}
            """);

    private static Task<int> OperationCountAsync(MistakeDbContext db, Guid exam) =>
        ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM exam_operation WHERE exam_id={exam}
            """);

    private static Task<int> PartCountAsync(MistakeDbContext db, Guid exam) =>
        ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM exam_operation_part p
            JOIN exam_operation o ON o.caller=p.caller AND o.request_id=p.request_id
            WHERE o.exam_id={exam}
            """);

    private static async Task<string> StoredBodyAsync(MistakeDbContext db, string student, Guid exam, int revision) =>
        await db.Database.SqlQuery<string>($"""
            SELECT body::text AS "Value" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam} AND revision={revision}
            """).SingleAsync();

    private static async Task<string> StoredReceiptTextAsync(MistakeDbContext db, string student, Guid exam,
        Guid key, string caller, string operation = SaveOperation, string actor = Writer, Guid? grant = null,
        int subject = 2)
    {
        var access = Access(exam, actor, grant, student, subject, operation, caller);
        var operationId = ExamRecordValidation.OperationId(access, key);
        return await db.Database.SqlQuery<string>($"""
            SELECT COALESCE(receipt, '') AS "Value" FROM exam_operation
            WHERE caller={caller} AND request_id={operationId}
            """).SingleAsync();
    }

    private static Task<int> ScalarIntAsync(MistakeDbContext db, FormattableString sql) =>
        db.Database.SqlQuery<int>(sql).SingleAsync();

    private static async Task<string> OneAsync(MistakeDbContext db, FormattableString sql) =>
        await db.Database.SqlQuery<string>(sql).SingleAsync();

    private sealed record RelationSizes(long Table, long Index, long Total);

    private static Task<RelationSizes> SizesAsync(MistakeDbContext db) =>
        db.Database.SqlQuery<RelationSizes>($"""
            SELECT pg_table_size('public.paper_record_revision') AS "Table",
                   pg_indexes_size('public.paper_record_revision') AS "Index",
                   pg_total_relation_size('public.paper_record_revision') AS "Total"
            """).SingleAsync();

    private sealed record TimedRead(int Revision, int Bytes, double Elapsed, double Average, double Maximum);

    private static int PayloadBytes(IReadOnlyList<JsonElement> items) =>
        JsonSerializer.SerializeToUtf8Bytes(items, PayloadJson).Length;

    private static void AssertJson(string expected, string actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)),
            "Stored snapshot JSON differs from the expected snapshot.");

    [Fact]
    public async Task ReadsStayRevisionPinnedAndDistinguishMissingFromInaccessible()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var read = ReadAccess(exam);
        var write = Access(exam);

        // An authorized exam with no revision is a missing record; an unauthorized scope is unavailable.
        Assert.Null(await store.ReadAsync(read, null));
        Assert.Null(await store.ReadSliceAsync(read, ExamRecordView.Pages, null, null));
        await RejectAsync("revision_not_found", 404, () => store.ReadAsync(read, 1));
        await RejectAsync("record_unavailable", 403, () => store.ReadAsync(ReadAccess(exam, student: OtherStudent), null));
        await RejectAsync("record_unavailable", 403, () => store.ReadAsync(ReadAccess(exam, student: OtherStudent), 1));
        await RejectAsync("record_unavailable", 403, () => store.ReadAsync(ReadAccess(exam, subject: 3), null));
        await RejectAsync("record_unavailable", 403, () => store.ReadAsync(ReadAccess(Guid.NewGuid()), null));
        await RejectAsync("invalid_request", 400, () => store.ReadAsync(read, 0));

        var dimensions = PaperRecordDocuments.TypicalLarge;
        var first = PaperRecordDocuments.Build(dimensions, 0);
        var correction = PaperRecordDocuments.Build(dimensions, 1);
        var firstReceipt = await store.SaveAsync(write, Write(Guid.NewGuid(), 0, first));
        Assert.Equal(1, firstReceipt.Revision);
        Assert.True(firstReceipt.Changed);

        var latest = await store.ReadAsync(read, null);
        Assert.NotNull(latest);
        Assert.Equal(1, latest!.Revision);
        Assert.Equal(1, latest.FormatVersion);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(first), JsonNode.Parse(latest.Body)));
        var specific = await store.ReadAsync(read, 1);
        Assert.NotNull(specific);
        Assert.Equal(latest, specific);
        await RejectAsync("revision_not_found", 404, () => store.ReadAsync(read, 2));

        // A first question slice pins revision 1; a newer revision committed meanwhile stays out of that read.
        var page = await store.ReadSliceAsync(read, ExamRecordView.Pages, null, null);
        Assert.NotNull(page);
        Assert.Equal(1, page!.Revision);
        Assert.Equal(dimensions.Pages, page.Items.Count);
        Assert.Null(page.NextCursor);
        var firstQuestions = await store.ReadSliceAsync(read, ExamRecordView.Questions, null, null);
        Assert.NotNull(firstQuestions);
        Assert.Equal(1, firstQuestions!.Revision);
        Assert.Equal(ExamRecordLimits.QuestionSliceSize, firstQuestions.Items.Count);
        Assert.NotNull(firstQuestions.NextCursor);
        Assert.DoesNotContain(firstQuestions.Items, item => item.GetRawText().Contains("corrected-answer", StringComparison.Ordinal));

        var secondReceipt = await store.SaveAsync(write, Write(Guid.NewGuid(), 1, correction));
        Assert.Equal(2, secondReceipt.Revision);
        Assert.True(secondReceipt.Changed);
        var secondQuestions = await store.ReadSliceAsync(read, ExamRecordView.Questions, firstQuestions.Revision,
            firstQuestions.NextCursor);
        Assert.NotNull(secondQuestions);
        Assert.Equal(1, secondQuestions!.Revision);
        Assert.Equal(dimensions.Questions - ExamRecordLimits.QuestionSliceSize, secondQuestions.Items.Count);
        Assert.Null(secondQuestions.NextCursor);
        Assert.DoesNotContain(secondQuestions.Items, item => item.GetRawText().Contains("corrected-answer", StringComparison.Ordinal));
        var pinned = await store.ReadAsync(read, firstQuestions.Revision);
        Assert.NotNull(pinned);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(first), JsonNode.Parse(pinned!.Body)));
        var current = await store.ReadAsync(read, null);
        Assert.NotNull(current);
        Assert.Equal(2, current!.Revision);
        Assert.Contains("corrected-answer-1", current.Body);

        // Cursors are bound to scope, view and the pinned revision.
        await RejectAsync("invalid_cursor", 400, () => store.ReadSliceAsync(read, ExamRecordView.Questions, 2,
            firstQuestions.NextCursor));
        await RejectAsync("invalid_cursor", 400, () => store.ReadSliceAsync(
            ReadAccess(exam, actor: Teacher, grant: OtherGrantId), ExamRecordView.Questions, 1,
            firstQuestions.NextCursor));
        await RejectAsync("invalid_request", 400, () => store.ReadSliceAsync(read, ExamRecordView.Questions, null,
            firstQuestions.NextCursor));
        await RejectAsync("invalid_cursor", 400, () => store.ReadSliceAsync(read, ExamRecordView.Questions, 1,
            "not-a-cursor"));
        var forged = firstQuestions.NextCursor![..^1] + (firstQuestions.NextCursor[^1] == 'A' ? 'B' : 'A');
        await RejectAsync("invalid_cursor", 400, () => store.ReadSliceAsync(read, ExamRecordView.Questions, 1, forged));

        // Reading never started a write, a staging session, a receipt or an operational log.
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(2, await OperationCountAsync(db, exam));
        Assert.Equal(0, await PartCountAsync(db, exam));
        Assert.Equal(0, await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM process_log"""));
    }

    [Fact]
    public async Task SimultaneousFirstWritesAndStaleRevisionsYieldOneWinnerAndConflict()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var first = database.CreateContext();
        await using var second = database.CreateContext();
        var exam = await SeedExamAsync(first, Student);
        var access = Access(exam);
        var bodies = new[] { PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0),
            PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1) };
        var keys = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var outcomes = await Task.WhenAll(
            Run(new ExamRecordStore(first), keys[0], bodies[0]),
            Run(new ExamRecordStore(second), keys[1], bodies[1]));
        async Task<(ExamRecordReceipt? Receipt, ExamRecordException? Error)> Run(ExamRecordStore store, Guid key,
            string body)
        {
            try { return (await store.SaveAsync(access, Write(key, 0, body)), null); }
            catch (ExamRecordException error) { return (null, error); }
        }

        var winner = Assert.Single(outcomes, outcome => outcome.Receipt is not null);
        var loser = Assert.Single(outcomes, outcome => outcome.Error is not null);
        Assert.Equal(1, winner.Receipt!.Revision);
        Assert.True(winner.Receipt.Changed);
        Assert.Equal("revision_conflict", loser.Error!.Code);
        Assert.Equal(409, loser.Error.Status);
        Assert.Equal(1, loser.Error.CurrentRevision);
        Assert.Equal("revision_conflict", loser.Error.Message);
        Assert.Equal(1, await RevisionCountAsync(first, Student, exam));

        // Exactly the winner's snapshot exists; the loser left neither snapshot nor receipt.
        var winnerIndex = Array.IndexOf(keys, winner.Receipt.RequestKey);
        var stored = await StoredBodyAsync(first, Student, exam, 1);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(bodies[winnerIndex]), JsonNode.Parse(stored)));
        var loserIndex = 1 - winnerIndex;
        Assert.Equal(ExamRecordReceiptState.NotFound,
            (await new ExamRecordStore(first).ReceiptAsync(access, keys[loserIndex], null)).State);
        Assert.Equal(1, await OperationCountAsync(first, exam));

        // A stale expected revision is actionable even when equivalent content exists.
        var staleKey = Guid.NewGuid();
        var conflict = await RejectAsync("revision_conflict", 409, () =>
            new ExamRecordStore(first).SaveAsync(access, Write(staleKey, 0, bodies[loserIndex])));
        Assert.Equal(1, conflict.CurrentRevision);
        Assert.Equal(1, await RevisionCountAsync(first, Student, exam));
        Assert.Equal(ExamRecordReceiptState.NotFound,
            (await new ExamRecordStore(first).ReceiptAsync(access, staleKey, null)).State);

        // Concurrent identical retries of the winning key return the original receipt and add nothing.
        var retries = await Task.WhenAll(
            new ExamRecordStore(first).SaveAsync(access, Write(keys[winnerIndex], 0, bodies[winnerIndex])),
            new ExamRecordStore(second).SaveAsync(access, Write(keys[winnerIndex], 0, bodies[winnerIndex])));
        Assert.All(retries, retry => Assert.Equal(winner.Receipt, retry));
        Assert.Equal(1, await RevisionCountAsync(first, Student, exam));
    }

    [Fact]
    public async Task DirectWritesAreIdempotentAndEquivalentContentAddsNoRevision()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var access = Access(exam);
        var body = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0);
        var correction = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1);

        var key = Guid.NewGuid();
        var first = await store.SaveAsync(access, Write(key, 0, body));
        Assert.Equal(key, first.RequestKey);
        Assert.Equal(SaveOperation, first.Operation);
        Assert.Equal(1, first.Revision);
        Assert.Equal(1, first.FormatVersion);
        Assert.Equal(PaperRecordDocuments.Digest(await StoredBodyAsync(db, Student, exam, 1)), first.Digest);
        Assert.Equal(DirectDigest(key, 0, body), first.RequestDigest);
        Assert.NotEqual(first.Digest, first.RequestDigest);
        Assert.True(first.Changed);
        Assert.Equal(TimeSpan.Zero, first.CompletedAt.Offset);
        Assert.True((DateTimeOffset.UtcNow - first.CompletedAt).Duration() < TimeSpan.FromMinutes(2));
        Assert.Matches("^[a-f0-9]{64}$", first.Digest);
        Assert.Equal(Writer, await OneAsync(db, $"""
            SELECT actor AS "Value" FROM paper_record_revision WHERE student_id={Student} AND exam_id={exam} AND revision=1
            """));
        Assert.Equal(first.RequestDigest, await OneAsync(db, $"""
            SELECT request_digest AS "Value" FROM paper_record_revision WHERE student_id={Student} AND exam_id={exam} AND revision=1
            """));

        // Same scoped key and digest returns the original result even though the expected revision is now stale.
        Assert.Equal(first, await store.SaveAsync(access, Write(key, 0, body)));

        // Changed content under a reused key fails without changing anything.
        var changed = body.Replace("Synthetic question 1.", "Synthetic question 1!", StringComparison.Ordinal);
        Assert.NotEqual(body, changed);
        var conflict = await RejectAsync("request_conflict", 409, () =>
            store.SaveAsync(access, Write(key, 0, changed)));
        Assert.Equal("request_conflict", conflict.Message);
        Assert.DoesNotContain("Synthetic", conflict.Message, StringComparison.Ordinal);
        await RejectAsync("request_conflict", 409, () =>
            store.SaveAsync(access, Write(key, 0, body, DirectDigest(key, 0, changed))));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        AssertJson(body, await StoredBodyAsync(db, Student, exam, 1));
        Assert.Equal(first, (await store.ReceiptAsync(access, key, first.RequestDigest)).Receipt);

        // Another actor, grant or operation cannot replay the receipt or reuse the key on the same scope.
        await RejectAsync("request_conflict", 409, () =>
            store.SaveAsync(access with { Actor = Teacher }, Write(key, 0, body)));
        await RejectAsync("request_conflict", 409, () =>
            store.SaveAsync(access with { Grant = OtherGrantId }, Write(key, 0, body)));
        await RejectAsync("request_conflict", 409, () =>
            store.SaveAsync(access with { Operation = "emenda_validate_exam_record" }, Write(key, 0, body)));
        Assert.Equal(ExamRecordReceiptState.NotFound,
            (await store.ReceiptAsync(access with { Actor = Teacher }, key, first.RequestDigest)).State);
        Assert.Equal(ExamRecordReceiptState.NotFound,
            (await store.ReceiptAsync(access with { Grant = OtherGrantId }, key, first.RequestDigest)).State);
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));

        // A body containing U+0000 is rejected as invalid input before it can reach jsonb.
        await RejectAsync("invalid_record", 400, () => store.SaveAsync(access,
            Write(Guid.NewGuid(), 1, "{\"formatVersion\":1,\"note\":\"\\u0000\"}")));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));

        // Request keys are scoped to learner and exam: the same key on another paper is a fresh write.
        var otherExam = await SeedExamAsync(db, Student);
        var otherPaper = await store.SaveAsync(Access(otherExam), Write(key, 0, body));
        Assert.Equal(1, otherPaper.Revision);
        Assert.True(otherPaper.Changed);

        // Equivalent normalized content (different JSON text, same jsonb value) under a fresh key adds no revision.
        var equivalent = JsonNode.Parse(body)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        Assert.NotEqual(body, equivalent);
        var noopKey = Guid.NewGuid();
        var noopDigest = PaperRecordDocuments.Digest($"synthetic-noop|{noopKey:D}");
        var noop = await store.SaveAsync(access, Write(noopKey, 1, equivalent, noopDigest));
        Assert.False(noop.Changed);
        Assert.Equal(1, noop.Revision);
        Assert.Equal(1, noop.FormatVersion);
        Assert.Equal(first.Digest, noop.Digest);
        Assert.Equal(noopDigest, noop.RequestDigest);
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(noop, await store.SaveAsync(access, Write(noopKey, 1, equivalent, noopDigest)));
        await RejectAsync("request_conflict", 409, () =>
            store.SaveAsync(access, Write(noopKey, 1, correction, noopDigest)));

        // A real correction adds exactly one revision and leaves the earlier snapshot untouched.
        var correctionKey = Guid.NewGuid();
        var second = await store.SaveAsync(access, Write(correctionKey, 1, correction));
        Assert.True(second.Changed);
        Assert.Equal(2, second.Revision);
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));
        AssertJson(body, await StoredBodyAsync(db, Student, exam, 1));
        var correctionEquivalent = JsonNode.Parse(correction)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var repeatCorrection = await store.SaveAsync(access, Write(Guid.NewGuid(), 2, correctionEquivalent,
            PaperRecordDocuments.Digest("synthetic-correction-noop")));
        Assert.False(repeatCorrection.Changed);
        Assert.Equal(2, repeatCorrection.Revision);
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));

        // A new revision is not a new learner attempt and receipts omit learner text, identity and tokens.
        var attempt = JsonNode.Parse(await StoredBodyAsync(db, Student, exam, 2))!["source"]!["recordContext"]!["attemptCount"]!["value"]!.GetValue<int>();
        Assert.Equal(1, attempt);
        Assert.Equal(0, await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM process_log"""));
        var storedReceipts = await OneAsync(db, $"""
            SELECT COALESCE(string_agg(receipt, '|'), '') AS "Value" FROM exam_operation
            WHERE exam_id={exam} AND receipt IS NOT NULL
            """);
        var serialized = JsonSerializer.Serialize(new[] { first, noop, second, repeatCorrection },
            ExamRecordValidation.ReceiptJson);
        foreach (var forbidden in new[]
                 {
                     "Synthetic", "answer-", "corrected-answer", Student, Writer, Teacher, GrantId.ToString(),
                     "postgres"
                 })
        {
            Assert.DoesNotContain(forbidden, storedReceipts, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(forbidden, serialized, StringComparison.OrdinalIgnoreCase);
        }

        // Committed receipts survive cleanup after their expiry window; they are not pending sessions.
        await db.Database.ExecuteSqlRawAsync("UPDATE exam_operation SET expires_at=now()-interval '1 minute'");
        Assert.Equal(0, await ExamTransport.CleanupAsync(db, CancellationToken.None));
        Assert.Equal(first, await store.SaveAsync(access, Write(key, 0, body)));
        Assert.Equal(noop, (await store.ReceiptAsync(access, noopKey, noopDigest)).Receipt);
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));

        // A transaction that fails while recording its receipt leaves neither snapshot nor receipt, and recovers on retry.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_receipt_insert() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.receipt IS NOT NULL THEN RAISE EXCEPTION 'injected receipt failure'; END IF;
                RETURN NEW;
            END $$;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_receipt_insert BEFORE INSERT ON exam_operation
            FOR EACH ROW EXECUTE FUNCTION reject_receipt_insert()
            """);
        var failedKey = Guid.NewGuid();
        var failedBody = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 2);
        var failed = await Assert.ThrowsAnyAsync<Exception>(() =>
            store.SaveAsync(access, Write(failedKey, 2, failedBody)));
        Assert.Contains("injected receipt failure", failed.ToString());
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(ExamRecordReceiptState.NotFound, (await store.ReceiptAsync(access, failedKey, null)).State);
        await db.Database.ExecuteSqlRawAsync("""
            DROP TRIGGER reject_receipt_insert ON exam_operation;
            DROP FUNCTION reject_receipt_insert();
            """);
        var recovered = await store.SaveAsync(access, Write(failedKey, 2, failedBody));
        Assert.True(recovered.Changed);
        Assert.Equal(3, recovered.Revision);
        Assert.Equal(3, await RevisionCountAsync(db, Student, exam));
    }

    [Fact]
    public async Task CrossCallerStagedKeysCannotCollideWithACommittedRequestKey()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var firstCaller = Access(exam);
        var otherCaller = firstCaller with { Caller = "other" };
        var body = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0);
        var different = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1);
        Assert.NotEqual(body, different);
        var key = Guid.NewGuid();
        var first = await store.SaveAsync(firstCaller, Write(key, 0, body));
        Assert.Equal(1, first.Revision);

        // A different caller cannot stage the committed request key, even with different content.
        var differentBytes = Encoding.UTF8.GetBytes(different);
        var differentDigest = PaperRecordDocuments.Digest(different);
        await RejectAsync("request_conflict", 409, () => store.BeginAsync(otherCaller,
            new ExamRecordStagingBegin(1, key, 1, differentBytes.Length, differentDigest)));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(1, await OperationCountAsync(db, exam));
        Assert.Equal(0, await PartCountAsync(db, exam));
        await RejectAsync("request_conflict", 409, () =>
            store.SaveAsync(otherCaller, Write(key, 1, different, differentDigest)));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));

        // Two callers may both stage the same fresh key; the second commit conflicts instead of
        // hitting the request key unique index after the first commit wins.
        var sharedExam = await SeedExamAsync(db, Student);
        var firstAccess = Access(sharedExam);
        var secondAccess = firstAccess with { Caller = "other" };
        var sharedKey = Guid.NewGuid();
        var firstBytes = Encoding.UTF8.GetBytes(body);
        var secondBytes = Encoding.UTF8.GetBytes(different);
        var firstDigest = PaperRecordDocuments.Digest(body);
        var secondDigest = PaperRecordDocuments.Digest(different);
        Assert.Equal("pending", (await store.BeginAsync(firstAccess,
            new ExamRecordStagingBegin(0, sharedKey, 1, firstBytes.Length, firstDigest))).State);
        Assert.Equal("pending", (await store.BeginAsync(secondAccess,
            new ExamRecordStagingBegin(0, sharedKey, 1, secondBytes.Length, secondDigest))).State);
        foreach (var part in Parts(sharedKey, firstBytes))
            Assert.True((await store.PutPartAsync(firstAccess, part)).Received);
        foreach (var part in Parts(sharedKey, secondBytes))
            Assert.True((await store.PutPartAsync(secondAccess, part)).Received);
        var committed = await store.CommitAsync(firstAccess, sharedKey, firstDigest);
        Assert.True(committed.Changed);
        Assert.Equal(1, committed.Revision);
        await RejectAsync("request_conflict", 409, () => store.CommitAsync(secondAccess, sharedKey, secondDigest));
        Assert.Equal(1, await RevisionCountAsync(db, Student, sharedExam));
        AssertJson(body, await StoredBodyAsync(db, Student, sharedExam, 1));
    }

    [Fact]
    public async Task ReceiptOnlyChangedFalseKeysAreCoveredByTheCrossCallerGuard()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var firstCaller = Access(exam);
        var otherCaller = firstCaller with { Caller = "other" };
        var body = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0);
        var different = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1);
        Assert.NotEqual(body, different);
        var capture = await store.SaveAsync(firstCaller, Write(Guid.NewGuid(), 0, body));
        Assert.True(capture.Changed);
        Assert.Equal(1, capture.Revision);

        // A changed:false write commits only a receipt, with no revision row carrying its request key.
        var noopKey = Guid.NewGuid();
        var noop = await store.SaveAsync(firstCaller, Write(noopKey, 1, body));
        Assert.False(noop.Changed);
        Assert.Equal(1, noop.Revision);
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(0, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision
            WHERE student_id={Student} AND exam_id={exam} AND request_key={noopKey}
            """));
        Assert.Equal(2, await OperationCountAsync(db, exam));

        // Another caller cannot reuse that committed key directly or by staging a session.
        var differentBytes = Encoding.UTF8.GetBytes(different);
        var differentDigest = PaperRecordDocuments.Digest(different);
        await RejectAsync("request_conflict", 409, () =>
            store.SaveAsync(otherCaller, Write(noopKey, 1, different, differentDigest)));
        await RejectAsync("request_conflict", 409, () => store.BeginAsync(otherCaller,
            new ExamRecordStagingBegin(1, noopKey, 1, differentBytes.Length, differentDigest)));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(2, await OperationCountAsync(db, exam));
        Assert.Equal(0, await PartCountAsync(db, exam));
        AssertJson(body, await StoredBodyAsync(db, Student, exam, 1));

        // A staged session opened before the changed:false commit cannot later commit that key either.
        var stagedKey = Guid.NewGuid();
        Assert.Equal("pending", (await store.BeginAsync(otherCaller,
            new ExamRecordStagingBegin(1, stagedKey, 1, differentBytes.Length, differentDigest))).State);
        foreach (var part in Parts(stagedKey, differentBytes))
            Assert.True((await store.PutPartAsync(otherCaller, part)).Received);
        var stagedNoop = await store.SaveAsync(firstCaller, Write(stagedKey, 1, body));
        Assert.False(stagedNoop.Changed);
        Assert.Equal(1, stagedNoop.Revision);
        Assert.Equal(4, await OperationCountAsync(db, exam));
        await RejectAsync("request_conflict", 409, () =>
            store.CommitAsync(otherCaller, stagedKey, differentDigest));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(4, await OperationCountAsync(db, exam));
        Assert.Equal(0, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision
            WHERE student_id={Student} AND exam_id={exam} AND request_key={stagedKey}
            """));
        AssertJson(body, await StoredBodyAsync(db, Student, exam, 1));
        Assert.Equal(ExamRecordReceiptState.Pending,
            (await store.ReceiptAsync(otherCaller, stagedKey, differentDigest)).State);
    }

    [Fact]
    public async Task StagedWritesNeverCommitPartialChunksAndCleanupSeparatesReceipts()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var access = Access(exam);
        var body = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalLarge, 0);
        var bytes = Encoding.UTF8.GetBytes(body);
        var digest = PaperRecordDocuments.Digest(body);
        Assert.Equal(digest, ExamRecordValidation.Hash(bytes));
        var key = Guid.NewGuid();
        var parts = Parts(key, bytes);
        Assert.True(parts.Length > 2);

        var begin = new ExamRecordStagingBegin(0, key, 1, bytes.Length, digest);
        var session = await store.BeginAsync(access, begin);
        Assert.Equal("pending", session.State);
        Assert.Equal(key, session.RequestKey);
        Assert.Equal(0, session.Receipt is null ? 0 : 1);
        Assert.Equal(ExamRecordLimits.MaxBodyBytes, session.MaxBodyBytes);
        Assert.Equal(ExamRecordLimits.PartSize, session.MaxPartBytes);
        var remaining = session.ExpiresAt - DateTimeOffset.UtcNow;
        Assert.InRange(remaining, TimeSpan.FromMinutes(28), TimeSpan.FromMinutes(31));
        Assert.Equal(session, await store.BeginAsync(access, begin));
        Assert.Equal(1, await OperationCountAsync(db, exam));
        await RejectAsync("request_conflict", 409, () => store.BeginAsync(access, begin with { Length = bytes.Length - 1 }));
        await RejectAsync("request_conflict", 409, () => store.BeginAsync(access, begin with { ExpectedRevision = 1 }));
        await RejectAsync("request_conflict", 409, () => store.BeginAsync(access, begin with { RequestDigest = Hex('0') }));
        await RejectAsync("revision_conflict", 409, () => store.BeginAsync(access,
            new ExamRecordStagingBegin(1, Guid.NewGuid(), 1, bytes.Length, digest)));

        // An interrupted upload stages chunks in any order and never becomes a record.
        Assert.Equal(new ExamRecordPartReceived(key, 0, true), await store.PutPartAsync(access, parts[0]));
        Assert.Equal(new ExamRecordPartReceived(key, 2, true), await store.PutPartAsync(access, parts[2]));
        Assert.Equal(new ExamRecordPartReceived(key, 0, true), await store.PutPartAsync(access, parts[0]));
        var badData = Convert.ToBase64String(new byte[ExamRecordLimits.PartSize]);
        var badDigest = ExamRecordValidation.Hash(new byte[ExamRecordLimits.PartSize]);
        await RejectAsync("part_conflict", 409, () => store.PutPartAsync(access, parts[0] with
            { Data = badData, PartDigest = badDigest }));
        await RejectAsync("invalid_part", 400, () => store.PutPartAsync(access, parts[0] with { PartDigest = Hex('0') }));
        await RejectAsync("invalid_part", 400, () => store.PutPartAsync(access, parts[0] with { Part = 999 }));
        await RejectAsync("invalid_part", 400, () => store.PutPartAsync(access, parts[0] with { Data = null! }));
        Assert.Equal(0, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(2, await PartCountAsync(db, exam));
        Assert.Equal(ExamRecordReceiptState.Pending, (await store.ReceiptAsync(access, key, digest)).State);
        await RejectAsync("parts_missing", 409, () => store.CommitAsync(access, key, digest));
        Assert.Equal(0, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(ExamRecordReceiptState.Pending, (await store.ReceiptAsync(access, key, digest)).State);

        foreach (var part in parts.Where(part => part.Part is not (0 or 2)))
            Assert.True((await store.PutPartAsync(access, part)).Received);

        // An aborted commit rolls back both the revision and the receipt; the session remains pending until it succeeds.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_receipt_update() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.receipt IS NOT NULL AND OLD.receipt IS NULL THEN
                    RAISE EXCEPTION 'injected receipt failure';
                END IF;
                RETURN NEW;
            END $$;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_receipt_update BEFORE UPDATE ON exam_operation
            FOR EACH ROW EXECUTE FUNCTION reject_receipt_update()
            """);
        var aborted = await Assert.ThrowsAnyAsync<Exception>(() => store.CommitAsync(access, key, digest));
        Assert.Contains("injected receipt failure", aborted.ToString());
        Assert.Equal(0, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(ExamRecordReceiptState.Pending, (await store.ReceiptAsync(access, key, digest)).State);
        Assert.Equal(parts.Length, await PartCountAsync(db, exam));
        await db.Database.ExecuteSqlRawAsync("""
            DROP TRIGGER reject_receipt_update ON exam_operation;
            DROP FUNCTION reject_receipt_update();
            """);

        await RejectAsync("digest_mismatch", 409, () => store.CommitAsync(access, key, Hex('0')));
        Assert.Equal(0, await RevisionCountAsync(db, Student, exam));
        var committed = await store.CommitAsync(access, key, digest);
        Assert.True(committed.Changed);
        Assert.Equal(1, committed.Revision);
        Assert.Equal(digest, committed.RequestDigest);
        Assert.Equal(PaperRecordDocuments.Digest(await StoredBodyAsync(db, Student, exam, 1)), committed.Digest);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(await StoredBodyAsync(db, Student, exam, 1))));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(0, await PartCountAsync(db, exam));

        // Lost-reply retries reuse the same key, request id and payload and return the original receipt.
        Assert.Equal(committed, await store.CommitAsync(access, key, digest));
        Assert.Equal(committed, (await store.ReceiptAsync(access, key, digest)).Receipt);
        var afterCommit = await store.BeginAsync(access, begin);
        Assert.Equal("committed", afterCommit.State);
        Assert.Equal(committed, afterCommit.Receipt);
        await RejectAsync("request_conflict", 409, () => store.CommitAsync(access, key, Hex('0')));
        await RejectAsync("already_committed", 409, () => store.PutPartAsync(access, parts[0]));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));

        // An expired session never commits; cleanup removes pending data and keeps committed receipts.
        var expiredKey = Guid.NewGuid();
        var expiredParts = Parts(expiredKey, bytes);
        var expiredDigest = digest;
        await store.BeginAsync(access, new ExamRecordStagingBegin(1, expiredKey, 1, bytes.Length, expiredDigest));
        await store.PutPartAsync(access, expiredParts[0]);
        var committedId = ExamRecordValidation.OperationId(access, key);
        var expiredId = ExamRecordValidation.OperationId(access, expiredKey);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE exam_operation SET expires_at=now()-interval '1 minute'
            WHERE caller={Caller} AND request_id IN ({committedId},{expiredId})
            """);
        await RejectAsync("session_expired", 410, () => store.PutPartAsync(access, expiredParts[1]));
        await RejectAsync("session_expired", 410, () => store.CommitAsync(access, expiredKey, expiredDigest));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(ExamRecordReceiptState.Pending, (await store.ReceiptAsync(access, expiredKey, expiredDigest)).State);
        Assert.Equal(1, await ExamTransport.CleanupAsync(db, CancellationToken.None));
        Assert.Equal(0, await PartCountAsync(db, exam));
        Assert.Equal(ExamRecordReceiptState.NotFound,
            (await store.ReceiptAsync(access, expiredKey, expiredDigest)).State);
        Assert.Equal(ExamRecordReceiptState.Committed, (await store.ReceiptAsync(access, key, digest)).State);
        Assert.Equal(committed, await store.CommitAsync(access, key, digest));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));

        // The cleaned-up key can be reused after its expired session was discarded; equivalent content adds no revision.
        var reused = await store.SaveAsync(access, Write(expiredKey, 1, body, expiredDigest));
        Assert.False(reused.Changed);
        Assert.Equal(1, reused.Revision);
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));

        // At most eight active sessions per paper are admitted through the existing operation staging table.
        var limited = await SeedExamAsync(db, Student);
        for (var index = 0; index < ExamRecordLimits.MaxActiveSessions; index++)
            Assert.Equal("pending", (await store.BeginAsync(Access(limited), new ExamRecordStagingBegin(0,
                Guid.NewGuid(), 1, 100, Hex('a')))).State);
        await RejectAsync("session_limit_reached", 429, () => store.BeginAsync(Access(limited),
            new ExamRecordStagingBegin(0, Guid.NewGuid(), 1, 100, Hex('a'))));
    }

    [Fact]
    public async Task ScopedReceiptsSourceChangesDeletionAndRecoveryStayBounded()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var access = Access(exam);
        var body = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 0);
        var key = Guid.NewGuid();
        var receipt = await store.SaveAsync(access, Write(key, 0, body));
        Assert.Equal(receipt, (await store.ReceiptAsync(access, key, receipt.RequestDigest)).Receipt);

        // Receipt lookup is scoped to the actor, grant, learner, exam, subject, caller, operation and digest.
        foreach (var foreign in new[]
                 {
                     access with { Actor = Teacher }, access with { Grant = OtherGrantId },
                     access with { Operation = "emenda_validate_exam_record" }, access with { Subject = 3 },
                     access with { Student = OtherStudent }, access with { Exam = Guid.NewGuid() },
                     access with { Caller = "other" }
                 })
        {
            var lookup = await store.ReceiptAsync(foreign, key, receipt.RequestDigest);
            Assert.Equal(ExamRecordReceiptState.NotFound, lookup.State);
            Assert.Null(lookup.Receipt);
        }
        Assert.Equal(ExamRecordReceiptState.NotFound,
            (await store.ReceiptAsync(access, key, Hex('0'))).State);
        Assert.Equal(ExamRecordReceiptState.NotFound,
            (await store.ReceiptAsync(access, Guid.NewGuid(), receipt.RequestDigest)).State);
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));

        // A later agent with a different grant cannot touch another actor's session or receipt.
        var stagedBody = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalSmall, 1);
        var stagedBytes = Encoding.UTF8.GetBytes(stagedBody);
        var stagedDigest = PaperRecordDocuments.Digest(stagedBody);
        var stagedKey = Guid.NewGuid();
        var stagedParts = Parts(stagedKey, stagedBytes);
        await store.BeginAsync(access, new ExamRecordStagingBegin(1, stagedKey, 1, stagedBytes.Length, stagedDigest));
        await store.PutPartAsync(access, stagedParts[0]);
        var other = access with { Actor = Teacher, Grant = OtherGrantId };
        await RejectAsync("request_conflict", 409, () => store.PutPartAsync(other, stagedParts[0]));
        await RejectAsync("request_conflict", 409, () => store.CommitAsync(other, stagedKey, stagedDigest));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        await RejectAsync("operation_missing", 404, () => store.CommitAsync(access with { Caller = "other" },
            stagedKey, stagedDigest));

        // A later agent resumes by reading the saved revision under its own grant and saving a new key.
        var resumed = await store.ReadAsync(ReadAccess(exam, actor: Teacher, grant: OtherGrantId), null);
        Assert.NotNull(resumed);
        Assert.Equal(1, resumed!.Revision);
        var resumedReceipt = await store.SaveAsync(other, Write(Guid.NewGuid(), 1, stagedBody));
        Assert.True(resumedReceipt.Changed);
        Assert.Equal(2, resumedReceipt.Revision);
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));

        // Source archive changes leave stored snapshots and their declared descriptors untouched.
        var before = await StoredBodyAsync(db, Student, exam, 1);
        var fingerprint = await OneAsync(db, $"""
            SELECT string_agg(revision||':'||md5(body::text), ',' ORDER BY revision) AS "Value"
            FROM paper_record_revision WHERE student_id={Student} AND exam_id={exam}
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET pages=ARRAY[{Guid.NewGuid()}] WHERE student_id={Student} AND id={exam}
            """);
        Assert.Equal(before, await StoredBodyAsync(db, Student, exam, 1));
        Assert.Equal(fingerprint, await OneAsync(db, $"""
            SELECT string_agg(revision||':'||md5(body::text), ',' ORDER BY revision) AS "Value"
            FROM paper_record_revision WHERE student_id={Student} AND exam_id={exam}
            """));
        var afterSource = await store.ReadAsync(ReadAccess(exam, actor: Teacher, grant: OtherGrantId), 1);
        Assert.NotNull(afterSource);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(afterSource!.Body)));
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));

        // Deleting the archive removes every revision, staged part and receipt and leaves no detached payload.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM student_exam WHERE student_id={Student} AND id={exam}
            """);
        Assert.Equal(0, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(0, await OperationCountAsync(db, exam));
        Assert.Equal(0, await PartCountAsync(db, exam));
        Assert.Equal(0, await ScalarIntAsync(db, $"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE body::text LIKE '%corrected-answer%'
            """));
        await RejectAsync("record_unavailable", 403, () => store.ReadAsync(ReadAccess(exam), null));
        await RejectAsync("record_unavailable", 403, () => store.SaveAsync(access, Write(Guid.NewGuid(), 0, body)));
        Assert.Equal(ExamRecordReceiptState.NotFound, (await store.ReceiptAsync(access, key, null)).State);

        // Recovery: a fresh archived exam in the same scope accepts a first write again.
        var recovered = await SeedExamAsync(db, Student);
        var fresh = await store.SaveAsync(Access(recovered), Write(Guid.NewGuid(), 0, body));
        Assert.True(fresh.Changed);
        Assert.Equal(1, fresh.Revision);
        Assert.Equal(1, await RevisionCountAsync(db, Student, recovered));
    }

    [Fact]
    public async Task SixtyPageRevisionSeriesMeetsReadWriteAndPayloadReviewLimits()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var write = Access(exam);
        var read = ReadAccess(exam);
        var dimensions = PaperRecordDocuments.Long;

        // Workload: one 60-page series with a first capture and three real corrections.
        var series = new List<string>();
        var first = PaperRecordDocuments.Build(dimensions, 0);
        var capture = await store.SaveAsync(write, Write(Guid.NewGuid(), 0, first));
        Assert.True(capture.Changed);
        Assert.Equal(1, capture.Revision);
        series.Add(first);
        for (var variant = 1; variant <= 3; variant++)
        {
            var correctionBody = PaperRecordDocuments.Build(dimensions, variant);
            var receipt = await store.SaveAsync(write, Write(Guid.NewGuid(), variant, correctionBody));
            Assert.True(receipt.Changed);
            Assert.Equal(variant + 1, receipt.Revision);
            series.Add(correctionBody);
        }
        Assert.Equal(4, await RevisionCountAsync(db, Student, exam));

        // Latest and historical full snapshot reads on the pinned series.
        var latest = await TimedAsync("latest", 4, () => store.ReadAsync(read, null, CancellationToken.None),
            snapshot => Encoding.UTF8.GetByteCount(snapshot.Body));
        Assert.Equal(4, latest.Revision);
        Assert.True(latest.Bytes <= SnapshotReviewBytes,
            $"latest snapshot triggers the review threshold: {latest.Bytes} bytes");
        var historical = await TimedAsync("historical", 1, () => store.ReadAsync(read, 1, CancellationToken.None),
            snapshot => Encoding.UTF8.GetByteCount(snapshot.Body));
        Assert.Equal(1, historical.Revision);
        Assert.True(historical.Bytes <= SnapshotReviewBytes,
            $"historical snapshot triggers the review threshold: {historical.Bytes} bytes");

        // Range reads: first page slice, first question slice and a complete pinned question traversal.
        var pageSlice = await store.ReadSliceAsync(read, ExamRecordView.Pages, 4, null);
        Assert.NotNull(pageSlice);
        Assert.Equal(50, pageSlice!.Items.Count);
        Assert.NotNull(pageSlice.NextCursor);
        var pageBytes = PayloadBytes(pageSlice.Items);
        var pageLatency = await TimedSliceAsync("page-slice", 4, () =>
            store.ReadSliceAsync(read, ExamRecordView.Pages, 4, null));
        Assert.True(pageBytes <= PageSliceReviewBytes,
            $"page slice triggers the review threshold: {pageBytes} bytes");
        Assert.True(pageLatency.Average <= SliceReviewMilliseconds,
            $"page slice average latency triggers the review threshold: {pageLatency.Average:F1} ms");

        var questionSlice = await store.ReadSliceAsync(read, ExamRecordView.Questions, 4, null);
        Assert.NotNull(questionSlice);
        Assert.Equal(20, questionSlice!.Items.Count);
        Assert.NotNull(questionSlice.NextCursor);
        var questionBytes = PayloadBytes(questionSlice.Items);
        var questionLatency = await TimedSliceAsync("question-slice", 4, () =>
            store.ReadSliceAsync(read, ExamRecordView.Questions, 4, null));
        Assert.True(questionBytes <= QuestionSliceReviewBytes,
            $"question slice triggers the review threshold: {questionBytes} bytes");
        Assert.True(questionLatency.Average <= SliceReviewMilliseconds,
            $"question slice average latency triggers the review threshold: {questionLatency.Average:F1} ms");

        var traversal = new Stopwatch();
        traversal.Start();
        var slices = 0;
        var items = 0;
        long rangeBytes = 0;
        string? cursor = null;
        int? pinned = 4;
        do
        {
            var slice = await store.ReadSliceAsync(read, ExamRecordView.Questions, pinned, cursor);
            Assert.NotNull(slice);
            Assert.Equal(4, slice!.Revision);
            slices++;
            items += slice.Items.Count;
            rangeBytes += PayloadBytes(slice.Items);
            cursor = slice.NextCursor;
        } while (cursor is not null);
        traversal.Stop();
        Assert.Equal(dimensions.Questions, items);
        Assert.Equal((dimensions.Questions + ExamRecordLimits.QuestionSliceSize - 1) / ExamRecordLimits.QuestionSliceSize,
            slices);
        Assert.True(traversal.ElapsedMilliseconds <= RangeReviewMilliseconds,
            $"question range traversal triggers the review threshold: {traversal.ElapsedMilliseconds} ms");
        output.WriteLine($"record-read workload=long-60-page kind=range slices={slices} items={items} " +
            $"bytes={rangeBytes} elapsedMs={traversal.ElapsedMilliseconds}");

        // Repeated equivalent writes under fresh keys add zero snapshots and zero relation growth.
        var sizesBefore = await SizesAsync(db);
        var operationsBefore = await OperationCountAsync(db, exam);
        for (var repeat = 0; repeat < 5; repeat++)
        {
            var receipt = await store.SaveAsync(write, Write(Guid.NewGuid(), 4, series[3],
                PaperRecordDocuments.Digest($"synthetic-repeat|{repeat}")));
            Assert.False(receipt.Changed);
            Assert.Equal(4, receipt.Revision);
        }
        var sizesAfter = await SizesAsync(db);
        Assert.Equal(4, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(sizesBefore, sizesAfter);
        var operationsAfter = await OperationCountAsync(db, exam);
        Assert.Equal(5, operationsAfter - operationsBefore);

        // One real scoped correction adds exactly one snapshot.
        var extra = PaperRecordDocuments.Build(dimensions, 4);
        var finalCorrection = await store.SaveAsync(write, Write(Guid.NewGuid(), 4, extra));
        Assert.True(finalCorrection.Changed);
        Assert.Equal(5, finalCorrection.Revision);
        Assert.Equal(5, await RevisionCountAsync(db, Student, exam));
        output.WriteLine($"record-write workload=long-60-page series=4 repeats=5 repeatsAdded=0 " +
            $"receiptsAdded={operationsAfter - operationsBefore} correctionAdded=1 revisions=5 " +
            $"tableDelta={sizesAfter.Table - sizesBefore.Table} indexDelta={sizesAfter.Index - sizesBefore.Index} " +
            $"totalDelta={sizesAfter.Total - sizesBefore.Total}");
        Assert.True(finalCorrection.Digest.Length == 64 && finalCorrection.Digest.All(char.IsAsciiHexDigitLower));
    }

    [Fact]
    public async Task MalformedBodiesAreRejectedBeforeJsonbWithoutLeakingText()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var access = Access(exam);
        var malformedBodies = new[]
        {
            "{\"formatVersion\":1,\"note\":\"\\ud800\"}",
            "{\"formatVersion\":1,\"\\ud800\":1}",
            "{\"formatVersion\":1,\"value\":1e1000000}",
            "{\"formatVersion\":1,\"value\":1e-1000000}"
        };
        foreach (var malformed in malformedBodies)
        {
            // A direct save fails validation before the transaction writes anything.
            var direct = await RejectAsync("invalid_record", 400, () =>
                store.SaveAsync(access, Write(Guid.NewGuid(), 0, malformed)));
            Assert.Equal("invalid_record", direct.Message);
            Assert.DoesNotContain(malformed, direct.Message, StringComparison.Ordinal);
            Assert.Equal(0, await RevisionCountAsync(db, Student, exam));
            Assert.Equal(0, await OperationCountAsync(db, exam));

            // A staged commit validates the assembled body the same way and leaves the session pending.
            var key = Guid.NewGuid();
            var bytes = Encoding.UTF8.GetBytes(malformed);
            var digest = PaperRecordDocuments.Digest(malformed);
            Assert.Equal("pending", (await store.BeginAsync(access,
                new ExamRecordStagingBegin(0, key, 1, bytes.Length, digest))).State);
            foreach (var part in Parts(key, bytes))
                Assert.True((await store.PutPartAsync(access, part)).Received);
            var staged = await RejectAsync("invalid_record", 400, () => store.CommitAsync(access, key, digest));
            Assert.Equal("invalid_record", staged.Message);
            Assert.DoesNotContain(malformed, staged.Message, StringComparison.Ordinal);
            Assert.Equal(0, await RevisionCountAsync(db, Student, exam));
            Assert.Equal(ExamRecordReceiptState.Pending, (await store.ReceiptAsync(access, key, digest)).State);
            var stagedId = ExamRecordValidation.OperationId(access, key);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM exam_operation WHERE caller={Caller} AND request_id={stagedId}
                """);
        }
        Assert.Equal(0, await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM process_log"""));
    }

    [Fact]
    public async Task MalformedCursorsAndTrustedAccessAreRejectedSafelyWithoutWrites()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var store = new ExamRecordStore(db);
        var exam = await SeedExamAsync(db, Student);
        var read = ReadAccess(exam);
        var write = Access(exam);
        var body = PaperRecordDocuments.Build(PaperRecordDocuments.TypicalLarge, 0);
        await store.SaveAsync(write, Write(Guid.NewGuid(), 0, body));
        var next = (await store.ReadSliceAsync(read, ExamRecordView.Questions, 1, null))!.NextCursor;
        Assert.NotNull(next);
        var malformed = new[]
        {
            "{\"v\":\"1\",\"k\":1,\"r\":1,\"o\":0,\"s\":\"x\"}",
            "{\"v\":1,\"k\":null,\"r\":1,\"o\":0,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":[],\"o\":0,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":1,\"o\":{},\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":1,\"o\":0,\"s\":\"\\ud800\"}",
            "{\"v\":1,\"k\":1,\"r\":1,\"o\":0,\"\\ud800\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":1,\"o\":-1,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":1,\"o\":2147483648,\"s\":\"x\"}"
        };
        foreach (var json in malformed)
        {
            var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
            var error = await RejectAsync("invalid_cursor", 400, () =>
                store.ReadSliceAsync(read, ExamRecordView.Questions, 1, cursor));
            Assert.Equal("invalid_cursor", error.Message);
        }

        // A lone surrogate in a trusted access field is rejected before hashing or querying.
        var surrogateRead = read with { Student = "synthetic-\ud800" };
        await RejectAsync("invalid_request", 400, () =>
            store.ReadSliceAsync(surrogateRead, ExamRecordView.Questions, 1, next));
        await RejectAsync("invalid_request", 400, () =>
            store.SaveAsync(write with { Student = "synthetic-\ud800" }, Write(Guid.NewGuid(), 1, body)));

        // Null access or input records are rejected with the documented safe codes.
        await RejectAsync("invalid_request", 400, () => store.SaveAsync(null!, Write(Guid.NewGuid(), 1, body)));
        await RejectAsync("invalid_request", 400, () => store.SaveAsync(write, null!));
        await RejectAsync("invalid_request", 400, () => store.BeginAsync(write, null!));
        await RejectAsync("invalid_part", 400, () => store.PutPartAsync(write, null!));
        Assert.Equal(1, await RevisionCountAsync(db, Student, exam));
        Assert.Equal(1, await OperationCountAsync(db, exam));
        Assert.Equal(0, await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM process_log"""));
    }

    private async Task<TimedRead> TimedAsync(string kind, int revision,
        Func<Task<ExamRecordSnapshot?>> read, Func<ExamRecordSnapshot, int> bytes)
    {
        await read(); // warm-up
        var samples = new List<(int Bytes, double Elapsed)>();
        for (var iteration = 0; iteration < ReadIterations; iteration++)
        {
            var watch = Stopwatch.StartNew();
            var snapshot = await read();
            watch.Stop();
            Assert.NotNull(snapshot);
            Assert.Equal(revision, snapshot!.Revision);
            samples.Add((bytes(snapshot), watch.Elapsed.TotalMilliseconds));
        }
        var average = samples.Average(sample => sample.Elapsed);
        var maximum = samples.Max(sample => sample.Elapsed);
        var size = samples.Max(sample => sample.Bytes);
        output.WriteLine($"record-read workload=long-60-page kind={kind} revision={revision} " +
            $"iterations={ReadIterations} avgMs={average:F1} maxMs={maximum:F1} bytes={size}");
        Assert.True(average <= ReadReviewMilliseconds,
            $"{kind} read average latency triggers the review threshold: {average:F1} ms");
        return new TimedRead(revision, size, maximum, average, maximum);
    }

    private async Task<(double Average, double Maximum)> TimedSliceAsync(string kind, int revision,
        Func<Task<ExamRecordSlice?>> read)
    {
        await read(); // warm-up
        var samples = new List<double>();
        int? bytes = null;
        for (var iteration = 0; iteration < ReadIterations; iteration++)
        {
            var watch = Stopwatch.StartNew();
            var slice = await read();
            watch.Stop();
            Assert.NotNull(slice);
            Assert.Equal(revision, slice!.Revision);
            bytes ??= PayloadBytes(slice.Items);
            samples.Add(watch.Elapsed.TotalMilliseconds);
        }
        var average = samples.Average();
        var maximum = samples.Max();
        output.WriteLine($"record-read workload=long-60-page kind={kind} revision={revision} " +
            $"iterations={ReadIterations} avgMs={average:F1} maxMs={maximum:F1} bytes={bytes}");
        return (average, maximum);
    }
}
