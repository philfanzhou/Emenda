using Microsoft.EntityFrameworkCore;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Domain.Repositories;
using Emenda.Domain.Services;

namespace Emenda.Database.Repositories;

public class MistakeItemRepository : IMistakeItemRepository
{

    private readonly MistakeDbContext _dbContext;

    public MistakeItemRepository(MistakeDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<MistakeItemModel?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        var entity = await _dbContext.ActiveMistakes.SingleOrDefaultAsync(item => item.Id == id, ct);
        if (entity == null) return null;
        var model = MapToModel(entity);
        if (entity.SourceExamId is Guid examId)
            model.SourceExam = await _dbContext.Database.SqlQuery<MistakeExamSource>($"""
                SELECT id AS "Id", title AS "Title" FROM student_exam
                WHERE student_id={entity.StudentId} AND id={examId}
                """).SingleOrDefaultAsync(ct);
        return model;
    }

    public async Task<bool> UpdateAsync(MistakeItemModel model, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var tracked = _dbContext.MistakeItems.Local.FindEntry(model.Id);
        // A tracked entity can outlive the caller scope that loaded it, so the query filter must
        // still decide: reuse it only when the scope clauses that need no database read admit it,
        // and otherwise let the filtered query answer.
        var reusable = tracked is { State: not EntityState.Added }
            && (_dbContext.CallerScope is null
                || tracked.Entity.SourceKind == MistakeSource.Legacy
                || tracked.Entity.SourceCaller == _dbContext.CallerScope);
        var entity = reusable
            ? tracked!.Entity
            : await _dbContext.ActiveMistakes.SingleOrDefaultAsync(item => item.Id == model.Id, ct);
        if (entity == null) return false;
        await EnsureIdentityAsync(entity, model, ct);

        entity.StudentId = model.StudentId;
        entity.Subject = model.Subject;
        entity.Grade = model.Grade;
        entity.SourceUploadId = model.SourceUploadId;
        entity.SourceRegions = MapSourceRegions(model.SourceRegions);
        entity.RootCause = model.RootCause;
        entity.QuestionId = model.QuestionId;
        entity.UpdatedAt = model.UpdatedAt;

        // The source (kind, caller, content text, source_detail) belongs to its pipeline; the materializer
        // recomputes only what follows from the fields above, such as the content images.
        _dbContext.MistakeItems.Update(entity);
        return true;
    }

    /// <summary>
    /// Extraction items (including retained items after job deletion) keep the identity their source
    /// assigned: their student, source and image regions. Corrections go through the
    /// extraction revision API.
    /// </summary>
    private async Task EnsureIdentityAsync(MistakeItemEntity stored, MistakeItemModel proposed, CancellationToken ct)
    {
        if ((proposed.StudentId != stored.StudentId || proposed.SourceUploadId != stored.SourceUploadId
             || !SameRegions(MapSourceRegions(proposed.SourceRegions), stored.SourceRegions))
            && (stored.SourceKind == MistakeSource.Extraction
                || await _dbContext.ExtractionQuestions.AnyAsync(q => q.ItemId == stored.Id, ct)))
            throw new MistakeConflictException("source_managed");
    }

    private static bool SameRegions(List<SourceRegionEntry> left, List<SourceRegionEntry> right) =>
        left.Count == right.Count && left.Zip(right).All(pair =>
            pair.First.SourceImagePath == pair.Second.SourceImagePath
            && (pair.First.BoundingBox, pair.Second.BoundingBox) switch
            {
                (null, null) => true,
                ({ } a, { } b) => a.X1 == b.X1 && a.Y1 == b.Y1 && a.X2 == b.X2 && a.Y2 == b.Y2,
                _ => false
            });

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var entity = await _dbContext.ActiveMistakes.SingleOrDefaultAsync(item => item.Id == id, ct);
        if (entity == null) return false;

