using System.Text.Json;

namespace Emenda.Service.Records;

/// <summary>Trusted request scope and actor for one private exam record read or write.</summary>
public sealed record ExamRecordAccess(
    string Caller,
    string Student,
    Guid Exam,
    int Subject,
    string Actor,
    Guid Grant,
    string Operation,
    Guid? RequestId = null);

public enum ExamRecordView
{
    Pages = 0,
    Questions = 1
}

public enum ExamRecordReceiptState
{
    NotFound = 0,
    Pending = 1,
    Committed = 2
}

/// <summary>One immutable revision snapshot as stored in paper_record_revision.</summary>
public sealed record ExamRecordSnapshot(int Revision, int FormatVersion, string Body, string Digest);

/// <summary>One revision-pinned container slice and the opaque cursor for its next page.</summary>
public sealed record ExamRecordSlice(int Revision, ExamRecordView View, IReadOnlyList<JsonElement> Items, string? NextCursor);

/// <summary>Compare-and-save input for one normalized formatVersion 1 snapshot.</summary>
public sealed record ExamRecordWrite(
    int ExpectedRevision,
    Guid RequestKey,
    int FormatVersion,
    string Body,
    string RequestDigest);

/// <summary>Minimal persistence receipt; never contains snapshot text, learner identity or credentials.</summary>
public sealed record ExamRecordReceipt(
    Guid RequestKey,
    string Operation,
    int Revision,
    int FormatVersion,
    string Digest,
    string RequestDigest,
    bool Changed,
    DateTimeOffset CompletedAt);

public sealed record ExamRecordStagingBegin(
    int ExpectedRevision,
    Guid RequestKey,
    int FormatVersion,
    int Length,
    string RequestDigest);

public sealed record ExamRecordStagingSession(
    string State,
    Guid RequestKey,
    DateTimeOffset ExpiresAt,
    int MaxBodyBytes,
    int MaxPartBytes,
    ExamRecordReceipt? Receipt = null);

public sealed record ExamRecordPart(Guid RequestKey, int Part, string Data, string PartDigest);

public sealed record ExamRecordPartReceived(Guid RequestKey, int Part, bool Received);

public sealed record ExamRecordReceiptLookup(ExamRecordReceiptState State, ExamRecordReceipt? Receipt = null);

public static class ExamRecordLimits
{
    public const int MaxBodyBytes = 4_194_304;
    public const int PartSize = 24_576;
    public const int MaxActiveSessions = 8;
    public const int SessionMinutes = 30;
    public const int PageSliceSize = 50;
    public const int QuestionSliceSize = 20;
    public const int MaxDepth = 32;
}

/// <summary>Actionable persistence error with a stable code and optional current revision.</summary>
public sealed class ExamRecordException(string code, int status = 400, int? currentRevision = null) : Exception(code)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
    public int? CurrentRevision { get; } = currentRevision;
}
