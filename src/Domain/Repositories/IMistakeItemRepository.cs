using Emenda.Domain.Models;

namespace Emenda.Domain.Repositories;

public interface IMistakeItemRepository
{
    Task<MistakeItemModel?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<bool> UpdateAsync(MistakeItemModel model, CancellationToken ct = default);

    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<List<MistakeItemModel>> GetBySourceUploadIdAsync(string sourceUploadId);
    Task<Dictionary<Guid, int>> CountMaterialsAsync(string studentId, string kind, Guid[] ids, CancellationToken ct);
    Task<(List<MistakeItemModel> Items, int TotalCount)> GetListAsync(string studentId, int subject, int grade, int reviewStatus, int page, int size, Guid? examId = null, string? materialKind = null, Guid? materialId = null);
}