        _dbContext.MistakeItems.Remove(entity);
        return true;
    }

    public async Task<List<MistakeItemModel>> GetBySourceUploadIdAsync(string sourceUploadId)
    {
        // Order the rows in PostgreSQL instead of loading every full entity before sorting.
        var rows = await ProjectRows(_dbContext.ActiveMistakes.AsNoTracking()
            .Where(m => m.SourceUploadId == sourceUploadId)
            .OrderBy(m => m.CreatedAt)).ToListAsync();
        return rows.Select(MapToModel).ToList();
    }

    public async Task<Dictionary<Guid, int>> CountMaterialsAsync(string studentId, string kind, Guid[] ids, CancellationToken ct)
    {
        var counts = await _dbContext.ActiveMistakes.AsNoTracking()
            .Where(m => m.StudentId == studentId && m.MaterialKind == kind && m.MaterialId.HasValue
                && ids.Contains(m.MaterialId.Value))
            .GroupBy(m => m.MaterialId!.Value)
            .Select(group => new { Id = group.Key, Count = group.Count() })
            .ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        if (_dbContext.Database.IsNpgsql() && kind is "exam" or "worksheet")
        {
            var links = ids.Distinct().Select(id => System.Text.Json.JsonSerializer.Serialize(
                new { linkedOrigin = new { kind, id } })).ToArray();
            var linked = await _dbContext.ActiveMistakes.AsNoTracking()
                .Where(m => m.StudentId == studentId && m.SourceDetail != null &&
                    links.Any(link => EF.Functions.JsonContains(m.SourceDetail, link)))
                .Select(m => m.SourceDetail!).ToListAsync(ct);
            foreach (var json in linked)
            {
                var parent = System.Text.Json.Nodes.JsonNode.Parse(json)!["linkedOrigin"]!["id"]!.GetValue<Guid>();
                counts[parent] = counts.GetValueOrDefault(parent) + 1;
            }
        }
        return ids.Distinct().ToDictionary(id => id, id => counts.GetValueOrDefault(id));
    }

    public async Task<(List<MistakeItemModel> Items, int TotalCount)> GetListAsync(
        string studentId, int subject, int grade, int page, int size, Guid? examId = null, string? materialKind = null, Guid? materialId = null)
    {
        var query = _dbContext.ActiveMistakes.AsNoTracking().Where(m => m.StudentId == studentId);

        if (examId.HasValue) query = query.Where(m => m.SourceExamId == examId);
        if (materialId.HasValue)
        {
            var link = System.Text.Json.JsonSerializer.Serialize(new { linkedOrigin = new { kind = materialKind, id = materialId } });
            query = _dbContext.Database.IsNpgsql()
                ? query.Where(m => m.MaterialKind == materialKind && m.MaterialId == materialId ||
                    m.SourceDetail != null && EF.Functions.JsonContains(m.SourceDetail, link))
                : query.Where(m => m.MaterialKind == materialKind && m.MaterialId == materialId);
        }
        if (subject > 0) query = query.Where(m => m.Subject == subject);
        if (grade > 0) query = query.Where(m => m.Grade == grade);

        var totalCount = await query.CountAsync();
        var offset = MistakeListPaging.Offset(page, size);
        if (offset >= totalCount) return ([], totalCount);

        var rows = await ProjectRows(query
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Skip((int)offset)
            .Take(size)).ToListAsync();

        if (materialId.HasValue)
        {
            foreach (var row in rows.Where(r => r.MaterialId != materialId || r.MaterialKind != materialKind))
            {
                var origin = System.Text.Json.Nodes.JsonNode.Parse(row.SourceDetail!)!["linkedOrigin"]!;
                row.MaterialKind = materialKind;
                row.MaterialId = materialId;
                row.MaterialQuestionId = origin["question"]!.GetValue<Guid>();
            }
        }
        return (rows.Select(MapToModel).ToList(), totalCount);
    }

    private sealed class MistakeItemRow
    {
        public Guid Id { get; set; }
        public string StudentId { get; set; } = string.Empty;
        public int Subject { get; set; }
        public int Grade { get; set; }
        public string? MaterialKind { get; set; }
        public Guid? MaterialId { get; set; }
        public Guid? MaterialQuestionId { get; set; }
        public string SourceUploadId { get; set; } = string.Empty;
        public List<SourceRegionEntry> SourceRegions { get; set; } = new();
        public string? RootCause { get; set; }
        public string SourceKind { get; set; } = MistakeSource.Legacy;
        public string? SourceCaller { get; init; }
        public string? Content { get; init; }
        public string? SourceDetail { get; init; }
        public string? QuestionId { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private static IQueryable<MistakeItemRow> ProjectRows(IQueryable<MistakeItemEntity> query) =>
        query.Select(entity => new MistakeItemRow
        {
            Id = entity.Id,
            StudentId = entity.StudentId,
            Subject = entity.Subject,
            Grade = entity.Grade,
            MaterialKind = entity.MaterialKind,
            MaterialId = entity.MaterialId,
            MaterialQuestionId = entity.MaterialQuestionId,
            SourceUploadId = entity.SourceUploadId,
            SourceRegions = entity.SourceRegions,
            RootCause = entity.RootCause,
            SourceKind = entity.SourceKind,
            SourceCaller = entity.SourceCaller,
            Content = entity.Content,
            SourceDetail = entity.SourceDetail,
            QuestionId = entity.QuestionId,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt
        });

    private static MistakeItemModel MapToModel(MistakeItemRow entity) => new()
    {
        Id = entity.Id,
        StudentId = entity.StudentId,
        Subject = entity.Subject,
        Grade = entity.Grade,
        MaterialKind = entity.MaterialKind,
        MaterialId = entity.MaterialId,
        MaterialQuestionId = entity.MaterialQuestionId,
        SourceUploadId = entity.SourceUploadId,
        SourceRegions = entity.SourceRegions?.Select(r => new SourceRegionModel
        {
            SourceImagePath = r.SourceImagePath ?? string.Empty,
            BoundingBox = r.BoundingBox != null
                ? new BoundingBoxModel
                {
                    X1 = r.BoundingBox.X1,
                    Y1 = r.BoundingBox.Y1,
                    X2 = r.BoundingBox.X2,
                    Y2 = r.BoundingBox.Y2
                }
                : null
        }).ToList() ?? new(),
        RootCause = entity.RootCause,
        SourceKind = entity.SourceKind,
        SourceCaller = entity.SourceCaller,
        Content = entity.Content,
        SourceDetail = entity.SourceDetail,
        QuestionId = entity.QuestionId,
        CreatedAt = entity.CreatedAt,
        UpdatedAt = entity.UpdatedAt
    };

    private static MistakeItemModel MapToModel(MistakeItemEntity entity)
    {
        return new MistakeItemModel
        {
            Id = entity.Id,
            StudentId = entity.StudentId,
            Subject = entity.Subject,
            Grade = entity.Grade,
            MaterialKind = entity.MaterialKind,
            MaterialId = entity.MaterialId,
            MaterialQuestionId = entity.MaterialQuestionId,
            SourceUploadId = entity.SourceUploadId,
            SourceRegions = entity.SourceRegions?.Select(r => new SourceRegionModel
            {
                SourceImagePath = r.SourceImagePath ?? string.Empty,
                BoundingBox = r.BoundingBox != null
                    ? new BoundingBoxModel
                    {
                        X1 = r.BoundingBox.X1,
                        Y1 = r.BoundingBox.Y1,
                        X2 = r.BoundingBox.X2,
                        Y2 = r.BoundingBox.Y2
                    }
                    : null
            }).ToList() ?? new(),
            RootCause = entity.RootCause,
            SourceKind = entity.SourceKind,
            SourceCaller = entity.SourceCaller,
            Content = entity.Content,
            SourceDetail = entity.SourceDetail,
            QuestionId = entity.QuestionId,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt
        };
    }

    private static List<SourceRegionEntry> MapSourceRegions(List<SourceRegionModel> regions)
    {
        return regions?.Select(r => new SourceRegionEntry
        {
            SourceImagePath = r.SourceImagePath ?? string.Empty,
            BoundingBox = r.BoundingBox != null
                ? new BoundingBoxEntry
                {
                    X1 = r.BoundingBox.X1,
                    Y1 = r.BoundingBox.Y1,
                    X2 = r.BoundingBox.X2,
                    Y2 = r.BoundingBox.Y2
                }
                : null
        }).ToList() ?? new();
    }
}
