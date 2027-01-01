using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Host.Security;
using Emenda.Service.Intake;

namespace Emenda.Host.Learning;

internal sealed record ExamDelegation(string Caller, string Student, Guid Actor, Guid Grant, Guid Exam, int Subject,
    string Operation, Guid Request, Guid Invocation, string Digest)
{
    internal const string Header = "X-Emenda-Mcp-Delegation";
    internal static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 32 };
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static ExamDelegation? Verify(HttpContext http, IConfiguration config, string caller, string operation)
    {
        var header = http.Request.Headers[Header];
        if (header.Count != 1 || header[0] is not { Length: > 0 and <= 400 } value ||
            !ExamDispatcher.Enabled(config, caller) || !ExamDispatcher.Known(operation) ||
            !PortalStudentAssertion.TryResolveExam(http, config, operation, value, out var student) ||
            !Guid.TryParseExact(student, "D", out var learner) || learner == Guid.Empty) return null;
        var parts = value.Split('.');
        if (parts.Length != 8 || parts[0] != "v1" ||
            !Guid.TryParseExact(parts[1], "D", out var grant) || grant == Guid.Empty ||
            !Guid.TryParseExact(parts[2], "D", out var actor) || actor == Guid.Empty ||
            !Guid.TryParseExact(parts[3], "D", out var exam) || (exam == Guid.Empty) != (operation == "list_exams") ||
            parts[4] is not [>= '1' and <= '9'] ||
            !Guid.TryParseExact(parts[5], "D", out var request) || request == Guid.Empty ||
            !Guid.TryParseExact(parts[6], "D", out var invocation) || invocation == Guid.Empty ||
            parts[7].Length != 64 || !parts[7].All(char.IsAsciiHexDigitLower)) return null;
        return new(caller, student, actor, grant, exam, parts[4][0] - '0', operation, request, invocation, parts[7]);
    }

    internal string ScopeHash() => Hash(JsonSerializer.SerializeToUtf8Bytes(
        new { Caller, Student, Actor, Grant, Exam, Subject, Operation, Request }));

    internal byte[] VerifyArguments(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is not { Count: 3 } ||
            !arguments.TryGetValue("requestId", out var id) || id.ValueKind != JsonValueKind.String ||
            !id.TryGetGuid(out var request) || request != Request ||
            !arguments.TryGetValue("payload", out var payload) || payload.ValueKind != JsonValueKind.String ||
            payload.GetString() is not { Length: > 0 and <= 48000 } body ||
            (Exam == Guid.Empty ?
                !arguments.TryGetValue("subject", out var s) || s.ValueKind != JsonValueKind.Number ||
                    !s.TryGetInt32(out var subject) || subject != Subject :
                !arguments.TryGetValue("examId", out var e) || e.ValueKind != JsonValueKind.String ||
                    !e.TryGetGuid(out var exam) || exam != Exam))
            throw new ExtractionException("invalid_delegation", 403);
        var bytes = Encoding.UTF8.GetBytes(body);
        if (Hash(bytes) != Digest) throw new ExtractionException("invalid_delegation", 403);
        return bytes;
    }
}
