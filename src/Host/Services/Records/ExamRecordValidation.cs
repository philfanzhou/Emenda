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
        if (access is null) throw new ExamRecordException("invalid_request");
        if (string.IsNullOrWhiteSpace(access.Caller) || access.Caller.Length > 128 || access.Caller.Contains('\0') ||
            !IsWellFormed(access.Caller) ||
            string.IsNullOrWhiteSpace(access.Student) || access.Student.Length > 256 || access.Student.Contains('\0') ||
            !IsWellFormed(access.Student) ||
            access.Exam == Guid.Empty || access.Subject is < 1 or > 9 || access.Grant == Guid.Empty ||
            string.IsNullOrWhiteSpace(access.Actor) || access.Actor.Length > 256 || access.Actor.Contains('\0') ||
            !IsWellFormed(access.Actor) ||
            string.IsNullOrWhiteSpace(access.Operation) || access.Operation.Length > 128 || access.Operation.Contains('\0') ||
            !IsWellFormed(access.Operation))
            throw new ExamRecordException("invalid_request");
    }

    /// <summary>Rejects unpaired UTF-16 surrogates that the throwing UTF-8 encoder cannot hash.</summary>
    private static bool IsWellFormed(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1])) return false;
                index++;
            }
            else if (char.IsLowSurrogate(current))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static void ValidateRequestDigest(string? digest)
    {
        if (!IsDigest(digest)) throw new ExamRecordException("invalid_request");
    }

    internal static void ValidateWrite(ExamRecordWrite write)
    {
        if (write is null) throw new ExamRecordException("invalid_request");
        if (write.RequestKey == Guid.Empty || write.ExpectedRevision < 0 ||
            (!IsDigest(write.RequestDigest)))
            throw new ExamRecordException("invalid_request");
        if (write.FormatVersion != 1) throw new ExamRecordException("incompatible_format", 422);
        ValidateBody(write.Body, write.FormatVersion);
    }

    internal static void ValidateBegin(ExamRecordStagingBegin begin)
    {
        if (begin is null) throw new ExamRecordException("invalid_request");
        if (begin.RequestKey == Guid.Empty || begin.ExpectedRevision < 0 || !IsDigest(begin.RequestDigest))
            throw new ExamRecordException("invalid_request");
        if (begin.FormatVersion != 1) throw new ExamRecordException("incompatible_format", 422);
        if (begin.Length < 1) throw new ExamRecordException("invalid_request");
        if (begin.Length > ExamRecordLimits.MaxBodyBytes) throw new ExamRecordException("record_too_large", 413);
    }

    internal static void ValidatePart(ExamRecordPart part)
    {
        if (part is null) throw new ExamRecordException("invalid_part");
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
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new ExamRecordException("invalid_record");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("formatVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var value))
                throw new ExamRecordException("invalid_record");
            if (value != 1) throw new ExamRecordException("incompatible_format", 422);
            if (value != formatVersion) throw new ExamRecordException("invalid_record");
            if (ContainsUnsupportedContent(root)) throw new ExamRecordException("invalid_record");
        }
    }

    // PostgreSQL numeric, used by jsonb, stores at most 131072 digits before the decimal point
    // and 16383 digits after it, with an exponent between -2^30+1 and 2^30-1; out-of-range
    // literals otherwise fail on the jsonb cast with SQLSTATE 22003.
    private const int MaxNumericIntegerDigits = 131072;
    private const int MaxNumericScale = 16383;
    private const long MaxNumericExponent = 1_073_741_823;

    private static bool ContainsUnsupportedContent(JsonElement element)
    {
        try
        {
            return HasUnsupportedContent(element);
        }
        catch (InvalidOperationException)
        {
            // Escaped lone surrogates such as "\ud800" make GetString and property names throw.
            return true;
        }
    }

    private static bool HasUnsupportedContent(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString()!.Contains('\0');
            case JsonValueKind.Number:
                return !IsStorableNumber(element.GetRawText());
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (HasUnsupportedContent(item)) return true;
                return false;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    if (property.Name.Contains('\0') || HasUnsupportedContent(property.Value)) return true;
                return false;
            default:
                return false;
        }
    }

    /// <summary>Rejects numeric literals PostgreSQL jsonb cannot store, so validation fails first.</summary>
    private static bool IsStorableNumber(string raw)
    {
        var index = raw[0] == '-' ? 1 : 0;
        var integerStart = index;
        while (index < raw.Length && char.IsAsciiDigit(raw[index])) index++;
        var integerLength = index - integerStart;
        var firstNonZero = -1;
        for (var digit = integerStart; digit < index; digit++)
            if (raw[digit] != '0') { firstNonZero = digit - integerStart; break; }
        var fractionLength = 0;
        if (index < raw.Length && raw[index] == '.')
        {
            var fractionStart = index + 1;
            index = fractionStart;
            while (index < raw.Length && char.IsAsciiDigit(raw[index])) index++;
            fractionLength = index - fractionStart;
            if (firstNonZero < 0)
                for (var digit = fractionStart; digit < index; digit++)
                    if (raw[digit] != '0') { firstNonZero = integerLength + digit - fractionStart; break; }
        }
        long exponent = 0;
        if (index < raw.Length && raw[index] is 'e' or 'E')
        {
            index++;
            var negative = index < raw.Length && raw[index] == '-';
            if (index < raw.Length && raw[index] is '+' or '-') index++;
            while (index < raw.Length && char.IsAsciiDigit(raw[index]))
            {
                if (exponent <= MaxNumericExponent)
                    exponent = Math.Min(MaxNumericExponent + 1, exponent * 10 + (raw[index] - '0'));
                index++;
            }
            if (negative) exponent = -exponent;
        }
        if (exponent > MaxNumericExponent || exponent < -MaxNumericExponent) return false;
        var digits = integerLength + fractionLength;
        var point = integerLength + exponent;
        if (Math.Max(0L, digits - point) > MaxNumericScale) return false;
        return firstNonZero < 0 || point - firstNonZero <= MaxNumericIntegerDigits;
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
            baseVersion = access.RequestId is Guid id ? $"{id:D}/{baseVersion}" : baseVersion,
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

    internal static int DecodeCursor(ExamRecordAccess access, ExamRecordView view, int revision, string? cursor)
    {
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 2048) throw new ExamRecordException("invalid_cursor");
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
                !TryGetInt32Member(root, "v", out var version) || version != 1 ||
                !TryGetInt32Member(root, "k", out var kind) || kind != (int)view ||
                !TryGetInt32Member(root, "r", out var pinned) || pinned != revision ||
                !TryGetInt32Member(root, "o", out var offset) || offset < 0 ||
                !root.TryGetProperty("s", out var s) || s.ValueKind != JsonValueKind.String ||
                !string.Equals(s.GetString(), CursorScope(access, view, revision, offset), StringComparison.Ordinal))
                throw new ExamRecordException("invalid_cursor");
            return offset;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or
                                       InvalidOperationException or OverflowException)
        {
            throw new ExamRecordException("invalid_cursor");
        }
    }

    private static bool TryGetInt32Member(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var member) &&
               member.ValueKind == JsonValueKind.Number && member.TryGetInt32(out value);
    }
}
