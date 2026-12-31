namespace Emenda.Domain.Models;

public sealed record MistakeExamSource(Guid Id, string? Title);

public class MistakeItemModel
{
    public MistakeExamSource? SourceExam { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string StudentId { get; set; } = string.Empty;
    public int Subject { get; set; }
    public int Grade { get; set; }
    public string? MaterialKind { get; set; }
    public Guid? MaterialId { get; set; }
    public Guid? MaterialQuestionId { get; set; }
    public string SourceUploadId { get; set; } = string.Empty;
    public List<SourceRegionModel> SourceRegions { get; set; } = new();
    public int ReviewStatus { get; set; }
    public string? ReviewerId { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? RootCause { get; set; }
    /// <summary>extraction or legacy; owned by the source pipelines, never written through the model.</summary>
    public string SourceKind { get; init; } = MistakeSourceKinds.Legacy;
    public string? SourceCaller { get; init; }
    /// <summary>The unified question content as JSON (content version 1); derived by the store.</summary>
    public string? Content { get; init; }
    /// <summary>Source-only data as JSON: an extraction's task, analysis version and retained files.</summary>
    public string? SourceDetail { get; init; }
    // 注意：历史上存在 Type（int 1-6 枚举，对应"错误类型"）字段，
    // 因无法覆盖全部错题场景已于 2026 年 6 月下线。
    public string? QuestionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? UpdatedAt { get; set; }
}

public class SourceRegionModel
{
    public string SourceImagePath { get; set; } = string.Empty;
    public BoundingBoxModel? BoundingBox { get; set; }
}

public class BoundingBoxModel
{
    public int X1 { get; set; }
    public int Y1 { get; set; }
    public int X2 { get; set; }
    public int Y2 { get; set; }
}
