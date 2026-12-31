using Emenda.Domain.Models;
using Emenda.Domain.Repositories;

namespace Emenda.Domain.Services;

public class MistakeValidationException : Exception
{
    public MistakeValidationException(string message) : base(message) { }
}

/// <summary>A write that would change the identity of a source-backed item (HTTP 409 with <see cref="Code"/>).</summary>
public class MistakeConflictException : Exception
{
    public MistakeConflictException(string code) : base(code) => Code = code;
    public string Code { get; }
}

public class MistakeDomainService : IMistakeDomainService
{
    /// <summary>The highest grade a mistake may carry.</summary>
    private const int MaxGrade = 12;

    /// <summary>The highest subject a mistake may carry.</summary>
    private const int MaxSubject = 9;

    /// <summary>The longest question-library identifier a mistake may link to.</summary>
    private const int MaxQuestionIdLength = 36;

    private readonly IMistakeItemRepository _items;
    private readonly IProcessLogRepository _logs;
    private readonly IUnitOfWork _unitOfWork;

    public MistakeDomainService(
        IMistakeItemRepository mistakeItemRepository,
        IProcessLogRepository processLogRepository,
        IUnitOfWork unitOfWork)
    {
        _items = mistakeItemRepository;
        _logs = processLogRepository;
        _unitOfWork = unitOfWork;
    }

    public async Task<MistakeItemModel?> GetMistakeItemAsync(Guid id)
    {
        return await _items.GetByIdAsync(id);
    }

    public async Task<List<MistakeItemModel>> GetMistakeItemsByUploadAsync(string sourceUploadId)
    {
        return await _items.GetBySourceUploadIdAsync(sourceUploadId);
    }

    public Task<Dictionary<Guid, int>> CountMaterialsAsync(string studentId, string kind, Guid[] ids, CancellationToken ct) =>
        _items.CountMaterialsAsync(studentId, kind, ids, ct);

    public async Task<(List<MistakeItemModel> Items, int TotalCount)> GetMistakeItemListAsync(
        string studentId, int subject, int grade, int reviewStatus, int page, int size, Guid? examId = null, string? materialKind = null, Guid? materialId = null)
    {
        (page, size) = MistakeListPaging.Normalize(page, size);

        return await _items.GetListAsync(studentId, subject, grade, reviewStatus, page, size, examId, materialKind, materialId);
    }

    public async Task<MistakeItemModel?> ReviewMistakeItemAsync(Guid id, int reviewStatus, string? reviewerId, string? rootCause, int? grade = null, int? subject = null)
    {
        var item = await _items.GetByIdAsync(id);
        if (item == null) return null;

        if (item.ReviewStatus != (int)ReviewStatus.PendingReview)
        {
            throw new MistakeValidationException("只能审核待审核状态的错题");
        }

        if (reviewStatus != (int)ReviewStatus.Confirmed && reviewStatus != (int)ReviewStatus.Rejected)
        {
            throw new MistakeValidationException("审核结果只能是确认或退回");
        }

        item.ReviewStatus = reviewStatus;
        item.ReviewerId = reviewerId;
        item.ReviewedAt = DateTimeOffset.UtcNow;
        item.RootCause = rootCause;
        item.UpdatedAt = DateTimeOffset.UtcNow;

        if (grade.HasValue && grade.Value > 0 && grade.Value <= MaxGrade)
        {
            item.Grade = grade.Value;
        }

        if (subject.HasValue && subject.Value > 0 && subject.Value <= MaxSubject)
        {
            item.Subject = subject.Value;
        }

        await _items.UpdateAsync(item);

        var confirmed = reviewStatus == (int)ReviewStatus.Confirmed;
        var action = confirmed
            ? ProcessAction.ReviewConfirmed
            : ProcessAction.ReviewRejected;
        var detail = confirmed ? "Mistake item confirmed" : "Mistake item rejected";

        await AddLogAsync(item.Id, action, detail, item.StudentId);
        await _unitOfWork.SaveChangesAsync();

        return item;
    }

    public async Task<bool> DeleteMistakeItemAsync(Guid id)
    {
        if (!await _items.DeleteAsync(id)) return false;
        await _logs.RemoveByMistakeItemIdAsync(id);
        await _unitOfWork.SaveChangesAsync();

        return true;
    }

    public async Task<MistakeItemModel?> UpdateMistakeItemPartialAsync(Guid id, string? studentId = null, int? subject = null, int? grade = null, List<SourceRegionModel>? sourceRegions = null, string? questionId = null)
    {
        var item = await _items.GetByIdAsync(id);
        if (item == null) return null;

        if (!string.IsNullOrEmpty(questionId))
        {
            if (questionId.Length > MaxQuestionIdLength || questionId.Trim() != questionId || questionId.Any(char.IsControl))
                throw new MistakeValidationException($"题库题目 ID 最长 {MaxQuestionIdLength} 个字符，不能包含控制字符或首尾空白");
            if (!string.IsNullOrEmpty(item.QuestionId) && item.QuestionId != questionId)
                throw new MistakeConflictException("question_already_linked");
            item.QuestionId = questionId;
        }
        if (!string.IsNullOrWhiteSpace(studentId))
            item.StudentId = studentId;
        if (subject.HasValue && subject.Value > 0)
            item.Subject = subject.Value;
        if (grade.HasValue && grade.Value > 0)
            item.Grade = grade.Value;
        if (sourceRegions != null && sourceRegions.Count > 0)
            item.SourceRegions = sourceRegions;

        item.UpdatedAt = DateTimeOffset.UtcNow;

        var result = await _items.UpdateAsync(item);
        if (!result) return null;
        await _unitOfWork.SaveChangesAsync();
        // Re-read so the response carries the source shape the store derived from the saved regions.
        return await _items.GetByIdAsync(id) ?? item;
    }

    private async Task AddLogAsync(Guid mistakeItemId, ProcessAction action, string details, string? studentId)
    {
        var processLog = new ProcessLogModel
        {
            Id = Guid.NewGuid(),
            MistakeItemId = mistakeItemId,
            StudentId = studentId,
            Action = (int)action,
            Details = details,
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _logs.AddAsync(processLog);
    }
}
