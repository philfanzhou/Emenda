using Emenda.Domain.Models;

namespace Emenda.Domain.Repositories;

public interface IProcessLogRepository
{
    Task AddAsync(ProcessLogModel model, CancellationToken ct = default);
    Task RemoveByMistakeItemIdAsync(Guid mistakeItemId);
}
