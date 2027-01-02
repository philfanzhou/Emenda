using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Emenda.Database.Entities;

[Table("mistake_item")]
public class MistakeItemEntity
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Column("student_id")]
    [Required]
    [MaxLength(36)]
    public string StudentId { get; set; } = string.Empty;

    [Column("subject")]
    public int Subject { get; set; }

    [Column("grade")]
    public int Grade { get; set; }

    [Column("material_kind")]
    public string? MaterialKind { get; set; }
    [Column("material_id")]
    public Guid? MaterialId { get; set; }
    [Column("material_question_id")]
    public Guid? MaterialQuestionId { get; set; }

    [Column("source_exam_id")]
    public Guid? SourceExamId { get; set; }

    [Column("source_upload_id")]
    [Required]
    [MaxLength(64)]
    public string SourceUploadId { get; set; } = string.Empty;

    [Column("source_regions")]
    [Required]
    public List<SourceRegionEntry> SourceRegions { get; set; } = new();

    [Column("withdrawn_at")]
    public DateTimeOffset? WithdrawnAt { get; set; }

    /// <summary>Analysis verdict JSON (review_verdict, schema v60). NULL until analyzed.</summary>
    [Column("review_verdict", TypeName = "jsonb")]
    public string? ReviewVerdict { get; set; }

    /// <summary>Crop quality verdict JSON (crop_verdict, schema v60). NULL until checked.</summary>
    [Column("crop_verdict", TypeName = "jsonb")]
    public string? CropVerdict { get; set; }

    /// <summary>Crop recipe JSON (crop_recipe, schema v60).</summary>
    [Column("crop_recipe", TypeName = "jsonb")]
    public string? CropRecipe { get; set; }

    [Column("root_cause")]
    public string? RootCause { get; set; }

    // The unified source (schema v26 dropped the source-specific columns analysis_snapshot,
    // conversation_source and conversation_caller; v31 retired conversation mistakes). Write an extraction's
    // analysis through MistakeSource (SetAnalysis, SetRetainedFiles); MistakeMaterializer completes the rest on
    // every EF save: the kind, the extraction task and caller, and the content images.

    /// <summary><see cref="MistakeSource.Extraction"/> or <see cref="MistakeSource.Legacy"/>.</summary>
    [Column("source_kind")]
    [Required]
    public string SourceKind { get; set; } = MistakeSource.Legacy;

    /// <summary>The owning product caller; NULL for legacy rows and unresolved deleted-task extractions.</summary>
    [Column("source_caller")]
    public string? SourceCaller { get; set; }

    /// <summary>The question as one JSON shape whose <c>images</c> match <see cref="SourceRegions"/> one to one.</summary>
    [Column("content", TypeName = "jsonb")]
    [Required]
    public string Content { get; set; } = MistakeSource.EmptyContent;

    /// <summary>Source-only data: an extraction's task, analysis version and retained files; NULL for legacy.</summary>
    [Column("source_detail", TypeName = "jsonb")]
    public string? SourceDetail { get; set; }

    // 注意：历史上存在 [Column("type")] 的"错误类型"字段（int 1-6 枚举），
    // 因无法覆盖全部错题场景已于 2026 年 6 月下线，相关 DB 列通过迁移文件删除。
    // 未来若需要 tag 能力，请通过新列承载而非复用此 tag 号。

    [Column("question_id")]
    [MaxLength(36)]
    public string? QuestionId { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [Column("updated_at")]
    [ConcurrencyCheck]
    public DateTimeOffset? UpdatedAt { get; set; }
}

public class SourceRegionEntry
{
    public string SourceImagePath { get; set; } = string.Empty;
    public BoundingBoxEntry? BoundingBox { get; set; }
}

public class BoundingBoxEntry
{
    public int X1 { get; set; }
    public int Y1 { get; set; }
    public int X2 { get; set; }
    public int Y2 { get; set; }
}
