using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Service.Records;

namespace Emenda.Host.Services.Records;

/// <summary>Pure validation, hashing, operation identity and cursor rules for the record store.</summary>
internal static class ExamRecordValidation
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly JsonSerializerOptions ReceiptJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonDocumentOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = ExamRecordLimits.MaxDepth
    };

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string Hash(string text) => Hash(Utf8.GetBytes(text));

    internal static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    internal static DateTimeOffset ToOffset(DateTime value) => new(Utc(value));

    internal static void ValidateAccess(ExamRecordAccess access)
    {
        if (string.IsNullOrWhiteSpace(access.Caller) || access.Caller.Length > 128 || access.Caller.Contains('\0') ||
            string.IsNullOrWhiteSpace(access.Student) || access.Student.Length > 256 || access.Student.Contains('\0') ||
            access.Exam == Guid.Empty || access.Subject is < 1 or > 9 || access.Grant == Guid.Empty ||
            string.IsNullOrWhiteSpace(access.Actor) || access.Actor.Length > 256 || access.Actor.Contains('\0') ||
            string.IsNullOrWhiteSpace(access.Operation) || access.Operation.Length > 128 || access.Operation.Contains('\0'))
            throw new ExamRecordException("invalid_request");
    }

    internal static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static void ValidateRequestDigest(string? digest)
    {
        if (!IsDigest(digest)) throw new ExamRecordException("invalid_request");
    }

    internal static void ValidateWrite(ExamRecordWrite write)
    {
        if (write.RequestKey == Guid.Empty || write.ExpectedRevision < 0 ||
            (!IsDigest(write.RequestDigest)))
            throw new ExamRecordException("invalid_request");
        if (write.FormatVersion != 1) throw new ExamRecordException("incompatible_format", 422);
        ValidateBody(write.Body, write.FormatVersion);
    }

    internal static void ValidateBegin(ExamRecordStagingBegin begin)
    {
        if (begin.RequestKey == Guid.Empty || begin.ExpectedRevision < 0 || !IsDigest(begin.RequestDigest))
            throw new ExamRecordException("invalid_request");
        if (begin.FormatVersion != 1) throw new ExamRecordException("incompatible_format", 422);
        if (begin.Length < 1) throw new ExamRecordException("invalid_request");
        if (begin.Length > ExamRecordLimits.MaxBodyBytes) throw new ExamRecordException("record_too_large", 413);
    }

    internal static void ValidatePart(ExamRecordPart part)
    {
        if (part.RequestKey == Guid.Empty || part.Part < 0 || !IsDigest(part.PartDigest))
            throw new ExamRecordException("invalid_part");
    }

    /// <summary>Validates the structural minimum required to persist and slice a formatVersion 1 snapshot.</summary>
    internal static void ValidateBody(string? body, int formatVersion)
    {
        if (formatVersion != 1) throw new ExamRecordException("incompatible_format", 422);
        if (string.IsNullOrEmpty(body)) throw new ExamRecordException("invalid_record");
        int bytes;
        try { bytes = Utf8.GetByteCount(body); }
        catch (EncoderFallbackException) { throw new ExamRecordException("invalid_record"); }
        if (bytes > ExamRecordLimits.MaxBodyBytes) throw new ExamRecordException("record_too_large", 413);
        JsonDocument document;
        try { document = JsonDocument.Parse(body, Strict); }
        catch (JsonException) { throw new ExamRecordException("invalid_record"); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("formatVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var value))
                throw new ExamRecordException("invalid_record");
            if (value != 1) throw new ExamRecordException("incompatible_format", 422);
            if (value != formatVersion) throw new ExamRecordException("invalid_record");
            if (ContainsNullCharacter(root)) throw new ExamRecordException("invalid_record");
        }
    }

    private static bool ContainsNullCharacter(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString()!.Contains('\0');
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (ContainsNullCharacter(item)) return true;
                return false;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    if (property.Name.Contains('\0') || ContainsNullCharacter(property.Value)) return true;
                return false;
            default:
                return false;
        }
    }

    internal static byte[] DecodePart(string data)
    {
        if (data is null) throw new ExamRecordException("invalid_part");
        try
        {
            var base64 = data.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException) { throw new ExamRecordException("invalid_part"); }
    }

    internal static string EncodeBaseVersion(int expectedRevision, int formatVersion) =>
        expectedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
        formatVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal static (int ExpectedRevision, int FormatVersion) DecodeBaseVersion(string? baseVersion)
    {
        var parts = baseVersion?.Split(':');
        if (parts is not { Length: 2 } ||
            !int.TryParse(parts[0], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var expected) || expected < 0 ||
            !int.TryParse(parts[1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var format) || format != 1)
            throw new InvalidOperationException("Malformed operation base version.");
        return (expected, format);
    }

    /// <summary>Derives the exam_operation request_id for one scoped logical write key.</summary>
    internal static Guid OperationId(ExamRecordAccess access, Guid requestKey)
    {
        var key = $"exam-record-operation.v1|{access.Student}|{access.Exam:D}|{requestKey:D}";
        return new Guid(SHA256.HashData(Utf8.GetBytes(key)).AsSpan(0, 16), bigEndian: true);
    }

    /// <summary>Binds a staged session or receipt to its actor, grant, learner, exam, subject, operation, key and digest.</summary>
    internal static string ScopeHash(ExamRecordAccess access, Guid requestKey, string baseVersion, string digest) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            caller = access.Caller,
            student = access.Student,
            exam = access.Exam,
            subject = access.Subject,
            actor = access.Actor,
            grant = access.Grant,
            operation = access.Operation,
            requestKey,
            baseVersion,
            digest
        }));

    internal static string CursorScope(ExamRecordAccess access, ExamRecordView view, int revision, int offset) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            caller = access.Caller,
            student = access.Student,
            exam = access.Exam,
            subject = access.Subject,
            actor = access.Actor,
            grant = access.Grant,
            operation = access.Operation,
            view = (int)view,
            revision,
            offset
        }));

    internal static string EncodeCursor(ExamRecordAccess access, ExamRecordView view, int revision, int offset)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1,
            k = (int)view,
            r = revision,
            o = offset,
            s = CursorScope(access, view, revision, offset)
        });
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static int DecodeCursor(ExamRecordAccess access, ExamRecordView view, int revision, string cursor)
    {
        if (cursor.Length is < 1 or > 2048) throw new ExamRecordException("invalid_cursor");
        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            var bytes = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 5 ||
                !root.TryGetProperty("v", out var v) || !v.TryGetInt32(out var version) || version != 1 ||
                !root.TryGetProperty("k", out var k) || !k.TryGetInt32(out var kind) || kind != (int)view ||
                !root.TryGetProperty("r", out var r) || !r.TryGetInt32(out var pinned) || pinned != revision ||
                !root.TryGetProperty("o", out var o) || !o.TryGetInt32(out var offset) || offset < 0 ||
                !root.TryGetProperty("s", out var s) || s.ValueKind != JsonValueKind.String ||
                !string.Equals(s.GetString(), CursorScope(access, view, revision, offset), StringComparison.Ordinal))
                throw new ExamRecordException("invalid_cursor");
            return offset;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            throw new ExamRecordException("invalid_cursor");
        }
    }
}
