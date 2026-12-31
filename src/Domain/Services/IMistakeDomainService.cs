using Emenda.Domain.Models;

namespace Emenda.Domain.Services;

public interface IMistakeDomainService
{
    Task<MistakeItemModel?> GetMistakeItemAsync(Guid id);
    Task<List<MistakeItemModel>> GetMistakeItemsByUploadAsync(string sourceUploadId);
    Task<Dictionary<Guid, int>> CountMaterialsAsync(string studentId, string kind, Guid[] ids, CancellationToken ct);
    Task<(List<MistakeItemModel> Items, int TotalCount)> GetMistakeItemListAsync(string studentId, int subject, int grade, int reviewStatus, int page, int size, Guid? examId = null, string? materialKind = null, Guid? materialId = null);

    Task<MistakeItemModel?> ReviewMistakeItemAsync(Guid id, int reviewStatus, string? reviewerId, string? rootCause, int? grade = null, int? subject = null);
    Task<bool> DeleteMistakeItemAsync(Guid id);
    Task<MistakeItemModel?> UpdateMistakeItemPartialAsync(Guid id, string? studentId = null, int? subject = null, int? grade = null, List<SourceRegionModel>? sourceRegions = null, string? questionId = null);
}
