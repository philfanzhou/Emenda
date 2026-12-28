using System.Text;
using System.Text.Json;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;

namespace Emenda.Service.Tests;

public sealed class ExamRecordContractTests
{
    private static readonly Guid Exam = Guid.NewGuid();
    private static readonly Guid Grant = Guid.NewGuid();

    private static ExamRecordAccess Access(
        string caller = "portal", string student = "synthetic-learner-a", Guid? exam = null, int subject = 2,
        string actor = "agent:reader-01", Guid? grant = null, string operation = "emenda_save_exam_record") =>
        new(caller, student, exam ?? Exam, subject, actor, grant ?? Grant, operation);

    private static string Hex(char value = 'a') => new(value, 64);

    private static ExamRecordException Invalid(Action action) => Assert.Throws<ExamRecordException>(action);

    [Fact]
    public void WriteValidationRejectsInvalidShapesAndAcceptsFormatVersionOne()
    {
        var access = Access();
        ExamRecordValidation.ValidateAccess(access);
        foreach (var invalid in new[]
                 {
                     access with { Caller = "" }, access with { Student = "" }, access with { Exam = Guid.Empty },
                     access with { Subject = 0 }, access with { Subject = 10 }, access with { Actor = " " },
                     access with { Grant = Guid.Empty }, access with { Operation = "" },
                     access with { Caller = "bad\ud800" }, access with { Student = "bad\ud800" },
                     access with { Student = "bad\udc00" }, access with { Actor = "bad\ud800" },
                     access with { Operation = "bad\ud800" }
                 })
            Assert.Equal("invalid_request", Invalid(() => ExamRecordValidation.ValidateAccess(invalid)).Code);

        Assert.Equal("invalid_request", Invalid(() => ExamRecordValidation.ValidateAccess(null!)).Code);
        Assert.Equal("invalid_request", Invalid(() => ExamRecordValidation.ValidateWrite(null!)).Code);
        Assert.Equal("invalid_request", Invalid(() => ExamRecordValidation.ValidateBegin(null!)).Code);
        Assert.Equal("invalid_part", Invalid(() => ExamRecordValidation.ValidatePart(null!)).Code);

        var body = "{\"formatVersion\":1}";
        ExamRecordValidation.ValidateWrite(new(0, Guid.NewGuid(), 1, body, Hex()));

        Assert.Equal("invalid_request",
            Invalid(() => ExamRecordValidation.ValidateWrite(new(0, Guid.Empty, 1, body, Hex()))).Code);
        Assert.Equal("invalid_request",
            Invalid(() => ExamRecordValidation.ValidateWrite(new(-1, Guid.NewGuid(), 1, body, Hex()))).Code);
        Assert.Equal("invalid_request",
            Invalid(() => ExamRecordValidation.ValidateWrite(new(0, Guid.NewGuid(), 1, body, Hex('A')))).Code);
        Assert.Equal("invalid_request",
            Invalid(() => ExamRecordValidation.ValidateWrite(new(0, Guid.NewGuid(), 1, body, new string('a', 63)))).Code);

        var incompatible = Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 2, "{\"formatVersion\":2}", Hex())));
        Assert.Equal("incompatible_format", incompatible.Code);
        Assert.Equal(422, incompatible.Status);

        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "[]", Hex()))).Code);
        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{\"formatVersion\":1", Hex()))).Code);
        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{}", Hex()))).Code);
        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{\"formatVersion\":\"1\"}", Hex()))).Code);
        Assert.Equal("incompatible_format", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{\"formatVersion\":2}", Hex()))).Code);
        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{\"formatVersion\":1,\"note\":\"\\u0000\"}", Hex()))).Code);
        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{\"formatVersion\":1,\"note\":\"\\ud800\"}", Hex()))).Code);
        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{\"formatVersion\":1,\"\\ud800\":1}", Hex()))).Code);
        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{\"formatVersion\":1,\"value\":1e1000000}", Hex()))).Code);
        Assert.Equal("invalid_record", Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, "{\"formatVersion\":1,\"value\":1e-1000000}", Hex()))).Code);
        ExamRecordValidation.ValidateWrite(new(0, Guid.NewGuid(), 1,
            "{\"formatVersion\":1,\"large\":1e131071,\"small\":1e-16383,\"zero\":0e1000000}", Hex()));

        var tooLarge = Invalid(() => ExamRecordValidation.ValidateWrite(
            new(0, Guid.NewGuid(), 1, new string(' ', ExamRecordLimits.MaxBodyBytes + 1), Hex())));
        Assert.Equal("record_too_large", tooLarge.Code);
        Assert.Equal(413, tooLarge.Status);
    }

    [Fact]
    public void StagingValidationEnforcesBoundsAndBaseVersionEncoding()
    {
        var begin = new ExamRecordStagingBegin(0, Guid.NewGuid(), 1, 100, Hex());
        ExamRecordValidation.ValidateBegin(begin);
        Assert.Equal("invalid_request", Invalid(() => ExamRecordValidation.ValidateBegin(begin with { RequestKey = Guid.Empty })).Code);
        Assert.Equal("invalid_request", Invalid(() => ExamRecordValidation.ValidateBegin(begin with { ExpectedRevision = -1 })).Code);
        Assert.Equal("invalid_request", Invalid(() => ExamRecordValidation.ValidateBegin(begin with { Length = 0 })).Code);
        Assert.Equal("invalid_request", Invalid(() => ExamRecordValidation.ValidateBegin(begin with { RequestDigest = "short" })).Code);
        Assert.Equal("record_too_large",
            Invalid(() => ExamRecordValidation.ValidateBegin(begin with { Length = ExamRecordLimits.MaxBodyBytes + 1 })).Code);
        Assert.Equal("incompatible_format",
            Invalid(() => ExamRecordValidation.ValidateBegin(begin with { FormatVersion = 2 })).Code);

        var bytes = new byte[] { 1, 2, 3 };
        var part = new ExamRecordPart(Guid.NewGuid(), 0, "AQID", ExamRecordValidation.Hash(bytes));
        ExamRecordValidation.ValidatePart(part);
        Assert.Equal("invalid_part", Invalid(() => ExamRecordValidation.ValidatePart(part with { RequestKey = Guid.Empty })).Code);
        Assert.Equal("invalid_part", Invalid(() => ExamRecordValidation.ValidatePart(part with { Part = -1 })).Code);
        Assert.Equal("invalid_part", Invalid(() => ExamRecordValidation.ValidatePart(part with { PartDigest = "xyz" })).Code);
        Assert.Equal("invalid_part", Invalid(() => ExamRecordValidation.DecodePart("not base64!" )).Code);
        Assert.Equal("invalid_part", Invalid(() => ExamRecordValidation.DecodePart(null!)).Code);

        Assert.Equal(bytes, ExamRecordValidation.DecodePart("AQID"));
        Assert.Equal(bytes, ExamRecordValidation.DecodePart(Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')));

        Assert.Equal("0:1", ExamRecordValidation.EncodeBaseVersion(0, 1));
        Assert.Equal((7, 1), ExamRecordValidation.DecodeBaseVersion("7:1"));
        Assert.Throws<InvalidOperationException>(() => ExamRecordValidation.DecodeBaseVersion("7"));
        Assert.Throws<InvalidOperationException>(() => ExamRecordValidation.DecodeBaseVersion("-1:1"));
        Assert.Throws<InvalidOperationException>(() => ExamRecordValidation.DecodeBaseVersion("7:2"));

        Assert.Equal(4_194_304, ExamRecordLimits.MaxBodyBytes);
        Assert.Equal(24_576, ExamRecordLimits.PartSize);
        Assert.Equal(8, ExamRecordLimits.MaxActiveSessions);
        Assert.Equal(30, ExamRecordLimits.SessionMinutes);
        Assert.Equal(50, ExamRecordLimits.PageSliceSize);
        Assert.Equal(20, ExamRecordLimits.QuestionSliceSize);
    }

    [Fact]
    public void OperationIdentityIsStablePerScopeAndRequestKey()
    {
        var access = Access();
        var key = Guid.NewGuid();
        var examId = ExamRecordValidation.OperationId(access, key);
        Assert.NotEqual(Guid.Empty, examId);
        Assert.Equal(examId, ExamRecordValidation.OperationId(Access(), key));
        Assert.Equal(examId, ExamRecordValidation.OperationId(Access(actor: "teacher:demo-01", grant: Guid.NewGuid()), key));
        Assert.NotEqual(examId, ExamRecordValidation.OperationId(access with { Exam = Guid.NewGuid() }, key));
        Assert.NotEqual(examId, ExamRecordValidation.OperationId(access with { Student = "synthetic-learner-b" }, key));
        Assert.NotEqual(examId, ExamRecordValidation.OperationId(access, Guid.NewGuid()));

        var scope = ExamRecordValidation.ScopeHash(access, key, "0:1", Hex());
        Assert.Equal(scope, ExamRecordValidation.ScopeHash(Access(), key, "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access with { Caller = "other" }, key, "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access with { Student = "synthetic-learner-b" }, key, "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access with { Exam = Guid.NewGuid() }, key, "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access with { Subject = 3 }, key, "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access with { Actor = "teacher:demo-01" }, key, "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access with { Grant = Guid.NewGuid() }, key, "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access with { Operation = "emenda_validate_exam_record" }, key, "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access, Guid.NewGuid(), "0:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access, key, "1:1", Hex()));
        Assert.NotEqual(scope, ExamRecordValidation.ScopeHash(access, key, "0:1", Hex('b')));
        Assert.Equal(64, scope.Length);
    }

    [Fact]
    public void CursorsBindScopeViewRevisionAndOffset()
    {
        var access = Access(operation: "emenda_get_exam_record");
        var cursor = ExamRecordValidation.EncodeCursor(access, ExamRecordView.Questions, 3, 40);
        Assert.DoesNotContain("=", cursor);
        Assert.DoesNotContain("+", cursor);
        Assert.DoesNotContain("/", cursor);
        Assert.Equal(40, ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, cursor));

        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Pages, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 4, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access with { Actor = "teacher:demo-01" }, ExamRecordView.Questions, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access with { Grant = Guid.NewGuid() }, ExamRecordView.Questions, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access with { Caller = "other" }, ExamRecordView.Questions, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access with { Student = "synthetic-learner-b" }, ExamRecordView.Questions, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access with { Exam = Guid.NewGuid() }, ExamRecordView.Questions, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access with { Subject = 3 }, ExamRecordView.Questions, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access with { Operation = "emenda_save_exam_record" }, ExamRecordView.Questions, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, "not-a-cursor")).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, "")).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, new string('a', 2049))).Code);

        var tampered = cursor[..^1] + (cursor[^1] == 'A' ? 'B' : 'A');
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, tampered)).Code);

        var tamperedOffset = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new
                {
                    v = 1, k = 1, r = 3, o = 41,
                    s = ExamRecordValidation.CursorScope(access, ExamRecordView.Questions, 3, 40)
                })))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, tamperedOffset)).Code);

        var negative = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new
                {
                    v = 1, k = 1, r = 3, o = -1,
                    s = ExamRecordValidation.CursorScope(access, ExamRecordView.Questions, 3, -1)
                })))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, negative)).Code);
    }

    [Fact]
    public void MalformedCursorsReturnInvalidCursor()
    {
        var access = Access(operation: "emenda_get_exam_record");
        var malformed = new[]
        {
            "{\"v\":\"1\",\"k\":1,\"r\":3,\"o\":0,\"s\":\"x\"}",
            "{\"v\":null,\"k\":1,\"r\":3,\"o\":0,\"s\":\"x\"}",
            "{\"v\":true,\"k\":1,\"r\":3,\"o\":0,\"s\":\"x\"}",
            "{\"v\":[],\"k\":1,\"r\":3,\"o\":0,\"s\":\"x\"}",
            "{\"v\":{},\"k\":1,\"r\":3,\"o\":0,\"s\":\"x\"}",
            "{\"v\":1,\"k\":\"1\",\"r\":3,\"o\":0,\"s\":\"x\"}",
            "{\"v\":1,\"k\":null,\"r\":3,\"o\":0,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":\"3\",\"o\":0,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":\"0\",\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":null,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":true,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":[],\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":{},\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":-2147483649,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":2147483648,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":1.5,\"s\":\"x\"}",
            "{\"v\":1e1000000,\"k\":1,\"r\":3,\"o\":0,\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0,\"s\":1111111111111111111111111111111111111111}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0,\"s\":\"\\ud800\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0,\"s\":\"\\udc00\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0,\"\\ud800\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0,\"\\udc00\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0,\"s\":\"x\",\"x\":1}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0,\"v\":1}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":0,\"s\":\"x\",\"s\":\"x\"}",
            "{\"v\":1,\"k\":1,\"r\":3,\"o\":[[[[[[[[[[0]]]]]]]]]],\"s\":\"x\"}",
            "[]", "null", "\"x\"", "{}", "{\"v\":"
        };
        foreach (var json in malformed)
        {
            var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
            var error = Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, cursor));
            Assert.Equal("invalid_cursor", error.Code);
            Assert.Equal(400, error.Status);
        }

        foreach (var cursor in new[] { "A", "AA", "AAA", "A=", "++//", "not base64!", "A\ud800" })
            Assert.Equal("invalid_cursor",
                Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, cursor)).Code);
        Assert.Equal("invalid_cursor",
            Invalid(() => ExamRecordValidation.DecodeCursor(access, ExamRecordView.Questions, 3, null)).Code);
    }

    [Fact]
    public void ReceiptsCarryOnlyMinimalPersistenceMembers()
    {
        var receipt = new ExamRecordReceipt(Guid.NewGuid(), "emenda_save_exam_record", 4, 1, Hex('b'), Hex('c'),
            true, new DateTimeOffset(2026, 12, 28, 1, 2, 3, TimeSpan.Zero));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(receipt, ExamRecordValidation.ReceiptJson));
        var names = document.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["changed", "completedAt", "digest", "formatVersion", "operation", "requestDigest",
            "requestKey", "revision"], names);
        Assert.DoesNotContain("student", document.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("actor", document.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("grant", document.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("body", document.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }
}
