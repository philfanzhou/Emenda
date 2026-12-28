using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed class CallerScopeFilterSqlTests
{
    private static MistakeDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<MistakeDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=5432;Database=unused;Username=unused").Options;
        return new MistakeDbContext(options) { CallerScope = "school" };
    }

    [Fact]
    public void DeletionReceiptBranchIsUncorrelatedAndKeepsItsPredicates()
    {
        using var db = CreateContext();
        var sql = db.MistakeItems.Where(item => item.StudentId == "s").ToQueryString();

        Assert.Contains("m.source_upload_id IN (", sql);
        Assert.Contains("SELECT 'extract:' || replace(e.job_id::text, '-', '')", sql);
        Assert.Contains("FROM extraction_deletion AS e", sql);
        Assert.Contains("e.owner_hash = @ef_filter__ExtractionCallerOwnerHash", sql);
        Assert.Contains("m.source_kind = 'legacy'", sql);
        Assert.Contains("m.source_caller = @ef_filter__CallerScope", sql);
        Assert.DoesNotContain("EXISTS (", sql);
    }
}
