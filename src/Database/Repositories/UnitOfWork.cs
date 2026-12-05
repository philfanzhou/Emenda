using Emenda.Database.Entities;
using Emenda.Domain.Repositories;
using Emenda.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Database.Repositories;

public class UnitOfWork : IUnitOfWork
{
    private readonly MistakeDbContext _dbContext;

    public UnitOfWork(MistakeDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        try
        {
            return await _dbContext.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(entry =>
            entry.Entity is MistakeItemEntity item && item.QuestionId != entry.OriginalValues.GetValue<string?>(nameof(item.QuestionId))))
        {
            throw new MistakeConflictException("item_changed");
        }
    }
}
