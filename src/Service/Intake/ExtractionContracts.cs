using System.Text.Json.Serialization;
using Emenda.Service.Dtos;

namespace Emenda.Service.Intake;

/// <summary>Normalized regions always use the upright displayed image, not stored EXIF pixels.</summary>
public sealed record ExtractionRegion(Guid SourceId, double X0, double Y0, double X1, double Y1);
public sealed record UploadRotation(string InputSha256, string InputContentType, int Degrees, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreviousPath = null);
public sealed record ExtractionSource(Guid Id, string Path, string ContentType, long Length, string Sha256,
    int Width, int Height, int? Orientation)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OrientationChecked { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PageUploadDigest { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ImageRevision { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PendingDigest { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PendingTurn { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UploadRotation? UploadRotation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImageDisplayLinks? Links { get; init; }
}
public sealed record ExtractionComposition(List<List<int>> Rows);

public sealed record ExtractionQuestionDraft
{
    public Guid Id { get; init; }
    public int Subject { get; init; }
    // Legacy snapshots and revision hashes have no content grade.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public int? Grade { get; init; }
    public string Statement { get; init; } = "";
    public string? StudentAnswer { get; init; }
    public string ReferenceAnswer { get; init; } = "";
    public string Explanation { get; init; } = "";
    public string Outcome { get; init; } = "unknown";
    public string Evidence { get; init; } = "";
    public List<ExtractionRegion> Regions { get; init; } = [];
    // Indices address the regions of this exact draft; row entries run left to right.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExtractionComposition? Composition { get; init; }
    /// <summary>
    /// The user asked to collect this correctly answered question. Only valid with outcome <c>correct</c>; the
    /// judgment stays as recognized. Omitted when false so existing snapshots and request hashes keep their bytes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludedByRequest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Dismissed { get; init; }
}
public sealed record ExtractionCrop(string Path, int Width, int Height, Guid SourceId, ExtractionRegion Region,
    long Length, string Sha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImageDisplayLinks? Links { get; init; }
}
public sealed record ExtractionPrimaryImage(string Path, int Width, int Height, long Length, string Sha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImageDisplayLinks? Links { get; init; }
}

public sealed record ExtractionQuestionView(ExtractionQuestionDraft Question, Guid? ItemId, bool ItemDeleted,
    List<ExtractionCrop> Images)
{
    public ExtractionSupplementView? Supplement { get; init; }
    // The question's one picture. New results store only this, with Images empty; their regions stay in
    // Question.Regions. Older records keep their per-region Images, with or without a picture.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExtractionPrimaryImage? PrimaryImage { get; init; }

    /// <summary>
    /// <c>question_image_reduced</c> when the picture had to be drawn below half of the original resolution to fit the
    /// image bounds, so it may not be legible: offer a recrop or re-upload. The picture and mistake are still published.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageWarning { get; init; }

    public bool HasImage() => PrimaryImage is not null || Images.Count > 0;

    public IEnumerable<string> StoredImagePaths() => Images.Select(i => i.Path)
        .Concat(PrimaryImage is { } primary ? [primary.Path] : []);
}
public sealed record ExtractionSnapshot(List<ExtractionQuestionView> Questions);
public sealed record ExtractionVersionView(int Version, Guid RequestKey, string Actor, string Reason,
    string Model, DateTimeOffset CreatedAt);
public sealed record ExtractionJobView(Guid Id, string StudentId, int Grade, string Status, int Version,
    int Attempt, string? ErrorCode, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    List<ExtractionSource> Sources, List<ExtractionQuestionView> Questions, List<ExtractionVersionView> Versions)
{
    public DateTimeOffset? ArchivedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ExtractionWithdrawalView>? Withdrawals { get; init; }
    public string? ReanalysisScope { get; init; }
    public string? ReanalysisStatus { get; init; }
    public bool Superseded { get; init; }
    [JsonIgnore]
    public List<ExtractionQuestionView> DismissedQuestions { get; init; } = [];
}
public sealed record ExtractionWithdrawalView(int Version, Guid RequestKey, string Actor, DateTimeOffset CreatedAt, ExtractionQuestionView Previous);
public sealed record ExtractionQuestionRevisionView(Guid Id, string StudentId, int Version,
    ExtractionQuestionView? Question)
{
    public bool Superseded { get; init; }
}
public sealed record ExtractionRetryRequest(Guid RequestKey);
public sealed record ExtractionAdjustmentRequest(Guid RequestKey, int ExpectedVersion, Guid ItemId, string Instruction);
public sealed record ExtractionMistakeRemovalRequest(int ExpectedVersion, Guid ItemId);
public sealed record ExtractionMistakeRemovalView(Guid JobId, string StudentId, Guid QuestionId, Guid ItemId, int Version,
    bool CleanupComplete, bool JobDeleted = false, bool JobArchived = false);
/// <summary>
/// A fresh analysis of the original pages with an optional hint. Publication is limited to the authorized subjects.
/// </summary>
public sealed record ExtractionReanalysisRequest(Guid RequestKey, int ExpectedVersion, string Instruction, List<int> AllowedSubjects);
public sealed record ExtractionAdjustmentAdmission(Guid JobId, string StudentId, Guid QuestionId, Guid ItemId, Guid RequestKey, string Status);
public sealed record ExtractionReanalysisAdmission(Guid JobId, string StudentId, Guid RequestKey, string Status);
public sealed record ExtractionReanalysisView(Guid JobId, string StudentId, Guid RequestKey, int Version);
public sealed record ExtractionSupplementRequest(Guid RequestKey, int ExpectedVersion, Guid ItemId, string Note);
public sealed record ExtractionSupplementUpload(Guid RequestKey, int ExpectedVersion, Guid ItemId, List<ExtractionImage> Images);
public sealed record ExtractionSupplementView(Guid Id, Guid QuestionId, Guid ItemId, string Status, string Note,
    int Version, List<ExtractionSource> Sources);
public sealed record ExtractionProposalRequest(Guid RequestKey, int ExpectedVersion, string Instruction, string Scope,
    List<Guid> QuestionIds, List<Guid> SourceIds, List<ExtractionRegion> Regions, Guid? PreviousProposalId = null);
public sealed record ExtractionProposalView(Guid Id, Guid JobId, Guid RequestKey, int ExpectedVersion, string Status,
    string? Scope, List<Guid> QuestionIds, List<ExtractionQuestionDraft> Questions, string? ErrorCode)
{
    public ExtractionProposalRequest? Request { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExtractionProposalAdoptionRequest(Guid RequestKey, int ExpectedVersion);
public sealed record ExtractionProposalAdoptionView(Guid Id, Guid JobId, Guid RequestKey, int Version, bool Superseded);
public sealed record ExtractionAccess(string Caller, string Actor, bool Administrator = false);
public sealed record ExtractionUpload(string StudentId, int Grade, string SourceKey, List<ExtractionImage> Images);

/// <summary>One original image supplied by the caller; the extraction worker checks its orientation before layout.</summary>
public sealed class ExtractionImage
{
    public string ContentType { get; set; } = string.Empty;
    public byte[] Content { get; set; } = Array.Empty<byte>();
}

public interface IExtractionService
{
    Task<ExtractionJobView> SubmitAsync(ExtractionAccess access, ExtractionUpload upload, CancellationToken ct = default);
    Task<List<ExtractionJobView>> ListAsync(ExtractionAccess access, string? studentId, int page = 1, CancellationToken ct = default);
    Task<ExtractionJobView> GetAsync(ExtractionAccess access, Guid id, CancellationToken ct = default);
    /// <summary>Applies an instruction to one pending question in place; other questions and confirmed items never change.</summary>
    Task<ExtractionQuestionRevisionView> AdjustQuestionAsync(ExtractionAccess access, Guid id, Guid questionId,
        ExtractionAdjustmentRequest request, CancellationToken ct = default);
    /// <summary>Withdraws a pending mistake or requested collection while retaining the recognized question; preserves withdrawal evidence and returns once unreferenced files are reclaimed.</summary>
    Task<ExtractionMistakeRemovalView> RemoveMistakeAsync(ExtractionAccess access, Guid id, Guid questionId,
        ExtractionMistakeRemovalRequest request, CancellationToken ct = default);
    /// <summary>
    /// Reanalyzes the original pages independently of previous results, retaining confirmed records at publication.
    /// </summary>
    Task<ExtractionReanalysisView> ReanalyzeAsync(ExtractionAccess access, Guid id, ExtractionReanalysisRequest request,
        CancellationToken ct = default);
    Task<ExtractionSupplementView> RequestSupplementAsync(ExtractionAccess access, Guid id, Guid questionId,
        ExtractionSupplementRequest request, CancellationToken ct = default);
    Task<ExtractionSupplementView> AppendSupplementAsync(ExtractionAccess access, Guid id, Guid questionId, Guid supplementId,
        ExtractionSupplementUpload request, CancellationToken ct = default);
    Task<ExtractionSupplementView> GetSupplementAsync(ExtractionAccess access, Guid id, Guid questionId, Guid supplementId,
        CancellationToken ct = default);
    Task<ExtractionProposalView> GenerateProposalAsync(ExtractionAccess access, Guid id, ExtractionProposalRequest request, CancellationToken ct = default);
    Task<List<ExtractionProposalView>> ListProposalsAsync(ExtractionAccess access, Guid id, CancellationToken ct = default);
    Task<ExtractionProposalView> GetProposalAsync(ExtractionAccess access, Guid id, Guid proposalId, CancellationToken ct = default);
    Task<ExtractionProposalView> DiscardProposalAsync(ExtractionAccess access, Guid id, Guid proposalId, CancellationToken ct = default);
    Task<ExtractionProposalAdoptionView> AdoptProposalAsync(ExtractionAccess access, Guid id, Guid proposalId,
        ExtractionProposalAdoptionRequest request, CancellationToken ct = default);
    Task<ExtractionAdjustmentAdmission> QueueAdjustmentAsync(ExtractionAccess access, Guid id, Guid questionId, ExtractionAdjustmentRequest request, CancellationToken ct = default);
    Task<ExtractionReanalysisAdmission> QueueReanalysisAsync(ExtractionAccess access, Guid id, ExtractionReanalysisRequest request, CancellationToken ct = default);
    Task<ExtractionJobView> RetryAsync(ExtractionAccess access, Guid id, ExtractionRetryRequest request, CancellationToken ct = default);
    /// <summary>Queues a job admitted with manual start; a job already past AwaitingStart is returned unchanged.</summary>
    Task<ExtractionJobView> StartAsync(ExtractionAccess access, Guid id, CancellationToken ct = default);
    Task<(byte[] Bytes, string ContentType)> ReadSourceAsync(ExtractionAccess access, Guid id, Guid sourceId, CancellationToken ct = default);
    Task<(byte[] Bytes, string ContentType)> ReadCropAsync(ExtractionAccess access, Guid id, Guid questionId, int version, int index, CancellationToken ct = default);
    /// <summary>Size is <c>full</c> (default), <c>medium</c>, <c>small</c> or <c>thumbnail</c>; variants are JPEG.</summary>
    Task<(byte[] Bytes, string ContentType)> ReadSourceAsync(ExtractionAccess access, Guid id, Guid sourceId, string? size, CancellationToken ct = default);
    Task<(byte[] Bytes, string ContentType)> ReadCropAsync(ExtractionAccess access, Guid id, Guid questionId, int version, int index, string? size, CancellationToken ct = default);
    Task<ExtractionSnapshot> GetVersionAsync(ExtractionAccess access, Guid id, int version, CancellationToken ct = default);
}

public sealed class ExtractionException(string code, int status = 400) : Exception(code)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

public sealed record QuestionAnalysisImage(Guid SourceId, string ContentType, long ByteLength, int Width, int Height,
    List<ExtractionRegion> Regions, Func<CancellationToken, Task<byte[]>> ReadOriginalAsync);
public sealed record QuestionAnalysisRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Grade,
    List<QuestionAnalysisImage> Images)
{
    [JsonIgnore] public Guid? ExtractionJobId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QuestionAnalysisRevision? Revision { get; init; }
}
public sealed record QuestionAnalysisRevision(string Instruction, string Scope, List<ExtractionQuestionDraft> Questions);
public sealed record QuestionAnalysisResult(string Model, List<ExtractionQuestionDraft> Questions);
public interface IQuestionAnalysisClient
{
    Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default);
}
